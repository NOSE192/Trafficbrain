using Microsoft.Extensions.Logging;
using TrafficBrain.AirportData;

namespace TrafficBrain.SimInterface;

// Test 160. La trayectoria completa se calcula al despachar (carretera de
// vehículos -> curva Dubins con el radio del vehículo -> recta al acople) y
// el vehículo la recorre con un perfil de velocidad: no puede recortar,
// orbitar ni girar en el sitio. Salida: marcha atrás recta y luego de frente.
internal static class VehicleNav
{
    public readonly record struct V(double E, double N) // metres
    {
        public static V operator +(V a, V b) => new(a.E + b.E, a.N + b.N);
        public static V operator -(V a, V b) => new(a.E - b.E, a.N - b.N);
        public static V operator *(V a, double k) => new(a.E * k, a.N * k);
        public double Len => Math.Sqrt(E * E + N * N);
        public V Unit => Len < 1e-9 ? default : this * (1 / Len);
        public V Right => new(N, -E);
        public double Dot(V o) => E * o.E + N * o.N;
    }

    public static V Dir(double hdg) => new(
        Math.Sin(hdg * Math.PI / 180), Math.Cos(hdg * Math.PI / 180));

    public static double Hdg(V d) =>
        (Math.Atan2(d.E, d.N) * 180 / Math.PI + 360) % 360;

    public readonly record struct Frame(double Lat0, double Lon0)
    {
        private double K => 111320.0 * Math.Cos(Lat0 * Math.PI / 180);
        public V To(double lat, double lon) =>
            new((lon - Lon0) * K, (lat - Lat0) * 111320.0);
        public (double Lat, double Lon) From(V p) =>
            (Lat0 + p.N / 111320.0, Lon0 + p.E / K);
    }

    public static double SegDist(V p, V a, V b)
    {
        var ab = b - a;
        var t = ab.Len < 1e-6 ? 0
            : Math.Clamp((p - a).Dot(ab) / ab.Dot(ab), 0, 1);
        return (p - (a + ab * t)).Len;
    }

    public sealed class Leg
    {
        private readonly List<V> _p = new();
        private readonly List<double> _s = new();
        public bool Reverse { get; }
        public double Length => _s[^1];

        public Leg(IEnumerable<V> pts, bool reverse = false)
        {
            Reverse = reverse;
            foreach (var p in pts)
            {
                if (_p.Count == 0) { _p.Add(p); _s.Add(0); continue; }
                var d = (p - _p[^1]).Len;
                if (d < 0.05) continue;
                _p.Add(p);
                _s.Add(_s[^1] + d);
            }
        }

        public V At(double s)
        {
            if (_p.Count == 1 || s <= 0) return _p[0];
            if (s >= Length) return _p[^1];
            var i = _s.BinarySearch(s);
            if (i >= 0) return _p[i];
            i = ~i;
            var f = (s - _s[i - 1]) / (_s[i] - _s[i - 1]);
            return _p[i - 1] + (_p[i] - _p[i - 1]) * f;
        }

        // Nose heading at s (on reverse legs the nose points backwards).
        public double HeadingAt(double s)
        {
            // window shrinks at the ends: no heading snap between legs
            var w = Math.Clamp(Math.Min(s, Length - s), 0.2, 1.5);
            var d = At(s + w) - At(s - w);
            return Hdg(Reverse ? d * -1 : d);
        }
    }

    public sealed class Drive
    {
        public required Frame Frame;
        public required List<Leg> Legs;
        public int Index;
        public double S, Speed, Waiting, Clear, IgnoreVehicles;
    }

