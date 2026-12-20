using Microsoft.Extensions.Logging;

namespace TrafficBrain.AirportData;

/// <summary>
/// A* pathfinder for taxi routes.
///
/// H4 fix: the old version built adjacency only in the From -> To direction,
/// so the graph was cut in half wherever the DB segment direction
/// happened to point the other way. That, plus node identity based on exact coordinates,
/// is what fragmented LEBL into disconnected components.
///
/// The graph is now prepared once (see <see cref="PreparedTaxiGraph"/>):
///   1. Nodes closer than a snap radius are merged (endpoint identity repair).
///   2. Taxi edges are treated as undirected geometry. Little Navmap
///      taxi_path segments have no direction; if the graph builder later
///      encodes genuine one-way taxiways, pass respectEdgeDirection: true.
///   3. Runway edges are excluded from taxi routing, so A* cannot use the
///      runway as a shortcut. Route to a hold-short (HSND) node instead.
///   4. Remaining disconnected components are bridged with the shortest
///      synthetic connector up to a maximum gap (parking aprons legitimately
///      need a connector from the stand centre to the nearest taxiway node).
///      Bridges carry a cost penalty and are logged, so bad data is visible
///      instead of silently producing routes across grass.
/// </summary>
public sealed class TaxiPathfinder
{
    private readonly ILogger<TaxiPathfinder> _logger;

    public TaxiPathfinder(ILogger<TaxiPathfinder> logger)
    {
        _logger = logger;
    }

    /// <summary>Prepare (repair + index) the graph once, then route many times.</summary>
    public PreparedTaxiGraph Prepare(
        Dictionary<string, TaxiNode> nodes,
        List<TaxiEdge> edges,
        double snapMeters = 2.0,
        double maxBridgeMeters = 75.0,
        bool respectEdgeDirection = false,
        bool includeRunwayEdges = false)
        => PreparedTaxiGraph.Prepare(nodes, edges, _logger, snapMeters, maxBridgeMeters,
                                     respectEdgeDirection, includeRunwayEdges);

    /// <summary>
    /// Compatibility entry point used by the existing tests. This rebuilds and
    /// repairs the graph on every call; production code should keep a
    /// <see cref="PreparedTaxiGraph"/> and call FindPath on it instead.
    /// </summary>
    public List<string>? FindPath(
        Dictionary<string, TaxiNode> nodes,
        List<TaxiEdge> edges,
        string startNodeId,
        string endNodeId)
        => Prepare(nodes, edges).FindPath(startNodeId, endNodeId);
}

/// <summary>
/// Repaired, indexed taxi graph. Build once per airport; A* queries are then
/// cheap enough to run for many aircraft.
/// </summary>
public sealed class PreparedTaxiGraph
{
    private readonly Dictionary<string, TaxiNode> _nodes;
    private readonly Dictionary<string, string> _canonicalOf;
    private readonly Dictionary<string, List<(string To, double Cost, string? Name, double Width)>> _adjacency;
    private readonly ILogger? _logger;

    public int NodeCount => _nodes.Count;
    public int MergedNodeCount { get; }
    public int ComponentCount { get; }
    public int BridgeCount { get; }
    public int RunwayEdgesSkipped { get; }

    /// <summary>Canonical nodes (after merging near-coincident endpoints).</summary>
    public IReadOnlyCollection<TaxiNode> Nodes => _nodes.Values;

    private PreparedTaxiGraph(
        Dictionary<string, TaxiNode> nodes,
        Dictionary<string, string> canonicalOf,
        Dictionary<string, List<(string To, double Cost, string? Name, double Width)>> adjacency,
        ILogger? logger,
        int mergedNodeCount,
        int componentCount,
        int bridgeCount,
        int runwayEdgesSkipped)
    {
        _nodes = nodes;
        _canonicalOf = canonicalOf;
        _adjacency = adjacency;
        _logger = logger;
        MergedNodeCount = mergedNodeCount;
        ComponentCount = componentCount;
        BridgeCount = bridgeCount;
        RunwayEdgesSkipped = runwayEdgesSkipped;
    }

