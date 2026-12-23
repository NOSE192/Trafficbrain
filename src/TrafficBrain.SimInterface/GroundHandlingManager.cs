using Microsoft.Extensions.Logging;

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
        public GroundServiceState State =>
            ElapsedSec <= 0 ? GroundServiceState.Pending
            : ElapsedSec >= DurationSec ? GroundServiceState.Done
            : GroundServiceState.InProgress;
        public double Progress => DurationSec <= 0 ? 1
            : Math.Clamp(ElapsedSec / DurationSec, 0, 1);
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
        public bool PushbackStarted;
        public bool DoorsToggled;
        public bool JetwayToggled;
        public DateTime StartedUtc = DateTime.UtcNow;
    }

    private readonly Dictionary<string, Turnaround> _active = new();
    private double _lastSimTime = -1;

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
        // Pushback readiness is part of the checklist.
        var state = m.GetState();
        services.Add(new GroundServiceStatus("Tractor de pushback",
            state == AircraftManager.AircraftState.Pushback
                ? "empujando"
                : t.PushbackStarted ? "iniciado"
                : t.Services.All(s => s.State ==
                      GroundServiceState.Done)
                    ? "listo" : "en espera (último paso)",
            state == AircraftManager.AircraftState.Pushback
                ? GroundServiceState.InProgress
                : t.Services.All(s => s.State ==
                      GroundServiceState.Done)
                    ? GroundServiceState.Done
                    : GroundServiceState.Pending,
            state == AircraftManager.AircraftState.Pushback
                ? 0.5 : 0));
        return new TurnaroundStatus(m.Callsign,
            services.Average(s => s.Progress01), services,
            t.VehiclesSpawned);
    }

    /// Test 150 FULL TURNAROUND button: ordered GSX/native
    /// sequence at the gate ending in pushback. Deicing is only
    /// called in cold/snow (clean-aircraft concept + holdover):
    /// snow precipitation at <=3 C, or <=0 C frost risk. It runs
    /// immediately before pushback, per Jon's order, so the
    /// holdover clock starts as late as possible at the stand.
    public bool StartFullTurnaround(AircraftManager m, bool jetway,
        double outsideTempC, int precipState)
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
            WithdrawAll(old, immediate: true);
        var snow = (precipState & 4) != 0;
        var deice = (snow && outsideTempC <= 3) ||
                    outsideTempC <= 0;
        var t = BuildTurnaround(key, m, jetway, full: true,
            deicing: deice);
        _active[key] = t;
        _logger.LogInformation(
            "🧰 FULL TURNAROUND {Callsign}: {Count} services in " +
            "order, deicing {Deice} ({Temp:F0} C, snow={Snow}); " +
            "pushback last", m.Callsign, t.Services.Count,
            deice ? "YES" : "not required", outsideTempC, snow);
        return true;
    }

    /// Called every VisualFrame with the live fleet and the user
    /// position (bubble centre). hasJetway resolves the stand.
    public void Update(double simTime,
        IReadOnlyList<AircraftManager> fleet,
        (double Lat, double Lon)? user,
        Func<AircraftManager, bool> hasJetway)
    {
        var dt = _lastSimTime < 0 ? 0.016
            : Math.Clamp(simTime - _lastSimTime, 0, 0.25);
        _lastSimTime = simTime;

        var seen = new HashSet<string>();
        foreach (var m in fleet)
        {
            var key = KeyOf(m);
            seen.Add(key);
            var state = m.GetState();
            var parked = state is
                AircraftManager.AircraftState.Parked or
                AircraftManager.AircraftState.Complete;
            var pos = m.GetPosition();
            var inBubble = user != null && pos.Lat != 0 &&
                DistanceM(pos.Lat, pos.Lon,
                    user.Value.Lat, user.Value.Lon) <= BubbleMeters;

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
                t = BuildTurnaround(key, m, hasJetway(m));
                _active[key] = t;
                _logger.LogInformation(
                    "🧰 Turnaround {Callsign} stand {Stand}: " +
                    "{Count} services, load {Pax} pax " +
                    "{Bag:F0} kg bags {Fuel:F0} kg fuel",
                    m.Callsign, m.OriginStand, t.Services.Count,
                    m.Profile.Load.Passengers,
                    m.Profile.Load.BaggageKg,
                    m.Profile.Load.FuelKg);
            }
            if (inBubble && !t.VehiclesSpawned)
                SpawnVehicles(t);
            else if (inBubble && t.VehiclesSpawned)
                SpawnVehicles(t); // next ordered phase vehicles
            if (!inBubble && t.VehiclesSpawned)
            {
                WithdrawAll(t, immediate: true);
                t.VehiclesSpawned = false;
                _logger.LogInformation(
                    "🧰 Turnaround {Callsign} outside bubble: " +
                    "vehicles despawned, progress kept",
                    m.Callsign);
            }
            if (t.VehiclesSpawned)
                Tick(t, dt);
            else
                // Outside the bubble the clock still runs: the
                // turnaround is real time, only visuals are culled.
                foreach (var s in t.Services)
                    if (PhaseActive(t, s))
                        s.ElapsedSec = Math.Min(s.DurationSec,
                            s.ElapsedSec + dt);
            // FULL TURNAROUND ends in pushback, only once every
            // service is done and its vehicles have withdrawn.
            if (t.Full && !t.PushbackStarted && inBubble &&
                t.Services.All(s => s.State ==
                    GroundServiceState.Done) &&
                t.Services.All(s => s.Vehicle == null ||
                    s.Vehicle.Phase == VehiclePhase.Gone) &&
                (!_cartVehicles.TryGetValue(t.Key, out var cv) ||
                    cv.Phase == VehiclePhase.Gone) &&
                (!_extraVehicles.TryGetValue(t.Key, out var ev) ||
                    ev.Phase == VehiclePhase.Gone))
            {
                t.PushbackStarted = true;
                _logger.LogInformation(
                    "🧰 FULL TURNAROUND {Callsign} complete: " +
                    "pushback now", m.Callsign);
                m.StartTaxiOut();
            }
        }
        // Deleted/reset aircraft: clean every vehicle.
        foreach (var key in _active.Keys
                     .Where(k => !seen.Contains(k)).ToList())
        {
            WithdrawAll(_active[key], immediate: true);
            _active.Remove(key);
        }
    }

    public void ClearAll()
    {
        foreach (var t in _active.Values)
            WithdrawAll(t, immediate: true);
        _active.Clear();
    }

    private static bool PhaseActive(Turnaround t, Service s) =>
        t.Services.Where(x => x.Phase < s.Phase)
            .All(x => x.State == GroundServiceState.Done);

    private Turnaround BuildTurnaround(string key,
        AircraftManager m, bool jetway, bool full = false,
        bool deicing = false)
    {
        var type = m.Profile.Type;
        var load = m.Profile.Load;
        var size = Math.Clamp(type.LengthMeters / 37.6, 0.6, 2.2);
        var t = new Turnaround
        {
            Key = key, Aircraft = m, Full = full, Jetway = jetway,
            DeicingRequired = deicing
        };
        void Add(int phase, string name, string detail,
            double seconds, GroundVehicleRole? role = null,
            bool isJetway = false) =>
            t.Services.Add(new Service
            {
                Phase = phase, Name = name, Detail = detail,
                DurationSec = seconds * size, Role = role,
                Jetway = isJetway
            });
        // Real order (parallel inside each phase): secure/power,
        // unload + lavatory/water, clean/cater/fuel, load/board,
        // close/check, deice if cold/snow, pushback last.
        Add(0, "Calzos y GPU", "calzos, conos, ground power",
            45, GroundVehicleRole.GroundPowerUnit);
        Add(0, jetway ? "Pasarela" : "Escalera",
            jetway ? "finger acoplado" : "escalera móvil", 60,
            jetway ? null : GroundVehicleRole.BoardingStairs,
            jetway);
        Add(1, "Desembarque", $"{load.Passengers} pax",
            90 + load.Passengers * 0.55);
        Add(1, "Descarga equipaje",
            $"{load.BaggageKg:F0} kg equipaje · " +
            $"{load.CargoKg:F0} kg carga",
            120 + load.BaggageKg / 16.0,
            GroundVehicleRole.BaggageLoader);
        Add(1, "Lavatory", "vaciado aguas residuales", 150,
            GroundVehicleRole.LavatoryTruck);
        Add(1, "Agua potable", "relleno tanque agua", 120,
            GroundVehicleRole.PotableWaterTruck);
        Add(2, "Limpieza cabina", "cleaning tras desembarque",
            150 + load.Passengers * 0.5,
            GroundVehicleRole.CleaningTruck);
        Add(2, "Catering", $"{load.CateringKg:F0} kg",
            120 + load.CateringKg / 4.0,
            GroundVehicleRole.Catering);
        Add(2, "Repostaje", $"{load.FuelKg:F0} kg block fuel",
            150 + load.FuelKg / 45.0,
            GroundVehicleRole.FuelTruck);
        Add(3, "Carga equipaje",
            $"{load.BaggageKg:F0} kg equipaje · " +
            $"{load.CargoKg:F0} kg carga",
            120 + load.BaggageKg / 16.0,
            GroundVehicleRole.BaggageLoader);
        Add(3, "Embarque", $"{load.Passengers} pax",
            120 + load.Passengers * 0.8);
        Add(4, "Cierre y checks",
            "puertas, loadsheet, walkaround", 90);
        if (full && deicing)
            Add(5, "Deicing",
                "fluido antihielo, holdover desde aplicación",
                240, GroundVehicleRole.DeicingTruck);
        return t;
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
            GroundVehicleRole.GroundPowerUnit =>
                (0.40 * len, span * 0.14 + 3, 0),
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
            if (s.Role is not { } role || s.VehicleSpawned ||
                s.State == GroundServiceState.Done ||
                !PhaseActive(t, s))
                continue;
            s.VehicleSpawned = true;
            s.Vehicle = Attach(s, role);
            if (role == GroundVehicleRole.BaggageLoader)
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
        if (t.Services.Any(s => s.Jetway) && !t.JetwayToggled &&
            m.ObjectId is { } oid)
        {
            t.JetwayToggled = true;
            _sim.ToggleJetway(oid);
            _logger.LogInformation(
                "🧰 Jetway toggled for {Callsign}", m.Callsign);
        }
        t.VehiclesSpawned = true;
    }

    private readonly Dictionary<string, Vehicle> _cartVehicles =
        new();
    private readonly Dictionary<string, Vehicle> _extraVehicles =
        new();

    private void Tick(Turnaround t, double dt)
    {
        var m = t.Aircraft;
        foreach (var s in t.Services)
        {
            if (s.Vehicle is { } v)
                TickVehicle(t, s, v, dt);
            else if (PhaseActive(t, s))
                s.ElapsedSec = Math.Min(s.DurationSec,
                    s.ElapsedSec + dt);
        }
        if (_cartVehicles.TryGetValue(t.Key, out var cart))
        {
            var bag = t.Services.FirstOrDefault(s =>
                s.Role == GroundVehicleRole.BaggageLoader &&
                s.State != GroundServiceState.Done);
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
            PhaseActive(t, s) &&
            s.State != GroundServiceState.Done &&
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
            t.Services.All(s => s.State ==
                GroundServiceState.Done) &&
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
        var done = s == null ||
            s.State == GroundServiceState.Done;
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
            if (done && v.Anim01 >= 1)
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
                v.Role == GroundVehicleRole.BaggageLoader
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

    private void WithdrawAll(Turnaround t, bool immediate)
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
        foreach (var s in t.Services)
            if (s.State != GroundServiceState.Done)
            {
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