    // ---- shortest forward arc-straight-arc path between two poses ----
    private static List<V>? Dubins(V a, double aHdg, V b, double bHdg,
        double r, out double length)
    {
        static double M(double x) =>
            (x % (2 * Math.PI) + 2 * Math.PI) % (2 * Math.PI);
        length = 0;
        var th0 = (90 - aHdg) * Math.PI / 180; // maths frame, CCW from east
        var th1 = (90 - bHdg) * Math.PI / 180;
        var dp = b - a;
        var d = dp.Len / r;
        var phi = Math.Atan2(dp.N, dp.E);
        var al = M(th0 - phi);
        var be = M(th1 - phi);
        double sa = Math.Sin(al), sb = Math.Sin(be), ca = Math.Cos(al),
            cb = Math.Cos(be), cab = Math.Cos(al - be);
        var best = double.MaxValue;
        double t = 0, p = 0, q = 0;
        int s1 = 0, s3 = 0;
        void Try(double x, double y, double z, int first, int last)
        {
            if (x + y + z >= best) return;
            best = x + y + z;
            (t, p, q, s1, s3) = (x, y, z, first, last);
        }
        var sq = 2 + d * d - 2 * cab + 2 * d * (sa - sb); // LSL
        if (sq >= 0)
        {
            var k = Math.Atan2(cb - ca, d + sa - sb);
            Try(M(k - al), Math.Sqrt(sq), M(be - k), 1, 1);
        }
        sq = 2 + d * d - 2 * cab + 2 * d * (sb - sa); // RSR
        if (sq >= 0)
        {
            var k = Math.Atan2(ca - cb, d - sa + sb);
            Try(M(al - k), Math.Sqrt(sq), M(k - be), -1, -1);
        }
        sq = -2 + d * d + 2 * cab + 2 * d * (sa + sb); // LSR
        if (sq >= 0)
        {
            var m = Math.Sqrt(sq);
            var k = Math.Atan2(-ca - cb, d + sa + sb) - Math.Atan2(-2, m);
            Try(M(k - al), m, M(k - be), 1, -1);
        }
        sq = -2 + d * d + 2 * cab - 2 * d * (sa + sb); // RSL
        if (sq >= 0)
        {
            var m = Math.Sqrt(sq);
            var k = Math.Atan2(ca + cb, d - sa - sb) - Math.Atan2(2, m);
            Try(M(al - k), m, M(be - k), -1, 1);
        }
        if (best == double.MaxValue || t + q > 4.6) return null; // no loops
        var pts = new List<V> { a };
        var pos = a;
        var th = th0;
        void Go(double len, int turn)
        {
            var n = Math.Max(1, (int)Math.Ceiling(len * 2));
            var step = len / n;
            for (var i = 0; i < n; i++)
            {
                var mid = th + turn * step / r / 2;
                pos += new V(Math.Cos(mid), Math.Sin(mid)) * step;
                th += turn * step / r;
                pts.Add(pos);
            }
        }
        Go(t * r, s1);
        Go(p * r, 0);
        Go(q * r, s3);
        length = best * r;
        return pts;
    }

    // Keep to the right-hand side and round every road corner.
    private static List<V> Smooth(List<V> raw, double r, double lane)
    {
        var p = new List<V> { raw[0] };
        for (var i = 1; i < raw.Count; i++)
        {
            if ((raw[i] - p[^1]).Len > 1.5) p.Add(raw[i]);
            else if (i == raw.Count - 1)
            {
                if (p.Count > 1) p[^1] = raw[i];
                else p.Add(raw[i]);
            }
        }
        if (p.Count < 2) return p;
        var off = p.Select((x, i) => x +
            (p[Math.Min(i + 1, p.Count - 1)] - p[Math.Max(i - 1, 0)])
            .Unit.Right * lane).ToList();
        var o = new List<V> { off[0] };
        for (var i = 1; i < off.Count - 1; i++)
        {
            var u = (off[i] - off[i - 1]).Unit;
            var w = (off[i + 1] - off[i]).Unit;
            var turn = Math.Atan2(u.E * w.N - u.N * w.E, u.Dot(w));
            if (Math.Abs(turn) < 0.05 || Math.Abs(turn) > 2.8)
            {
                o.Add(off[i]);
                continue;
            }
            var half = Math.Tan(Math.Abs(turn) / 2);
            var tan = Math.Min(r * half, 0.45 * Math.Min(
                (off[i] - off[i - 1]).Len, (off[i + 1] - off[i]).Len));
            var rad = tan / half;
            var start = off[i] - u * tan;
            var side = Math.Sign(turn); // +1 left, -1 right
            var c = start + new V(-u.N, u.E) * (side * rad);
            var a0 = Math.Atan2(start.N - c.N, start.E - c.E);
            var n = Math.Max(3, (int)(Math.Abs(turn) * rad));
            for (var k = 0; k <= n; k++)
            {
                var ang = a0 + turn * k / n;
                o.Add(c + new V(Math.Cos(ang), Math.Sin(ang)) * rad);
            }
        }
        o.Add(off[^1]);
        return o;
    }