    public static PreparedTaxiGraph Prepare(
        Dictionary<string, TaxiNode> nodes,
        List<TaxiEdge> edges,
        ILogger? logger = null,
        double snapMeters = 2.0,
        double maxBridgeMeters = 75.0,
        bool respectEdgeDirection = false,
        bool includeRunwayEdges = false)
    {
        if (nodes.Count == 0)
        {
            return new PreparedTaxiGraph(
                new Dictionary<string, TaxiNode>(),
                new Dictionary<string, string>(),
                new Dictionary<string, List<(string, double, string?, double)>>(),
                logger, 0, 0, 0, 0);
        }

        var nodeList = nodes.Values.ToList();
        var lat0 = nodeList.Average(n => n.Latitude);
        var metersPerDegreeLon = 111320.0 * Math.Cos(lat0 * Math.PI / 180.0);
        (double X, double Y) ToMeters(TaxiNode n) =>
            (n.Longitude * metersPerDegreeLon, n.Latitude * 111320.0);

        // ---- 1. Merge near-coincident nodes (endpoint identity repair) ----
        var unionFind = new UnionFind(nodeList.Count);
        var cell = Math.Max(0.5, snapMeters);
        var grid = new Dictionary<(long, long), List<int>>();

        for (var i = 0; i < nodeList.Count; i++)
        {
            var (x, y) = ToMeters(nodeList[i]);
            var cx = (long)Math.Floor(x / cell);
            var cy = (long)Math.Floor(y / cell);

            for (var gx = cx - 1; gx <= cx + 1; gx++)
            for (var gy = cy - 1; gy <= cy + 1; gy++)
            {
                if (!grid.TryGetValue((gx, gy), out var bucket)) continue;
                foreach (var j in bucket)
                {
                    var (ox, oy) = ToMeters(nodeList[j]);
                    var dx = x - ox;
                    var dy = y - oy;
                    if (dx * dx + dy * dy <= snapMeters * snapMeters)
                        unionFind.Union(i, j);
                }
            }

            if (!grid.TryGetValue((cx, cy), out var own))
                grid[(cx, cy)] = own = new List<int>();
            own.Add(i);
        }

        var groups = new Dictionary<int, List<int>>();
        for (var i = 0; i < nodeList.Count; i++)
        {
            var root = unionFind.Find(i);
            if (!groups.TryGetValue(root, out var members))
                groups[root] = members = new List<int>();
            members.Add(i);
        }

        var canonicalNodes = new Dictionary<string, TaxiNode>();
        var canonicalOf = new Dictionary<string, string>(nodeList.Count);

        foreach (var members in groups.Values)
        {
            var representative = members
                .Select(i => nodeList[i])
                .OrderByDescending(n => TypePriority(n.NodeType))
                .First();

            var canonical = new TaxiNode
            {
                NodeId = representative.NodeId,
                Latitude = members.Average(i => nodeList[i].Latitude),
                Longitude = members.Average(i => nodeList[i].Longitude),
                NodeType = representative.NodeType,
                ParkingId = members.Select(i => nodeList[i].ParkingId)
                                   .FirstOrDefault(id => id.HasValue)
            };

            canonicalNodes[canonical.NodeId] = canonical;
            foreach (var i in members)
                canonicalOf[nodeList[i].NodeId] = canonical.NodeId;
        }

        var mergedCount = nodeList.Count - canonicalNodes.Count;

        // ---- 2. Adjacency (undirected taxi geometry, no runway edges) ----
        var adjacency = new Dictionary<string, List<(string To, double Cost, string? Name, double Width)>>();
        void AddArc(string from, string to, double cost, string? name = null,
                    double width = 0)
        {
            if (!adjacency.TryGetValue(from, out var list))
                adjacency[from] = list =
                    new List<(string, double, string?, double)>();
            list.Add((to, cost, name, width));
        }

        var runwayEdgesSkipped = 0;
        var missingEndpoints = 0;

        foreach (var edge in edges)
        {
            if (!canonicalOf.TryGetValue(edge.FromNodeId, out var from) ||
                !canonicalOf.TryGetValue(edge.ToNodeId, out var to))
            {
                missingEndpoints++;
                continue;
            }

            if (from == to) continue;

            var isRunway = edge.PathType != null &&
                edge.PathType.Contains("RUNWAY", StringComparison.OrdinalIgnoreCase);
            if (isRunway && !includeRunwayEdges)
            {
                runwayEdgesSkipped++;
                continue;
            }

            var cost = edge.Distance > 0.1
                ? edge.Distance
                : DistanceMeters(canonicalNodes[from], canonicalNodes[to]);
            if (cost < 0.1) cost = 0.1;
            // Coherent taxi routing like real ATC: prefer named
            // taxiways (taxi_path.name from Little Navmap), penalise
            // unnamed apron/path segments so the route follows the
            // streets it should instead of cutting across aprons.
            var name = string.IsNullOrWhiteSpace(edge.Name) ? null : edge.Name.Trim();
            if (name == null) cost *= 1.5;
            if (isRunway) cost *= 10.0; // never taxi on a runway
            if (edge.PathType != null &&
                edge.PathType.Contains("PATH", StringComparison.OrdinalIgnoreCase))
                cost *= 1.05;

            AddArc(from, to, cost, name, edge.Width);
            if (!respectEdgeDirection)
                AddArc(to, from, cost, name, edge.Width);
        }

        // ---- 3. Components + shortest-gap bridging ----
        var canonicalIds = canonicalNodes.Keys.ToList();
        var canonicalIndex = new Dictionary<string, int>(canonicalIds.Count);
        for (var i = 0; i < canonicalIds.Count; i++)
            canonicalIndex[canonicalIds[i]] = i;

        var componentOf = new UnionFind(canonicalIds.Count);
        foreach (var (from, arcs) in adjacency)
            foreach (var (to, _, _, _) in arcs)
                componentOf.Union(canonicalIndex[from], canonicalIndex[to]);

        int CountComponents() =>
            canonicalIds.Select(id => componentOf.Find(canonicalIndex[id])).Distinct().Count();

        var componentsBefore = CountComponents();
        var bridges = 0;

        while (CountComponents() > 1 && bridges < 500)
        {
            var bridge = FindShortestBridge(canonicalNodes, canonicalIds, canonicalIndex,
                                            componentOf, ToMeters, maxBridgeMeters);
            if (bridge == null) break;

            var (a, b, dist) = bridge.Value;
            var cost = dist * 3.0 + 10.0;
            AddArc(a, b, cost);
            AddArc(b, a, cost);
            componentOf.Union(canonicalIndex[a], canonicalIndex[b]);
            bridges++;

            logger?.LogWarning(
                "Taxi graph bridge: {From} ({FromType}) <-> {To} ({ToType}), gap {Gap:F1} m",
                a, canonicalNodes[a].NodeType, b, canonicalNodes[b].NodeType, dist);
        }

        var componentsAfter = CountComponents();

        logger?.LogInformation(
            "Taxi graph prepared: {RawNodes} raw nodes -> {Nodes} canonical " +
            "({Merged} merged within {Snap:F1} m), {Edges} edges, " +
            "{RunwaySkipped} runway edges skipped, {Missing} edges with missing endpoints, " +
            "components {Before} -> {After} after {Bridges} bridges (max gap {MaxGap:F0} m)",
            nodeList.Count, canonicalNodes.Count, mergedCount, snapMeters,
            edges.Count, runwayEdgesSkipped, missingEndpoints,
            componentsBefore, componentsAfter, bridges, maxBridgeMeters);

        if (componentsAfter > 1)
        {
            logger?.LogWarning(
                "Taxi graph still has {Components} disconnected components; " +
                "some parking/hold-short pairs will have no route.",
                componentsAfter);
        }

        return new PreparedTaxiGraph(canonicalNodes, canonicalOf, adjacency, logger,
                                     mergedCount, componentsAfter, bridges, runwayEdgesSkipped);
    }

