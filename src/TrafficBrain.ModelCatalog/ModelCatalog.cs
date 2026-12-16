using Microsoft.Extensions.Logging;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TrafficBrain.ModelCatalog;

/// <summary>
/// Production implementation of IModelCatalog.
/// Scans FSLTL/AIG models from Community folder, caches results, provides fallback chain.
/// </summary>
public sealed class ModelCatalog : IModelCatalog
{
    private readonly ModelCatalogOptions _options;
    private readonly ILogger<ModelCatalog> _logger;

    // Index: (icaoType, icaoAirline) -> List of matching titles
    private readonly Dictionary<(string Type, string Airline), List<AircraftModel>> _index = new();

    // All loaded models
    private readonly List<AircraftModel> _allModels = new();

    // Type equivalency map (e.g., "A20N" -> ["A319", "A320", "A321"])
    private static readonly Dictionary<string, List<string>> TypeEquivalents = new()
    {
        ["A20N"] = new() { "A319", "A320", "A321", "A21N" },
        ["A21N"] = new() { "A319", "A320", "A321", "A20N" },
        ["A319"] = new() { "A320", "A321", "A20N", "A21N" },
        ["A320"] = new() { "A319", "A321", "A20N", "A21N" },
        ["A321"] = new() { "A319", "A320", "A20N", "A21N" },
        ["B737"] = new() { "B738", "B739", "B37M", "B38M" },
        ["B738"] = new() { "B737", "B739", "B37M", "B38M" },
        ["B739"] = new() { "B737", "B738", "B37M", "B38M" },
        ["B37M"] = new() { "B737", "B738", "B739", "B38M" },
        ["B38M"] = new() { "B737", "B738", "B739", "B37M" },
        ["B77W"] = new() { "B77L", "B772", "B773" },
        ["B77L"] = new() { "B77W", "B772", "B773" },
        ["B772"] = new() { "B77W", "B77L", "B773" },
        ["B773"] = new() { "B77W", "B77L", "B772" },
        ["B78X"] = new() { "B788", "B789" },
        ["B788"] = new() { "B78X", "B789" },
        ["B789"] = new() { "B78X", "B788" },
    };

    public ModelCatalog(ModelCatalogOptions options, ILogger<ModelCatalog> logger)
    {
        _options = options;
        _logger = logger;
    }

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Loading ModelCatalog from {CommunityFolder}", _options.CommunityFolderPath);

        // Try to load from cache first
        if (_options.CacheFilePath != null && File.Exists(_options.CacheFilePath))
        {
            try
            {
                var json = await File.ReadAllTextAsync(_options.CacheFilePath, cancellationToken);
                var cached = JsonSerializer.Deserialize<List<AircraftModel>>(json);
                if (cached != null && cached.Count > 0)
                {
                    _allModels.AddRange(cached);
                    BuildIndex();
                    _logger.LogInformation("Loaded {Count} models from cache", _allModels.Count);
                    return;
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to load cache, scanning fresh");
            }
        }

        // Scan models
        await ScanModelsAsync(cancellationToken);

        // Build index
        BuildIndex();

        // Save cache
        if (_options.CacheFilePath != null)
        {
            try
            {
                var json = JsonSerializer.Serialize(_allModels, new JsonSerializerOptions { WriteIndented = true });
                await File.WriteAllTextAsync(_options.CacheFilePath, json, cancellationToken);
                _logger.LogInformation("Saved cache to {CachePath}", _options.CacheFilePath);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to save cache");
            }
        }

        _logger.LogInformation("ModelCatalog loaded: {Total} models, {Types} types, {Airlines} airlines",
            _allModels.Count,
            _index.Keys.Select(k => k.Type).Distinct().Count(),
            _index.Keys.Select(k => k.Airline).Distinct().Count());
    }

    private async Task ScanModelsAsync(CancellationToken cancellationToken)
    {
        if (_options.EnableFsltl)
        {
            await ScanFsltlAsync(cancellationToken);
        }

        if (_options.EnableAig)
        {
            await ScanAigAsync(cancellationToken);
        }
    }