    // Road polyline that starts at 'from', moves away from 'skip' and is
    // about 'want' metres long (Dijkstra; the tail is cut to length).
    private static (List<V> Path, double Length) Walk(
        Dictionary<V, List<V>> adj, V from, V skip, double want)
    {
        var dist = new Dictionary<V, double> { [from] = 0 };
        var prev = new Dictionary<V, V>();
        var queue = new PriorityQueue<V, double>();
        queue.Enqueue(from, 0);
        var far = from;
        while (queue.TryDequeue(out var u, out var du))
        {
            if (du > dist[u]) continue;
            if (du > dist[far]) far = u;
            if (du >= want) { far = u; break; }
            foreach (var v in adj[u])
            {
                if (u == from && v == skip) continue;
                var nd = du + (v - u).Len;
                if (nd < dist.GetValueOrDefault(v, double.MaxValue))
                {
                    dist[v] = nd;
                    prev[v] = u;
                    queue.Enqueue(v, nd);
                }
            }
        }
        var path = new List<V> { far };
        while (path[^1] != from) path.Add(prev[path[^1]]);
        path.Reverse();
        var over = dist[far] - want;
        if (over > 0 && path.Count > 1)
            path[^1] -= (path[^1] - path[^2]).Unit * over;
        return (path, Math.Min(dist[far], want));
    }

    // junctionPenalty (optional, parallel to roads): hierarchy cost
    // added when the route joins/leaves the network on that segment
    // (VEHICLE 0, PARKING bridge 150, ROAD fallback 300).
    public static (List<Leg> In, List<Leg> Out)? Plan(
        IReadOnlyList<(V A, V B)> roads, V dock, double dockHdg,
        double radius, double lane, double spawnM, Func<V, bool> forbidden,
        IReadOnlyList<double>? junctionPenalty = null,
        double leadM = 6, double backM = 7)
    {
        var adj = new Dictionary<V, List<V>>();
        void Link(V a, V b)
        {
            if (!adj.TryGetValue(a, out var l)) adj[a] = l = new();
            l.Add(b);
        }
        foreach (var (a, b) in roads) { Link(a, b); Link(b, a); }

        var h = Dir(dockHdg);
        var lead = dock - h * leadM; // final straight
        var back = dock - h * backM; // reverse out this far
        List<V>? inPath = null, outPath = null;
        double inCost = double.MaxValue, outCost = double.MaxValue;
        var enough = spawnM * 0.7;

        foreach (var (seg, s0, s1) in roads.SelectMany(
                     (x, i) => new[] { (i, x.A, x.B), (i, x.B, x.A) }))
        {
            var penalty = junctionPenalty != null &&
                seg < junctionPenalty.Count ? junctionPenalty[seg] : 0;
            var len = (s1 - s0).Len;
            if (len < 1 || SegDist(dock, s0, s1) > 90) continue;
            var u = (s1 - s0).Unit;
            // Road available before (arrival) and after (departure).
            var behind = Walk(adj, s0, s1, spawnM).Length;
            var beyond = Walk(adj, s1, s0, spawnM).Length;
            for (var t = 0.0; t <= len; t += 3)
            {
                var j = s0 + u * t;
                if ((j - dock).Len > 90) continue;
                var jr = j + u.Right * lane;

                // arrival: drive s0->s1 and leave the road at j
                var c = Dubins(jr, Hdg(u), lead, dockHdg, radius, out var l1);
                var cost = l1 + penalty + (behind + t < enough ? 500 : 0);
                if (c != null && cost < inCost && !c.Any(forbidden))
                {
                    var road = Walk(adj, s0, s1,
                        Math.Max(10, spawnM - t)).Path;
                    road.Reverse();
                    road.Add(j);
                    var full = Smooth(road, radius, lane);
                    full.AddRange(c);
                    full.Add(dock);
                    inPath = full;
                    inCost = cost;
                }

                // departure: after reversing, join the road heading s0->s1
                var d = Dubins(back, dockHdg, jr, Hdg(u), radius, out var l2);
                cost = l2 + penalty + (beyond + len - t < enough ? 500 : 0);
                if (d != null && cost < outCost && !d.Any(forbidden))
                {
                    var road = Walk(adj, s1, s0, spawnM).Path;
                    road.Insert(0, j);
                    d.AddRange(Smooth(road, radius, lane));
                    outPath = d;
                    outCost = cost;
                }
            }
        }
        if (inPath == null || outPath == null) return null;
        return (new List<Leg> { new(inPath) },
            new List<Leg>
            {
                new(new[] { dock, back }, reverse: true),
                new(outPath)
            });
    }

