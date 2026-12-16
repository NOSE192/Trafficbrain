namespace TrafficBrain.AirportData;

/// <summary>
/// Represents a taxi path edge from Little Navmap.
/// </summary>
public sealed class TaxiPathEdge
{
    public int TaxiPathId { get; init; }
    public int AirportId { get; init; }
    public required string Type { get; init; } // TAXI, RUNWAY, PATH, etc.
    public string? Surface { get; init; }
    public double Width { get; init; }
    public string? Name { get; init; }
    public string? StartType { get; init; } // PARKING, RUNWAY, TAXI, HOLD_SHORT, etc.
    public string? EndType { get; init; }
    public double StartLongitude { get; init; }
    public double StartLatitude { get; init; }
    public double EndLongitude { get; init; }
    public double EndLatitude { get; init; }
}