    private async Task ScanFsltlAsync(CancellationToken cancellationToken)
    {
        var fsltlBase = Path.Combine(_options.CommunityFolderPath, "fsltl-traffic-base");
        if (!Directory.Exists(fsltlBase))
        {
            _logger.LogWarning("FSLTL base not found at {Path}", fsltlBase);
            return;
        }

        var airplanesDir = Path.Combine(fsltlBase, "SimObjects", "Airplanes");
        if (!Directory.Exists(airplanesDir))
        {
            _logger.LogWarning("FSLTL SimObjects/Airplanes not found at {Path}", airplanesDir);
            return;
        }

        var aircraftCfgs = Directory.GetFiles(airplanesDir, "aircraft.cfg", SearchOption.AllDirectories);
        _logger.LogInformation("Found {Count} FSLTL aircraft.cfg files", aircraftCfgs.Length);

        foreach (var cfgPath in aircraftCfgs)
        {
            try
            {
                var models = await ParseAircraftCfgAsync(cfgPath, "FSLTL", cancellationToken);
                _allModels.AddRange(models);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to parse {Path}", cfgPath);
            }
        }
    }

    private async Task ScanAigAsync(CancellationToken cancellationToken)
    {
        // AIG uses naming pattern: aig-airliner-*, aig-regional-*, aig-cargo-*, etc.
        var aigDirs = Directory.GetDirectories(_options.CommunityFolderPath, "aig-*");
        if (aigDirs.Length == 0)
        {
            _logger.LogInformation("No AIG packages found");
            return;
        }

        _logger.LogInformation("Found {Count} AIG packages", aigDirs.Length);

        foreach (var aigDir in aigDirs)
        {
            var airplanesDir = Path.Combine(aigDir, "SimObjects", "Airplanes");
            if (!Directory.Exists(airplanesDir))
            {
                continue;
            }

            var aircraftCfgs = Directory.GetFiles(airplanesDir, "aircraft.cfg", SearchOption.AllDirectories);
            foreach (var cfgPath in aircraftCfgs)
            {
                try
                {
                    var models = await ParseAircraftCfgAsync(cfgPath, "AIG", cancellationToken);
                    _allModels.AddRange(models);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to parse {Path}", cfgPath);
                }
            }
        }
    }

    private async Task<List<AircraftModel>> ParseAircraftCfgAsync(string cfgPath, string source, CancellationToken cancellationToken)
    {
        var content = await File.ReadAllTextAsync(cfgPath, cancellationToken);
        var models = new List<AircraftModel>();

        // Extract icao_type_designator from [GENERAL] section
        var generalTypeMatch = Regex.Match(content, @"icao_type_designator\s*=\s*""([^""]+)""", RegexOptions.IgnoreCase);
        var defaultType = generalTypeMatch.Success ? generalTypeMatch.Groups[1].Value : null;

        // Parse each [FLTSIM.X] section
        var fltsimPattern = @"\[FLTSIM\.(\d+)\](.*?)(?=\[FLTSIM\.\d+\]|\z)";
        var fltsimMatches = Regex.Matches(content, fltsimPattern, RegexOptions.Singleline | RegexOptions.IgnoreCase);

        foreach (Match fltsimMatch in fltsimMatches)
        {
            var sectionContent = fltsimMatch.Groups[2].Value;

            // Extract title
            var titleMatch = Regex.Match(sectionContent, @"title\s*=\s*""([^""]+)""", RegexOptions.IgnoreCase);
            if (!titleMatch.Success) continue;
            var title = titleMatch.Groups[1].Value.Trim();

            // Extract icao_airline
            var airlineMatch = Regex.Match(sectionContent, @"icao_airline\s*=\s*""([^""]+)""", RegexOptions.IgnoreCase);
            var airline = airlineMatch.Success ? airlineMatch.Groups[1].Value.Trim() : "ZZZZ";

            // Use default type from [GENERAL] if not specified per-variation
            var type = defaultType ?? "ZZZZ";

            if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(type))
            {
                continue;
            }

            models.Add(new AircraftModel
            {
                Title = title,
                IcaoType = type.ToUpperInvariant(),
                IcaoAirline = airline.ToUpperInvariant(),
                Source = source,
                AircraftCfgPath = cfgPath
            });
        }

