using Microsoft.Extensions.Logging;
using TrafficBrain.AirportData;

namespace TrafficBrain.SimInterface;

public enum GroundServiceState { Pending, InProgress, Done }

// Test 158 (Jon): no percentages anywhere. A service takes
// as long as it takes in the sim; the app marks it done
// only when its vehicle (or its people) have physically
// left, never from a simulated percentage/clock.
public sealed record GroundServiceStatus(
    string Name, string Detail, GroundServiceState State);

public sealed record TurnaroundStatus(
    string Callsign,
    IReadOnlyList<GroundServiceStatus> Services, bool Active);

/// <summary>
/// Turnaround / ground handling (Test 149). For every parked
/// TrafficBrain aircraft inside a 1,500 m bubble around the user,
/// dispatches GSX (or native fallback) vehicles to coupling points
/// computed from the type's length/wingspan, drives them in frozen
/// with wheel-speed writes, runs each service for a duration scaled
/// by the flight's actual load, then withdraws them staggered.
/// Outside the bubble vehicles despawn (progress is kept), so FPS
/// only pays for the stands Jon can actually see. All SimConnect
/// work goes through SimConnectClient's pump-thread queue; Update
/// itself runs on the VisualFrame pump thread like kinematics.
/// </summary>
public sealed partial class GroundHandlingManager
{
    private readonly ILogger _logger;
    private readonly SimConnectClient _sim;
    public const double BubbleMeters = 1500;
    // Test 185 (Jon): turnaround vehicles are parked for now.
    // Aircraft stay static for a realistic scale duration while
    // he looks for a solution; ATC owns the ready time. Manual
    // one-service test buttons still work, and flipping this
    // flag restores the full GSX/native sequence unchanged.
    public bool StaticTurnaroundMode { get; set; } = true;
    /// Loaded airport ICAO (Program sets on layout): jetway
    /// helper placeholders/dock are per-airport.
    public string AirportIcao { get; set; } = "";

    private enum VehiclePhase
    { DrivingIn, Working, Withdrawing, Gone }

    private sealed class Vehicle
    {
        public required string Key;
        public required GroundVehicleRole Role;
        public double Lat, Lon, HeadingDeg, SpeedMps;
        public double TargetLat, TargetLon, TargetHeadingDeg;
        public double HomeLat, HomeLon;
        public VehiclePhase Phase = VehiclePhase.DrivingIn;
        public double Anim01;
        public bool Spawned;
        public bool SpawnDiagnosticLogged;
        public bool SpawnFailureLogged;
        // Test 171: one assembly re-dispatch after a create
        // failure (root or companion), never a retry loop.
        public int AssemblyRetries;
        // DriveTowards state (per target): 0/3/4 = merge
        // waypoints aligning onto the dock lane, 1 = final/
        // direct leg, 2 = reversing straight out first.
        public int DriveStage = 1;
        public double DriveSide = 1;
        public double DriveTargetLat, DriveTargetLon;
        public double DriveTravelledM, DrivePrevDistM = -1;
        public int DriveRetries;
        // Test 160: planned arrival and departure (VehicleNav.cs).
        public VehicleNav.Drive? In, Out;
        public double AgeSec;
        // 165/168 movement gate: seconds spent waiting for
        // every accepted GSX channel/companion to stow before
        // driving. A warning never authorizes forced movement.
        public double GateWaitSec;
        public bool GateTimeoutLogged;
        // Exact candidate list the stop point was computed
        // for (stair platform geometry); retry reuses it.
        public string[]? Candidates;
    }

    private sealed class Service
    {
        public required string Name;
        public required string Detail;
        public double DurationSec;
        public double ElapsedSec;
        public Vehicle? Vehicle;
        public bool Jetway;
        // Test 168 strict service sequence: a service only runs
        // when all earlier phases and earlier same-phase stations
        // are physically complete (or persistent equipment is ready).
        public int Phase;
        public GroundVehicleRole? Role;
        // Test 166 multi-unit (Rampflow reference, own
        // rules): 0 = main unit, 1 = second unit at its
        // own coupling point (widebody catering/cobus,
        // rear stairs). Same role, different station.
        public int UnitVariant;
        public bool VehicleSpawned;
        // Test 153: GPU/chocks/jetway-stairs-cobus/ACU stay
        // docked for the whole scale and only withdraw in the
        // departure preparation (GPU last of all).
        public bool PersistentUntilDeparture;
        // Test 155 (Jon): a service is Done only when its
        // vehicle has finished AND physically driven away
        // (Completed, set on VehiclePhase.Gone) — never when
        // a simulated clock runs out while it is still docked
        // or withdrawing. WorkDone is only "work finished,
        // vehicle may withdraw"; Done waits for Gone.
        public bool Completed;
        // Test 158 people flow: passenger services finish
        // when the last person has actually walked the route
        // (pool of 8-12 on the stairs), not on a timer. The
        // timer only paces the invisible flow (jetway, or
        // outside the 600 m people bubble).
        public int PeopleTarget;
        public int PeopleDone;
        public bool WorkDone => PeopleTarget > 0
            ? PeopleDone >= PeopleTarget
            : ElapsedSec >= DurationSec;
        public GroundServiceState State =>
            Completed ? GroundServiceState.Done
            : ElapsedSec > 0 || Vehicle != null
                ? GroundServiceState.InProgress
                : GroundServiceState.Pending;
    }

    private sealed class Turnaround
    {
        public required string Key;
        public required AircraftManager Aircraft;
        public List<Service> Services = new();
        public bool VehiclesSpawned;
        public bool Full;
        public bool Jetway;
        public bool DeicingRequired;
        public bool AcuRequired;
        public bool AcuUnavailableLogged;
        public bool LongServices;
        public bool International;
        public double EstimatedGroundMinutes;
        public bool UldRequired;
        public bool ApuInop;
        public bool ArrivalShutdownDone;
        public bool JetwayConnected;
        // Toggle sent, bridge motion NOT physically
        // verified (no simvar confirms docking): log/UI
        // must say requested/unverified, never connected
        // on trust (Jon log: "no stand pose, trusting").
        public bool JetwayRequested;
        public bool JetwayHelperPending;
        public bool DeparturePrepStarted;
        public double ApuTimerSec = -1;
        public bool ApuReady;
        public Vehicle? AsuVehicle;
        public bool AsuSpawned;
        public double AsuTimerSec = -1;
        public bool EnginesStarted;
        public bool GpuReleaseStarted;
        public bool PushbackStarted;
        public bool DoorsToggled;
        public bool JetwayToggled;
        // Test 156 jetway verification (concept from Apron Life
        // comparison): only toggle when the aircraft is actually
        // parked aligned on its stand; otherwise rear stairs.
        public bool JetwayFallbackStairs;
        // Staggered dispatch: first vehicle after a short
        // settle, then one vehicle every few seconds, instead
        // of the whole phase-0 fleet popping in the same frame
        // (and stampeding async creation with retries).
        public double DispatchCooldownSec = 6;
        // Seconds since the jetway toggle was sent; passenger
        // access only counts once the bridge has had time to
        // actually swing/dock, not the frame it was asked.
        public double JetwayConnectElapsedSec = -1;
        public DateTime JetwayRequestedUtc =
            DateTime.MinValue;
        public DateTime StartedUtc = DateTime.UtcNow;
        // Test 158: distance to the user (people bubble
        // 600 m), access release (step 13, before deicing),
        // passenger pool pacing and ramp-agent flags.
        public double UserDistanceM = double.MaxValue;
        public bool AccessReleased;
        public double PeopleSpawnCooldownSec;
        public int PeopleSerial;
        public bool AgentsSpawned;
        public bool WalkaroundSpawned;
    }

    private readonly Dictionary<string, Turnaround> _active = new();
    // Test 202: manual JETWAY TEST helper state per aircraft.
    private readonly HashSet<string> _jetwayTestPending = new();
    private readonly HashSet<string> _jetwayTestDocked = new();
    private IReadOnlyDictionary<string, TaxiNode>? _roadNodes;
    private IReadOnlyList<TaxiEdge>? _roadEdges;
    private double _lastSimTime = -1;

    // ---- Test 152 guidance: marshaller / follow-me / wingwalkers ----
    private sealed class Guidance
    {
        public required AircraftManager Aircraft;
        public Vehicle? Marshaller;
        public double MarshallerDoneSec = -1;
        public bool MarshallerLights;
        public Vehicle? FollowMe;
        public List<TaxiNode>? FollowPath;
        public int FollowIndex;
        public string FollowSignature = "";
        public bool FollowRetiring;
        public double FollowRetireSec = -1;
        public (double Lat, double Lon) FollowRetireTarget;
        public bool FollowLights;
        // Test 154 arrival escort: car drives to its station
        // 50 m ahead of the holding aircraft before release.
        public bool FollowArriving;
        public (double Lat, double Lon, double Heading)
            FollowRendezvous;
        public int FollowRendezvousIndex;
        public bool MarshallerReleaseDone;
        public Vehicle? WingLeft;
        public Vehicle? WingRight;
        public bool WingRetiring;
        public (double Lat, double Lon) WingLeftTarget;
        public (double Lat, double Lon) WingRightTarget;
        public bool WingHold;
    }
    private readonly Dictionary<string, Guidance> _guidance = new();

    // ---- Test 158 walking people ----
    // GSX/native human SimObjects frozen like the vehicles,
    // moved waypoint to waypoint (lat/lon/alt interpolated,
    // so passengers climb the stairs) with VELOCITY BODY Z
    // written at walking speed: the animation graph plays
    // walk/run from that speed and idle at 0. Pool of at
    // most 10 passengers per aircraft, one spawned every
    // ~1.2 s, only inside 600 m of the user: a full A320
    // reads as an endless queue, memory holds 10 objects.
    private sealed class Person
    {
        public required string Key;
        public required GroundVehicleRole Role;
        public double Lat, Lon, AltFt, HeadingDeg, SpeedMps;
        public List<(double Lat, double Lon, double AltFt)>
            Waypoints = new();
        public int Index;
        public bool Spawned;
        // Tag: "pax-out"/"pax-in" counts into that service,
        // "agent"/"walkaround" just despawn at the end.
        public string Tag = "";
        public Service? Service;
    }
    private readonly Dictionary<string, List<Person>> _people =
        new();

    public GroundHandlingManager(ILogger logger,
        SimConnectClient sim)
    {
        _logger = logger;
        _sim = sim;
    }

    private static string KeyOf(AircraftManager m) =>
        m.Callsign + "-" + (m.ObjectId?.ToString() ?? "x");

    // Test 171 diagnostic dedupe: geometry-estimate and
    // native-first logs once per type/role, never per frame.
    private readonly HashSet<string> _geometryFallbackLogged =
        new();
    private readonly HashSet<GroundVehicleRole>
        _nativeFirstLogged = new();

    /// Couatl condition context from the real flight: gross
    /// weight in lb (pushback), fuel capacity, door/cargo sill
    /// heights (stairs/ULD exitAlt), passenger count (bus).
    /// Test 171: profile geometry wins when present; when the
    /// profile has none (all 78 types today) the pre-168 size
    /// heuristic estimates it instead of vetoing GSX outright.
    /// The 168 veto sent catering/stairs/ULD/fuel to static
    /// native titles with no cfg animation, which looked worse
    /// than a heuristic-chosen GSX variant. ULD code and cargo
    /// door width are NOT invented: they stay unknown and the
    /// catalog only deprioritises conditions it cannot evaluate.
    private GroundVehicleContext ContextFor(AircraftManager m)
    {
        var type = m.Profile.Type;
        var load = m.Profile.Load;
        var estimatedExitAlt = Math.Clamp(
            1.1 + type.LengthMeters * 0.058, 1.6, 5.4);
        var exitAlt = type.ServiceDoorSillHeightMeters ??
            estimatedExitAlt;
        var cargoAlt = type.CargoDoorSillHeightMeters ??
            Math.Clamp(exitAlt - 1.1, 1.2, 4.2);
        // Tank capacity estimate only for GSX fueler-length
        // conditions; MTOW-MZFW is not real capacity and is
        // never shown as such.
        var fuelCapacity = type.MaxFuelCapacityKg ??
            Math.Max(1000, type.MaxTakeoffWeightKg -
                type.MaxZeroFuelWeightKg);
        if ((type.ServiceDoorSillHeightMeters == null ||
             type.MaxFuelCapacityKg == null) &&
            _geometryFallbackLogged.Add(type.IcaoType))
            _logger.LogWarning(
                "🧰 Geometría estimada {Type}: perfil sin " +
                "doorSill/fuelCapacity; heurística pre-168 " +
                "exitAlt={ExitAlt:F2} m cargoAlt={CargoAlt:F2} m " +
                "fuelCap~{FuelCap:F0} kg para elegir variante " +
                "GSX (sin veto a nativo estático)",
                type.IcaoType, exitAlt, cargoAlt, fuelCapacity);
        return new GroundVehicleContext(
            Cargo: type.Role == AircraftRole.CargoAirliner,
            AircraftWeightLb: (type.OperatingEmptyWeightKg +
                load.PayloadKg + load.FuelKg) * 2.20462,
            FuelCapacityKg: fuelCapacity,
            ExitAltMeters: exitAlt,
            Passengers: load.Passengers,
            CargoAltMeters: cargoAlt,
            CargoDoorWidthMeters: type.CargoDoorWidthMeters,
            UldCode: type.UldCode,
            // Fuel variant conditions from the real cfg:
            // hydrant needs fuelPointHeight>=3.40 and
            // undergroundRefueling (jetway stands default
            // underground in GSX; remote stands tanker).
            // Height estimated from wing size until a
            // GSX.cfg/profile supplies the panel height.
            FuelPointHeightMeters: Math.Clamp(
                2.1 + type.WingspanMeters * 0.045, 2.4, 6.8),
            UndergroundRefueling:
                _active.TryGetValue(KeyOf(m), out var tw)
                    ? tw.Jetway : null,
            CrewMembers: 4);
    }

    private string[] CandidatesFor(
        AircraftManager m, GroundVehicleRole role)
    {
        // Test 171: ground-service livery follows the reserved
        // identity airline (same prefix as the callsign/logo),
        // not the generic profile. Profile field only as a
        // fallback when it is already a 3-char ICAO code.
        var airlineValue = m.Identity?.AirlineIcao ??
            m.Profile.Type.Airline?.Trim();
        var airline = airlineValue is { Length: 3 } &&
            airlineValue.All(char.IsLetterOrDigit)
                ? airlineValue.ToUpperInvariant() : null;
        var ctx = ContextFor(m);
        // Cargo loaders use the hold-door sill, not the passenger
        // service-door height. Re-map only this role so GSX's
        // exitAlt/width/ULDCode filters resolve against the cargo door.
        if (role == GroundVehicleRole.UldLoader)
            ctx = ctx with
            {
                ExitAltMeters = ctx.CargoAltMeters,
                CargoAltMeters = ctx.CargoAltMeters
            };
        var candidates = GroundVehicleCatalog.Shared.Candidates(
            role, airline, cargo: ctx.Cargo, context: ctx);
        // Test 171: say WHY a native title leads when it does
        // (Capability() was dead code). Once per role; the
        // catalog scan is async, so early calls may still see
        // native-first while GSX is being scanned.
        if (candidates.Length > 0 &&
            GroundVehicleCatalog.Shared.ModelFor(
                candidates[0])?.Source != "GSX" &&
            role is GroundVehicleRole.Catering or
                GroundVehicleRole.BoardingStairs or
                GroundVehicleRole.UldLoader or
                GroundVehicleRole.FuelTruck or
                GroundVehicleRole.CleaningTruck or
                GroundVehicleRole.LavatoryTruck or
                GroundVehicleRole.PotableWaterTruck or
                GroundVehicleRole.DeicingTruck or
                GroundVehicleRole.Cobus &&
            _nativeFirstLogged.Add(role))
        {
            var (_, reason) = GroundVehicleCatalog.Shared
                .Capability(role, ctx);
            _logger.LogWarning(
                "🧰 {Role}: primer candidato nativo " +
                "'{Title}' (sin animación cfg); motivo: {Reason}",
                role, candidates[0], reason);
        }
        return candidates;
    }

    /// Snapshot for the flight card; null when no turnaround.
    public TurnaroundStatus? StatusFor(AircraftManager m)
    {
        if (!_active.TryGetValue(KeyOf(m), out var t)) return null;
        var services = t.Services.Select(s =>
            new GroundServiceStatus(s.Name,
                s.PeopleTarget > 0 && !s.Completed
                    ? $"{s.Detail} · {s.PeopleDone}/" +
                      $"{s.PeopleTarget} personas"
                    : s.Detail,
                s.State)).ToList();
        // Departure power + pushback readiness (Test 153):
        // APU/ASU first, GPU disconnected last, then pushback.
        var state = m.GetState();
        var mainDone = t.Services.All(s => s.Completed ||
            s.PersistentUntilDeparture);
        services.Add(new GroundServiceStatus(
            t.ApuInop ? "ASU (APU inop)" : "APU",
            t.EnginesStarted ? "motores arrancados"
                : t.ApuReady ? "en línea"
                : t.DeparturePrepStarted ? "arrancando"
                : t.ApuInop ? "camión de arranque al salir"
                : "arranque antes de retirar GPU",
            t.EnginesStarted || t.ApuReady
                ? GroundServiceState.Done
                : t.DeparturePrepStarted
                    ? GroundServiceState.InProgress
                    : GroundServiceState.Pending));
        services.Add(new GroundServiceStatus("Retirada GPU",
            t.PushbackStarted ? "desconectada"
                : t.GpuReleaseStarted
                    ? "desconectando (último vehículo)"
                    : m.GroundPowerConnected
                        ? "conectada, se retira la última"
                        : "esperando conexión",
            t.PushbackStarted ? GroundServiceState.Done
                : t.GpuReleaseStarted
                    ? GroundServiceState.InProgress
                    : GroundServiceState.Pending));
        services.Add(new GroundServiceStatus("Tractor de pushback",
            state == AircraftManager.AircraftState.Pushback
                ? "empujando"
                : t.PushbackStarted ? "iniciado"
                : t.DeparturePrepStarted
                    ? "preparación de salida"
                    : mainDone ? "listo tras APU/GPU"
                    : "en espera (último paso)",
            state == AircraftManager.AircraftState.Pushback ||
                t.DeparturePrepStarted
                ? GroundServiceState.InProgress
                : t.PushbackStarted
                    ? GroundServiceState.Done
                    : GroundServiceState.Pending));
        if (_guidance.TryGetValue(KeyOf(m), out var g))
        {
            if (g.Marshaller != null)
                services.Add(new GroundServiceStatus("Marshaller",
                    state ==
                        AircraftManager.AircraftState
                            .MarshallerGuidance
                        ? "guía exclusiva últimos 45 m"
                        : "esperando en el stand",
                    GroundServiceState.InProgress));
            if (g.FollowMe != null)
                services.Add(new GroundServiceStatus("Follow-me",
                    "guía 50 m por delante",
                    GroundServiceState.InProgress));
            if (g.WingLeft != null || g.WingRight != null)
                services.Add(new GroundServiceStatus("Wingwalkers",
                    g.WingHold ? "STOP obstáculo punta de ala"
                        : "vigilando puntas de ala",
                    GroundServiceState.InProgress));
        }
        return new TurnaroundStatus(m.Callsign, services,
            t.VehiclesSpawned);
    }

