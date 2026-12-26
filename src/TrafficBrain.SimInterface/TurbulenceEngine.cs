namespace TrafficBrain.SimInterface;

/// <summary>
/// Emergent turbulence / gust engine (night work 2026-12-22, prepared
/// offline, not yet flown). Pure kinematics: it only produces
/// disturbance signals (longitudinal / lateral / vertical gust in kt,
/// roll and pitch disturbance in degrees). AircraftManager turns
/// those into position/attitude writes exactly as before — no body
/// velocity writes, no teleports, no SimConnect in here, so the
/// engine is unit-testable offline and identical at every airport.
///
/// Model: three Ornstein-Uhlenbeck (Dryden-flavoured) processes with
/// exact discretisation and Gaussian innovations. The old process
/// used uniform innovations, whose stationary standard deviation is
/// only 0.58 of the clamp, so the preset gust peak almost never
/// happened; here sigma is explicit and peaks near +/-2 sigma are
/// the preset gust increment, like a METAR "20G30".
///
/// Response is per aircraft and per load, by construction:
///  - vertical response follows real wing loading (kg/m2): the same
///    updraft moves a lightly loaded aircraft more;
///  - roll response follows span/inertia: a widebody rolls slower
///    and less than a regional jet in the same lateral gust;
///  - pitch response follows length.
/// Height matters like real mechanical turbulence: strongest in the
/// boundary layer, vertical gusts damped in ground effect below
/// ~120 ft (the air cannot go through the runway), calmer en route.
/// </summary>
public sealed class TurbulenceEngine
{
    private readonly Random _random;
    private double _spareGaussian;
    private bool _hasSpare;

    private double _longitudinalKt;   // + = headwind gust (balloon)
    private double _lateralKt;        // + = gust from the right
    private double _verticalKt;       // + = updraft
    private double _rollStateDeg;     // asymmetric-lift roll disturbance
    private double _pitchStateDeg;

    public TurbulenceEngine(int seed = 0)
    {
        _random = seed == 0
            ? new Random(Guid.NewGuid().GetHashCode())
            : new Random(seed);
    }

    public double LongitudinalKt => _longitudinalKt;
    public double LateralKt => _lateralKt;
    public double VerticalKt => _verticalKt;

    /// Vertical gust as a VS disturbance. 1 kt = 101.27 ft/min; the
    /// aircraft does not instantly adopt the full air-mass motion,
    /// hence the 0.85 adoption factor (inertia / gust alleviation).
    public double VerticalFpm => _verticalKt * 101.27 * 0.85;

    public double RollDisturbanceDeg { get; private set; }
    public double PitchDisturbanceDeg { get; private set; }

    /// 0..1ish, for logging / unstable-approach logic.
    public double Intensity01 { get; private set; }

    public void Reset()
    {
        _longitudinalKt = _lateralKt = _verticalKt = 0;
        _rollStateDeg = _pitchStateDeg = 0;
        RollDisturbanceDeg = PitchDisturbanceDeg = Intensity01 = 0;
    }

    /// <param name="gustIncrementKt">METAR-style gust increment
    /// (30 in "20G30" means increment 10). 0 = smooth air.</param>
    /// <param name="phaseGain">Caller emphasis: liftoff/flare &gt; 1,
    /// cruise &lt; 1, ground roll small. Jon's rule: wind hits
    /// hardest at liftoff and touchdown.</param>
    public void Update(double dt, double gustIncrementKt,
                       double heightAglFt, double speedKts,
                       AircraftInstance profile, double phaseGain = 1.0)
    {
        if (dt <= 0) return;
        dt = Math.Min(dt, 0.1);
        // Sanity clamp: a corrupt gust feed must never become
        // thousands of kt of turbulence (Test 190).
        var gust = double.IsFinite(gustIncrementKt)
            ? Math.Clamp(gustIncrementKt, 0.0, 30.0) : 0.0;
        var h = Math.Max(0.0, heightAglFt);
        var speedMs = Math.Max(25.0, speedKts * 0.514444);

        // Boundary-layer profile: full strength low, easing en route.
        var heightFactor = 1.12 - 0.47 * (1.0 - Math.Exp(-h / 1600.0));
        // Vertical air motion is choked by the ground in the flare.
        var groundDamp = Math.Clamp(h / 120.0, 0.25, 1.0);
        var gain = heightFactor * Math.Clamp(phaseGain, 0.0, 1.6);

        // Correlation times from a Dryden-ish length scale / speed:
        // fast aircraft punch through eddies, slow ones ride them.
        var tauLong = Math.Clamp(533.0 / speedMs, 2.0, 8.0);
        var tauLat = Math.Clamp(380.0 / speedMs, 1.5, 6.0);
        var tauVert = Math.Clamp((30.0 + 0.5 * h * 0.3048) / speedMs,
                                 0.6, 3.0);

        // Sigmas: peaks (~2 sigma) reach the preset gust increment.
        _longitudinalKt = Step(_longitudinalKt, dt, tauLong,
                               gust * 0.50 * gain);
        _lateralKt = Step(_lateralKt, dt, tauLat,
                          gust * 0.42 * gain);
        _verticalKt = Step(_verticalKt, dt, tauVert,
                           gust * 0.22 * gain * groundDamp *
                           profile.VerticalGustFactor);

        // Roll: lateral gust gradient across the span. Widebodies
        // average the gust out and have the inertia to shrug it off.
        _rollStateDeg = Step(_rollStateDeg, dt, tauLat * 0.8,
                             gust * 0.18 * gain *
                             profile.RollResponseFactor);
        RollDisturbanceDeg = Math.Clamp(
            _rollStateDeg + _lateralKt * 0.15 *
                profile.RollResponseFactor, -7.0, 7.0);

        // Pitch: updraft raises the nose, downdraft drops it, plus a
        // slower independent wobble scaled by fuselage length.
        _pitchStateDeg = Step(_pitchStateDeg, dt, tauVert * 1.4,
                              gust * 0.10 * gain *
                              profile.PitchResponseFactor);
        PitchDisturbanceDeg = Math.Clamp(
            _verticalKt * 0.45 * profile.PitchResponseFactor +
            _pitchStateDeg, -3.5, 3.5);

        Intensity01 = gust <= 0.01
            ? 0
            : Math.Clamp(
                (Math.Abs(_verticalKt) / (gust * 0.44) +
                 Math.Abs(_longitudinalKt) / gust +
                 Math.Abs(_lateralKt) / (gust * 0.84)) / 3.0,
                0.0, 1.5);
    }

    /// Exact OU step: stationary variance is sigma^2 at any dt, so
    /// the feel does not change with frame rate.
    private double Step(double x, double dt, double tau, double sigma)
    {
        if (sigma <= 0.0001)
            return x * Math.Exp(-dt / tau);
        var decay = Math.Exp(-dt / tau);
        var innovation = sigma * Math.Sqrt(1.0 - decay * decay);
        return x * decay + innovation * NextGaussian();
    }

    private double NextGaussian()
    {
        if (_hasSpare)
        {
            _hasSpare = false;
            return _spareGaussian;
        }
        double u, v, s;
        do
        {
            u = _random.NextDouble() * 2.0 - 1.0;
            v = _random.NextDouble() * 2.0 - 1.0;
            s = u * u + v * v;
        } while (s >= 1.0 || s <= 1e-9);
        var mul = Math.Sqrt(-2.0 * Math.Log(s) / s);
        _spareGaussian = v * mul;
        _hasSpare = true;
        return u * mul;
    }
}
