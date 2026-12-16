namespace TrafficBrain.AirportData;

/// <summary>
/// Represents a node in the taxi graph (unique coordinate position).
/// </summary>
public sealed class TaxiNode
{
    public required string NodeId { get; init; } // Unique ID: "LEBL_{lon}_{lat}"
    public double Longitude { get; init; }
    public double Latitude { get; init; }
    public string? NodeType { get; set; } // PARKING, RUNWAY, TAXI, HOLD_SHORT, etc.
    
    /// <summary>
    /// Optional parking ID if this node is at a parking spot.
    /// </summary>
    public int? ParkingId { get; set; }
    
    public override string ToString() => $"{NodeId} ({NodeType})";
}

/// <summary>
/// Represents a directed edge in the taxi graph.
/// </summary>
public sealed class TaxiEdge
{
    public required string FromNodeId { get; init; }
    public required string ToNodeId { get; init; }
    public double Distance { get; init; } // meters
    public string? PathType { get; init; } // TAXI, RUNWAY, PATH
    public string? Surface { get; init; }
    public double Width { get; init; }
    public string? Name { get; init; }
    
    public override string ToString() => $"{FromNodeId} -> {ToNodeId} ({Distance:F1}m, {PathType})";
}
