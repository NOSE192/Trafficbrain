using Microsoft.Extensions.Logging;
using TrafficBrain.AirportData;

namespace TrafficBrain.SimInterface;

/// <summary>
/// Controls aircraft taxi movement following a calculated path.
/// </summary>
public sealed class TaxiController
{
    private readonly ILogger<TaxiController> _logger;
    private List<TaxiNode>? _currentPath;
    private int _currentWaypointIndex = 0;
    private const double WAYPOINT_REACHED_DISTANCE_METERS = 10.0;
    
    public TaxiController(ILogger<TaxiController> logger)
    {
        _logger = logger;
    }
    
    /// <summary>
    /// Start following a taxi path.
    /// </summary>
    public void StartPath(List<TaxiNode> path)
    {
        _currentPath = path;
        _currentWaypointIndex = 0;
        _logger.LogInformation("Started taxi path with {WaypointCount} waypoints", path.Count);
    }
    
    /// <summary>
    /// Get next target position for aircraft to taxi towards.
    /// Returns null if path complete.
    /// </summary>
    public (double Latitude, double Longitude, double Heading)? GetNextTarget(double currentLat, double currentLon)
    {
        if (_currentPath == null || _currentWaypointIndex >= _currentPath.Count)
        {
            return null; // Path complete
        }
        
        var targetWaypoint = _currentPath[_currentWaypointIndex];
        
        // Check if reached current waypoint
        var distance = CalculateDistance(currentLat, currentLon, targetWaypoint.Latitude, targetWaypoint.Longitude);
        if (distance < WAYPOINT_REACHED_DISTANCE_METERS)
        {
            _logger.LogDebug("Reached waypoint {Index}/{Total}: {NodeId}", 
                _currentWaypointIndex + 1, _currentPath.Count, targetWaypoint.NodeId);
            
            _currentWaypointIndex++;
            
            if (_currentWaypointIndex >= _currentPath.Count)
            {
                _logger.LogInformation("Taxi path complete!");
                return null;
            }
            
            targetWaypoint = _currentPath[_currentWaypointIndex];
        }
        
        // Calculate heading to next waypoint
        var heading = CalculateBearing(currentLat, currentLon, targetWaypoint.Latitude, targetWaypoint.Longitude);
        
        return (targetWaypoint.Latitude, targetWaypoint.Longitude, heading);
    }
    
    /// <summary>
    /// Check if taxi path is complete.
    /// </summary>
    public bool IsPathComplete()
    {
        return _currentPath == null || _currentWaypointIndex >= _currentPath.Count;
    }
    
    private double CalculateDistance(double lat1, double lon1, double lat2, double lon2)
    {
        // Haversine formula
        const double EarthRadiusMeters = 6371000.0;
        var dLat = (lat2 - lat1) * Math.PI / 180.0;
        var dLon = (lon2 - lon1) * Math.PI / 180.0;

        var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                Math.Cos(lat1 * Math.PI / 180.0) * Math.Cos(lat2 * Math.PI / 180.0) *
                Math.Sin(dLon / 2) * Math.Sin(dLon / 2);

        var c = 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
        return EarthRadiusMeters * c;
    }
    
    private double CalculateBearing(double lat1, double lon1, double lat2, double lon2)
    {
        // Calculate bearing from point 1 to point 2
        var dLon = (lon2 - lon1) * Math.PI / 180.0;
        var lat1Rad = lat1 * Math.PI / 180.0;
        var lat2Rad = lat2 * Math.PI / 180.0;

        var y = Math.Sin(dLon) * Math.Cos(lat2Rad);
        var x = Math.Cos(lat1Rad) * Math.Sin(lat2Rad) -
                Math.Sin(lat1Rad) * Math.Cos(lat2Rad) * Math.Cos(dLon);

        var bearing = Math.Atan2(y, x) * 180.0 / Math.PI;
        return (bearing + 360.0) % 360.0; // Normalize to 0-360
    }
}