    private static (string A, string B, double Dist)? FindShortestBridge(
        Dictionary<string, TaxiNode> nodes,
        List<string> ids,
        Dictionary<string, int> indexOf,
        UnionFind componentOf,
        Func<TaxiNode, (double X, double Y)> toMeters,
        double maxBridgeMeters)
    {
        var cell = Math.Max(1.0, maxBridgeMeters);
        var grid = new Dictionary<(long, long), List<string>>();
        var positions = new Dictionary<string, (double X, double Y)>(ids.Count);

        foreach (var id in ids)
        {
            var p = toMeters(nodes[id]);
            positions[id] = p;
            var key = ((long)Math.Floor(p.X / cell), (long)Math.Floor(p.Y / cell));
            if (!grid.TryGetValue(key, out var bucket))
                grid[key] = bucket = new List<string>();
            bucket.Add(id);
        }

        (string A, string B, double Dist)? best = null;

        foreach (var id in ids)
        {
            var (x, y) = positions[id];
            var cx = (long)Math.Floor(x / cell);
            var cy = (long)Math.Floor(y / cell);
            var myComponent = componentOf.Find(indexOf[id]);

            for (var gx = cx - 1; gx <= cx + 1; gx++)
            for (var gy = cy - 1; gy <= cy + 1; gy++)
            {
                if (!grid.TryGetValue((gx, gy), out var bucket)) continue;
                foreach (var other in bucket)
                {
                    if (other == id) continue;
                    if (componentOf.Find(indexOf[other]) == myComponent) continue;

                    var (ox, oy) = positions[other];
                    var dx = x - ox;
                    var dy = y - oy;
                    var dist = Math.Sqrt(dx * dx + dy * dy);

                    if (dist <= maxBridgeMeters && (best == null || dist < best.Value.Dist))
                        best = (id, other, dist);
                }
            }
        }

        return best;
    }

