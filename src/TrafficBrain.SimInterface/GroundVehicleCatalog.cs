using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace TrafficBrain.SimInterface;

/// Ground-service roles TrafficBrain can dispatch (Test 149).
public enum GroundVehicleRole
{
    Catering, BaggageLoader, BaggageCart, BoardingStairs,
    FuelTruck, PushbackTug, LavatoryTruck, PotableWaterTruck,
    CleaningTruck, DeicingTruck, GroundPowerUnit,
    // Test 152 guidance personnel / vehicles.
    Marshaller, FollowMe, Wingwalker,
    // Test 153 stand equipment / conditional services. Appended
    // at the end so cached catalogs keep their enum numbers.
    AirConditioningUnit, AirStartUnit, Cobus, UldLoader,
    ChocksCones,
    // Test 158 people + extra stand vehicles. Appended so
    // cached catalogs keep their enum numbers.
    Passenger, RampAgent, Ambulift, CrewVan
}

public sealed record GroundVehicleModel(
    string Title, GroundVehicleRole Role, string? IcaoAirline,
    string Source, string[]? AnimVars = null);

/// <summary>
/// Catalog of ground vehicles actually installed on Jon's machine.
/// Scans every fsdreamteam-gsx-pro* package in Community (any GSX
/// version, present or future: folder pattern, not a version pin),
/// reads title/icao_airline from each SimObjects\GroundVehicles
/// sim.cfg and classifies by role keywords. Native MSFS titles are
/// always appended as fallback, so without GSX the same code path
/// still spawns vehicles. Results cache to JSON next to the exe
/// (same pattern as ModelCatalog); a stale cache only ever costs a
/// CREATE_OBJECT_FAILED retry down the candidate list.
/// No external model files are shipped or needed.
/// </summary>
public sealed class GroundVehicleCatalog
{
    private readonly ILogger _logger;
    private readonly List<GroundVehicleModel> _models = new();
    private readonly object _sync = new();

    /// Process-wide catalog; Program loads it at startup, engines
    /// read candidates from it. Starts native-only.
    public static GroundVehicleCatalog Shared { get; set; } =
        new(Microsoft.Extensions.Logging.Abstractions
            .NullLogger.Instance);

    public GroundVehicleCatalog(ILogger logger) => _logger = logger;

    public bool GsxFound { get; private set; }
    public int Count { get { lock (_sync) return _models.Count; } }