        return models;
    }

    private void BuildIndex()
    {
        _index.Clear();

        foreach (var model in _allModels)
        {
            var key = (model.IcaoType, model.IcaoAirline);
            if (!_index.TryGetValue(key, out var list))
            {
                list = new List<AircraftModel>();
                _index[key] = list;
            }
            list.Add(model);
        }
    }

    public string? GetBestMatch(string icaoType, string icaoAirline, HashSet<string>? usedTitles = null)
    {
        icaoType = icaoType.ToUpperInvariant();
        icaoAirline = icaoAirline.ToUpperInvariant();

        // 1. Exact match: same airline + same type
        var exactKey = (icaoType, icaoAirline);
        if (_index.TryGetValue(exactKey, out var exactModels))
        {
            var candidate = SelectUnusedModel(exactModels, usedTitles);
            if (candidate != null)
            {
                _logger.LogDebug("Exact match: {Type}/{Airline} -> {Title}", icaoType, icaoAirline, candidate.Title);
                return candidate.Title;
            }
        }

        // 2. Same type, any airline (avoid airline-specific if possible, prefer generic ZZZZ)
        var sameTypeModels = _allModels.Where(m => m.IcaoType == icaoType).ToList();
        if (sameTypeModels.Count > 0)
        {
            // Prefer generic ZZZZ first
            var genericModel = SelectUnusedModel(sameTypeModels.Where(m => m.IcaoAirline == "ZZZZ").ToList(), usedTitles);
            if (genericModel != null)
            {
                _logger.LogDebug("Same type (generic): {Type}/{Airline} -> {Title}", icaoType, icaoAirline, genericModel.Title);
                return genericModel.Title;
            }

            // Otherwise any other airline
            var candidate = SelectUnusedModel(sameTypeModels, usedTitles);
            if (candidate != null)
            {
                _logger.LogDebug("Same type (different airline): {Type}/{Airline} -> {Title}", icaoType, icaoAirline, candidate.Title);
                return candidate.Title;
            }
        }

        // 3. Equivalent type (e.g., A20N -> A319, A320, A321)
        if (TypeEquivalents.TryGetValue(icaoType, out var equivalents))
        {
            foreach (var equivType in equivalents)
            {
                var equivKey = (equivType, icaoAirline);
                if (_index.TryGetValue(equivKey, out var equivModels))
                {
                    var candidate = SelectUnusedModel(equivModels, usedTitles);
                    if (candidate != null)
                    {
                        _logger.LogDebug("Equivalent type: {Type}/{Airline} -> {EquivType}/{Title}", icaoType, icaoAirline, equivType, candidate.Title);
                        return candidate.Title;
                    }
                }
            }
        }

        // 4. Generic fallback
        _logger.LogWarning("No match for {Type}/{Airline}, using generic fallback", icaoType, icaoAirline);
        return _options.GenericFallbackTitle;
    }

    private AircraftModel? SelectUnusedModel(IEnumerable<AircraftModel> models, HashSet<string>? usedTitles)
    {
        var modelsList = models.ToList();
        if (modelsList.Count == 0) return null;

        if (usedTitles == null || usedTitles.Count == 0)
        {
            // Pick random to avoid always using the same livery
            return modelsList[Random.Shared.Next(modelsList.Count)];
        }

        // Try to find unused
        var unused = modelsList.FirstOrDefault(m => !usedTitles.Contains(m.Title));
        if (unused != null) return unused;

        // All used, pick random anyway
        return modelsList[Random.Shared.Next(modelsList.Count)];
    }

    public IReadOnlyList<AircraftModel> GetModelsForType(string icaoType)
    {
        icaoType = icaoType.ToUpperInvariant();
        return _allModels.Where(m => m.IcaoType == icaoType).ToList();
    }

    public ModelCatalogStats GetStats()
    {
        return new ModelCatalogStats
        {
            TotalModels = _allModels.Count,
            FsltlModels = _allModels.Count(m => m.Source == "FSLTL"),
            AigModels = _allModels.Count(m => m.Source == "AIG"),
            AircraftTypes = _index.Keys.Select(k => k.Type).Distinct().Count(),
            Airlines = _index.Keys.Select(k => k.Airline).Distinct().Count()
        };
    }
}