    private static int TypePriority(string? nodeType) => nodeType switch
    {
        "HSND" => 4,
        "IHSND" => 3,
        "P" => 2,
        "N" => 1,
        _ => 0
    };

    public string? CanonicalId(string nodeId) =>
        _canonicalOf.TryGetValue(nodeId, out var canonical) ? canonical : null;

    public bool TryGetNode(string nodeId, out TaxiNode node)
    {
        node = null!;
        var canonical = CanonicalId(nodeId);
        return canonical != null && _nodes.TryGetValue(canonical, out node!);
    }

    /// A* over the prepared graph. Returns canonical node ids.
    /// Size-aware: taxiways narrower than the aircraft's ICAO code
    /// needs are heavily penalised (an A380 does not taxi where an
    /// A320 does), and changing taxiway costs more for bigger
    /// aircraft, whose turns are wider and slower.
    public List<string>? FindPath(
        string startNodeId, string endNodeId,
        double minimumTaxiwayWidthMeters = 0,
        double taxiwayChangePenaltyMeters = 30.0)
    {
        var start = CanonicalId(startNodeId);
        var end = CanonicalId(endNodeId);

        if (start == null || end == null)
        {
            _logger?.LogWarning("Start or end node not found in graph: {Start} -> {End}",
                                startNodeId, endNodeId);
            return null;
        }

        if (start == end)
            return new List<string> { start };

        // State = (node, taxiway we arrived on): changing taxiway
        // costs extra, so routes stay on named streets like a real
        // ATC taxi clearance instead of zig-zagging.
        var openSet = new PriorityQueue<(string Node, string? Via), double>();
        var closedSet = new HashSet<(string, string?)>();
        var cameFrom = new Dictionary<(string, string?), (string, string?)>();
        var gScore = new Dictionary<(string, string?), double> { [(start, null)] = 0 };

        openSet.Enqueue((start, null), DistanceMeters(_nodes[start], _nodes[end]));

        while (openSet.Count > 0)
        {
            var current = openSet.Dequeue();
            if (!closedSet.Add(current)) continue;

            if (current.Node == end)
            {
                var path = new List<string> { current.Node };
                var state = current;
                while (cameFrom.TryGetValue(state, out var previous))
                {
                    state = previous;
                    path.Add(state.Item1);
                }
                path.Reverse();
                return path;
            }

            if (!_adjacency.TryGetValue(current.Node, out var arcs)) continue;

            foreach (var (neighbor, cost, name, width) in arcs)
            {
                if (!_nodes.ContainsKey(neighbor)) continue;
                var next = (neighbor, name);
                if (closedSet.Contains(next)) continue;

                var step = cost;
                if (current.Via != null && name != null &&
                    !string.Equals(current.Via, name, StringComparison.OrdinalIgnoreCase))
                    step += taxiwayChangePenaltyMeters;
                // Narrow taxiway for this size class: avoid unless
                // there is no other way. Width 0 means unknown data
                // (apron connectors), not a narrow taxiway.
                if (minimumTaxiwayWidthMeters > 0 && width > 0 &&
                    width < minimumTaxiwayWidthMeters)
                    step *= 2.0;

                // Sharp-turn penalty from the incoming direction:
                // routes should flow along taxiways, not take odd
                // bifurcations or near-U-turns to save a few metres.
                if (cameFrom.TryGetValue(current, out var previousState))
                {
                    var prev = _nodes[previousState.Item1];
                    var here = _nodes[current.Node];
                    var nextNode = _nodes[neighbor];
                    var inBearing = Math.Atan2(
                        here.Longitude - prev.Longitude,
                        here.Latitude - prev.Latitude);
                    var outBearing = Math.Atan2(
                        nextNode.Longitude - here.Longitude,
                        nextNode.Latitude - here.Latitude);
                    var turnDeg = Math.Abs(
                        (outBearing - inBearing) * 180.0 / Math.PI);
                    if (turnDeg > 180) turnDeg = 360 - turnDeg;
                    if (turnDeg > 120) step += 600.0;
                    else if (turnDeg > 75) step += 300.0;
                    else if (turnDeg > 45) step += 100.0;
                    else if (turnDeg > 45) step += 5.0;
                }

                var tentative = gScore[current] + step;
                if (!gScore.TryGetValue(next, out var known) || tentative < known)
                {
                    cameFrom[next] = current;
                    gScore[next] = tentative;
                    openSet.Enqueue(next,
                        tentative + DistanceMeters(_nodes[neighbor], _nodes[end]));
                }
            }
        }

        _logger?.LogWarning("No taxi path from {Start} to {End}", start, end);
        return null;
    }

