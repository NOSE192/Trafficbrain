namespace TrafficBrain.AirportData;

/// <summary>
/// Represents a runway.
/// </summary>
public sealed class Runway
{
    public int RunwayId { get; init; }
    public int AirportId { get; init; }
    public required string Surface { get; init; }
    public double Length { get; init; }
    public double Width { get; init; }
    public double Heading { get; init; }
    public double PrimaryLongitude { get; init; }
    public double PrimaryLatitude { get; init; }
    public double SecondaryLongitude { get; init; }
    public double SecondaryLatitude { get; init; }
}