    /// Test 150 FULL TURNAROUND button: ordered GSX/native
    /// sequence at the gate ending in pushback. Test 153 rules:
    /// deicing at <=-4 C or snow near freezing (holdover, immediately before
    /// pushback), ACU/PCA at >=28 C, ULD loader for span >=45 m
    /// or cargo, ASU on a 5% APU-inop roll. Null temperature =
    /// sim environment not received yet: no weather service is
    /// invented; EnsureWeatherServices adds it when env arrives.
    public bool StartFullTurnaround(AircraftManager m, bool jetway,
        double? outsideTempC, int precipState)
    {
        if (StaticTurnaroundMode)
        {
            _logger.LogInformation(
                "🧰 Turnaround estático {Callsign}: sin vehículos, " +
                "avión parado durante la escala real (Test 185)",
                m.Callsign);
            return false;
        }
        if (m.GetState() != AircraftManager.AircraftState.Parked ||
            m.ObjectId == null)
        {
            _logger.LogWarning(
                "🧰 FULL TURNAROUND ignored: {Callsign} not parked",
                m.Callsign);
            return false;
        }
        var key = KeyOf(m);
        if (_active.TryGetValue(key, out var old))
        {
            // Already in a turnaround (arrival): upgrade it to
            // FULL instead of rebuilding. Test 154 rebuilt and
            // re-dispatched every phase-0 vehicle 6 s later,
            // orphaning the first set in the sim (Jon's log).
            old.Full = true;
            _logger.LogInformation(
                "🧰 FULL TURNAROUND {Callsign}: existing " +
                "turnaround upgraded, services/vehicles kept, " +
                "pushback at the end", m.Callsign);
            return true;
        }
        var snow = (precipState & 4) != 0;
        var deice = outsideTempC.HasValue &&
            (outsideTempC.Value <= -4 || (snow && outsideTempC.Value <= 1));
        var acu = outsideTempC is >= 28;
        var t = BuildTurnaround(key, m, jetway, full: true,
            deicing: deice, acu: acu);
        t.DispatchCooldownSec = 2;
        _active[key] = t;
        _logger.LogInformation(
            "🧰 FULL TURNAROUND {Callsign}: {Count} services in " +
            "order, deicing {Deice}, ACU {Acu}, ULD {Uld}, " +
            "APU {Apu} ({Temp} C, snow={Snow}); GPU last out, " +
            "pushback last; jetwayStand={Jetway}; " +
            "service points: {Source}",
            m.Callsign, t.Services.Count,
            deice ? "YES" : "not required",
            acu ? "YES" : "not required",
            t.UldRequired ? "YES" : "belt loader",
            t.ApuInop ? "INOP -> ASU" : "ok",
            outsideTempC?.ToString("F0") ?? "?", snow,
            jetway,
            ServicePointProfiles.SourceFor(
                m.Profile.Type.IcaoType));
        return true;
    }

    /// Called every VisualFrame with the live fleet and the user
    /// position (bubble centre). hasJetway resolves the stand.
    public void Update(double simTime,
        IReadOnlyList<AircraftManager> fleet,
        (double Lat, double Lon)? user,
        Func<AircraftManager, bool> hasJetway,
        double visibilityMeters = 10000,
        double localTimeSeconds = 43200,
        int parkingCount = 0,
        bool forceFollowMe = false,
        Func<AircraftManager,
            (double Lat, double Lon, double HeadingDeg)?>?
            standPose = null,
        double? outsideTempC = null,
        int precipState = 0,
        IReadOnlyDictionary<string, TaxiNode>? taxiNodes = null,
        IReadOnlyList<TaxiEdge>? taxiEdges = null)
    {
        _roadNodes = taxiNodes;
        _roadEdges = taxiEdges;
        var dt = _lastSimTime < 0 ? 0.016
            : Math.Clamp(simTime - _lastSimTime, 0, 0.25);
        _lastSimTime = simTime;
        TrackTraffic(fleet, user, simTime);
        TickServiceTests(dt);

        var seen = new HashSet<string>();
        foreach (var m in fleet)
        {
            var key = KeyOf(m);
            seen.Add(key);
            UpdateGuidance(key, m, fleet, user, dt,
                visibilityMeters, localTimeSeconds, parkingCount,
                forceFollowMe, standPose);
            var state = m.GetState();
            var parked = state is
                AircraftManager.AircraftState.Parked or
                AircraftManager.AircraftState.Complete;
            var pos = m.GetPosition();
            var inBubble = user != null && pos.Lat != 0 &&
                DistanceM(pos.Lat, pos.Lon,
                    user.Value.Lat, user.Value.Lon) <= BubbleMeters;

            // Test 154: arrival ground handling does not begin
            // until the marshaller has crossed wands and left.
            // Guidance (above) owns that release; until then no
            // turnaround is built and no service clock runs.
            if (state ==
                    AircraftManager.AircraftState.Complete &&
                !m.MarshallerReleased)
                continue;
            if (!parked || m.ObjectId == null)
            {
                if (_active.TryGetValue(key, out var old))
                {
                    WithdrawAll(old, immediate: true);
                    _active.Remove(key);
                }
                continue;
            }
            if (StaticTurnaroundMode)
            {
                if (_active.TryGetValue(key, out var oldStatic))
                {
                    WithdrawAll(oldStatic, immediate: true);
                    _active.Remove(key);
                }
                continue;
            }
            if (!_active.TryGetValue(key, out var t))
            {
                // Auto turnaround is for an ARRIVAL (Complete
                // after marshaller release) only. A Parked
                // aircraft is a departure/static spawn: it used
                // to get the whole fleet dispatched the frame it
                // appeared, doors/GPU included, then everything
                // despawned when it taxied out. Parked gets
                // services only via the explicit FULL
                // TURNAROUND button (StartFullTurnaround).
                if (state !=
                        AircraftManager.AircraftState.Complete)
                    continue;
                var snow = (precipState & 4) != 0;
                t = BuildTurnaround(key, m, hasJetway(m),
                    deicing: outsideTempC.HasValue &&
                        (outsideTempC.Value <= -4 || (snow && outsideTempC.Value <= 1)),
                    acu: outsideTempC is >= 28);
                _active[key] = t;
                _logger.LogInformation(
                    "🧰 Turnaround {Callsign} stand {Stand}: " +
                    "{Count} services ({Kind}, est. {Min:F0} min" +
                    "{Intl}), load {Pax} pax {Bag:F0} kg bags " +
                    "{Fuel:F0} kg fuel, ULD {Uld}, APU {Apu}",
                    m.Callsign, m.OriginStand, t.Services.Count,
                    t.LongServices ? "long scale" : "short scale",
                    t.EstimatedGroundMinutes,
                    t.International ? ", international" : "",
                    m.Profile.Load.Passengers,
                    m.Profile.Load.BaggageKg,
                    m.Profile.Load.FuelKg,
                    t.UldRequired ? "YES" : "belt",
                    t.ApuInop ? "INOP -> ASU" : "ok");
            }
            t.UserDistanceM = user != null && pos.Lat != 0
                ? DistanceM(pos.Lat, pos.Lon,
                    user.Value.Lat, user.Value.Lon)
                : double.MaxValue;
            EnsureWeatherServices(t, outsideTempC, precipState);
            if (inBubble)
                SpawnVehicles(t, dt); // staggered, active phase
            if (!inBubble && t.VehiclesSpawned)
            {
                // Cull visuals only: jetway/GPU stay logically
                // connected while the user is far away.
                WithdrawAll(t, immediate: true, cullOnly: true);
                t.VehiclesSpawned = false;
                _logger.LogInformation(
                    "🧰 Turnaround {Callsign} outside bubble: " +
                    "vehicles despawned, progress kept",
                    m.Callsign);
            }
            if (t.VehiclesSpawned)
                Tick(t, dt);
            // Outside the bubble NOTHING advances: no simulated
            // clock marking services done while their vehicles
            // are culled. It resumes when Jon is back in range
            // and the vehicles physically drive/work/leave.
            // Arrival power sequence, in or out of the bubble:
            // chocks + GPU docked -> engines/lights off ->
            // jetway connects. Never shutdown before GPU.
            TickArrivalShutdown(t);
            // FULL TURNAROUND departure preparation: APU/ASU,
            // engine start, equipment disconnects, GPU last,
            // only then pushback (StartTaxiOut).
            if (t.Full && !t.PushbackStarted && inBubble)
                TickDeparturePrep(t, dt);
        }
        // Deleted/reset aircraft: clean every vehicle.
        foreach (var key in _active.Keys
                     .Where(k => !seen.Contains(k)).ToList())
        {
            WithdrawAll(_active[key], immediate: true);
            _active.Remove(key);
        }
        foreach (var key in _guidance.Keys
                     .Where(k => !seen.Contains(k)).ToList())
        {
            RemoveGuidance(_guidance[key]);
            _guidance.Remove(key);
        }
    }

    public void ClearAll()
    {
        ClearServiceTests();
        foreach (var t in _active.Values)
            WithdrawAll(t, immediate: true);
        _active.Clear();
        _people.Clear();
        foreach (var g in _guidance.Values)
            RemoveGuidance(g);
        _guidance.Clear();
    }


    // ================= Test 162 service buttons =================
    // One button per GSX/native service at the bottom of the
    // test panel: spawn it alone beside the selected aircraft,
    // drive a slow circle (wheel spin + steering visible) and
    // cycle its deployment animation 0->1->0, logging title /
    // object / LVars / wheel speed every 2 s. Baggage carts
    // come as a 3-cart train and the ULD/cargo loader with a
    // second unit, like GSX, not a lone empty cart.
    private sealed class ServiceTest
    {
        public required string Key;
        public required GroundVehicleRole Role;
        public double Lat, Lon, HeadingDeg, AgeSec, LogSec;
        public int Index;
        public double Anim01, PhaseSec;
        public int Phase;
    }
    private readonly List<ServiceTest> _serviceTests = new();

    public bool ToggleServiceTest(GroundVehicleRole role,
        double lat, double lon, double headingDeg, double altFt)
    {
        if (_serviceTests.Any(t => t.Role == role))
        {
            foreach (var t in _serviceTests
                         .Where(t => t.Role == role).ToList())
            {
                _sim.RemoveGroundVehicle(t.Key);
                _serviceTests.Remove(t);
            }
            _logger.LogInformation(
                "🧪 SERVICIO {Role}: retirado (toggle)", role);
            return false;
        }
        // Test 163: cleaning is a crew of people in GSX,
        // carts a train of 3, ULD loader + cargo unit.
        var units = role is GroundVehicleRole.BaggageCart or
                GroundVehicleRole.CleaningTruck ? 3
            : role == GroundVehicleRole.UldLoader ? 2 : 1;
        var slot = _serviceTests.Select(t => t.Role)
            .Distinct().Count();
        var candidates =
            GroundVehicleCatalog.Shared.Candidates(role,
                context: new GroundVehicleContext(
                    AircraftWeightLb: 150000,
                    FuelCapacityKg: 19000,
                    ExitAltMeters: 3.3, Passengers: 160,
                    CargoAltMeters: 2.2));
        _logger.LogInformation(
            "🧪 SERVICIO {Role}: spawn x{Units} junto al avión, " +
            "candidatos GSX/nativos [{Candidates}]",
            role, units, string.Join(" | ", candidates));
        for (var i = 0; i < units; i++)
        {
            // Grid right of the aircraft, 20 m apart; train
            // units trail behind the first.
            var (vLat, vLon) = Offset(lat, lon, headingDeg,
                30 - i * 9, 45 + slot * 20);
            var key = $"svc-test-{role}-{i}";
            _sim.SpawnGroundVehicle(key, candidates,
                vLat, vLon, altFt, headingDeg);
            _sim.SetGroundVehicleLights(key, true);
            _serviceTests.Add(new ServiceTest
            {
                Key = key, Role = role, Lat = vLat, Lon = vLon,
                HeadingDeg = headingDeg, Index = i
            });
        }
        return true;
    }

    public void ClearServiceTests()
    {
        foreach (var t in _serviceTests)
            _sim.RemoveGroundVehicle(t.Key);
        if (_serviceTests.Count > 0)
            _logger.LogInformation(
                "🧪 SERVICIOS: despawneados {Count} vehículos " +
                "de prueba", _serviceTests.Count);
        _serviceTests.Clear();
    }

    private void TickServiceTests(double dt)
    {
        foreach (var t in _serviceTests)
        {
            t.AgeSec += dt;
            t.PhaseSec += dt;
            var people = t.Role is GroundVehicleRole.Passenger
                or GroundVehicleRole.RampAgent or
                GroundVehicleRole.Marshaller or
                GroundVehicleRole.Wingwalker;
            double speed;
            double anim;
            if (t.Role == GroundVehicleRole.BaggageLoader)
            {
                // Belt button is SUSTAINED (165 lupa): deploy
                // once and hold, man running mantoposition ->
                // unload/load at cfg fps until toggled off.
                // The old 16 s cycle reversed him mid-unload.
                t.Anim01 = Math.Min(1, t.Anim01 + dt / 12);
                speed = 0;
                anim = t.Anim01;
            }
            else if (people)
            {
                speed = 2.0;
                anim = 0;
                t.HeadingDeg =
                    (t.HeadingDeg + 12 * dt) % 360;
            }
            else
            {
                // Deploy -> hold -> stow -> wait channels
                // stowed (timeout 15 s) -> drive circle with
                // deploy 0. Never drive deployed (165 lupa).
                switch (t.Phase)
                {
                    case 0:
                        t.Anim01 = Math.Min(1,
                            t.Anim01 + dt / 6);
                        if (t.Anim01 >= 1 && t.PhaseSec > 8)
                        { t.Phase = 1; t.PhaseSec = 0; }
                        speed = 0;
                        break;
                    case 1:
                        t.Anim01 = Math.Max(0,
                            t.Anim01 - dt / 4);
                        if (t.Anim01 <= 0 &&
                            (_sim.GroundVehicleChannelsStowed(
                                 t.Key) || t.PhaseSec > 15))
                        { t.Phase = 2; t.PhaseSec = 0; }
                        speed = 0;
                        break;
                    default:
                        speed = 2.0;
                        t.Anim01 = 0;
                        t.HeadingDeg =
                            (t.HeadingDeg + 12 * dt) % 360;
                        if (t.PhaseSec > 8)
                        { t.Phase = 0; t.PhaseSec = 0; }
                        break;
                }
                anim = t.Anim01;
            }
            (t.Lat, t.Lon) = Offset(t.Lat, t.Lon,
                t.HeadingDeg, speed * dt, 0);
            _sim.UpdateGroundVehicle(t.Key, t.Lat, t.Lon,
                t.HeadingDeg, speed, anim, anim, anim, anim,
                marshallerDistanceM:
                    t.Role == GroundVehicleRole.Marshaller
                        ? 20 : null,
                marshallerHeadingErrorDeg:
                    t.Role == GroundVehicleRole.Marshaller
                        ? 0 : null,
                deploy: anim);
            t.LogSec += dt;
            if (t.LogSec >= 2)
            {
                t.LogSec = 0;
                _logger.LogInformation(
                    "🧪 SERVICIO {Role} #{Index} anim={Anim:F2}: " +
                    "{Diag}", t.Role, t.Index, anim,
                    _sim.GroundVehicleDiagnostic(t.Key));
            }
        }
    }


    // ================= Test 152 guidance =================
    // Marshaller: visual from 80 m, exclusive command from
    // 45 m. Follow-me: low visibility / night at a large
    // airport / forced, 50 m ahead on the same taxi path with
    // elastic gap, lateral retirement. Wingwalkers: wingtips
    // during pushback/tow, obstacle stop at 15 m. Visuals only
    // inside the 1,500 m bubble; marshaller commands keep
    // flowing without the visual so an aircraft already under
    // exclusive guidance can never wedge.
    private void UpdateGuidance(string key, AircraftManager m,
        IReadOnlyList<AircraftManager> fleet,
        (double Lat, double Lon)? user, double dt,
        double visibilityMeters, double localTimeSeconds,
        int parkingCount, bool forceFollowMe,
        Func<AircraftManager,
            (double Lat, double Lon, double HeadingDeg)?>?
            standPose)
    {
        var state = m.GetState();
        if (state == AircraftManager.AircraftState.NotSpawned ||
            m.ObjectId == null)
        {
            if (_guidance.TryGetValue(key, out var dead))
            {
                RemoveGuidance(dead);
                _guidance.Remove(key);
            }
            return;
        }
        if (!_guidance.TryGetValue(key, out var g))
        {
            g = new Guidance { Aircraft = m };
            _guidance[key] = g;
        }
        var pos = m.GetPosition();
        var inBubble = user != null && pos.Lat != 0 &&
            DistanceM(pos.Lat, pos.Lon, user.Value.Lat,
                user.Value.Lon) <= BubbleMeters;
        var night = localTimeSeconds < 6 * 3600 ||
                    localTimeSeconds >= 19 * 3600;
        var lowVis = visibilityMeters < 1500;
        UpdateMarshaller(g, m, state, pos, inBubble,
            night || lowVis, dt, standPose);
        // Test 154: every arrival is escorted, visibility or
        // not, until the marshaller takes over at the stand.
        var arrivalEscort = state is
            AircraftManager.AircraftState.AwaitingFollowMe or
            AircraftManager.AircraftState.TaxiIn;
        UpdateFollowMe(g, m, state, pos,
            inBubble || arrivalEscort,
            arrivalEscort || lowVis || forceFollowMe ||
                (night && parkingCount >= 80), dt);
        UpdateWingwalkers(g, m, fleet, state, pos, inBubble, dt);
        // Drop empty sessions so dictionaries stay fleet-sized.
        if (g.Marshaller == null && g.FollowMe == null &&
            g.WingLeft == null && g.WingRight == null &&
            state is not (
                AircraftManager.AircraftState.AwaitingFollowMe or
                AircraftManager.AircraftState.TaxiIn or
                AircraftManager.AircraftState
                    .MarshallerGuidance or
                AircraftManager.AircraftState.Pushback or
                AircraftManager.AircraftState.Towing))
            _guidance.Remove(key);
    }