    // Native MSFS 2024 titles (undocumented; vary by install, hence
    // candidate lists with CREATE_OBJECT_FAILED fallthrough).
    private static readonly Dictionary<GroundVehicleRole, string[]>
        NativeTitles = new()
    {
        [GroundVehicleRole.Catering] =
            new[] { "ASO_Catering_Truck_01", "ASO_CateringTruck", "Catering Truck" },
        [GroundVehicleRole.BaggageLoader] =
            new[] { "Aso_Baggage_Loader_01", "ASO_BaggageLoader", "Baggage Loader" },
        [GroundVehicleRole.BaggageCart] =
            new[] { "ASO_Baggage_Cart01", "ASO_BaggageTruck01", "ASO_BaggageCart", "Baggage Cart" },
        [GroundVehicleRole.BoardingStairs] =
            new[] { "ASO_Boarding_Stairs", "ASO_BoardingStairs", "Boarding Stairs" },
        [GroundVehicleRole.FuelTruck] =
            new[] { "Microsoft_Truck_EUR_Fuel_Short", "ASO_FuelTruck", "Fuel Truck" },
        [GroundVehicleRole.LavatoryTruck] =
            new[] { "Microsoft_Truck_Lavatory", "ASO_LavatoryTruck", "Lavatory Truck",
                    "ASO_ToiletTruck" },
        [GroundVehicleRole.PotableWaterTruck] =
            new[] { "Microsoft_Truck_Water_02", "ASO_WaterTruck", "Water Truck",
                    "ASO_PotableWaterTruck" },
        [GroundVehicleRole.CleaningTruck] =
            new[] { "ASO_CleaningTruck", "Cleaning Truck",
                    "ASO_CabinCleaning" },
        [GroundVehicleRole.DeicingTruck] =
            new[] { "ASO_DeicingTruck", "Deicing Truck",
                    "ASO_DeIceTruck" },
        [GroundVehicleRole.GroundPowerUnit] =
            new[] { "Car Ground Power Unit", "ASO_GroundPowerUnit",
                    "Ground Power Unit", "ASO_GPU", "FSDT_GPU" },
        [GroundVehicleRole.AirConditioningUnit] =
            new[] { "ASO_AirConditioningUnit",
                    "Air Conditioning Unit", "ASO_ACU",
                    "FSDT_ACU", "ASO_PCA" },
        [GroundVehicleRole.AirStartUnit] =
            new[] { "ASO_AirStartUnit", "Air Start Unit",
                    "ASO_ASU", "FSDT_ASU" },
        [GroundVehicleRole.Cobus] =
            new[] { "FSDT_Cobus_3000", "ASO_Shuttle_01", "ASO_Cobus",
                    "Cobus", "ASO_AirportBus", "Airport Bus" },
        [GroundVehicleRole.UldLoader] =
            new[] { "ASO_UldLoader", "ULD Loader",
                    "ASO_CargoLoader", "Cargo Loader",
                    "FSDT_ULDLoader" },
        [GroundVehicleRole.ChocksCones] =
            new[] { "ASO_Chocks", "Chocks", "ASO_SafetyCones",
                    "Safety Cones", "FSDT_Chocks" },
        [GroundVehicleRole.Marshaller] =
            new[] { "ASO_Marshaller", "Marshaller",
                    "FSDT_Marshaller" },
        [GroundVehicleRole.FollowMe] =
            new[] { "ASO_FollowMe", "Asobo_FollowMe",
                    "FollowMe", "Follow Me" },
        [GroundVehicleRole.Wingwalker] =
            new[] { "ASO_GroundCrew", "GroundCrew",
                    "ASO_Wingwalker", "Wingwalker" },
        [GroundVehicleRole.Passenger] =
            new[] { "FSDT_Passenger", "Asobo_Human_Passenger",
                    "Passenger", "ASO_Passenger" },
        [GroundVehicleRole.RampAgent] =
            new[] { "FSDT_GroundCrew", "FSDT_Operator",
                    "ASO_GroundCrew", "GroundCrew",
                    "ASO_RampAgent", "RampAgent" },
        [GroundVehicleRole.Ambulift] =
            new[] { "ASO_Ambulift", "Ambulift",
                    "FSDT_Ambulift", "PRM Lift" },
        [GroundVehicleRole.CrewVan] =
            new[] { "ASO_CrewVan", "Crew Van", "FSDT_CrewVan",
                    "ASO_Shuttle_01" },
        [GroundVehicleRole.PushbackTug] =
            new[] { "ASO_Pushback_Blue", "ASO_Pushback_White",
                    "ASO_Pushback", "ASO_Pushback_Tug",
                    "Pushback Tug", "ASO_Tug01_White", "Tug" },
    };

