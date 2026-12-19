using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace TrafficBrain.AirportData;

/// A published en-route fix reached via an airway segment, with the
/// segment's published altitude band when the navdata carries it.
public sealed record NavRoutePoint(
    string Ident, double Latitude, double Longitude,
    string? ViaAirway, int? MinimumAltitudeFt, int? MaximumAltitudeFt);

public sealed record ProcedureLegPoint(
    string Ident, double Latitude, double Longitude,
    int? AltitudeConstraintFt, int? MinimumAltitudeFt,
    int? SpeedLimitKts, bool FlyBy);

/// A SID, STAR or approach procedure as stored in the Little Navmap
/// databases (approach table: suffix D = SID, A = STAR).
public sealed record NavProcedure(
    string Name, string Kind, string? RunwayName,
    IReadOnlyList<ProcedureLegPoint> Legs);

public sealed record NavDataStats(
    string Source, int Waypoints, int Airways, int Procedures);

/// <summary>
/// Reads real navigation data from the Little Navmap SQLite databases:
/// waypoints, airways (with direction and altitude bands) and
/// SID/STAR/approach procedures with leg constraints.
///
/// Two databases sit side by side in little_navmap_db:
/// little_navmap_msfs24.sqlite (compiled from the simulator scenery)
/// and little_navmap_navigraph.sqlite (Navigraph navdata, bundled
/// cycle or updated by the FMS Data Manager). Following Little
/// Navmap's own recommended mode, navaids/airways/procedures prefer
/// the Navigraph database and fall back to the simulator database.
/// Schema: atools create_nav_schema.sql / create_ap_schema.sql
/// (waypoint, airway, approach, approach_leg, runway_end).
///
/// Everything is defensive: a missing file, table or column returns
/// empty and logs why, so the flight-plan engine can fall back to
/// synthetic fixes instead of the app failing to start.
/// </summary>
public sealed class NavDataRepository
{
    private readonly string _simDbPath;
    private readonly string _navigraphDbPath;
    private readonly ILogger<NavDataRepository> _logger;

    public NavDataRepository(string simDbPath, ILogger<NavDataRepository> logger)
    {
        _simDbPath = simDbPath;
        var directory = Path.GetDirectoryName(simDbPath) ?? "";
        _navigraphDbPath = Path.Combine(
            directory, "little_navmap_navigraph.sqlite");
        _logger = logger;
    }