    private Vehicle SpawnGuidanceVehicle(string key,
        GroundVehicleRole role, AircraftManager m,
        double lat, double lon, double heading)
    {
        var v = new Vehicle
        {
            Key = key, Role = role, Lat = lat, Lon = lon,
            HeadingDeg = heading, TargetLat = lat,
            TargetLon = lon, TargetHeadingDeg = heading,
            HomeLat = lat, HomeLon = lon, Spawned = true
        };
        _sim.SpawnGroundVehicle(key,
            CandidatesFor(m, role),
            lat, lon, m.GroundAltitudeFt, heading);
        return v;
    }

    private void RemoveVehicle(ref Vehicle? v)
    {
        if (v == null) return;
        if (v.Spawned) _sim.RemoveGroundVehicle(v.Key);
        v = null;
    }

    private void RemoveGuidance(Guidance g)
    {
        RemoveVehicle(ref g.Marshaller);
        RemoveVehicle(ref g.FollowMe);
        RemoveVehicle(ref g.WingLeft);
        RemoveVehicle(ref g.WingRight);
        g.Aircraft.SetFollowMeGuide(false, 50, 0);
        g.Aircraft.SetWingwalkerHold(false);
    }

    private void UpdateMarshaller(Guidance g, AircraftManager m,
        AircraftManager.AircraftState state,
        (double Lat, double Lon) pos, bool inBubble,
        bool wandsLit, double dt,
        Func<AircraftManager,
            (double Lat, double Lon, double HeadingDeg)?>?
            standPose)
    {
        var relevant = state is
            AircraftManager.AircraftState.AwaitingFollowMe or
            AircraftManager.AircraftState.TaxiIn or
            AircraftManager.AircraftState.MarshallerGuidance or
            AircraftManager.AircraftState.Complete;
        if (!relevant)
        {
            RemoveVehicle(ref g.Marshaller);
            g.MarshallerDoneSec = -1;
            return;
        }
        var pose = standPose?.Invoke(m) ?? m.ArrivalStandPose;
        if (pose == null)
        {
            var path = m.GetTaxiPath();
            if (path is { Count: >= 2 })
            {
                var end = path[^1];
                var prev = path[^2];
                pose = (end.Latitude, end.Longitude,
                    Bearing((prev.Latitude, prev.Longitude),
                        (end.Latitude, end.Longitude)));
            }
        }
        if (pose == null)
        {
            // No stand pose to marshal to: never wedge the
            // arrival. Logical release a few seconds after
            // completion so shutdown/handling can begin.
            if (state ==
                    AircraftManager.AircraftState.Complete &&
                !g.MarshallerReleaseDone)
            {
                if (g.MarshallerDoneSec < 0)
                    g.MarshallerDoneSec = 0;
                g.MarshallerDoneSec += dt;
                if (g.MarshallerDoneSec >= 3)
                {
                    g.MarshallerReleaseDone = true;
                    m.MarkMarshallerReleased();
                }
            }
            return;
        }
        // Test 159 (Jon: brakes early, short of the T and off
        // centre in every stand): the Facility parking point
        // is the datum reference, the painted stop bar sits
        // ahead of it. Marshal to a stop point ahead of the
        // parking point, scaled by type, so the nose gear
        // reaches the T instead of stopping short of it.
        var stopAheadM = Math.Clamp(
            m.Profile.Type.LengthMeters * 0.16, 3.0, 7.0);
        var shifted = Offset(pose.Value.Lat, pose.Value.Lon,
            pose.Value.HeadingDeg, stopAheadM, 0);
        pose = (shifted.Lat, shifted.Lon,
            pose.Value.HeadingDeg);
        var (sLat, sLon, sHdg) = pose.Value;
        var distToStand = DistanceM(pos.Lat, pos.Lon, sLat, sLon);
        // Test 154: the marshaller waits AT the stand from
        // the moment the stand is assigned, facing the
        // arriving aircraft. Guidance visuals are exempt from
        // the turnaround bubble (one figure per arrival).
        if (g.Marshaller == null &&
            state != AircraftManager.AircraftState.Complete)
        {
            var at = Offset(sLat, sLon, sHdg,
                m.Profile.Type.LengthMeters * 0.55 + 6.0, 0);
            g.Marshaller = SpawnGuidanceVehicle(
                KeyOf(m) + "-marshaller",
                GroundVehicleRole.Marshaller, m,
                at.Lat, at.Lon, (sHdg + 180) % 360);
            _logger.LogInformation(
                "🧍 Marshaller {Callsign} on stand {Stand} " +
                "waiting ({Dist:F0} m out)", m.Callsign,
                m.OriginStand,
                distToStand);
        }
        // Hand over at 45 m: from here signals only.
        if (state == AircraftManager.AircraftState.TaxiIn &&
            distToStand <= 45)
            m.TryBeginMarshallerGuidance(pose);
        // Geometry in stand frame: longitudinal stop distance
        // and lateral error (right positive).
        var north = (sLat - pos.Lat) * 111320.0;
        var east = (sLon - pos.Lon) * 111320.0 *
            Math.Cos(pos.Lat * Math.PI / 180.0);
        var h = sHdg * Math.PI / 180.0;
        var stopDist = east * Math.Sin(h) + north * Math.Cos(h);
        var lateral = -(east * Math.Cos(h) - north * Math.Sin(h));
        var headingError = Wrap(m.GetHeading() - sHdg);
        if (m.GetState() ==
            AircraftManager.AircraftState.MarshallerGuidance)
        {
            var command = stopDist <= 0.4
                ? AircraftManager.MarshallerCommand.Stop
                : stopDist < 10
                    ? AircraftManager.MarshallerCommand.SlowDown
                    : lateral > 1.2 || headingError > 4
                        ? AircraftManager.MarshallerCommand.TurnLeft
                        : lateral < -1.2 || headingError < -4
                            ? AircraftManager.MarshallerCommand
                                .TurnRight
                            : AircraftManager.MarshallerCommand
                                .StraightAhead;
            m.ApplyMarshallerCommand(command, stopDist, lateral);
        }
        if (g.Marshaller is { } mv)
        {
            if (g.MarshallerLights != wandsLit)
            {
                g.MarshallerLights = wandsLit;
                _sim.SetGroundVehicleLights(mv.Key, wandsLit);
            }
            _sim.UpdateGroundVehicle(mv.Key, mv.Lat, mv.Lon,
                mv.HeadingDeg, 0, 0, 0, 0, 0,
                Math.Max(0, stopDist), headingError);
        }
        // Crossed wands: marshaller leaves 8 s after the stop
        // (3 s logical if the visual never spawned). Only
        // then: engines/lights off + ground handling begins.
        if (m.GetState() ==
                AircraftManager.AircraftState.Complete &&
            !g.MarshallerReleaseDone)
        {
            if (g.MarshallerDoneSec < 0)
                g.MarshallerDoneSec = 0;
            g.MarshallerDoneSec += dt;
            var wait = g.Marshaller != null ? 8 : 3;
            if (g.MarshallerDoneSec >= wait)
            {
                RemoveVehicle(ref g.Marshaller);
                g.MarshallerDoneSec = -1;
                g.MarshallerReleaseDone = true;
                _logger.LogInformation(
                    "🧍 Marshaller {Callsign} done, leaving " +
                    "stand {Stand}", m.Callsign,
                    m.OriginStand);
                m.MarkMarshallerReleased();
            }
        }
    }

    private void UpdateFollowMe(Guidance g, AircraftManager m,
        AircraftManager.AircraftState state,
        (double Lat, double Lon) pos, bool inBubble,
        bool wanted, double dt)
    {
        var taxiing = state is
            AircraftManager.AircraftState.TaxiOut or
            AircraftManager.AircraftState.AwaitingFollowMe or
            AircraftManager.AircraftState.TaxiIn or
            AircraftManager.AircraftState.RunwayExit;
        if (!taxiing || !inBubble)
        {
            if (g.FollowMe != null)
            {
                RemoveVehicle(ref g.FollowMe);
                m.SetFollowMeGuide(false, 50, 0);
                _logger.LogInformation(
                    "🚗 Follow-me {Callsign} removed " +
                    "(state/bubble)", m.Callsign);
            }
            g.FollowPath = null;
            g.FollowRetiring = false;
            g.FollowArriving = false;
            return;
        }
        var path = m.GetTaxiPath();
        if (path is not { Count: >= 2 }) return;
        var signature = state + "|" + path.Count + "|" +
            path[^1].Latitude.ToString("F5") + "|" +
            path[^1].Longitude.ToString("F5");
        if (g.FollowMe == null && wanted && !g.FollowRetiring)
        {
            var holding = state ==
                AircraftManager.AircraftState.AwaitingFollowMe;
            // Arrival: car drives in from a lateral staging
            // point and takes station 50 m ahead of the
            // holding aircraft; the aircraft is released only
            // when it is in position. Other taxi: on station.
            var station = PointAheadOnPath(path,
                m.GetTaxiWaypointIndex(), pos, 50);
            // Spawn at the merge align point behind/right of
            // the station (10 m ahead of the holding aircraft,
            // clear to its right): DriveTowards then merges
            // onto the station heading instead of crossing in
            // front of the aircraft from a lateral staging.
            var staging = Offset(station.Lat, station.Lon,
                station.Heading, -40, 26);
            var merge = Offset(station.Lat, station.Lon,
                station.Heading, -26, 10);
            (double Lat, double Lon, double Heading,
                int Index) start = holding
                ? (staging.Lat, staging.Lon,
                    Bearing(staging, merge),
                    station.Index)
                : station;
            g.FollowPath = path;
            g.FollowSignature = signature;
            g.FollowIndex = station.Index;
            g.FollowRendezvous = (station.Lat, station.Lon,
                station.Heading);
            g.FollowRendezvousIndex = station.Index;
            g.FollowArriving = holding;
            g.FollowMe = SpawnGuidanceVehicle(
                KeyOf(m) + "-followme",
                GroundVehicleRole.FollowMe, m,
                start.Lat, start.Lon, start.Heading);
            g.FollowLights = true;
            _sim.SetGroundVehicleLights(g.FollowMe.Key, true);
            _logger.LogInformation(holding
                ? "🚗 Follow-me {Callsign}: dispatched to " +
                  "holding point, aircraft waits for it"
                : "🚗 Follow-me {Callsign}: guiding 50 m " +
                  "ahead (low vis/night/forced)",
                m.Callsign);
        }
        if (g.FollowMe is not { } fv) return;
        if (!VisualSettled(fv))
        {
            // Car not in the sim yet: it does not drive and
            // the arrival is not released behind a ghost. On
            // escort the aircraft holds; taxiing, it is capped
            // to a stop behind the (still creating) guide.
            fv.SpeedMps = 0;
            _sim.UpdateGroundVehicle(fv.Key, fv.Lat, fv.Lon,
                fv.HeadingDeg, 0, 0, 0, 0, 0);
            if (g.FollowArriving)
                m.SetFollowMeGuide(false,
                    DistanceM(pos.Lat, pos.Lon, fv.Lat, fv.Lon),
                    0);
            else if (!g.FollowRetiring)
                m.SetFollowMeGuide(true, 36, 0);
            return;
        }
        if (g.FollowArriving)
        {
            var arrived = DriveTowards(fv,
                g.FollowRendezvous.Lat, g.FollowRendezvous.Lon,
                dt, g.FollowRendezvous.Heading);
            _sim.UpdateGroundVehicle(fv.Key, fv.Lat, fv.Lon,
                fv.HeadingDeg, fv.SpeedMps, 0, 0, 0, 0);
            var holdGap = DistanceM(pos.Lat, pos.Lon,
                fv.Lat, fv.Lon);
            m.SetFollowMeGuide(false, holdGap, 0);
            if (arrived || holdGap <= 52 &&
                DistanceM(fv.Lat, fv.Lon,
                    g.FollowRendezvous.Lat,
                    g.FollowRendezvous.Lon) < 8)
            {
                g.FollowArriving = false;
                g.FollowIndex = g.FollowRendezvousIndex;
                fv.SpeedMps = 0;
                m.SetFollowMeGuide(true, holdGap, 0);
                m.ReleaseArrivalBehindFollowMe();
            }
            return;
        }
        if (signature != g.FollowSignature && !g.FollowRetiring)
        {
            // Route changed under it (exit -> taxi-in, replan):
            // adopt the new path at the nearest node ahead.
            g.FollowPath = path;
            g.FollowSignature = signature;
            g.FollowIndex = NearestPathIndex(path, fv.Lat, fv.Lon,
                m.GetTaxiWaypointIndex());
        }
        var followPath = g.FollowPath ?? path;
        var gap = DistanceM(pos.Lat, pos.Lon, fv.Lat, fv.Lon);
        var remaining = RemainingFrom(followPath, g.FollowIndex,
            fv.Lat, fv.Lon);
        // Retire laterally at the penultimate node / before the
        // stand or holding point, or when no longer wanted.
        if (!g.FollowRetiring &&
            (!wanted || g.FollowIndex >= followPath.Count - 1 ||
             remaining < 55))
        {
            g.FollowRetiring = true;
            g.FollowRetireSec = -1;
            var side = Offset(fv.Lat, fv.Lon, fv.HeadingDeg,
                0, 15);
            g.FollowRetireTarget = side;
            m.SetFollowMeGuide(false, gap, 0);
            _logger.LogInformation(
                "🚗 Follow-me {Callsign} retiring laterally",
                m.Callsign);
        }
        if (g.FollowRetiring)
        {
            var arrived = DriveTowards(fv,
                g.FollowRetireTarget.Lat,
                g.FollowRetireTarget.Lon, dt);
            _sim.UpdateGroundVehicle(fv.Key, fv.Lat, fv.Lon,
                fv.HeadingDeg, fv.SpeedMps, 0, 0, 0, 0);
            if (arrived)
            {
                if (g.FollowRetireSec < 0) g.FollowRetireSec = 0;
                g.FollowRetireSec += dt;
                if (g.FollowRetireSec >= 10)
                {
                    RemoveVehicle(ref g.FollowMe);
                    g.FollowPath = null;
                    g.FollowRetiring = false;
                    g.FollowSignature = "";
                }
            }
            return;
        }
        // Elastic control: never escape (>70 m wait), never
        // crowd (<45 m pull away), curve speed capped.
        while (g.FollowIndex < followPath.Count &&
               DistanceM(fv.Lat, fv.Lon,
                   followPath[g.FollowIndex].Latitude,
                   followPath[g.FollowIndex].Longitude) < 6)
            g.FollowIndex++;
        if (g.FollowIndex >= followPath.Count) return;
        var target = followPath[g.FollowIndex];
        var bearing = Bearing((fv.Lat, fv.Lon),
            (target.Latitude, target.Longitude));
        var turnErr = Math.Abs(Wrap(bearing - fv.HeadingDeg));
        var maxMps = (m.Profile.Type.TaxiSpeedKts + 2) * 0.514444;
        if (turnErr > 25) maxMps = Math.Min(maxMps, 2.2);
        var aircraftMps = m.GetSpeedKts() * 0.514444;
        var wantMps = gap > 70 ? 0
            : Math.Clamp(aircraftMps + (50 - gap) * 0.06,
                0, maxMps);
        DriveGuidanceVehicle(fv, target.Latitude,
            target.Longitude, wantMps, dt);
        var newGap = DistanceM(pos.Lat, pos.Lon, fv.Lat, fv.Lon);
        m.SetFollowMeGuide(true, newGap,
            fv.SpeedMps / 0.514444);
        _sim.UpdateGroundVehicle(fv.Key, fv.Lat, fv.Lon,
            fv.HeadingDeg, fv.SpeedMps, 0, 0, 0, 0);
    }

    private void UpdateWingwalkers(Guidance g, AircraftManager m,
        IReadOnlyList<AircraftManager> fleet,
        AircraftManager.AircraftState state,
        (double Lat, double Lon) pos, bool inBubble, double dt)
    {
        var towing = state is
            AircraftManager.AircraftState.Pushback or
            AircraftManager.AircraftState.Towing;
        if (towing && inBubble && !g.WingRetiring &&
            g.WingLeft == null)
        {
            var (l, r) = WingtipPoints(m, pos);
            var facing = state ==
                    AircraftManager.AircraftState.Pushback
                ? (m.GetHeading() + 180) % 360 : m.GetHeading();
            g.WingLeft = SpawnGuidanceVehicle(
                KeyOf(m) + "-wingL",
                GroundVehicleRole.Wingwalker, m,
                l.Lat, l.Lon, facing);
            g.WingRight = SpawnGuidanceVehicle(
                KeyOf(m) + "-wingR",
                GroundVehicleRole.Wingwalker, m,
                r.Lat, r.Lon, facing);
            _logger.LogInformation(
                "🧍 Wingwalkers {Callsign} at wingtips " +
                "(span {Span:F1} m)", m.Callsign,
                m.Profile.Type.WingspanMeters);
        }
        if (!towing && (g.WingLeft != null || g.WingRight != null)
            && !g.WingRetiring)
        {
            // Apart to the apron edge, then despawn.
            g.WingRetiring = true;
            g.WingHold = false;
            m.SetWingwalkerHold(false);
            if (g.WingLeft is { } wl)
                g.WingLeftTarget = Offset(wl.Lat, wl.Lon,
                    m.GetHeading(), 0, -15);
            if (g.WingRight is { } wr)
                g.WingRightTarget = Offset(wr.Lat, wr.Lon,
                    m.GetHeading(), 0, 15);
        }
        if (!inBubble && towing)
        {
            RemoveVehicle(ref g.WingLeft);
            RemoveVehicle(ref g.WingRight);
            if (g.WingHold)
            {
                g.WingHold = false;
                m.SetWingwalkerHold(false);
            }
            return;
        }
        if (g.WingRetiring)
        {
            var doneL = g.WingLeft == null ||
                DriveTowards(g.WingLeft, g.WingLeftTarget.Lat,
                    g.WingLeftTarget.Lon, dt);
            var doneR = g.WingRight == null ||
                DriveTowards(g.WingRight, g.WingRightTarget.Lat,
                    g.WingRightTarget.Lon, dt);
            foreach (var v in new[] { g.WingLeft, g.WingRight })
                if (v != null)
                    _sim.UpdateGroundVehicle(v.Key, v.Lat, v.Lon,
                        v.HeadingDeg, v.SpeedMps, 0, 0, 0, 0);
            if (doneL && doneR)
            {
                RemoveVehicle(ref g.WingLeft);
                RemoveVehicle(ref g.WingRight);
                g.WingRetiring = false;
            }
            return;
        }
        if (!towing || g.WingLeft == null || g.WingRight == null)
            return;
        // Synchronised to the wingtips every frame, walking
        // speed written for the march animation.
        var (left, right) = WingtipPoints(m, pos);
        var facingNow = state ==
                AircraftManager.AircraftState.Pushback
            ? (m.GetHeading() + 180) % 360 : m.GetHeading();
        var walkMps = Math.Min(m.GetSpeedKts() * 0.514444, 1.6);
        foreach (var (v, at) in new[]
                 { (g.WingLeft, left), (g.WingRight, right) })
        {
            v.Lat = at.Lat; v.Lon = at.Lon;
            v.HeadingDeg = facingNow;
            v.SpeedMps = walkMps;
            _sim.UpdateGroundVehicle(v.Key, v.Lat, v.Lon,
                v.HeadingDeg, v.SpeedMps, 0, 0, 0, 0);
        }
        // Obstacle watch: any other fleet aircraft within 15 m
        // of a wingtip stops the tug (18 m clear hysteresis).
        var nearest = double.MaxValue;
        foreach (var other in fleet)
        {
            if (other == m) continue;
            var op = other.GetPosition();
            if (op.Lat == 0) continue;
            nearest = Math.Min(nearest, Math.Min(
                DistanceM(left.Lat, left.Lon, op.Lat, op.Lon),
                DistanceM(right.Lat, right.Lon, op.Lat, op.Lon)));
        }
        var hold = g.WingHold ? nearest < 18 : nearest < 15;
        if (hold != g.WingHold)
        {
            g.WingHold = hold;
            m.SetWingwalkerHold(hold);
            _logger.LogWarning(
                "🧍 Wingwalkers {Callsign}: nearest traffic " +
                "{Dist:F0} m from wingtip -> {State}",
                m.Callsign, nearest,
                hold ? "STOP" : "clear");
        }
    }