    // ---- give way ----
    private static bool Hits((V Pos, V Vel, double R) o, V p)
    {
        for (var t = 0; t <= 15; t++) // next 15 s
            if ((o.Pos + o.Vel * t - p).Len < o.R) return true;
        return false;
    }

    // Metres the vehicle may still drive before its stop line.
    public static double Hold(Drive d, List<(V Pos, V Vel, double R)> obstacles)
    {
        var leg = d.Legs[d.Index];
        var here = leg.At(d.S);
        // Already inside a corridor: clear it, never stop in it.
        var ahead = obstacles.Where(o =>
            (o.Pos - here).Len < 50 + o.R + o.Vel.Len * 15 &&
            !Hits(o, here)).ToList();
        for (var a = 2.0; a <= 45 && d.S + a <= leg.Length + 2; a += 2)
        {
            var p = leg.At(d.S + a);
            if (ahead.Any(o => Hits(o, p))) return Math.Max(0, a - 4);
        }
        return double.PositiveInfinity;
    }

    // One frame. True when the last leg is finished.
    public static bool Step(Drive d, double dt, double vmax, double hold,
        out V pos, out double heading, out double signedSpeed)
    {
        const double Brake = 1.2;
        var leg = d.Legs[d.Index];
        var top = leg.Reverse ? 1.3 : vmax;
        var rest = leg.Length - d.S;
        var want = Math.Min(top, Math.Sqrt(
            2 * Brake * Math.Max(0, Math.Min(rest, hold))));
        // slow down BEFORE the curve (1.2 m/s2 lateral)
        for (var a = 0.0; a <= 14 && d.S + a < leg.Length; a += 2)
        {
            var turn = Math.Abs((leg.HeadingAt(d.S + a + 2) -
                leg.HeadingAt(d.S + a) + 540) % 360 - 180) * Math.PI / 180;
            if (turn < 0.03) continue;
            var vc = Math.Max(0.8, Math.Sqrt(1.2 * 2 / turn));
            want = Math.Min(want, Math.Sqrt(vc * vc + 2 * Brake * a));
        }
        if (hold > 0.3) want = Math.Max(want, 0.4); // always finishes
        d.Speed += Math.Clamp(want - d.Speed, -3.0 * dt, 0.8 * dt);
        d.S = Math.Min(leg.Length, d.S + d.Speed * dt);
        pos = leg.At(d.S);
        heading = leg.HeadingAt(d.S);
        signedSpeed = leg.Reverse ? -d.Speed : d.Speed;
        if (leg.Length - d.S > 0.1) return false;
        signedSpeed = 0;
        d.Speed = 0;
        if (d.Index + 1 >= d.Legs.Count) return true;
        d.Index++;
        d.S = 0;
        return false;
    }
}

public sealed partial class GroundHandlingManager
{
    /// Facility TAXI_PATH types 6 (VEHICLE) and 7 (ROAD).
    public IReadOnlyList<TaxiEdge>? VehicleEdges { get; set; }

