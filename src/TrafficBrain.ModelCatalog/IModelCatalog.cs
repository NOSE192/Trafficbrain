namespace TrafficBrain.ModelCatalog;

/// <summary>
/// Interface for aircraft model matching and selection.
/// Scans FSLTL/AIG models, caches results, and provides fallback chain for livery selection.
/// </summary>
public interface IModelCatalog
{
    /// <summary>
    /// Loads models from configured sources (FSLTL, AIG) and builds the internal index.
    /// Call once at startup or when sources change.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token for async operation.</param>
    Task LoadAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Finds the best matching aircraft title for the given type and airline.
    /// Uses fallback chain: exact match → same airline+type → same type → equivalent type → generic.
    /// </summary>
    /// <param name="icaoType">ICAO aircraft type (e.g., "A20N", "B738").</param>
    /// <param name="icaoAirline">ICAO airline code (e.g., "BAW", "AFL").</param>
    /// <param name="usedTitles">Optional set of titles already used (to avoid livery repetition at same airport).</param>
    /// <returns>SimConnect title to spawn, or null if no match found.</returns>
    string? GetBestMatch(string icaoType, string icaoAirline, HashSet<string>? usedTitles = null);

    /// <summary>
    /// Gets all models for a specific aircraft type.
    /// </summary>
    /// <param name="icaoType">ICAO aircraft type (e.g., "A20N").</param>
    /// <returns>List of models for that type.</returns>
    IReadOnlyList<AircraftModel> GetModelsForType(string icaoType);

    /// <summary>
    /// Gets statistics about loaded models.
    /// </summary>
    ModelCatalogStats GetStats();
}

/// <summary>
/// Statistics about loaded models.
/// </summary>
public sealed class ModelCatalogStats
{
    public int TotalModels { get; init; }
    public int FsltlModels { get; init; }
    public int AigModels { get; init; }
    public int AircraftTypes { get; init; }
    public int Airlines { get; init; }
}