    private static ((double Lat, double Lon) Left,
        (double Lat, double Lon) Right) WingtipPoints(
        AircraftManager m, (double Lat, double Lon) pos)
    {
        var type = m.Profile.Type;
        var lateral = type.WingspanMeters / 2.0 + 3.0;
        var back = -0.15 * type.LengthMeters;
        return (Offset(pos.Lat, pos.Lon, m.GetHeading(),
                    back, -lateral),
                Offset(pos.Lat, pos.Lon, m.GetHeading(),
                    back, lateral));
    }

    private static void DriveGuidanceVehicle(Vehicle v,
        double tLat, double tLon, double wantMps, double dt)
    {
        var bearing = Bearing((v.Lat, v.Lon), (tLat, tLon));
        var err = Wrap(bearing - v.HeadingDeg);
        if (Math.Abs(err) > 60)
            wantMps = Math.Min(wantMps, 1.0);
        v.SpeedMps += Math.Clamp(wantMps - v.SpeedMps,
            -1.2 * dt, 0.9 * dt);
        // Bicycle model like DriveTowards: heading rate from
        // speed and turning radius, never a turn on the spot
        // while waiting for the aircraft to close the gap.
        var (_, minRadius) = DriveLimits(v.Role);
        var maxRate = Math.Abs(v.SpeedMps) / minRadius *
            180 / Math.PI;
        v.HeadingDeg = (v.HeadingDeg + Math.Clamp(err,
            -maxRate * dt, maxRate * dt) + 360) % 360;
        var h = v.HeadingDeg * Math.PI / 180;
        v.Lat += v.SpeedMps * dt * Math.Cos(h) / 111320.0;
        v.Lon += v.SpeedMps * dt * Math.Sin(h) /
            (111320.0 * Math.Cos(v.Lat * Math.PI / 180));
    }

    private static (double Lat, double Lon, double Heading,
        int Index) PointAheadOnPath(List<TaxiNode> path,
        int fromIndex, (double Lat, double Lon) pos,
        double aheadM)
    {
        var prev = pos;
        var left = aheadM;
        for (var i = Math.Max(0, fromIndex); i < path.Count; i++)
        {
            var node = (path[i].Latitude, path[i].Longitude);
            var seg = DistanceM(prev.Lat, prev.Lon,
                node.Item1, node.Item2);
            if (seg >= left && seg > 0)
            {
                var f = left / seg;
                return (prev.Lat + (node.Item1 - prev.Lat) * f,
                    prev.Lon + (node.Item2 - prev.Lon) * f,
                    Bearing(prev, node), i);
            }
            left -= seg;
            prev = node;
        }
        var last = path[^1];
        return (last.Latitude, last.Longitude,
            Bearing(prev, (last.Latitude, last.Longitude)),
            path.Count - 1);
    }

    private static int NearestPathIndex(List<TaxiNode> path,
        double lat, double lon, int minIndex)
    {
        var best = Math.Clamp(minIndex, 0, path.Count - 1);
        var bestD = double.MaxValue;
        for (var i = best; i < path.Count; i++)
        {
            var d = DistanceM(lat, lon, path[i].Latitude,
                path[i].Longitude);
            if (d < bestD) { bestD = d; best = i; }
        }
        return best;
    }

    private static double RemainingFrom(List<TaxiNode> path,
        int index, double lat, double lon)
    {
        if (index >= path.Count) return 0;
        var total = DistanceM(lat, lon, path[index].Latitude,
            path[index].Longitude);
        for (var i = index; i + 1 < path.Count; i++)
            total += DistanceM(path[i].Latitude,
                path[i].Longitude, path[i + 1].Latitude,
                path[i + 1].Longitude);
        return total;
    }

    private static bool IsAccess(Service s) =>
        s.Jetway || s.Role is
            GroundVehicleRole.BoardingStairs or
            GroundVehicleRole.Cobus or
            GroundVehicleRole.Ambulift;

    // Next phase starts when previous vehicles have LEFT.
    // Persistent stand equipment (GPU/chocks/stairs/cobus/ACU)
    // is the exception: it stays docked all scale, so the
    // next phase only needs it docked/working, while its
    // checklist entry stays InProgress until departure
    // withdrawal makes it Completed.
    // Docked AND deployed: the root and every companion exist,
    // the assembly has arrived, and each accepted cfg channel
    // has reached its deployed segment.
    // Working alone was premature: the next phase (and
    // passenger access) started the frame a vehicle reached
    // its point, before chocks were placed, the GPU cable
    // connected or the stairs deployed.
    private bool Deployed(Service s) =>
        s.Vehicle is { Phase: VehiclePhase.Working } v &&
        v.Anim01 >= 0.99 && VisualSettled(v) &&
        _sim.GroundVehicleAssemblyReady(v.Key) &&
        _sim.GroundVehicleChannelsDeployed(v.Key) &&
        (s.Role is not (GroundVehicleRole.ChocksCones or
                GroundVehicleRole.GroundPowerUnit) ||
         s.ElapsedSec >= 10 || s.WorkDone);

    /// The root object and all declared companions exist. Until
    /// then the vehicle must not drive, dock or count service time:
    /// creation is async and candidate retries can take
    /// seconds, during which the logical vehicle used to
    /// drive/dock/complete and then pop in at the dock.
    private bool VisualSettled(Vehicle v) =>
        !v.Spawned || (_sim.GroundVehicleReady(v.Key) &&
            _sim.GroundVehicleAssemblyReady(v.Key));

    // Test 158 (17-step sequence): the next phase starts
    // when the previous WORK is done and its vehicle is on
    // its way out (step 12 withdrawal overlaps boarding);
    // the service itself is only Done when the vehicle is
    // physically Gone. Persistent equipment must be docked
    // and deployed; released access (step 13) counts too.
    private bool PhaseActive(Turnaround t, Service s)
    {
        // Phases are authoritative; within one phase preserve the
        // authored order too (GPU -> chocks -> access equipment).
        // A persistent stand unit unlocks the next item only after
        // its complete assembly is docked and deployed. A mobile
        // service unlocks it only after physical withdrawal.
        var current = t.Services.IndexOf(s);
        if (current < 0) return false;
        return t.Services.Select((service, index) =>
                (service, index))
            .Where(x => x.service.Phase < s.Phase ||
                (x.service.Phase == s.Phase &&
                 x.index < current))
            .All(x => x.service.Completed ||
                (x.service.PersistentUntilDeparture &&
                 (Deployed(x.service) ||
                  x.service.Jetway && JetwayDocked(t))));
    }

    // Only a verified connection counts (audit 186): elapsed
    // time since TOGGLE_JETWAY is NOT docking on NonATC.
    private static bool JetwayDocked(Turnaround t) =>
        t.JetwayConnected && !t.JetwayFallbackStairs;

    private Turnaround BuildTurnaround(string key,
        AircraftManager m, bool jetway, bool full = false,
        bool deicing = false, bool acu = false)
    {
        var type = m.Profile.Type;
        var load = m.Profile.Load;
        var size = Math.Clamp(type.LengthMeters / 37.6, 0.6, 2.2);
        // Test 153 activation rules. Estimated ground time from
        // size/load (no schedule exists yet): a narrowbody full
        // of pax/fuel is a >45 min scale, a regional quick turn
        // is not. International = flight-plan ICAO country
        // prefixes differ (LE->LF yes, LE->LE no; heuristic
        // until the generator supplies real countries).
        var estMinutes = 28 + load.Passengers * 0.09 +
            (size - 1) * 18 + load.FuelKg / 900.0;
        var plan = m.CurrentFlightPlan;
        var international = plan != null &&
            plan.Origin.Ident.Length >= 2 &&
            plan.Destination.Ident.Length >= 2 &&
            !string.Equals(plan.Origin.Ident[..2],
                plan.Destination.Ident[..2],
                StringComparison.OrdinalIgnoreCase);
        // Test 154 (testing): every service runs, each for
        // its own duration in seconds. Nothing is stretched
        // to a 45-minute scale; estMinutes is only reported.
        var longServices = true;
        var uld = type.Role == AircraftRole.CargoAirliner &&
            !string.IsNullOrWhiteSpace(type.UldCode) &&
            type.CargoDoorSillHeightMeters.HasValue &&
            type.CargoDoorWidthMeters.HasValue;
        var t = new Turnaround
        {
            Key = key, Aircraft = m, Full = full, Jetway = jetway,
            DeicingRequired = deicing, AcuRequired = acu,
            LongServices = longServices,
            International = international,
            EstimatedGroundMinutes = estMinutes,
            UldRequired = uld,
            // 5% realistic APU-inop event: ASU truck at
            // departure instead of APU bleed.
            // Never schedule an air-start phase if neither GSX nor a
            // documented native ASU title is installed. The APU path
            // remains the truthful fallback; do not wedge departure.
            ApuInop = CandidatesFor(m,
                GroundVehicleRole.AirStartUnit).Length > 0 &&
                Random.Shared.NextDouble() < 0.05
        };
        // Test 166 (Rampflow Team reference, authorized;
        // implementation and data are TrafficBrain's own):
        // bounded per-service jitter so no two turnarounds
        // run on identical clocks. Deterministic per
        // aircraft+service (stable across bubble culling),
        // +-12% on duration, never on GPU-first ordering.
        double Jitter(string name)
        {
            var h = 2166136261u;
            foreach (var c in key + "|" + name)
            { h ^= c; h *= 16777619u; }
            return 0.88 + (h % 1000) / 1000.0 * 0.24;
        }
        void Add(int phase, string name, string detail,
            double seconds, GroundVehicleRole? role = null,
            bool isJetway = false, bool persistent = false,
            int unitVariant = 0) =>
            t.Services.Add(new Service
            {
                Phase = phase, Name = name, Detail = detail,
                DurationSec = seconds * size * Jitter(name),
                Role = role, UnitVariant = unitVariant,
                Jetway = isJetway,
                PersistentUntilDeparture = persistent
            });
        // Test 158, Jon's 17-step turnaround. Phase 0
        // (steps 1-3): GPU FIRST and alone until it is
        // docked (SpawnVehicles gates everything else on
        // it) — on spawn the whole fleet must not rush the
        // aircraft. Then chocks/cones, PCA, jetway or
        // stairs+cobus+ambulift, staggered one by one.
        Add(0, "GPU", "ground power, cable al receptáculo",
            40, GroundVehicleRole.GroundPowerUnit,
            persistent: true);
        Add(0, "Calzos y conos", "calzos en tren, conos puntas",
            35, GroundVehicleRole.ChocksCones,
            persistent: true);
        if (jetway)
            Add(0, "Pasarela", "finger a puerta delantera izq.",
                60, isJetway: true, persistent: true);
        else
        {
            Add(0, "Escalera", "escalera móvil, stand remoto",
                60, GroundVehicleRole.BoardingStairs,
                persistent: true);
            Add(0, "Cobus", "autobús pasajeros stand remoto",
                60, GroundVehicleRole.Cobus, persistent: true);
            // Ambulift is optional and is absent from the inspected
            // GSX GroundVehicles catalog and native MSFS title list.
            // Add it only when the installed catalog actually provides
            // a complete candidate; otherwise never block every remote
            // stand on an object that cannot exist.
            if (CandidatesFor(m, GroundVehicleRole.Ambulift).Length > 0)
                Add(0, "Ambulift", "PRM, puerta trasera",
                    60, GroundVehicleRole.Ambulift,
                    persistent: true);
            else
                _logger.LogWarning(
                    "🧰 OPTIONAL SKIP Ambulift {Callsign}: " +
                    "no GSX/native candidate in installed catalog",
                    m.Callsign);
            // Test 166 multi-unit by pax/size (own rule):
            // a widebody remote stand boards through two
            // doors with two buses, not one of each.
            if (load.Passengers >= 220 ||
                type.WingspanMeters >= 45)
            {
                Add(0, "Escalera trasera",
                    "segunda puerta, stand remoto", 60,
                    GroundVehicleRole.BoardingStairs,
                    persistent: true, unitVariant: 1);
                Add(0, "Cobus 2", "segundo autobús pasajeros",
                    60, GroundVehicleRole.Cobus,
                    persistent: true, unitVariant: 1);
            }
        }
        if (acu && CandidatesFor(m,
                GroundVehicleRole.AirConditioningUnit).Length > 0)
            Add(0, "ACU / PCA",
                "aire acondicionado en tierra (>=28 C)", 60,
                GroundVehicleRole.AirConditioningUnit,
                persistent: true);
        else if (acu)
        {
            t.AcuUnavailableLogged = true;
            _logger.LogWarning(
                "🧰 OPTIONAL SKIP ACU {Callsign}: no GSX/native " +
                "candidate; aircraft packs remain unavailable",
                m.Callsign);
        }
        var loaderRole = uld
            ? GroundVehicleRole.UldLoader
            : GroundVehicleRole.BaggageLoader;
        var loaderName = uld ? "ULD" : "equipaje";
        // Phase 1: passengers disembark before service trucks enter.
        // Test 171: invisible flow counts 1 pax / 1.2 s, so the
        // nominal duration must cover 1.2 s/pax even after the
        // Add() size*jitter scaling (jitter min 0.88): the old
        // 90+0.55/pax capped ElapsedSec at ~177 s for 158 pax,
        // PeopleDone froze at 147/158 and the strict 168 sequence
        // deadlocked the whole turnaround. Tick() also no longer
        // caps ElapsedSec for people services (the real guard);
        // WorkDone still requires every person counted.
        Add(1, "Desembarque", $"{load.Passengers} pax",
            30 + load.Passengers * 1.25);
        t.Services[^1].PeopleTarget = load.Passengers;
        Add(2, $"Descarga {loaderName}",
            $"{load.BaggageKg:F0} kg equipaje · " +
            $"{load.CargoKg:F0} kg carga",
            120 + load.BaggageKg / 16.0, loaderRole);
        // All services, each at its own testing duration.
        if (longServices)
        {
            // Serial service lanes: catering -> baggage -> fuel ->
            // lavatory -> potable water -> cabin cleaning. Each phase
            // waits for the previous vehicle to be physically gone.
            Add(3, "Catering", $"{load.CateringKg:F0} kg",
                120 + load.CateringKg / 4.0,
                GroundVehicleRole.Catering);
            if (type.WingspanMeters >= 45 ||
                load.Passengers >= 280)
                Add(3, "Catering delantero",
                    "segunda unidad, puerta delantera der.",
                    120 + load.CateringKg / 6.0,
                    GroundVehicleRole.Catering,
                    unitVariant: 1);
        }
        Add(4, "Repostaje", $"{load.FuelKg:F0} kg block fuel",
            150 + load.FuelKg / 45.0,
            GroundVehicleRole.FuelTruck);
        if (longServices)
        {
            Add(5, "Lavatory", "vaciado aguas residuales", 150,
                GroundVehicleRole.LavatoryTruck);
            Add(6, "Agua potable", "relleno tanque agua", 120,
                GroundVehicleRole.PotableWaterTruck);
            Add(7, "Limpieza cabina",
                "cleaning tras desembarque",
                150 + load.Passengers * 0.5,
                GroundVehicleRole.CleaningTruck);
        }
        Add(8, $"Carga {loaderName}",
            $"{load.BaggageKg:F0} kg equipaje · " +
            $"{load.CargoKg:F0} kg carga",
            120 + load.BaggageKg / 16.0, loaderRole);
        // Phases 8-10: load after cleaning; then boarding and crew.
        // Same 171 math as disembarkation (boarding a touch
        // slower): old 120+0.8/pax deadlocked above ~300 pax.
        Add(9, "Embarque", $"{load.Passengers} pax",
            45 + load.Passengers * 1.3);
        t.Services[^1].PeopleTarget = load.Passengers;
        Add(10, "Crew van", "cambio de tripulación", 75,
            GroundVehicleRole.CrewVan);
        // Phase 11: walkaround/checks after access equipment is
        // physically clear. Phase 12: deicing only when requested,
        // immediately before departure preparation/pushback.
        Add(11, "Cierre y checks",
            "puertas, loadsheet, walkaround", 90);
        if (deicing)
            Add(12, "Deicing",
                "fluido antihielo, holdover desde aplicación",
                240, GroundVehicleRole.DeicingTruck);
        _logger.LogInformation(
            "🧰 Ground handling {Callsign}: secuencia con " +
            "referencia autorizada de Rampflow Team " +
            "(crédito visible en UI); implementación y " +
            "datos propios de TrafficBrain",
            m.Callsign);
        return t;
    }

