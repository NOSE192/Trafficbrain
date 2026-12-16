namespace TrafficBrain.AirportData;

/// <summary>
/// Represents an airport from Little Navmap database.
/// </summary>
public sealed class Airport
{
    public int AirportId { get; init; }
    public required string Ident { get; init; }
    public string? Icao { get; init; }
    public string? Name { get; init; }
    public int NumParkingGate { get; init; }
    public int NumParkingGaRamp { get; init; }
    public int NumTaxiPath { get; init; }
    public int NumRunways { get; init; }
    public int LongestRunwayLength { get; init; }
    public double Longitude { get; init; }
    public double Latitude { get; init; }
    public int Altitude { get; init; }
}