    private readonly Dictionary<string, (double Lat0, double Lon0, double T,
        double Lat, double Lon, double E, double N, double Span)> _motion = new();

    // Velocity from position history: valid for the fleet, the user,
    // pushbacks (moving backwards) and any external traffic.
    private void TrackTraffic(IReadOnlyList<AircraftManager> fleet,
        (double Lat, double Lon)? user, double now)
    {
        var alive = new HashSet<string>();
        void Track(string key, double lat, double lon, double span)
        {
            if (lat == 0 && lon == 0) return;
            alive.Add(key);
            if (!_motion.TryGetValue(key, out var o))
                o = (lat, lon, now, lat, lon, 0, 0, span);
            var el = now - o.T;
            if (el >= 1.5)
            {
                var d = new VehicleNav.Frame(o.Lat0, o.Lon0).To(lat, lon);
                var vel = d.Len / el > 45 ? default : d * (1 / el);
                o = (lat, lon, now, lat, lon, vel.E, vel.N, span);
            }
            _motion[key] = (o.Lat0, o.Lon0, o.T, lat, lon, o.E, o.N, span);
        }
        foreach (var m in fleet)
        {
            var p = m.GetPosition();
            Track(KeyOf(m), p.Lat, p.Lon, m.Profile.Type.WingspanMeters);
        }
        if (user is { } u) Track("__user", u.Lat, u.Lon, 36);
        foreach (var gone in _motion.Keys.Where(k => !alive.Contains(k)).ToList())
            _motion.Remove(gone);
    }

    private List<(VehicleNav.V A, VehicleNav.V B)> Segments(
        VehicleNav.Frame f, IReadOnlyList<TaxiEdge>? edges,
        Func<TaxiEdge, bool> keep)
    {
        var list = new List<(VehicleNav.V, VehicleNav.V)>();
        if (edges == null || _roadNodes == null) return list;
        foreach (var e in edges)
            if (keep(e) &&
                _roadNodes.TryGetValue(e.FromNodeId, out var a) &&
                _roadNodes.TryGetValue(e.ToNodeId, out var b))
                list.Add((f.To(a.Latitude, a.Longitude),
                    f.To(b.Latitude, b.Longitude)));
        return list;
    }

