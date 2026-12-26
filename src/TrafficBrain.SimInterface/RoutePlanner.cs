#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace TrafficBrain.SimInterface;

public record RpGeoPoint(double Lat, double Lon);
public enum RpFixSource { Sim, Synthetic }

public record RpLeg(string Name, string Type, double Lat, double Lon, int? AltitudeFt = null,
    int? SpeedKt = null, bool FlyBy = true, string? Restriction = null,
    RpFixSource Source = RpFixSource.Sim, string? Airway = null)
{
    [JsonIgnore] public RpGeoPoint Pos => new(Lat, Lon);
}

// Rumbo verdadero; LengthM = longitud disponible
public record RpRunway(string Ident, double TrueHeading, double LengthM, RpGeoPoint Threshold, double ElevationFt);
public record RpProcedure(string Name, string RpRunway, IReadOnlyList<RpLeg> Legs);
public record RpApproachProc(string Name, string RpRunway, IReadOnlyList<RpLeg> Final, IReadOnlyList<RpLeg> Missed);
public record RpAirport(string Icao, IReadOnlyList<RpRunway> Runways, IReadOnlyList<RpProcedure> Sids,
    IReadOnlyList<RpProcedure> Stars, IReadOnlyList<RpApproachProc> Approaches);
public record RpWind(double FromTrueDeg, double SpeedKt);
public record RpAircraftProfile(string Type, double MtowKg, double MlwKg, double TakeoffDistM,
    double LandingDistM, double VrefKt, double MaxCrosswindKt = 30, double MaxTailwindKt = 10);
public record RpPlanRequest(string Callsign, string Origin, string Destination, string Alternate,
    RpAircraftProfile Aircraft, double TowKg, double LdwKg, DateTime EtdUtc, bool WetRunway = false);
public record RpApproachPlan(string Name, bool Published, int VappKt, int? InterceptAltFt, double? InterceptNm,
    double AimPointM, double TouchdownLimitM, double GroundRollM, double RunwayMarginM,
    IReadOnlyList<RpLeg> Legs, IReadOnlyList<RpLeg> Missed);
public record RpFlightPlan(string Callsign, string Origin, string Destination, string Alternate, DateTime EtdUtc,
    string DepartureRunway, string ArrivalRunway, string? Sid, string? Star, string Route,
    IReadOnlyList<RpLeg> Legs, RpApproachPlan Approach, IReadOnlyList<string> Warnings);

public interface RpINavData
{
    Task<RpAirport> GetAirportAsync(string icao, CancellationToken ct);
    RpWind? GetWind(string icao); // null = desconocido
    // Vecinos por aerovía, con Airway relleno. Lista vacía si no hay datos.
    Task<IReadOnlyList<RpLeg>> GetAirwayNeighborsAsync(RpLeg fix, CancellationToken ct);
}

public sealed class RoutePlanner(RpINavData nav)
{
    readonly ConcurrentDictionary<string, Lazy<Task<RpAirport>>> _airports = new();
    static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string ToJson(RpFlightPlan p) => JsonSerializer.Serialize(p, Options);

