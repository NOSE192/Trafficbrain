using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.FlightSimulator.SimConnect;
using TrafficBrain.AirportData;

namespace TrafficBrain.SimInterface;

/// <summary>
/// H4 phase testing + full flight cycle. State machine based, kinematic
/// control only (no AI flight plans).
///
/// Patched on Jon's integrated version. Fixes: TakingOff and FinalApproach
/// states had no case in UpdateKinematics (takeoff/landing never moved);
/// forward speed was written to VELOCITY BODY X (lateral) instead of Z
/// (longitudinal), with cruise speed fall-through while parked; SIM ON
/// GROUND was in the write struct; SetRunwayAxis/SetGroundAltitudeFt were
/// no-op stubs; airborne spawns landed in Parked state; liftoff re-inits
/// the object airborne via SIMCONNECT_DATA_INITPOSITION (altitude writes
/// alone do not break the ground lock on an AI object); landing aims at
/// threshold + 300 m with a proper flare; taxi turns now use
/// a proportional, acceleration-limited yaw rate and position integrates
/// along the heading instead of sliding towards the waypoint bearing.
/// </summary>
public class AircraftManager
{
    private readonly ILogger<AircraftManager> _logger;
    private readonly SimConnectClient _simConnect;
    private readonly object _sync = new();
    // Test 195: thread-safe claim (GroundLogic.DefinitionGate).
    // The old static bool was checked under the per-instance
    // _sync lock, so pump (Connected) + UI (spawn) could both
    // register: AddToDataDefinition appends, definition size
    // doubled, every SetData failed INVALID_DATA_SIZE Index=5
    // (cbUnitSize) hundreds of times per 10 s in Jon's log.
    private static readonly GroundLogic.DefinitionGate
        _definitionGate = new();
    private readonly int _requestOffset;
    public string Callsign { get; set; } = "TBR001";
    /// Full generated identity (Test 169): codes, registration, squawk.
    public AircraftIdentity? Identity { get; set; }

    /// Type + load this aircraft flies with. Every engine reads it:
    /// stand fit, taxi speed/width, VR/VAPP, acceleration, climb and
    /// gust response all follow the actual aircraft and its weight.
    public AircraftInstance Profile { get; set; } =
        AircraftInstance.DefaultA320;
    public bool RunwayOccupied { get; set; }
    // Test 185 ATC mailbox. Program/AtcEngine writes the latest
    // decision at 2 Hz; kinematics only reads it. When ATC is off
    // every gate below is bypassed and the confirmed plane-
    // awareness behaviour is exactly the old one.
    public bool AtcControlled { get; set; }
    public bool AtcGroundHold { get; set; }
    public bool AtcLineUpCleared { get; set; }
    /// Assigned runway designator in the active configuration
    /// (segregated ARR/DEP, Test 186). Null = legacy single.
    public string? AssignedRunway { get; set; }
    public bool AtcTakeoffCleared { get; set; }
    public bool AtcLandingCleared { get; set; }
    public bool AtcGoAroundOrdered { get; set; }
    /// Custom-request latches: tick ATC must not overwrite an
    /// approved custom line-up/landing for 60 s (audit 186).
    public DateTime AtcCustomLineUpUntilUtc { get; set; }
    public DateTime AtcCustomLandingUntilUtc { get; set; }
    public double? AtcSpeedCapKt { get; set; }
    public string AtcReason { get; set; } = "";
    /// SIMULATED_DECISION_HEIGHT (Test 191): a simulation
    /// minima height, NOT a published DA/DH and NOT derived
    /// from visibility. Visual reference is separate.
    public double AtcSimulatedDecisionHeightFt { get; set; } = 200;
    public bool AtcVisualReferenceAcquired { get; set; } = true;
    // Physical custom-request overrides (surprise round):
    // approved climb/descend/heading/speed/direct/priority/
    // emergency now fly the aircraft, not only the strip.
    public double? AtcTargetAltitudeFt { get; set; }
    public double? AtcTargetHeadingDeg { get; set; }
    public DateTime AtcHeadingUntilUtc { get; set; }
    public double? AtcTargetSpeedKt { get; set; }
    public DateTime AtcSpeedUntilUtc { get; set; }
    public int? AtcSquawkOverride { get; set; }
    public bool AtcPriority { get; set; }
    /// Custom hold en suelo: persiste hasta ATC OFF / siguiente
    /// salida; el tick ATC no lo sobrescribe (auditoría 185).
    public bool AtcCustomHold { get; set; }

    /// Limpia todo el buzón ATC (toggle OFF, reset, siguiente
    /// salida): ninguna clearance/override viejo sobrevive.
    public void ClearAtcOverrides()
    {
        lock (_sync)
        {
            AtcGroundHold = false;
            AtcCustomHold = false;
            AtcLineUpCleared = false;
            AtcTakeoffCleared = false;
            AtcLandingCleared = false;
            AtcGoAroundOrdered = false;
            AtcSpeedCapKt = null;
            AtcTargetAltitudeFt = null;
            AtcTargetHeadingDeg = null;
            AtcTargetSpeedKt = null;
            AtcSquawkOverride = null;
            AtcPriority = false;
            AtcReason = "";
        }
    }

    public bool ApplyAtcInstruction(AtcClearanceKind action,
        double? value, string? textValue,
        AtcRequestKind kind = AtcRequestKind.Unknown)
    {
        // UI escribe, pump SimConnect lee bajo _sync: mismo lock.
        lock (_sync)
        {
        var airborneEnRoute = _state is AircraftState.Climb or
            AircraftState.Cruise or AircraftState.Airborne or
            AircraftState.GoAround;
        switch (action)
        {
            case AtcClearanceKind.Climb:
            case AtcClearanceKind.Descend:
                if (!value.HasValue || !airborneEnRoute)
                    return false;
                AtcTargetAltitudeFt = Math.Clamp(
                    value.Value, _groundAltitudeFt + 500, 43000);
                _targetAlt = AtcTargetAltitudeFt.Value;
                break;
            case AtcClearanceKind.Heading:
                if (!value.HasValue || !airborneEnRoute)
                    return false;
                // Weather deviation arrives as degrees+side.
                AtcTargetHeadingDeg = textValue is "left" or "right"
                    ? NormalizeHeading(_currentHeading +
                        (textValue == "right" ? value.Value
                                              : -value.Value))
                    : NormalizeHeading(value.Value);
                AtcHeadingUntilUtc =
                    DateTime.UtcNow.AddMinutes(3);
                break;
            case AtcClearanceKind.Speed:
                if (!value.HasValue) return false;
                AtcTargetSpeedKt = Math.Clamp(value.Value, 90, 320);
                AtcSpeedCapKt = AtcTargetSpeedKt;
                // Expira: una velocidad pedida en crucero no
                // gobierna la siguiente salida.
                AtcSpeedUntilUtc = DateTime.UtcNow.AddMinutes(5);
                break;
            case AtcClearanceKind.Direct:
                // Directo a DWIND/base/final = salto a downwind
                // desde donde esté: no es un direct enroute.
                if (!airborneEnRoute ||
                    string.IsNullOrWhiteSpace(textValue) ||
                    textValue.Trim().ToUpperInvariant() is
                        "DWIND" or "BASE" or "FINAL" ||
                    _flightPlanGuidance == null ||
                    !_flightPlanGuidance.SetActiveLegByName(
                        textValue.Trim()))
                    return false;
                ActiveFlightPlanLeg = textValue.Trim()
                    .ToUpperInvariant();
                break;
            case AtcClearanceKind.Hold:
                if (_state is not (AircraftState.TaxiOut or
                        AircraftState.TaxiIn or
                        AircraftState.HoldingShort or
                        AircraftState.Parked))
                    return false;
                AtcCustomHold = true;
                AtcGroundHold = true;
                break;
            case AtcClearanceKind.Information:
                if (kind == AtcRequestKind.Emergency ||
                    value == 7700)
                {
                    AtcSquawkOverride = 7700;
                    AtcPriority = true;
                    GroundPriority = 0;
                }
                else if (kind == AtcRequestKind.Priority)
                {
                    AtcPriority = true;
                    GroundPriority = Math.Min(GroundPriority, 1);
                }
                else return false;
                break;
            default:
                return false;
        }
        _logger.LogInformation(
            "🗼 {Callsign} ejecuta instrucción ATC {Action} " +
            "{Value} {Text}", Callsign, action, value, textValue);
        return true;
        }
    }
    public bool FullPattern { get; set; }
    /// Test 193: ICAO->ICAO flight at airports other than the
    /// loaded one. Loaded-airport ATC/configuration/turnaround
    /// machinery must not hijack it (its runways/stands are the
    /// origin/destination graphs, not the loaded layout).
    public bool IsRemoteFlightPlanFlight { get; set; }
    public string OriginStand { get; set; } = "-";
    /// Arrival stand reserved for this aircraft, -1 when none.
    /// The UI owns stand bookkeeping and reads this to know who
    /// holds the stand and when it can be freed.
    public int ArrivalParkingId => _arrivalParkingId;
    /// Exact Facility parking this aircraft was spawned/reserved
    /// on (catalog/static), -1 when unknown. Jetway detection
    /// must use this before any nearest-stand guess.
    public int StandParkingId { get; set; } = -1;
    /// Assigned arrival stand pose (Facility parking), supplied
    /// by Program which owns the layout. Marshaller guidance
    /// falls back to the taxi path's final node/segment.
    public (double Lat, double Lon, double HeadingDeg)?
        ArrivalStandPose { get; set; }
    public string RouteFrom { get; set; } = "LEBL";
    public string RouteTo { get; set; } = "LEBL";
    public DateTime? DepartureTime { get; set; }
    public DateTime? ArrivalTime { get; set; }
    /// Test 176: exact SimConnect title for an FSLTL catalog
    /// test spawn. When set, no fallback title is tried: Jon
    /// asked for that aircraft, so a missing title must fail
    /// visibly instead of silently spawning a different model.
    public string? ExactSpawnTitle { get; set; }
    /// Test 179: ordered exact-title candidates (real scanned
    /// FSLTL titles for the same type/airline). Tried in order;
    /// never falls through to a different model.
    public string[]? ExactSpawnTitles { get; set; }
    /// Fired once when SimConnect confirms creation (ObjectId
    /// assigned) / when every candidate title failed. The FSLTL
    /// catalog ✓ depends on these, never on the click.
    public event Action? SpawnConfirmed;
    public event Action? SpawnFailedFinal;

    // Flight plan (FlightPlanEngine). When set, Climb/Cruise follow the
    // plan legs with fly-by sequencing and hand over to the existing
    // Downwind/Base/FinalApproach states at the DWIND leg. When null,
    // the old test behaviour (climb straight, cruise 20 s, circuit) is
    // unchanged, so TAXI/TAKEOFF/LANDING tests are not affected.
    public FlightPlan? CurrentFlightPlan { get; private set; }
    public string ActiveFlightPlanLeg { get; private set; } = "-";
    private FlightPlanGuidance? _flightPlanGuidance;

    // True while rejoining the circuit after a go-around on a flight
    // plan: the missed approach must never descend, even though the
    // DEP01 constraint (1,500 ft) is below pattern altitude.
    private bool _missedApproachRejoin;

    /// Taxi-in route at the destination airport, when the caller has
    /// loaded that airport's taxi graph. Without it, an
    /// airport-to-airport flight ends at rollout instead of reversing
    /// the origin taxi-out path on the wrong airport.
    public List<TaxiNode>? ArrivalTaxiPath { get; set; }

    /// Dynamic arrival routing supplied by the caller (it owns the
    /// airport graphs): given the rollout position/heading, return a
    /// runway-exit path to a holding/await point; then, once stopped
    /// there, return a taxi-in path to a suitable free stand plus its
    /// name. Null keeps the legacy reverse-path behaviour.
    public Func<double, double, double, List<TaxiNode>?>? RunwayExitProvider
    { get; set; }
    public Func<double, double,
        (List<TaxiNode> Path, string StandName, int ParkingId)?>?
        StandRouteProvider
    { get; set; }
    // Jon's replan rule: after vacating, if a graph point nearer
    // than the start of the route the app created offers a clearly
    // shorter coherent route to the SAME assigned stand, take it.
    // Args: lat, lon, heading, remaining route nodes, parking id.
    public Func<double, double, double, List<TaxiNode>, int,
        (List<TaxiNode> Path, string StandName, int ParkingId)?>?
        ArrivalReplanProvider
    { get; set; }
    private DateTime _awaitingStandSince;
    private (List<TaxiNode> Path, string StandName, int ParkingId)?
        _precomputedStand;
    private int _arrivalParkingId = -1;
    private int _lastReplanWaypointIndex = -1;
    private bool _exitRouteRequested;
    private DateTime _exitRouteRetryAt = DateTime.MinValue;
    private DateTime _lineUpNoEntryLogAt = DateTime.MinValue;

    public void SetFlightPlan(FlightPlan? plan)
    {
        lock (_sync)
        {
            CurrentFlightPlan = plan;
            _flightPlanGuidance = plan == null
                ? null
                : new FlightPlanGuidance(plan);
            ActiveFlightPlanLeg = plan?.Legs[0].Name ?? "-";
            _missedApproachRejoin = false;
            if (plan != null)
            {
                RouteFrom = plan.Origin.Ident;
                RouteTo = plan.Destination.Ident;
                // Approach geometry belongs to the arrival runway from
                // the start, so a go-around or an early handover never
                // uses a previous flight's approach.
                _approach = new ApproachProcedure(
                    plan.ArrivalRunway.ThresholdLatitude,
                    plan.ArrivalRunway.ThresholdLongitude,
                    plan.ArrivalRunway.HeadingDeg);
                _downwindPoint = _approach.DownwindEnd;
                _basePoint = _approach.FinalIntercept;
                _finalPoint = (plan.ArrivalRunway.ThresholdLatitude,
                               plan.ArrivalRunway.ThresholdLongitude);
            }
        }
        if (plan == null) return;
        _logger.LogInformation("🧭 Flight plan: {Summary}", plan.Summary());
        foreach (var leg in plan.Legs)
            _logger.LogInformation(
                "🧭   {Leg} ({Type}) {Lat:F4},{Lon:F4} {Alt:F0} ft {Speed:F0} kt",
                leg.Name, leg.Type, leg.Latitude, leg.Longitude,
                leg.TargetAltitudeFt, leg.TargetSpeedKts);
        if (plan.Ofp is { } ofp)
        {
            _logger.LogInformation("🧭 OFP: {Summary}", ofp.Summary());
            foreach (var row in ofp.NavLog)
                _logger.LogInformation(
                    "🧭   {Fix,-6} {Via,-6} {Stage} {Alt:F0} ft " +
                    "{Speed} TAS {Tas:F0} GS {Gs:F0} " +
                    "{Dist:F0} NM EET {Eet:hh\\:mm} FOB {Fuel:F0} kg",
                    row.Fix, row.ViaAirway, row.Stage, row.AltitudeFt,
                    row.Mach is { } mach
                        ? $"M{mach:F2}"
                        : $"{row.IndicatedAirspeedKts:F0} IAS",
                    row.TrueAirspeedKts, row.GroundSpeedKts,
                    row.CumulativeDistanceNm, row.CumulativeTime,
                    row.FuelRemainingKg);
        }
        foreach (var warning in plan.Warnings)
            _logger.LogWarning("🧭 Flight plan warning: {Warning}", warning);
    }
    private int _lastLightMask = -1;
    // Test 153 stand power sequence: GPU connects before engine
    // shutdown; APU (or ASU when the APU is inop) comes online
    // before the GPU is finally disconnected for pushback.
    private bool _enginesRunning;
    private bool _apuRunning;
    private bool _groundPowerConnected;
    private bool _shutdownAtStand;
    public bool EnginesRunning
    { get { lock (_sync) return _enginesRunning; } }
    public bool ApuRunning
    { get { lock (_sync) return _apuRunning; } }
    public bool GroundPowerConnected
    { get { lock (_sync) return _groundPowerConnected; } }
    public bool ShutdownAtStand
    { get { lock (_sync) return _shutdownAtStand; } }
    private bool _rolloutSystemsSent;
    private double _rolloutDecelKtS = 3.5; // autobrake LOW; raised on short runways
    private double _groundAltitudeFt = 14.0;
    private double _currentSpeedKts = 0;
    private double _verticalSpeedFpm = 0;
    private double _pitchRateDegPerSec = 0;
    private double _lastVelocityWrittenKts = -1;
    private DateTime _lastSurfacesWriteUtc = DateTime.MinValue;
    private DateTime _lastVelocityWriteUtc = DateTime.MinValue;
    private double _liftoffAltFt = 0;
    private DateTime _lastTakeoffLogUtc = DateTime.MinValue;

    // ---- Wind physics (all altitudes for now; later synced with sim)
    // Preset intervals set these; gusts are a stochastic process, so
    // every takeoff/landing comes out different, like real life.
    // Test 190: wind inputs are sanity-clamped at the boundary.
    // A shifted SimConnect env packet once fed ~42000 kt here and
    // every arrival went around for impossible windshear while
    // lateral drift slammed side to side across the runway.
    private double _windDirectionDeg = 270;
    private double _windSpeedKt;
    private double _windGustKt;
    public double WindDirectionDeg
    {
        get => _windDirectionDeg;
        set => _windDirectionDeg = double.IsFinite(value)
            ? ((value % 360) + 360) % 360 : 270;
    }
    public double WindSpeedKt
    {
        get => _windSpeedKt;
        set => _windSpeedKt = double.IsFinite(value)
            ? Math.Clamp(value, 0, 80) : 0;
    }
    public double WindGustKt
    {
        get => _windGustKt;
        set => _windGustKt = double.IsFinite(value)
            ? Math.Clamp(value, 0, 30) : 0; // gust increment
    }
    // Sim environment for performance (Test 146): outside air
    // temperature and QNH feed air density, so a hot/high departure
    // (Madrid 40 C, Quito 2,850 m) accelerates and climbs worse
    // than ISA sea level instead of identically.
    public double OutsideAirTempC { get; set; } = 15.0;
    public double QnhHpa { get; set; } = 1013.25;
    /// Density ratio sigma = rho/rho0 at the field: pressure
    /// altitude from elevation+QNH, density altitude from OAT vs
    /// ISA, standard-atmosphere sigma. Invalid QNH (env not yet
    /// received) falls back to ISA sea level, sigma 1.
    public double DensityRatio
    {
        get
        {
            if (QnhHpa is < 850 or > 1100) return 1.0;
            var pressureAltFt = _groundAltitudeFt +
                (1013.25 - QnhHpa) * 27.0;
            var isaTempC = 15.0 - 1.98 * pressureAltFt / 1000.0;
            var densityAltFt = pressureAltFt +
                120.0 * (OutsideAirTempC - isaTempC);
            var sigma = Math.Pow(
                Math.Max(0.0, 1.0 - 6.875e-6 * densityAltFt), 4.2561);
            return Math.Clamp(sigma, 0.55, 1.15);
        }
    }
    private readonly Random _windRandom = new();
    private double _gustDirState;     // direction wobble, degrees
    private double _crabDeg;          // heading offset into wind
    private double _windBankDeg;      // bank into wind / gust roll
    private double _windPitchDeg;     // gust pitch wobble
    private double _lastDt = 0.016;   // for smoothing in SendPositionToSim
    public double CurrentWindKt { get; private set; }
    public double HeadwindKt { get; private set; }
    public double CrosswindKt { get; private set; }
    // Emergent turbulence: 3-axis OU gusts, per-profile response
    // (wing loading / span / length), boundary-layer height profile.
    // Disturbance signals only; position writes stay as they were.
    private readonly TurbulenceEngine _turbulence = new();
    private double _headwindSlowKt;   // 5 s mean, for windshear loss
    private double _unstableTimer;    // sustained exceedance, seconds
    private double _windshearTimer;   // sustained headwind loss, seconds
    private double _flapTarget;   // 0..1
    private double _flapCurrent;  // ramped
    private bool _reverseOn;
    private bool _goAroundGearUpSent;
    private bool _goAroundFlapsUpSent;
    private double _lateralDriftM;    // sideways displacement from track

    private void UpdateWind(double dt)
    {
        // Direction wobble stays a simple OU process.
        _gustDirState += -_gustDirState * dt / 4.0 +
                         Math.Sqrt(2 * dt / 4.0) * (_windRandom.NextDouble() * 2 - 1) * 8;
        _gustDirState = Math.Clamp(_gustDirState, -25, 25);

        // Gust magnitude / vertical / lateral / roll / pitch now
        // come from the turbulence engine: Gaussian OU axes whose
        // sigma is the METAR gust increment, scaled by height and
        // by this aircraft's wing loading, span and length. Wind
        // hits hardest at liftoff and in the flare (phase gain),
        // like Jon asked; cruise is calmer.
        var heightAglFt = Math.Max(0.0, _currentAlt - GroundPlaneAltitudeFt);
        var phaseGain = _state switch
        {
            AircraftState.Takeoff or AircraftState.TakingOff =>
                _liftoffSent ? 1.25 : 0.35,
            AircraftState.Landing => 1.2,
            AircraftState.FinalApproach or AircraftState.Final => 1.1,
            AircraftState.GoAround => 1.1,
            AircraftState.Climb => 1.0,
            AircraftState.Downwind or AircraftState.Base => 0.8,
            AircraftState.Cruise or AircraftState.Airborne => 0.55,
            _ => 0.25
        };
        _turbulence.Update(dt, WindGustKt, heightAglFt,
                           _currentSpeedKts, Profile, phaseGain);
        CurrentWindKt = Math.Max(0,
            WindSpeedKt + _turbulence.LongitudinalKt);
        var rel = (WindDirectionDeg + _gustDirState - _runwayHeading) * Math.PI / 180.0;
        HeadwindKt = CurrentWindKt * Math.Cos(rel);
        CrosswindKt = CurrentWindKt * Math.Sin(rel); // + = from the right
        // Slow headwind mean: a fast drop against it is windshear.
        _headwindSlowKt += (HeadwindKt - _headwindSlowKt) *
                           (1.0 - Math.Exp(-dt / 5.0));
    }

    // VAPP wind correction: 1/3 of the steady headwind plus half
    // the gust increment, capped at 15 kt total (context doc: Vapp
    // = Vref + 5..15 for wind/gusts). The gust part is what keeps
    // a lull in the flare from dropping the aircraft short.
    private double ApproachSpeedWithWind() =>
        Profile.ApproachSpeedKts + Math.Clamp(
            Math.Max(0, WindSpeedKt * Math.Cos(
                (WindDirectionDeg - _runwayHeading) * Math.PI / 180.0)) / 3.0
            + WindGustKt * 0.5, 0, 15);
    private double _yawRateDegSec = 0;
    private double _steeringInputDeg = 0;   // nose-wheel / rudder demand
    private double _pitchRateApprox = 0;
    private double _previousPitch = 0;
    private double? _lastSimulationTimeSeconds;
    private bool _spawnOnGround = true;
    private (double Lat, double Lon, double Heading, double AltFt, bool OnGround, int SpeedKts)? _lastSpawn;
    private bool _spawnPending;
    private (double Lat, double Lon)? _runwayThreshold;
    private bool _liftoffSent;
    private bool _pendingLiftoffInit;
    private bool _pendingTouchdownInit;
    // Aim point is per type and runway (Test 132): 3 deg path
    // through this type's wheel TCH, pulled in on short runways.
    private double TouchdownAimMeters =>
        Profile.Type.AimPointMeters(_runwayLengthM);
    // PLANE ALTITUDE is the aircraft reference point, roughly 12 ft above
    // the pavement on an A320-class model with the gear down. Internal
    // altitude must include it: writing airport elevation as plane
    // altitude at liftoff teleports the aircraft down by the gear height,
    // and descending to airport elevation before touchdown buries it by
    // the same amount, so the ground snap teleports it back up.
    // Measured from the sim before takeover (planeAlt - groundAlt
    // while it rests on its gear), like the fork's gearOffset. The
    // assumed 12 ft fought the gear compression: magnet down after
    // liftoff, then a sudden release nose-up.
    private double _gearHeightFt = 5.0;
    // Local terrain under THIS aircraft (GROUND ALTITUDE, 1 Hz).
    // Airport elevation is one number; SEQM terrain varies ~60 ft
    // across the field, so a fixed ground plane floats/sinks.
    private double? _localGroundAltitudeFt;
    private double GearHeightFt => _gearHeightFt;
    /// Wheel height above the assigned threshold (DA/DH signal
    /// shared with ATC so both decide at the same point, 190).
    public double HeightAboveThresholdFt
    {
        get { lock (_sync) return _currentAlt - _gearHeightFt -
            (_thresholdElevFt ?? _groundAltitudeFt); }
    }
    /// Signed along-track from threshold: negative on final,
    /// positive past it. MAPt distance = -this (Test 190).
    public double AlongTrackMeters()
    { lock (_sync) return AlongTrackFromThreshold(); }
    private double GroundPlaneAltitudeFt => _groundAltitudeFt + _gearHeightFt;
    private bool _takenOver;
    private bool _objectInfoSubscribed;
    private DateTime _spawnedAtUtc = DateTime.MinValue;
    private double _runwayHeading = 0;
    private double _runwayLengthM = 3000;
    // Runway elevation profile (Test 132): threshold and far-end
    // elevations from Facility Data (centre altitude + slope),
    // then calibrated against GROUND ALTITUDE sampled while this
    // aircraft is actually on the runway. Sloping fields (SEQM
    // varies ~60 ft) made the airport-elevation reference float
    // the aircraft and start the flare at the wrong height.
    private double? _thresholdElevFt;
    private double? _farEndElevFt;
    private readonly Dictionary<int, (double Sum, int Count)>
        _runwayProfileBins = new();
    private bool _gate1000Checked, _gate500Checked;
    // V1/RTO (Test 133): performance computed at brake release
    // for this runway/wind/slope/load; V1 callout once per roll.
    private AircraftInstance.TakeoffPerformance? _takeoffPerf;
    private bool _v1Called, _vrCalled, _takeoffRefusedLogged;
    public AircraftInstance.TakeoffPerformance? TakeoffPerf
    { get { lock (_sync) return _takeoffPerf; } }
    private bool _gearDownCommanded;
    public double ThresholdElevationFt
    { get { lock (_sync) return _thresholdElevFt ?? _groundAltitudeFt; } }
    /// Internal radio altimeter: gear height above the ground
    /// actually below the aircraft (sampled GROUND ALTITUDE when
    /// fresh, else the runway profile / airport reference).
    public double RadioAltitudeFt
    {
        get
        {
            lock (_sync)
            {
                var below = _localGroundAltitudeFt ??
                    (_runwayThreshold.HasValue
                        ? RunwayGroundElevFt(AlongTrackFromThreshold())
                        : _groundAltitudeFt);
                return Math.Max(0.0,
                    _currentAlt - _gearHeightFt - below);
            }
        }
    }
    private double RunwayGradient =>
        _thresholdElevFt.HasValue && _farEndElevFt.HasValue &&
        _runwayLengthM > 0
            ? (_farEndElevFt.Value - _thresholdElevFt.Value) /
              3.28084 / _runwayLengthM
            : 0.0;
    /// Ground elevation (ft) at a distance along the runway:
    /// sampled profile bins when available, else the linear
    /// threshold-to-far-end slope, else airport reference.
    private double RunwayGroundElevFt(double alongM)
    {
        // Linear threshold->far-end profile is the pavement
        // (Test 192). Sampled GROUND ALTITUDE bins are only a
        // bounded correction: raw bins at EGLL read 74.9 ft on
        // a 78 ft runway (terrain mesh under the pavement) and
        // the bin-average search stepped 78->75->79 ft during
        // the roll, sinking then jacking the aircraft. Now:
        // correction clamped to +/-1.5 ft, interpolated
        // between bin centres, only from bins with >=3 samples.
        double linear;
        if (_thresholdElevFt.HasValue && _farEndElevFt.HasValue)
        {
            var t = Math.Clamp(alongM / Math.Max(1.0, _runwayLengthM),
                               0.0, 1.0);
            linear = _thresholdElevFt.Value +
                   (_farEndElevFt.Value - _thresholdElevFt.Value) * t;
        }
        else linear = _thresholdElevFt ?? _groundAltitudeFt;
        if (_runwayProfileBins.Count < 2) return linear;
        double CorrectionAt(int bin)
        {
            if (!_runwayProfileBins.TryGetValue(bin, out var v) ||
                v.Count < 3) return double.NaN;
            var centreM = bin * 100.0 + 50.0;
            var t = Math.Clamp(centreM /
                Math.Max(1.0, _runwayLengthM), 0.0, 1.0);
            var linAtBin = _thresholdElevFt.HasValue &&
                    _farEndElevFt.HasValue
                ? _thresholdElevFt.Value +
                  (_farEndElevFt.Value - _thresholdElevFt.Value) * t
                : linear;
            return Math.Clamp(v.Sum / v.Count - linAtBin,
                -1.5, 1.5);
        }
        var pos = Math.Clamp(alongM, 0, _runwayLengthM) / 100.0 - 0.5;
        var b0 = (int)Math.Floor(pos);
        var frac = pos - b0;
        var c0 = CorrectionAt(b0);
        var c1 = CorrectionAt(b0 + 1);
        if (double.IsNaN(c0) && double.IsNaN(c1)) return linear;
        if (double.IsNaN(c0)) c0 = c1;
        if (double.IsNaN(c1)) c1 = c0;
        return linear + c0 + (c1 - c0) * frac;
    }

