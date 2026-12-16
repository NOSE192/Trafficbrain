using Microsoft.Extensions.Logging;
using TrafficBrain.AirportData;

namespace TrafficBrain.SimInterface;

/// <summary>
/// H4: Test manager for taxi pathfinding.
/// Spawns aircraft at parking, taxis to runway, then back to parking.
/// </summary>
public sealed class TaxiTestManager
{
    private readonly ILogger<TaxiTestManager> _logger;
    private readonly AirportDataRepository _airportRepo;
    private readonly TaxiGraphBuilder _graphBuilder;
    private readonly TaxiPathfinder _pathfinder;
    private readonly TaxiController _taxiController;
    
    private Dictionary<string, TaxiNode>? _taxiNodes;
    private List<TaxiEdge>? _taxiEdges;
    private List<Parking>? _parkings;
    private Parking? _testParking;
    private TaxiNode? _testRunwayNode;
    
    public TaxiTestManager(
        ILogger<TaxiTestManager> logger,
        AirportDataRepository airportRepo,
        TaxiGraphBuilder graphBuilder,
        TaxiPathfinder pathfinder,
        TaxiController taxiController)
    {
        _logger = logger;
        _airportRepo = airportRepo;
        _graphBuilder = graphBuilder;
        _pathfinder = pathfinder;
        _taxiController = taxiController;
    }
    
    /// <summary>
    /// Load airport data and build taxi graph.
    /// </summary>
    public void LoadAirport(string airportIdent)
    {
        _logger.LogInformation("Loading airport data for {Airport}", airportIdent);
        
        var airport = _airportRepo.GetAirport(airportIdent);
        if (airport == null)
        {
            _logger.LogError("Airport {Airport} not found in database", airportIdent);
            return;
        }
        
        _logger.LogInformation("Found airport: {Name} ({Ident}), {Gates} gates, {TaxiPaths} taxi paths",
            airport.Name, airport.Ident, airport.NumParkingGate, airport.NumTaxiPath);
        
        // Load taxi paths
        var taxiPaths = _airportRepo.GetTaxiPaths(airport.AirportId);
        _logger.LogInformation("Loaded {Count} taxi path edges", taxiPaths.Count);
        
        // Load parkings
        _parkings = _airportRepo.GetParkings(airport.AirportId);
        _logger.LogInformation("Loaded {Count} parking spots", _parkings.Count);
        
        // Build graph
        (_taxiNodes, _taxiEdges) = _graphBuilder.BuildGraph(taxiPaths, _parkings);
        _logger.LogInformation("Built taxi graph: {Nodes} nodes, {Edges} edges", _taxiNodes.Count, _taxiEdges.Count);
        
        // Find a suitable test parking (gate with jetway)
        _testParking = _parkings.FirstOrDefault(p => p.Type == "GM" && p.HasJetway);
        if (_testParking == null)
        {
            // Fallback to any gate
            _testParking = _parkings.FirstOrDefault(p => p.Type.StartsWith("G"));
        }
        
        if (_testParking != null)
        {
            _logger.LogInformation("Selected test parking: {Name} at ({Lat:F6}, {Lon:F6})",
                _testParking.Name, _testParking.Latitude, _testParking.Longitude);
        }
        
        // Find a runway node (node type RUNWAY)
        _testRunwayNode = _taxiNodes.Values.FirstOrDefault(n => n.NodeType == "RUNWAY");
        if (_testRunwayNode != null)
        {
            _logger.LogInformation("Selected test runway node: {NodeId} at ({Lat:F6}, {Lon:F6})",
                _testRunwayNode.NodeId, _testRunwayNode.Latitude, _testRunwayNode.Longitude);
        }
    }
    
    /// <summary>
    /// Get spawn position (at test parking).
    /// </summary>
    public (double Latitude, double Longitude, double Heading)? GetSpawnPosition()
    {
        if (_testParking == null)
        {
            _logger.LogWarning("No test parking available");
            return null;
        }
        
        return (_testParking.Latitude, _testParking.Longitude, _testParking.Heading);
    }
    
    /// <summary>
    /// Calculate path from parking to runway.
    /// </summary>
    public bool CalculatePathToRunway()
    {
        if (_taxiNodes == null || _testParking == null || _testRunwayNode == null)
        {
            _logger.LogWarning("Cannot calculate path: missing data");
            return false;
        }
        
        // Find parking node (node nearest to parking position)
        var parkingNode = _taxiNodes.Values
            .Where(n => n.ParkingId == _testParking.ParkingId)
            .FirstOrDefault();
        
        if (parkingNode == null)
        {
            // Find closest node to parking
            parkingNode = _taxiNodes.Values
                .OrderBy(n => Distance(n.Latitude, n.Longitude, _testParking.Latitude, _testParking.Longitude))
                .First();
            
            _logger.LogInformation("Using nearest node to parking: {NodeId}, distance: {Dist:F1}m",
                parkingNode.NodeId,
                Distance(parkingNode.Latitude, parkingNode.Longitude, _testParking.Latitude, _testParking.Longitude));
        }
        
        // Find path
        _logger.LogInformation("Calculating path from {Start} to {End}",
            parkingNode.NodeId, _testRunwayNode.NodeId);
        
        var pathNodeIds = _pathfinder.FindPath(_taxiNodes, _taxiEdges!, parkingNode.NodeId, _testRunwayNode.NodeId);
        
        if (pathNodeIds == null || pathNodeIds.Count == 0)
        {
            _logger.LogError("No path found from parking to runway");
            return false;
        }
        
        // Convert node IDs to TaxiNode objects
        var pathNodes = pathNodeIds.Select(id => _taxiNodes[id]).ToList();
        
        _logger.LogInformation("Path found: {WaypointCount} waypoints, total distance: {Distance:F0}m",
            pathNodes.Count,
            CalculatePathDistance(pathNodes));
        
        // Start taxi controller
        _taxiController.StartPath(pathNodes);
        return true;
    }
    
    /// <summary>
    /// Get next taxi target for aircraft.
    /// </summary>
    public (double Latitude, double Longitude, double Heading)? GetNextTaxiTarget(double currentLat, double currentLon)
    {
        return _taxiController.GetNextTarget(currentLat, currentLon);
    }
    
    /// <summary>
    /// Check if taxi path is complete.
    /// </summary>
    public bool IsTaxiComplete()
    {
        return _taxiController.IsPathComplete();
    }
    
    private double Distance(double lat1, double lon1, double lat2, double lon2)
    {
        const double EarthRadiusMeters = 6371000.0;
        var dLat = (lat2 - lat1) * Math.PI / 180.0;
        var dLon = (lon2 - lon1) * Math.PI / 180.0;

        var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                Math.Cos(lat1 * Math.PI / 180.0) * Math.Cos(lat2 * Math.PI / 180.0) *
                Math.Sin(dLon / 2) * Math.Sin(dLon / 2);

        var c = 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
        return EarthRadiusMeters * c;
    }
    
    private double CalculatePathDistance(List<TaxiNode> path)
    {
        double total = 0;
        for (int i = 0; i < path.Count - 1; i++)
        {
            total += Distance(path[i].Latitude, path[i].Longitude, path[i + 1].Latitude, path[i + 1].Longitude);
        }
        return total;
    }
}
