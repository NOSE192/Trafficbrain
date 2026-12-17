// TrafficBrain Phase 3 — accident / emergency injection engine.
//
// Drop-in file for src/TrafficBrain.SimInterface/. It deliberately does
// NOT touch AircraftManager: the manager keeps owning the flight state
// machine, this engine only decides *that* an emergency happened and
// *what the aircraft should do about it* (a directive). The manager
// (or, later, the multi-aircraft scheduler) applies the directive by
// retargeting altitude/speed/route with its existing kinematics, so
// LiveTraffic's motion system never needs emergency-specific code.
//
// Design answers to the Phase 3 questions in the migration plan:
//  - Accidents live in C#, next to the state machine that owns the
//    route. Node/LiveTraffic only renders them (badge, log, icon).
//  - Probability is per flight-hour per type, converted to a
//    per-tick probability with 1-exp(-rate*dt). That is frame-rate
//    independent and memoryless (exponential inter-arrival), unlike
//    "roll a die every frame", whose rate depends on FPS.
//  - Several emergencies run concurrently, each fully independent;
//    a configurable cap (default 3) stops a bad-luck minute from
//    turning the whole airport into an emergency scene.
//  - Resolution is automatic when the response completes (landed /
//    go-around flown / hold finished) and manual via Resolve() for
//    testing. A resolved aircraft gets a cooldown before it can
//    fail again, so one airframe cannot chain emergencies.
//  - Manual Inject() exists from day one: at realistic rates you
//    would wait hours to see one, so testing must not depend on luck.
//    Seed the RNG and a whole scenario is reproducible.
//
// Squawk codes follow real practice: 7700 general emergency,
// 7600 radio failure, 7500 unlawful interference (not simulated).
// Severity is for UI colouring only; the directive drives behaviour.

using System.Text.Json.Serialization;

namespace TrafficBrain.SimInterface;

public enum EmergencyType
{
    EngineFailure,
    GearStuck,
    FuelEmergency,
    RadioFailure,
    MedicalEmergency,
    BirdStrike,          // takeoff / initial climb only
    HydraulicFailure,
}

public enum EmergencySeverity { Minor, Major, Critical }

public enum EmergencyStage
{
    Declared,     // just triggered; directive issued, not yet acted on
    Responding,   // aircraft is flying the directive
    Resolved,     // response complete (landed, held, diverted...)
}

/// <summary>What the aircraft should do. Null fields = keep current.</summary>
public sealed record EmergencyDirective(
    double? TargetAltitudeFt = null,     // e.g. drift-down / emergency descent
    double? TargetSpeedKts = null,
    bool DivertToNearest = false,        // scheduler picks the airport
    bool GoAround = false,               // only meaningful on final
    bool Hold = false,                   // enter holding pattern
    bool RejectTakeoff = false,          // only below V1; manager enforces
    bool PriorityLanding = false);       // ATC priority / straight-in

/// <summary>
/// Wire format for the JSON bridge. Add as a nullable "emergency"
/// field on TrafficBrainAircraftSnapshot; null serializes away if
/// the exporter sets DefaultIgnoreCondition = WhenWritingNull.
/// Node reads it for the badge/log only — never for motion.
/// </summary>
public sealed record EmergencyInfo(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("severity")] string Severity,
    [property: JsonPropertyName("stage")] string Stage,
    [property: JsonPropertyName("squawk")] int Squawk,
    [property: JsonPropertyName("sinceMs")] long SinceMs,
    [property: JsonPropertyName("targetAirport")] string? TargetAirport);

public sealed class ActiveEmergency
{
    public required string AircraftId { get; init; }
    public required EmergencyType Type { get; init; }
    public required EmergencySeverity Severity { get; init; }
    public required EmergencyDirective Directive { get; init; }
    public EmergencyStage Stage { get; internal set; } = EmergencyStage.Declared;
    public DateTime DeclaredUtc { get; init; } = DateTime.UtcNow;
    public string? TargetAirport { get; set; }   // set by scheduler on divert

    public int Squawk => Type == EmergencyType.RadioFailure ? 7600 : 7700;

    public EmergencyInfo ToInfo() => new(
        Type.ToString(), Severity.ToString(), Stage.ToString(), Squawk,
        new DateTimeOffset(DeclaredUtc).ToUnixTimeMilliseconds(),
        TargetAirport);
}

public sealed class AccidentEngineOptions
{
    /// <summary>Master switch. Off = Inject() still works (testing).</summary>
    public bool Enabled { get; init; } = false;