    // ---- Oleo suspension, pure maths (Test 192) ----
    // FSLTL models are optimised statics: gear compression is
    // not simulated for a frozen SimObject, so TrafficBrain
    // integrates it. Spring-damper per type/weight: static
    // compression by weight fraction, extension as lift
    // builds on the roll, compression + damped oscillation
    // (and a real bounce when light/fast-sinking) at
    // touchdown, derotation thump in the rollout.
    private double _oleoCompressionM;
    private double _oleoVelMs;
    private double? _groundElevSmoothedFt;
    private int _bounceCount;
    private double StaticCompressionM(double weightKg)
    {
        var frac = Math.Clamp(weightKg /
            Math.Max(1.0, Profile.Type.MaxTakeoffWeightKg), 0.3, 1.0);
        var size = Math.Sqrt(Math.Max(8.0,
            Profile.Type.LengthMeters) / 37.6);
        return Math.Clamp((0.16 + 0.34 * frac) * size, 0.15, 0.75);
    }
    private void OleoStep(double dt, double targetCompressionM)
    {
        // Natural frequency drops with size (heavy gear is
        // slower); damping ratio ~0.35 = one visible settle
        // oscillation, not a pogo stick.
        var freqHz = Math.Clamp(1.15 * Math.Sqrt(37.6 /
            Math.Max(8.0, Profile.Type.LengthMeters)), 0.55, 1.6);
        var omega = 2 * Math.PI * freqHz;
        var accel = omega * omega *
                (targetCompressionM - _oleoCompressionM) -
            2 * 0.35 * omega * _oleoVelMs;
        _oleoVelMs += accel * dt;
        _oleoCompressionM = Math.Clamp(
            _oleoCompressionM + _oleoVelMs * dt, 0.0, 0.95);
    }
    /// Ground elevation with a physical rate limit: pavement
    /// can only rise/fall at gradient x groundspeed, never
    /// step. This is the "100% on the ground" lock.
    private double SmoothedRunwayGroundFt(double dt)
    {
        var target = RunwayGroundElevFt(AlongTrackFromThreshold());
        if (!_groundElevSmoothedFt.HasValue)
            _groundElevSmoothedFt = target;
        var maxRateFtS = Math.Abs(RunwayGradient) *
                _currentSpeedKts * 0.514444 * 3.28084 + 0.6;
        var delta = Math.Clamp(target - _groundElevSmoothedFt.Value,
            -maxRateFtS * dt, maxRateFtS * dt);
        _groundElevSmoothedFt += delta;
        return _groundElevSmoothedFt.Value;
    }
    private void SampleRunwayProfile()
    {
        if (!_localGroundAltitudeFt.HasValue ||
            !_runwayThreshold.HasValue) return;
        if (_state is not (AircraftState.TakingOff or
                           AircraftState.Takeoff or
                           AircraftState.Rollout or
                           AircraftState.LineUp or
                           AircraftState.HoldingShort)) return;
        var along = AlongTrackFromThreshold();
        if (along < -50 || along > _runwayLengthM + 50) return;
        // Only on the runway itself, not a parallel taxiway.
        var (refLat, refLon) = _runwayThreshold.Value;
        var east = (_currentLon - refLon) * 111320.0 *
                   Math.Cos(refLat * Math.PI / 180.0);
        var north = (_currentLat - refLat) * 111320.0;
        var hdgRad = _runwayHeading * Math.PI / 180.0;
        var cross = east * Math.Cos(hdgRad) - north * Math.Sin(hdgRad);
        if (Math.Abs(cross) > 30) return;
        var bin = (int)Math.Floor(Math.Clamp(along, 0,
            _runwayLengthM) / 100.0);
        _runwayProfileBins.TryGetValue(bin, out var cur);
        _runwayProfileBins[bin] =
            (cur.Sum + _localGroundAltitudeFt.Value, cur.Count + 1);
    }
    
    // Aircraft state
    private uint? _aircraftObjectId;
    /// Sim object id once spawned (audit 137: lets the map keep
    /// our own aircraft out of the yellow external-traffic layer).
    public uint? ObjectId { get { lock (_sync) return _aircraftObjectId; } }
    public double GroundAltitudeFt => _groundAltitudeFt;
    private AircraftState _state = AircraftState.NotSpawned;
    private DateTime _lastKinematicUpdate = DateTime.MinValue;
    private DateTime _stateEntryTime = DateTime.MinValue;
    
    // Current position & heading
    private double _currentLat = 0;
    private double _currentLon = 0;
    private double _currentAlt = 0;  // feet
    private double _currentHeading = 0;  // degrees
    // Internal attitude convention: pitch positive = nose up, bank
    // positive = right wing down. MSFS uses the opposite sign for both
    // (PLANE PITCH DEGREES negative = nose up, PLANE BANK DEGREES
    // negative = right), so signs are flipped at the write boundary in
    // SendPositionToSim. Writing internal pitch unflipped is what made
    // the aircraft pitch steeply nose-down after liftoff.
    private double _currentPitch = 0;
    private double _currentBank = 0;
    
    // Target waypoint
    private double _targetLat = 0;
    private double _targetLon = 0;
    private double _targetAlt = 0;
    private double _targetHeading = 0;
    
    // Taxi path
    private List<TaxiNode>? _taxiPath;
    private List<TaxiNode>? _lineUpPath;
    private int _lineUpIndex;
    private int _currentWaypointIndex = 0;

    // ---- Pushback / tow (Test 147) ----
    /// Ground priority: lower wins a nose-to-nose; the other
    /// aircraft is towed backwards to clear the taxiway.
    public int GroundPriority { get; set; } = 999;
    private bool _pushbackDone;
    private List<TaxiNode>? _towPath;
    private int _towIndex;
    private double _towFinalHeading;
    private double _towStartHeading;
    private double _towTotalMeters;
    private double _towDoneMeters;
    private AircraftState _towResumeState = AircraftState.TaxiOut;
    private int _towResumeWaypointIndex;
    private bool _towWaitClear;
    // Test 148: aircraft waits for the tug to couple before
    // moving, and for it to unhitch/drive clear before taxi.
    private bool _towWaitTugClear;
    private DateTime _tugWaitSinceUtc = DateTime.MinValue;
    private string _towStandName = "";
    private DateTime? _deadlockSince;
    // ---- Test 152 guidance ----
    private MarshallerCommand _marshallerCommand =
        MarshallerCommand.StraightAhead;
    private double _marshallerStopDistanceM = double.MaxValue;
    private double _marshallerLateralErrorM;
    private (double Lat, double Lon, double HeadingDeg)?
        _marshallerStand;
    private bool _followMeActive;
    private double _followMeGapM = 50;
    private double _followMeSpeedKts;
    private bool _wingwalkerHold;
    private DateTime _awaitingFollowMeSince;
    private bool _marshallerReleased;
    public bool MarshallerReleased => _marshallerReleased;
    private DateTime _yieldCooldownUntil = DateTime.MinValue;
    
    // Spawn parameters
    private int _spawnAttemptIndex = 0;
    // Incremented per Spawn: a late failure from a previous
    // spawn (despawn + respawn, same attempt index) must not
    // burn the new spawn's title.
    private int _spawnGeneration;
    // FSLTL title follows the actual type + airline of this
    // aircraft, with generic and legacy fallbacks so a missing
    // livery never blocks an operational spawn. Catalog test
    // spawns (Test 176) set ExactSpawnTitle and get no fallback.
    private string[] AircraftTitles()
    {
        if (ExactSpawnTitles is { Length: > 0 })
            return ExactSpawnTitles
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Select(t => t.Trim()).Distinct(
                    StringComparer.OrdinalIgnoreCase).ToArray();
        if (!string.IsNullOrWhiteSpace(ExactSpawnTitle))
            return new[] { ExactSpawnTitle.Trim() };
        var type = Profile.Type.IcaoType;
        var airline = Identity?.AirlineIcao ?? Profile.Type.Airline;
        var titles = new List<string>();
        if (!string.IsNullOrWhiteSpace(airline) &&
            airline.Length == 3)
            titles.Add($"FSLTL_{type}_{airline.ToUpperInvariant()}");
        titles.Add($"FSLTL_{type}_ZZZZ");
        titles.Add("FSLTL_A20N_ZZZZ");
        titles.Add("FSLTL_A20N_BAW");
        titles.Add("Asobo_Generic_Airliner_TwinEngines");
        return titles.Distinct().ToArray();
    }
    
    // Flight parameters
    private const double TAXI_SPEED_KTS = 10.0;
    private const double TAKEOFF_SPEED_KTS = 150.0;
    private const double CLIMB_SPEED_KTS = 180.0;
    private const double CRUISE_SPEED_KTS = 220.0;
    private const double APPROACH_SPEED_KTS = 138.0;  // VAPP
    private const double PATTERN_ALTITUDE_FT = 2000.0;
    private const double CRUISE_ALTITUDE_FT = 3000.0;
    private const double WAYPOINT_REACHED_METERS = 15.0;
    
    // Pattern waypoints (set during Init)
    private ApproachProcedure? _approach;
    private (double Lat, double Lon)? _departureEnd;
    private (double Lat, double Lon)? _downwindPoint;
    private (double Lat, double Lon)? _basePoint;
    private (double Lat, double Lon)? _finalPoint;
    
    // Data definitions
    private enum DataDefinition
    {
        GroundPosition = 10,
        AircraftVelocity = 11,
        AirPosition = 12,
        InitPosition = 13,
        FlapSurfaces = 14,
        ThrottleLevers = 15,
        ControlSurfaces = 16
    }
    
    // One request ID per AI-object operation, like the fork's nextReq++:
    // create, release and remove must not share an ID, or an
    // AssignedObjectId reply to release/remove would be mistaken for a
    // fresh spawn (state reset to Parked, takeover re-sent in a loop,
    // or a removed object resurrected after Despawn).
    private enum DataRequest
    {
        CreateAircraft = 100,
        ReleaseControl = 101,
        RemoveObject = 102
    }

    // Phase A (ported from LiveTraffic sim.js takeOver): release the
    // object from the sim AI and freeze it, so only we move it and the
    // sim never corrects/snaps it. This replaces the INITPOSITION
    // ground-lock fight that caused the liftoff/touchdown teleports.
    private enum ClientEvent
    {
        FreezeLatLon = 10,
        FreezeAlt = 11,
        FreezeAtt = 12,
        EngineAutoStart = 13,
        EngineAutoShutdown = 14,
        ApuStarter = 39,
        LandingLights = 22,
        StrobeLights = 23,
        BeaconLights = 24,
        NavLights = 25,
        TaxiLights = 26,
        LogoLights = 27,
        WingLights = 28,
        CabinLights = 29,
        RecognitionLights = 30,
        PanelLights = 31,
        GearSet = 20,
        FlapsSet = 21,
        GearDown = 32,
        GearUp = 33,
        SpoilersSet = 34,
        ReverseThrustToggle = 35,
        AxisAilerons = 36,
        AxisElevator = 37,
        AxisRudder = 38,
    }

    public enum AircraftLight
    {
        Nav, Beacon, Strobe, Landing, Taxi, Wing, Logo, Cabin,
        Recognition, Panel
    }

    private enum EventGroup
    {
        Highest = 1,
    }
    