    /// <summary>A* returning the nodes themselves, ready for SetTaxiPath.</summary>
    public List<TaxiNode>? FindPathNodes(
        string startNodeId, string endNodeId,
        double minimumTaxiwayWidthMeters = 0,
        double taxiwayChangePenaltyMeters = 30.0)
    {
        var ids = FindPath(startNodeId, endNodeId,
                           minimumTaxiwayWidthMeters,
                           taxiwayChangePenaltyMeters);
        return ids?.Select(id => _nodes[id]).ToList();
    }

    /// Taxiway names along a path, in order, like an ATC clearance.
    public List<string> RouteTaxiwayNames(List<TaxiNode> path)
    {
        var names = new List<string>();
        for (var i = 1; i < path.Count; i++)
        {
            if (!_adjacency.TryGetValue(path[i - 1].NodeId, out var arcs)) continue;
            var arc = arcs.FirstOrDefault(a => a.To == path[i].NodeId);
            if (arc.Name != null &&
                (names.Count == 0 || names[^1] != arc.Name))
                names.Add(arc.Name);
        }
        return names;
    }

    public static double DistanceMeters(TaxiNode from, TaxiNode to)
        => DistanceMeters(from.Latitude, from.Longitude, to.Latitude, to.Longitude);

    public static double DistanceMeters(double lat1, double lon1, double lat2, double lon2)
    {
        var metersPerDegreeLon = 111320.0 * Math.Cos(lat1 * Math.PI / 180.0);
        var dx = (lon2 - lon1) * metersPerDegreeLon;
        var dy = (lat2 - lat1) * 111320.0;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private sealed class UnionFind
    {
        private readonly int[] _parent;

        public UnionFind(int count)
        {
            _parent = new int[count];
            for (var i = 0; i < count; i++) _parent[i] = i;
        }

        public int Find(int x)
        {
            while (_parent[x] != x)
            {
                _parent[x] = _parent[_parent[x]];
                x = _parent[x];
            }
            return x;
        }

        public void Union(int a, int b)
        {
            var ra = Find(a);
            var rb = Find(b);
            if (ra != rb) _parent[rb] = ra;
        }
    }
}
