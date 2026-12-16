namespace TrafficBrain.ModelCatalog;

/// <summary>
/// Configuration options for ModelCatalog.
/// </summary>
public sealed class ModelCatalogOptions
{
    /// <summary>
    /// Path to MSFS 2024 Community folder (e.g., "D:\MSFS2024\Packages\Community").
    /// </summary>
    public required string CommunityFolderPath { get; init; }

    /// <summary>
    /// Whether to scan FSLTL models (fsltl-traffic-base).
    /// </summary>
    public bool EnableFsltl { get; init; } = true;

    /// <summary>
    /// Whether to scan AIG models.
    /// </summary>
    public bool EnableAig { get; init; } = true;

    /// <summary>
    /// Path to cache file (JSON) for faster startup.
    /// Set to null to disable caching.
    /// </summary>
    public string? CacheFilePath { get; init; }

    /// <summary>
    /// Generic fallback title if no match found.
    /// </summary>
    public string GenericFallbackTitle { get; init; } = "Asobo_Generic_Airliner_TwinEngines";
}