    public async Task<RpFlightPlan> PlanAsync(RpPlanRequest q, CancellationToken ct = default)
    {
        var orig = await LoadAsync(q.Origin);
        var dest = await LoadAsync(q.Destination);
        var warn = new List<string>();
        var wd = nav.GetWind(q.Origin);
        var wa = nav.GetWind(q.Destination);
        if (wd is null) warn.Add("VIENTO_SALIDA_DESCONOCIDO");
        if (wa is null) warn.Add("VIENTO_LLEGADA_DESCONOCIDO");

        var dep = SelectRunway(orig, wd, q.Aircraft, q.TowKg, true, q.WetRunway);
        var arr = SelectRunway(dest, wa, q.Aircraft, q.LdwKg, false, q.WetRunway);

        // SID/STAR de la pista con menor desvío respecto al destino/origen
        var sid = orig.Sids.Where(p => p.RpRunway == dep.Ident && p.Legs.Count > 0)
            .MinBy(p => RpGeo.Nm(dep.Threshold, p.Legs[^1].Pos) + RpGeo.Nm(p.Legs[^1].Pos, arr.Threshold));
        var star = dest.Stars.Where(p => p.RpRunway == arr.Ident && p.Legs.Count > 0)
            .MinBy(p => RpGeo.Nm(dep.Threshold, p.Legs[0].Pos) + RpGeo.Nm(p.Legs[0].Pos, arr.Threshold));
        if (sid is null) warn.Add("SIN_SID");
        if (star is null) warn.Add("SIN_STAR");

        var app = BuildApproach(dest, arr, wa, q);
        if (!app.Published) warn.Add("APROXIMACION_SINTETICA_SIN_CONTROL_DE_TERRENO");

        var rwy = new RpLeg(dep.Ident, "RUNWAY", dep.Threshold.Lat, dep.Threshold.Lon, FlyBy: false);
        var start = sid?.Legs[^1] ?? rwy;
        var end = star?.Legs[0] ?? app.Legs[0];
        // Test 193: airways also when only one procedure exists.
        // SID only: A* from SID exit toward destination, accept a
        // fix within 25 NM of it. STAR only: reverse A* from STAR
        // entry toward origin (neighbors are symmetric next/prev),
        // then flip. Neither: no airway entry point, synthetic.
        List<RpLeg>? path = null;
        if (sid != null && star != null)
            path = await AirwayAsync(start, end, ct);
        else if (sid != null)
        {
            var destFix = new RpLeg(q.Destination, "AIRPORT",
                arr.Threshold.Lat, arr.Threshold.Lon);
            path = await AirwayAsync(start, destFix, ct, 25);
            if (path != null) warn.Add("AEROVIA_SIN_STAR");
        }
        else if (star != null)
        {
            var origFix = new RpLeg(q.Origin, "AIRPORT",
                dep.Threshold.Lat, dep.Threshold.Lon);
            var reversed = await AirwayAsync(end, origFix, ct, 25);
            if (reversed != null)
            {
                reversed.Reverse();
                path = reversed;
                warn.Add("AEROVIA_SIN_SID");
            }
        }

        List<RpLeg> middle;
        string?[] route;
        if (path != null)
        {
            middle = path.Skip(1).SkipLast(1).ToList();
            route = [sid?.Name, IcaoRoute(path), star?.Name];
        }
        else
        {
            middle = Synthetic(start, end);
            route = [sid?.Name, sid?.Legs[^1].Name, "DCT", star?.Legs[0].Name, star?.Name];
            warn.Add("ENRUTA_SINTETICA");
        }

        var legs = new List<RpLeg> { rwy };
        foreach (var l in (sid?.Legs ?? []).Concat(middle).Concat(star?.Legs ?? []).Concat(app.Legs))
            // Drop only a true duplicate (same fix repeated at a
            // procedure join), not a same-named fix elsewhere.
            if (legs[^1].Name != l.Name ||
                RpGeo.Nm(legs[^1].Pos, l.Pos) > 0.1)
                legs.Add(l);

        return new(q.Callsign, q.Origin, q.Destination, q.Alternate, q.EtdUtc, dep.Ident, arr.Ident,
            sid?.Name, star?.Name, string.Join(' ', route.Where(s => s != null)), legs, app, warn);
    }

    public async Task<(RpPlanRequest Request, RpFlightPlan? Plan, string? Error)[]> PlanFleetAsync(
        IEnumerable<RpPlanRequest> requests, CancellationToken ct = default)
    {
        using var gate = new SemaphoreSlim(4);
        async Task<(RpPlanRequest, RpFlightPlan?, string?)> One(RpPlanRequest q)
        {
            await gate.WaitAsync(ct);
            try { return (q, await PlanAsync(q, ct), null); }
            catch (Exception e) when (e is not OperationCanceledException) { return (q, null, e.Message); }
            finally { gate.Release(); }
        }
        return await Task.WhenAll(requests.Select(q => One(q)));
    }

    async Task<RpAirport> LoadAsync(string icao)
    {
        var task = _airports.GetOrAdd(icao,
            i => new(() => nav.GetAirportAsync(i, CancellationToken.None))).Value;
        try { return await task; }
        catch { _airports.TryRemove(icao, out _); throw; }
    }

    public static (double Head, double Cross) Components(RpRunway r, RpWind? w)
    {
        if (w is null) return (0, 0);
        var a = (w.FromTrueDeg - r.TrueHeading) * Math.PI / 180;
        return (w.SpeedKt * Math.Cos(a), Math.Abs(w.SpeedKt * Math.Sin(a)));
    }

