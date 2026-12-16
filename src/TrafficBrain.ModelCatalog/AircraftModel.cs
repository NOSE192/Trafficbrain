namespace TrafficBrain.ModelCatalog;

/// <summary>
/// Represents a single aircraft model variation from an aircraft.cfg file.
/// </summary>
public sealed class AircraftModel
{
    /// <summary>
    /// The SimConnect title used to spawn this aircraft (e.g., "FSLTL_A20N_BAW").
    /// </summary>
    public required string Title { get; init; }

    /// <summary>
    /// ICAO aircraft type designator (e.g., "A20N", "B738").
    /// </summary>
    public required string IcaoType { get; init; }

    /// <summary>
    /// ICAO airline code (e.g., "BAW", "AFL", "ZZZZ" for generic).
    /// </summary>
    public required string IcaoAirline { get; init; }

    /// <summary>
    /// Source of this model (e.g., "FSLTL", "AIG").
    /// </summary>
    public required string Source { get; init; }

    /// <summary>
    /// Full path to the aircraft.cfg file this model was parsed from.
    /// </summary>
    public required string AircraftCfgPath { get; init; }
}