    /// Weather can arrive/change after the turnaround was
    /// built: add deicing (<=-4 C or snow near freezing) / ACU (>=28 C) when
    /// they become required, drop them while still pending if
    /// the weather clears. Never touches a running service.
    private void EnsureWeatherServices(Turnaround t,
        double? outsideTempC, int precipState)
    {
        if (outsideTempC == null || t.DeparturePrepStarted)
            return;
        var snow = (precipState & 4) != 0;
        var deice = outsideTempC.Value <= -4 || (snow && outsideTempC.Value <= 1);
        var acu = outsideTempC.Value >= 28;
        var size = Math.Clamp(
            t.Aircraft.Profile.Type.LengthMeters / 37.6,
            0.6, 2.2);
        if (deice && !t.Services.Any(s =>
                s.Role == GroundVehicleRole.DeicingTruck))
        {
            t.DeicingRequired = true;
            t.Services.Add(new Service
            {
                Phase = 12, Name = "Deicing",
                Detail = "fluido antihielo, holdover",
                DurationSec = 240 * size,
                Role = GroundVehicleRole.DeicingTruck
            });
            _logger.LogInformation(
                "🧰 Deicing called {Callsign} ({Temp:F0} C, " +
                "snow={Snow})", t.Aircraft.Callsign,
                outsideTempC.Value, snow);
        }
        if (!deice)
            t.Services.RemoveAll(s =>
                s.Role == GroundVehicleRole.DeicingTruck &&
                s.State == GroundServiceState.Pending &&
                s.Vehicle == null);
        if (acu && !t.Services.Any(s =>
                s.Role == GroundVehicleRole.AirConditioningUnit))
        {
            t.AcuRequired = true;
            if (CandidatesFor(t.Aircraft,
                    GroundVehicleRole.AirConditioningUnit).Length > 0)
            {
                t.Services.Add(new Service
                {
                    Phase = 0, Name = "ACU / PCA",
                    Detail = "aire acondicionado en tierra",
                    DurationSec = 60 * size,
                    Role = GroundVehicleRole.AirConditioningUnit,
                    PersistentUntilDeparture = true
                });
                _logger.LogInformation(
                    "🧰 ACU called {Callsign} ({Temp:F0} C)",
                    t.Aircraft.Callsign, outsideTempC.Value);
            }
            else if (!t.AcuUnavailableLogged)
            {
                t.AcuUnavailableLogged = true;
                _logger.LogWarning(
                    "🧰 OPTIONAL SKIP ACU {Callsign}: no GSX/native " +
                    "candidate; packs unavailable",
                    t.Aircraft.Callsign);
            }
        }
        if (!acu)
            t.Services.RemoveAll(s =>
                s.Role ==
                    GroundVehicleRole.AirConditioningUnit &&
                s.State == GroundServiceState.Pending &&
                s.Vehicle == null);
    }

    // Test 183: why the bridge never moved. Our aircraft are
    // AICreateNonATCAircraft; MSFS only docks TOGGLE_JETWAY
    // for the user aircraft and ATC-parked traffic
    // (DevSupport 17529), so the event is sent to the right
    // ObjectId and ignored. Two local faults hid that: the
    // toggle waited for chocks+GPU (minutes, or forever if a
    // vehicle stuck) and JetwayDocked then assumed success
    // after 12 s. Now: toggle early once stopped, log the
    // exact stand/alignment, and if nothing is verified in
    // 20 s fall back to visible rear stairs instead of
    // pretending the bridge docked. A ParkedATC helper is
    // the only known workaround and needs an invisible
    // helper model package; not faked here.
    private void AddJetwayFallbackStairs(Turnaround t,
        string detail)
    {
        if (t.JetwayFallbackStairs) return;
        t.JetwayFallbackStairs = true;
        foreach (var js in t.Services.Where(x => x.Jetway))
            js.Completed = true;
        t.Services.Add(new Service
        {
            Phase = 0, Name = "Escalera trasera",
            Detail = "sin pasarela verificada",
            DurationSec = 60,
            Role = GroundVehicleRole.BoardingStairs,
            PersistentUntilDeparture = true
        });
        _logger.LogWarning(
            "🧰 Jetway NO acoplada {Callsign} stand {Stand} " +
            "({Detail}) -> escalera trasera visible. " +
            "TOGGLE_JETWAY no actúa en aviones NonATC.",
            t.Aircraft.Callsign, t.Aircraft.OriginStand,
            detail);
    }

    private void TryConnectJetway(Turnaround t,
        bool force = false)
    {
        var m = t.Aircraft;
        if (!t.Jetway || t.JetwayConnected ||
            t.JetwayRequested || t.JetwayFallbackStairs)
            return;
        if (m.ObjectId is not { } oid)
        {
            if (force)
                _logger.LogWarning(
                    "🧰 JETWAY TEST {Callsign}: sin ObjectId " +
                    "todavía, no se envió nada", m.Callsign);
            return;
        }
        var age = (DateTime.UtcNow - t.StartedUtc)
            .TotalSeconds;
        if (!force && (age < 3 || m.GetSpeedKts() > 1))
            return;
        var aligned = false;
        var detail = "sin pose de stand";
        if (m.ArrivalStandPose is { } pose)
        {
            var pos = m.GetPosition();
            var dist = DistanceM(pos.Lat, pos.Lon,
                pose.Lat, pose.Lon);
            var hdgErr = Math.Abs(Wrap(
                m.GetHeading() - pose.HeadingDeg));
            aligned = dist <= 14 && hdgErr <= 10;
            detail = $"{dist:F1} m del stand, rumbo " +
                $"error {hdgErr:F0}°";
        }
        if (!aligned && m.ArrivalStandPose != null &&
            !force)
        {
            // Give the final entry a chance to settle; only
            // after 30 s is misalignment a verdict.
            if (age >= 30)
                AddJetwayFallbackStairs(t,
                    "desalineado: " + detail);
            return;
        }
        t.JetwayRequested = true;
        t.JetwayToggled = true;
        t.JetwayConnectElapsedSec = 0;
        t.JetwayRequestedUtc = DateTime.UtcNow;
        // Test 195: invisible ParkedATC helper is the only
        // path that can actually dock; TOGGLE_JETWAY on our
        // NonATC aircraft is ignored by MSFS. Helper verdict
        // arrives via callback (<=90 s); failure falls back
        // to rear stairs honestly.
        if (_sim.JetwayHelperPackagePresent &&
            AirportIcao.Length >= 3 &&
            m.ArrivalStandPose is { } standPose)
        {
            t.JetwayHelperPending = true;
            _sim.DockJetwayHelper(t.Key, AirportIcao,
                m.Profile.Type.IcaoType,
                standPose.Lat, standPose.Lon,
                (ok, why) =>
                {
                    t.JetwayHelperPending = false;
                    if (t.JetwayFallbackStairs) return;
                    if (ok)
                    {
                        t.JetwayConnected = true;
                        _logger.LogInformation(
                            "🧰 Jetway ACOPLADA {Callsign} " +
                            "stand {Stand} (helper ParkedATC)",
                            m.Callsign, m.OriginStand);
                    }
                    else
                        AddJetwayFallbackStairs(t,
                            "helper: " + why);
                }, m.Profile.Type.WingspanMeters);
        }
        else
            _sim.ToggleJetway(oid);
        _logger.LogInformation(
            "🧰 Jetway solicitada {Callsign} stand {Stand} " +
            "parkingId={ParkingId} ObjectId={ObjectId} " +
            "({Detail}); si en {Timeout:F0} s no se " +
            "verifica, escalera trasera",
            m.Callsign, m.OriginStand,
            m.StandParkingId >= 0
                ? m.StandParkingId : m.ArrivalParkingId,
            oid, detail,
            GroundLogic.JetwayTimeoutSec(
                t.JetwayHelperPending));
    }

    /// Manual isolation test (test panel). Test 202: one
    /// click docks via the ParkedATC helper on the aircraft's
    /// real gate (placeholder already under it is adopted);
    /// a second click retracts. The old button only sent
    /// TOGGLE_JETWAY to the NonATC aircraft, which MSFS
    /// ignores, so it could never pass (log 200600:
    /// parkingId=-1, sin pose, toggle ignored while 40
    /// placeholders held gates). Toggle remains only as the
    /// honest fallback without helper package/stand pose.
    public string ToggleJetwayTest(AircraftManager m,
        bool standHasJetway)
    {
        if (m.ObjectId is not { } oid)
            return $"{m.Callsign}: sin ObjectId, nada enviado";
        var key = KeyOf(m);
        var parkingId = m.StandParkingId >= 0
            ? m.StandParkingId : m.ArrivalParkingId;
        var detail = "sin pose de stand";
        if (m.ArrivalStandPose is { } pose0)
        {
            var pos = m.GetPosition();
            detail = $"{DistanceM(pos.Lat, pos.Lon, pose0.Lat, pose0.Lon):F1} m del stand, " +
                $"rumbo error {Math.Abs(Wrap(m.GetHeading() - pose0.HeadingDeg)):F0}°";
        }
        string msg;
        if (_jetwayTestDocked.Contains(key) ||
            _jetwayTestPending.Contains(key))
        {
            _sim.UndockJetwayHelper(key);
            _jetwayTestDocked.Remove(key);
            _jetwayTestPending.Remove(key);
            msg = $"{m.Callsign} stand {m.OriginStand} " +
                $"parkingId={parkingId} ObjectId={oid} " +
                $"jetwayStand={standHasJetway} ({detail}): " +
                "helper retirado, pasarela a casa.";
        }
        else if (_sim.JetwayHelperPackagePresent &&
                 AirportIcao.Length >= 3 &&
                 m.ArrivalStandPose is { } pose)
        {
            _jetwayTestPending.Add(key);
            _sim.DockJetwayHelper(key, AirportIcao,
                m.Profile.Type.IcaoType, pose.Lat, pose.Lon,
                (ok, why) =>
                {
                    _jetwayTestPending.Remove(key);
                    if (ok) _jetwayTestDocked.Add(key);
                    _logger.LogInformation(
                        "🧰 JETWAY TEST {Callsign} stand {Stand} " +
                        "parkingId={ParkingId}: helper {Verdict} " +
                        "({Why})", m.Callsign, m.OriginStand,
                        parkingId,
                        ok ? "ACOPLADO" : "NO acoplado", why);
                }, m.Profile.Type.WingspanMeters);
            msg = $"{m.Callsign} stand {m.OriginStand} " +
                $"parkingId={parkingId} ObjectId={oid} " +
                $"jetwayStand={standHasJetway} ({detail}): " +
                "helper ParkedATC al gate reclamado; mira " +
                "si la pasarela se mueve (veredicto en log).";
        }
        else
        {
            _sim.ToggleJetway(oid);
            msg = $"{m.Callsign} stand {m.OriginStand} " +
                $"parkingId={parkingId} ObjectId={oid} " +
                $"jetwayStand={standHasJetway} ({detail}): " +
                "sin helper/pose, TOGGLE_JETWAY enviado. " +
                "En NonATC MSFS lo ignora.";
        }
        if (_active.TryGetValue(key, out var t) && t.Jetway &&
            !t.JetwayHelperPending &&
            _jetwayTestPending.Contains(key))
        {
            t.JetwayRequested = true;
            t.JetwayToggled = true;
            t.JetwayConnectElapsedSec = 0;
            t.JetwayRequestedUtc = DateTime.UtcNow;
        }
        _logger.LogWarning("🧰 JETWAY TEST {Detail}", msg);
        return msg;
    }

    /// Arrival power sequence: chocks + GPU -> engines and
    /// lights off. Jetway is requested early by
    /// TryConnectJetway, no longer gated on GPU/chocks.
    private void TickArrivalShutdown(Turnaround t)
    {
        var m = t.Aircraft;
        if (!t.ArrivalShutdownDone && !t.Full &&
            m.GetState() ==
                AircraftManager.AircraftState.Complete &&
            m.MarshallerReleased)
        {
            m.ShutdownEnginesAndLightsAtStand();
            t.ArrivalShutdownDone = true;
        }
        if (t.JetwayRequested && !t.JetwayConnected &&
            !t.JetwayFallbackStairs &&
            t.JetwayRequestedUtc != DateTime.MinValue &&
            (DateTime.UtcNow - t.JetwayRequestedUtc)
                .TotalSeconds >=
                GroundLogic.JetwayTimeoutSec(
                    t.JetwayHelperPending))
            AddJetwayFallbackStairs(t,
                "sin acople verificado (timeout)");
        if (t.Full || m.GetState() ==
                AircraftManager.AircraftState.Complete)
            TryConnectJetway(t);
        bool Ready(GroundVehicleRole role)
        {
            var s = t.Services.FirstOrDefault(x =>
                x.Role == role);
            if (s == null) return true;
            return (s.Vehicle is
                        { Phase: VehiclePhase.Working } v &&
                    v.Anim01 >= 0.99 && VisualSettled(v) &&
                    s.ElapsedSec >= 8) ||
                s.ElapsedSec >= Math.Min(12, s.DurationSec);
        }
        if (!Ready(GroundVehicleRole.ChocksCones) ||
            !Ready(GroundVehicleRole.GroundPowerUnit))
            return;
        m.SetGroundPowerConnected(true);
        if (t.ArrivalShutdownDone)
            return;
        if (t.Full || m.GetState() ==
                AircraftManager.AircraftState.Complete)
            m.ShutdownEnginesAndLightsAtStand();
        t.ArrivalShutdownDone = true;
        if (!t.Jetway && !t.JetwayConnected)
        {
            t.JetwayConnected = true; // access connected
            _logger.LogInformation(
                "🧰 Remote stand {Callsign}: stairs + cobus, " +
                "no jetway", m.Callsign);
        }
    }

    /// Departure preparation (FULL TURNAROUND): APU start (or
    /// ASU truck on the 5% APU-inop roll), engine start,
    /// jetway/stairs/cobus/ACU/chocks disconnect, GPU LAST,
    /// then pushback. Nothing moves until the GPU is gone.
    private void TickDeparturePrep(Turnaround t, double dt)
    {
        var m = t.Aircraft;
        var mainDone = t.Services.All(s => s.Completed ||
            s.PersistentUntilDeparture);
        var nonPersistentGone = t.Services
            .Where(s => !s.PersistentUntilDeparture)
            .All(s => s.Vehicle == null ||
                s.Vehicle.Phase == VehiclePhase.Gone) &&
            (!_cartVehicles.TryGetValue(t.Key, out var cv) ||
                cv.Phase == VehiclePhase.Gone) &&
            (!_extraVehicles.TryGetValue(t.Key, out var ev) ||
                ev.Phase == VehiclePhase.Gone);
        if (!t.DeparturePrepStarted)
        {
            if (!mainDone || !nonPersistentGone) return;
            t.DeparturePrepStarted = true;
            // Doors + jetway disconnect at prep start.
            if (t.DoorsToggled && m.ObjectId is { } oid)
            {
                t.DoorsToggled = false;
                _sim.ToggleAircraftExit(oid, 0);
                _sim.ToggleAircraftExit(oid, 2);
            }
            if ((t.JetwayConnected || t.JetwayRequested) &&
                t.JetwayToggled &&
                m.ObjectId is { } joid)
            {
                t.JetwayConnected = false;
                t.JetwayRequested = false;
                t.JetwayToggled = false;
                foreach (var js in t.Services.Where(x => x.Jetway))
                    js.Completed = true;
                _sim.UndockJetwayHelper(t.Key);
                _sim.ToggleJetway(joid);
                _logger.LogInformation(
                    "🧰 Jetway disconnected {Callsign}",
                    m.Callsign);
            }
            if (t.ApuInop)
            {
                _logger.LogWarning(
                    "🧰 APU INOP {Callsign}: ASU air-start " +
                    "truck dispatched", m.Callsign);
                SpawnAsu(t);
            }
            else
            {
                m.StartApu();
                t.ApuTimerSec = 0;
            }
            _logger.LogInformation(
                "🧰 Departure prep {Callsign}: {Source}, " +
                "equipment disconnecting, GPU last",
                m.Callsign,
                t.ApuInop ? "ASU" : "APU starting");
        }
        // APU spool-up / ASU dock + blow.
        if (!t.ApuReady)
        {
            if (t.ApuInop)
            {
                // Bubble culling may have despawned the ASU
                // mid-prep: respawn it on re-entry.
                if (t.AsuVehicle == null ||
                    t.AsuVehicle.Phase == VehiclePhase.Gone)
                {
                    t.AsuVehicle = null;
                    t.AsuSpawned = false;
                    SpawnAsu(t);
                }
                if (t.AsuVehicle is { } asu)
                    TickVehicle(t, null, asu, dt,
                        countElapsed: false);
                var docked = t.AsuVehicle is
                    { Phase: VehiclePhase.Working };
                if (docked)
                {
                    if (t.AsuTimerSec < 0) t.AsuTimerSec = 0;
                    t.AsuTimerSec += dt;
                    if (t.AsuTimerSec >= 20) t.ApuReady = true;
                }
            }
            else
            {
                t.ApuTimerSec += dt;
                if (t.ApuTimerSec >= 20) t.ApuReady = true;
            }
            if (!t.ApuReady) return;
            _logger.LogInformation(
                "🧰 {Source} online {Callsign}",
                t.ApuInop ? "ASU" : "APU", m.Callsign);
        }
        if (!t.EnginesStarted)
        {
            t.EnginesStarted = true;
            m.StartEnginesForDeparture(t.ApuInop);
            // ASU disconnects once engines are running; the
            // GPU still stays until everything else is clear.
            if (t.AsuVehicle is { } asu)
                asu.Phase = VehiclePhase.Withdrawing;
        }
        if (t.AsuVehicle is { } asu2 &&
            asu2.Phase != VehiclePhase.Gone)
            TickVehicle(t, null, asu2, dt, countElapsed: false);
        // Persistent equipment (except GPU) withdraws now;
        // Tick() drives them because DeparturePrepStarted.
        var othersGone = t.Services
            .Where(s => s.PersistentUntilDeparture &&
                s.Role != GroundVehicleRole.GroundPowerUnit)
            .All(s => s.Vehicle == null ||
                s.Vehicle.Phase == VehiclePhase.Gone) &&
            (t.AsuVehicle == null ||
                t.AsuVehicle.Phase == VehiclePhase.Gone);
        if (!othersGone) return;
        // GPU last vehicle out, then pushback.
        if (!t.GpuReleaseStarted)
        {
            t.GpuReleaseStarted = true;
            m.SetGroundPowerConnected(false);
            _logger.LogInformation(
                "🧰 GPU disconnecting last {Callsign}",
                m.Callsign);
        }
        var gpu = t.Services.FirstOrDefault(s =>
            s.Role == GroundVehicleRole.GroundPowerUnit);
        if (gpu?.Vehicle is { } gv &&
            gv.Phase != VehiclePhase.Gone)
            return; // Tick() withdraws it
        t.PushbackStarted = true;
        // The uploaded snapshot has a fully implemented SimConnect
        // tug engine (DispatchTug/ReleaseTug), but its AircraftManager
        // coupling/movement implementation is not part of this ZIP.
        // Do not call StartTaxiOut a pushback: it is only the taxi-out
        // hand-off available in the supplied source set.
        _logger.LogWarning(
            "🧰 GPU clear {Callsign}: taxi-out handoff only; " +
            "physical tug pushback requires AircraftManager " +
            "coupling source not present in Test167 ZIP",
            m.Callsign);
        m.StartTaxiOut();
    }