    private static SqliteConnection Open(string path)
    {
        var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly
        }.ToString());
        conn.Open();
        return conn;
    }

    private static bool HasTable(SqliteConnection conn, string table)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=@t";
        cmd.Parameters.AddWithValue("@t", table);
        return Convert.ToInt32(cmd.ExecuteScalar()) > 0;
    }

    private static int Count(SqliteConnection conn, string table)
    {
        if (!HasTable(conn, table)) return 0;
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM {table}";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    /// What navdata is actually on this machine, per database. Logged
    /// at startup so a missing/empty Navigraph DB is visible instead
    /// of silently planning on synthetic fixes.
    public List<NavDataStats> GetStats()
    {
        var stats = new List<NavDataStats>();
        foreach (var (label, path) in new[]
                 {
                     ("MSFS24", _simDbPath),
                     ("Navigraph", _navigraphDbPath)
                 })
        {
            try
            {
                if (!File.Exists(path))
                {
                    _logger.LogWarning(
                        "Navdata {Source} DB not found: {Path}", label, path);
                    stats.Add(new NavDataStats(label, 0, 0, 0));
                    continue;
                }
                using var conn = Open(path);
                var entry = new NavDataStats(
                    label, Count(conn, "waypoint"),
                    Count(conn, "airway"), Count(conn, "approach"));
                stats.Add(entry);
                _logger.LogInformation(
                    "Navdata {Source}: {Waypoints} waypoints, " +
                    "{Airways} airway segments, {Procedures} procedures",
                    entry.Source, entry.Waypoints, entry.Airways,
                    entry.Procedures);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Navdata {Source} stats failed", label);
                stats.Add(new NavDataStats(label, 0, 0, 0));
            }
        }
        return stats;
    }

    /// Databases in preference order for navaids/airways/procedures.
    private IEnumerable<string> PreferredPaths()
    {
        if (File.Exists(_navigraphDbPath)) yield return _navigraphDbPath;
        if (File.Exists(_simDbPath)) yield return _simDbPath;
    }

    /// Real runway designator ("06R") for a threshold, matched by
    /// coordinates against runway_end, instead of the internal RWY{id}
    /// label the taxi graph uses.
    public string? FindRunwayEndName(
        string airportIdent, double thresholdLat, double thresholdLon)
    {
        foreach (var path in PreferredPaths())
        {
            try
            {
                using var conn = Open(path);
                if (!HasTable(conn, "runway_end") ||
                    !HasTable(conn, "runway") ||
                    !HasTable(conn, "airport"))
                    continue;
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    SELECT re.name, re.laty, re.lonx
                    FROM runway_end re
                    JOIN runway r ON r.primary_end_id = re.runway_end_id
                                  OR r.secondary_end_id = re.runway_end_id
                    JOIN airport a ON a.airport_id = r.airport_id
                    WHERE a.ident = @ident OR a.icao = @ident";
                cmd.Parameters.AddWithValue("@ident", airportIdent);
                using var reader = cmd.ExecuteReader();
                string? best = null;
                var bestDistance = double.MaxValue;
                while (reader.Read())
                {
                    if (reader.IsDBNull(0)) continue;
                    var distance = DistanceMeters(
                        thresholdLat, thresholdLon,
                        reader.GetDouble(1), reader.GetDouble(2));
                    if (distance < bestDistance)
                    {
                        bestDistance = distance;
                        best = reader.GetString(0);
                    }
                }
                if (best != null && bestDistance < 1500)
                    return best;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex, "Runway end lookup failed for {Ident}", airportIdent);
            }
        }
        return null;
    }

    /// SID/STAR/approach procedures for an airport, with leg fixes,
    /// altitude constraints and speed limits. Legs without usable
    /// coordinates (heading-only legs) are skipped; a procedure needs
    /// at least two usable legs to be returned.
    public List<NavProcedure> GetProcedures(string airportIdent)
    {
        foreach (var path in PreferredPaths())
        {
            try
            {
                using var conn = Open(path);
                if (!HasTable(conn, "approach") ||
                    !HasTable(conn, "approach_leg"))
                    continue;

                var procedures = new List<NavProcedure>();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    SELECT approach_id, type, suffix, fix_ident,
                           runway_name, arinc_name
                    FROM approach
                    WHERE airport_ident = @ident
                       OR airport_id IN (SELECT airport_id FROM airport
                                         WHERE ident = @ident
                                            OR icao = @ident)";
                cmd.Parameters.AddWithValue("@ident", airportIdent);

                var headers = new List<(int Id, string Kind, string Name,
                                        string? Runway)>();
                using (var reader = cmd.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        var type = GetString(reader, 1) ?? "";
                        var suffix = GetString(reader, 2) ?? "";
                        var kind = suffix == "D" ? "SID"
                            : suffix == "A" ? "STAR"
                            : type.ToUpperInvariant();
                        var name = GetString(reader, 3) ??
                                   GetString(reader, 5) ?? kind;
                        headers.Add((reader.GetInt32(0), kind, name,
                                     GetString(reader, 4)));
                    }
                }

                foreach (var header in headers)
                {
                    var legs = new List<ProcedureLegPoint>();
                    using var legCmd = conn.CreateCommand();
                    legCmd.CommandText = @"
                        SELECT fix_ident, fix_laty, fix_lonx,
                               altitude1, altitude2, speed_limit,
                               is_flyover
                        FROM approach_leg
                        WHERE approach_id = @id AND is_missed = 0
                        ORDER BY approach_leg_id";
                    legCmd.Parameters.AddWithValue("@id", header.Id);
                    using var legReader = legCmd.ExecuteReader();
                    while (legReader.Read())
                    {
                        var ident = GetString(legReader, 0);
                        if (string.IsNullOrWhiteSpace(ident) ||
                            legReader.IsDBNull(1) || legReader.IsDBNull(2))
                            continue;
                        var lat = legReader.GetDouble(1);
                        var lon = legReader.GetDouble(2);
                        if (Math.Abs(lat) < 0.001 && Math.Abs(lon) < 0.001)
                            continue;
                        legs.Add(new ProcedureLegPoint(
                            ident, lat, lon,
                            GetNullableInt(legReader, 3),
                            GetNullableInt(legReader, 4),
                            GetNullableInt(legReader, 5),
                            GetNullableInt(legReader, 6) != 1));
                    }
                    if (legs.Count >= 2)
                        procedures.Add(new NavProcedure(
                            header.Name, header.Kind, header.Runway, legs));
                }

                if (procedures.Count > 0)
                {
                    _logger.LogInformation(
                        "Navdata procedures {Ident}: {Sids} SID, " +
                        "{Stars} STAR, {Apps} approaches",
                        airportIdent,
                        procedures.Count(p => p.Kind == "SID"),
                        procedures.Count(p => p.Kind == "STAR"),
                        procedures.Count(p => p.Kind != "SID" &&
                                              p.Kind != "STAR"));
                    return procedures;
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex, "Procedure lookup failed for {Ident}", airportIdent);
            }
        }
        return new List<NavProcedure>();
    }

    /// Route over published airways between two points: A* over the
    /// airway graph in a corridor bounding box, respecting segment
    /// direction and preferring segments whose altitude band contains
    /// the cruise level (jet airways above FL245). Returns the fixes
    /// in order with the airway used to reach each, or empty when no
    /// airway route exists in the loaded navdata.
    public List<NavRoutePoint> FindAirwayRoute(
        double originLat, double originLon,
        double destinationLat, double destinationLon,
        double cruiseAltitudeFt)
    {
        foreach (var path in PreferredPaths())
        {
            try
            {
                var route = FindAirwayRouteInDb(
                    path, originLat, originLon,
                    destinationLat, destinationLon, cruiseAltitudeFt);
                if (route.Count > 0)
                {
                    _logger.LogInformation(
                        "Airway route: {Fixes} fixes via {Airways}",
                        route.Count,
                        string.Join(", ", route
                            .Select(r => r.ViaAirway)
                            .Where(a => a != null).Distinct()));
                    return route;
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Airway route search failed");
            }
        }
        return new List<NavRoutePoint>();
    }

    private List<NavRoutePoint> FindAirwayRouteInDb(
        string path, double originLat, double originLon,
        double destinationLat, double destinationLon,
        double cruiseAltitudeFt)
    {
        using var conn = Open(path);
        if (!HasTable(conn, "airway") || !HasTable(conn, "waypoint"))
            return new List<NavRoutePoint>();

        // Corridor bounding box around the sector, widened so the
        // route can bend onto airways instead of the direct line.
        var latPad = 2.0 + Math.Abs(destinationLat - originLat) * 0.25;
        var lonPad = 2.0 + Math.Abs(destinationLon - originLon) * 0.25;
        var minLat = Math.Min(originLat, destinationLat) - latPad;
        var maxLat = Math.Max(originLat, destinationLat) + latPad;
        var minLon = Math.Min(originLon, destinationLon) - lonPad;
        var maxLon = Math.Max(originLon, destinationLon) + lonPad;

        var fixes = new Dictionary<int, (string Ident, double Lat, double Lon)>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
                SELECT waypoint_id, ident, laty, lonx FROM waypoint
                WHERE laty BETWEEN @minLat AND @maxLat
                  AND lonx BETWEEN @minLon AND @maxLon
                  AND (num_jet_airway > 0 OR num_victor_airway > 0)";
            cmd.Parameters.AddWithValue("@minLat", minLat);
            cmd.Parameters.AddWithValue("@maxLat", maxLat);
            cmd.Parameters.AddWithValue("@minLon", minLon);
            cmd.Parameters.AddWithValue("@maxLon", maxLon);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                fixes[reader.GetInt32(0)] = (
                    reader.GetString(1), reader.GetDouble(2),
                    reader.GetDouble(3));
        }
        if (fixes.Count == 0) return new List<NavRoutePoint>();

        var edges = new Dictionary<int, List<AirwayEdge>>();
        void AddEdge(int from, AirwayEdge edge)
        {
            if (!edges.TryGetValue(from, out var list))
                edges[from] = list = new List<AirwayEdge>();
            list.Add(edge);
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
                SELECT airway_name, airway_type, from_waypoint_id,
                       to_waypoint_id, direction,
                       minimum_altitude, maximum_altitude,
                       from_laty, from_lonx, to_laty, to_lonx
                FROM airway
                WHERE from_laty BETWEEN @minLat AND @maxLat
                  AND from_lonx BETWEEN @minLon AND @maxLon
                  AND to_laty BETWEEN @minLat AND @maxLat
                  AND to_lonx BETWEEN @minLon AND @maxLon";
            cmd.Parameters.AddWithValue("@minLat", minLat);
            cmd.Parameters.AddWithValue("@maxLat", maxLat);
            cmd.Parameters.AddWithValue("@minLon", minLon);
            cmd.Parameters.AddWithValue("@maxLon", maxLon);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var fromId = reader.GetInt32(2);
                var toId = reader.GetInt32(3);
                if (!fixes.ContainsKey(fromId) || !fixes.ContainsKey(toId))
                    continue;
                var name = reader.GetString(0);
                var type = GetString(reader, 1) ?? "";
                var direction = GetString(reader, 4) ?? "N";
                var minAlt = GetNullableInt(reader, 5);
                var maxAlt = GetNullableInt(reader, 6);
                var length = DistanceMeters(
                    reader.GetDouble(7), reader.GetDouble(8),
                    reader.GetDouble(9), reader.GetDouble(10));
                var cost = length;
                // Prefer the altitude band that contains cruise, and
                // jet airways at jet levels.
                if (minAlt is { } lo && cruiseAltitudeFt < lo) cost *= 1.5;
                if (maxAlt is { } hi && hi > 0 && cruiseAltitudeFt > hi)
                    cost *= 1.5;
                if (cruiseAltitudeFt > 24500 && type == "V") cost *= 1.3;
                if (direction != "B")
                    AddEdge(fromId, new AirwayEdge(
                        toId, name, cost, minAlt, maxAlt));
                if (direction != "F")
                    AddEdge(toId, new AirwayEdge(
                        fromId, name, cost, minAlt, maxAlt));
            }
        }
        if (edges.Count == 0) return new List<NavRoutePoint>();

        // A* from every fix near the origin to any fix near the
        // destination, with the direct distance to the destination as
        // the heuristic and the entry/exit detours in the cost.
        var goalRadiusMeters = 140000.0;
        var open = new PriorityQueue<int, double>();
        var cameFrom = new Dictionary<int, (int Previous, AirwayEdge Edge)>();
        var costSoFar = new Dictionary<int, double>();
        foreach (var (id, fix) in fixes)
        {
            var entry = DistanceMeters(
                originLat, originLon, fix.Lat, fix.Lon);
            if (entry > goalRadiusMeters || !edges.ContainsKey(id))
                continue;
            costSoFar[id] = entry;
            open.Enqueue(id, entry + DistanceMeters(
                fix.Lat, fix.Lon, destinationLat, destinationLon));
        }

        int? goal = null;
        var goalCost = double.MaxValue;
        while (open.TryDequeue(out var current, out _))
        {
            var currentCost = costSoFar[current];
            if (currentCost >= goalCost) continue;
            var fix = fixes[current];
            var exit = DistanceMeters(
                fix.Lat, fix.Lon, destinationLat, destinationLon);
            if (exit <= goalRadiusMeters &&
                currentCost + exit < goalCost)
            {
                goal = current;
                goalCost = currentCost + exit;
            }
            if (!edges.TryGetValue(current, out var outgoing)) continue;
            foreach (var edge in outgoing)
            {
                var nextCost = currentCost + edge.CostMeters;
                if (costSoFar.TryGetValue(edge.ToId, out var known) &&
                    known <= nextCost)
                    continue;
                costSoFar[edge.ToId] = nextCost;
                cameFrom[edge.ToId] = (current, edge);
                var nextFix = fixes[edge.ToId];
                open.Enqueue(edge.ToId, nextCost + DistanceMeters(
                    nextFix.Lat, nextFix.Lon,
                    destinationLat, destinationLon));
            }
        }
        if (goal == null) return new List<NavRoutePoint>();

        var reversed = new List<NavRoutePoint>();
        var node = goal.Value;
        while (cameFrom.TryGetValue(node, out var step))
        {
            var fix = fixes[node];
            reversed.Add(new NavRoutePoint(
                fix.Ident, fix.Lat, fix.Lon, step.Edge.AirwayName,
                step.Edge.MinimumAltitudeFt, step.Edge.MaximumAltitudeFt));
            node = step.Previous;
        }
        var first = fixes[node];
        reversed.Add(new NavRoutePoint(
            first.Ident, first.Lat, first.Lon, null, null, null));
        reversed.Reverse();
        return reversed;
    }

    private sealed record AirwayEdge(
        int ToId, string AirwayName, double CostMeters,
        int? MinimumAltitudeFt, int? MaximumAltitudeFt);

    private static double DistanceMeters(
        double lat1, double lon1, double lat2, double lon2)
    {
        var dLat = (lat2 - lat1) * Math.PI / 180;
        var dLon = (lon2 - lon1) * Math.PI / 180;
        var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                Math.Cos(lat1 * Math.PI / 180) *
                Math.Cos(lat2 * Math.PI / 180) *
                Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        return 6371000 * 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
    }

    private static string? GetString(SqliteDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static int? GetNullableInt(SqliteDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal)
            ? null
            : Convert.ToInt32(reader.GetValue(ordinal));
}