    // Aproximación genérica, no sustituye tablas de rendimiento
    static double RequiredM(RpAircraftProfile ac, RpRunway r, double head, double kg, bool takeoff, bool wet)
    {
        var tail = Math.Max(0, -head);
        var elev = Math.Max(0, r.ElevationFt) / 1000;
        return takeoff
            ? ac.TakeoffDistM * Math.Pow(kg / ac.MtowKg, 2) * (1 + .07 * elev) * (1 + .03 * tail) * (wet ? 1.1 : 1)
            : ac.LandingDistM * (kg / ac.MlwKg) * (1 + .035 * elev) * (1 + .02 * tail) * (wet ? 1.35 : 1.15);
    }

    static RpRunway SelectRunway(RpAirport ap, RpWind? w, RpAircraftProfile ac, double kg, bool takeoff, bool wet) =>
        ap.Runways.Select(r => (r, c: Components(r, w)))
            .Where(x => -x.c.Head <= ac.MaxTailwindKt && x.c.Cross <= ac.MaxCrosswindKt
                        && x.r.LengthM >= RequiredM(ac, x.r, x.c.Head, kg, takeoff, wet))
            // Best headwind first (rounded, so 1 kt does not beat a
            // much calmer crosswind), then least crosswind, then
            // longest runway.
            .OrderByDescending(x => Math.Round(x.c.Head))
            .ThenBy(x => x.c.Cross).ThenByDescending(x => x.r.LengthM)
            .Select(x => x.r).FirstOrDefault()
        ?? throw new InvalidOperationException($"{ap.Icao}: ninguna pista válida para {ac.Type}");

    static RpApproachPlan BuildApproach(RpAirport ap, RpRunway r, RpWind? w, RpPlanRequest q)
    {
        var head = Components(r, w).Head;
        // Vapp additive: half the headwind component, 5-15 kt.
        var additive = Math.Clamp(head / 2, 5, 15);
        var vapp = (int)Math.Round(q.Aircraft.VrefKt * Math.Sqrt(q.LdwKg / q.Aircraft.MlwKg)
                                   + additive);
        var aim = Math.Clamp(r.LengthM * .15, 150, 300);
        var limit = Math.Min(900, r.LengthM / 3);
        // Touchdown ground speed: the additive is bled off in the
        // flare, so subtract the additive actually used, not a
        // fixed 5 kt (with 30 kt headwind the old roll was long).
        var gs = Math.Max(20, vapp - additive - head) * .514444;
        var roll = gs * 2 + gs * gs / (2 * (q.WetRunway ? 1.7 : 2.5));
        var margin = r.LengthM - aim - roll;

        var pub = ap.Approaches.Where(a => a.RpRunway == r.Ident && a.Final.Count > 0)
            .OrderBy(a => a.Name.StartsWith("ILS") ? 0 : 1).FirstOrDefault();
        if (pub != null)
            return new(pub.Name, true, vapp, null, null, aim, limit, roll, margin, pub.Final, pub.Missed);

        var alt = (int)Math.Ceiling((r.ElevationFt + 3000) / 100) * 100;
        var nm = (alt - r.ElevationFt - 50) / (Math.Tan(3 * Math.PI / 180) * 6076.12);
        var faf = RpGeo.Project(r.Threshold, r.TrueHeading + 180, nm);
        var miss = RpGeo.Project(r.Threshold, r.TrueHeading, 8);
        RpLeg[] final =
        [
            new("SYN_IF", "SYNTHETIC", faf.Lat, faf.Lon, alt, Math.Max(vapp + 20, 160),
                Restriction: "AT", Source: RpFixSource.Synthetic),
            new(r.Ident, "THRESHOLD", r.Threshold.Lat, r.Threshold.Lon, (int)r.ElevationFt + 50, vapp,
                false, "AT")
        ];
        RpLeg[] missed = [new("SYN_MA", "SYNTHETIC", miss.Lat, miss.Lon, alt, Source: RpFixSource.Synthetic)];
        return new("VISUAL_SINTETICA", false, vapp, alt, nm, aim, limit, roll, margin, final, missed);
    }

    /// <summary>Motivo de go-around, o null si se puede continuar.</summary>
    public static string? GoAroundReason(RpApproachPlan app, RpRunway r, RpAircraftProfile ac, double aglFt,
        bool runwayOccupied, RpWind? wind, double? touchdownM = null, bool reversersDeployed = false)
    {
        if (reversersDeployed) return null; // ya no se frustra
        if (touchdownM is double td)
        {
            if (td > app.TouchdownLimitM) return "TOMA_LARGA";
            if (r.LengthM - td < app.GroundRollM) return "FRENADA_INSUFICIENTE";
        }
        var (head, cross) = Components(r, wind);
        // ~30 s from the threshold at approach speed (Jon's rule):
        // 200 ft AGL on a 3-degree path is only ~14 s out, too
        // late to start the go-around decision.
        if (runwayOccupied && aglFt < 400) return "PISTA_OCUPADA";
        if (aglFt < 500 && (cross > ac.MaxCrosswindKt || -head > ac.MaxTailwindKt))
            return "VIENTO_FUERA_DE_LIMITES";
        return null;
    }