    private void SpawnAsu(Turnaround t)
    {
        if (t.AsuSpawned) return;
        t.AsuSpawned = true;
        var m = t.Aircraft;
        var pos = m.GetPosition();
        var hdg = m.GetHeading();
        var (fwd, right, hOff) = Coupling(
            GroundVehicleRole.AirStartUnit, m.Profile.Type);
        var target = Offset(pos.Lat, pos.Lon, hdg, fwd, right);
        var v = new Vehicle
        {
            Key = t.Key + "-AirStartUnit",
            Role = GroundVehicleRole.AirStartUnit,
            TargetLat = target.Lat, TargetLon = target.Lon,
            TargetHeadingDeg = (hdg + hOff + 360) % 360,
            Spawned = true
        };
        PlanDrive(v, m);
        _sim.SpawnGroundVehicle(v.Key,
            CandidatesFor(m, GroundVehicleRole.AirStartUnit),
            v.Lat, v.Lon, m.GroundAltitudeFt, v.HeadingDeg);
        t.AsuVehicle = v;
    }

    // Coupling points in aircraft frame (forward/right metres
    // from datum, nose = +forward). Fractions of length/wingspan
    // so every type docks at its own doors/holds/wing.
    private static (double Fwd, double Right, double HdgOffset)
        Coupling(GroundVehicleRole role, AircraftTypeProfile type)
    {
        var len = type.LengthMeters;
        var span = type.WingspanMeters;
        // Test 159: real door/service stations per type
        // (RampFlow profile coordinates for the FSLTL models,
        // adapted). Longitudinal station is exact; lateral is
        // pushed out to the vehicle centre where the profile
        // point is the door/boom end (catering, cleaning), so
        // the truck body never sits inside the fuselage.
        bool P(string key, out ServicePointProfiles.Point pt) =>
            ServicePointProfiles.TryGet(type.IcaoType, key, out pt);
        switch (role)
        {
            // Test 182: Coupling returns the DOOR for stairs,
            // not a vehicle stop point. Attach() backs the
            // model origin off by the chosen staircase's own
            // platform extension and parks it parallel to the
            // fuselage; the old perpendicular stop at
            // doorRight-3.2 put the platform metres inboard,
            // under the A380 wing (Jon screenshot).
            case GroundVehicleRole.BoardingStairs
                when P("doorL1", out var st):
                return (st.Fwd, st.Right, 0);
            case GroundVehicleRole.Catering
                when P("cateringRear", out var ca):
                return (ca.Fwd,
                    Math.Max(ca.Right + 3.2, 4.6), -90);
            // Belt loader works the aft hold; the ULD
            // loader the forward hold. Both used to dock
            // at cargoForward and collide there.
            case GroundVehicleRole.BaggageLoader
                when P("cargoAft", out var cf):
                return (cf.Fwd, Math.Max(cf.Right, 4.5), -90);
            case GroundVehicleRole.UldLoader
                when P("cargoForward", out var cf2):
                return (cf2.Fwd, Math.Max(cf2.Right, 4.5), -90);
            case GroundVehicleRole.GroundPowerUnit
                when P("gpu", out var gp):
                return (gp.Fwd, gp.Right, 0);
            case GroundVehicleRole.Cobus
                when P("bus", out var bu):
                return (bu.Fwd, bu.Right, 0);
            case GroundVehicleRole.FuelTruck
                when P("fuel", out var fu):
                return (fu.Fwd, fu.Right, 0);
            case GroundVehicleRole.CleaningTruck
                when P("doorL2", out var dl2):
                return (dl2.Fwd, dl2.Right - 3.0, 90);
            case GroundVehicleRole.Ambulift
                when P("doorL2", out var dl3):
                return (dl3.Fwd, dl3.Right - 3.0, 90);
            case GroundVehicleRole.LavatoryTruck
                when P("lavatory", out var lv):
                return (lv.Fwd, lv.Right, -90);
            case GroundVehicleRole.PotableWaterTruck
                when P("water", out var wa):
                return (wa.Fwd, wa.Right, -90);
            case GroundVehicleRole.ChocksCones
                when P("pushback", out var pb):
                return (pb.Fwd, -3.5, 0);
        }
        return role switch
        {
            // Front-left door (stairs; jetway is scenery)
            GroundVehicleRole.BoardingStairs =>
                (0.36 * len, -(span * 0.16), 0),
            // Rear-right door
            GroundVehicleRole.Catering =>
                (-0.34 * len, span * 0.16 + 4, -90),
            // Aft hold, right side
            GroundVehicleRole.BaggageLoader =>
                (-0.22 * len, span * 0.18 + 3, -90),
            // Cart train behind the loader
            GroundVehicleRole.BaggageCart =>
                (-0.22 * len - 14, span * 0.18 + 6, 0),
            // 3-4 m right of the nose gear, slightly ahead,
            // cable to the forward fuselage receptacle.
            GroundVehicleRole.GroundPowerUnit =>
                (0.40 * len, 4.0, 0),
            // Chocks/cones crew at the nose gear.
            GroundVehicleRole.ChocksCones =>
                (0.40 * len, -3.5, 0),
            // PCA hose to the forward fuselage, left side.
            GroundVehicleRole.AirConditioningUnit =>
                (0.30 * len, -(span * 0.14 + 4), 90),
            // Air-start hose towards the engines, right side.
            GroundVehicleRole.AirStartUnit =>
                (0.18 * len, span * 0.20 + 4, 0),
            // Cobus waits behind the stairs, left side.
            GroundVehicleRole.Cobus =>
                (0.16 * len, -(span * 0.22 + 11), 0),
            // ULD loader at the aft hold / main-deck door.
            GroundVehicleRole.UldLoader =>
                (-0.18 * len, span * 0.20 + 4, -90),
            // Rear fuselage service panels
            GroundVehicleRole.LavatoryTruck =>
                (-0.42 * len, span * 0.14 + 3, -90),
            GroundVehicleRole.PotableWaterTruck =>
                (-0.38 * len, -(span * 0.14 + 3), 90),
            // Rear-left door for cleaning crew
            GroundVehicleRole.CleaningTruck =>
                (-0.30 * len, -(span * 0.16 + 4), 90),
            // Beside the wing, spraying across it
            GroundVehicleRole.DeicingTruck =>
                (-0.02 * len, span * 0.5 + 12, 0),
            // PRM lift at the rear-left door.
            GroundVehicleRole.Ambulift =>
                (-0.34 * len, -(span * 0.16 + 5), 90),
            // Crew van waits behind the nose, left side.
            GroundVehicleRole.CrewVan =>
                (0.30 * len, -(span * 0.22 + 9), 0),
            // Right wing root
            GroundVehicleRole.FuelTruck =>
                (-0.05 * len, span * 0.25 + 5, 0),
            _ => (0.44 * len, 0, 0)
        };
    }


    private void SpawnVehicles(Turnaround t, double dt)
    {
        // One dispatch per interval (cart/second deice rig ride
        // with their main vehicle). Order is the service list:
        // chocks, GPU, access, then the working phases.
        t.DispatchCooldownSec -= dt;
        if (t.DispatchCooldownSec > 0) return;
        var m = t.Aircraft;
        var pos = m.GetPosition();
        var hdg = m.GetHeading();
        Vehicle Attach(Service s, GroundVehicleRole role,
            string suffix = "", double mirrorRight = 1)
        {
            var (fwd, right, hOff) = Coupling(role, m.Profile.Type);
            // Test 166 second-unit stations (own offsets):
            // catering fwd-right door, rear stairs aft-left,
            // cobus queued behind the first bus.
            if (s.UnitVariant == 1)
            {
                var len = m.Profile.Type.LengthMeters;
                var span = m.Profile.Type.WingspanMeters;
                bool Q(string key,
                    out ServicePointProfiles.Point pt) =>
                    ServicePointProfiles.TryGet(
                        m.Profile.Type.IcaoType, key, out pt);
                (fwd, right, hOff) = role switch
                {
                    GroundVehicleRole.Catering
                        when Q("doorR1", out var dr1) =>
                        (dr1.Fwd,
                         Math.Max(dr1.Right + 3.2, 4.6), -90),
                    GroundVehicleRole.BoardingStairs
                        when Q("doorL2", out var rs) =>
                        (rs.Fwd, rs.Right, 0),
                    GroundVehicleRole.Catering =>
                        (0.34 * len, span * 0.16 + 4, -90),
                    GroundVehicleRole.BoardingStairs =>
                        (-0.30 * len, -(span * 0.16), 0),
                    GroundVehicleRole.Cobus =>
                        (fwd - 22, right, hOff),
                    _ => (fwd, right, hOff)
                };
                suffix += "-2";
            }
            right *= mirrorRight;
            var candidates = CandidatesFor(m, role);
            if (role == GroundVehicleRole.BoardingStairs &&
                candidates.Length > 0)
            {
                // Stop point = door minus platform geometry of
                // the exact first candidate (same-family
                // liveries share it; a different-family retry
                // is filtered out below so the compensation
                // stays true). Vehicle parallel to fuselage,
                // platform top at the door, body trailing aft
                // beside the fuselage -- never perpendicular
                // under the wing.
                var ctx = ContextFor(m);
                var exitAlt = ctx.ExitAltMeters ?? 3.3;
                var (ext, latOff, verified) =
                    GroundVehicleCatalog.Shared
                        .StairPlatformOffset(candidates[0],
                            exitAlt);
                var doorFwd = fwd;
                var doorRight = right;
                fwd = doorFwd - ext;
                // Platform edge at the fuselage skin: centre
                // ~1.55 m outboard of the door point (work
                // zone half-width), plus model lateral offset.
                right = doorRight - 1.55 - latOff;
                hOff = 0;
                var family = GroundVehicleCatalog.Shared
                    .ModelFor(candidates[0])?.Folder;
                if (family != null)
                    candidates = candidates.Where(c =>
                        GroundVehicleCatalog.Shared.ModelFor(c)
                            ?.Folder == family).ToArray();
                _logger.LogInformation(
                    "🧰 Escalera {Callsign}: '{Title}' puerta " +
                    "({DoorFwd:F1},{DoorRight:F1}) exitAlt=" +
                    "{ExitAlt:F2} m plataforma +{Ext:F2} m " +
                    "({Verified}); frenada origen " +
                    "({Fwd:F1},{Right:F1}) paralelo al fuselaje",
                    m.Callsign, candidates[0], doorFwd,
                    doorRight, exitAlt, ext,
                    verified ? "sim.cfg" : "estimado nativo",
                    fwd, right);
            }
            var target = Offset(pos.Lat, pos.Lon, hdg, fwd, right);
            var v = new Vehicle
            {
                Key = t.Key + "-" + role + suffix,
                Role = role,
                TargetLat = target.Lat, TargetLon = target.Lon,
                TargetHeadingDeg = (hdg + hOff + 360) % 360
            };
            v.Candidates = candidates;
            PlanDrive(v, m);
            _sim.SpawnGroundVehicle(v.Key,
                candidates,
                v.Lat, v.Lon, m.GroundAltitudeFt, v.HeadingDeg);
            v.Spawned = true;
            return v;
        }
        // Ordered: only the active phase gets vehicles. Later
        // phases spawn when their turn comes (SpawnVehicles is
        // called every frame while in the bubble).
        // Test 168: GPU goes first and alone; nothing else is
        // dispatched until its real assembly is docked/deployed.
        // If no candidate creates, the turnaround remains blocked
        // with a diagnostic instead of inventing an invisible GPU.
        var gpuSvc = t.Services.FirstOrDefault(x =>
            x.Role == GroundVehicleRole.GroundPowerUnit);
        var gpuReady = gpuSvc == null || Deployed(gpuSvc) ||
            gpuSvc.Vehicle is { Phase: VehiclePhase.Gone };
        foreach (var s in t.Services)
        {
            if (!gpuReady &&
                s.Role != GroundVehicleRole.GroundPowerUnit)
                continue;
            // One vehicle per coupling point: the load loader
            // waits until the unload loader has physically
            // left the hold, etc.
            if (s.Role is { } r0 && t.Services.Any(x =>
                    x != s && x.Role == r0 &&
                    x.UnitVariant == s.UnitVariant &&
                    x.Vehicle is { Phase: not
                        VehiclePhase.Gone }))
                continue;
            // Persistent equipment respawns after bubble
            // culling even though its connect service is Done;
            // it stays docked until departure preparation.
            if (s.Role is not { } role || s.VehicleSpawned ||
                (s.State == GroundServiceState.Done &&
                    !s.PersistentUntilDeparture) ||
                (s.PersistentUntilDeparture &&
                    t.DeparturePrepStarted &&
                    s.Vehicle == null) ||
                !PhaseActive(t, s))
                continue;
            s.VehicleSpawned = true;
            s.Vehicle = Attach(s, role);
            if (role is GroundVehicleRole.BaggageLoader or
                GroundVehicleRole.UldLoader)
            {
                var cartSvc = new Service
                {
                    Name = "_cart", Detail = "",
                    DurationSec = s.DurationSec,
                    ElapsedSec = s.ElapsedSec
                };
                _cartVehicles[t.Key] =
                    Attach(cartSvc, GroundVehicleRole.BaggageCart);
            }
            if (role == GroundVehicleRole.DeicingTruck)
            {
                // Second rig on the other wing: both wings get
                // the same fluid/treatment symmetrically.
                var other = new Service
                {
                    Name = "_deice2", Detail = "",
                    DurationSec = s.DurationSec,
                    ElapsedSec = s.ElapsedSec
                };
                _extraVehicles[t.Key] =
                    Attach(other, role, "-L", mirrorRight: -1);
            }
            _logger.LogInformation(
                "🧰 Phase {Phase} {Service}: {Role} dispatched " +
                "{Callsign}", s.Phase, s.Name, role, m.Callsign);
            t.DispatchCooldownSec = 3;
            break; // next vehicle after the stagger interval
        }
        // Jetway connects in TickArrivalShutdown, after chocks
        // + GPU + engine shutdown — not on vehicle spawn.
        t.VehiclesSpawned = true;
    }

    private readonly Dictionary<string, Vehicle> _cartVehicles =
        new();
    private readonly Dictionary<string, Vehicle> _extraVehicles =
        new();

    // Passenger access is real only when the bridge has
    // finished docking, or BOTH the stairs are deployed at
    // the door AND the cobus is present (either one alone
    // used to start disembarkation: pax down the stairs to
    // no bus, or a bus waiting at a closed door). The remote
    // branch also covers the jetway-fallback rear stairs,
    // where JetwayConnected is set long before they arrive.
    private bool AccessDocked(Turnaround t)
    {
        if (JetwayDocked(t)) return true;
        var stairs = t.Services.FirstOrDefault(s =>
            s.Role == GroundVehicleRole.BoardingStairs);
        if (stairs == null || !Deployed(stairs)) return false;
        var cobus = t.Services.FirstOrDefault(s =>
            s.Role == GroundVehicleRole.Cobus);
        return cobus == null || Deployed(cobus);
    }

    private void Tick(Turnaround t, double dt)
    {
        var m = t.Aircraft;
        if (t.JetwayConnectElapsedSec >= 0 &&
            (t.JetwayConnected || t.JetwayRequested) &&
                t.JetwayToggled)
            t.JetwayConnectElapsedSec += dt;
        if (t.JetwayRequested && !t.JetwayConnected &&
            !t.JetwayFallbackStairs &&
            t.JetwayConnectElapsedSec >=
                GroundLogic.JetwayTimeoutSec(
                    t.JetwayHelperPending))
            AddJetwayFallbackStairs(t,
                $"{GroundLogic.JetwayTimeoutSec(t.JetwayHelperPending):F0} s sin acople verificado");
        foreach (var s in t.Services)
        {
            if (s.Vehicle is { } v)
                TickVehicle(t, s, v, dt);
            else if (!s.Completed && PhaseActive(t, s) &&
                     (s.Jetway ? t.JetwayConnected ||
                         t.JetwayRequested
                      : s.PeopleTarget > 0 ? AccessDocked(t)
                      : true))
            {
                // Passenger flow only runs while access is
                // physically docked (bridge finished, or
                // stairs deployed + cobus present). Checks run
                // in their phase. No percentage: elapsed only
                // paces the invisible flow; visible passengers
                // finish by walking (TickPeople).
                // Test 171: people services are NOT capped at
                // DurationSec. Capping froze the invisible
                // 1.2 s/pax count below PeopleTarget whenever
                // duration*jitter < 1.2 s/pax (158 pax: 147/158
                // forever). Uncapped elapsed only paces counting;
                // WorkDone still needs PeopleDone >= target, so
                // nothing completes without people counted.
                s.ElapsedSec = s.PeopleTarget > 0
                    ? s.ElapsedSec + dt
                    : Math.Min(s.DurationSec,
                        s.ElapsedSec + dt);
                if (s.WorkDone && !s.Jetway &&
                    s.PeopleTarget == 0)
                    s.Completed = true;
            }
        }
        // Vehicle services complete only once main vehicle
        // (and cart / second deice rig) are Gone.
        foreach (var s in t.Services)
        {
            if (s.Completed || !s.WorkDone ||
                s.Vehicle is not { Phase: VehiclePhase.Gone })
                continue;
            if (s.Role is GroundVehicleRole.BaggageLoader or
                    GroundVehicleRole.UldLoader &&
                _cartVehicles.TryGetValue(t.Key, out var cv) &&
                cv.Phase != VehiclePhase.Gone)
                continue;
            if (s.Role == GroundVehicleRole.DeicingTruck &&
                _extraVehicles.TryGetValue(t.Key, out var ev) &&
                ev.Phase != VehiclePhase.Gone)
                continue;
            s.Completed = true;
            _logger.LogInformation(
                "🧰 {Service} DONE {Callsign} (vehicle gone)",
                s.Name, t.Aircraft.Callsign);
        }
        if (_cartVehicles.TryGetValue(t.Key, out var cart))
        {
            var bag = t.Services.FirstOrDefault(s =>
                s.Role is GroundVehicleRole.BaggageLoader or
                    GroundVehicleRole.UldLoader &&
                !s.Completed);
            TickVehicle(t, bag, cart, dt, countElapsed: false);
        }
        if (_extraVehicles.TryGetValue(t.Key, out var deice2))
        {
            var svc = t.Services.FirstOrDefault(s =>
                s.Role == GroundVehicleRole.DeicingTruck);
            TickVehicle(t, svc, deice2, dt, countElapsed: false);
        }
        TickPeople(t, dt);
        TickAccessRelease(t);
        // Doors open while passengers/catering work, close after.
        // Doors open when passengers can actually move (access
        // docked and their clock running) or the catering
        // truck is deployed at the door — not merely when the
        // phase becomes active, which opened them onto a
        // still-swinging jetway / absent stairs.
        var working = t.Services.Any(s =>
            !s.Completed &&
            ((s.Name is "Desembarque" or "Embarque" &&
              s.ElapsedSec > 0 && AccessDocked(t)) ||
             (s.Name == "Catering" && Deployed(s))));
        if (working && !t.DoorsToggled && m.ObjectId is { } oid)
        {
            t.DoorsToggled = true;
            _sim.ToggleAircraftExit(oid, 0);
            _sim.ToggleAircraftExit(oid, 2);
            _logger.LogInformation(
                "🧰 Doors open {Callsign}", m.Callsign);
        }
        if (!working && t.DoorsToggled &&
            t.Services.Where(s => !s.PersistentUntilDeparture)
                .All(s => s.Completed) &&
            m.ObjectId is { } oid2)
        {
            t.DoorsToggled = false;
            _sim.ToggleAircraftExit(oid2, 0);
            _sim.ToggleAircraftExit(oid2, 2);
            _logger.LogInformation(
                "🧰 Turnaround complete {Callsign}: doors closed",
                m.Callsign);
        }
    }