    /// Ordered spawn candidates for a role: GSX livery matching the
    /// flight's airline first, then other GSX, then native titles.
    public string[] Candidates(GroundVehicleRole role,
        string? airlineIcao = null)
    {
        List<GroundVehicleModel> gsx;
        lock (_sync)
            gsx = _models.Where(m => m.Role == role &&
                !IsExcludedTitle(m.Title)).ToList();
        var ordered = gsx
            .OrderByDescending(m => airlineIcao != null &&
                string.Equals(m.IcaoAirline, airlineIcao,
                    StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(m => CompletenessScore(m.Title))
            .ThenBy(m => m.Title, StringComparer.OrdinalIgnoreCase)
            .Select(m => m.Title)
            .Concat(NativeTitles[role])
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return ordered;
    }

    /// Test 161: GSX vehicles are modular; some titles are a
    /// lone attachment (container/trailer/dolly) that GSX
    /// couples to a tractor at runtime. Spawned alone they
    /// look like half a vehicle (Jon's screenshots). Prefer
    /// complete vehicles; attachments are excluded below.
    private static int CompletenessScore(string title)
    {
        var t = title.ToLowerInvariant();
        var score = 0;
        foreach (var w in new[] { "truck", "vehicle", "unit",
                     "loader", "stairs", "bus", "tug", "tractor" })
            if (t.Contains(w)) score += 2;
        foreach (var w in new[] { "cart", "dolly", "trailer",
                     "container", "attachment" })
            if (t.Contains(w)) score -= 3;
        return score;
    }

    /// Animation LVars read from the model's model.xml at
    /// scan time (Test 161), for the title actually created.
    public string[] AnimVarsFor(string title)
    {
        lock (_sync)
            return _models.FirstOrDefault(m => m.Title.Equals(
                title, StringComparison.OrdinalIgnoreCase))
                ?.AnimVars ?? Array.Empty<string>();
    }

    /// Scan the given Community roots (Steam/Store/custom). Safe to
    /// run on a background thread; never throws.
    public void Load(IEnumerable<string> communityRoots,
        string? cachePath = null)
    {
        try
        {
            if (cachePath != null && File.Exists(cachePath) &&
                (DateTime.UtcNow - File.GetLastWriteTimeUtc(cachePath))
                    .TotalDays < 7)
            {
                var cached = JsonSerializer.Deserialize
                    <List<GroundVehicleModel>>(
                        File.ReadAllText(cachePath));
                if (cached is { Count: > 0 })
                {
                    lock (_sync)
                    {
                        _models.Clear();
                        // A pre-157 cache can hold people/editor
                        // titles misclassified via their folder;
                        // never resurrect them from cache either.
                        _models.AddRange(cached.Where(m =>
                            !IsExcludedTitle(m.Title)));
                        GsxFound = true;
                    }
                    _logger.LogInformation(
                        "🧰 Ground vehicles: {Count} GSX models " +
                        "from cache", cached.Count);
                    return;
                }
            }

            var found = new List<GroundVehicleModel>();
            foreach (var root in communityRoots.Distinct(
                         StringComparer.OrdinalIgnoreCase))
            {
                if (!Directory.Exists(root)) continue;
                foreach (var pkg in Directory.EnumerateDirectories(
                             root, "fsdreamteam-gsx-pro*"))
                {
                    var vehiclesDir = Path.Combine(pkg,
                        "SimObjects", "GroundVehicles");
                    if (!Directory.Exists(vehiclesDir)) continue;
                    foreach (var cfg in Directory.EnumerateFiles(
                                 vehiclesDir, "sim.cfg",
                                 SearchOption.AllDirectories))
                    {
                        try { ParseSimCfg(cfg, found); }
                        catch (Exception ex)
                        {
                            _logger.LogDebug(ex,
                                "🧰 Skipping unreadable {Cfg}", cfg);
                        }
                    }
                }
            }
            lock (_sync)
            {
                _models.Clear();
                _models.AddRange(found);
                GsxFound = found.Count > 0;
            }
            _logger.LogInformation(
                "🧰 Ground vehicles: {Count} GSX models scanned " +
                "({Roles}); native fallback always on",
                found.Count,
                string.Join(", ", found.GroupBy(m => m.Role)
                    .Select(g => $"{g.Key}×{g.Count()}")));
            if (cachePath != null && found.Count > 0)
                File.WriteAllText(cachePath,
                    JsonSerializer.Serialize(found,
                        new JsonSerializerOptions
                            { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "🧰 Ground vehicle scan failed; native titles only");
        }
    }

    private static void ParseSimCfg(string cfgPath,
        List<GroundVehicleModel> into)
    {
        var folder = Path.GetFileName(
            Path.GetDirectoryName(cfgPath) ?? "");
        // A GSX sim.cfg holds MANY [fltsim.x] titles. Test 154
        // took only the first title and classified by folder:
        // the Cobus folder's first title was a seated passenger,
        // so people spawned as the bus (Jon's log). Parse every
        // title, classify by the TITLE, folder only as a hint
        // when the title itself is generic.
        string? title = null, airline = null, model = null;
        void Flush()
        {
            if (string.IsNullOrWhiteSpace(title)) return;
            // ROOT CAUSE (people as buses): Classify(title)
            // returns null for a passenger/editor title, and the
            // folder fallback then reclassified that same title
            // as the folder's vehicle (seated pax in the Cobus
            // folder -> Cobus). An excluded title is excluded,
            // full stop; the folder is only a hint for a title
            // that is merely generic, never for a person/editor.
            if (IsExcludedTitle(title))
            { title = null; airline = null; model = null; return; }
            var role = Classify(title) ??
                (IsExcludedTitle(folder)
                    ? null : Classify(folder));
            if (role != null &&
                !into.Any(m => m.Title.Equals(title,
                    StringComparison.OrdinalIgnoreCase)))
                into.Add(new GroundVehicleModel(title, role.Value,
                    string.IsNullOrWhiteSpace(airline)
                        ? null : airline, "GSX",
                    ReadModelAnimVars(cfgPath, model)));
            title = null; airline = null; model = null;
        }
        foreach (var raw in File.ReadLines(cfgPath))
        {
            var line = raw.Trim();
            if (line.StartsWith("[fltsim",
                    StringComparison.OrdinalIgnoreCase))
            { Flush(); continue; }
            var eq = line.IndexOf('=');
            if (eq < 0) continue;
            var key = line[..eq].Trim().ToLowerInvariant();
            var value = line[(eq + 1)..].Trim()
                .Trim('"').Split(';')[0].Trim();
            if (key == "title") { Flush(); title = value; }
            else if (key == "icao_airline") airline = value;
            else if (key == "model") model = value;
        }
        Flush();
    }

    /// Test 161: GSX service animations are driven by its
    /// own LVars in model.xml, not (only) the native ground-
    /// service simvars, so writing simvars alone left them
    /// frozen. Read the FSDT/GSX LVars that look like service
    /// deployment; SimConnectClient writes them alongside
    /// the native vars, each in its own definition.
    private static string[] ReadModelAnimVars(
        string cfgPath, string? model)
    {
        try
        {
            var dir = Path.GetDirectoryName(cfgPath) ?? "";
            var candidates = new List<string>();
            if (!string.IsNullOrWhiteSpace(model))
                candidates.Add(Path.Combine(dir,
                    "model." + model, "model.xml"));
            candidates.Add(Path.Combine(dir, "model", "model.xml"));
            foreach (var path in candidates)
            {
                if (!File.Exists(path)) continue;
                var xml = File.ReadAllText(path);
                return Regex.Matches(xml,
                        @"L:([A-Za-z0-9_]+)")
                    .Select(m => m.Groups[1].Value)
                    .Where(v =>
                        (v.StartsWith("FSDT",
                             StringComparison.OrdinalIgnoreCase) ||
                         v.StartsWith("GSX",
                             StringComparison.OrdinalIgnoreCase)) &&
                        Regex.IsMatch(v,
                            "anim|deploy|open|extend|lift|raise|" +
                            "ramp|door|position|percent|height|" +
                            "level|platform|boom|hose",
                            RegexOptions.IgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(12).ToArray();
            }
        }
        catch { /* unreadable model.xml: native vars only */ }
        return Array.Empty<string>();
    }

    /// Test 156: GSX ships editor/marker/label objects inside
    /// the same GroundVehicles folders (Jon's screenshot: giant
    /// "GSX Editor" panels and "GPU"/"Stairs End" labels spawned
    /// as vehicles). They are authoring aids, never vehicles:
    /// exclude by name before any role keyword can claim them.
    public static bool IsEditorObject(string text)
    {
        var t = text.ToLowerInvariant();
        return t.Contains("editor") || t.Contains("marker") ||
            t.Contains("label") || t.Contains("gizmo") ||
            t.Contains("dummy") || t.Contains("debug") ||
            t.Contains("helper") || t.Contains("waypoint") ||
            t.Contains("_point") || t.Contains(" point") ||
            t.Contains("_end") || t.Contains(" end") ||
            t.Contains("position") || t.Contains("test_") ||
            t.Contains("_test");
    }

    /// Titles that must never spawn as a vehicle, whatever
    /// folder they sit in: editor/marker objects and people
    /// figures (GSX keeps seated passengers, drivers and crew
    /// inside the vehicle folders). The only people TrafficBrain
    /// dispatches are marshaller/wingwalker/ground-crew, whose
    /// titles say so explicitly.
    public static bool IsExcludedTitle(string text)
    {
        if (IsEditorObject(text)) return true;
        var t = text.ToLowerInvariant();
        // Test 161: modular attachments spawned alone are
        // half a vehicle. A container/trailer/attachment is
        // only a vehicle if the title also says loader/truck.
        if ((t.Contains("container") || t.Contains("trailer") ||
             t.Contains("attachment") || t.Contains("_module") ||
             t.Contains(" module")) &&
            !t.Contains("loader") && !t.Contains("truck"))
            return true;
        if (t.Contains("marshaller") ||
            t.Contains("wingwalker") ||
            t.Contains("wing_walker") ||
            t.Contains("wing-walker") ||
            t.Contains("wing walker") ||
            t.Contains("groundcrew") ||
            t.Contains("ground_crew") ||
            t.Contains("ground crew") ||
            // A passenger BUS is a vehicle, not a passenger:
            // without this the "passenger" rule below would
            // exclude the very Cobus Classify looks for.
            t.Contains("passengerbus") ||
            t.Contains("passenger_bus") ||
            t.Contains("passenger bus") ||
            // Test 158: walking passengers and ramp agents are
            // dispatched as people now (pool on the stairs,
            // operarios at the gear). Seated figures stay
            // excluded below: they are bus/cabin furniture.
            (t.Contains("passenger") &&
                !t.Contains("seated")) ||
            t.Contains("rampagent") ||
            t.Contains("ramp_agent") ||
            t.Contains("ramp agent") ||
            t.Contains("operator"))
            return false;
        return t.Contains("passenger") || t.Contains("seated") ||
            t.Contains("people") || t.Contains("person") ||
            t.Contains("_pax") || t.Contains("pax_") ||
            t.Contains("crew") || t.Contains("driver") ||
            t.Contains("handler") || t.Contains("human") ||
            t.Contains("character") || t.Contains("avatar") ||
            t.Contains("figure") || t.Contains("staff") ||
            t.Contains("rampagent") || t.Contains("ramp_agent") ||
            t.Contains("gateagent") || t.Contains("gate_agent") ||
            t.Contains("_agent") || t.Contains("woman") ||
            t.Contains("female") || t.Contains("_male") ||
            t.Contains("male_") || t.Contains("_man") ||
            t.Contains(" man ");
    }

    private static GroundVehicleRole? Classify(string text)
    {
        if (IsExcludedTitle(text)) return null;
        var t = text.ToLowerInvariant();
        // Guidance first: GSX names can also contain generic
        // crew/vehicle words that would misclassify below.
        if (t.Contains("ambulift") || t.Contains("prm_lift") ||
            t.Contains("prm lift"))
            return GroundVehicleRole.Ambulift;
        if (t.Contains("crewvan") || t.Contains("crew_van") ||
            t.Contains("crew van"))
            return GroundVehicleRole.CrewVan;
        if (t.Contains("rampagent") || t.Contains("ramp_agent") ||
            t.Contains("ramp agent") || t.Contains("operator"))
            return GroundVehicleRole.RampAgent;
        if (t.Contains("passenger") && !t.Contains("seated") &&
            !t.Contains("bus"))
            return GroundVehicleRole.Passenger;
        if (t.Contains("marshaller")) return GroundVehicleRole.Marshaller;
        if (t.Contains("followme") || t.Contains("follow_me") ||
            t.Contains("follow-me") || t.Contains("follow me"))
            return GroundVehicleRole.FollowMe;
        if (t.Contains("wingwalker") || t.Contains("wing_walker") ||
            t.Contains("wing-walker") || t.Contains("wing walker") ||
            t.Contains("groundcrew") || t.Contains("ground_crew") ||
            t.Contains("ground crew"))
            return GroundVehicleRole.Wingwalker;
        // Test 153 equipment first: several names also contain
        // generic words (bus/loader/unit) classified below.
        if (t.Contains("chock") || t.Contains("safetycone") ||
            t.Contains("safety_cone") || t.Contains("cone"))
            return GroundVehicleRole.ChocksCones;
        if (t.Contains("cobus") || t.Contains("airportbus") ||
            t.Contains("airport_bus") ||
            t.Contains("passengerbus") ||
            t.Contains("passenger_bus") ||
            t.Contains("passenger bus"))
            return GroundVehicleRole.Cobus;
        if (t.Contains("uld") || t.Contains("cargo_loader") ||
            t.Contains("cargoloader") ||
            t.Contains("container_loader") ||
            t.Contains("maindeck"))
            return GroundVehicleRole.UldLoader;
        if (t.Contains("aircondition") ||
            t.Contains("air_condition") ||
            t.Contains("preconditioned") || t.Contains("_acu") ||
            t.Contains("acu_") || t.Contains("_pca") ||
            t.Contains("pca_"))
            return GroundVehicleRole.AirConditioningUnit;
        if (t.Contains("airstart") || t.Contains("air_start") ||
            t.Contains("starterunit") ||
            t.Contains("starter_unit") || t.Contains("_asu") ||
            t.Contains("asu_"))
            return GroundVehicleRole.AirStartUnit;
        if (t.Contains("deic") || t.Contains("de-ic") ||
            t.Contains("anti-ic") || t.Contains("antiic"))
            return GroundVehicleRole.DeicingTruck;
        if (t.Contains("lavatory") || t.Contains("toilet") ||
            t.Contains("waste") || t.Contains("sewage"))
            return GroundVehicleRole.LavatoryTruck;
        if (t.Contains("potable") || t.Contains("water"))
            return GroundVehicleRole.PotableWaterTruck;
        if (t.Contains("clean")) return GroundVehicleRole.CleaningTruck;
        if (t.Contains("groundpower") || t.Contains("ground_power") ||
            t.Contains("gpu")) return GroundVehicleRole.GroundPowerUnit;
        if (t.Contains("catering")) return GroundVehicleRole.Catering;
        if (t.Contains("baggage") &&
            (t.Contains("loader") || t.Contains("belt")))
            return GroundVehicleRole.BaggageLoader;
        if (t.Contains("baggage") || t.Contains("cart") ||
            t.Contains("dolly"))
            return GroundVehicleRole.BaggageCart;
        if (t.Contains("stair") || t.Contains("boarding"))
            return GroundVehicleRole.BoardingStairs;
        if (t.Contains("fuel")) return GroundVehicleRole.FuelTruck;
        if (t.Contains("pushback") || t.Contains("towbar") ||
            t.Contains("tug"))
            return GroundVehicleRole.PushbackTug;
        return null;
    }
}
