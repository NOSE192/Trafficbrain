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
                : t.Services.All(s => s.State ==
                      GroundServiceState.Done)
                    ? "listo" : "en espera",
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
                    s.ElapsedSec = Math.Min(s.DurationSec,
                        s.ElapsedSec + dt);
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

    private Turnaround BuildTurnaround(string key,
        AircraftManager m, bool jetway)
    {
        var type = m.Profile.Type;
        var load = m.Profile.Load;
        var size = Math.Clamp(type.LengthMeters / 37.6, 0.6, 2.2);
        // Durations scale with the actual load and airframe:
        // an A380 with 500 pax takes far longer than an E190.
        var t = new Turnaround { Key = key, Aircraft = m };
        t.Services.Add(new Service
        {
            Name = jetway ? "Pasarela" : "Escalera",
            Detail = jetway ? "finger acoplado" : "escalera móvil",
            DurationSec = 60 * size, Jetway = jetway
        });
        t.Services.Add(new Service
        {
            Name = "Pasajeros",
            Detail = $"{load.Passengers} pax desembarque/embarque",
            DurationSec = (120 + load.Passengers * 1.1) * size
        });
        t.Services.Add(new Service
        {
            Name = "Equipaje y carga",
            Detail = $"{load.BaggageKg:F0} kg equipaje · " +
                     $"{load.CargoKg:F0} kg carga",
            DurationSec = (150 + load.BaggageKg / 12.0) * size
        });
        t.Services.Add(new Service
        {
            Name = "Catering",
            Detail = $"{load.CateringKg:F0} kg",
            DurationSec = (120 + load.CateringKg / 4.0) * size
        });
        t.Services.Add(new Service
        {
            Name = "Repostaje",
            Detail = $"{load.FuelKg:F0} kg block fuel",
            DurationSec = (150 + load.FuelKg / 45.0) * size
        });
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
        void Attach(Service s, GroundVehicleRole role)
        {
            var (fwd, right, hOff) = Coupling(role, m.Profile.Type);
            var target = Offset(pos.Lat, pos.Lon, hdg, fwd, right);
            // Stage 55 m outboard so it drives in visibly.
            var home = Offset(target.Lat, target.Lon, hdg,
                -20, right >= 0 ? 55 : -55);
            var v = new Vehicle
            {
                Key = t.Key + "-" + role,
                Role = role,
                Lat = home.Lat, Lon = home.Lon,
                HeadingDeg = Bearing(home, target),
                TargetLat = target.Lat, TargetLon = target.Lon,
                TargetHeadingDeg = (hdg + hOff + 360) % 360,
                HomeLat = home.Lat, HomeLon = home.Lon
            };
            s.Vehicle = v;
            _sim.SpawnGroundVehicle(v.Key,
                GroundVehicleCatalog.Shared.Candidates(role,
                    airline),
                v.Lat, v.Lon, m.GroundAltitudeFt, v.HeadingDeg);
            v.Spawned = true;
        }
        foreach (var s in t.Services)
        {
            if (s.State == GroundServiceState.Done) continue;
            switch (s.Name)
            {
                case "Escalera":
                    Attach(s, GroundVehicleRole.BoardingStairs);
                    break;
                case "Equipaje y carga":
                    Attach(s, GroundVehicleRole.BaggageLoader);
                    // Cart rides with the baggage service.
                    var cartSvc = new Service
                    {
                        Name = "_cart", Detail = "",
                        DurationSec = s.DurationSec,
                        ElapsedSec = s.ElapsedSec
                    };
                    Attach(cartSvc, GroundVehicleRole.BaggageCart);
                    s.Vehicle!.Key += ""; // loader key stays
                    _cartVehicles[t.Key] = cartSvc.Vehicle!;
                    break;
                case "Catering":
                    Attach(s, GroundVehicleRole.Catering);
                    break;
                case "Repostaje":
                    Attach(s, GroundVehicleRole.FuelTruck);
                    break;
            }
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

    private void Tick(Turnaround t, double dt)
    {
        var m = t.Aircraft;
        foreach (var s in t.Services)
        {
            if (s.Vehicle is { } v)
                TickVehicle(t, s, v, dt);
            else
                s.ElapsedSec = Math.Min(s.DurationSec,
                    s.ElapsedSec + dt);
        }
        if (_cartVehicles.TryGetValue(t.Key, out var cart))
        {
            var bag = t.Services.FirstOrDefault(
                s => s.Name == "Equipaje y carga");
            TickVehicle(t, bag, cart, dt);
        }
        // Doors open while passengers/catering work, close after.
        var working = t.Services.Any(s =>
            s.State == GroundServiceState.InProgress &&
            s.Name is "Pasajeros" or "Catering");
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
        double dt)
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
            if (s != null)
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