    // On the ground only lat/lon/pitch/heading are written: altitude and
    // bank belong to the ground-contact model while the gear is loaded.
    // Pitch is included so rotation and flare are visible.
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi, Pack = 1)]
    private struct GroundPositionData
    {
        public double Latitude;
        public double Longitude;
        public double Pitch;
        public double Heading;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi, Pack = 1)]
    private struct AirPositionData
    {
        public double Latitude;
        public double Longitude;
        public double Altitude;      // feet
        public double Pitch;
        public double Bank;
        public double Heading;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi, Pack = 1)]
    private struct FlapSurfacesData
    {
        public double TrailingLeft;   // percent over 100
        public double TrailingRight;
        public double LeadingLeft;
        public double LeadingRight;
    }

    // AI-aircraft control surface deflections (radians, settable):
    // AILERON LEFT/RIGHT DEFLECTION, ELEVATOR DEFLECTION and RUDDER
    // DEFLECTION are the AI variants; the POSITION vars are user-only.
    // GEAR CENTER STEER ANGLE is NOT settable (MSFS 2024 SimVar docs,
    // Aircraft Brake/Landing Gear Variables): it used to be the 5th
    // datum here, so the sim rejected this write with DATA_ERROR on
    // every visual frame for every taken-over aircraft (25,444 in
    // Jon's Test 123 session). Do not re-add it; there is no settable
    // nose-wheel steer SimVar for AI aircraft.
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi, Pack = 1)]
    private struct ControlSurfacesData
    {
        public double AileronLeft;
        public double AileronRight;
        public double Elevator;
        public double Rudder;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi, Pack = 1)]
    private struct ThrottleLeversData
    {
        public double Lever1; // percent, negative = reverse
        public double Lever2;
    }
    
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi, Pack = 1)]
    private struct AircraftVelocityData
    {
        public double VelocityBodyX;   // lateral, m/s
        public double VelocityBodyY;   // vertical, m/s
        public double VelocityBodyZ;   // longitudinal (forward), m/s
    }
    
    public enum AircraftState
    {
        NotSpawned,
        Parked,
        TaxiOut,
        HoldingShort,
        Takeoff,
        TakingOff,
        Climb,
        Airborne,
        Cruise,
        Downwind,
        Base,
        Final,
        FinalApproach,
        Landing,
        Rollout,
        RunwayExit,
        AwaitingStand,
        // Test 154: stand route ready but the aircraft holds
        // at the holding/await point until the follow-me car
        // has arrived ahead of it (no ATC yet to sequence it).
        AwaitingFollowMe,
        TaxiIn,
        GoAround,
        LineUp,
        RejectedTakeoff,
        // Test 147: tug work. Pushback = moving backwards under
        // tow (gate departure, nose-to-nose yield); Towing =
        // pulled forwards to a stand (RTO / emergency recovery).
        Pushback,
        Towing,
        // Test 152: final 45 m into the stand, movement answers
        // ONLY to marshaller commands (no taxi path, no traffic
        // following, no deadlock logic).
        MarshallerGuidance,
        Complete
    }

    /// Structured marshaller signals (Test 152).
    public enum MarshallerCommand
    { StraightAhead, TurnLeft, TurnRight, SlowDown, Stop }

    public bool AutoTakeoffAfterTaxi { get; set; } = true;

    // ---- LiveTraffic JSON bridge (Phase 2) ----
    // When true, this manager is a pure logic engine: it does NOT
    // create a SimConnect object and does NOT write positions. It
    // publishes snapshots to trafficbrain-output.json and the
    // LiveTraffic fork spawns and moves the aircraft. Creating the
    // object here as well would put two aircraft in the sim.
    // Default false: direct SimConnect mode (H4/H5 tests) unchanged.
    public bool UseLiveTrafficBridge { get; set; } = false;
    public string BridgeOutputPath { get; set; } = DefaultBridgeOutputPath();

    // Solution root (folder containing TrafficBrain.sln), found by
    // walking up from the exe folder, so the JSON lands next to the
    // fork wherever the project was cloned.
    private static string DefaultBridgeOutputPath()
    {
        var dir = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "TrafficBrain.sln")))
            dir = dir.Parent;
        var root = dir?.FullName ?? AppDomain.CurrentDomain.BaseDirectory;
        return Path.Combine(root, "trafficbrain-output.json");
    }
    public string BridgeHex { get; set; } = "484001";
    public string BridgeCallsign { get; set; } = "TBR001";
    public string BridgeRegistration { get; set; } = "";
    public string BridgeTypeCode { get; set; } = "A20N";
    private DateTime _lastBridgeHeartbeatUtc = DateTime.MinValue;
    private TrafficBrainJsonExporter? _jsonExporter;
    private TrafficBrainJsonExporter JsonExporter =>
        _jsonExporter ??= new TrafficBrainJsonExporter(_logger, BridgeOutputPath);
    
    public AircraftManager(ILogger<AircraftManager> logger, SimConnectClient simConnect,
                           int requestOffset = 0)
    {
        _logger = logger;
        _simConnect = simConnect;
        _requestOffset = requestOffset;
        SubscribeObjectInfo();
    }

    // Test 146: every fleet manager subscribed in its constructor
    // and never unsubscribed, so deleted aircraft stayed alive in
    // the event's invocation list for the whole session. Despawn
    // unsubscribes; Spawn re-subscribes because the first manager
    // is reused after Reset/Despawn and still needs takeover.
    private void SubscribeObjectInfo()
    {
        if (_objectInfoSubscribed) return;
        _objectInfoSubscribed = true;
        _simConnect.ObjectInfoReceived += OnObjectInfo;
    }

    private void UnsubscribeObjectInfo()
    {
        if (!_objectInfoSubscribed) return;
        _objectInfoSubscribed = false;
        _simConnect.ObjectInfoReceived -= OnObjectInfo;
    }

    private DataRequest CreateRequest => (DataRequest)(100 + _requestOffset);
    private DataRequest ReleaseRequest => (DataRequest)(101 + _requestOffset);
    private DataRequest RemoveRequest => (DataRequest)(102 + _requestOffset);

    private void OnObjectInfo(object? sender, ObjectInfoEventArgs e)
    {
        lock (_sync)
        {
            if (!_aircraftObjectId.HasValue ||
                e.ObjectId != _aircraftObjectId.Value)
                return;
            // Keep tracking local terrain after takeover too: the
            // old early-return froze ground at the spawn point.
            if (e.GroundAltitudeFt > -1500 && e.GroundAltitudeFt < 20000)
            {
                _localGroundAltitudeFt = e.GroundAltitudeFt;
                SampleRunwayProfile();
            }
            if (_takenOver || !e.SimOnGround)
                return;
            var measured = e.PlaneAltitudeFt - e.GroundAltitudeFt;
            if (measured is > 1.5 and < 30.0)
            {
                // Proportional, not measured-7 (Test 146): the fixed
                // 7 ft only suited A320-class CG (~12 ft -> 5.07 ft,
                // the confirmed value; 0.42*12.07 = 5.07 keeps it).
                // A C172/ATR CG of 4-5 ft went negative and buried
                // the wheels; now it scales and clamps per type.
                _gearHeightFt = Math.Clamp(measured * 0.42, 1.5, 12.0);
                _groundAltitudeFt = e.GroundAltitudeFt;
                if (_state == AircraftState.Parked)
                    _currentAlt = GroundPlaneAltitudeFt;
                _logger.LogInformation(
                    "📏 Gear height measured {Gear:F2} ft (static CG {Cg:F2} ft), ground {Ground:F1} ft",
                    _gearHeightFt, e.StaticCgToGroundFt, _groundAltitudeFt);
            }
        }
        TakeOver(e.ObjectId);
    }

    private void TakeOver(uint objectId)
    {
        lock (_sync)
        {
            if (_takenOver) return;
            _takenOver = true;
            _enginesRunning = true;
            _shutdownAtStand = false;
        }
        _simConnect.Enqueue(sc =>
        {
            try
            {
                sc.AIReleaseControl(objectId, ReleaseRequest);
                foreach (var ev in new[] { ClientEvent.FreezeLatLon, ClientEvent.FreezeAlt, ClientEvent.FreezeAtt })
                    sc.TransmitClientEvent(objectId, ev, 1, EventGroup.Highest,
                        SIMCONNECT_EVENT_FLAG.GROUPID_IS_PRIORITY);
                sc.TransmitClientEvent(objectId, ClientEvent.EngineAutoStart, 0,
                    EventGroup.Highest, SIMCONNECT_EVENT_FLAG.GROUPID_IS_PRIORITY);
                _logger.LogInformation("🧊 Takeover: AI released, position frozen, ObjectID={ObjectId}", objectId);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Takeover failed");
            }
        });
    }
    
    /// P0-1: definitions/events registered on a dead SimConnect
    /// session do not exist on the next one. Program calls this
    /// on Disconnected so the next RegisterDataDefinitions (from
    /// the Connected handler) actually re-registers instead of
    /// returning early on a stale static flag.
    public static void ResetDefinitionsRegistered() =>
        _definitionGate.Reset();

    /// P0-1: the sim object died with the session. Forget its
    /// id and every per-object latch (takeover, light mask,
    /// spawn attempt) so nothing writes to a dead-session id
    /// after reconnect and a fresh spawn starts clean. The
    /// manager itself (callsign, profile, stand intent) is
    /// app-side and survives; Jon re-spawns it.
    public void OnConnectionLost()
    {
        lock (_sync)
        {
            _aircraftObjectId = null;
            _spawnPending = false;
            _lastSpawn = null;
            _state = AircraftState.NotSpawned;
            _takenOver = false;
            _lastLightMask = -1;
            _spawnAttemptIndex = 0;
            _currentSpeedKts = 0;
            _verticalSpeedFpm = 0;
            _arrivalParkingId = -1;
            _precomputedStand = null;
        }
        _simConnect.RemoveTug(TugKey);
    }

    public void RegisterDataDefinitions()
    {
        if (!_definitionGate.TryClaim(out var gateGen)) return;

        // Rollback if the queued registration is dropped
        // (queue full / dead generation) or fails before the
        // append-only definitions start; after Commit a
        // retry would duplicate fields, so no rollback.
        _simConnect.Enqueue(sc =>
        {
          try
          {
            sc.MapClientEventToSimEvent(ClientEvent.FreezeLatLon, "FREEZE_LATITUDE_LONGITUDE_SET");
            sc.MapClientEventToSimEvent(ClientEvent.FreezeAlt, "FREEZE_ALTITUDE_SET");
            sc.MapClientEventToSimEvent(ClientEvent.FreezeAtt, "FREEZE_ATTITUDE_SET");
            sc.MapClientEventToSimEvent(ClientEvent.EngineAutoStart, "ENGINE_AUTO_START");
            sc.MapClientEventToSimEvent(ClientEvent.EngineAutoShutdown, "ENGINE_AUTO_SHUTDOWN");
            sc.MapClientEventToSimEvent(ClientEvent.ApuStarter, "APU_STARTER");
            sc.MapClientEventToSimEvent(ClientEvent.LandingLights, "LANDING_LIGHTS_SET");
            sc.MapClientEventToSimEvent(ClientEvent.StrobeLights, "STROBES_SET");
            sc.MapClientEventToSimEvent(ClientEvent.BeaconLights, "BEACON_LIGHTS_SET");
            sc.MapClientEventToSimEvent(ClientEvent.NavLights, "NAV_LIGHTS_SET");
            sc.MapClientEventToSimEvent(ClientEvent.TaxiLights, "TAXI_LIGHTS_SET");
            sc.MapClientEventToSimEvent(ClientEvent.LogoLights, "LOGO_LIGHTS_SET");
            sc.MapClientEventToSimEvent(ClientEvent.WingLights, "WING_LIGHTS_SET");
            sc.MapClientEventToSimEvent(ClientEvent.CabinLights, "CABIN_LIGHTS_SET");
            sc.MapClientEventToSimEvent(ClientEvent.RecognitionLights, "RECOGNITION_LIGHTS_SET");
            sc.MapClientEventToSimEvent(ClientEvent.PanelLights, "PANEL_LIGHTS_SET");
            sc.MapClientEventToSimEvent(ClientEvent.GearSet, "GEAR_SET");
            sc.MapClientEventToSimEvent(ClientEvent.GearDown, "GEAR_DOWN");
            sc.MapClientEventToSimEvent(ClientEvent.GearUp, "GEAR_UP");
            sc.MapClientEventToSimEvent(ClientEvent.FlapsSet, "FLAPS_SET");
            sc.MapClientEventToSimEvent(ClientEvent.SpoilersSet, "SPOILERS_SET");
            sc.MapClientEventToSimEvent(ClientEvent.ReverseThrustToggle, "THROTTLE_REVERSE_THRUST_TOGGLE");
            sc.MapClientEventToSimEvent(ClientEvent.AxisAilerons, "AXIS_AILERONS_SET");
            sc.MapClientEventToSimEvent(ClientEvent.AxisElevator, "AXIS_ELEVATOR_SET");
            sc.MapClientEventToSimEvent(ClientEvent.AxisRudder, "AXIS_RUDDER_SET");
            foreach (var ev in new[] { ClientEvent.LandingLights, ClientEvent.StrobeLights,
                ClientEvent.BeaconLights, ClientEvent.NavLights, ClientEvent.TaxiLights,
                ClientEvent.LogoLights, ClientEvent.WingLights, ClientEvent.CabinLights,
                ClientEvent.RecognitionLights, ClientEvent.PanelLights,
                ClientEvent.GearSet, ClientEvent.GearDown, ClientEvent.GearUp,
                ClientEvent.FlapsSet, ClientEvent.SpoilersSet,
                ClientEvent.ReverseThrustToggle,
                ClientEvent.AxisAilerons, ClientEvent.AxisElevator,
                ClientEvent.AxisRudder })
                sc.AddClientEventToNotificationGroup(EventGroup.Highest, ev, false);
            sc.AddClientEventToNotificationGroup(EventGroup.Highest, ClientEvent.FreezeLatLon, false);
            sc.AddClientEventToNotificationGroup(EventGroup.Highest, ClientEvent.FreezeAlt, false);
            sc.AddClientEventToNotificationGroup(EventGroup.Highest, ClientEvent.FreezeAtt, false);
            sc.AddClientEventToNotificationGroup(EventGroup.Highest, ClientEvent.EngineAutoStart, false);
            sc.AddClientEventToNotificationGroup(EventGroup.Highest, ClientEvent.EngineAutoShutdown, false);
            sc.AddClientEventToNotificationGroup(EventGroup.Highest, ClientEvent.ApuStarter, false);
            sc.SetNotificationGroupPriority(EventGroup.Highest, SimConnect.SIMCONNECT_GROUP_PRIORITY_HIGHEST);

            _definitionGate.Commit(gateGen);
            sc.AddToDataDefinition(DataDefinition.GroundPosition, "PLANE LATITUDE", "degrees", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
            sc.AddToDataDefinition(DataDefinition.GroundPosition, "PLANE LONGITUDE", "degrees", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
            sc.AddToDataDefinition(DataDefinition.GroundPosition, "PLANE PITCH DEGREES", "degrees", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
            sc.AddToDataDefinition(DataDefinition.GroundPosition, "PLANE HEADING DEGREES TRUE", "degrees", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
            sc.RegisterDataDefineStruct<GroundPositionData>(DataDefinition.GroundPosition);

            sc.AddToDataDefinition(DataDefinition.AirPosition, "PLANE LATITUDE", "degrees", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
            sc.AddToDataDefinition(DataDefinition.AirPosition, "PLANE LONGITUDE", "degrees", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
            sc.AddToDataDefinition(DataDefinition.AirPosition, "PLANE ALTITUDE", "feet", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
            sc.AddToDataDefinition(DataDefinition.AirPosition, "PLANE PITCH DEGREES", "degrees", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
            sc.AddToDataDefinition(DataDefinition.AirPosition, "PLANE BANK DEGREES", "degrees", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
            sc.AddToDataDefinition(DataDefinition.AirPosition, "PLANE HEADING DEGREES TRUE", "degrees", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
            sc.RegisterDataDefineStruct<AirPositionData>(DataDefinition.AirPosition);

            sc.AddToDataDefinition(DataDefinition.AircraftVelocity, "VELOCITY BODY X", "meters per second", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
            sc.AddToDataDefinition(DataDefinition.AircraftVelocity, "VELOCITY BODY Y", "meters per second", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
            sc.AddToDataDefinition(DataDefinition.AircraftVelocity, "VELOCITY BODY Z", "meters per second", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
            sc.RegisterDataDefineStruct<AircraftVelocityData>(DataDefinition.AircraftVelocity);

            // Flap surfaces written directly: AI objects ignore the
            // flaps handle and FLAPS_* events.
            sc.AddToDataDefinition(DataDefinition.FlapSurfaces, "TRAILING EDGE FLAPS LEFT PERCENT", "percent over 100", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
            sc.AddToDataDefinition(DataDefinition.FlapSurfaces, "TRAILING EDGE FLAPS RIGHT PERCENT", "percent over 100", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
            sc.AddToDataDefinition(DataDefinition.FlapSurfaces, "LEADING EDGE FLAPS LEFT PERCENT", "percent over 100", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
            sc.AddToDataDefinition(DataDefinition.FlapSurfaces, "LEADING EDGE FLAPS RIGHT PERCENT", "percent over 100", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
            sc.RegisterDataDefineStruct<FlapSurfacesData>(DataDefinition.FlapSurfaces);

            sc.AddToDataDefinition(DataDefinition.ThrottleLevers, "GENERAL ENG THROTTLE LEVER POSITION:1", "percent", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
            sc.AddToDataDefinition(DataDefinition.ThrottleLevers, "GENERAL ENG THROTTLE LEVER POSITION:2", "percent", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
            sc.RegisterDataDefineStruct<ThrottleLeversData>(DataDefinition.ThrottleLevers);

            sc.AddToDataDefinition(DataDefinition.ControlSurfaces, "AILERON LEFT DEFLECTION", "radians", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
            sc.AddToDataDefinition(DataDefinition.ControlSurfaces, "AILERON RIGHT DEFLECTION", "radians", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
            sc.AddToDataDefinition(DataDefinition.ControlSurfaces, "ELEVATOR DEFLECTION", "radians", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
            sc.AddToDataDefinition(DataDefinition.ControlSurfaces, "RUDDER DEFLECTION", "radians", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
            sc.RegisterDataDefineStruct<ControlSurfacesData>(DataDefinition.ControlSurfaces);

            // INITPOSITION is how an AI object is switched between ground
            // and airborne: PLANE ALTITUDE writes do not break the ground
            // lock, and SIM ON GROUND is read-only. The datum name must be
            // "Initial Position" exactly as in the SDK example; registering
            // with a null name is rejected and every later write fails
            // with UNRECOGNIZED_ID.
            sc.AddToDataDefinition(DataDefinition.InitPosition, "Initial Position", null,
                                   SIMCONNECT_DATATYPE.INITPOSITION, 0.0f,
                                   SimConnect.SIMCONNECT_UNUSED);
            sc.RegisterDataDefineStruct<SIMCONNECT_DATA_INITPOSITION>(DataDefinition.InitPosition);

            _logger.LogInformation("AircraftManager data definitions registered");
          }
          catch (Exception ex)
          {
            var rolled = _definitionGate.Rollback(gateGen);
            _logger.LogError(ex,
                "Data definition registration failed; gate " +
                (rolled ? "rolled back, retry allowed"
                        : "committed, no retry until reconnect"));
          }
        }, onDropped: () =>
        {
            if (_definitionGate.Rollback(gateGen))
                _logger.LogWarning(
                    "Data definition registration dropped; " +
                    "gate rolled back, retry allowed");
        });
    }

    public void SpawnAtParking(double lat, double lon, double heading)
        => Spawn(lat, lon, heading, _groundAltitudeFt, onGround: true, speedKts: 0);

    public void Spawn(double lat, double lon, double heading, double altitudeFt, bool onGround, int speedKts)
    {
        SubscribeObjectInfo();
        string title;
        int attempt;
        int generation;
        lock (_sync)
        {
            if (_aircraftObjectId.HasValue ||
                (UseLiveTrafficBridge && _state != AircraftState.NotSpawned))
            {
                _logger.LogWarning("Spawn ignored: aircraft already exists. Despawn first.");
                return;
            }

            attempt = _spawnAttemptIndex;
            generation = ++_spawnGeneration;
            var titles = AircraftTitles();
            title = titles[Math.Min(attempt, titles.Length - 1)];
            _lastSpawn = (lat, lon, heading, altitudeFt, onGround, speedKts);
            _spawnPending = !UseLiveTrafficBridge;
            _spawnOnGround = onGround;
            _currentLat = lat;
            _currentLon = lon;
            // Phase A writes PLANE ALTITUDE every frame in every state,
            // Parked included, and that datum is the reference point
            // above the pavement. A ground spawn must therefore start
            // at ground + gear height: starting at ground altitude
            // sank the aircraft 12 ft into the pavement while Parked
            // and popped it back up when taxi/takeoff set the altitude.
            _currentAlt = onGround ? GroundPlaneAltitudeFt : altitudeFt;
            _currentHeading = NormalizeHeading(heading);
            _currentPitch = 0;
            _currentBank = 0;
            _currentSpeedKts = onGround ? 0 : speedKts;
            _verticalSpeedFpm = 0;
            _pitchRateDegPerSec = 0;
            _yawRateDegSec = 0;
            // No inherited lateral offset/crab/gust across spawns.
            _lateralDriftM = 0; _crabDeg = 0; _windBankDeg = 0;
            _windPitchDeg = 0; _gustDirState = 0;
            _headwindSlowKt = 0; _windshearTimer = 0;
            _unstableTimer = 0; _turbulence.Reset();
            _lastSurfacesWriteUtc = DateTime.MinValue;
            _liftoffSent = false;
            _oleoCompressionM = StaticCompressionM(
                Profile.TakeoffWeightKg);
            _oleoVelMs = 0; _bounceCount = 0;
            _groundElevSmoothedFt = null;
            _pendingLiftoffInit = false;
            _pendingTouchdownInit = false;
            _state = AircraftState.NotSpawned;

            if (UseLiveTrafficBridge)
            {
                // LiveTraffic owns spawn/motion; we only run the state
                // machine. Internal altitude is the reference point,
                // so a ground spawn sits at ground + gear height.
                // Spawn altitude arrives geometric; internal altitude is
                // the reference point, airborne spawns included.
                _currentAlt = onGround ? GroundPlaneAltitudeFt
                                       : altitudeFt + GearHeightFt;
                _state = onGround ? AircraftState.Parked : AircraftState.Airborne;
                _stateEntryTime = DateTime.UtcNow;
                _lastKinematicUpdate = DateTime.UtcNow;
                _lastSimulationTimeSeconds = null;
                ExportSnapshotLocked(force: true);
                _logger.LogInformation(
                    "Bridge spawn {Callsign}: {Lat:F6}, {Lon:F6}, hdg {Hdg:F0}, {State} -> {Path}",
                    BridgeCallsign, lat, lon, heading, _state, BridgeOutputPath);
                return;
            }
        }

        _simConnect.Enqueue(sc =>
        {
            try
            {
                var initPos = new SIMCONNECT_DATA_INITPOSITION
                {
                    Latitude = lat,
                    Longitude = lon,
                    Altitude = altitudeFt,
                    Pitch = 0,
                    Bank = 0,
                    Heading = heading,
                    OnGround = (uint)(onGround ? 1 : 0),
                    Airspeed = (uint)Math.Clamp(speedKts, 0, 200)
                };

                sc.AICreateNonATCAircraft(title, Callsign, initPos, CreateRequest);
                // P0-2: attribute this create's failure to THIS
                // aircraft and THIS title attempt, by SendID --
                // not to whichever aircraft is selected when the
                // exception arrives.
                _simConnect.TrackPendingCreate(sc,
                    (uint)CreateRequest,
                    $"aircraft {Callsign} '{title}'",
                    () => OnSpawnFailed(attempt, generation),
                    timeoutSeconds: 15);
                _logger.LogInformation("Spawning {Title}: {Lat:F6}, {Lon:F6}, {Alt:F0} ft, hdg {Hdg:F0}, {Ground}, {Speed} kt",
                    title, lat, lon, altitudeFt, heading, onGround ? "on ground" : "airborne", speedKts);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Spawn failed");
            }
        });
    }

    public void OnAircraftSpawned(uint objectId, uint requestId)
    {
        if (requestId == (uint)CreateRequest)
        {
            // A create that timed out, retried, and then answered
            // late must not resurrect as a second aircraft: if
            // this manager already owns an object, the late one
            // is removed, never orphaned frozen in the sim.
            lock (_sync)
            {
                if (_aircraftObjectId.HasValue &&
                    _aircraftObjectId.Value != objectId)
                {
                    _logger.LogWarning(
                        "Duplicate spawn answer for {Callsign} " +
                        "(ObjectID={ObjectId}); removing the extra",
                        Callsign, objectId);
                    _simConnect.Enqueue(sc =>
                        sc.AIRemoveObject(objectId, RemoveRequest));
                    return;
                }
                if (_aircraftObjectId.HasValue) return;
            }
            lock (_sync)
            {
                _spawnPending = false;
                _aircraftObjectId = objectId;
                _state = _spawnOnGround ? AircraftState.Parked : AircraftState.Airborne;
                _stateEntryTime = DateTime.UtcNow;
                _lastKinematicUpdate = DateTime.UtcNow;
                _lastSimulationTimeSeconds = null;
            }
            _logger.LogInformation("✅ Aircraft spawned, ObjectID={ObjectId}, State={State}", objectId, _state);
            SpawnConfirmed?.Invoke();

            lock (_sync)
            {
                _takenOver = false;
                _spawnedAtUtc = DateTime.UtcNow;
            }
            if (_spawnOnGround)
            {
                // Let the sim rest it on its gear and measure the real
                // gear height first; OnObjectInfo then takes over.
                _simConnect.RequestObjectInfo(objectId, _requestOffset);
            }
            else
            {
                TakeOver(objectId);
            }
        }
    }
    
    public void OnSpawnFailed(int attempt = -1,
        int generation = -1)
    {
        (double Lat, double Lon, double Heading, double AltFt, bool OnGround, int SpeedKts)? retry;
        lock (_sync)
        {
            // Attributed by SendID in SimConnectClient (P0-2):
            // only this aircraft's own failed create lands here.
            // A late failure for an attempt already superseded
            // by the timeout retry is consumed, never charged
            // to the retry's title.
            if (attempt >= 0 && attempt != _spawnAttemptIndex)
                return;
            if (generation >= 0 && generation != _spawnGeneration)
                return;
            if (!_spawnPending || _aircraftObjectId.HasValue) return;
            if (_spawnAttemptIndex + 1 >= AircraftTitles().Length)
            {
                _spawnPending = false;
                _logger.LogError("Spawn failed with all {Count} titles", AircraftTitles().Length);
                SpawnFailedFinal?.Invoke();
                return;
            }
            _spawnAttemptIndex++;
            retry = _lastSpawn;
        }

        _logger.LogWarning("Spawn attempt failed, retrying with {Title}...",
                           AircraftTitles()[_spawnAttemptIndex]);
        if (retry.HasValue)
        {
            var r = retry.Value;
            Spawn(r.Lat, r.Lon, r.Heading, r.AltFt, r.OnGround, r.SpeedKts);
        }
    }
    
    /// <summary>Toggle one light on the spawned aircraft (event-based,
    /// like the fork's setSystems; simvars do not stick on AI objects).</summary>
    public void SetLight(AircraftLight light, bool on) => SetLight(light, on ? 1 : 0);

    /// <summary>Level 0=off, 1=on, 2=bright/max where the light has it.</summary>
    public void SetLight(AircraftLight light, int level)
    {
        uint? objectId;
        lock (_sync) objectId = _aircraftObjectId;
        if (!objectId.HasValue)
        {
            _logger.LogWarning("SetLight {Light} ignored: no aircraft spawned", light);
            return;
        }
        var ev = light switch
        {
            AircraftLight.Nav => ClientEvent.NavLights,
            AircraftLight.Beacon => ClientEvent.BeaconLights,
            AircraftLight.Strobe => ClientEvent.StrobeLights,
            AircraftLight.Landing => ClientEvent.LandingLights,
            AircraftLight.Taxi => ClientEvent.TaxiLights,
            AircraftLight.Wing => ClientEvent.WingLights,
            AircraftLight.Logo => ClientEvent.LogoLights,
            AircraftLight.Cabin => ClientEvent.CabinLights,
            AircraftLight.Recognition => ClientEvent.RecognitionLights,
            _ => ClientEvent.PanelLights,
        };
        _simConnect.Enqueue(sc => sc.TransmitClientEvent(objectId.Value, ev,
            (uint)Math.Clamp(level, 0, 2), EventGroup.Highest, SIMCONNECT_EVENT_FLAG.GROUPID_IS_PRIORITY));
        _logger.LogInformation("💡 {Light} -> level {Level}", light, level);
    }

    private void SendSystemEvent(ClientEvent ev, uint value, string what)
    {
        uint? objectId;
        lock (_sync) objectId = _aircraftObjectId;
        if (!objectId.HasValue)
        {
            _logger.LogWarning("{What} ignored: no aircraft spawned", what);
            return;
        }
        _simConnect.Enqueue(sc => sc.TransmitClientEvent(objectId.Value, ev,
            value, EventGroup.Highest, SIMCONNECT_EVENT_FLAG.GROUPID_IS_PRIORITY));
        _logger.LogInformation("⚙ {What} -> {Value}", what, value);
    }

    /// GPU cable state, owned by GroundHandlingManager. The
    /// aircraft never shuts down before this is true.
    public void SetGroundPowerConnected(bool connected)
    {
        lock (_sync)
        {
            if (_groundPowerConnected == connected) return;
            _groundPowerConnected = connected;
        }
        _logger.LogInformation(
            "🔌 GPU {State} {Callsign}",
            connected ? "connected" : "disconnected", Callsign);
    }

    /// Marshaller stop complete + chocks + GPU connected:
    /// engines off and every external light off. Idempotent.
    /// AI models may ignore ENGINE_AUTO_SHUTDOWN; the logical
    /// state and light mask still follow the sequence.
    public void ShutdownEnginesAndLightsAtStand()
    {
        lock (_sync)
        {
            if (_shutdownAtStand) return;
            if (!_groundPowerConnected && !_marshallerReleased)
            {
                _logger.LogWarning(
                    "🔌 Shutdown refused {Callsign}: GPU not " +
                    "connected yet", Callsign);
                return;
            }
            _shutdownAtStand = true;
            _enginesRunning = false;
            _apuRunning = false;
        }
        SendSystemEvent(ClientEvent.EngineAutoShutdown, 0,
            "ENGINE_AUTO_SHUTDOWN");
        // Automatic mask covers nav/beacon/strobe/landing/
        // taxi/logo; kill the rest explicitly too.
        foreach (var light in new[]
                 {
                     AircraftLight.Wing, AircraftLight.Cabin,
                     AircraftLight.Recognition,
                     AircraftLight.Panel
                 })
            SetLight(light, false);
        _logger.LogInformation(
            "🔌 {Callsign} parked: engines off, lights off" +
            (_groundPowerConnected ? ", on GPU power"
                : " (marshaller released, GPU next)"),
            Callsign);
    }

    /// APU start before GPU disconnect / pushback.
    public void StartApu()
    {
        lock (_sync)
        {
            if (_apuRunning) return;
            _apuRunning = true;
        }
        SendSystemEvent(ClientEvent.ApuStarter, 1, "APU_STARTER");
        _logger.LogInformation(
            "🔌 APU starting {Callsign}", Callsign);
    }

    /// Engine start for departure (APU bleed normally, ASU air
    /// when the APU is inop). Beacon comes on with the start.
    public void StartEnginesForDeparture(bool viaAirStartUnit)
    {
        lock (_sync)
        {
            if (_enginesRunning && !_shutdownAtStand) return;
            _enginesRunning = true;
            _shutdownAtStand = false;
        }
        SendSystemEvent(ClientEvent.EngineAutoStart, 0,
            "ENGINE_AUTO_START");
        _logger.LogInformation(
            "🔌 Engines starting {Callsign} ({Source}), " +
            "beacon on", Callsign,
            viaAirStartUnit ? "ASU air, APU inop" : "APU bleed");
    }

    public void SetGear(bool down)
    {
        lock (_sync) _gearDownCommanded = down;
        SendSystemEvent(down ? ClientEvent.GearDown : ClientEvent.GearUp, 0,
            down ? "GEAR DOWN" : "GEAR UP");
        SendSystemEvent(ClientEvent.GearSet, down ? 1u : 0u, "GEAR_SET");
    }

    /// <summary>Flaps 0=up, 1, 2, 3, 4=full (A320 detents). Written
    /// as surface positions, ramped in the kinematics loop.</summary>
    public void SetFlaps(int detent)
    {
        lock (_sync) _flapTarget = Math.Clamp(detent, 0, 4) / 4.0;
        _logger.LogInformation("⚙ FLAPS {Detent}", detent);
    }

    /// <summary>Spoilers 0=retracted, 1=half, 2=full.</summary>
    public void SetSpoilers(int level) =>
        SendSystemEvent(ClientEvent.SpoilersSet,
            (uint)(Math.Clamp(level, 0, 2) * 16383 / 2), $"SPOILERS {level}");

    public void ToggleReverseThrust()
    {
        // Reverser nozzle simvar is not settable on AI aircraft and
        // reverse events are ignored; negative throttle lever is the
        // remaining route some models animate from.
        lock (_sync) _reverseOn = !_reverseOn;
        uint? objectId;
        lock (_sync) objectId = _aircraftObjectId;
        if (!objectId.HasValue) return;
        var lever = _reverseOn ? -25.0 : 0.0;
        _simConnect.Enqueue(sc => sc.SetDataOnSimObject(
            DataDefinition.ThrottleLevers, objectId.Value,
            SIMCONNECT_DATA_SET_FLAG.DEFAULT,
            new ThrottleLeversData { Lever1 = lever, Lever2 = lever }));
        SendSystemEvent(ClientEvent.ReverseThrustToggle, 0,
            _reverseOn ? "REVERSE ON" : "REVERSE OFF");
    }

    public List<TaxiNode>? GetTaxiPath()
    { lock (_sync) return _taxiPath?.ToList(); }
    /// Current + next taxi-graph blocks for ATC ground
    /// reservations (Test 185). Node ids come from Facility
    /// Data; no airport-specific names are invented here.
    public (string? Current, string? Next) GetAtcGroundBlocks()
    {
        lock (_sync)
        {
            if (_taxiPath == null || _taxiPath.Count == 0)
                return (null, null);
            var i = Math.Clamp(_currentWaypointIndex, 0,
                _taxiPath.Count - 1);
            var current = i > 0
                ? _taxiPath[i - 1].NodeId + ">" + _taxiPath[i].NodeId
                : _taxiPath[i].NodeId;
            var next = i + 1 < _taxiPath.Count
                ? _taxiPath[i].NodeId + ">" + _taxiPath[i + 1].NodeId
                : null;
            return (current, next);
        }
    }
    public List<TaxiNode>? GetLineUpPath()
    { lock (_sync) return _lineUpPath?.ToList(); }


    // Test 188 (Jon): the holding line is for the NOSE WHEEL,
    // not the reference datum. Driving the datum to the HSND
    // node put the nose gear metres past the line (CRJ photo).
    // Truncate a departure taxi route at the point where the
    // nose gear (profile offset ahead of datum) stops 1.2 m
    // short of the holding node, walking back along the route
    // polyline so a short final leg still works. Arrival paths
    // are assigned directly, never through here, so stand
    // parking is untouched.
    private List<TaxiNode> HoldingNoseStopPath(List<TaxiNode> path)
    {
        if (path.Count < 2) return path;
        var last = path[^1];
        var isHolding = FullPattern ||
            last.NodeType is "HSND" or "HOLD_SHORT" or
                "HOLDING_POINT";
        if (!isHolding) return path;
        var back = Profile.Type.NoseGearOffsetMeters + 1.2;
        var remaining = back;
        for (var i = path.Count - 1; i > 0; i--)
        {
            var seg = Distance(path[i - 1].Latitude,
                path[i - 1].Longitude,
                path[i].Latitude, path[i].Longitude);
            if (seg < remaining) { remaining -= seg; continue; }
            var f = seg > 0 ? (seg - remaining) / seg : 0.0;
            var stop = new TaxiNode
            {
                NodeId = last.NodeId + "-NOSESTOP",
                Latitude = path[i - 1].Latitude +
                    (path[i].Latitude - path[i - 1].Latitude) * f,
                Longitude = path[i - 1].Longitude +
                    (path[i].Longitude - path[i - 1].Longitude) * f,
                NodeType = "HOLD_NOSE_STOP"
            };
            var truncated = path.GetRange(0, i);
            truncated.Add(stop);
            _logger.LogInformation(
                "✋ {Callsign} holding {Type}: parada con rueda " +
                "de morro 1.2 m antes de la línea (offset " +
                "perfil {Offset:F1} m, datum {Back:F1} m antes " +
                "del nodo {Node})",
                Callsign, Profile.Type.IcaoType,
                Profile.Type.NoseGearOffsetMeters, back,
                last.NodeId);
            return truncated;
        }
        _logger.LogWarning(
            "✋ {Callsign} holding: ruta más corta que el " +
            "offset de morro ({Back:F1} m); sin truncar",
            Callsign, back);
        return path;
    }

    public void SetTaxiPath(List<TaxiNode> path)
    {
        _taxiPath = HoldingNoseStopPath(path);
        _currentWaypointIndex = 0;
        _pushbackDone = false;
        _logger.LogInformation("Taxi path set: {Count} waypoints", path.Count);
    }
    
    public int GetTaxiWaypointIndex()
    { lock (_sync) return _currentWaypointIndex; }

    /// Enter exclusive marshaller guidance for the last 45 m.
    /// Called by GroundHandlingManager, which owns the visual
    /// marshaller and computes the signals each frame.
    public bool TryBeginMarshallerGuidance(
        (double Lat, double Lon, double HeadingDeg)? standPose)
    {
        lock (_sync)
        {
            if (_state != AircraftState.TaxiIn) return false;
            var pose = standPose ?? ArrivalStandPose;
            if (pose == null && _taxiPath is { Count: >= 2 })
            {
                var end = _taxiPath[^1];
                var prev = _taxiPath[^2];
                pose = (end.Latitude, end.Longitude,
                    Bearing(prev.Latitude, prev.Longitude,
                        end.Latitude, end.Longitude));
            }
            if (pose == null) return false;
            var dist = Distance(_currentLat, _currentLon,
                pose.Value.Lat, pose.Value.Lon);
            if (dist > 45.0) return false;
            _marshallerStand = pose;
            _marshallerReleased = false;
            _marshallerCommand = MarshallerCommand.StraightAhead;
            _marshallerStopDistanceM = dist;
            _state = AircraftState.MarshallerGuidance;
            _stateEntryTime = DateTime.UtcNow;
            _logger.LogInformation(
                "🧍 Marshaller guidance {Callsign}: exclusive " +
                "control last {Dist:F0} m to stand {Stand} " +
                "(hdg {Hdg:F0}°)", Callsign, dist, OriginStand,
                pose.Value.HeadingDeg);
            return true;
        }
    }

    public void ApplyMarshallerCommand(MarshallerCommand command,
        double stopDistanceM, double lateralErrorM)
    {
        lock (_sync)
        {
            if (_state != AircraftState.MarshallerGuidance) return;
            if (command != _marshallerCommand)
                _logger.LogInformation(
                    "🧍 Marshaller {Callsign}: {Command} " +
                    "(stop {Dist:F1} m, lateral {Lat:F1} m)",
                    Callsign, command, stopDistanceM,
                    lateralErrorM);
            _marshallerCommand = command;
            _marshallerStopDistanceM = stopDistanceM;
            _marshallerLateralErrorM = lateralErrorM;
        }
    }

    /// Follow-me elastic separation (Test 152): GroundHandling
    /// reports the live gap/guide speed; taxi speed is capped
    /// here so the aircraft holds 45-55 m behind the car.
    public void SetFollowMeGuide(bool active, double gapM,
        double guideSpeedKts)
    {
        lock (_sync)
        {
            _followMeActive = active;
            _followMeGapM = gapM;
            _followMeSpeedKts = guideSpeedKts;
        }
    }

    /// Test 154: follow-me is in position ahead; only now may
    /// the arrival leave the holding point for its stand.
    public bool ReleaseArrivalBehindFollowMe()
    {
        lock (_sync)
        {
            if (_state != AircraftState.AwaitingFollowMe)
                return false;
            _state = AircraftState.TaxiIn;
            _stateEntryTime = DateTime.UtcNow;
            _logger.LogInformation(
                "🚗 Follow-me in position {Callsign}: leaving " +
                "holding point behind it to stand {Stand} " +
                "(overtaking forbidden)", Callsign, OriginStand);
            return true;
        }
    }

    /// Test 154: marshaller crossed wands and left. Engines/
    /// lights may stop and ground handling may begin.
    public void MarkMarshallerReleased()
    {
        lock (_sync)
        {
            if (_marshallerReleased) return;
            _marshallerReleased = true;
        }
        _logger.LogInformation(
            "🧍 Marshaller released {Callsign}: shutdown + " +
            "ground handling may begin", Callsign);
    }

    /// Wingwalker obstacle stop during pushback/tow.
    public void SetWingwalkerHold(bool hold)
    {
        lock (_sync)
        {
            if (_wingwalkerHold == hold) return;
            _wingwalkerHold = hold;
            _logger.LogWarning(
                "🧍 Wingwalkers {Callsign}: {State}",
                Callsign, hold
                    ? "STOP - obstacle within 15 m of wingtip"
                    : "clear, pushback resumes");
        }
    }

    // Exclusive marshaller movement: no _taxiPath following, no
    // traffic/deadlock checks, speed/heading only from signals.
    private void UpdateMarshallerGuidance(double dt)
    {
        if (_marshallerStand is not { } stand)
        {
            _currentSpeedKts = Approach(_currentSpeedKts, 0,
                2.0 * dt);
            return;
        }
        var stop = _marshallerStopDistanceM;
        if (_marshallerCommand == MarshallerCommand.Stop ||
            stop <= 0.25)
        {
            _currentSpeedKts = Approach(_currentSpeedKts, 0,
                2.0 * dt);
            _yawRateDegSec = 0;
            if (_currentSpeedKts < 0.25)
            {
                _currentSpeedKts = 0;
                _currentHeading = NormalizeHeading(
                    stand.HeadingDeg);
                _state = AircraftState.Complete;
                _stateEntryTime = DateTime.UtcNow;
                ArrivalTime = DateTime.Now;
                _logger.LogInformation(
                    "🧍 Marshaller STOP {Callsign}: chocks/brakes " +
                    "at stand {Stand}, cycle complete",
                    Callsign, OriginStand);
            }
            return;
        }
        // Correction towards the stand axis: lateral error right
        // of axis -> turn left, and vice versa. The command
        // gates how much correction is allowed.
        // Test 159: centre on the stand axis, not just roughly
        // parallel to it (Jon: un poco mas centrado).
        var correction = Math.Clamp(
            -_marshallerLateralErrorM * 2.5, -25, 25);
        var desired = _marshallerCommand switch
        {
            MarshallerCommand.TurnLeft =>
                stand.HeadingDeg + Math.Min(correction, -4),
            MarshallerCommand.TurnRight =>
                stand.HeadingDeg + Math.Max(correction, 4),
            _ => stand.HeadingDeg + correction * 0.4
        };
        var speed = _marshallerCommand ==
                MarshallerCommand.SlowDown || stop < 10
            ? Math.Min(1.5, Math.Max(0.7, stop * 0.25))
            : Math.Min(4.5,
                Math.Max(1.2, StopSpeedCapKts(stop)));
        // Progressive speed/yaw, integrated along heading.
        _currentSpeedKts = Approach(_currentSpeedKts, speed,
            (_currentSpeedKts < speed ? 0.8 : 1.3) * dt);
        var err = WrapAngle(desired - _currentHeading);
        _steeringInputDeg = Math.Clamp(err * 1.6, -65, 65);
        var speedMs = _currentSpeedKts * 0.514444;
        var maxYaw = Math.Clamp(
            Math.Max(speedMs, 0.7) / 25.0 * 180.0 / Math.PI,
            2.0, 7.0);
        var wantYaw = Math.Clamp(err * 0.8, -maxYaw, maxYaw);
        _yawRateDegSec = Approach(_yawRateDegSec, wantYaw,
            5.0 * dt);
        _currentHeading = NormalizeHeading(
            _currentHeading + _yawRateDegSec * dt);
        MoveAlongHeading(dt, applyWind: false);
        _currentBank = 0;
        _currentAlt = GroundPlaneAltitudeFt;
        _verticalSpeedFpm = 0;
    }

    public void SetLineUpPath(List<TaxiNode>? path)
    {
        lock (_sync)
        {
            _lineUpPath = path is { Count: >= 2 } ? path : null;
            _lineUpIndex = 1;
        }
    }

    // Test 151: follow the line-up SEGMENT, not its end node.
    // Chasing sparse graph nodes with pure pursuit cut the
    // painted entry curve and drove a diagonal across the
    // grass to the runway (Jon's G4 screenshot): the yellow
    // line was the graph, the aircraft was not on it. Project
    // onto the current segment and steer to a lookahead point
    // ON that segment, so the driven path is the drawn path.
    private void FollowLineUpPath(double dt)
    {
        var path = _lineUpPath!;
        while (_lineUpIndex < path.Count)
        {
            var a = path[_lineUpIndex - 1];
            var b = path[_lineUpIndex];
            var (along, segLen) = SegmentProjectionMeters(
                a.Latitude, a.Longitude, b.Latitude, b.Longitude);
            var dEnd = Distance(_currentLat, _currentLon,
                b.Latitude, b.Longitude);
            // Test 188: tight capture so corners of the entry
            // arc are driven, not cut by a 6 m shortcut.
            if (dEnd < 2.0 || along >= segLen - 0.75)
            { _lineUpIndex++; continue; }
            break;
        }
        if (_lineUpIndex >= path.Count) return;
        var from = path[_lineUpIndex - 1];
        var to = path[_lineUpIndex];
        var (projAlong, segLength) = SegmentProjectionMeters(
            from.Latitude, from.Longitude,
            to.Latitude, to.Longitude);
        // Lookahead grows a little with speed but never leaves
        // the segment: at the corner it sits on the corner.
        // Test 188: short lookahead stays on the arc; the old
        // 12-24 m lookahead chorded across the entry curve.
        var lookahead = Math.Clamp(
            5.0 + _currentSpeedKts * 0.6, 6.0, 11.0);
        var targetAlong = Math.Min(segLength,
            Math.Max(projAlong, 0.0) + lookahead);
        var f = segLength > 0 ? targetAlong / segLength : 1.0;
        var targetLat = from.Latitude +
            (to.Latitude - from.Latitude) * f;
        var targetLon = from.Longitude +
            (to.Longitude - from.Longitude) * f;
        var bearing = Bearing(_currentLat, _currentLon,
            targetLat, targetLon);
        var err = WrapAngle(bearing - _currentHeading);
        if (Math.Abs(err) > 60)
        {
            _currentSpeedKts = Approach(_currentSpeedKts, 0, 2.0 * dt);
            _currentHeading = NormalizeHeading(_currentHeading +
                Math.Clamp(err, -8 * dt, 8 * dt));
            return;
        }
        var remaining = RemainingPathMeters(path, _lineUpIndex);
        var turnCap = Math.Abs(err) > 25.0 ? 4.0
            : Math.Abs(err) > 12.0 ? 6.0 : 10.0;
        var speed = Math.Min(
            Math.Min(Profile.Type.TaxiSpeedKts, turnCap),
            Math.Max(StopSpeedCapKts(remaining), 3.0));
        MoveToward(targetLat, targetLon, bearing,
            Math.Min(speed, TaxiSpeedForTurn(bearing)), dt,
            onGround: true);
    }

    // Along-track metres of the aircraft projected on segment
    // A->B (can be negative / past B), plus the segment length.
    private (double Along, double Length) SegmentProjectionMeters(
        double aLat, double aLon, double bLat, double bLon)
    {
        var cosLat = Math.Cos(aLat * Math.PI / 180.0);
        var bx = (bLon - aLon) * 111320.0 * cosLat;
        var by = (bLat - aLat) * 111320.0;
        var px = (_currentLon - aLon) * 111320.0 * cosLat;
        var py = (_currentLat - aLat) * 111320.0;
        var len = Math.Sqrt(bx * bx + by * by);
        if (len < 0.01) return (0.0, 0.0);
        return ((px * bx + py * by) / len, len);
    }

    // Metres still to drive from the aircraft through
    // path[fromIndex..] to the final node.
    private double RemainingPathMeters(
        List<TaxiNode> path, int fromIndex)
    {
        if (fromIndex >= path.Count) return 0.0;
        var total = Distance(_currentLat, _currentLon,
            path[fromIndex].Latitude, path[fromIndex].Longitude);
        for (var i = fromIndex; i + 1 < path.Count; i++)
            total += Distance(path[i].Latitude, path[i].Longitude,
                path[i + 1].Latitude, path[i + 1].Longitude);
        return total;
    }

    // Test 151: progressive braking to a stop point. Speed cap
    // from constant comfortable deceleration (0.32 m/s2, about
    // 0.6 kt/s): v = sqrt(2*a*d). At 10 kt the cap starts
    // biting ~41 m out and eases to a creep at the stop line,
    // instead of taxi speed until the node and then 0.
    private static double StopSpeedCapKts(double distanceMeters)
    {
        var d = Math.Max(distanceMeters - 2.0, 0.0);
        var cap = Math.Sqrt(2.0 * 0.32 * d) / 0.514444;
        // Creep so the last metres still close instead of
        // asymptoting short of the stand / holding point.
        return distanceMeters > 4.0 ? Math.Max(cap, 1.5) : cap;
    }

    public void SetRunwayEnd(double lat, double lon)
    {
        _departureEnd = (lat, lon);
        _logger.LogInformation("Departure runway end: {Lat:F6}, {Lon:F6}", lat, lon);
    }
    
    /// After a completed arrival + static turnaround, arm the
    /// next departure from the same stand with a fresh taxi
    /// route to the holding point. Program owns the graph and
    /// supplies the route; kinematics/state stay here.
    public bool PrepareNextDeparture(List<TaxiNode> taxiPath,
        List<TaxiNode> lineUpPath)
    {
        lock (_sync)
        {
            // Solo en suelo y parado: un Complete en pista o a
            // 2.000 ft (go-around sin patrón) no arma salida.
            if (_state != AircraftState.Complete ||
                taxiPath.Count < 2 ||
                _currentSpeedKts > 1 ||
                _currentAlt > GroundPlaneAltitudeFt + 50)
                return false;
            _taxiPath = HoldingNoseStopPath(taxiPath);
            _lineUpPath = lineUpPath is { Count: >= 2 }
                ? lineUpPath : null;
            // Sin esto la siguiente salida despegaba desde el
            // holding (índice viejo al final de la ruta).
            _lineUpIndex = 1;
            _currentWaypointIndex = 0;
            // Plan viejo con leg DWIND mandaba a downwind a
            // 200 ft tras despegar: fuera plan y overrides.
            CurrentFlightPlan = null;
            _flightPlanGuidance = null;
            ActiveFlightPlanLeg = "-";
            _missedApproachRejoin = false;
            _approach = null;
            _downwindPoint = null;
            _basePoint = null;
            AtcGroundHold = false;
            AtcCustomHold = false;
            AtcLineUpCleared = false;
            AtcTakeoffCleared = false;
            AtcLandingCleared = false;
            AtcGoAroundOrdered = false;
            AtcSpeedCapKt = null;
            AtcTargetAltitudeFt = null;
            AtcTargetHeadingDeg = null;
            AtcTargetSpeedKt = null;
            AtcSquawkOverride = null;
            AtcPriority = false;
            _pushbackDone = false;
            _shutdownAtStand = false;
            _marshallerReleased = false;
            FullPattern = true;
            _state = AircraftState.Parked;
            _stateEntryTime = DateTime.UtcNow;
            _logger.LogInformation(
                "🗼 {Callsign} listo para siguiente salida " +
                "({Count} nodos taxi)", Callsign, taxiPath.Count);
            return true;
        }
    }

    public void StartTaxiOut()
    {
        lock (_sync)
        {
            if (_state != AircraftState.Parked || _taxiPath == null ||
                _taxiPath.Count == 0)
                return;
            // Test 147: a nose-in gate aircraft cannot turn out
            // through the terminal. If the taxi route leaves
            // roughly behind the nose, the tug pushes it back
            // along the lead-out line first, swinging the nose
            // onto the taxi direction; confirmed taxi then runs
            // unchanged from that node. Nose-out stands (route
            // ahead of the nose) taxi straight out as before.
            if (!_pushbackDone && _taxiPath.Count >= 2)
            {
                var leadBearing = Bearing(_currentLat, _currentLon,
                    _taxiPath[1].Latitude, _taxiPath[1].Longitude);
                var rel = Math.Abs(WrapAngle(
                    leadBearing - _currentHeading));
                if (rel > 90.0)
                {
                    BeginPushbackLocked();
                    return;
                }
                _logger.LogInformation(
                    "🚜 Nose-out stand: no pushback needed");
            }
            _pushbackDone = true;
            _state = AircraftState.TaxiOut;
            _stateEntryTime = DateTime.UtcNow;
            _currentWaypointIndex = 0;
            _logger.LogInformation("▶ State: TaxiOut");
        }
    }

    // Caller holds _sync. Build the reverse tow along the first
    // ~70 m of the taxi route (interpolating a sparse segment),
    // ending nose-aligned with the route direction there.
    private void BeginPushbackLocked()
    {
        var path = _taxiPath!;
        var tow = new List<TaxiNode>();
        var travelled = 0.0;
        var prevLat = _currentLat;
        var prevLon = _currentLon;
        var endIndex = 1;
        for (var i = 1; i < path.Count; i++)
        {
            var seg = Distance(prevLat, prevLon,
                path[i].Latitude, path[i].Longitude);
            if (travelled + seg >= 70.0 && seg > 0)
            {
                var f = (70.0 - travelled) / seg;
                tow.Add(new TaxiNode
                {
                    NodeId = "PB-END",
                    Latitude = prevLat +
                        (path[i].Latitude - prevLat) * f,
                    Longitude = prevLon +
                        (path[i].Longitude - prevLon) * f,
                    NodeType = "TAXI"
                });
                endIndex = i;
                travelled = 70.0;
                break;
            }
            tow.Add(path[i]);
            travelled += seg;
            prevLat = path[i].Latitude;
            prevLon = path[i].Longitude;
            endIndex = i;
            if (travelled >= 70.0) break;
        }
        if (tow.Count == 0 || travelled < 15.0)
        {
            // Route too short to push: fall back to plain taxi.
            _pushbackDone = true;
            _state = AircraftState.TaxiOut;
            _stateEntryTime = DateTime.UtcNow;
            _currentWaypointIndex = 0;
            return;
        }
        var next = path[Math.Min(endIndex + 1, path.Count - 1)];
        _towFinalHeading = Bearing(tow[^1].Latitude,
            tow[^1].Longitude, next.Latitude, next.Longitude);
        _towPath = tow;
        _towIndex = 0;
        _towStartHeading = _currentHeading;
        _towTotalMeters = travelled;
        _towDoneMeters = 0;
        _towResumeState = AircraftState.TaxiOut;
        _towResumeWaypointIndex = endIndex;
        _towWaitClear = false;
        _state = AircraftState.Pushback;
        _stateEntryTime = DateTime.UtcNow;
        _logger.LogInformation(
            "🚜 PUSHBACK {Callsign}: {Meters:F0} m back, nose " +
            "{From:F0}° -> {To:F0}° onto taxi route",
            Callsign, travelled, _towStartHeading,
            _towFinalHeading);
        DispatchTugLocked();
    }

    /// Tow a stopped aircraft (RTO / emergency) forwards along
    /// a taxi route to a remote stand, clearing the runway
    /// instead of despawning it. Path from the caller, which
    /// owns the graph and stand allocation.
    public bool StartTowToStand(List<TaxiNode> path,
                                string standName)
    {
        lock (_sync)
        {
            if (_state is not (AircraftState.Complete or
                    AircraftState.Parked or
                    AircraftState.HoldingShort) ||
                path.Count < 2)
            {
                _logger.LogWarning(
                    "🚜 Tow ignored in state {State}", _state);
                return false;
            }
            _towPath = path;
            _towIndex = 0;
            _towStandName = standName;
            _towWaitClear = false;
            _currentSpeedKts = 0;
            _state = AircraftState.Towing;
            _stateEntryTime = DateTime.UtcNow;
            _logger.LogInformation(
                "🚜 TOW {Callsign} to {Stand} ({Count} nodes)",
                Callsign, standName, path.Count);
            DispatchTugLocked();
            return true;
        }
    }

    private bool _tugNeverCoupledLogged;
    private string TugKey => Callsign + "-" + _requestOffset;

    private void DispatchTugLocked()
    {
        if (UseLiveTrafficBridge) return;
        // The tug drives itself to the nose gear and couples
        // (Test 148); if no tug title exists in this sim the
        // pushback still moves (invisible tug, logged).
        _tugWaitSinceUtc = DateTime.UtcNow;
        _tugNeverCoupledLogged = false;
        _towWaitTugClear = false;
        _simConnect.DispatchTug(TugKey, _currentLat, _currentLon,
            _groundAltitudeFt, _currentHeading,
            Profile.Type.NoseGearOffsetMeters,
            Profile.Type.IcaoType, () =>
            {
                lock (_sync)
                    return (_currentLat, _currentLon,
                        _currentHeading,
                        _state is AircraftState.Pushback or
                            AircraftState.Towing);
            }, airlineIcao: Callsign.Length >= 3
                ? Callsign[..3] : null,
            cargo: Profile.Type.Role ==
                AircraftRole.CargoAirliner,
            aircraftWeightLb:
                (Profile.Type.OperatingEmptyWeightKg +
                 Profile.Load.PayloadKg +
                 Profile.Load.FuelKg) * 2.20462);
    }

    // Unhitch + withdraw (aircraft waits for TugClear where
    // it is about to taxi). Despawn removes immediately.
    private void ReleaseTugLocked() =>
        _simConnect.ReleaseTug(TugKey);

    private int _tugRedispatches;
    private bool TugReadyLocked()
    {
        // Test 195: pushback NEVER moves without a coupled tug
        // (review: "el avión sigue sin él"). The old 75 s timer
        // proceeded invisibly; approach+coupling legitimately
        // takes longer after title retries. A failed tug is
        // re-dispatched (fresh titles/approach) up to twice,
        // then pushback holds honestly and logs once.
        var (exists, coupled, failed) =
            _simConnect.TugStatus(TugKey);
        if (GroundLogic.PushbackMayStart(
                UseLiveTrafficBridge, exists, coupled, failed))
        {
            _tugRedispatches = 0;
            return true;
        }
        if (failed && _tugRedispatches < 2)
        {
            _tugRedispatches++;
            _logger.LogWarning(
                "🚜 {Callsign}: tug failed, re-dispatch " +
                "{Attempt}/2", Callsign, _tugRedispatches);
            DispatchTugLocked();
            return false;
        }
        if (!_tugNeverCoupledLogged &&
            (DateTime.UtcNow - _tugWaitSinceUtc)
                .TotalSeconds > 120)
        {
            _tugNeverCoupledLogged = true;
            _logger.LogError(
                "🚜 {Callsign}: tug not coupled after 120 s " +
                "(exists={Exists} failed={Failed}); pushback " +
                "HELD, aircraft will not move without tug",
                Callsign, exists, failed);
        }
        return false;
    }

    // Reverse tow movement shared by gate pushback and the
    // nose-to-nose yield: translate backwards along the tow
    // path at walking pace while the nose swings to the final
    // heading in proportion to distance covered.
    private void UpdatePushback(double dt)
    {
        if (_towWaitTugClear)
        {
            _currentSpeedKts = 0;
            if (_simConnect.TugClear(TugKey) ||
                (DateTime.UtcNow - _tugWaitSinceUtc)
                    .TotalSeconds > 30)
            {
                _towWaitTugClear = false;
                _pushbackDone = true;
                _currentWaypointIndex = _towResumeWaypointIndex;
                _state = _towResumeState;
                _stateEntryTime = DateTime.UtcNow;
                _logger.LogInformation(
                    "🚜 {Callsign}: tug clear, resuming {State}",
                    Callsign, _state);
            }
            return;
        }
        if (_towWaitClear)
        {
            _currentSpeedKts = 0;
            // Yield complete once the other aircraft has passed
            // (nothing head-on within 90 m any more).
            var blocked = _traffic.Any(t =>
                t.State is AircraftState.TaxiOut or
                    AircraftState.TaxiIn &&
                Distance(_currentLat, _currentLon, t.Lat, t.Lon)
                    < 60.0);
            if (!blocked)
            {
                _towWaitClear = false;
                _towWaitTugClear = true;
                _tugWaitSinceUtc = DateTime.UtcNow;
                ReleaseTugLocked();
                _logger.LogInformation(
                    "🚜 {Callsign} clear of traffic, tug " +
                    "unhitching", Callsign);
            }
            return;
        }
        if (!TugReadyLocked())
        {
            _currentSpeedKts = 0;
            return;
        }
        if (_wingwalkerHold)
        {
            // Wingwalker stop signal: tug holds position until
            // the wingtip obstacle clears (Test 152).
            _currentSpeedKts = Approach(_currentSpeedKts, 0,
                2.0 * dt);
            return;
        }
        if (_towPath == null || _towIndex >= _towPath.Count)
        {
            FinishPushbackLocked();
            return;
        }
        var target = _towPath[_towIndex];
        var dist = Distance(_currentLat, _currentLon,
            target.Latitude, target.Longitude);
        if (dist < 1.5)
        {
            _towIndex++;
            return;
        }
        var remaining = Math.Max(0.0,
            _towTotalMeters - _towDoneMeters);
        // ~3 kt pushback, easing to a stop at the end.
        var wantKts = Math.Min(3.0,
            Math.Sqrt(2 * 0.25 * remaining) / 0.514444);
        _currentSpeedKts = Approach(_currentSpeedKts, wantKts,
            1.5 * dt);
        var step = Math.Min(dist,
            _currentSpeedKts * 0.514444 * dt);
        if (step > 0)
        {
            _currentLat += (target.Latitude - _currentLat) *
                step / dist;
            _currentLon += (target.Longitude - _currentLon) *
                step / dist;
            _towDoneMeters += step;
        }
        var frac = _towTotalMeters > 0
            ? Math.Clamp(_towDoneMeters / _towTotalMeters, 0, 1)
            : 1.0;
        // Ease the swing: slow at both ends, like a real tug
        // turning the nose gear.
        var eased = frac * frac * (3 - 2 * frac);
        var swing = WrapAngle(_towFinalHeading - _towStartHeading);
        _currentHeading = NormalizeHeading(
            _towStartHeading + swing * eased);
        _steeringInputDeg = Math.Clamp(swing * 0.5, -65, 65);
        _yawRateDegSec = 0;
        _currentAlt = GroundPlaneAltitudeFt;
        _verticalSpeedFpm = 0;
        if (_towIndex >= _towPath.Count - 1 && dist < 2.0)
            FinishPushbackLocked();
    }

    private void FinishPushbackLocked()
    {
        _currentSpeedKts = 0;
        _currentHeading = _towFinalHeading;
        _steeringInputDeg = 0;
        if (_deadlockYielding && !_towWaitClear)
        {
            // Nose-to-nose yield: stay put (tug attached) until
            // the priority aircraft has gone past.
            _towWaitClear = true;
            _deadlockYielding = false;
            _logger.LogInformation(
                "🚜 {Callsign} yielded, waiting for traffic to pass",
                Callsign);
            return;
        }
        _towWaitTugClear = true;
        _tugWaitSinceUtc = DateTime.UtcNow;
        ReleaseTugLocked();
        _logger.LogInformation(
            "🚜 Pushback complete {Callsign}: nose {Hdg:F0}°, " +
            "waiting for tug to unhitch and clear",
            Callsign, _currentHeading);
    }

    private bool _deadlockYielding;

    // Forward tow to a stand at walking pace, nose following
    // the route like taxi but without engine taxi logic.
    private void UpdateTowing(double dt)
    {
        if (_wingwalkerHold)
        {
            _currentSpeedKts = Approach(_currentSpeedKts, 0,
                2.0 * dt);
            return;
        }
        if (!TugReadyLocked())
        {
            _currentSpeedKts = 0;
            return;
        }
        if (_towPath == null || _towIndex >= _towPath.Count)
        {
            FinishTowLocked();
            return;
        }
        var target = _towPath[_towIndex];
        var dist = Distance(_currentLat, _currentLon,
            target.Latitude, target.Longitude);
        if (dist < 8.0)
        {
            _towIndex++;
            return;
        }
        var bearing = Bearing(_currentLat, _currentLon,
            target.Latitude, target.Longitude);
        MoveWithDesiredHeading(bearing, 5.0, dt, onGround: true);
    }

    private void FinishTowLocked()
    {
        _currentSpeedKts = 0;
        OriginStand = _towStandName;
        _state = AircraftState.Complete;
        _stateEntryTime = DateTime.UtcNow;
        ReleaseTugLocked();
        _logger.LogInformation(
            "🚜 Tow complete {Callsign}: parked at {Stand}, " +
            "runway/taxiway clear", Callsign, _towStandName);
    }

    /// Configuration change for an airborne arrival: axis,
    /// assigned designator AND flight plan move together.
    /// Updating only the axis left Cruise guidance flying
    /// the old DWIND/FINAL and TransitionToDownwind then
    /// restored the old runway (stale plan, ChatGPT P0).
    public void ReassignArrivalRunway(
        string name, double thresholdLat, double thresholdLon,
        double heading, double lengthM,
        double thresholdElevFt = double.NaN,
        double farEndElevFt = double.NaN)
    {
        int activeIndex;
        lock (_sync)
        {
            activeIndex = _flightPlanGuidance?
                .ActiveLegIndex ?? 0;
            if (CurrentFlightPlan != null)
            {
                CurrentFlightPlan =
                    CurrentFlightPlan.WithArrivalRunway(
                        new FlightPlanRunway(name,
                            thresholdLat, thresholdLon,
                            heading, lengthM,
                            thresholdElevFt, farEndElevFt));
                _flightPlanGuidance =
                    new FlightPlanGuidance(CurrentFlightPlan);
                // Preserved departure/en-route legs keep
                // their index; an index that pointed into
                // the rebuilt arrival side clamps onto
                // ARR01/DWIND instead of restarting.
                _flightPlanGuidance.RestoreActiveLeg(
                    activeIndex, _currentLat, _currentLon);
                ActiveFlightPlanLeg =
                    _flightPlanGuidance.ActiveLeg.Name;
                _approach = new ApproachProcedure(
                    thresholdLat, thresholdLon, heading);
                _downwindPoint = _approach.DownwindEnd;
                _basePoint = _approach.FinalIntercept;
                _finalPoint = (thresholdLat, thresholdLon);
                if (_state is AircraftState.Downwind or
                        AircraftState.Base)
                {
                    var pt = _state == AircraftState.Downwind
                        ? _downwindPoint : _basePoint;
                    if (pt.HasValue)
                    {
                        _targetLat = pt.Value.Lat;
                        _targetLon = pt.Value.Lon;
                    }
                }
            }
            AssignedRunway = name;
        }
        SetRunwayAxis(thresholdLat, thresholdLon, heading,
            lengthM, thresholdElevFt, farEndElevFt);
        _logger.LogInformation(
            "🧭 {C} llegada reasignada RWY {R}: plan " +
            "reconstruido, leg activo {L}",
            Callsign, name, ActiveFlightPlanLeg);
    }

    public void SetRunwayAxis(double thresholdLat, double thresholdLon,
                              double heading, double lengthM = 3000,
                              double thresholdElevFt = double.NaN,
                              double farEndElevFt = double.NaN)
    {
        lock (_sync)
        {
            var sameRunway = _runwayThreshold.HasValue &&
                Math.Abs(_runwayThreshold.Value.Lat - thresholdLat) < 1e-6 &&
                Math.Abs(_runwayThreshold.Value.Lon - thresholdLon) < 1e-6;
            _runwayThreshold = (thresholdLat, thresholdLon);
            _runwayHeading = NormalizeHeading(heading);
            _runwayLengthM = lengthM > 0 ? lengthM : 3000;
            _departureEnd = (thresholdLat, thresholdLon);
            if (!double.IsNaN(thresholdElevFt))
                _thresholdElevFt = thresholdElevFt;
            if (!double.IsNaN(farEndElevFt))
                _farEndElevFt = farEndElevFt;
            if (!sameRunway) _runwayProfileBins.Clear();
            _gate1000Checked = _gate500Checked = false;
            _takeoffRefusedLogged = false;
        }
        _logger.LogInformation(
            "Runway axis set: threshold ({Lat:F6}, {Lon:F6}), hdg {Hdg:F1}, " +
            "thr elev {Thr:F0} ft, far elev {Far:F0} ft, gradient {Grad:P2}",
            thresholdLat, thresholdLon, heading,
            _thresholdElevFt ?? _groundAltitudeFt,
            _farEndElevFt ?? _groundAltitudeFt, RunwayGradient);
    }

    public void StartTakeoff()
    {
        lock (_sync)
        {
            if (_state != AircraftState.Parked && _state != AircraftState.HoldingShort &&
                _state != AircraftState.LineUp)
            {
                _logger.LogWarning("StartTakeoff ignored in state {State}", _state);
                return;
            }

            if (!_runwayThreshold.HasValue)
            {
                _runwayThreshold = (_currentLat, _currentLon);
                _runwayHeading = _currentHeading;
            }

            // V1/VR/V2 for this type, load, wind, slope and the
            // runway actually ahead (Facility gives no ASDA/TORA,
            // so physical length from the start point is used).
            var headwind = WindSpeedKt * Math.Cos(
                (WindDirectionDeg - _runwayHeading) *
                Math.PI / 180.0);
            var available = Math.Max(0.0,
                _runwayLengthM - AlongTrackFromThreshold());
            _takeoffPerf = Profile.ComputeTakeoffPerformance(
                available, headwind, RunwayGradient);
            if (!_takeoffPerf.Sufficient)
            {
                if (!_takeoffRefusedLogged)
                {
                    _takeoffRefusedLogged = true;
                    _logger.LogWarning(
                        "⛔ TAKEOFF REFUSED: runway insufficient " +
                        "({Note}); avail {Avail:F0} m, accel-go " +
                        "{Go:F0} m, accel-stop {Stop:F0} m, " +
                        "V1 {V1:F0} VR {Vr:F0} V2 {V2:F0} kt",
                        _takeoffPerf.Note, available,
                        _takeoffPerf.AccelGoMeters,
                        _takeoffPerf.AccelStopMeters,
                        _takeoffPerf.V1Kts, _takeoffPerf.VrKts,
                        _takeoffPerf.V2Kts);
                }
                return;
            }
            _logger.LogInformation(
                "🧮 V-speeds: V1 {V1:F0} VR {Vr:F0} V2 {V2:F0} kt " +
                "({Note}); avail {Avail:F0} m, accel-stop {Stop:F0} m, " +
                "accel-go {Go:F0} m, headwind {Hw:F0} kt, gradient {Grad:P2}",
                _takeoffPerf.V1Kts, _takeoffPerf.VrKts,
                _takeoffPerf.V2Kts, _takeoffPerf.Note, available,
                _takeoffPerf.AccelStopMeters,
                _takeoffPerf.AccelGoMeters, headwind, RunwayGradient);
            _v1Called = _vrCalled = false;
            _currentSpeedKts = 0;
            _verticalSpeedFpm = 0;
            _yawRateDegSec = 0;
            _liftoffSent = false;
            _pendingLiftoffInit = false;
            _state = AircraftState.TakingOff;
            _stateEntryTime = DateTime.UtcNow;
            _logger.LogInformation("▶ State: TakingOff");
        }
    }

    /// RTO test button / automatic reject: before V1 the crew
    /// stops (autobrake MAX, spoilers, reverse); at/after V1 the
    /// takeoff continues, that is the whole point of V1.
    public void RequestRejectedTakeoff(string reason = "test button")
    {
        lock (_sync)
        {
            if (_state != AircraftState.TakingOff || _liftoffSent)
            {
                _logger.LogWarning(
                    "RTO ignored in state {State}", _state);
                return;
            }
            var v1 = _takeoffPerf?.V1Kts ?? Profile.RotationSpeedKts;
            if (_currentSpeedKts >= v1)
            {
                _logger.LogWarning(
                    "🛫 RTO requested at {Speed:F0} kt >= V1 {V1:F0}: " +
                    "CONTINUING takeoff", _currentSpeedKts, v1);
                return;
            }
            _state = AircraftState.RejectedTakeoff;
            _stateEntryTime = DateTime.UtcNow;
            _rolloutSystemsSent = false;
            _logger.LogWarning(
                "🛑 REJECTED TAKEOFF ({Reason}) at {Speed:F0} kt " +
                "(V1 {V1:F0}): autobrake MAX, spoilers, reverse",
                reason, _currentSpeedKts, v1);
        }
        SetSpoilers(2);
        if (!_reverseOn) ToggleReverseThrust();
    }

    private void UpdateRejectedTakeoff(double dt)
    {
        // Autobrake MAX ~3.2 m/s2 + spoiler/reverse drag; slope
        // helps uphill. Nose stays down, centreline steering.
        var decelMs2 = Math.Max(1.5, 3.2 + 9.81 * RunwayGradient) +
                       (_currentSpeedKts > 60 ? 0.4 : 0.0);
        _currentSpeedKts = Math.Max(0,
            _currentSpeedKts - decelMs2 / 0.514444 * dt);
        _currentPitch = Approach(_currentPitch, 0, 1.5 * dt);
        _currentBank = Approach(_currentBank, 0, 8.0 * dt);
        SteerToRunwayCentreline(dt, maxYawRate: 1.5);
        MoveAlongHeading(dt, applyWind: true);
        _groundAltitudeFt =
            RunwayGroundElevFt(AlongTrackFromThreshold());
        _currentAlt = GroundPlaneAltitudeFt;
        _verticalSpeedFpm = 0;
        if (_currentSpeedKts < 60 && !_rolloutSystemsSent)
        {
            _rolloutSystemsSent = true;
            if (_reverseOn) ToggleReverseThrust();
        }
        if (_currentSpeedKts <= 0.5)
        {
            _currentSpeedKts = 0;
            SetSpoilers(0);
            SetFlaps(0);
            _state = AircraftState.Complete;
            _stateEntryTime = DateTime.UtcNow;
            _logger.LogWarning(
                "🛑 RTO stopped on runway, {Remain:F0} m remaining",
                Math.Max(0, _runwayLengthM -
                    AlongTrackFromThreshold()));
        }
    }

    public void StartFinalApproach(double thresholdLat, double thresholdLon, double heading)
    {
        lock (_sync)
        {
            if (_state != AircraftState.Airborne && _state != AircraftState.Parked)
            {
                _logger.LogWarning("StartFinalApproach ignored in state {State}", _state);
                return;
            }

            _runwayThreshold = (thresholdLat, thresholdLon);
            _runwayHeading = NormalizeHeading(heading);
            _finalPoint = (thresholdLat, thresholdLon);
            _approach = new ApproachProcedure(thresholdLat, thresholdLon, heading);
            _gate1000Checked = _gate500Checked = false;
            SetGear(true);
            SetFlaps(4);
            if (_currentSpeedKts < 80) _currentSpeedKts = Profile.ApproachSpeedKts;
            _state = AircraftState.FinalApproach;
            _stateEntryTime = DateTime.UtcNow;
            _logger.LogInformation("▶ State: FinalApproach to ({Lat:F6}, {Lon:F6}), hdg {Hdg:F1}",
                thresholdLat, thresholdLon, heading);
        }
    }

    public AircraftState GetState() { lock (_sync) return _state; }
    public (double Lat, double Lon) GetPosition()
    { lock (_sync) return (_currentLat, _currentLon); }

    // Plane awareness: snapshots of the other fleet aircraft,
    // refreshed by Program every frame.
    public sealed record TrafficSnapshot(
        double Lat, double Lon, AircraftState State, double SpeedKts,
        double Heading = 0, int Priority = 999,
        double LengthMeters = 37.6, double WingspanMeters = 35.8);
    private List<TrafficSnapshot> _traffic = new();
    public void SetTraffic(List<TrafficSnapshot> traffic)
    { lock (_sync) _traffic = traffic; }

    // For the TAKEOFF button: same clearance rule as the line-up.
    public bool IsRunwayBusyForTakeoff()
    { lock (_sync) return RunwayBusy(); }

    private bool RunwayBusy()
    {
        // Another aircraft taking off, landing or on final close
        // in: do not enter / do not start takeoff (Jon's rules,
        // ICAO: departure clear before arrival crosses threshold).
        // With an ATC line-up/takeoff clearance, anticipated
        // separation already protected the arrival gap: only a
        // physical occupant blocks (audit 186 P0). Without ATC,
        // Jon's 5.5 km rule below stays.
        var atcProtected = AtcControlled &&
            (AtcLineUpCleared || AtcTakeoffCleared ||
             DateTime.UtcNow < AtcCustomLineUpUntilUtc);
        foreach (var t in _traffic)
        {
            // Test 199: an occupant only blocks THIS runway.
            // The snapshot carries no airport/runway, so
            // proximity to our own threshold decides: a remote
            // ICAO flight landing at LEMD blocked every local
            // LEBL line-up (and vice versa) forever. Radius =
            // runway length + margin covers the far end and a
            // crossing runway; local behaviour is unchanged.
            var occupantNear = _runwayThreshold.HasValue
                ? Distance(_runwayThreshold.Value.Lat,
                           _runwayThreshold.Value.Lon,
                           t.Lat, t.Lon) <
                      _runwayLengthM + 2000.0
                : Distance(_currentLat, _currentLon,
                           t.Lat, t.Lon) < 6000.0;
            if (occupantNear &&
                (t.State is AircraftState.TakingOff or
                AircraftState.Takeoff or AircraftState.Rollout or
                AircraftState.RunwayExit or AircraftState.Landing or
                AircraftState.LineUp or AircraftState.RejectedTakeoff ||
                (!atcProtected && t.State is
                    AircraftState.Towing or AircraftState.Pushback)))
                return true;
            if (atcProtected) continue;
            if (t.State is AircraftState.FinalApproach or
                AircraftState.Final or AircraftState.Base or
                AircraftState.Airborne)
            {
                // Jon's rule is arrival <5 km from the THRESHOLD,
                // not from the holding aircraft (SEQM: holding at
                // the far end measured >5 km and entered).
                var d = _runwayThreshold.HasValue
                    ? Distance(_runwayThreshold.Value.Lat,
                               _runwayThreshold.Value.Lon, t.Lat, t.Lon)
                    : Distance(_currentLat, _currentLon, t.Lat, t.Lon);
                if (d < 5500) return true;
            }
        }
        return false;
    }

    public void SetGroundAltitudeFt(double altitudeFt)
    {
        lock (_sync) _groundAltitudeFt = altitudeFt;
    }

    public double GetHeading() { lock (_sync) return _currentHeading; }
    public double GetSpeedKts() { lock (_sync) return _currentSpeedKts; }
    public double GetAltitudeFt() { lock (_sync) return _currentAlt; }
    public double GetVerticalSpeedFpm()
    { lock (_sync) return _verticalSpeedFpm; }

    public void UpdateKinematics() => UpdateKinematics(null);

    /// <summary>
    /// Advance kinematics. Pass the simulator clock (from the VisualFrame
    /// event) when available: wall-clock dt includes callback scheduling
    /// jitter, which shows up as residual micro-vibration.
    /// </summary>
    public void UpdateKinematics(double? simulationTimeSeconds)
    {
        lock (_sync)
        {
            var sc = _simConnect.GetSimConnectInstance();
            if (UseLiveTrafficBridge)
            {
                if (_state == AircraftState.NotSpawned) return;
            }
            else if (sc == null || !_aircraftObjectId.HasValue) return;

            // Follow local terrain while on the ground (smooth,
            // ~3 ft/s) so taxi over sloping scenery neither
            // floats nor sinks. Airborne: ground stays as the
            // runway reference for AGL decisions.
            if (_localGroundAltitudeFt.HasValue && IsOnGroundState() &&
                _state is not (AircraftState.TakingOff or
                               AircraftState.Takeoff or
                               AircraftState.Landing))
            {
                var delta = _localGroundAltitudeFt.Value -
                            _groundAltitudeFt;
                var step = Math.Clamp(delta, -0.1, 0.1);
                _groundAltitudeFt += step;
                _currentAlt += step;
            }

            double dt;
            if (simulationTimeSeconds.HasValue && _lastSimulationTimeSeconds.HasValue)
            {
                dt = simulationTimeSeconds.Value - _lastSimulationTimeSeconds.Value;
                if (dt <= 0) return;        // paused / same frame
                if (dt < 0.004) return;     // accumulate to a useful step
                _lastSimulationTimeSeconds = simulationTimeSeconds.Value;
            }
            else
            {
                var now = DateTime.UtcNow;
                dt = (now - _lastKinematicUpdate).TotalSeconds;
                if (dt < 0.008) return;
                _lastKinematicUpdate = now;
                _lastSimulationTimeSeconds = simulationTimeSeconds;
            }
            if (dt > 0.1) dt = 0.1;
            _lastDt = dt;
            UpdateWind(dt);
            ApplyAutomaticLights();

            switch (_state)
            {
                case AircraftState.TaxiOut:
                    UpdateTaxiOut(dt);
                    break;
                case AircraftState.TaxiIn:
                    UpdateTaxiIn(dt);
                    break;
                case AircraftState.MarshallerGuidance:
                    UpdateMarshallerGuidance(dt);
                    break;
                case AircraftState.RunwayExit:
                    UpdateRunwayExit(dt);
                    break;
                case AircraftState.AwaitingStand:
                    UpdateAwaitingStand(dt);
                    break;
                case AircraftState.AwaitingFollowMe:
                    UpdateAwaitingFollowMe(dt);
                    break;
                case AircraftState.Takeoff:
                case AircraftState.TakingOff:
                    UpdateTakeoff(dt);
                    break;
                case AircraftState.Climb:
                    UpdateClimb(dt);
                    break;
                case AircraftState.Cruise:
                    UpdateCruise(dt);
                    break;
                case AircraftState.Downwind:
                    UpdateDownwind(dt);
                    break;
                case AircraftState.Base:
                    UpdateBase(dt);
                    break;
                case AircraftState.Final:
                    UpdateFinal(dt);
                    break;
                case AircraftState.FinalApproach:
                    UpdateFinalApproach(dt);
                    break;
                case AircraftState.Landing:
                    UpdateLanding(dt);
                    break;
                case AircraftState.Rollout:
                    UpdateRollout(dt);
                    break;
                case AircraftState.RejectedTakeoff:
                    UpdateRejectedTakeoff(dt);
                    break;
                case AircraftState.Pushback:
                    UpdatePushback(dt);
                    break;
                case AircraftState.Towing:
                    UpdateTowing(dt);
                    break;
                case AircraftState.GoAround:
                    UpdateGoAround(dt);
                    break;
                case AircraftState.LineUp:
                    UpdateLineUp(dt);
                    break;
                case AircraftState.HoldingShort:
                    if (FullPattern && !LineUpPathVerified() &&
                        (DateTime.UtcNow - _lineUpNoEntryLogAt)
                            .TotalSeconds > 20)
                    {
                        _lineUpNoEntryLogAt = DateTime.UtcNow;
                        _logger.LogWarning("✋ {Callsign} holding short " +
                            "RWY {Rwy}: sin entrada por taxiway " +
                            "verificada, no entra en línea recta",
                            Callsign, AssignedRunway ?? "?");
                    }
                    _currentSpeedKts = Approach(_currentSpeedKts, 0, 2.0 * dt);
                    _yawRateDegSec = 0;
                    if (FullPattern &&
                        (DateTime.UtcNow - _stateEntryTime).TotalSeconds > 2 &&
                        (!AtcControlled || AtcLineUpCleared) &&
                        !RunwayBusy() && LineUpPathVerified())
                    {
                        _state = AircraftState.LineUp;
                        _stateEntryTime = DateTime.UtcNow;
                        _logger.LogInformation(
                            "▶ Runway clear, lining up for takeoff");
                    }
                    break;
                default:
                    // Parked / HoldingShort / Airborne / Complete: hold
                    // position with zero velocity. (The old fall-through
                    // sent cruise speed while parked.)
                    _currentSpeedKts = Approach(_currentSpeedKts, 0, 5.0 * dt);
                    _verticalSpeedFpm = 0;
                    _yawRateDegSec = 0;
                    break;
            }

            if (UseLiveTrafficBridge)
                ExportSnapshotLocked();
            else if (_takenOver)
            {
                ApplyAutomaticLights();
                SendPositionToSim(sc!);
            }
            else if ((DateTime.UtcNow - _spawnedAtUtc).TotalSeconds > 3.0 &&
                     _aircraftObjectId.HasValue)
            {
                _logger.LogWarning("No object info after 3 s; taking over with assumed gear height");
                TakeOver(_aircraftObjectId.Value);
            }
        }
    }

    private void ApplyAutomaticLights()
    {
        if (!_takenOver || UseLiveTrafficBridge) return;
        var mask = _state switch
        {
            // Test 153: parked on GPU after shutdown = dark;
            // departure engine start = nav + beacon + logo.
            AircraftState.Parked => _shutdownAtStand ? 0
                : _enginesRunning ? 1 | 2 | 32 : 1,
            AircraftState.TaxiOut or AircraftState.TaxiIn or
            AircraftState.MarshallerGuidance or
            AircraftState.RunwayExit or AircraftState.AwaitingStand or
            AircraftState.AwaitingFollowMe or
            AircraftState.HoldingShort or AircraftState.LineUp => 1 | 2 | 16 | 32,
            AircraftState.TakingOff or AircraftState.Takeoff => 1 | 2 | 4 | 8 | 32,
            AircraftState.Climb or AircraftState.Cruise or
            AircraftState.Airborne => 1 | 2 | 4 | 32,
            AircraftState.Downwind or AircraftState.Base or
            AircraftState.Final or AircraftState.FinalApproach or
            AircraftState.Landing or AircraftState.GoAround => 1 | 2 | 4 | 8 | 32,
            AircraftState.Rollout or AircraftState.RejectedTakeoff => 1 | 2 | 16 | 32,
            AircraftState.Pushback or AircraftState.Towing => 1 | 2 | 32,
            AircraftState.Complete => _shutdownAtStand ? 0 : 1,
            _ => 0
        };
        if (mask == _lastLightMask) return;
        // Nav/beacon/logo events behave as toggles on some AI
        // models: always send the full mask, not only changes.
        var changed = mask | _lastLightMask;
        _lastLightMask = mask;
        void Set(int bit, AircraftLight light)
        {
            if ((changed & bit) != 0) SetLight(light, (mask & bit) != 0 ? 1 : 0);
        }
        Set(1, AircraftLight.Nav);
        Set(2, AircraftLight.Beacon);
        Set(4, AircraftLight.Strobe);
        Set(8, AircraftLight.Landing);
        Set(16, AircraftLight.Taxi);
        Set(32, AircraftLight.Logo);
    }

    // Advance past every waypoint reached OR passed abeam. Capturing
    // only within 15 m orbited for 88 s in the Test 56 runway exit:
    // ground turn radius is ~25-44 m, so a corner cut wider than
    // 15 m leaves the waypoint behind and pure pursuit circles it.
    // Test 58 fixed RunwayExit only; taxi-out and taxi-in kept the
    // same 15 m capture and the same latent orbit on a sharp corner.
    // The final node is precise when it is the stand (park on it),
    // but passable when behind for holding/await points, where
    // already being past it is exactly where the next state starts.
    private void AdvancePastReachedWaypoints(
        bool passFinalWhenBehind,
        double finalCaptureMeters = WAYPOINT_REACHED_METERS)
    {
        if (_taxiPath == null) return;
        while (_currentWaypointIndex < _taxiPath.Count)
        {
            var wp = _taxiPath[_currentWaypointIndex];
            var d = Distance(_currentLat, _currentLon,
                             wp.Latitude, wp.Longitude);
            var isFinalNode =
                _currentWaypointIndex + 1 >= _taxiPath.Count;
            var capture = isFinalNode
                ? finalCaptureMeters : WAYPOINT_REACHED_METERS;
            if (d < capture)
            {
                _currentWaypointIndex++;
                continue;
            }
            var isFinal = isFinalNode;
            if (isFinal && !passFinalWhenBehind) break;
            var passed = !isFinal && Distance(
                _currentLat, _currentLon,
                _taxiPath[_currentWaypointIndex + 1].Latitude,
                _taxiPath[_currentWaypointIndex + 1].Longitude) < d;
            var behind = Math.Abs(WrapAngle(
                Bearing(_currentLat, _currentLon,
                        wp.Latitude, wp.Longitude) -
                _currentHeading)) > 100.0 && d < 80.0;
            if (!passed && !behind) break;
            _currentWaypointIndex++;
        }
    }

    // Test 151: no verified graph entry, no runway entry.
    // The old fallback drove a straight chord from the
    // holding point to threshold+60 m across the grass.
    private bool _lineUpRefusedLogged;
    private bool LineUpPathVerified()
    {
        var ok = _lineUpPath is { Count: >= 2 } &&
            _runwayThreshold.HasValue;
        if (ok)
        {
            var end = _lineUpPath![^1];
            var (tLat, tLon) = _runwayThreshold!.Value;
            var h = _runwayHeading * Math.PI / 180.0;
            var east = (end.Longitude - tLon) * 111320.0 *
                Math.Cos(tLat * Math.PI / 180.0);
            var north = (end.Latitude - tLat) * 111320.0;
            var cross = east * Math.Cos(h) - north * Math.Sin(h);
            var along = east * Math.Sin(h) + north * Math.Cos(h);
            // Test 188: route must END on the axis (arc end),
            // not merely within the runway half-width, and an
            // off-axis start must come through sampled arc
            // nodes, never one straight chord to the axis.
            var start = _lineUpPath![0];
            var sEast = (start.Longitude - tLon) * 111320.0 *
                Math.Cos(tLat * Math.PI / 180.0);
            var sNorth = (start.Latitude - tLat) * 111320.0;
            var startCross = sEast * Math.Cos(h) -
                sNorth * Math.Sin(h);
            var hasArc = _lineUpPath.Any(n =>
                n.NodeType == "RUNWAY_ENTRY_ARC" ||
                n.NodeId.Contains("RWY-ARC") ||
                n.NodeId.Contains("BACKTRACK"));
            ok = Math.Abs(cross) <= 8.0 &&
                along > -50.0 && along < _runwayLengthM &&
                (Math.Abs(startCross) <= 8.0 || hasArc);
        }
        if (!ok && !_lineUpRefusedLogged)
        {
            _lineUpRefusedLogged = true;
            _logger.LogWarning(
                "✋ Line-up refused: no verified taxi-graph " +
                "entry to the centreline; holding short " +
                "instead of cutting across the grass");
        }
        if (ok) _lineUpRefusedLogged = false;
        return ok;
    }

    private void UpdateTaxiOut(double dt)
    {
        if (_taxiPath == null || _currentWaypointIndex >= _taxiPath.Count)
        {
            // Reached end of taxi path
            var lastNode = _taxiPath?[^1];
            // Test 151: do not zero the speed here; the
            // braking profile arrives at a creep and
            // HoldingShort decays the rest progressively.
            _yawRateDegSec = 0;
            if (FullPattern)
            {
                // Stop at the holding point: the aircraft itself
                // checks runway traffic and arrivals on final
                // before entering (no ATC yet, plane awareness).
                _state = AircraftState.HoldingShort;
                _stateEntryTime = DateTime.UtcNow;
                SetFlaps(1);
                _logger.LogInformation(
                    "✋ Holding short: checking runway and final");
            }
            else if (lastNode?.NodeType == "HSND" || !AutoTakeoffAfterTaxi)
            {
                _state = AircraftState.HoldingShort;
                _stateEntryTime = DateTime.UtcNow;
                _logger.LogInformation("▶ State: HoldingShort");
            }
            else
            {
                _state = AircraftState.TakingOff;
                _stateEntryTime = DateTime.UtcNow;
                _logger.LogInformation("▶ State: TakingOff");
            }
            return;
        }
        
        var holdingStop = _taxiPath[^1].NodeType ==
            "HOLD_NOSE_STOP";
        // Test 188: never skip the nose-stop final node for
        // being behind, and capture it precisely; the old
        // pass-behind + 3 m capture let the nose cross.
        AdvancePastReachedWaypoints(
            passFinalWhenBehind: !holdingStop,
            finalCaptureMeters: holdingStop ? 0.8 : 3.0);
        if (_currentWaypointIndex >= _taxiPath.Count)
            return;  // Will transition next frame
        var waypoint = _taxiPath[_currentWaypointIndex];

        // Turn anticipation: look at the NEXT segment; if it
        // turns hard, slow down BEFORE the corner and start
        // steering into it early so the aircraft stays on the
        // taxiway instead of overshooting the turn.
        var targetLat = waypoint.Latitude;
        var targetLon = waypoint.Longitude;
        var speedCap = double.MaxValue;
        if (_currentWaypointIndex + 1 < _taxiPath.Count)
        {
            var next = _taxiPath[_currentWaypointIndex + 1];
            var inBrg = Bearing(_currentLat, _currentLon,
                waypoint.Latitude, waypoint.Longitude);
            var outBrg = Bearing(waypoint.Latitude, waypoint.Longitude,
                next.Latitude, next.Longitude);
            var turn = Math.Abs(WrapAngle(outBrg - inBrg));
            var distToCorner = Distance(_currentLat, _currentLon,
                waypoint.Latitude, waypoint.Longitude);
            if (turn > 35 && distToCorner < 70)
            {
                speedCap = Profile.Type.TaxiTurnSpeedKts;
                // Aim partway into the next segment: the nose
                // leads the turn like a real taxiing aircraft.
                var lead = Math.Clamp((70 - distToCorner) / 70, 0, 0.6);
                targetLat = waypoint.Latitude +
                    (next.Latitude - waypoint.Latitude) * lead * 0.3;
                targetLon = waypoint.Longitude +
                    (next.Longitude - waypoint.Longitude) * lead * 0.3;
            }
        }
        var bearing = Bearing(_currentLat, _currentLon, targetLat, targetLon);
        // Test 151: ease into the holding point on the braking
        // profile, not taxi speed until the node then a stop.
        var remainingStop = RemainingPathMeters(
            _taxiPath, _currentWaypointIndex);
        if (holdingStop && remainingStop <= 0.35)
        {
            _currentSpeedKts = 0;
            _currentWaypointIndex = _taxiPath.Count;
            return;
        }
        var stopCap = StopSpeedCapKts(remainingStop);
        // No 1.5 kt floor through the holding line: creep
        // decays to a stop with the nose short of it.
        var stopFloor = holdingStop
            ? (remainingStop > 6.0 ? 1.2 : 0.35) : 1.5;
        MoveToward(targetLat, targetLon, bearing,
            Math.Min(Math.Min(TaxiSpeedForTurn(bearing), speedCap),
                Math.Max(stopCap, stopFloor)), dt,
            onGround: true);
    }

    private void UpdateLineUp(double dt)
    {
        if (!_runwayThreshold.HasValue) { StartTakeoff(); return; }
        if (_lineUpPath != null)
        {
            if (_lineUpIndex < _lineUpPath.Count)
            { FollowLineUpPath(dt); return; }
            _currentSpeedKts = Approach(_currentSpeedKts, 0, 5.0 * dt);
            _currentHeading = NormalizeHeading(_currentHeading +
                Math.Clamp(WrapAngle(_runwayHeading - _currentHeading),
                    -8 * dt, 8 * dt));
            if (Math.Abs(WrapAngle(_runwayHeading - _currentHeading)) < 2)
            {
                // Real centreline check, not only route end:
                // never take off displaced from the axis.
                var (thLat, thLon) = _runwayThreshold.Value;
                var hr = _runwayHeading * Math.PI / 180.0;
                var eastM = (_currentLon - thLon) * 111320.0 *
                    Math.Cos(thLat * Math.PI / 180.0);
                var northM = (_currentLat - thLat) * 111320.0;
                var crossM = eastM * Math.Cos(hr) - northM * Math.Sin(hr);
                if (Math.Abs(crossM) > 8.0)
                {
                    _logger.LogWarning("✋ Line-up {Cross:F0} m fuera " +
                        "del eje: no despega desplazado", crossM);
                    return;
                }
                if (RunwayBusy()) return;
                if (AtcControlled && !AtcTakeoffCleared) return;
                _lineUpPath = null;
                StartTakeoff();
            }
            return;
        }
        // Test 186: no line-up route = no straight/diagonal
        // drive to threshold+60. Hold position; Program logs /
        // rebuilds the taxiway entry. (Legacy chord removed.)
        _currentSpeedKts = Approach(_currentSpeedKts, 0, 3.0 * dt);
        if ((DateTime.UtcNow - _lineUpNoEntryLogAt).TotalSeconds > 20)
        {
            _lineUpNoEntryLogAt = DateTime.UtcNow;
            _logger.LogWarning("✋ Line-up sin ruta por taxiway: " +
                "esperando, no se conduce en línea recta a pista");
        }
        return;
    }

    private void UpdateTakeoff(double dt)
    {
        // A320 profile: rotate at VR 145 kt at 2.5 deg/s towards 11
        // degrees; liftoff when pitch and speed together say the wing is
        // flying (about 155 kt, 8.5 degrees), not on a bare speed trigger.
        // Slope in takeoff performance: uphill steals acceleration
        // (g * gradient), downhill gives it back.
        var accelMs2 = Math.Max(1.0, 4.5 * Profile.AccelerationFactor * DensityRatio *
            (1.0 - _currentSpeedKts / 240.0) - 9.81 * RunwayGradient);
        _currentSpeedKts += accelMs2 / 0.514444 * dt;
        if (_takeoffPerf != null && !_liftoffSent)
        {
            if (!_v1Called && _currentSpeedKts >= _takeoffPerf.V1Kts)
            {
                _v1Called = true;
                _logger.LogInformation("📣 V1 ({V1:F0} kt)",
                    _takeoffPerf.V1Kts);
            }
            if (!_vrCalled && _currentSpeedKts >= _takeoffPerf.VrKts)
            {
                _vrCalled = true;
                _logger.LogInformation("📣 ROTATE (VR {Vr:F0} kt)",
                    _takeoffPerf.VrKts);
            }
        }

        SteerToRunwayCentreline(dt, maxYawRate: _liftoffSent ? 3.0 : 1.5);
        // Weathervane: crosswind pushes the nose into wind on the roll,
        // stronger as speed builds; pilot corrects via centreline steer.
        if (!_liftoffSent)
            _currentHeading = NormalizeHeading(_currentHeading +
                CrosswindKt * 0.004 * (_currentSpeedKts / 100.0) * dt * 10);
        MoveAlongHeading(dt, applyWind: true);

        // Progressive rotation: pitch rate itself ramps up from 0 to
        // 2.5 deg/s, so the nose eases up instead of snapping up.
        // Effective IAS breathes with the longitudinal gust: a head
        // gust rotates/lifts the aircraft early, a lull makes it
        // run longer. Emergent, per flight, no scripted scatter.
        var effectiveIasKt = _currentSpeedKts +
            Math.Clamp(_turbulence.LongitudinalKt, -6, 9) * 0.5;
        if (effectiveIasKt >= Profile.RotationSpeedKts && !_liftoffSent)
        {
            _pitchRateDegPerSec = Math.Min(2.5, _pitchRateDegPerSec + 1.2 * dt);
            _currentPitch = Math.Min(11.0, _currentPitch + _pitchRateDegPerSec * dt);
        }

        if (!_liftoffSent && effectiveIasKt >= Profile.LiftoffSpeedKts && _currentPitch >= 8.5)
        {
            // Break the ground lock with INITPOSITION, at the altitude the
            // aircraft visually already has (reference point above the
            // pavement), so there is no downward teleport.
            _liftoffSent = true;
            _liftoffAltFt = _currentAlt;
            // Phase A: frozen object, altitude writes just work; no
            // INITPOSITION. Keep the altitude the rotation already
            // gained about the main gear: resetting it here dropped
            // the aircraft ~2 ft in one frame.
            _verticalSpeedFpm = 0.0;
            _logger.LogInformation("✈ Liftoff at {Speed:F0} kt, pitch {Pitch:F1}°",
                                   _currentSpeedKts, _currentPitch);
        }

        if (_liftoffSent)
        {
            // Smooth climb build-up: VS eases in over several seconds
            // instead of jumping, pitch follows slowly.
            // Gusts balloon/sink the climb: VS follows gust state.
            // VS builds at ~0.1 g vertical accel: liftoff is
            // the wing taking the weight, not a catapult.
            _verticalSpeedFpm = Approach(_verticalSpeedFpm,
                1700.0 * Profile.ClimbFactor * DensityRatio + _turbulence.VerticalFpm,
                200.0 * dt);
            _currentAlt += _verticalSpeedFpm / 60.0 * dt;
            // Floor is the pavement itself (gear extended),
            // not a frozen liftoff altitude that could hold
            // the aircraft up then drop it.
            var floorFt = SmoothedRunwayGroundFt(dt) +
                _gearHeightFt;
            if (_currentAlt < floorFt) _currentAlt = floorFt;
            _currentPitch = Approach(_currentPitch, 13.0, 0.8 * dt);
        }
        else
        {
            // Ground lock (192): smoothed pavement + oleo
            // compression that extends as lift unloads the
            // gear ((V/VR)^2 of weight carried by the wing),
            // rotating about the mains with a lever scaled
            // by fuselage length. No sink, no jack-up step.
            _groundAltitudeFt = SmoothedRunwayGroundFt(dt);
            var liftFrac = Math.Clamp(Math.Pow(
                effectiveIasKt / Math.Max(1.0,
                    Profile.RotationSpeedKts), 2), 0, 1);
            OleoStep(dt, StaticCompressionM(
                Profile.TakeoffWeightKg) * (1.0 - 0.85 * liftFrac));
            var leverFt = Math.Clamp(
                Profile.Type.LengthMeters * 0.32, 6.0, 26.0) *
                3.28084;
            // Offset is relative to static compression: the
            // model's rest pose already includes it.
            _currentAlt = GroundPlaneAltitudeFt +
                (StaticCompressionM(Profile.TakeoffWeightKg) -
                 _oleoCompressionM) * 3.28084 +
                Math.Sin(Math.Max(0.0, _currentPitch) *
                    Math.PI / 180.0) * leverFt;
            _verticalSpeedFpm = 0;
        }

        if ((DateTime.UtcNow - _lastTakeoffLogUtc).TotalSeconds >= 0.5)
        {
            _lastTakeoffLogUtc = DateTime.UtcNow;
            _logger.LogInformation(
                "🛫 {Speed:F0} kt pitch {Pitch:F1} alt {Alt:F1} ft (ground {Ground:F1} gear {Gear:F2}) liftoff {Liftoff}",
                _currentSpeedKts, _currentPitch, _currentAlt,
                _groundAltitudeFt, _gearHeightFt, _liftoffSent);
        }

        var timeInState = (DateTime.UtcNow - _stateEntryTime).TotalSeconds;
        if (_currentAlt > _groundAltitudeFt + 200 || timeInState > 50)
        {
            _state = AircraftState.Climb;
            _stateEntryTime = DateTime.UtcNow;
            _targetAlt = _groundAltitudeFt + PATTERN_ALTITUDE_FT;
            SetGear(false);
            SetFlaps(0);
            _logger.LogInformation("▶ State: Climb to {Alt}ft AGL", PATTERN_ALTITUDE_FT);
        }
    }

    /// Metres past the threshold along the runway axis (negative before it).
    private double AlongTrackFromThreshold()
    {
        if (!_runwayThreshold.HasValue) return 0;
        var (refLat, refLon) = _runwayThreshold.Value;
        var east = (_currentLon - refLon) * 111320.0 * Math.Cos(refLat * Math.PI / 180.0);
        var north = (_currentLat - refLat) * 111320.0;
        var hdgRad = _runwayHeading * Math.PI / 180.0;
        return east * Math.Sin(hdgRad) + north * Math.Cos(hdgRad);
    }

    private void SteerToRunwayCentreline(double dt, double maxYawRate)
    {
        var desired = _runwayHeading;

        if (_runwayThreshold.HasValue)
        {
            var (refLat, refLon) = _runwayThreshold.Value;
            var metersPerDegreeLon = 111320.0 * Math.Cos(refLat * Math.PI / 180.0);
            var east = (_currentLon - refLon) * metersPerDegreeLon;
            var north = (_currentLat - refLat) * 111320.0;
            var hdgRad = _runwayHeading * Math.PI / 180.0;
            var crossTrack = east * Math.Cos(hdgRad) - north * Math.Sin(hdgRad);
            var alongTrack = east * Math.Sin(hdgRad) + north * Math.Cos(hdgRad);
            // Intercept angle that actually closes on the centreline:
            // the old 5 deg cap could not capture it from a base leg,
            // so the aircraft paralleled the runway or orbited. Aim at
            // the threshold, capped at 30 deg, easing as it aligns.
            var interceptDeg = Math.Clamp(
                Math.Atan2(crossTrack, Math.Max(-alongTrack, 800.0)) *
                180.0 / Math.PI, -30.0, 30.0);
            desired = _runwayHeading - interceptDeg;
        }

        var error = WrapAngle(desired - _currentHeading);
        _currentHeading = NormalizeHeading(
            _currentHeading + Math.Clamp(error, -maxYawRate * dt, maxYawRate * dt));
    }

    private void MoveAlongHeading(double dt, bool applyWind = false)
    {
        // Wind changes ground speed only where _currentSpeedKts is an
        // airspeed (takeoff roll, final, flare, airborne). Taxi and
        // rollout speeds are ground speeds: subtracting a 20 kt
        // headwind there froze the taxi completely.
        var headwindAlongHeading = applyWind
            ? CurrentWindKt * Math.Cos(
                (WindDirectionDeg + _gustDirState - _currentHeading) * Math.PI / 180.0)
            : 0.0;
        var groundKts = Math.Max(0, _currentSpeedKts - headwindAlongHeading);
        var distMeters = groundKts * 0.514444 * dt;
        var hdgRad = _currentHeading * Math.PI / 180.0;
        _currentLat += distMeters / 111320.0 * Math.Cos(hdgRad);
        _currentLon += distMeters / (111320.0 * Math.Cos(_currentLat * Math.PI / 180.0)) * Math.Sin(hdgRad);
    }

    /// Fly the active flight-plan leg. Departure legs are Climb,
    /// en-route/arrival legs are Cruise, and sequencing into DWIND
    /// hands over to the approach states, which already know how to
    /// fly downwind/base/final. Taxi, takeoff roll, flare and rollout
    /// are untouched by the plan.
    private void UpdateFlightPlanGuidance(double dt)
    {
        var guidance = _flightPlanGuidance!;
        var snapshot = guidance.Update(
            _currentLat, _currentLon, _currentAlt, _currentSpeedKts);
        ActiveFlightPlanLeg = snapshot.ActiveLeg.Name;

        if (snapshot.SequencedLeg != null)
            _logger.LogInformation(
                "🧭 Flight plan: {Sequenced} sequenced -> {Active} " +
                "({Distance:F1} km to fix, cross {Cross:F0} m, " +
                "{Remaining:F0} km remaining)",
                snapshot.SequencedLeg.Name, snapshot.ActiveLeg.Name,
                snapshot.DistanceToFixMeters / 1000,
                snapshot.CrossTrackMeters,
                snapshot.RemainingDistanceMeters / 1000);

        var desiredState = snapshot.ActiveLeg.Type ==
                           FlightPlanLegType.Departure
            ? AircraftState.Climb
            : AircraftState.Cruise;
        if (_state != desiredState &&
            _state is AircraftState.Climb or AircraftState.Cruise)
        {
            _state = desiredState;
            _stateEntryTime = DateTime.UtcNow;
            _logger.LogInformation("▶ State: {State} (flight plan leg {Leg})",
                                   _state, snapshot.ActiveLeg.Name);
        }

        var targetVs = snapshot.TargetVerticalSpeedFpm;
        if (AtcTargetAltitudeFt.HasValue &&
            Math.Abs(AtcTargetAltitudeFt.Value - _currentAlt) < 100)
            AtcTargetAltitudeFt = null;
        if (AtcTargetAltitudeFt.HasValue)
            targetVs = Math.Clamp(
                (AtcTargetAltitudeFt.Value - _currentAlt) * 2.0,
                -1800, 2200);
        _verticalSpeedFpm = Approach(
            _verticalSpeedFpm, targetVs, 500.0 * dt);
        if (_missedApproachRejoin && _verticalSpeedFpm < 0)
            _verticalSpeedFpm = 0;
        _currentAlt += _verticalSpeedFpm / 60.0 * dt;
        if (_currentAlt < GroundPlaneAltitudeFt)
            _currentAlt = GroundPlaneAltitudeFt;
        var speedMs = Math.Max(30, _currentSpeedKts) * 0.514444;
        var targetPitch = Math.Clamp(
            2.0 + Math.Atan2(_verticalSpeedFpm * 0.00508, speedMs) *
            180.0 / Math.PI, -3.0, 13.0);
        _currentPitch = Approach(_currentPitch, targetPitch, 1.5 * dt);

        var desiredHeading = AtcTargetHeadingDeg.HasValue &&
                DateTime.UtcNow < AtcHeadingUntilUtc
            ? AtcTargetHeadingDeg.Value
            : snapshot.DesiredHeadingDeg;
        MoveWithDesiredHeading(desiredHeading,
            AtcTargetSpeedKt ?? snapshot.TargetSpeedKts, dt,
            onGround: false);

        if (snapshot.ActiveLeg.Name == "DWIND")
            TransitionToDownwind();
    }

    private void TransitionToDownwind()
    {
        // The arrival airport becomes the reference for ground
        // altitude and approach geometry (same airport for a
        // local circuit). Test 199: the WHOLE axis moves, not
        // just _groundAltitudeFt. Threshold/far-end elevations
        // stayed at the ORIGIN values, so LEBL -> LEMD flew
        // the 3 deg glidepath, flare and rollout ~2,000 ft
        // underground (HeightAboveThresholdFt, RunwayGradient
        // and RunwayGroundElevFt all read the stale pair), and
        // the origin profile bins/smoothed ground leaked into
        // the destination rollout.
        if (CurrentFlightPlan != null)
        {
            var arr = CurrentFlightPlan.ArrivalRunway;
            _groundAltitudeFt =
                CurrentFlightPlan.Destination.ElevationFt;
            _runwayThreshold = (arr.ThresholdLatitude,
                                arr.ThresholdLongitude);
            _departureEnd = _runwayThreshold;
            _runwayHeading = NormalizeHeading(arr.HeadingDeg);
            AssignedRunway = arr.Name;
            if (arr.LengthMeters > 0)
                _runwayLengthM = arr.LengthMeters;
            _thresholdElevFt = double.IsNaN(arr.ThresholdElevFt)
                ? _groundAltitudeFt : arr.ThresholdElevFt;
            _farEndElevFt = double.IsNaN(arr.FarEndElevFt)
                ? _groundAltitudeFt : arr.FarEndElevFt;
            _runwayProfileBins.Clear();
            _groundElevSmoothedFt = null;
            // Terrain sampled under the aircraft at the origin
            // must not pose as destination ground on final.
            _localGroundAltitudeFt = null;
            _gate1000Checked = _gate500Checked = false;
            _logger.LogInformation(
                "🧭 Downwind {C}: eje llegada RWY {R} thr " +
                "{Thr:F0} ft far {Far:F0} ft (destino {Dest:F0} ft)",
                Callsign, arr.Name, _thresholdElevFt,
                _farEndElevFt, _groundAltitudeFt);
        }
        CalculatePatternWaypoints();
        _missedApproachRejoin = false;
        _state = AircraftState.Downwind;
        _stateEntryTime = DateTime.UtcNow;
        ActiveFlightPlanLeg = "DWIND";
        if (_downwindPoint.HasValue)
        {
            _targetLat = _downwindPoint.Value.Lat;
            _targetLon = _downwindPoint.Value.Lon;
        }
        _logger.LogInformation("▶ State: Downwind (flight plan handover)");
    }

    private void UpdateClimb(double dt)
    {
        if (_flightPlanGuidance != null)
        {
            UpdateFlightPlanGuidance(dt);
            return;
        }
        // Climb straight ahead
        if (_currentAlt >= _targetAlt - 100)
        {
            _state = AircraftState.Cruise;
            _stateEntryTime = DateTime.UtcNow;
            _currentPitch = 0;
            _logger.LogInformation("▶ State: Cruise");
            
            // Calculate pattern waypoints
            CalculatePatternWaypoints();
            return;
        }
        
        _currentSpeedKts = Approach(_currentSpeedKts,
            AtcTargetSpeedKt ?? Math.Clamp(Profile.V2SpeedKts + 55, 120, 250), 5.0 * dt);
        _verticalSpeedFpm = AtcTargetAltitudeFt.HasValue
            ? Math.Clamp((AtcTargetAltitudeFt.Value - _currentAlt) * 2.0,
                -1800, 2200)
            : 1500.0;
        _currentAlt += _verticalSpeedFpm / 60.0 * dt;
        _currentPitch = Approach(_currentPitch, 12.0, 2.0 * dt);

        var speed = _currentSpeedKts * 0.514444;  // m/s
        var distMeters = speed * dt;
        
        var dLat = (distMeters / 111320.0) * Math.Cos(_currentHeading * Math.PI / 180.0);
        var dLon = (distMeters / (111320.0 * Math.Cos(_currentLat * Math.PI / 180.0))) * Math.Sin(_currentHeading * Math.PI / 180.0);
        
        _currentLat += dLat;
        _currentLon += dLon;
    }
    
    private void UpdateCruise(double dt)
    {
        if (_flightPlanGuidance != null)
        {
            UpdateFlightPlanGuidance(dt);
            return;
        }
        // Fly straight for 30 seconds, then turn downwind
        var timeInState = (DateTime.UtcNow - _stateEntryTime).TotalSeconds;
        
        if (timeInState > 20.0 && _downwindPoint.HasValue)
        {
            _state = AircraftState.Downwind;
            _stateEntryTime = DateTime.UtcNow;
            _targetLat = _downwindPoint.Value.Lat;
            _targetLon = _downwindPoint.Value.Lon;
            _logger.LogInformation("▶ State: Downwind");
            return;
        }
        
        _currentSpeedKts = Approach(_currentSpeedKts,
            AtcTargetSpeedKt ?? Math.Clamp(Profile.V2SpeedKts + 95, 140, 300), 5.0 * dt);
        _verticalSpeedFpm = AtcTargetAltitudeFt.HasValue
            ? Math.Clamp((AtcTargetAltitudeFt.Value - _currentAlt) * 2.0,
                -1800, 2200)
            : 0;
        _currentAlt += _verticalSpeedFpm / 60.0 * dt;
        // Descenso custom sin guidance no baja del suelo.
        if (_currentAlt < GroundPlaneAltitudeFt + 500)
            _currentAlt = GroundPlaneAltitudeFt + 500;
        _currentPitch = Approach(_currentPitch, 0, 3.0 * dt);
        if (AtcTargetHeadingDeg.HasValue &&
            DateTime.UtcNow < AtcHeadingUntilUtc)
            MoveWithDesiredHeading(AtcTargetHeadingDeg.Value,
                AtcTargetSpeedKt ?? Math.Clamp(Profile.V2SpeedKts + 95, 140, 300), dt,
                onGround: false);
        else
            MoveAlongHeading(dt, applyWind: true);
    }

    private void UpdateDownwind(double dt)
    {
        if (CurrentFlightPlan != null) ActiveFlightPlanLeg = "DWIND";
        if (_approach == null) { CalculatePatternWaypoints(); if (_approach == null) return; }

        // Leg-based guidance with fly-by sequencing (ApproachEngine):
        // sequencing on a 300 m radius around the fix made the aircraft
        // orbit it forever, because the turn radius at pattern speed
        // is over a kilometre.
        if (_approach.ShouldSequenceLeg(_currentLat, _currentLon,
                _approach.DownwindEntry, _approach.DownwindEnd,
                ApproachProcedure.DownwindTurnAnticipationMeters))
        {
            _state = AircraftState.Base;
            _stateEntryTime = DateTime.UtcNow;
            if (_basePoint.HasValue)
            {
                _targetLat = _basePoint.Value.Lat;
                _targetLon = _basePoint.Value.Lon;
            }
            _logger.LogInformation("▶ State: Base");
            return;
        }

        var desired = _approach.DesiredHeadingForLeg(
            _currentLat, _currentLon,
            _approach.DownwindEntry, _approach.DownwindEnd);
        // Capture pattern altitude faster when arriving high from an
        // en-route descent; near the target this is the old gentle rate.
        var downwindAltError = _groundAltitudeFt +
            ApproachProcedure.PatternAltitudeAglFt - _currentAlt;
        _currentAlt = Approach(_currentAlt,
            _groundAltitudeFt + ApproachProcedure.PatternAltitudeAglFt,
            Math.Clamp(Math.Abs(downwindAltError) * 0.04, 8.0, 22.0) * dt);
        _currentPitch = Approach(_currentPitch,
            Math.Clamp(downwindAltError * 0.01, -3.0, 8.0), 2.0 * dt);
        MoveWithDesiredHeading(desired, Math.Clamp(Profile.ApproachSpeedKts + 45, 100, 220), dt, onGround: false);
    }

    private void UpdateBase(double dt)
    {
        if (CurrentFlightPlan != null) ActiveFlightPlanLeg = "BASE";
        if (_approach == null) { CalculatePatternWaypoints(); if (_approach == null) return; }

        // Start the turn to final one turn radius before the
        // centreline so the arc rolls out aligned, instead of
        // overshooting and circling back.
        if (_approach.ShouldSequenceLeg(_currentLat, _currentLon,
                _approach.DownwindEnd, _approach.FinalIntercept,
                ApproachProcedure.BaseTurnAnticipationMeters))
        {
            _state = AircraftState.FinalApproach;
            _stateEntryTime = DateTime.UtcNow;
            _gate1000Checked = _gate500Checked = false;
            SetGear(true);
            SetFlaps(4);
            _logger.LogInformation(
                "▶ State: FinalApproach (intercept {Dist:F0} m, cross {Cross:F0} m)",
                -_approach.AlongTrackMeters(_currentLat, _currentLon),
                _approach.CrossTrackMeters(_currentLat, _currentLon));
            return;
        }

        var desired = _approach.DesiredHeadingForLeg(
            _currentLat, _currentLon,
            _approach.DownwindEnd, _approach.FinalIntercept,
            lookaheadMeters: 1500.0);
        var baseAltError = _groundAltitudeFt +
            ApproachProcedure.BaseAltitudeAglFt - _currentAlt;
        _currentAlt = Approach(_currentAlt,
            _groundAltitudeFt + ApproachProcedure.BaseAltitudeAglFt,
            Math.Clamp(Math.Abs(baseAltError) * 0.04, 10.0, 22.0) * dt);
        _currentPitch = Approach(_currentPitch,
            Math.Clamp(baseAltError * 0.01, -3.0, 5.0), 2.0 * dt);
        MoveWithDesiredHeading(desired, Math.Clamp(Profile.ApproachSpeedKts + 25, 90, 200), dt, onGround: false);
    }

    private void UpdateFinal(double dt)
    {
        if (AtcControlled && AtcGoAroundOrdered)
        {
            AtcGoAroundOrdered = false;
            StartGoAround("ATC ordered: " + AtcReason);
            return;
        }
        if (!_finalPoint.HasValue) return;
        
        var dist = Distance(_currentLat, _currentLon, _finalPoint.Value.Lat, _finalPoint.Value.Lon);
        
        // Descend to runway
        if (_currentAlt > 50)
        {
            var descentRate = 600.0 / 60.0;  // ft/sec
            _currentAlt -= descentRate * dt;
            _currentPitch = -3.0;
        }
        
        if (dist < 100 || _currentAlt < 50)
        {
            _state = AircraftState.Landing;
            _stateEntryTime = DateTime.UtcNow;
            _logger.LogInformation("▶ State: Landing");
            return;
        }
        
        var bearing = Bearing(_currentLat, _currentLon, _finalPoint.Value.Lat, _finalPoint.Value.Lon);
        MoveToward(_finalPoint.Value.Lat, _finalPoint.Value.Lon, bearing, Profile.ApproachSpeedKts, dt, onGround: false);
    }
    
    private void UpdateFinalApproach(double dt)
    {
        if (AtcControlled && AtcGoAroundOrdered)
        {
            AtcGoAroundOrdered = false;
            StartGoAround("ATC ordered: " + AtcReason);
            return;
        }
        if (CurrentFlightPlan != null) ActiveFlightPlanLeg = "FINAL";
        if (!_runwayThreshold.HasValue)
        {
            _state = AircraftState.Complete;
            return;
        }

        // 3 deg glidepath referenced to the THRESHOLD elevation
        // (not the airport reference: on sloping fields they differ
        // by tens of feet, which started the flare early/late).
        // Crosses the threshold at this type's wheel TCH, aim
        // point per type/runway length.
        var remainingToAimM = TouchdownAimMeters - AlongTrackFromThreshold();
        var thresholdElevFt = _thresholdElevFt ?? _groundAltitudeFt;
        var heightAglFt = _currentAlt - _gearHeightFt - thresholdElevFt;

        // IAS inertia: the speed chases VAPP plus the longitudinal
        // gust with a lag, so a head gust first balloons the
        // aircraft (energy) and only then bleeds off; a lull sinks
        // it. Ground speed follows from IAS minus headwind as
        // before, which is where touchdown dispersion comes from.
        _currentSpeedKts = Approach(_currentSpeedKts,
            ApproachSpeedWithWind() +
            Math.Clamp(_turbulence.LongitudinalKt, -9, 12) * 0.6,
            2.5 * dt);
        // Wings-level stabilization: the bank from the base turn must
        // be actively flown out on final, not carried to touchdown.
        _currentBank = Approach(_currentBank, 0, 6.0 * dt);
        _yawRateDegSec = Approach(_yawRateDegSec, 0, 3.0 * dt);
        SteerToRunwayCentreline(dt, maxYawRate: 3.0);
        MoveAlongHeading(dt, applyWind: true);

        var glideAglFt = Math.Max(0.0, remainingToAimM) *
                         Math.Tan(3.0 * Math.PI / 180.0) * 3.28084;
        // Glidepath sink follows ground speed: with a headwind the
        // same 3 deg path needs less VS, or we fly below the path.
        var groundSpeedKts = Math.Max(0, _currentSpeedKts - HeadwindKt);
        var feedForwardFpm = -groundSpeedKts * 0.514444 *
                             Math.Tan(3.0 * Math.PI / 180.0) * 196.85;
        var targetVsFpm = Math.Clamp(
            feedForwardFpm + (glideAglFt - heightAglFt) * 6.0 +
            _turbulence.VerticalFpm,
            -1300.0, 500.0);
        _verticalSpeedFpm = Approach(_verticalSpeedFpm, targetVsFpm, 600.0 * dt);
        _currentAlt += _verticalSpeedFpm / 60.0 * dt;
        // A320 on final flies about 2.5 deg nose up, not nose down.
        _currentPitch = Approach(_currentPitch, 2.5, 1.0 * dt);

        // Go-around triggers: runway occupied, or weather beyond
        // limits / unstable in gusts (missed approach). ATC-ordered
        // go-arounds come with the ATC module after V1.
        // Unstable = sustained exceedance, not one frame of noise:
        // vertical gust, longitudinal gust, crosswind or tailwind
        // beyond this type's limits. Extreme values trip at once.
        var exceed = Math.Abs(_turbulence.VerticalFpm) > 550 ||
                     Math.Abs(_turbulence.LongitudinalKt) > 14 ||
                     Math.Abs(CrosswindKt) > Profile.Type.MaxCrosswindKts ||
                     -HeadwindKt > Profile.Type.MaxTailwindKts;
        // Only a crosswind far beyond the type limit trips at
        // once; a single vertical-gust frame must not, or the
        // Extreme preset would go around 100% of approaches
        // (Monte Carlo, night audit) and never land.
        var extreme = Math.Abs(CrosswindKt) >
                      Profile.Type.MaxCrosswindKts + 8;
        _unstableTimer = exceed
            ? _unstableTimer + dt
            : Math.Max(0, _unstableTimer - dt * 2.0);
        var unstable = extreme || _unstableTimer > 2.2;
        // Windshear: headwind collapsing against its 5 s mean.
        // Escape is flown even below the 500 ft gate (but not in
        // the flare itself), unlike ordinary weather go-arounds.
        var windshearLossKt = _headwindSlowKt - HeadwindKt;
        // Impossible loss = corrupt wind state, not weather:
        // resync the slow mean instead of going around (190).
        if (!double.IsFinite(windshearLossKt) ||
            Math.Abs(windshearLossKt) > 60)
        {
            _headwindSlowKt = HeadwindKt;
            windshearLossKt = 0;
            _windshearTimer = 0;
        }
        // Anticipated separation: ATC lets a departure go with an
        // arrival on final; the arrival only goes around when it is
        // ~30 s from the threshold and the runway is still not free.
        var groundKts = Math.Max(60, _currentSpeedKts - HeadwindKt);
        var secondsToThreshold = Math.Max(0, -AlongTrackFromThreshold()) /
                                 (groundKts * 0.514444);
        // Stabilized gate: weather/unstable go-arounds are decided by
        // 500 ft AGL, like a real stabilized-approach check. Below
        // that the aircraft is committed and lands; it must not
        // float to almost-touching and then go around for weather.
        // A blocked runway is the exception at any height.
        var crossTrackM = _approach?.CrossTrackMeters(_currentLat, _currentLon) ?? 0;
        var headingErrorDeg = Math.Abs(WrapAngle(_runwayHeading - _currentHeading));
        var notStabilized = heightAglFt is < 700 and > 250 &&
                            (Math.Abs(crossTrackM) > 250 || headingErrorDeg > 25);
        // Stabilized-approach gates at 1000 and 500 ft above the
        // threshold: speed VREF..VREF+20, sink within type limit,
        // configuration, on the glidepath and centreline. Failing
        // a gate = go-around, like a real stabilized check.
        foreach (var gateFt in new[] { 1000.0, 500.0 })
        {
            var already = gateFt > 750 ? _gate1000Checked : _gate500Checked;
            if (already || heightAglFt > gateFt) continue;
            if (gateFt > 750) _gate1000Checked = true;
            else _gate500Checked = true;
            var vrefKt = Profile.ApproachSpeedKts - 5.0;
            var glideDevFt = heightAglFt - glideAglFt;
            var failures = new List<string>();
            if (_currentSpeedKts < vrefKt - 2 ||
                _currentSpeedKts > vrefKt + 20)
                failures.Add($"speed {_currentSpeedKts:F0} kt " +
                             $"(VREF {vrefKt:F0}..{vrefKt + 20:F0})");
            if (_verticalSpeedFpm <
                -Profile.Type.StabilizedSinkLimitFpm)
                failures.Add($"sink {_verticalSpeedFpm:F0} fpm " +
                    $"(limit {Profile.Type.StabilizedSinkLimitFpm:F0}, " +
                    $"cat {Profile.Type.ApproachCategory})");
            if (!_gearDownCommanded || _flapTarget < 0.99)
                failures.Add("not in landing configuration");
            if (Math.Abs(glideDevFt) > Math.Max(60.0, gateFt * 0.15))
                failures.Add($"glide deviation {glideDevFt:F0} ft");
            if (Math.Abs(crossTrackM) > 150)
                failures.Add($"cross-track {crossTrackM:F0} m");
            _logger.LogInformation(
                "📐 Stabilized gate {Gate:F0} ft above threshold: " +
                "RA {Ra:F0} ft, speed {Speed:F0} kt, sink {Sink:F0} fpm, " +
                "glide dev {Dev:F0} ft, cross {Cross:F0} m -> {Verdict}",
                gateFt, RadioAltitudeFt, _currentSpeedKts,
                _verticalSpeedFpm, glideDevFt, crossTrackM,
                failures.Count == 0 ? "STABILIZED"
                                    : string.Join(", ", failures));
            if (failures.Count > 0)
            {
                StartGoAround(
                    $"not stabilized at {gateFt:F0} ft gate: " +
                    string.Join(", ", failures));
                return;
            }
        }
        // Landing clearance is physical now (audit 186 P0):
        // ATC anticipated separation authorizes landing while
        // the occupant is predicted to vacate, so the old 30 s
        // occupancy gate must not override that clearance; and
        // with ATC, no clearance by the decision gate = go
        // around, never land on strip/radio only.
        var landingCleared = AtcLandingCleared ||
            DateTime.UtcNow < AtcCustomLandingUntilUtc;
        if (RunwayOccupied && secondsToThreshold <= 12 &&
            !(AtcControlled && landingCleared &&
              secondsToThreshold > 6))
        {
            StartGoAround("runway occupied");
            return;
        }
        // Three separate conditions at the simulated
        // decision height (Test 191): approach minima
        // (visual reference), ATC clearance, runway safety
        // (handled above). Neither is renamed DA/DH/MAPt.
        if (AtcControlled &&
            heightAglFt <= Math.Max(50,
                AtcSimulatedDecisionHeightFt) &&
            (!AtcVisualReferenceAcquired || !landingCleared))
        {
            StartGoAround(!AtcVisualReferenceAcquired
                ? "approach minima not met at " +
                  "SIMULATED_DECISION_HEIGHT " +
                  $"{AtcSimulatedDecisionHeightFt:F0} ft: " +
                  "no visual reference"
                : "no landing clearance at " +
                  "SIMULATED_DECISION_HEIGHT " +
                  $"{AtcSimulatedDecisionHeightFt:F0} ft");
            return;
        }
        _windshearTimer = windshearLossKt > 14
            ? _windshearTimer + dt
            : Math.Max(0, _windshearTimer - dt * 1.5);
        if (_windshearTimer > 0.8 && heightAglFt is > 100 and < 1200)
        {
            StartGoAround(
                $"windshear (headwind loss {windshearLossKt:F0} kt)");
            return;
        }
        if ((unstable && heightAglFt is >= 500 and < 1200) || notStabilized)
        {
            StartGoAround(notStabilized
                ? $"not stabilized (cross {crossTrackM:F0} m, hdg err {headingErrorDeg:F0})"
                : $"weather/unstable (vgust {_turbulence.VerticalFpm:F0} fpm, " +
                  $"xwind {CrosswindKt:F0} kt)");
            return;
        }

        if (heightAglFt <= Profile.Type.FlareHeightFt)
        {
            _state = AircraftState.Landing;
            _stateEntryTime = DateTime.UtcNow;
            _logger.LogInformation(
                "▶ State: Landing (flare at {Dist:F0} m from threshold, " +
                "RA {Ra:F0} ft, thr elev {Thr:F0} ft)",
                AlongTrackFromThreshold(), RadioAltitudeFt,
                thresholdElevFt);
        }
    }

    private void UpdateLanding(double dt)
    {
        if (AtcControlled && AtcGoAroundOrdered)
        {
            AtcGoAroundOrdered = false;
            StartGoAround("ATC ordered: " + AtcReason);
            return;
        }
        // Progressive flare from this type's flare height: sink
        // scheduled by RA to its touchdown sink, pitch easing up
        // to about 4.5 degrees, speed bleeding
        // to VREF. No INITPOSITION at touchdown: re-initialising on the
        // ground snapped the aircraft up by the gear height. The ground
        // definition writes take over and the sim settles it.
        // Flare by radio altitude over the runway profile at this
        // point, so an uphill/downhill touchdown zone neither
        // floats nor drops the aircraft in.
        var touchdownGroundFt =
            RunwayGroundElevFt(AlongTrackFromThreshold());
        var heightAglFt = Math.Max(0.0,
            _currentAlt - _gearHeightFt - touchdownGroundFt);

        // Flare wings-level: de-crab with rudder, wings stay flat.
        _currentBank = Approach(_currentBank, 0, 8.0 * dt);
        _yawRateDegSec = Approach(_yawRateDegSec, 0, 4.0 * dt);
        SteerToRunwayCentreline(dt, maxYawRate: 2.0);
        MoveAlongHeading(dt, applyWind: true);
        // Head gust in the flare = float; lull = drop-in. The
        // speed target breathes with the gust, so touchdown point
        // disperses emergently and the long-touchdown go-around
        // below catches the bad tail of the distribution.
        _currentSpeedKts = Approach(_currentSpeedKts,
            Profile.ApproachSpeedKts - 8.0 +
            Math.Clamp(_turbulence.LongitudinalKt, -6, 9) * 0.5,
            2.0 * dt);

        var targetPitch = Math.Clamp(5.0 - heightAglFt * 0.05, 2.5, 5.0);
        _currentPitch = Approach(_currentPitch, targetPitch, 1.5 * dt);

        // Sink schedule scaled to this type: touchdown sink at
        // 0 ft RA rising to glide sink at flare height.
        // Heavier at landing weight touches firmer; light
        // floats and bounces (192 suspension maths).
        var landFrac = Math.Clamp(Profile.LandingWeightKg /
            Math.Max(1.0, Profile.Type.MaxLandingWeightKg),
            0.5, 1.0);
        var tdSink = Profile.Type.TouchdownSinkFpm *
            (0.82 + 0.33 * landFrac);
        var flareSinkFpm = Math.Clamp(
            -Math.Max(tdSink, tdSink + heightAglFt *
                (Profile.Type.StabilizedSinkLimitFpm / 1.35 - tdSink) /
                Math.Max(10.0, Profile.Type.FlareHeightFt)) +
            _turbulence.VerticalFpm * 0.7,
            -850.0, -60.0);
        _verticalSpeedFpm = Approach(_verticalSpeedFpm, flareSinkFpm, 340.0 * dt);
        _currentAlt += _verticalSpeedFpm / 60.0 * dt;

        if (_currentAlt <= touchdownGroundFt + _gearHeightFt)
        {
            var sinkFpm = Math.Abs(_verticalSpeedFpm);
            _groundAltitudeFt = SmoothedRunwayGroundFt(dt);
            // Gear arrives extended, then compresses under
            // the sink: body motion is the oleo ODE in the
            // rollout, not an instant VS=0 clamp (192).
            _oleoCompressionM = StaticCompressionM(
                Profile.LandingWeightKg) * 0.25;
            _oleoVelMs = sinkFpm / 196.85 * 0.65;
            _currentAlt = _groundAltitudeFt + _gearHeightFt +
                (StaticCompressionM(Profile.LandingWeightKg) -
                 _oleoCompressionM) * 3.28084;
            _exitRouteRequested = false;
            var tdDist = AlongTrackFromThreshold();
            _logger.LogInformation(
                "🛬 Touchdown {Dist:F0} m past threshold at {Speed:F0} kt, " +
                "sink {Sink:F0} fpm, bank {Bank:F1}°, drift {Drift:F0} m, " +
                "vgust {Vgust:F0} fpm, oleo {Oleo:F2} m",
                tdDist, _currentSpeedKts, sinkFpm,
                _currentBank + _windBankDeg,
                _lateralDriftM, _turbulence.VerticalFpm,
                _oleoCompressionM);
            // Long touchdown / cannot stop in remaining runway:
            // go around from the runway instead of overrunning.
            // Decided before spoilers/reverse deploy. Stopping
            // capability is autobrake MEDIUM (~3.0 m/s2); on a
            // short runway the rollout brakes that hard too.
            var remainingM = _runwayLengthM - tdDist;
            var speedMs = _currentSpeedKts * 0.514444;
            // Runway gradient in the stopping calculation: uphill
            // helps, downhill lengthens the roll.
            var brakeMs2 = Math.Max(1.5, 3.0 + 9.81 * RunwayGradient);
            var stoppingM = speedMs * speedMs / (2 * brakeMs2);
            if (tdDist > Math.Min(900.0, Math.Max(450.0, _runwayLengthM / 3.0)) || stoppingM > remainingM * 0.9)
            {
                _state = AircraftState.GoAround;
                _stateEntryTime = DateTime.UtcNow;
                _goAroundGearUpSent = false;
                _goAroundFlapsUpSent = false;
                SetFlaps(3);
                _logger.LogWarning(
                    "🛫 GO AROUND from runway: touchdown {Dist:F0} m, " +
                    "remaining {Rem:F0} m, stopping needs {Stop:F0} m",
                    tdDist, remainingM, stoppingM);
            }
            else if (_bounceCount < 2 && sinkFpm > 320 &&
                     _currentSpeedKts >
                         Profile.ApproachSpeedKts - 18)
            {
                // Bounce (192): restitution falls with weight
                // fraction and sink. Light + firm = airborne
                // again briefly; heavy = planted, deep oleo.
                var restitution = Math.Clamp(
                    0.58 - 0.45 * landFrac - sinkFpm / 1600.0,
                    0.06, 0.38);
                var reboundFpm = sinkFpm * restitution;
                if (reboundFpm > 170)
                {
                    _bounceCount++;
                    _verticalSpeedFpm = reboundFpm;
                    _currentAlt += 0.5;
                    _logger.LogInformation(
                        "🛬 Bounce {N}: sink {Sink:F0} fpm, " +
                        "rebound {Reb:F0} fpm (LW {Lw:F0} kg)",
                        _bounceCount, sinkFpm, reboundFpm,
                        Profile.LandingWeightKg);
                    return;
                }
                _state = AircraftState.Rollout;
                _stateEntryTime = DateTime.UtcNow;
                _rolloutSystemsSent = false;
                var neededMs2B = remainingM > 0
                    ? speedMs * speedMs / (2 * remainingM * 0.9)
                    : 3.0;
                _rolloutDecelKtS = Math.Clamp(
                    Math.Max(1.8, neededMs2B) / 0.514444, 3.5, 6.0);
                SetSpoilers(2);
                if (!_reverseOn) ToggleReverseThrust();
                _verticalSpeedFpm = 0;
            }
            else
            {
                _state = AircraftState.Rollout;
                _stateEntryTime = DateTime.UtcNow;
                _rolloutSystemsSent = false;
                var neededMs2 = remainingM > 0
                    ? speedMs * speedMs / (2 * remainingM * 0.9)
                    : 3.0;
                _rolloutDecelKtS = Math.Clamp(
                    Math.Max(1.8, neededMs2) / 0.514444, 3.5, 6.0);
                SetSpoilers(2);
                if (!_reverseOn) ToggleReverseThrust();
            }
        }
    }

    public void StartGoAround(string reason)
    {
        lock (_sync)
        {
            if (_state is not (AircraftState.FinalApproach or AircraftState.Landing
                               or AircraftState.Final))
                return;
            _state = AircraftState.GoAround;
            _stateEntryTime = DateTime.UtcNow;
            _goAroundGearUpSent = false;
            _goAroundFlapsUpSent = false;
        }
        SetFlaps(3);
        _logger.LogWarning("🛫 GO AROUND ({Reason}) at {Alt:F0} ft AGL, {Speed:F0} kt",
            reason, _currentAlt - GroundPlaneAltitudeFt, _currentSpeedKts);
    }

    private void UpdateGoAround(double dt)
    {
        // TOGA: pitch to 15 deg progressively, VS builds to ~2200 fpm,
        // gear up with positive climb, flaps retract in stages. Wind
        // keeps pushing; crab/bank stabilization applies as in climb.
        MoveAlongHeading(dt, applyWind: true);
        SteerToRunwayCentreline(dt, maxYawRate: 3.0);
        _currentSpeedKts = Approach(_currentSpeedKts, 165.0, 6.0 * dt);
        _currentPitch = Approach(_currentPitch, 15.0, 1.2 * dt);
        _verticalSpeedFpm = Approach(_verticalSpeedFpm,
            2200.0 * Profile.ClimbFactor * DensityRatio + _turbulence.VerticalFpm,
            500.0 * dt);
        _currentAlt += _verticalSpeedFpm / 60.0 * dt;

        var t = (DateTime.UtcNow - _stateEntryTime).TotalSeconds;
        if (t > 3 && _verticalSpeedFpm > 500 && !_goAroundGearUpSent)
        {
            _goAroundGearUpSent = true;
            SetGear(false);
        }
        if (t > 12 && !_goAroundFlapsUpSent)
        {
            _goAroundFlapsUpSent = true;
            SetFlaps(0);
        }
        if (_currentAlt > _groundAltitudeFt + 2000)
        {
            if (FullPattern || CurrentFlightPlan != null ||
                _runwayThreshold.HasValue)
            {
                // GATE->GATE: a go-around rejoins the circuit and tries
                // again instead of ending the pattern hovering at
                // 2000 ft. It keeps going around while the runway stays
                // occupied, until it is free (or Jon resets). With a
                // local flight plan it flies the missed approach
                // properly: DEP01 is the MAP01 point (6 km past the
                // threshold on runway heading), so it climbs straight
                // ahead first, then XWIND, then DWIND. Jumping straight
                // to XWIND cut diagonally across the circuit. An
                // airport-to-airport plan has no XWIND at the arrival
                // airport, so it rejoins at DWIND.
                CalculatePatternWaypoints();
                if (_flightPlanGuidance != null)
                {
                    _missedApproachRejoin =
                        CurrentFlightPlan?.Kind ==
                            FlightPlanKind.LocalCircuit &&
                        _flightPlanGuidance.SetActiveLegByName("DEP01");
                    if (!_missedApproachRejoin)
                        _flightPlanGuidance.SetActiveLegByName("DWIND");
                }
                if (_flightPlanGuidance != null)
                    ActiveFlightPlanLeg =
                        _flightPlanGuidance.ActiveLeg.Name;
                _state = AircraftState.Cruise;
                _stateEntryTime = DateTime.UtcNow;
                _logger.LogInformation("▶ Go-around: rejoining circuit for another approach");
            }
            else
            {
                _state = AircraftState.Complete;
                _stateEntryTime = DateTime.UtcNow;
                _logger.LogInformation("▶ Go-around complete at 2000 ft AGL (sin pista para circuito)");
            }
        }
    }

    private void UpdateRollout(double dt)
    {
        _currentBank = Approach(_currentBank, 0, 8.0 * dt);
        // Decelerate to taxi speed
        var timeInState = (DateTime.UtcNow - _stateEntryTime).TotalSeconds;

        // Vacate the runway as soon as speed allows: ask the caller
        // for an exit path to a holding/await point ahead, instead
        // of stopping on the runway and leaving wherever.
        if (!_exitRouteRequested && _currentSpeedKts <= 35.0 &&
            DateTime.UtcNow >= _exitRouteRetryAt &&
            RunwayExitProvider != null)
        {
            _exitRouteRequested = true;
            var exitPath = RunwayExitProvider(
                _currentLat, _currentLon, _runwayHeading);
            if (exitPath is { Count: >= 2 })
            {
                _taxiPath = exitPath;
                _currentWaypointIndex = 0;
                // Think while vacating: assign the stand now, from
                // the await point at the end of the exit route, so
                // the grey arrival route exists before touchdown
                // rollout even finishes.
                _precomputedStand = StandRouteProvider?.Invoke(
                    exitPath[^1].Latitude, exitPath[^1].Longitude);
                _state = AircraftState.RunwayExit;
                _stateEntryTime = DateTime.UtcNow;
                _logger.LogInformation(
                    "▶ State: RunwayExit ({Count} nodes to await point)",
                    exitPath.Count);
                return;
            }
            // Do not give up on the first null: the monotonic
            // filter may reject every candidate from this exact
            // spot, and a few seconds further on a later exit
            // can pass. Without the retry the rollout fell back
            // to reversing the taxi-out path from the runway.
            _exitRouteRequested = false;
            _exitRouteRetryAt = DateTime.UtcNow.AddSeconds(3);
            _logger.LogWarning(
                "No runway exit route found; retrying in 3 s");
        }
        
        if (_currentSpeedKts < 60 && !_rolloutSystemsSent)
        {
            _rolloutSystemsSent = true;
            SetSpoilers(0);
            if (_reverseOn) ToggleReverseThrust();
            SetFlaps(0);
        }
        if (timeInState > 10.0 && _currentSpeedKts <= TAXI_SPEED_KTS + 1.0)
        {
            // Taxi in on the arrival route when one was supplied.
            // Reversing the taxi-out path is only correct back at the
            // origin airport (local circuit / no flight plan); on an
            // airport-to-airport flight those nodes are on another
            // airport, so the flight ends at rollout until the
            // destination taxi graph is loaded by the caller.
            var taxiInPath = ArrivalTaxiPath ??
                (CurrentFlightPlan == null ||
                 CurrentFlightPlan.Kind == FlightPlanKind.LocalCircuit
                    ? _taxiPath
                    : null);
            if (taxiInPath != null && taxiInPath.Count > 0)
            {
                _state = AircraftState.TaxiIn;
                _stateEntryTime = DateTime.UtcNow;
                _currentWaypointIndex = 0;
                if (ArrivalTaxiPath != null)
                    _taxiPath = ArrivalTaxiPath;
                else
                    // Reverse taxi path for return
                    _taxiPath!.Reverse();
                _logger.LogInformation("▶ State: TaxiIn");
            }
            else
            {
                _state = AircraftState.Complete;
                _logger.LogInformation("▶ State: Complete");
            }
            return;
        }
        
        _currentSpeedKts = Approach(_currentSpeedKts, TAXI_SPEED_KTS, _rolloutDecelKtS * dt);
        // Steer back to the centreline during rollout instead of
        // integrating the touchdown heading off the side (190).
        SteerToRunwayCentreline(dt,
            maxYawRate: _currentSpeedKts > 80 ? 1.2 : 2.5);
        // Rollout on the oleo (192): smoothed pavement,
        // compression settling with one damped oscillation,
        // derotation rate scaled by fuselage length (long
        // aircraft lower the nose slower), nose-gear thump
        // absorbed by the same spring.
        _groundAltitudeFt = SmoothedRunwayGroundFt(dt);
        OleoStep(dt, StaticCompressionM(
            Profile.LandingWeightKg));
        var rolloutSeconds = (DateTime.UtcNow - _stateEntryTime).TotalSeconds;
        var targetPitch = (_currentSpeedKts > 100.0 && rolloutSeconds < 5.0) ? 5.0 : 0.0;
        var derotateRate = Math.Clamp(1.6 * 37.6 /
            Math.Max(8.0, Profile.Type.LengthMeters), 0.6, 2.4);
        _currentPitch = Approach(_currentPitch, targetPitch,
            derotateRate * dt);
        _currentAlt = GroundPlaneAltitudeFt +
            (StaticCompressionM(Profile.LandingWeightKg) -
             _oleoCompressionM) * 3.28084 +
            Math.Sin(Math.Max(0.0, _currentPitch) *
                Math.PI / 180.0) *
            Math.Clamp(Profile.Type.LengthMeters * 0.16,
                3.0, 13.0) * 3.28084;
        _verticalSpeedFpm = -_oleoVelMs * 196.85;
        var distMeters = _currentSpeedKts * 0.514444 * dt;
        
        var dLat = (distMeters / 111320.0) * Math.Cos(_currentHeading * Math.PI / 180.0);
        var dLon = (distMeters / (111320.0 * Math.Cos(_currentLat * Math.PI / 180.0))) * Math.Sin(_currentHeading * Math.PI / 180.0);
        
        _currentLat += dLat;
        _currentLon += dLon;
    }
    
    private void UpdateRunwayExit(double dt)
    {
        _currentBank = Approach(_currentBank, 0, 8.0 * dt);
        if (!_rolloutSystemsSent && _currentSpeedKts < 60)
        {
            _rolloutSystemsSent = true;
            SetSpoilers(0);
            if (_reverseOn) ToggleReverseThrust();
            SetFlaps(0);
        }
        if (_taxiPath == null || _currentWaypointIndex >= _taxiPath.Count)
        {
            // Stand already assigned while vacating: go straight
            // there without stopping at the await point.
            if (_precomputedStand is { } pre && pre.Path.Count >= 2)
            {
                _precomputedStand = null;
                _taxiPath = pre.Path;
                _currentWaypointIndex = 0;
                _arrivalParkingId = pre.ParkingId;
                _lastReplanWaypointIndex = -1;
                OriginStand = pre.StandName;
                EnterAwaitingFollowMeLocked(pre.StandName,
                    pre.Path.Count);
                return;
            }
            _state = AircraftState.AwaitingStand;
            _stateEntryTime = DateTime.UtcNow;
            _awaitingStandSince = DateTime.UtcNow;
            _logger.LogInformation(
                "⏸ Holding at await point, requesting stand assignment");
            return;
        }
        AdvancePastReachedWaypoints(passFinalWhenBehind: true);
        if (_currentWaypointIndex >= _taxiPath.Count) return;
        var waypoint = _taxiPath[_currentWaypointIndex];
        var bearing = Bearing(_currentLat, _currentLon,
                              waypoint.Latitude, waypoint.Longitude);
        // Sharp turn off gets true taxi turn speed: the old
        // 12 kt floor made turn radius wider than capture.
        var turnError = Math.Abs(WrapAngle(bearing - _currentHeading));
        var targetSpeed = turnError > 25.0
            ? TaxiSpeedForTurn(bearing)
            : Math.Min(Math.Max(TaxiSpeedForTurn(bearing), 12.0), 35.0);
        // Test 154: the exit ends at a holding point where the
        // aircraft waits for its follow-me, so brake
        // progressively into it instead of arriving at taxi
        // speed and freezing.
        var exitRemaining = RemainingPathMeters(
            _taxiPath, _currentWaypointIndex);
        if (exitRemaining < 100)
            targetSpeed = Math.Min(targetSpeed, Math.Max(
                StopSpeedCapKts(exitRemaining), 1.5));
        MoveToward(waypoint.Latitude, waypoint.Longitude, bearing,
                   targetSpeed, dt, onGround: true);
    }

    private void UpdateAwaitingStand(double dt)
    {
        // Stopped clear of the runway at the await point until a
        // suitable free stand is assigned, like a real arrival
        // waiting for its gate. Retry while none is free.
        _currentSpeedKts = Approach(_currentSpeedKts, 0, 5.0 * dt);
        _currentBank = 0;
        var waited = (DateTime.UtcNow - _awaitingStandSince).TotalSeconds;
        if (waited < 1.0) return;
        var assignment = _precomputedStand ??
            StandRouteProvider?.Invoke(_currentLat, _currentLon);
        _precomputedStand = null;
        if (assignment is { } route && route.Path.Count >= 2)
        {
            _taxiPath = route.Path;
            _currentWaypointIndex = 0;
            _arrivalParkingId = route.ParkingId;
            _lastReplanWaypointIndex = -1;
            OriginStand = route.StandName;
            EnterAwaitingFollowMeLocked(route.StandName,
                route.Path.Count);
        }
        else
        {
            _awaitingStandSince = DateTime.UtcNow;
            _logger.LogWarning(
                "⏸ No suitable free stand yet; holding at await point");
        }
    }

    // Caller holds _sync. Route to the stand exists, but
    // without ATC the arrival does not pass the holding point
    // until its follow-me car is ahead of it (Test 154).
    private void EnterAwaitingFollowMeLocked(string stand,
        int nodes)
    {
        _state = AircraftState.AwaitingFollowMe;
        _stateEntryTime = DateTime.UtcNow;
        _awaitingFollowMeSince = DateTime.UtcNow;
        _marshallerReleased = false;
        _logger.LogInformation(
            "🚗 Stand {Stand} ready ({Count} taxi nodes) " +
            "{Callsign}: holding for follow-me car",
            stand, nodes, Callsign);
    }

    private void UpdateAwaitingFollowMe(double dt)
    {
        // Progressive stop at the holding point, engines and
        // taxi lights stay on while waiting for the car.
        _currentSpeedKts = Approach(_currentSpeedKts, 0,
            1.3 * dt);
        _yawRateDegSec = Approach(_yawRateDegSec, 0, 5.0 * dt);
        _currentBank = 0;
        // Deadlock audit: GroundHandling drives the car in
        // logically even outside the visual bubble, so this
        // only fires if guidance never runs at all (manager
        // not ticking / route vanished). 120 s is far beyond
        // the car's rendezvous drive; then proceed unescorted
        // with a loud log instead of holding forever.
        if ((DateTime.UtcNow - _awaitingFollowMeSince)
                .TotalSeconds > 120)
        {
            _logger.LogWarning(
                "🚗 Follow-me never arrived {Callsign} after " +
                "120 s: proceeding to stand {Stand} " +
                "unescorted (deadlock failsafe)",
                Callsign, OriginStand);
            _state = AircraftState.TaxiIn;
            _stateEntryTime = DateTime.UtcNow;
        }
    }

    private void UpdateTaxiIn(double dt)
    {
        if (_taxiPath == null || _currentWaypointIndex >= _taxiPath.Count)
        {
            _state = AircraftState.Complete;
            ArrivalTime = DateTime.Now;
            _logger.LogInformation("✅ Flight cycle complete! At stand {Stand}", OriginStand);
            return;
        }
        
        // Intermediate corners pass abeam like the runway exit;
        // the final stand node stays precise so it parks on it.
        AdvancePastReachedWaypoints(passFinalWhenBehind: false,
            finalCaptureMeters: 3.0);
        if (_currentWaypointIndex >= _taxiPath.Count) return;

        // Replan once per waypoint reached, never on the final
        // stand node: the provider only returns a route when it
        // is clearly shorter and still coherent (named streets,
        // no extra runway crossing, no U-turn), so this cannot
        // oscillate between two similar routes.
        if (ArrivalReplanProvider != null &&
            _arrivalParkingId >= 0 &&
            _currentWaypointIndex != _lastReplanWaypointIndex &&
            _currentWaypointIndex < _taxiPath.Count - 1)
        {
            _lastReplanWaypointIndex = _currentWaypointIndex;
            var remaining = _taxiPath
                .Skip(_currentWaypointIndex).ToList();
            var replanned = ArrivalReplanProvider(
                _currentLat, _currentLon, _currentHeading,
                remaining, _arrivalParkingId);
            if (replanned is { } route && route.Path.Count >= 2)
            {
                _taxiPath = route.Path;
                _currentWaypointIndex = 0;
                _lastReplanWaypointIndex = -1;
                OriginStand = route.StandName;
                _logger.LogInformation(
                    "🅿 Arrival route replanned to {Stand} " +
                    "({Count} taxi nodes)",
                    route.StandName, route.Path.Count);
                return;
            }
        }

        var waypoint = _taxiPath[_currentWaypointIndex];

        var bearing = Bearing(_currentLat, _currentLon, waypoint.Latitude, waypoint.Longitude);
        // Test 151: progressive braking into the gate on the
        // distance profile, creep for the last metres.
        var stopCap = StopSpeedCapKts(
            RemainingPathMeters(_taxiPath, _currentWaypointIndex));
        MoveToward(waypoint.Latitude, waypoint.Longitude, bearing,
            Math.Min(TaxiSpeedForTurn(bearing),
                Math.Max(stopCap, 1.2)), dt, onGround: true);
    }

    private double TaxiSpeedForTurn(double bearing)
    {
        var error = Math.Abs(WrapAngle(bearing - _currentHeading));
        var straight = Profile.Type.TaxiSpeedKts;
        return error > 40 ? Profile.Type.TaxiTurnSpeedKts * 0.7
            : error > 25 ? Profile.Type.TaxiTurnSpeedKts
            : error > 12 ? straight * 0.8
            : straight;
    }

    // Caller holds _sync (kinematics). Reverse along the route
    // already driven, ~90 m or to the route start, then wait.
    private void BeginDeadlockYieldLocked()
    {
        var tow = new List<TaxiNode>();
        var travelled = 0.0;
        var prevLat = _currentLat;
        var prevLon = _currentLon;
        if (_taxiPath != null)
        {
            for (var i = _currentWaypointIndex - 1;
                 i >= 0 && travelled < 90.0; i--)
            {
                travelled += Distance(prevLat, prevLon,
                    _taxiPath[i].Latitude, _taxiPath[i].Longitude);
                tow.Add(_taxiPath[i]);
                prevLat = _taxiPath[i].Latitude;
                prevLon = _taxiPath[i].Longitude;
            }
        }
        if (tow.Count == 0 || travelled < 25.0)
        {
            // No route behind (just started): straight back.
            var back = (_currentHeading + 180.0) *
                Math.PI / 180.0;
            tow = new List<TaxiNode>
            {
                new()
                {
                    NodeId = "YIELD-BACK",
                    Latitude = _currentLat +
                        70.0 * Math.Cos(back) / 111320.0,
                    Longitude = _currentLon +
                        70.0 * Math.Sin(back) /
                        (111320.0 * Math.Cos(
                            _currentLat * Math.PI / 180.0)),
                    NodeType = "TAXI"
                }
            };
            travelled = 70.0;
        }
        // Pull sideways into a bay at the end: reversing along
        // the centreline alone leaves the yielder exactly where
        // the priority aircraft needs to drive through.
        var side = (_currentHeading + 90.0) * Math.PI / 180.0;
        var lastTow = tow[^1];
        tow.Add(new TaxiNode
        {
            NodeId = "YIELD-BAY",
            Latitude = lastTow.Latitude +
                28.0 * Math.Cos(side) / 111320.0,
            Longitude = lastTow.Longitude +
                28.0 * Math.Sin(side) /
                (111320.0 * Math.Cos(
                    lastTow.Latitude * Math.PI / 180.0)),
            NodeType = "TAXI"
        });
        travelled += 28.0;
        _towPath = tow;
        _towIndex = 0;
        _towStartHeading = _currentHeading;
        _towFinalHeading = _currentHeading;
        _towTotalMeters = travelled;
        _towDoneMeters = 0;
        _towResumeState = _state;
        _towResumeWaypointIndex = _currentWaypointIndex;
        _towWaitClear = false;
        _deadlockYielding = true;
        _yieldCooldownUntil = DateTime.UtcNow.AddSeconds(45);
        _currentSpeedKts = 0;
        _state = AircraftState.Pushback;
        _stateEntryTime = DateTime.UtcNow;
        _logger.LogWarning(
            "🚜 NOSE-TO-NOSE: {Callsign} (priority {Prio}) " +
            "towed back {Meters:F0} m to let traffic pass",
            Callsign, GroundPriority, travelled);
        DispatchTugLocked();
    }

    private void MoveToward(double targetLat, double targetLon, double bearing, double speedKts, double dt, bool onGround)
    {
        // Smooth steering: yaw rate proportional to heading error (turns
        // ease in and out), capped by turn radius on the ground / standard
        // rate in the air, with the yaw rate itself acceleration-limited so
        // the nose never snaps. Position integrates along the heading, not
        // along the target bearing, so the aircraft arcs through corners
        // instead of translating sideways relative to its nose.
        MoveWithDesiredHeading(bearing, speedKts, dt, onGround);
    }

    private void MoveWithDesiredHeading(double desiredHeading, double speedKts,
                                        double dt, bool onGround)
    {
        // Test 185 ATC ground block reservation: progressive
        // stop, never a snap. Plane awareness below remains the
        // independent safety net.
        if (onGround && AtcControlled && AtcGroundHold &&
            _state is AircraftState.TaxiOut or AircraftState.TaxiIn)
            speedKts = 0;
        else if (onGround && AtcControlled &&
                 AtcSpeedCapKt.HasValue &&
                 _state is AircraftState.TaxiOut or
                     AircraftState.TaxiIn)
            speedKts = Math.Min(speedKts, AtcSpeedCapKt.Value);
        // Nose-to-nose deadlock (Test 147): two aircraft head-on
        // on one taxiway both used to stop forever. The lower
        // priority one is towed backwards ~90 m along its own
        // route and waits; the priority one holds until clear.
        if (onGround && _state is AircraftState.TaxiOut or
            AircraftState.TaxiIn)
        {
            foreach (var t in _traffic)
            {
                if (t.State is not (AircraftState.TaxiOut or
                        AircraftState.TaxiIn or
                        AircraftState.MarshallerGuidance))
                    continue;
                var d = Distance(_currentLat, _currentLon,
                    t.Lat, t.Lon);
                if (d > 100) continue;
                var bearingTo = Bearing(_currentLat, _currentLon,
                    t.Lat, t.Lon);
                var headOn =
                    Math.Abs(WrapAngle(bearingTo -
                        _currentHeading)) < 25.0 &&
                    Math.Abs(WrapAngle(t.Heading -
                        _currentHeading)) > 150.0;
                if (!headOn) continue;
                speedKts = 0;
                if (GroundPriority > t.Priority &&
                    d < 80 && t.SpeedKts < 4 &&
                    DateTime.UtcNow > _yieldCooldownUntil)
                {
                    _deadlockSince ??= DateTime.UtcNow;
                    if ((DateTime.UtcNow - _deadlockSince.Value)
                            .TotalSeconds > 3.0)
                    {
                        _deadlockSince = null;
                        BeginDeadlockYieldLocked();
                        return;
                    }
                }
                else if (GroundPriority <= t.Priority)
                    _deadlockSince = null;
            }
            if (speedKts > 0) _deadlockSince = null;
        }
        // Follow-me guide (Test 152): hold 45-55 m behind the
        // car. Below 45 m brake progressively to a stop; above
        // 55 m normal taxi speed closes the gap.
        if (onGround && _followMeActive &&
            _state is AircraftState.TaxiOut or
                AircraftState.TaxiIn or
                AircraftState.RunwayExit)
        {
            // Never overtake: at any gap the cap is the car's
            // own speed plus a closing allowance that vanishes
            // at the 50 m station. A stopped car = full stop
            // once the gap closes to station.
            var cap = _followMeGapM < 45
                ? Math.Max(0.0, (_followMeGapM - 36.0) * 0.45)
                : _followMeSpeedKts + Math.Max(0.0,
                    (_followMeGapM - 50.0) * 0.25);
            speedKts = Math.Min(speedKts, cap);
        }
        // Follow the aircraft ahead with a physical nose-to-tail
        // gap (Test 190). The old 60 m datum-to-datum stop left
        // ~5 m behind an A320 for a widebody and overlapped two
        // A380s; Jon's rule is 40-100 m of clear gap. Geometry is
        // ahead/lateral in the follower frame so a leader in a
        // queue curve is still seen (35 deg bearing cone missed it).
        if (onGround && _state is AircraftState.TaxiOut or
            AircraftState.TaxiIn or AircraftState.RunwayExit or
            AircraftState.LineUp)
        {
            foreach (var t in _traffic)
            {
                if (t.State is AircraftState.NotSpawned or
                    AircraftState.Airborne or
                    AircraftState.FinalApproach or
                    AircraftState.Final or AircraftState.Base or
                    AircraftState.Downwind or
                    AircraftState.GoAround or AircraftState.Climb or
                    AircraftState.Cruise or AircraftState.Landing)
                    continue;
                var d = Distance(_currentLat, _currentLon, t.Lat, t.Lon);
                if (d > 280) continue;
                if (t.State is AircraftState.Pushback or
                        AircraftState.Towing && d >= 35)
                    continue;
                var bearingTo = Bearing(_currentLat, _currentLon, t.Lat, t.Lon);
                var relDeg = WrapAngle(bearingTo - _currentHeading);
                var aheadM = d * Math.Cos(relDeg * Math.PI / 180.0);
                var lateralM = d * Math.Sin(relDeg * Math.PI / 180.0);
                if (aheadM <= 0 || Math.Abs(lateralM) > 32) continue;
                if (Math.Abs(WrapAngle(t.Heading - _currentHeading)) > 75 &&
                    t.State != AircraftState.HoldingShort)
                    continue;
                var heavy = Profile.Type.LengthMeters > 55 ||
                            t.LengthMeters > 55;
                var desiredGapM = heavy ? 65.0 : 50.0;
                var gapM = aheadM
                    - 0.48 * Profile.Type.LengthMeters
                    - 0.52 * t.LengthMeters;
                var excessM = gapM - desiredGapM;
                // Closing allowance vanishes at the desired gap
                // and goes negative inside it, so a moving leader
                // reopens the gap instead of being tailgated at
                // its own speed; a stopped leader = full stop.
                var closingKt = Math.Sign(excessM) * Math.Min(6.0,
                    Math.Sqrt(2 * 0.25 * Math.Abs(excessM)) / 0.514444);
                var capKt = Math.Max(0, t.SpeedKts + closingKt);
                if (excessM < 0 && t.SpeedKts < 1) capKt = 0;
                speedKts = Math.Min(speedKts, capKt);
            }
        }
        // Test 151: ground speed changes are progressive
        // (about 0.6 m/s2 braking), not the old 3.5 kt/s grab.
        var rateKtsPerSec = onGround
            ? (_currentSpeedKts < speedKts ? 1.4 : 1.3)
            : (_currentSpeedKts < speedKts ? 2.0 : 3.5);
        _currentSpeedKts = Approach(_currentSpeedKts, speedKts,
                                    rateKtsPerSec * dt);
        var headingError = WrapAngle(desiredHeading - _currentHeading);
        _steeringInputDeg = Math.Clamp(headingError * 1.6, -65, 65);
        var speedMs = _currentSpeedKts * 0.514444;
        var maxYawRate = onGround
            ? Math.Clamp(Math.Max(speedMs, 1.0) / 25.0 * 180.0 / Math.PI, 2.5, 8.0)
            // Airborne: standard rate at pattern speed, bank-limited
            // (25 deg) at en-route speed. A fixed 3 deg/s at 450 kt
            // would need ~51 deg of bank and turn far tighter than a
            // real airliner, which also breaks fly-by anticipation.
            : Math.Min(3.0, Math.Max(0.5,
                9.81 * Math.Tan(25.0 * Math.PI / 180.0) /
                Math.Max(speedMs, 1.0) * 180.0 / Math.PI));
        var desiredYawRate = Math.Clamp(headingError * 0.8, -maxYawRate, maxYawRate);
        _yawRateDegSec = Approach(_yawRateDegSec, desiredYawRate,
                                  (onGround ? 5.0 : 3.0) * dt);
        _currentHeading = NormalizeHeading(_currentHeading + _yawRateDegSec * dt);

        MoveAlongHeading(dt, applyWind: !onGround);

        if (!onGround)
        {
            // Coordinated-turn bank: tan(bank) = v * omega / g
            var omegaRad = _yawRateDegSec * Math.PI / 180.0;
            var targetBank = Math.Clamp(
                Math.Atan2(speedMs * omegaRad, 9.81) * 180.0 / Math.PI, -25.0, 25.0);
            _currentBank = Approach(_currentBank, targetBank, 15.0 * dt);
        }
        else
        {
            _currentBank = 0;
            _currentAlt = GroundPlaneAltitudeFt;
            _verticalSpeedFpm = 0;
        }
    }

    private static double Approach(double current, double target, double maxDelta)
        => current < target
            ? Math.Min(target, current + maxDelta)
            : Math.Max(target, current - maxDelta);

    private static double WrapAngle(double angle)
    {
        while (angle > 180) angle -= 360;
        while (angle < -180) angle += 360;
        return angle;
    }

    private static double NormalizeHeading(double heading)
    {
        heading %= 360.0;
        return heading < 0 ? heading + 360.0 : heading;
    }

    private bool IsOnGroundState() =>
        (_state is AircraftState.Parked or AircraftState.TaxiOut or AircraftState.TaxiIn
            or AircraftState.MarshallerGuidance
            or AircraftState.RunwayExit or AircraftState.AwaitingStand
            or AircraftState.AwaitingFollowMe
            or AircraftState.HoldingShort or AircraftState.Rollout or AircraftState.RejectedTakeoff or AircraftState.Pushback or AircraftState.Towing or AircraftState.Complete) ||
        ((_state == AircraftState.TakingOff || _state == AircraftState.Takeoff) &&
            !_liftoffSent) ||
        (_state == AircraftState.Landing && _currentAlt <= GroundPlaneAltitudeFt + 5);

    // Caller must hold _sync. Altitude is converted from the internal
    // reference point to geometric altitude (see exporter docs).
    private void ExportSnapshotLocked(bool force = false)
    {
        var snapshot = new TrafficBrainAircraftSnapshot(
            Hex: BridgeHex,
            Callsign: BridgeCallsign,
            Registration: BridgeRegistration,
            Type: BridgeTypeCode,
            Lat: _currentLat,
            Lon: _currentLon,
            AltFt: Math.Max(_groundAltitudeFt, _currentAlt - GearHeightFt),
            SpeedKts: _currentSpeedKts,
            Heading: _currentHeading,
            VerticalSpeedFpm: _verticalSpeedFpm,
            OnGround: IsOnGroundState(),
            Phase: _state switch
            {
                AircraftState.Parked => "parked",
                AircraftState.TaxiOut or AircraftState.TaxiIn or
            AircraftState.MarshallerGuidance or
            AircraftState.RunwayExit or AircraftState.AwaitingStand or
            AircraftState.AwaitingFollowMe => "taxi",
                AircraftState.HoldingShort => "holding_short",
                AircraftState.Pushback => "pushback",
                AircraftState.Towing => "towing",
                AircraftState.Takeoff or AircraftState.TakingOff => "takeoff",
                AircraftState.Climb => "climb",
                AircraftState.Cruise or AircraftState.Airborne => "cruise",
                AircraftState.Downwind => "downwind",
                AircraftState.Base => "base",
                AircraftState.Final or AircraftState.FinalApproach => "final",
                AircraftState.Landing => "landing",
                AircraftState.Rollout => "rollout",
                AircraftState.Complete => "complete",
                _ => "unknown",
            },
            TimestampMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        JsonExporter.Export(new[] { snapshot }, force);
    }

    /// <summary>
    /// Keep the bridge snapshot fresh while no phase is running
    /// (paused, or parked for inspection after TAXI completes).
    /// UpdateKinematics only runs during a phase, and the Node side
    /// drops snapshots older than 5 s, so without this heartbeat
    /// LiveTraffic would despawn a live aircraft. 1 Hz is plenty
    /// for a reader polling at 1 Hz.
    /// </summary>
    public void PublishBridgeHeartbeat()
    {
        if (!UseLiveTrafficBridge) return;
        lock (_sync)
        {
            if (_state == AircraftState.NotSpawned) return;
            var now = DateTime.UtcNow;
            if (now - _lastBridgeHeartbeatUtc < TimeSpan.FromSeconds(1)) return;
            _lastBridgeHeartbeatUtc = now;
            ExportSnapshotLocked(force: true);
        }
    }

    private void SendPositionToSim(SimConnect sc)
    {
        var objectId = _aircraftObjectId!.Value;

        // Phase A: the object is frozen and released from the AI, so a
        // single full position write per frame is authoritative in
        // every state, ground included. No ground/air split, no
        // INITPOSITION, no ground snap fighting us.
        // Crab into wind when airborne (decrab in the flare), bank
        // into wind on the ground roll and in crosswind, gust wobble.
        var airborne = !IsOnGroundState();
        var crabTarget = 0.0;
        if (airborne && _currentSpeedKts > 60)
        {
            crabTarget = Math.Asin(Math.Clamp(
                CrosswindKt / Math.Max(60, _currentSpeedKts), -0.4, 0.4)) * 180 / Math.PI;
            if (_state == AircraftState.Landing)
                crabTarget *= Math.Clamp((_currentAlt - GroundPlaneAltitudeFt) / 50.0, 0, 1);
        }
        _crabDeg = Approach(_crabDeg, crabTarget,
            (_state == AircraftState.Landing ? 4.0 : 1.5) * _lastDt);
        // No visual bank on the ground: aileron into wind is a control
        // surface, not a wing dip. Parked/taxi/static stay level.
        var heightAgl = Math.Max(0.0, _currentAlt - GroundPlaneAltitudeFt);
        // Crab approach is wings-level; only in the flare does the
        // pilot trade crab for wing-low into wind (decrab), fading
        // to level at touchdown so the gear takes no side load.
        // (The old -Crosswind term banked AWAY from the wind.)
        var wingLowDeg = _state == AircraftState.Landing
            ? Math.Clamp(CrosswindKt * 0.18, -5, 5) *
              Math.Clamp(1.0 - heightAgl / 50.0, 0, 1)
            : 0.0;
        var bankTarget = airborne
            ? Math.Clamp(wingLowDeg + _turbulence.RollDisturbanceDeg,
                         -7, 7)
              * Math.Clamp(heightAgl / 200.0, 0.15, 1.0)
            : 0.0;
        // Correction lag: the disturbance arrives first, the pilot
        // (this Approach) visibly wins it back over ~1 s, slower
        // in a widebody than in a regional jet.
        _windBankDeg = Approach(_windBankDeg, bankTarget,
            (2.0 + 2.5 * Profile.RollResponseFactor) * _lastDt);
        _windPitchDeg = Approach(_windPitchDeg,
            airborne ? _turbulence.PitchDisturbanceDeg : 0,
            3.0 * _lastDt);

        // Lateral drift: crosswind + bursts push the aircraft sideways
        // off track, strongest just after liftoff and in the flare;
        // centreline steering slowly wins it back.
        if (airborne)
        {
            // Wind FROM the right pushes the aircraft LEFT
            // (downwind): the old sign drifted it into the wind.
            // Real dt, not a fixed 16 ms, so frame rate cannot
            // change the physics; centreline steering wins it back.
            var driftRateMs = (-CrosswindKt * 0.18 -
                _turbulence.LateralKt * 0.55 *
                Profile.RollResponseFactor) * 0.514444;
            _lateralDriftM += driftRateMs * _lastDt;
            _lateralDriftM *= Math.Exp(-_lastDt / 6.0);
            // Test 190: on final/flare the visual offset must
            // stay well inside a 45 m runway (half-width 22.5 m);
            // +-30 m put the centreline datum off the edge.
            var driftCapM = _state is AircraftState.FinalApproach
                    or AircraftState.Final or AircraftState.Landing
                ? 8.0 : 18.0;
            _lateralDriftM = Math.Clamp(_lateralDriftM,
                -driftCapM, driftCapM);
        }
        else
        {
            // Never snap to zero at touchdown: that was a sideways
            // teleport of up to 60 m in one frame. Rollout steering
            // absorbs the offset over ~1.5 s instead.
            // Rate-limited absorb (max 1.5 m/s sideways), never
            // the old exponential snap that slid the aircraft
            // across the runway in rollout (Test 190).
            _lateralDriftM = Approach(_lateralDriftM, 0,
                1.5 * _lastDt);
            if (Math.Abs(_lateralDriftM) < 0.05) _lateralDriftM = 0;
        }
        var driftHdg = (_currentHeading + 90) * Math.PI / 180.0;
        var driftLat = _currentLat + _lateralDriftM / 111320.0 * Math.Cos(driftHdg);
        var driftLon = _currentLon + _lateralDriftM /
            (111320.0 * Math.Cos(_currentLat * Math.PI / 180.0)) * Math.Sin(driftHdg);

        var pos = new AirPositionData
        {
            Latitude = driftLat,
            Longitude = driftLon,
            Altitude = _currentAlt,
            Pitch = -(_currentPitch + _windPitchDeg),
            Bank = -(_currentBank + _windBankDeg),
            Heading = NormalizeHeading(_currentHeading + _crabDeg)
        };
        sc.SetDataOnSimObject(DataDefinition.AirPosition, objectId,
                              SIMCONNECT_DATA_SET_FLAG.DEFAULT, pos);
        _simConnect.NotePoseWrite(sc,
            $"def=12 AirPosition object={objectId} {Callsign}");

        // Body velocity, fork-style: written about once a second or on
        // a big change, zero on the ground. Writing it every frame can
        // wake the sim physics between position writes and snap the
        // frozen object back to the ground after liftoff.
        // Ramp flap surfaces towards target and write them.
        _flapCurrent = Approach(_flapCurrent, _flapTarget, 0.25 * _lastDt); // real dt (Test 146), not fixed 16 ms
        // Test 190: surfaces/axis events at most 10 Hz and only
        // on change. Six SimConnect calls per aircraft per frame
        // (also parked) saturated the pump and stuttered the sim.
        var surfacesDue = (DateTime.UtcNow - _lastSurfacesWriteUtc)
            .TotalSeconds >= 0.1;
        if (surfacesDue)
        {
        sc.SetDataOnSimObject(DataDefinition.FlapSurfaces, objectId,
            SIMCONNECT_DATA_SET_FLAG.DEFAULT, new FlapSurfacesData
            {
                TrailingLeft = _flapCurrent,
                TrailingRight = _flapCurrent,
                LeadingLeft = Math.Min(1, _flapCurrent * 1.5),
                LeadingRight = Math.Min(1, _flapCurrent * 1.5)
            });

        // Control surfaces follow the movement: ailerons against
        // bank/yaw, elevator with pitch rate, rudder with steering
        // and de-crab. (No nose-wheel datum: not settable, see
        // ControlSurfacesData.)
        _pitchRateApprox = Approach(_pitchRateApprox,
            (_currentPitch - _previousPitch) / Math.Max(0.004, _lastDt),
            0.5);
        _previousPitch = _currentPitch;
        // Flight-control check while lining up: surfaces sweep
        // once, like the real before-takeoff check.
        var checkPhase = _state == AircraftState.LineUp
            ? Math.Sin((DateTime.UtcNow - _stateEntryTime).TotalSeconds * 2.2)
            : 0.0;
        var aileronDeg = Math.Clamp(
            -_currentBank * 2.5 - _windBankDeg * 2.0 +
            _yawRateDegSec * 8.0 + checkPhase * 18.0, -25, 25);
        var elevatorDeg = Math.Clamp(
            _pitchRateApprox * 12.0 + checkPhase * 14.0, -20, 25);
        var rudderDeg = airborne
            ? Math.Clamp(_yawRateDegSec * 5.0 - _crabDeg * 1.5, -25, 25)
            : Math.Clamp(_steeringInputDeg * 0.6 + checkPhase * 16.0, -25, 25);
        const double degToRad = Math.PI / 180.0;
        sc.SetDataOnSimObject(DataDefinition.ControlSurfaces, objectId,
            SIMCONNECT_DATA_SET_FLAG.DEFAULT, new ControlSurfacesData
            {
                AileronLeft = aileronDeg * degToRad,
                AileronRight = -aileronDeg * degToRad,
                Elevator = elevatorDeg * degToRad,
                Rudder = rudderDeg * degToRad
            });
        // Alternative surface path: axis events (some AI models
        // ignore DEFLECTION vars; Jon: rudder still frozen).
        // Values -16383..16383, sent to this object only.
        static uint Axis(double deg, double max) =>
            (uint)(int)Math.Clamp(deg / max * 16383, -16383, 16383);
        sc.TransmitClientEvent(objectId, ClientEvent.AxisAilerons,
            Axis(aileronDeg, 25), EventGroup.Highest,
            SIMCONNECT_EVENT_FLAG.GROUPID_IS_PRIORITY);
        sc.TransmitClientEvent(objectId, ClientEvent.AxisElevator,
            Axis(elevatorDeg, 25), EventGroup.Highest,
            SIMCONNECT_EVENT_FLAG.GROUPID_IS_PRIORITY);
        sc.TransmitClientEvent(objectId, ClientEvent.AxisRudder,
            Axis(rudderDeg, 25), EventGroup.Highest,
            SIMCONNECT_EVENT_FLAG.GROUPID_IS_PRIORITY);
        _lastSurfacesWriteUtc = DateTime.UtcNow;
        }

        // Test 7 isolation: no velocity writes at all. The ~1 s
        // teleport pattern matched the velocity-write cadence.
        if (false)
        {
        var onGround = IsOnGroundState();
        var velKts = onGround ? 0.0 : _currentSpeedKts;
        var now = DateTime.UtcNow;
        if (velKts != _lastVelocityWrittenKts &&
            ((now - _lastVelocityWriteUtc).TotalSeconds >= 1.0 ||
             Math.Abs(velKts - _lastVelocityWrittenKts) >= 15.0 ||
             velKts == 0.0))
        {
            _lastVelocityWrittenKts = velKts;
            _lastVelocityWriteUtc = now;
            var velData = new AircraftVelocityData
            {
                VelocityBodyX = 0,
                VelocityBodyY = 0,
                VelocityBodyZ = velKts * 0.514444
            };
            sc.SetDataOnSimObject(DataDefinition.AircraftVelocity, objectId,
                                  SIMCONNECT_DATA_SET_FLAG.DEFAULT, velData);
        }
        }
    }

    private void CalculatePatternWaypoints()
    {
        if (!_runwayThreshold.HasValue) return;
        var (tLat, tLon) = _runwayThreshold.Value;
        // Generic approach procedure from threshold + heading only:
        // same geometry at every airport, no LEBL-specific chart.
        _approach = new ApproachProcedure(tLat, tLon, _runwayHeading);
        _downwindPoint = _approach.DownwindEnd;
        _basePoint = _approach.FinalIntercept;
        _finalPoint = (tLat, tLon);
        _logger.LogInformation(
            "Approach: downwind end {DLat:F4},{DLon:F4} final intercept {FLat:F4},{FLon:F4} ({Dist:F0} m)",
            _downwindPoint.Value.Lat, _downwindPoint.Value.Lon,
            _basePoint.Value.Lat, _basePoint.Value.Lon,
            ApproachProcedure.FinalInterceptMeters);
    }

    private double Distance(double lat1, double lon1, double lat2, double lon2)
    {
        const double R = 6371000.0;
        var dLat = (lat2 - lat1) * Math.PI / 180.0;
        var dLon = (lon2 - lon1) * Math.PI / 180.0;
        var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                Math.Cos(lat1 * Math.PI / 180.0) * Math.Cos(lat2 * Math.PI / 180.0) *
                Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        var c = 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
        return R * c;
    }
    
    private double Bearing(double lat1, double lon1, double lat2, double lon2)
    {
        var dLon = (lon2 - lon1) * Math.PI / 180.0;
        var lat1Rad = lat1 * Math.PI / 180.0;
        var lat2Rad = lat2 * Math.PI / 180.0;
        var y = Math.Sin(dLon) * Math.Cos(lat2Rad);
        var x = Math.Cos(lat1Rad) * Math.Sin(lat2Rad) -
                Math.Sin(lat1Rad) * Math.Cos(lat2Rad) * Math.Cos(dLon);
        var bearing = Math.Atan2(y, x) * 180.0 / Math.PI;
        return (bearing + 360.0) % 360.0;
    }
    
    public void Despawn()
    {
        _simConnect.RemoveTug(TugKey);
        UnsubscribeObjectInfo();
        if (_aircraftObjectId.HasValue)
        {
            var objectId = _aircraftObjectId.Value;
            _simConnect.Enqueue(sc =>
            {
                try
                {
                    sc.AIRemoveObject(objectId, RemoveRequest);
                    _logger.LogInformation("Aircraft despawned");
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to despawn");
                }
            });
        }
        
        // State first, then clear the file: a VisualFrame tick between
        // the two must not re-export a snapshot after the clear.
        lock (_sync)
        {
            _aircraftObjectId = null;
            _spawnPending = false;
            _lastSpawn = null;
            _state = AircraftState.NotSpawned;
            // So a despawned arrival is not counted as still
            // coming by the spawn-stagger check.
            _currentAlt = 0;
            _currentSpeedKts = 0;
            // A fresh object starts with lights off and no pattern:
            // forget the sent light mask or the automatic sequence
            // would skip re-sending it, and clear FullPattern or the
            // next TAXI test would line up and take off by itself.
            _lastLightMask = -1;
            FullPattern = false;
            CurrentFlightPlan = null;
            _flightPlanGuidance = null;
            _missedApproachRejoin = false;
            ActiveFlightPlanLeg = "-";
            ArrivalTaxiPath = null;
            _precomputedStand = null;
            _arrivalParkingId = -1;
            _lastReplanWaypointIndex = -1;
            _approach = null;
            _downwindPoint = null;
            _basePoint = null;
            _finalPoint = null;
            _currentSpeedKts = 0;
            _verticalSpeedFpm = 0;
            _yawRateDegSec = 0;
            _spawnAttemptIndex = 0;
            _towPath = null;
            _towWaitClear = false;
            _towWaitTugClear = false;
            _deadlockYielding = false;
            _pushbackDone = false;
            _marshallerStand = null;
            _followMeActive = false;
            _marshallerReleased = false;
            _wingwalkerHold = false;
            _enginesRunning = false;
            _apuRunning = false;
            _groundPowerConnected = false;
            _shutdownAtStand = false;
            ArrivalStandPose = null;
            AtcGroundHold = false;
            AtcCustomHold = false;
            AtcLineUpCleared = false;
            AtcTakeoffCleared = false;
            AtcLandingCleared = false;
            AtcGoAroundOrdered = false;
            AtcSpeedCapKt = null;
            AtcTargetAltitudeFt = null;
            AtcTargetHeadingDeg = null;
            AtcTargetSpeedKt = null;
            AtcSquawkOverride = null;
            AtcPriority = false;
        }

        if (UseLiveTrafficBridge)
            JsonExporter.Clear();
    }    
    public (double Lat, double Lon)? GetCurrentPosition()
    {
        lock (_sync)
        {
            // Bridge mode has no SimConnect object; the state machine
            // position is still real and the UI marker needs it.
            if (!_aircraftObjectId.HasValue &&
                !(UseLiveTrafficBridge && _state != AircraftState.NotSpawned))
                return null;
            return (_currentLat, _currentLon);
        }
    }
}