    /// <summary>Scales every rate. 1 = realistic-ish, 50 = demo mode.</summary>
    public double RateMultiplier { get; init; } = 1.0;

    public int MaxSimultaneous { get; init; } = 3;
    public TimeSpan CooldownAfterResolve { get; init; } = TimeSpan.FromMinutes(30);
    public int? Seed { get; init; }   // set for reproducible scenarios

    /// <summary>
    /// Events per flight-hour. Real rates are ~1e-5..1e-4; these are
    /// already "visible but not silly" for a traffic addon at 60
    /// aircraft (~one event per 1-2 sim-hours across the fleet).
    /// Tune with RateMultiplier, not by editing each number.
    /// </summary>
    public IReadOnlyDictionary<EmergencyType, double> RatePerFlightHour { get; init; } =
        new Dictionary<EmergencyType, double>
        {
            [EmergencyType.EngineFailure]    = 0.002,
            [EmergencyType.GearStuck]        = 0.002,
            [EmergencyType.FuelEmergency]    = 0.003,
            [EmergencyType.RadioFailure]     = 0.004,
            [EmergencyType.MedicalEmergency] = 0.003,
            [EmergencyType.BirdStrike]       = 0.002,
            [EmergencyType.HydraulicFailure] = 0.001,
        };
}

/// <summary>
/// One engine for the whole fleet. Thread-safe; Tick() is cheap
/// (one exp() per eligible aircraft) and safe at frame rate,
/// though 1 Hz is plenty.
/// </summary>
public sealed class AccidentEngine
{
    private readonly AccidentEngineOptions _options;
    private readonly Random _rng;
    private readonly object _sync = new();
    private readonly Dictionary<string, ActiveEmergency> _active = new();
    private readonly Dictionary<string, DateTime> _cooldownUntil = new();

    /// <summary>Raised on declare/resolve, outside the lock.</summary>
    public event Action<ActiveEmergency>? EmergencyDeclared;
    public event Action<ActiveEmergency>? EmergencyResolved;

    public AccidentEngine(AccidentEngineOptions? options = null)
    {
        _options = options ?? new AccidentEngineOptions();
        _rng = _options.Seed is int s ? new Random(s) : new Random();
    }

    public IReadOnlyCollection<ActiveEmergency> Active
    {
        get { lock (_sync) return _active.Values.ToArray(); }
    }

    public ActiveEmergency? ForAircraft(string aircraftId)
    {
        lock (_sync) return _active.GetValueOrDefault(aircraftId);
    }

    /// <summary>
    /// Advance the stochastic process. Call per aircraft with its
    /// current phase name (AircraftState.ToString()) and altitude.
    /// Returns the emergency if one was just declared, else null.
    /// </summary>
    public ActiveEmergency? Tick(string aircraftId, string phase,
                                 double altitudeFt, double dtSeconds)
    {
        if (!_options.Enabled || dtSeconds <= 0) return null;

        ActiveEmergency? declared = null;
        lock (_sync)
        {
            if (_active.ContainsKey(aircraftId)) return null;
            if (_active.Count >= _options.MaxSimultaneous) return null;
            if (_cooldownUntil.TryGetValue(aircraftId, out var until)
                && DateTime.UtcNow < until) return null;

            foreach (var (type, ratePerHour) in _options.RatePerFlightHour)
            {
                if (!IsEligible(type, phase)) continue;
                double p = 1.0 - Math.Exp(
                    -ratePerHour * _options.RateMultiplier * dtSeconds / 3600.0);
                if (_rng.NextDouble() < p)
                {
                    declared = Create(aircraftId, type, phase, altitudeFt);
                    _active[aircraftId] = declared;
                    break;
                }
            }
        }
        if (declared is not null) EmergencyDeclared?.Invoke(declared);
        return declared;
    }

    /// <summary>Force an emergency now (UI button / test scenario).</summary>
    public ActiveEmergency? Inject(string aircraftId, EmergencyType type,
                                   string phase, double altitudeFt)
    {
        ActiveEmergency? declared = null;
        lock (_sync)
        {
            if (_active.ContainsKey(aircraftId)) return null;
            declared = Create(aircraftId, type, phase, altitudeFt);
            _active[aircraftId] = declared;
        }
        EmergencyDeclared?.Invoke(declared);
        return declared;
    }

    /// <summary>Manager calls this once it starts flying the directive.</summary>
    public void MarkResponding(string aircraftId)
    {
        lock (_sync)
        {
            if (_active.TryGetValue(aircraftId, out var e)
                && e.Stage == EmergencyStage.Declared)
                e.Stage = EmergencyStage.Responding;
        }
    }