    /// Step 13: once load+boarding work is done, access is
    /// released (jetway/stairs/cobus/ambulift withdraw, doors
    /// close) BEFORE deicing/tug/APU/pushback. Their services
    /// are Done only when the vehicles are physically gone.
    private void TickAccessRelease(Turnaround t)
    {
        if (t.AccessReleased || t.DeparturePrepStarted) return;
        var ready = t.Services
            .Where(x => x.Phase <= 10 &&
                !x.PersistentUntilDeparture)
            .All(x => x.Completed);
        if (!ready) return;
        t.AccessReleased = true;
        var m = t.Aircraft;
        if (t.DoorsToggled && m.ObjectId is { } oid)
        {
            t.DoorsToggled = false;
            _sim.ToggleAircraftExit(oid, 0);
            _sim.ToggleAircraftExit(oid, 2);
        }
        if ((t.JetwayConnected || t.JetwayRequested) &&
                t.JetwayToggled &&
            m.ObjectId is { } joid)
        {
            t.JetwayConnected = false;
            t.JetwayRequested = false;
            t.JetwayToggled = false;
            foreach (var js in t.Services.Where(x => x.Jetway))
                js.Completed = true;
            // Test 199: retract the helper HERE. This step
            // cleared the flags without undocking, so
            // TickDeparturePrep's identical block never fired
            // and the bridge stayed docked through pushback.
            _sim.UndockJetwayHelper(t.Key);
            t.JetwayHelperPending = false;
            _sim.ToggleJetway(joid);
        }
        foreach (var s in t.Services.Where(IsAccess))
            if (s.Vehicle is { Phase: VehiclePhase.Working } v)
                v.Phase = VehiclePhase.Withdrawing;
        _logger.LogInformation(
            "🧰 Access released {Callsign}: jetway/stairs/" +
            "cobus out, doors closed (step 13)", m.Callsign);
    }

    /// Walking people (Test 158). Visible only inside 600 m;
    /// with a jetway the flow is inside the bridge, so the
    /// count paces invisibly and still finishes by people,
    /// not by a percentage.
    private void TickPeople(Turnaround t, double dt)
    {
        var m = t.Aircraft;
        var pos = m.GetPosition();
        var hdg = m.GetHeading();
        var type = m.Profile.Type;
        var groundFt = m.GroundAltitudeFt;
        var doorFt = groundFt +
            Math.Clamp(8 + type.LengthMeters * 0.12, 11, 14);
        if (!_people.TryGetValue(t.Key, out var folks))
            _people[t.Key] = folks = new List<Person>();
        var visible = t.UserDistanceM <= 600;
        var stairs = t.Services.FirstOrDefault(x =>
            x.Role == GroundVehicleRole.BoardingStairs);
        var cobus = t.Services.FirstOrDefault(x =>
            x.Role == GroundVehicleRole.Cobus);
        var visibleFlow = visible && !JetwayDocked(t) &&
            stairs != null && Deployed(stairs);

        Person SpawnPerson(GroundVehicleRole role, string tag,
            Service? svc,
            List<(double, double, double)> route)
        {
            var person = new Person
            {
                Key = t.Key + "-" + tag + "-" +
                    (++t.PeopleSerial),
                Role = role, Tag = tag, Service = svc,
                Lat = route[0].Item1, Lon = route[0].Item2,
                AltFt = route[0].Item3,
                Waypoints = route.Skip(1).ToList(),
                Spawned = true
            };
            _sim.SpawnGroundVehicle(person.Key,
                CandidatesFor(m, role),
                person.Lat, person.Lon, person.AltFt, hdg);
            folks.Add(person);
            return person;
        }
        (double, double, double) Pt(double fwd, double right,
            double alt) =>
            (Offset(pos.Lat, pos.Lon, hdg, fwd, right).Lat,
             Offset(pos.Lat, pos.Lon, hdg, fwd, right).Lon, alt);

        // Passenger pool on the stairs (remote stand).
        foreach (var svc in t.Services.Where(x =>
                     x.PeopleTarget > 0 && !x.Completed &&
                     x.Name is "Desembarque" or "Embarque"))
        {
            if (!PhaseActive(t, svc) || !AccessDocked(t))
                continue;
            if (!visibleFlow)
            {
                // Jetway / far away: count paces at one person
                // per 1.2 s of docked access, no objects.
                svc.PeopleDone = Math.Max(svc.PeopleDone,
                    Math.Min(svc.PeopleTarget,
                        (int)(svc.ElapsedSec / 1.2)));
            }
            else
            {
                t.PeopleSpawnCooldownSec -= dt;
                var inPool = folks.Count(x =>
                    x.Service == svc);
                var accounted = svc.PeopleDone + inPool;
                if (t.PeopleSpawnCooldownSec <= 0 &&
                    inPool < 10 &&
                    accounted < svc.PeopleTarget)
                {
                    t.PeopleSpawnCooldownSec = 1.2;
                    // Real door/bus stations per type (159).
                    var (doorFwd, doorRight, _) = Coupling(
                        GroundVehicleRole.BoardingStairs, type);
                    var (busFwd, busRight, _) = Coupling(
                        GroundVehicleRole.Cobus, type);
                    var route = svc.Name == "Embarque"
                        ? new List<(double, double, double)>
                          {
                            Pt(busFwd, busRight, groundFt),
                            Pt(doorFwd - 9, doorRight - 1.55,
                                groundFt),
                            Pt(doorFwd, doorRight, doorFt),
                            Pt(doorFwd, doorRight + 2, doorFt)
                          }
                        : new List<(double, double, double)>
                          {
                            Pt(doorFwd, doorRight + 2, doorFt),
                            Pt(doorFwd, doorRight, doorFt),
                            Pt(doorFwd - 9, doorRight - 1.55,
                                groundFt),
                            Pt(busFwd, busRight, groundFt)
                          };
                    SpawnPerson(GroundVehicleRole.Passenger,
                        svc.Name == "Embarque"
                            ? "pax-in" : "pax-out", svc, route);
                }
            }
            if (svc.WorkDone &&
                !folks.Any(x => x.Service == svc))
            {
                svc.Completed = true;
                _logger.LogInformation(
                    "🧰 {Service} DONE {Callsign} " +
                    "({Count} personas)", svc.Name, m.Callsign,
                    svc.PeopleTarget);
            }
        }

        // Ramp agents: once the GPU is docked, two operarios
        // walk gear -> wingtips -> back (chocks/cones crew).
        var gpu = t.Services.FirstOrDefault(x =>
            x.Role == GroundVehicleRole.GroundPowerUnit);
        if (visible && !t.AgentsSpawned && gpu != null &&
            Deployed(gpu))
        {
            t.AgentsSpawned = true;
            for (var i = 0; i < 2; i++)
            {
                var side = i == 0 ? -1 : 1;
                SpawnPerson(GroundVehicleRole.RampAgent,
                    "agent", null,
                    new List<(double, double, double)>
                    {
                        Pt(0.40 * type.LengthMeters, 4, groundFt),
                        Pt(0.40 * type.LengthMeters,
                            side * 2, groundFt),
                        Pt(-0.05 * type.LengthMeters,
                            side * (type.WingspanMeters / 2 + 2),
                            groundFt),
                        Pt(0.40 * type.LengthMeters, 4, groundFt)
                    });
            }
            _logger.LogInformation(
                "🧍 Ramp agents walking {Callsign}", m.Callsign);
        }

        // Walkaround: cierre finishes when the agent has
        // walked around the aircraft and is back at the nose.
        var cierre = t.Services.FirstOrDefault(x =>
            x.Name == "Cierre y checks");
        if (visible && cierre is { Completed: false } &&
            PhaseActive(t, cierre) && !t.WalkaroundSpawned)
        {
            t.WalkaroundSpawned = true;
            cierre.PeopleTarget = 1;
            cierre.PeopleDone = 0;
            var len = type.LengthMeters;
            var span = type.WingspanMeters;
            SpawnPerson(GroundVehicleRole.RampAgent,
                "walkaround", cierre,
                new List<(double, double, double)>
                {
                    Pt(0.48 * len, 3, groundFt),
                    Pt(0.48 * len, -3, groundFt),
                    Pt(0, -(span / 2 + 3), groundFt),
                    Pt(-0.48 * len, -3, groundFt),
                    Pt(-0.48 * len, 3, groundFt),
                    Pt(0, span / 2 + 3, groundFt),
                    Pt(0.48 * len, 3, groundFt)
                });
        }

        // Move everybody waypoint to waypoint.
        foreach (var person in folks.ToList())
        {
            if (person.Index >= person.Waypoints.Count)
            {
                if (person.Service != null)
                    person.Service.PeopleDone++;
                if (person.Spawned)
                    _sim.RemoveGroundVehicle(person.Key);
                folks.Remove(person);
                continue;
            }
            var wp = person.Waypoints[person.Index];
            var dist = DistanceM(person.Lat, person.Lon,
                wp.Lat, wp.Lon);
            var climbing = Math.Abs(wp.AltFt - person.AltFt) > 1;
            var want = climbing ? 0.8 : 1.4;
            person.SpeedMps = dist < 0.4 ? 0 : want;
            if (dist < 0.4 &&
                Math.Abs(wp.AltFt - person.AltFt) < 1.5)
            {
                person.Index++;
                continue;
            }
            var bearing = Bearing((person.Lat, person.Lon),
                (wp.Lat, wp.Lon));
            person.HeadingDeg = bearing;
            var step = Math.Min(dist, want * dt);
            var h = bearing * Math.PI / 180;
            person.Lat += step * Math.Cos(h) / 111320.0;
            person.Lon += step * Math.Sin(h) /
                (111320.0 *
                 Math.Cos(person.Lat * Math.PI / 180));
            person.AltFt += Math.Clamp(wp.AltFt - person.AltFt,
                -1.4 * dt, 1.4 * dt);
            if (person.Spawned)
                _sim.UpdateGroundVehicle(person.Key,
                    person.Lat, person.Lon, person.HeadingDeg,
                    person.SpeedMps, 0, 0, 0, 0,
                    altitudeFt: person.AltFt);
        }
    }

    private void TickVehicle(Turnaround t, Service? s, Vehicle v,
        double dt, bool countElapsed = true)
    {
        v.AgeSec += dt;
        if (v.Spawned && _sim.GroundVehicleAssemblyFailed(v.Key))
        {
            // Test 171: one re-dispatch, then blocked for real.
            // A failed root exhausted its candidates and a
            // failed companion (trailer/driver/belt) has a
            // single title, so either way the whole assembly
            // is removed and re-created once from staging with
            // a fresh candidate list. Only while DrivingIn:
            // the vehicle is held at staging until the assembly
            // exists (VisualSettled), so nothing visible pops.
            // Service completion rules are untouched: if the
            // retry also fails, the service stays blocked with
            // the diagnostic below, never invisibly done.
            if (v.AssemblyRetries < 1 &&
                v.Phase == VehiclePhase.DrivingIn)
            {
                v.AssemblyRetries++;
                _logger.LogWarning(
                    "🧰 SERVICE RETRY {Service} role={Role}: " +
                    "assembly create failed, re-dispatching " +
                    "once from staging; diagnostic: {Diagnostic}",
                    s?.Name ?? v.Role.ToString(), v.Role,
                    _sim.GroundVehicleDiagnostic(v.Key));
                _sim.RemoveGroundVehicle(v.Key);
                _sim.SpawnGroundVehicle(v.Key,
                    v.Candidates ??
                    CandidatesFor(t.Aircraft, v.Role),
                    v.Lat, v.Lon,
                    t.Aircraft.GroundAltitudeFt, v.HeadingDeg);
                v.Anim01 = 0;
                v.SpeedMps = 0;
                v.GateWaitSec = 0;
                v.GateTimeoutLogged = false;
                v.SpawnDiagnosticLogged = false;
                v.SpawnFailureLogged = false;
                return;
            }
            if (!v.SpawnFailureLogged)
            {
                v.SpawnFailureLogged = true;
                _logger.LogError(
                    "🧰 SERVICE BLOCKED {Service} role={Role}: " +
                    "assembly create failed after {Retries} " +
                    "retry; candidates/title/objectId: {Diagnostic}. " +
                    "No invisible completion or forced drive-off.",
                    s?.Name ?? v.Role.ToString(), v.Role,
                    v.AssemblyRetries,
                    _sim.GroundVehicleDiagnostic(v.Key));
            }
            v.SpeedMps = 0;
            return;
        }
        if (!VisualSettled(v))
        {
            // Root and every companion (trailer, driver, belt-loader)
            // must exist before the assembly may enter the stand.
            v.SpeedMps = 0;
            _sim.UpdateGroundVehicle(v.Key, v.Lat, v.Lon,
                v.HeadingDeg, 0, 0, 0, 0, 0);
            return;
        }
        if (!v.SpawnDiagnosticLogged)
        {
            v.SpawnDiagnosticLogged = true;
            _logger.LogInformation(
                "🧰 SERVICE OBJECT {Service} role={Role}: {Diagnostic}",
                s?.Name ?? v.Role.ToString(), v.Role,
                _sim.GroundVehicleDiagnostic(v.Key));
        }
        var done = s == null || s.WorkDone;
        // Persistent stand equipment stays docked for the
        // whole scale. In departure prep everything except
        // the GPU disconnects first; GPU only when released.
        // The ASU (no service) is released manually after
        // engine start, never by docking alone.
        var holdDocked =
            v.Role == GroundVehicleRole.AirStartUnit ||
            (s is { PersistentUntilDeparture: true } &&
                ((!t.DeparturePrepStarted &&
                    !(t.AccessReleased && IsAccess(s))) ||
                    (v.Role ==
                        GroundVehicleRole.GroundPowerUnit &&
                        !t.GpuReleaseStarted)));
        if (v.Phase == VehiclePhase.DrivingIn)
        {
            // Movement gate (165 lupa): deploy must be 0
            // and every GSX channel stowed before driving.
            if (v.Anim01 > 0.001 ||
                !_sim.GroundVehicleChannelsStowed(v.Key))
            {
                v.GateWaitSec += dt;
                v.Anim01 = 0;
                v.SpeedMps = 0;
                if (v.GateWaitSec >= 60 && !v.GateTimeoutLogged)
                {
                    v.GateTimeoutLogged = true;
                    _logger.LogWarning(
                        "🧰 {Role} waiting for initial/stowed pose " +
                        "{Callsign}; held at staging, no forced movement",
                        v.Role, t.Aircraft.Callsign);
                }
            }
            else if (FollowDrive(v, v.In!, dt))
            {
                v.Phase = VehiclePhase.Working;
                _logger.LogInformation(
                    "🧰 {Role} docked {Callsign}",
                    v.Role, t.Aircraft.Callsign);
            }
        }
        else if (v.Phase == VehiclePhase.Working)
        {
            v.SpeedMps = 0;
            // Belt man needs ~11 s mantoposition at cfg fps
            // before unload; Anim01 must not declare deployed
            // (or withdrawn) ahead of the visible animation.
            v.Anim01 = Math.Min(1, v.Anim01 + dt /
                (v.Role == GroundVehicleRole.BaggageLoader
                    ? 12 : 6));
            var animationDeployed = v.Anim01 >= 0.999 &&
                _sim.GroundVehicleChannelsDeployed(v.Key);
            if (s != null && countElapsed && animationDeployed)
                s.ElapsedSec = Math.Min(s.DurationSec,
                    s.ElapsedSec + dt);
            done = s == null || s.WorkDone;
            if (done && animationDeployed && !holdDocked)
            {
                v.Phase = VehiclePhase.Withdrawing;
                v.GateWaitSec = 0;
                v.GateTimeoutLogged = false;
                _logger.LogInformation(
                    "🧰 {Role} done {Callsign}, withdrawing",
                    v.Role, t.Aircraft.Callsign);
            }
        }
        else if (v.Phase == VehiclePhase.Withdrawing)
        {
            // Explicit withdraw mode drives every GSX channel back
            // through its cfg stow sequence at cfg fps. Never fade a
            // normalized scalar and never drive out on a timer.
            v.Anim01 = 0;
            var stowed = _sim.GroundVehicleChannelsStowed(v.Key);
            if (!stowed)
            {
                v.GateWaitSec += dt;
                if (v.GateWaitSec >= 60 && !v.GateTimeoutLogged)
                {
                    v.GateTimeoutLogged = true;
                    _logger.LogWarning(
                        "🧰 {Role} still stowing {Callsign}: " +
                        "vehicle held at stand; no forced drive-off",
                        v.Role, t.Aircraft.Callsign);
                }
                v.SpeedMps = 0;
            }
            if (stowed && FollowDrive(v, v.Out!, dt))
            {
                v.Phase = VehiclePhase.Gone;
                _sim.RemoveGroundVehicle(v.Key);
                v.Spawned = false;
                return;
            }
        }
        if (v.Spawned)
            _sim.UpdateGroundVehicle(v.Key, v.Lat, v.Lon,
                v.HeadingDeg, v.SpeedMps,
                v.Role == GroundVehicleRole.Catering
                    ? v.Anim01 : 0,
                v.Role is GroundVehicleRole.BaggageLoader or
                    GroundVehicleRole.UldLoader
                    ? v.Anim01 : 0,
                v.Role == GroundVehicleRole.BoardingStairs
                    ? v.Anim01 : 0,
                v.Role == GroundVehicleRole.FuelTruck
                    ? v.Anim01 : 0,
                // Test 164: every role deploys; withdrawing selects
                // the reverse cfg segment path, not a scalar fade.
                deploy: v.Anim01,
                stow: v.Phase == VehiclePhase.Withdrawing,
                // The load model exposes aggregate bag weight, not a
                // bag manifest. Approximate the wagon's 0..11 slots
                // at 20 kg per bag; never report more than its cfg allows.
                luggageCount: v.Role == GroundVehicleRole.BaggageCart
                    ? Math.Clamp((int)Math.Round(
                        t.Aircraft.Profile.Load.BaggageKg / 20.0), 0, 11)
                    : null);
    }

