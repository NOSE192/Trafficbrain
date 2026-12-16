namespace TrafficBrain.AirportData;

/// <summary>
/// Represents a parking spot (gate or ramp).
/// </summary>
public sealed class Parking
{
    public int ParkingId { get; init; }
    public int AirportId { get; init; }
    public required string Type { get; init; } // GH, GM, GS, RGAL, RGAM, etc.
    public string? Name { get; init; }
    public int Number { get; init; }
    public string? Suffix { get; init; }
    public string? AirlineCodes { get; init; } // Comma-separated ICAO codes
    public double? Radius { get; init; }
    public double Heading { get; init; }
    public bool HasJetway { get; init; }
    public double Longitude { get; init; }
    public double Latitude { get; init; }
}
