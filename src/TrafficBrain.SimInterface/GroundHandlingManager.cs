using Microsoft.Extensions.Logging;
using TrafficBrain.AirportData;

namespace TrafficBrain.SimInterface;

public enum GroundServiceState { Pending, InProgress, Done }

public sealed record GroundServiceStatus(
    string Name, string Detail, GroundServiceState State,
    double Progress01);

public sealed record TurnaroundStatus(
    string Callsign, double Progress01,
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
public sealed class GroundHandlingManager
{
    private readonly ILogger _logger;
    private readonly SimConnectClient _sim;
    public const double BubbleMeters = 1500;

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
    }

    private sealed class Service
    {
        public required string Name;
        public required string Detail;
        public double DurationSec;
        public double ElapsedSec;
        public Vehicle? Vehicle;
        public bool Jetway;
        // Test 150 ordered sequence: a service only runs when every
        // lower phase is Done. Same phase = parallel, as in a real
        // turnaround (lavatory/water/unload together, etc.).
        public int Phase;
        public GroundVehicleRole? Role;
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
        // vehicle may withdraw". Progress caps at 99% until
        // the vehicle is gone.
        public bool Completed;
        public bool WorkDone => ElapsedSec >= DurationSec;
        public GroundServiceState State =>
            Completed ? GroundServiceState.Done
            : ElapsedSec > 0 || Vehicle != null
                ? GroundServiceState.InProgress
                : GroundServiceState.Pending;
        public double Progress => Completed ? 1
            : DurationSec <= 0 ? 0.99
            : Math.Min(0.99,
                Math.Clamp(ElapsedSec / DurationSec, 0, 1));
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
        public bool LongServices;
        public bool International;
        public double EstimatedGroundMinutes;
        public bool UldRequired;
        public bool ApuInop;
        public bool ArrivalShutdownDone;
        public bool JetwayConnected;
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
        public DateTime StartedUtc = DateTime.UtcNow;
    }

    private readonly Dictionary<string, Turnaround> _active = new();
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

    public GroundHandlingManager(ILogger logger,
        SimConnectClient sim)
    {
        _logger = logger;
        _sim = sim;
    }

    private static string KeyOf(AircraftManager m) =>
        m.Callsign + "-" + (m.ObjectId?.ToString() ?? "x");

    /// Snapshot for the flight card; null when no turnaround.
    public TurnaroundStatus? StatusFor(AircraftManager m)
    {
        if (!_active.TryGetValue(KeyOf(m), out var t)) return null;
        var services = t.Services.Select(s =>
            new GroundServiceStatus(s.Name, s.Detail, s.State,
                s.Progress)).ToList();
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
                    : GroundServiceState.Pending,
            t.EnginesStarted || t.ApuReady ? 1
                : t.DeparturePrepStarted ? 0.5 : 0));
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
                    : GroundServiceState.Pending,
            t.PushbackStarted ? 1
                : t.GpuReleaseStarted ? 0.5 : 0));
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
                    : GroundServiceState.Pending,
            state == AircraftManager.AircraftState.Pushback
                ? 0.5 : t.PushbackStarted ? 1 : 0));
        if (_guidance.TryGetValue(KeyOf(m), out var g))
        {
            if (g.Marshaller != null)
                services.Add(new GroundServiceStatus("Marshaller",
                    state ==
                        AircraftManager.AircraftState
                            .MarshallerGuidance
                        ? "guía exclusiva últimos 45 m"
                        : "esperando en el stand",
                    GroundServiceState.InProgress, 0.5));
            if (g.FollowMe != null)
                services.Add(new GroundServiceStatus("Follow-me",
                    "guía 50 m por delante",
                    GroundServiceState.InProgress, 0.5));
            if (g.WingLeft != null || g.WingRight != null)
                services.Add(new GroundServiceStatus("Wingwalkers",
                    g.WingHold ? "STOP obstáculo punta de ala"
                        : "vigilando puntas de ala",
                    GroundServiceState.InProgress, 0.5));
        }
        return new TurnaroundStatus(m.Callsign,
            services.Average(s => s.Progress01), services,
            t.VehiclesSpawned);
    }

    /// Test 150 FULL TURNAROUND button: ordered GSX/native
    /// sequence at the gate ending in pushback. Test 153 rules:
    /// deicing at <=3 C or snow (holdover, immediately before
    /// pushback), ACU/PCA at >=28 C, ULD loader for span >=45 m
    /// or cargo, ASU on a 5% APU-inop roll. Null temperature =
    /// sim environment not received yet: no weather service is
    /// invented; EnsureWeatherServices adds it when env arrives.
    public bool StartFullTurnaround(AircraftManager m, bool jetway,
        double? outsideTempC, int precipState)
    {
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
            (outsideTempC.Value <= 3 || snow);
        var acu = outsideTempC is >= 28;
        var t = BuildTurnaround(key, m, jetway, full: true,
            deicing: deice, acu: acu);
        _active[key] = t;
        _logger.LogInformation(
            "🧰 FULL TURNAROUND {Callsign}: {Count} services in " +
            "order, deicing {Deice}, ACU {Acu}, ULD {Uld}, " +
            "APU {Apu} ({Temp} C, snow={Snow}); GPU last out, " +
            "pushback last", m.Callsign, t.Services.Count,
            deice ? "YES" : "not required",
            acu ? "YES" : "not required",
            t.UldRequired ? "YES" : "belt loader",
            t.ApuInop ? "INOP -> ASU" : "ok",
            outsideTempC?.ToString("F0") ?? "?", snow);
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
        int precipState = 0)
    {
        var dt = _lastSimTime < 0 ? 0.016
            : Math.Clamp(simTime - _lastSimTime, 0, 0.25);
        _lastSimTime = simTime;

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
            if (!_active.TryGetValue(key, out var t))
            {
                var snow = (precipState & 4) != 0;
                t = BuildTurnaround(key, m, hasJetway(m),
                    deicing: outsideTempC.HasValue &&
                        (outsideTempC.Value <= 3 || snow),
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
            EnsureWeatherServices(t, outsideTempC, precipState);
            if (inBubble)
                SpawnVehicles(t); // active + persistent phases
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
        foreach (var t in _active.Values)
            WithdrawAll(t, immediate: true);
        _active.Clear();
        foreach (var g in _guidance.Values)
            RemoveGuidance(g);
        _guidance.Clear();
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
        var airline = m.Callsign.Length >= 3
            ? m.Callsign[..3] : null;
        _sim.SpawnGroundVehicle(key,
            GroundVehicleCatalog.Shared.Candidates(role, airline),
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
                    : lateral > 2 || headingError > 5
                        ? AircraftManager.MarshallerCommand.TurnLeft
                        : lateral < -2 || headingError < -5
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
            var staging = Offset(station.Lat, station.Lon,
                station.Heading, 25, 40);
            (double Lat, double Lon, double Heading,
                int Index) start = holding
                ? (staging.Lat, staging.Lon,
                    Bearing(staging,
                        (station.Lat, station.Lon)),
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
        v.HeadingDeg = (v.HeadingDeg +
            Math.Clamp(err, -35 * dt, 35 * dt) + 360) % 360;
        if (Math.Abs(err) > 60)
            wantMps = Math.Min(wantMps, 1.0);
        v.SpeedMps += Math.Clamp(wantMps - v.SpeedMps,
            -1.2 * dt, 0.9 * dt);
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

    // Next phase starts when previous vehicles have LEFT.
    // Persistent stand equipment (GPU/chocks/stairs/cobus/ACU)
    // is the exception: it stays docked all scale, so the
    // next phase only needs it docked/working, while its
    // checklist entry stays InProgress until departure
    // withdrawal makes it Completed.
    private static bool PhaseActive(Turnaround t, Service s) =>
        t.Services.Where(x => x.Phase < s.Phase).All(x =>
            x.Completed ||
            (x.PersistentUntilDeparture &&
             (x.Vehicle is { Phase: VehiclePhase.Working or
                 VehiclePhase.Withdrawing or VehiclePhase.Gone } ||
              x.Jetway && t.JetwayConnected)));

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
        var uld = type.WingspanMeters >= 45 ||
            type.Role == AircraftRole.CargoAirliner;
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
            ApuInop = Random.Shared.NextDouble() < 0.05
        };
        void Add(int phase, string name, string detail,
            double seconds, GroundVehicleRole? role = null,
            bool isJetway = false, bool persistent = false) =>
            t.Services.Add(new Service
            {
                Phase = phase, Name = name, Detail = detail,
                DurationSec = seconds * size, Role = role,
                Jetway = isJetway,
                PersistentUntilDeparture = persistent
            });
        // Always, every scale: chocks/cones, GPU, jetway or
        // stairs+cobus, baggage/ULD, fuel. GPU/chocks/access/
        // ACU stay docked until departure preparation.
        Add(0, "Calzos y conos", "calzos en tren, conos puntas",
            35, GroundVehicleRole.ChocksCones,
            persistent: true);
        Add(0, "GPU", "ground power, cable al receptáculo",
            40, GroundVehicleRole.GroundPowerUnit,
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
        }
        if (acu)
            Add(0, "ACU / PCA",
                "aire acondicionado en tierra (>=28 C)", 60,
                GroundVehicleRole.AirConditioningUnit,
                persistent: true);
        var loaderRole = uld
            ? GroundVehicleRole.UldLoader
            : GroundVehicleRole.BaggageLoader;
        var loaderName = uld ? "ULD" : "equipaje";
        Add(1, "Desembarque", $"{load.Passengers} pax",
            90 + load.Passengers * 0.55);
        Add(1, $"Descarga {loaderName}",
            $"{load.BaggageKg:F0} kg equipaje · " +
            $"{load.CargoKg:F0} kg carga",
            120 + load.BaggageKg / 16.0, loaderRole);
        // All services, each at its own testing duration.
        if (longServices)
        {
            Add(1, "Lavatory", "vaciado aguas residuales", 150,
                GroundVehicleRole.LavatoryTruck);
            Add(1, "Agua potable", "relleno tanque agua", 120,
                GroundVehicleRole.PotableWaterTruck);
            Add(2, "Limpieza cabina",
                "cleaning tras desembarque",
                150 + load.Passengers * 0.5,
                GroundVehicleRole.CleaningTruck);
            Add(2, "Catering", $"{load.CateringKg:F0} kg",
                120 + load.CateringKg / 4.0,
                GroundVehicleRole.Catering);
        }
        Add(2, "Repostaje", $"{load.FuelKg:F0} kg block fuel",
            150 + load.FuelKg / 45.0,
            GroundVehicleRole.FuelTruck);
        Add(3, $"Carga {loaderName}",
            $"{load.BaggageKg:F0} kg equipaje · " +
            $"{load.CargoKg:F0} kg carga",
            120 + load.BaggageKg / 16.0, loaderRole);
        Add(3, "Embarque", $"{load.Passengers} pax",
            120 + load.Passengers * 0.8);
        Add(4, "Cierre y checks",
            "puertas, loadsheet, walkaround", 90);
        if (deicing)
            Add(5, "Deicing",
                "fluido antihielo, holdover desde aplicación",
                240, GroundVehicleRole.DeicingTruck);
        return t;
    }

    /// Weather can arrive/change after the turnaround was
    /// built: add deicing (<=3 C or snow) / ACU (>=28 C) when
    /// they become required, drop them while still pending if
    /// the weather clears. Never touches a running service.
    private void EnsureWeatherServices(Turnaround t,
        double? outsideTempC, int precipState)
    {
        if (outsideTempC == null || t.DeparturePrepStarted)
            return;
        var snow = (precipState & 4) != 0;
        var deice = outsideTempC.Value <= 3 || snow;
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
                Phase = 5, Name = "Deicing",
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
                s.Role ==
                    GroundVehicleRole.AirConditioningUnit))
        {
            t.AcuRequired = true;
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
        if (!acu)
            t.Services.RemoveAll(s =>
                s.Role ==
                    GroundVehicleRole.AirConditioningUnit &&
                s.State == GroundServiceState.Pending &&
                s.Vehicle == null);
    }

    /// Arrival power sequence: once chocks are on and the GPU
    /// is docked (or logically connected outside the bubble),
    /// engines and lights go off, then the jetway connects.
    /// GPU first, shutdown second — never the other way round.
    private void TickArrivalShutdown(Turnaround t)
    {
        var m = t.Aircraft;
        // Test 154 sequence: marshaller leaves -> engines and
        // lights off -> ground handling (this turnaround,
        // GPU included) begins. Shutdown no longer waits for
        // the GPU on an arrival; FULL from Parked keeps the
        // GPU-first rule below.
        if (!t.ArrivalShutdownDone && !t.Full &&
            m.GetState() ==
                AircraftManager.AircraftState.Complete &&
            m.MarshallerReleased)
        {
            m.ShutdownEnginesAndLightsAtStand();
            t.ArrivalShutdownDone = true;
        }
        bool Ready(GroundVehicleRole role)
        {
            var s = t.Services.FirstOrDefault(x =>
                x.Role == role);
            if (s == null) return true;
            // Docked visual, or elapsed connection time when
            // culled outside the bubble / title invisible.
            return s.Vehicle is { Phase: VehiclePhase.Working } ||
                s.ElapsedSec >= Math.Min(12, s.DurationSec);
        }
        if (!Ready(GroundVehicleRole.ChocksCones) ||
            !Ready(GroundVehicleRole.GroundPowerUnit))
            return;
        m.SetGroundPowerConnected(true);
        if (t.ArrivalShutdownDone && t.JetwayConnected)
            return;
        // Shutdown only on arrival (marshaller -> Complete)
        // or inside FULL TURNAROUND. An aircraft spawned
        // Parked ready to depart keeps engines/lights until
        // the user actually runs the full sequence.
        if (t.Full || m.GetState() ==
                AircraftManager.AircraftState.Complete)
            m.ShutdownEnginesAndLightsAtStand();
        t.ArrivalShutdownDone = true;
        if (t.Jetway && !t.JetwayConnected &&
            m.ObjectId is { } oid)
        {
            // Test 156: verify geometry before toggling. The
            // sim only docks a bridge when the L1 door is where
            // the stand expects it; toggling a misaligned
            // aircraft just swings the bridge at nothing (and
            // a second toggle would retract a good dock).
            // Aligned on stand -> one toggle, guarded forever
            // by JetwayToggled. Misaligned -> rear-left stairs
            // clear of the retracted bridge, no bus at a
            // contact gate.
            var aligned = true;
            var detail = "no stand pose, trusting gate type";
            if (m.ArrivalStandPose is { } pose)
            {
                var pos = m.GetPosition();
                var dist = DistanceM(pos.Lat, pos.Lon,
                    pose.Lat, pose.Lon);
                var hdgErr = Math.Abs(Wrap(
                    m.GetHeading() - pose.HeadingDeg));
                aligned = dist <= 8 && hdgErr <= 10;
                detail = $"{dist:F1} m off stand, " +
                    $"heading error {hdgErr:F0} deg";
            }
            t.JetwayConnected = true;
            if (aligned && !t.JetwayToggled)
            {
                t.JetwayToggled = true;
                _sim.ToggleJetway(oid);
                _logger.LogInformation(
                    "🧰 Jetway connected {Callsign} stand " +
                    "{Stand} ({Detail})",
                    m.Callsign, m.OriginStand, detail);
            }
            else if (!aligned)
            {
                t.JetwayFallbackStairs = true;
                foreach (var js in t.Services.Where(x => x.Jetway))
                    js.Completed = true;
                t.Services.Add(new Service
                {
                    Phase = 0, Name = "Escalera trasera",
                    Detail = "sin pasarela: avión desalineado",
                    DurationSec = 60,
                    Role = GroundVehicleRole.BoardingStairs,
                    PersistentUntilDeparture = true
                });
                _logger.LogWarning(
                    "🧰 No jetway for {Callsign} ({Detail}) " +
                    "-> rear stairs, clear of the bridge",
                    m.Callsign, detail);
            }
        }
        else if (!t.Jetway && !t.JetwayConnected)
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
            if (t.JetwayConnected && t.JetwayToggled &&
                m.ObjectId is { } joid)
            {
                t.JetwayConnected = false;
                t.JetwayToggled = false;
                foreach (var js in t.Services.Where(x => x.Jetway))
                    js.Completed = true;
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
        _logger.LogInformation(
            "🧰 FULL TURNAROUND {Callsign} complete: GPU " +
            "clear, pushback now", m.Callsign);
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
        var home = Offset(target.Lat, target.Lon, hdg, -20, 55);
        var v = new Vehicle
        {
            Key = t.Key + "-AirStartUnit",
            Role = GroundVehicleRole.AirStartUnit,
            Lat = home.Lat, Lon = home.Lon,
            HeadingDeg = Bearing(home, target),
            TargetLat = target.Lat, TargetLon = target.Lon,
            TargetHeadingDeg = (hdg + hOff + 360) % 360,
            HomeLat = home.Lat, HomeLon = home.Lon,
            Spawned = true
        };
        var airline = m.Callsign.Length >= 3
            ? m.Callsign[..3] : null;
        _sim.SpawnGroundVehicle(v.Key,
            GroundVehicleCatalog.Shared.Candidates(
                GroundVehicleRole.AirStartUnit, airline),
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
        return role switch
        {
            // Front-left door (stairs; jetway is scenery)
            GroundVehicleRole.BoardingStairs =>
                (0.36 * len, -(span * 0.16 + 4), 90),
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
                (-0.34 * len, -(span * 0.16 + 4), 90),
            // Beside the wing, spraying across it
            GroundVehicleRole.DeicingTruck =>
                (-0.02 * len, span * 0.5 + 12, 0),
            // Right wing root
            GroundVehicleRole.FuelTruck =>
                (-0.05 * len, span * 0.25 + 5, 0),
            _ => (0.44 * len, 0, 0)
        };
    }

    private void SpawnVehicles(Turnaround t)
    {
        var m = t.Aircraft;
        var pos = m.GetPosition();
        var hdg = m.GetHeading();
        var airline = m.Callsign.Length >= 3
            ? m.Callsign[..3] : null;
        Vehicle Attach(Service s, GroundVehicleRole role,
            string suffix = "", double mirrorRight = 1)
        {
            var (fwd, right, hOff) = Coupling(role, m.Profile.Type);
            right *= mirrorRight;
            var target = Offset(pos.Lat, pos.Lon, hdg, fwd, right);
            var home = Offset(target.Lat, target.Lon, hdg,
                -20, right >= 0 ? 55 : -55);
            var v = new Vehicle
            {
                Key = t.Key + "-" + role + suffix,
                Role = role,
                Lat = home.Lat, Lon = home.Lon,
                HeadingDeg = Bearing(home, target),
                TargetLat = target.Lat, TargetLon = target.Lon,
                TargetHeadingDeg = (hdg + hOff + 360) % 360,
                HomeLat = home.Lat, HomeLon = home.Lon
            };
            _sim.SpawnGroundVehicle(v.Key,
                GroundVehicleCatalog.Shared.Candidates(role,
                    airline),
                v.Lat, v.Lon, m.GroundAltitudeFt, v.HeadingDeg);
            v.Spawned = true;
            return v;
        }
        // Ordered: only the active phase gets vehicles. Later
        // phases spawn when their turn comes (SpawnVehicles is
        // called every frame while in the bubble).
        foreach (var s in t.Services)
        {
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
        }
        // Jetway connects in TickArrivalShutdown, after chocks
        // + GPU + engine shutdown — not on vehicle spawn.
        t.VehiclesSpawned = true;
    }

    private readonly Dictionary<string, Vehicle> _cartVehicles =
        new();
    private readonly Dictionary<string, Vehicle> _extraVehicles =
        new();

    private static bool AccessDocked(Turnaround t) =>
        t.JetwayConnected ||
        t.Services.Any(s => s.Role is
            GroundVehicleRole.BoardingStairs or
            GroundVehicleRole.Cobus &&
            s.Vehicle is { Phase: VehiclePhase.Working });

    private void Tick(Turnaround t, double dt)
    {
        var m = t.Aircraft;
        foreach (var s in t.Services)
        {
            if (s.Vehicle is { } v)
                TickVehicle(t, s, v, dt);
            else if (!s.Completed && PhaseActive(t, s) &&
                     AccessDocked(t))
            {
                // Passenger/checks work only runs while access
                // (jetway or stairs+cobus) is physically docked.
                s.ElapsedSec = Math.Min(s.DurationSec,
                    s.ElapsedSec + dt);
                if (s.WorkDone && !s.Jetway) s.Completed = true;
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
        // Doors open while passengers/catering work, close after.
        var working = t.Services.Any(s =>
            PhaseActive(t, s) && !s.Completed &&
            s.Name is "Desembarque" or "Embarque" or "Catering");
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

    private void TickVehicle(Turnaround t, Service? s, Vehicle v,
        double dt, bool countElapsed = true)
    {
        var done = s == null || s.WorkDone;
        // Persistent stand equipment stays docked for the
        // whole scale. In departure prep everything except
        // the GPU disconnects first; GPU only when released.
        // The ASU (no service) is released manually after
        // engine start, never by docking alone.
        var holdDocked =
            v.Role == GroundVehicleRole.AirStartUnit ||
            (s is { PersistentUntilDeparture: true } &&
                (!t.DeparturePrepStarted ||
                    (v.Role ==
                        GroundVehicleRole.GroundPowerUnit &&
                        !t.GpuReleaseStarted)));
        if (v.Phase == VehiclePhase.DrivingIn)
        {
            if (DriveTowards(v, v.TargetLat, v.TargetLon, dt,
                    finalHeading: v.TargetHeadingDeg))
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
            v.Anim01 = Math.Min(1, v.Anim01 + dt / 6);
            if (s != null && countElapsed)
                s.ElapsedSec = Math.Min(s.DurationSec,
                    s.ElapsedSec + dt);
            if (done && v.Anim01 >= 1 && !holdDocked)
            {
                v.Phase = VehiclePhase.Withdrawing;
                _logger.LogInformation(
                    "🧰 {Role} done {Callsign}, withdrawing",
                    v.Role, t.Aircraft.Callsign);
            }
        }
        else if (v.Phase == VehiclePhase.Withdrawing)
        {
            v.Anim01 = Math.Max(0, v.Anim01 - dt / 4);
            if (v.Anim01 <= 0 &&
                DriveTowards(v, v.HomeLat, v.HomeLon, dt))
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
                    ? v.Anim01 : 0);
    }

    /// Drive with accel/brake limits; true when arrived (<0.5 m)
    /// and, if given, aligned to the final heading.
    private static bool DriveTowards(Vehicle v, double tLat,
        double tLon, double dt, double? finalHeading = null)
    {
        var dist = DistanceM(v.Lat, v.Lon, tLat, tLon);
        if (dist < 0.5)
        {
            v.SpeedMps = 0;
            if (finalHeading == null) return true;
            var turn = Wrap(finalHeading.Value - v.HeadingDeg);
            v.HeadingDeg = (v.HeadingDeg +
                Math.Clamp(turn, -20 * dt, 20 * dt) + 360) % 360;
            return Math.Abs(turn) < 3;
        }
        var bearing = Bearing((v.Lat, v.Lon), (tLat, tLon));
        var err = Wrap(bearing - v.HeadingDeg);
        v.HeadingDeg = (v.HeadingDeg +
            Math.Clamp(err, -25 * dt, 25 * dt) + 360) % 360;
        var want = Math.Min(6.0, Math.Sqrt(2 * 0.8 * dist));
        if (Math.Abs(err) > 60) want = Math.Min(want, 1.0);
        v.SpeedMps += Math.Clamp(want - v.SpeedMps,
            -1.0 * dt, 0.8 * dt);
        var h = v.HeadingDeg * Math.PI / 180;
        v.Lat += v.SpeedMps * dt * Math.Cos(h) / 111320.0;
        v.Lon += v.SpeedMps * dt * Math.Sin(h) /
            (111320.0 * Math.Cos(v.Lat * Math.PI / 180));
        return false;
    }

    private void WithdrawAll(Turnaround t, bool immediate,
        bool cullOnly = false)
    {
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
            if (t.JetwayConnected && t.JetwayToggled &&
                m.ObjectId is { } oid)
            {
                t.JetwayConnected = false;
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
