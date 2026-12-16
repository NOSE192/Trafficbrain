using Microsoft.Extensions.Logging;

namespace TrafficBrain.AirportData;

/// <summary>
/// Build a taxi graph from Little Navmap taxi_path edges (the adjacency is
/// repaired and indexed later by PreparedTaxiGraph).
///
/// H4 fix: nodes now merge at snap distance (endpoint identity repair), and
/// node IDs are culture-invariant (InvariantCulture ensures the same string
/// for 41.2971 on every machine). Parking nodes are created explicitly, so
/// they all become P nodes.
/// </summary>
public sealed class TaxiGraphBuilder
{
    private readonly ILogger<TaxiGraphBuilder> _logger;

    public TaxiGraphBuilder(ILogger<TaxiGraphBuilder> logger)
    {
        _logger = logger;
    }

    public (Dictionary<string, TaxiNode> Nodes, List<TaxiEdge> Edges) BuildGraph(
        List<TaxiPathEdge> taxiPaths,
        List<Parking> parkings)
    {
        var allNodesById = new Dictionary<string, TaxiNode>();
        var spatialGrid = new SpatialGrid();
        var nodeIdByLocation = new Dictionary<string, string>();
        var edges = new List<TaxiEdge>();

        const double snapMeters = 2.0;

        void AddOrMergeNode(double latitude, double longitude, string? nodeType = null, int? parkingId = null)
        {
            var nearbyId = spatialGrid.FindNearby(latitude, longitude, snapMeters);
            if (nearbyId != null)
            {
                var existing = allNodesById[nearbyId];
                if (nodeType != null && TypePriority(nodeType) > TypePriority(existing.NodeType))
                    existing.NodeType = nodeType;
                if (parkingId.HasValue && !existing.ParkingId.HasValue)
                    existing.ParkingId = parkingId;
                return;
            }

            var newId = NodeId(latitude, longitude);
            if (allNodesById.ContainsKey(newId))
                return;

            var node = new TaxiNode
            {
                NodeId = newId,
                Latitude = latitude,
                Longitude = longitude,
                NodeType = nodeType ?? "N",
                ParkingId = parkingId
            };
            allNodesById[newId] = node;
            spatialGrid.Add(newId, latitude, longitude);
        }

        foreach (var parking in parkings)
            AddOrMergeNode(parking.Latitude, parking.Longitude, "P", parking.ParkingId);

        foreach (var path in taxiPaths)
        {
            AddOrMergeNode(path.StartLatitude, path.StartLongitude, path.StartType);
            AddOrMergeNode(path.EndLatitude, path.EndLongitude, path.EndType);

            var fromId = spatialGrid.FindNearby(path.StartLatitude, path.StartLongitude, snapMeters)
                         ?? NodeId(path.StartLatitude, path.StartLongitude);
            var toId = spatialGrid.FindNearby(path.EndLatitude, path.EndLongitude, snapMeters)
                       ?? NodeId(path.EndLatitude, path.EndLongitude);

            if (fromId == toId) continue;

            var dist = DistanceMeters(path.StartLatitude, path.StartLongitude,
                                      path.EndLatitude, path.EndLongitude);

            edges.Add(new TaxiEdge
            {
                FromNodeId = fromId,
                ToNodeId = toId,
                Distance = dist,
                PathType = path.Type,
                Surface = path.Surface
            });
        }

        _logger.LogInformation("Built taxi graph: {Nodes} nodes, {Edges} edges", allNodesById.Count, edges.Count);
        return (allNodesById, edges);
    }

    private static string NodeId(double latitude, double longitude) =>
        $"{latitude.ToString("F6", System.Globalization.CultureInfo.InvariantCulture)}," +
        $"{longitude.ToString("F6", System.Globalization.CultureInfo.InvariantCulture)}";

    private static double DistanceMeters(double lat1, double lon1, double lat2, double lon2)
    {
        var metersPerDegreeLon = 111320.0 * Math.Cos(lat1 * Math.PI / 180.0);
        var dx = (lon2 - lon1) * metersPerDegreeLon;
        var dy = (lat2 - lat1) * 111320.0;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static int TypePriority(string? nodeType) => nodeType switch
    {
        "HSND" => 4,
        "IHSND" => 3,
        "P" => 2,
        "N" => 1,
        _ => 0
    };

    private sealed class SpatialGrid
    {
        private readonly Dictionary<(long, long), List<string>> _grid = new();
        private readonly Dictionary<string, (double Lat, double Lon)> _positions = new();
        private const double CellSize = 10.0; // metres

        public void Add(string nodeId, double lat, double lon)
        {
            _positions[nodeId] = (lat, lon);
            var key = CellKey(lat, lon);
            if (!_grid.TryGetValue(key, out var bucket))
                _grid[key] = bucket = new List<string>();
            bucket.Add(nodeId);
        }

        public string? FindNearby(double lat, double lon, double radiusMeters)
        {
            var (cx, cy) = CellKey(lat, lon);
            for (var gx = cx - 1; gx <= cx + 1; gx++)
            for (var gy = cy - 1; gy <= cy + 1; gy++)
            {
                if (!_grid.TryGetValue((gx, gy), out var bucket)) continue;
                foreach (var id in bucket)
                {
                    var (nLat, nLon) = _positions[id];
                    if (DistanceMeters(lat, lon, nLat, nLon) <= radiusMeters)
                        return id;
                }
            }
            return null;
        }

        private static (long, long) CellKey(double lat, double lon)
        {
            var metersPerDegreeLon = 111320.0 * Math.Cos(lat * Math.PI / 180.0);
            var x = lon * metersPerDegreeLon;
            var y = lat * 111320.0;
            return ((long)Math.Floor(x / CellSize), (long)Math.Floor(y / CellSize));
        }
    }
}