    // Plans arrival + departure and puts the vehicle at its spawn point.
    private void PlanDrive(Vehicle v, AircraftManager m)
    {
        var pos = m.GetPosition();
        var f = new VehicleNav.Frame(pos.Lat, pos.Lon); // origin = aircraft
        var nose = VehicleNav.Dir(m.GetHeading());
        var type = m.Profile.Type;
        var dock = f.To(v.TargetLat, v.TargetLon);
        var h = v.TargetHeadingDeg;
        var (_, radius) = DriveLimits(v.Role);
        var tall = v.Role is GroundVehicleRole.Catering or
            GroundVehicleRole.BoardingStairs or GroundVehicleRole.Cobus or
            GroundVehicleRole.Ambulift;
        // different distance per role so they do not spawn stacked
        double spawnM = IsPerson(v.Role) ? 40 : 180 + (int)v.Role * 23 % 110;

        var taxi = Segments(f, _roadEdges,
                e => e.PathType is "TAXI" or "RUNWAY")
            .Where(s => VehicleNav.SegDist(default, s.A, s.B) < 150)
            .ToList();
        // Hierarchy (agreed Test 160): VEHICLE (6) is the airside
        // service-road network and always tried first alone. ROAD
        // (7) is landside road traffic: fallback only when the
        // VEHICLE network is missing/sparse, and only segments
        // inside the airport perimeter (bounding box of the stands
        // + 600 m), so external roads never enter the plan.
        var vehSegs = Segments(f, VehicleEdges,
            e => e.PathType == "VEHICLE");
        var vehLen = vehSegs.Sum(x => (x.B - x.A).Len);
        var stands = _roadNodes?.Values
            .Where(n => n.NodeType == "P")
            .Select(n => f.To(n.Latitude, n.Longitude)).ToList()
            ?? new List<VehicleNav.V>();
        bool InPerimeter(VehicleNav.V a, VehicleNav.V b)
        {
            if (stands.Count == 0) return false;
            var mid = (a + b) * 0.5;
            return mid.E >= stands.Min(x => x.E) - 600 &&
                   mid.E <= stands.Max(x => x.E) + 600 &&
                   mid.N >= stands.Min(x => x.N) - 600 &&
                   mid.N <= stands.Max(x => x.N) + 600;
        }
        var roadSegs = Segments(f, VehicleEdges,
                e => e.PathType == "ROAD")
            .Where(x => InPerimeter(x.A, x.B)).ToList();

        bool HitsAircraft(VehicleNav.V p)
        {
            if ((p - dock).Len < 8) return false;
            var fwd = p.Dot(nose);
            var right = Math.Abs(p.Dot(nose.Right));
            if (Math.Abs(fwd) < type.LengthMeters / 2 + 2 && right < 3.2)
                return true;
            return tall && right < type.WingspanMeters / 2 + 1 &&
                fwd > -0.2 * type.LengthMeters &&
                fwd < 0.1 * type.LengthMeters;
        }
        bool Forbidden(VehicleNav.V p) => HitsAircraft(p) ||
            ((p - dock).Len >= 8 &&
             taxi.Any(s => VehicleNav.SegDist(p, s.A, s.B) < 5));

        var kind = "VEHICLE";
        // Stairs dock parallel beside the fuselage: a 6 m
        // final straight / 7 m reverse would drive the tall
        // vehicle under the wing root. Short final, short
        // reverse, curve in/out from ahead-left instead.
        var leadM = v.Role == GroundVehicleRole.BoardingStairs
            ? 2.5 : 6;
        var backM = v.Role == GroundVehicleRole.BoardingStairs
            ? 3 : 7;
        var plan = vehSegs.Count == 0 ? null
            : VehicleNav.Plan(vehSegs, dock, h, radius, 1.6, spawnM,
                Forbidden, leadM: leadM, backM: backM);
        if ((plan == null || vehLen < spawnM) && roadSegs.Count > 0)
        {
            // VEHICLE missing/sparse: add filtered ROAD as fallback,
            // hierarchy cost 300 so a VEHICLE junction always wins.
            var mixed = vehSegs.Concat(roadSegs).ToList();
            var penalties = vehSegs.Select(_ => 0.0)
                .Concat(roadSegs.Select(_ => 300.0)).ToList();
            var withRoad = VehicleNav.Plan(mixed, dock, h, radius,
                1.6, spawnM, Forbidden, penalties,
                leadM: leadM, backM: backM);
            if (withRoad != null)
            {
                plan = withRoad;
                kind = "VEHICLE+ROAD (fallback perímetro)";
            }
        }
        if (plan == null)
        {
            // Last bridge: PARKING lead-ins within 60 m of the dock
            // connect the stand apron to the vehicle network.
            var bridge = Segments(f, _roadEdges,
                    e => e.PathType == "PARKING")
                .Where(x => VehicleNav.SegDist(dock, x.A, x.B) <= 60)
                .ToList();
            if (bridge.Count > 0)
            {
                var mixed = vehSegs.Concat(roadSegs).Concat(bridge)
                    .ToList();
                var penalties = vehSegs.Select(_ => 0.0)
                    .Concat(roadSegs.Select(_ => 300.0))
                    .Concat(bridge.Select(_ => 150.0)).ToList();
                plan = VehicleNav.Plan(mixed, dock, h, radius, 1.6,
                    spawnM, Forbidden, penalties,
                    leadM: leadM, backM: backM);
                if (plan != null)
                    kind = "VEHICLE+ROAD+PARKING (puente 60 m)";
            }
        }
        if (plan == null)
        {
            // No vehicle network here: a lane beside the stand, never PATH.
            kind = "carril de emergencia (sin red de vehículos)";
            var side = dock.Dot(nose.Right) >= 0 ? 1 : -1;
            VehicleNav.V At(double fwd) => nose * fwd +
                nose.Right * (side * (type.WingspanMeters / 2 + 14));
            var lane = new List<(VehicleNav.V, VehicleNav.V)>
            {
                (At(-220), At(-60)),
                (At(-60), At(type.LengthMeters / 2 + 15))
            };
            plan = VehicleNav.Plan(lane, dock, h, radius, 0, spawnM,
                HitsAircraft, leadM: leadM, backM: backM);
        }
        if (plan == null)
        {
            kind = "recta (sin ruta válida)";
            var far = dock - VehicleNav.Dir(h) * 40;
            plan = (new List<VehicleNav.Leg> { new(new[] { far, dock }) },
                new List<VehicleNav.Leg>
                    { new(new[] { dock, far }, reverse: true) });
        }

        v.In = new VehicleNav.Drive { Frame = f, Legs = plan.Value.In };
        v.Out = new VehicleNav.Drive { Frame = f, Legs = plan.Value.Out };
        var start = f.From(v.In.Legs[0].At(0));
        v.Lat = v.HomeLat = start.Lat;
        v.Lon = v.HomeLon = start.Lon;
        v.HeadingDeg = v.In.Legs[0].HeadingAt(0);
        _logger.LogInformation(
            "🚗 {Role} {Callsign}: red {Kind}, {Veh} tramos VEHICLE + " +
            "{Road} ROAD en perímetro, recorrido {Len:F0} m, radio {R} m",
            v.Role, m.Callsign, kind, vehSegs.Count, roadSegs.Count,
            v.In.Legs[0].Length, radius);
    }