    // A* sobre aerovías reales; null si no hay conexión
    async Task<List<RpLeg>?> AirwayAsync(RpLeg start, RpLeg goal,
        CancellationToken ct, double goalRadiusNm = .5)
    {
        static string Key(RpLeg l) => $"{l.Name}|{l.Lat:F2}|{l.Lon:F2}";
        var open = new PriorityQueue<RpLeg, double>();
        open.Enqueue(start, 0);
        var cost = new Dictionary<string, double> { [Key(start)] = 0 };
        var prev = new Dictionary<string, RpLeg>();
        for (var n = 0; n < 3000 && open.TryDequeue(out var cur, out _); n++)
        {
            if (RpGeo.Nm(cur.Pos, goal.Pos) < goalRadiusNm)
            {
                var path = new List<RpLeg> { cur };
                while (prev.TryGetValue(Key(path[^1]), out var p)) path.Add(p);
                path.Reverse();
                return path;
            }
            foreach (var next in await nav.GetAirwayNeighborsAsync(cur, ct))
            {
                var g = cost[Key(cur)] + RpGeo.Nm(cur.Pos, next.Pos);
                if (cost.TryGetValue(Key(next), out var old) && old <= g) continue;
                cost[Key(next)] = g;
                prev[Key(next)] = cur;
                open.Enqueue(next, g + RpGeo.Nm(next.Pos, goal.Pos));
            }
        }
        return null;
    }

    static string IcaoRoute(List<RpLeg> p)
    {
        var parts = new List<string> { p[0].Name };
        for (var i = 1; i < p.Count; i++)
        {
            var via = p[i].Airway ?? "DCT";
            if (via != "DCT" && i + 1 < p.Count && p[i + 1].Airway == via) continue;
            parts.Add($"{via} {p[i].Name}");
        }
        return string.Join(' ', parts);
    }

    static List<RpLeg> Synthetic(RpLeg a, RpLeg b)
    {
        var total = RpGeo.Nm(a.Pos, b.Pos);
        var n = (int)(total / 80);
        return Enumerable.Range(1, n).Select(i =>
        {
            var p = RpGeo.Project(a.Pos, RpGeo.Bearing(a.Pos, b.Pos), total * i / (n + 1));
            return new RpLeg($"SYN{i:00}", "SYNTHETIC", p.Lat, p.Lon, Source: RpFixSource.Synthetic);
        }).ToList();
    }
}

public static class RpGeo
{
    const double R = 3440.065, D = Math.PI / 180;

    public static double Nm(RpGeoPoint a, RpGeoPoint b)
    {
        var h = Math.Pow(Math.Sin((b.Lat - a.Lat) * D / 2), 2) + Math.Cos(a.Lat * D)
            * Math.Cos(b.Lat * D) * Math.Pow(Math.Sin((b.Lon - a.Lon) * D / 2), 2);
        return 2 * R * Math.Asin(Math.Min(1, Math.Sqrt(h)));
    }

    public static double Bearing(RpGeoPoint a, RpGeoPoint b) => Math.Atan2(
        Math.Sin((b.Lon - a.Lon) * D) * Math.Cos(b.Lat * D),
        Math.Cos(a.Lat * D) * Math.Sin(b.Lat * D)
        - Math.Sin(a.Lat * D) * Math.Cos(b.Lat * D) * Math.Cos((b.Lon - a.Lon) * D)) / D;

    public static RpGeoPoint Project(RpGeoPoint p, double bearing, double nm)
    {
        var (lat, d, t) = (p.Lat * D, nm / R, bearing * D);
        var lat2 = Math.Asin(Math.Sin(lat) * Math.Cos(d) + Math.Cos(lat) * Math.Sin(d) * Math.Cos(t));
        var lon2 = p.Lon * D + Math.Atan2(Math.Sin(t) * Math.Sin(d) * Math.Cos(lat),
            Math.Cos(d) - Math.Sin(lat) * Math.Sin(lat2));
        return new(lat2 / D, (lon2 / D + 540) % 360 - 180);
    }
}