    /// Drive to a point with vehicle kinematics; true when
    /// arrived and, if given, aligned to the final heading.
    ///
    /// ROOT CAUSES fixed (Jon: vehicles orbiting the dock,
    /// spinning on the spot, never reversing):
    ///  - Heading used to turn at a fixed rate regardless of
    ///    speed, so a stopped vehicle rotated in place to the
    ///    final heading, and at close range the bearing swung
    ///    faster than the turn rate: the vehicle circled the
    ///    0.5 m capture point forever. Now heading rate comes
    ///    from speed and a minimum turning radius (bicycle
    ///    model): no speed, no turn; close in, it creeps.
    ///  - Docking merges onto the dock lane through
    ///    waypoints 40/26/14 m behind the dock, offset to the
    ///    side the vehicle starts on, so it arrives at the
    ///    staging point already aligned with the final
    ///    heading, then runs straight in (reversing straight
    ///    back out on an overshoot instead of looping round).
    ///    A single staging point was not enough: approaching
    ///    it from the side left the vehicle perpendicular to
    ///    the lane, and a real turning radius then orbits the
    ///    dock (verified in an offline kinematics simulation
    ///    of every coupling point, in and out).
    ///  - Leaving a dock whose exit lies behind the vehicle
    ///    reverses straight out first, like the real truck,
    ///    instead of a U-turn through the aircraft.
    private static bool DriveTowards(Vehicle v, double tLat,
        double tLon, double dt, double? finalHeading = null)
    {
        if (dt <= 0) return false;
        var dist = DistanceM(v.Lat, v.Lon, tLat, tLon);
        if (DistanceM(v.DriveTargetLat, v.DriveTargetLon,
                tLat, tLon) > 1.0)
        {
            v.DriveTargetLat = tLat;
            v.DriveTargetLon = tLon;
            v.DriveTravelledM = 0;
            v.DrivePrevDistM = -1;
            v.DriveRetries = 0;
            var err0 = Math.Abs(Wrap(
                Bearing((v.Lat, v.Lon), (tLat, tLon)) -
                v.HeadingDeg));
            v.DriveStage = finalHeading.HasValue ? 0
                : err0 > 100 && dist > 18 && !IsPerson(v.Role)
                    ? 2 : 1;
            if (finalHeading is { } fh0)
            {
                // Which side of the dock lane we start on:
                // merge in from that side, never across it.
                var rightDir = Offset(0, 0, fh0, 0, 1);
                var relLat = v.Lat - tLat;
                var relLon = (v.Lon - tLon) *
                    Math.Cos(tLat * Math.PI / 180);
                v.DriveSide = relLat * rightDir.Lat +
                    relLon * rightDir.Lon >= 0 ? 1 : -1;
            }
        }
        if (v.DriveStage is 0 or 3 or 4 &&
            finalHeading is { } fh)
        {
            var (backM, sideM, captureM) = v.DriveStage switch
            {
                0 => (40.0, 26.0, 2.5),
                3 => (26.0, 10.0, 2.5),
                _ => (14.0, 0.0, 1.5)
            };
            var waypoint = Offset(tLat, tLon, fh, -backM,
                v.DriveSide * sideM);
            if (!DriveForward(v, waypoint.Lat, waypoint.Lon,
                    dt, captureM))
                return false;
            v.DriveStage = v.DriveStage switch
            { 0 => 3, 3 => 4, _ => 1 };
            v.DrivePrevDistM = -1;
            if (v.DriveStage != 1) return false;
        }
        if (v.DriveStage == 2)
        {
            // Reverse straight out of the dock.
            var err = Math.Abs(Wrap(
                Bearing((v.Lat, v.Lon), (tLat, tLon)) -
                v.HeadingDeg));
            var backOutM = Math.Clamp(dist * 0.2, 6, 12);
            if (v.DriveTravelledM >= backOutM || err < 70)
            {
                v.DriveStage = 1;
            }
            else
            {
                v.SpeedMps += Math.Clamp(-1.3 - v.SpeedMps,
                    -1.0 * dt, 0.8 * dt);
                MoveVehicle(v, dt);
                return false;
            }
        }
        if (finalHeading is { } final)
            return DriveFinalLeg(v, tLat, tLon, dt, final);
        // Direct leg: a target close behind is reversed to,
        // not orbited.
        var bearingErr = Wrap(
            Bearing((v.Lat, v.Lon), (tLat, tLon)) -
            v.HeadingDeg);
        if (Math.Abs(bearingErr) > 115 && dist < 12 &&
            !IsPerson(v.Role))
            return DriveReverseTo(v, tLat, tLon, dt);
        return DriveForward(v, tLat, tLon, dt, captureM: 0.8);
    }

    private static bool IsPerson(GroundVehicleRole role) =>
        role is GroundVehicleRole.Marshaller or
            GroundVehicleRole.Wingwalker or
            GroundVehicleRole.Passenger or
            GroundVehicleRole.RampAgent or
            GroundVehicleRole.ChocksCones;

    private static (double MaxMps, double MinRadiusM) DriveLimits(
        GroundVehicleRole role) => role switch
    {
        GroundVehicleRole.Marshaller or
        GroundVehicleRole.Wingwalker => (1.7, 0.8),
        GroundVehicleRole.ChocksCones => (2.2, 1.5),
        GroundVehicleRole.FollowMe => (6.0, 6.0),
        GroundVehicleRole.GroundPowerUnit or
        GroundVehicleRole.AirStartUnit or
        GroundVehicleRole.AirConditioningUnit => (3.5, 3.5),
        GroundVehicleRole.BaggageCart => (3.0, 7.0),
        GroundVehicleRole.Cobus => (4.5, 9.0),
        GroundVehicleRole.Passenger or
        GroundVehicleRole.RampAgent => (1.6, 0.7),
        GroundVehicleRole.CrewVan => (4.5, 7.0),
        GroundVehicleRole.Ambulift => (3.5, 4.5),
        _ => (4.5, 9.0)
    };

    private static void MoveVehicle(Vehicle v, double dt)
    {
        var h = v.HeadingDeg * Math.PI / 180;
        v.Lat += v.SpeedMps * dt * Math.Cos(h) / 111320.0;
        v.Lon += v.SpeedMps * dt * Math.Sin(h) /
            (111320.0 * Math.Cos(v.Lat * Math.PI / 180));
        v.DriveTravelledM += Math.Abs(v.SpeedMps) * dt;
    }

    /// Forward arc to a point: pure-pursuit curvature clamped
    /// by the minimum turning radius, speed by braking
    /// distance and alignment, creeping close in so the
    /// capture point is reached instead of circled.
    private static bool DriveForward(Vehicle v, double tLat,
        double tLon, double dt, double captureM)
    {
        var dist = DistanceM(v.Lat, v.Lon, tLat, tLon);
        if (dist <= captureM ||
            (v.DrivePrevDistM >= 0 &&
             v.DrivePrevDistM <= captureM * 1.6 &&
             dist > v.DrivePrevDistM + 0.03 &&
             v.SpeedMps > 0))
        {
            // Captured, or just passed through the capture
            // disc: settle exactly on the point.
            v.Lat = tLat; v.Lon = tLon; v.SpeedMps = 0;
            v.DrivePrevDistM = -1;
            return true;
        }
        v.DrivePrevDistM = dist;
        var (maxMps, minRadius) = DriveLimits(v.Role);
        var err = Wrap(Bearing((v.Lat, v.Lon), (tLat, tLon)) -
            v.HeadingDeg);
        // Test 159 smoother turns (Jon: giros muy forzados):
        // speed falls with heading error, acceleration is
        // gentle and the arc radius is the vehicle's real
        // one, so corners are taken wide and slow instead of
        // snapping round at full lock.
        var want = Math.Min(maxMps,
            Math.Sqrt(2 * 0.55 * Math.Max(0, dist - captureM)));
        want = Math.Min(want, 0.25 + dist * 0.4);
        want *= Math.Clamp(1 - Math.Abs(err) / 150.0, 0.3, 1);
        if (Math.Abs(err) > 50) want = Math.Min(want, 1.0);
        if (Math.Abs(err) > 100) want = Math.Min(want, 0.7);
        v.SpeedMps += Math.Clamp(want - v.SpeedMps,
            -0.9 * dt, 0.55 * dt);
        // Target abeam/behind: full-lock arc (pure pursuit
        // curvature vanishes at 180 deg and would drive away).
        var curvature = Math.Abs(err) > 70
            ? Math.Sign(err) / minRadius
            : Math.Clamp(
                2 * Math.Sin(err * Math.PI / 180) /
                    Math.Clamp(dist, minRadius * 1.5, 14),
                -1 / minRadius, 1 / minRadius);
        var rateDeg = v.SpeedMps * curvature * 180 / Math.PI;
        v.HeadingDeg = (v.HeadingDeg + Math.Clamp(rateDeg,
            -18 * dt, 18 * dt) + 360) % 360;
        MoveVehicle(v, dt);
        return false;
    }

    /// Straight final leg from the staging point onto the
    /// dock, heading converging to the final heading; an
    /// overshoot is corrected by reversing straight back.
    private static bool DriveFinalLeg(Vehicle v, double tLat,
        double tLon, double dt, double finalHeading)
    {
        var dist = DistanceM(v.Lat, v.Lon, tLat, tLon);
        var headingErr = Wrap(finalHeading - v.HeadingDeg);
        if (dist <= 0.7)
        {
            if (Math.Abs(headingErr) <= 12 ||
                v.DriveRetries >= 2)
            {
                v.Lat = tLat; v.Lon = tLon;
                v.HeadingDeg = (finalHeading + 360) % 360;
                v.SpeedMps = 0;
                return true;
            }
            // On the point but badly aligned: back out to
            // staging and re-approach instead of spinning.
            v.DriveRetries++;
            v.DriveStage = 4;
            v.DrivePrevDistM = -1;
            return false;
        }
        // Target in the final-heading frame.
        var north = (tLat - v.Lat) * 111320.0;
        var east = (tLon - v.Lon) * 111320.0 *
            Math.Cos(v.Lat * Math.PI / 180);
        var fh = finalHeading * Math.PI / 180;
        var fwd = east * Math.Sin(fh) + north * Math.Cos(fh);
        var right = east * Math.Cos(fh) - north * Math.Sin(fh);
        double want, desiredHeading;
        if (fwd < -0.6)
        {
            // Overshot the dock: reverse straight back onto
            // it, steering the rear towards the point.
            want = -Math.Min(1.0, 0.3 + Math.Abs(fwd) * 0.3);
            desiredHeading = finalHeading - Math.Clamp(
                Math.Atan2(right, Math.Max(-fwd, 4)) *
                    180 / Math.PI, -20, 20);
        }
        else
        {
            want = Math.Min(2.2, 0.25 + dist * 0.35);
            desiredHeading = finalHeading + Math.Clamp(
                Math.Atan2(right, Math.Max(fwd, 4)) *
                    180 / Math.PI, -20, 20);
        }
        v.SpeedMps += Math.Clamp(want - v.SpeedMps,
            -1.2 * dt, 0.8 * dt);
        var (_, minRadius) = DriveLimits(v.Role);
        var maxRate = Math.Abs(v.SpeedMps) / minRadius *
            180 / Math.PI;
        var turn = Wrap(desiredHeading - v.HeadingDeg);
        v.HeadingDeg = (v.HeadingDeg + Math.Clamp(turn,
            -Math.Max(maxRate, 2) * dt,
            Math.Max(maxRate, 2) * dt) + 360) % 360;
        MoveVehicle(v, dt);
        return false;
    }

    /// Reverse to a point close behind, steering the rear
    /// towards it (heading turns opposite to forward).
    private static bool DriveReverseTo(Vehicle v, double tLat,
        double tLon, double dt)
    {
        var dist = DistanceM(v.Lat, v.Lon, tLat, tLon);
        if (dist <= 0.8)
        {
            v.Lat = tLat; v.Lon = tLon; v.SpeedMps = 0;
            return true;
        }
        var rearErr = Wrap(
            Bearing((v.Lat, v.Lon), (tLat, tLon)) -
            (v.HeadingDeg + 180));
        var want = -Math.Min(1.4, 0.3 + dist * 0.35);
        v.SpeedMps += Math.Clamp(want - v.SpeedMps,
            -1.0 * dt, 0.8 * dt);
        var (_, minRadius) = DriveLimits(v.Role);
        var maxRate = Math.Abs(v.SpeedMps) / minRadius *
            180 / Math.PI;
        v.HeadingDeg = (v.HeadingDeg - Math.Clamp(rearErr,
            -maxRate * dt, maxRate * dt) + 360) % 360;
        MoveVehicle(v, dt);
        return false;
    }

    private void WithdrawAll(Turnaround t, bool immediate,
        bool cullOnly = false)
    {
        // People despawn with the vehicles (bubble cull keeps
        // the passenger counts; the pool resumes on return).
        if (_people.TryGetValue(t.Key, out var folks))
        {
            foreach (var person in folks)
                if (person.Spawned)
                    _sim.RemoveGroundVehicle(person.Key);
            _people.Remove(t.Key);
        }
        foreach (var s in t.Services)
            if (s.Vehicle is { Spawned: true } v)
            {
                _sim.RemoveGroundVehicle(v.Key);
                v.Spawned = false;
                v.Phase = VehiclePhase.Gone;
            }
        if (_cartVehicles.TryGetValue(t.Key, out var cart))
        {
            if (cart.Spawned) _sim.RemoveGroundVehicle(cart.Key);
            _cartVehicles.Remove(t.Key);
        }
        if (_extraVehicles.TryGetValue(t.Key, out var extra))
        {
            if (extra.Spawned) _sim.RemoveGroundVehicle(extra.Key);
            _extraVehicles.Remove(t.Key);
        }
        if (t.AsuVehicle is { Spawned: true } asu)
        {
            _sim.RemoveGroundVehicle(asu.Key);
            asu.Spawned = false;
            asu.Phase = VehiclePhase.Gone;
        }
        if (!cullOnly)
        {
            // Real teardown (state change / delete / reset):
            // disconnect jetway and close doors so nothing is
            // left attached to a departing/deleted aircraft.
            // Bubble culling skips this: logical connections
            // survive, only visuals despawn.
            var m = t.Aircraft;
            // Test 199: helper retracts on real teardown too,
            // unconditionally (no-op when nothing docked, and
            // cancels a pending dock): flags may already be
            // cleared by TickAccessRelease while the bridge
            // is still physically on the aircraft.
            _sim.UndockJetwayHelper(t.Key);
            t.JetwayHelperPending = false;
            if ((t.JetwayConnected || t.JetwayRequested) &&
                t.JetwayToggled &&
                m.ObjectId is { } oid)
            {
                t.JetwayConnected = false;
                t.JetwayRequested = false;
                t.JetwayToggled = false;
                _sim.ToggleJetway(oid);
            }
            if (t.DoorsToggled && m.ObjectId is { } doid)
            {
                t.DoorsToggled = false;
                _sim.ToggleAircraftExit(doid, 0);
                _sim.ToggleAircraftExit(doid, 2);
            }
            m.SetGroundPowerConnected(false);
            t.AsuVehicle = null;
            t.AsuSpawned = false;
        }
        foreach (var s in t.Services)
        {
            // Persistent equipment respawns on bubble re-entry
            // even when its connect service is already Done.
            s.Vehicle = null;
            s.VehicleSpawned = false;
        }
        t.VehiclesSpawned = false;
        if (cullOnly)
            t.DispatchCooldownSec =
                Math.Max(t.DispatchCooldownSec, 1);
    }

    private static (double Lat, double Lon) Offset(
        double lat, double lon, double headingDeg,
        double forwardM, double rightM)
    {
        var h = headingDeg * Math.PI / 180;
        var north = forwardM * Math.Cos(h) - rightM * Math.Sin(h);
        var east = forwardM * Math.Sin(h) + rightM * Math.Cos(h);
        return (lat + north / 111320.0,
            lon + east / (111320.0 *
                Math.Cos(lat * Math.PI / 180)));
    }

    private static double DistanceM(double lat1, double lon1,
        double lat2, double lon2)
    {
        var n = (lat2 - lat1) * 111320.0;
        var e = (lon2 - lon1) * 111320.0 *
            Math.Cos(lat1 * Math.PI / 180);
        return Math.Sqrt(n * n + e * e);
    }

    private static double Bearing((double Lat, double Lon) a,
        (double Lat, double Lon) b)
    {
        var n = (b.Lat - a.Lat) * 111320.0;
        var e = (b.Lon - a.Lon) * 111320.0 *
            Math.Cos(a.Lat * Math.PI / 180);
        return (Math.Atan2(e, n) * 180 / Math.PI + 360) % 360;
    }

    private static double Wrap(double deg) =>
        ((deg + 540) % 360) - 180;
}