    /// <summary>
    /// Response complete (landed after divert, hold finished, second
    /// approach OK) or manual clear from the UI.
    /// </summary>
    public void Resolve(string aircraftId)
    {
        ActiveEmergency? done = null;
        lock (_sync)
        {
            if (_active.Remove(aircraftId, out var e))
            {
                e.Stage = EmergencyStage.Resolved;
                _cooldownUntil[aircraftId] =
                    DateTime.UtcNow + _options.CooldownAfterResolve;
                done = e;
            }
        }
        if (done is not null) EmergencyResolved?.Invoke(done);
    }

    /// <summary>Aircraft despawned: forget it without a cooldown.</summary>
    public void Forget(string aircraftId)
    {
        lock (_sync)
        {
            _active.Remove(aircraftId);
            _cooldownUntil.Remove(aircraftId);
        }
    }

    // Which phases each failure can plausibly start in. Phase names
    // match AircraftManager.AircraftState; unknown phases never fail.
    private static bool IsEligible(EmergencyType type, string phase) => type switch
    {
        EmergencyType.EngineFailure => phase is "TakingOff" or "Takeoff"
            or "Climb" or "Cruise" or "Airborne" or "Downwind" or "FinalApproach",
        EmergencyType.BirdStrike => phase is "TakingOff" or "Takeoff" or "Climb",
        EmergencyType.GearStuck => phase is "Downwind" or "Base"
            or "Final" or "FinalApproach",
        EmergencyType.FuelEmergency => phase is "Cruise" or "Downwind"
            or "Base" or "Airborne",
        EmergencyType.RadioFailure => phase is not ("Parked" or "Complete"
            or "NotSpawned"),
        EmergencyType.MedicalEmergency => phase is "Climb" or "Cruise" or "Airborne",
        EmergencyType.HydraulicFailure => phase is "Climb" or "Cruise"
            or "Downwind" or "FinalApproach" or "Airborne",
        _ => false,
    };

    private static ActiveEmergency Create(string aircraftId, EmergencyType type,
                                          string phase, double altitudeFt)
    {
        // Directives are deliberately conservative and flyable by the
        // existing kinematics: retarget altitude/speed, divert, hold,
        // go around. Nothing here needs new motion code.
        var (severity, directive) = type switch
        {
            EmergencyType.EngineFailure => (EmergencySeverity.Critical,
                phase is "TakingOff" or "Takeoff"
                    // Manager must check V1: below it reject, above it
                    // continue and come back. Directive says both.
                    ? new EmergencyDirective(RejectTakeoff: true,
                                             PriorityLanding: true)
                    : new EmergencyDirective(
                        // Drift-down: single-engine ceiling ~ FL100-150.
                        TargetAltitudeFt: Math.Min(altitudeFt, 10_000),
                        TargetSpeedKts: 220, DivertToNearest: true,
                        PriorityLanding: true)),
            EmergencyType.BirdStrike => (EmergencySeverity.Major,
                new EmergencyDirective(PriorityLanding: true,
                                       DivertToNearest: true)),
            EmergencyType.GearStuck => (EmergencySeverity.Major,
                // Go around, hold to troubleshoot, then land anyway.
                // Second approach: manager resolves after touchdown.
                new EmergencyDirective(GoAround: true, Hold: true,
                                       PriorityLanding: true)),
            EmergencyType.FuelEmergency => (EmergencySeverity.Major,
                new EmergencyDirective(DivertToNearest: true,
                                       PriorityLanding: true,
                                       TargetSpeedKts: 250)),
            EmergencyType.RadioFailure => (EmergencySeverity.Minor,
                // NORDO: keep flying the plan, squawk 7600, land as
                // cleared. Purely a UI/ATC flavour event.
                new EmergencyDirective()),
            EmergencyType.MedicalEmergency => (EmergencySeverity.Major,
                new EmergencyDirective(DivertToNearest: true,
                                       PriorityLanding: true)),
            EmergencyType.HydraulicFailure => (EmergencySeverity.Critical,
                new EmergencyDirective(
                    TargetAltitudeFt: Math.Min(altitudeFt, 8_000),
                    TargetSpeedKts: 200, DivertToNearest: true,
                    PriorityLanding: true)),
            _ => (EmergencySeverity.Minor, new EmergencyDirective()),
        };

        return new ActiveEmergency
        {
            AircraftId = aircraftId,
            Type = type,
            Severity = severity,
            Directive = directive,
        };
    }
}