    // Moves the vehicle one frame, giving way; true when the drive ends.
    private bool FollowDrive(Vehicle v, VehicleNav.Drive d, double dt)
    {
        if (dt <= 0) return false;
        var obstacles = new List<(VehicleNav.V, VehicleNav.V, double)>();
        foreach (var o in _motion.Values)
        {
            var vel = new VehicleNav.V(o.E, o.N);
            if (vel.Len > 0.7) // only moving aircraft
                obstacles.Add((d.Frame.To(o.Lat, o.Lon), vel, o.Span / 2 + 4));
        }
        d.IgnoreVehicles -= dt;
        if (d.IgnoreVehicles <= 0)
            foreach (var other in _active.Values
                         .SelectMany(t => t.Services.Select(s => s.Vehicle)
                             .Append(t.AsuVehicle))
                         .Concat(_cartVehicles.Values)
                         .Concat(_extraVehicles.Values))
                if (other != null && other != v &&
                    other.Phase != VehiclePhase.Gone)
                    obstacles.Add((d.Frame.To(other.Lat, other.Lon),
                        default, 2.8));

        var hold = VehicleNav.Hold(d, obstacles);
        if (!double.IsPositiveInfinity(hold))
        {
            if (d.Waiting == 0)
                _logger.LogInformation(
                    "🚗✋ {Role} cede el paso, para en {M:F0} m", v.Role, hold);
            d.Waiting += dt;
            d.Clear = 0;
            // two vehicles blocking each other: break the tie
            if (d.Waiting > 25 && d.IgnoreVehicles <= 0)
            {
                _logger.LogWarning("🚗 {Role} lleva {S:F0} s parado",
                    v.Role, d.Waiting);
                d.IgnoreVehicles = 10;
                d.Waiting = 0.01;
            }
        }
        else if (d.Waiting > 0)
        {
            d.Clear += dt;
            if (d.Clear < 2) hold = 0; // hysteresis: stay stopped 2 s
            else
            {
                _logger.LogInformation("🚗 {Role} reanuda", v.Role);
                d.Waiting = 0;
            }
        }

        var (vmax, _) = DriveLimits(v.Role);
        var done = VehicleNav.Step(d, dt, vmax, hold,
            out var p, out var heading, out var speed);
        (v.Lat, v.Lon) = d.Frame.From(p);
        v.HeadingDeg = heading;
        v.SpeedMps = speed;
        return done;
    }
}
