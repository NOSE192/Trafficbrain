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
    Passenger, RampAgent, Ambulift, CrewVan,
    // Test 163: ULD/pallet cargo unit (companion on cargo wagon).
    CargoUld
}

public sealed record GroundAnimSegment(
    string Name, double From, double To, double Fps, bool Loop);
public sealed record GroundAnimChannel(
    string Name, string SimVar, double Initial,
    GroundAnimSegment[] Segments);
public sealed record GroundVehicleModel(
    string Title, GroundVehicleRole Role, string? IcaoAirline,
    string Source, string[]? AnimVars = null,
    string? CouatlType = null, string? TrailerTitle = null,
    string? AttachTitle = null, double[]? AttachXyz = null,
    GroundAnimChannel[]? Channels = null, string? Folder = null);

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
            new[] { "FSDT_Van_Passengers", "ASO_CrewVan",
                    "Crew Van" },
        [GroundVehicleRole.CargoUld] =
            new[] { "FSDT_Pallet_AKE", "FSDT_Pallet_Cargo_01" },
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
            // Test 164: RoleFor already classified by folder/
            // Couatl type; IsExcludedTitle here re-discarded
            // _man/woman/crew titles (belt loader, stairs,
            // cleaning crew). Only editor objects stay out.
            gsx = _models.Where(m => m.Role == role &&
                !IsEditorObject(m.Title)).ToList();
        // Test 164: shortest-title ordering picked loose
        // pieces (cargo dolly as baggage cart). Pin roles to
        // their verified GSX folder when present.
        var folders = new Dictionary<GroundVehicleRole, string>
        {
            [GroundVehicleRole.Catering] = "FSDT_Van_Catering",
            [GroundVehicleRole.BaggageLoader] =
                "FSDT_Baggage_Loader_Man",
            [GroundVehicleRole.BaggageCart] = "FSDT_BaggageWagon",
            [GroundVehicleRole.FuelTruck] =
                "FSDT_FuelTruck_Mercedes",
            [GroundVehicleRole.LavatoryTruck] =
                "FSDT_Lavatory_Truck",
            [GroundVehicleRole.PotableWaterTruck] =
                "FSDT_Water_Truck",
            [GroundVehicleRole.UldLoader] = "FSDT_Cargo_Loader",
            [GroundVehicleRole.CrewVan] = "FSDT_Van_Passengers",
            [GroundVehicleRole.Cobus] = "FSDT_Cobus",
        };
        if (folders.TryGetValue(role, out var dir))
        {
            var ok = gsx.Where(m => m.Folder != null &&
                m.Folder.StartsWith(dir,
                    StringComparison.OrdinalIgnoreCase)).ToList();
            if (ok.Count > 0) gsx = ok;
        }
        var ordered = gsx
            .OrderByDescending(m => airlineIcao != null &&
                string.Equals(m.IcaoAirline, airlineIcao,
                    StringComparison.OrdinalIgnoreCase))
            .ThenBy(m => m.Title.Length)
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
    public GroundVehicleModel? ModelFor(string title)
    {
        lock (_sync)
            return _models.FirstOrDefault(m => m.Title.Equals(
                title, StringComparison.OrdinalIgnoreCase));
    }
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
                            !IsEditorObject(m.Title)));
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

    // Test 163 (inspected on Jon's PC, GSX real folders):
    // role comes from the [Couatl] type + folder, never from
    // title keywords alone. Keyword classification put the
    // cleaning crew in catering, the passenger van as
    // passenger, BUSINESS passengers as cobus ("passenger_bus"
    // inside "passenger_business"), the water TANK alone as
    // the water truck and excluded the belt-loader man
    // ("_man"). Animation channels, trailer and attach_object
    // driver are read from the same sim.cfg: GSX animates by
    // writing frame numbers into reused A-vars, not LVars.
    private sealed class CfgEntry
    {
        public string? Title, Airline, Model, CouatlType, Trailer;
    }

    private static void ParseSimCfg(string cfgPath,
        List<GroundVehicleModel> into)
    {
        var folder = Path.GetFileName(
            Path.GetDirectoryName(cfgPath) ?? "");
        var entries = new List<CfgEntry>();
        CfgEntry? cur = null;
        var section = "";
        string? couatlType = null, attach = null;
        double[]? attachXyz = null;
        var channels = new Dictionary<string,
            (string SimVar, double Initial,
             List<GroundAnimSegment> Segs)>(
            StringComparer.OrdinalIgnoreCase);
        foreach (var raw in File.ReadLines(cfgPath))
        {
            var line = raw.Trim();
            if (line.StartsWith("["))
            {
                section = line.Trim('[', ']')
                    .ToLowerInvariant();
                if (section.StartsWith("fltsim"))
                { cur = new CfgEntry(); entries.Add(cur); }
                continue;
            }
            var eq = line.IndexOf('=');
            if (eq < 0) continue;
            var key = line[..eq].Trim().ToLowerInvariant();
            var value = line[(eq + 1)..].Trim()
                .Split(';')[0].Trim().Trim('"');
            if (section.StartsWith("fltsim") && cur != null)
            {
                if (key == "title") cur.Title = value;
                else if (key == "icao_airline")
                    cur.Airline = value;
                else if (key == "model") cur.Model = value;
                else if (key == "couatl.type")
                    cur.CouatlType = value;
                else if (key == "couatl.trailer")
                    cur.Trailer = value;
                else if (key.StartsWith("couatl.anim_"))
                    ParseAnim(key[7..], value, channels);
            }
            else if (section == "couatl")
            {
                if (key == "type") couatlType = value;
                else if (key == "attach_object")
                    attach = value.Split(',')[0].Trim();
                else if (key == "attach_xyz")
                    attachXyz = value.Split(',')
                        .Select(x => double.TryParse(
                            x.Trim(),
                            System.Globalization.NumberStyles.Any,
                            System.Globalization.CultureInfo
                                .InvariantCulture, out var d)
                            ? d : 0).ToArray();
                else if (key.StartsWith("anim_"))
                    ParseAnim(key, value, channels);
            }
        }
        if (folder.Contains("Staircase_Ladder",
                StringComparison.OrdinalIgnoreCase) &&
            channels.Count == 0)
            channels["lift"] = ("LIGHT HEADLIGHT INTENSITY", 0,
                new List<GroundAnimSegment>
                { new("lift", 0, 100, 10, false) });
        var chans = channels
            .Where(kv => kv.Value.SimVar.Length > 0)
            .Select(kv => new GroundAnimChannel(kv.Key,
                kv.Value.SimVar, kv.Value.Initial,
                kv.Value.Segs.ToArray())).ToArray();
        foreach (var e in entries)
        {
            if (string.IsNullOrWhiteSpace(e.Title)) continue;
            var type = e.CouatlType ?? couatlType;
            var role = RoleFor(folder, type, e.Title);
            if (role == null) continue;
            if (into.Any(m => m.Title.Equals(e.Title,
                    StringComparison.OrdinalIgnoreCase)))
                continue;
            into.Add(new GroundVehicleModel(e.Title, role.Value,
                string.IsNullOrWhiteSpace(e.Airline)
                    ? null : e.Airline, "GSX",
                Array.Empty<string>(), type, e.Trailer,
                attach, attachXyz, chans, folder));
        }
    }

    private static void ParseAnim(string key, string value,
        Dictionary<string, (string SimVar, double Initial,
            List<GroundAnimSegment> Segs)> channels)
    {
        var rest = key[5..];
        var parts = value.Split(' ',
            StringSplitOptions.RemoveEmptyEntries);
        var inv = System.Globalization.CultureInfo
            .InvariantCulture;
        var style = System.Globalization.NumberStyles.Any;
        if (parts.Length >= 2 &&
            double.TryParse(parts[^1], style, inv,
                out var init) &&
            !double.TryParse(parts[0], style, inv, out _))
        {
            var simvar = string.Join(" ", parts[..^1])
                .ToUpperInvariant();
            if (!channels.ContainsKey(rest))
                channels[rest] = (simvar, init,
                    new List<GroundAnimSegment>());
            return;
        }
        if (parts.Length < 3 ||
            !double.TryParse(parts[0], style, inv,
                out var from) ||
            !double.TryParse(parts[1], style, inv, out var to) ||
            !double.TryParse(parts[2], style, inv, out var fps))
            return;
        // Segment belongs to the longest known channel that
        // prefixes it (marshaller_idle_walk -> marshaller).
        var chan = channels.Keys
            .Where(k => rest.StartsWith(k + "_",
                StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(k => k.Length)
            .FirstOrDefault();
        if (chan == null)
        {
            var cut = rest.LastIndexOf('_');
            if (cut <= 0) return;
            chan = rest[..cut];
            if (!channels.ContainsKey(chan))
                channels[chan] = ("", 0,
                    new List<GroundAnimSegment>());
        }
        var seg = rest[(chan.Length + 1)..];
        var segs = channels[chan].Segs;
        if (segs.Any(x => x.Name == seg)) return;
        segs.Add(new GroundAnimSegment(seg, from, to, fps,
            parts.Any(x => x.Equals("loop",
                StringComparison.OrdinalIgnoreCase))));
    }

    private static GroundVehicleRole? RoleFor(string folder,
        string? couatlType, string title)
    {
        var f = folder.ToLowerInvariant();
        var t = (couatlType ?? "").ToLowerInvariant();
        // Components never spawn alone: tanks, towbar pieces,
        // fuel trailer, luggages, drivers, editor/props.
        if (t is "fueltrailer" or "baggagewagontowbar" or
                "cargowagontowbar" ||
            f.Contains("_tank") || f.Contains("luggages") ||
            f.Contains("safedock") || f.Contains("font") ||
            f.Contains("lights") || f.Contains("pointer") ||
            f.Contains("barrier") || f.Contains("seats") ||
            f.Contains("corridor") || f.Contains("trolley") ||
            f.Contains("bypasspin") ||
            f.Contains("seated") ||
            // Test 164: Contains also matched
            // fsdt_fueltruck_mercedes, killing every GSX
            // fuel truck (log: 0 candidates). Only the bare
            // Mercedes chassis component is excluded.
            f.StartsWith("fsdt_truck_mercedes"))
            return null;
        if (f.Contains("van_catering"))
            return GroundVehicleRole.Catering;
        if (f.Contains("van_passengers"))
            return GroundVehicleRole.CrewVan;
        if (f.Contains("cleaning"))
            return GroundVehicleRole.CleaningTruck;
        if (f.Contains("catering_man") ||
            f.Contains("catering_woman"))
            return GroundVehicleRole.RampAgent;
        return t switch
        {
            "catering" => GroundVehicleRole.Catering,
            "gsxcleaningcrew" =>
                GroundVehicleRole.CleaningTruck,
            "lavatorytruck" =>
                GroundVehicleRole.LavatoryTruck,
            "watertruck" =>
                GroundVehicleRole.PotableWaterTruck,
            "fueltruck" => GroundVehicleRole.FuelTruck,
            "deice" => GroundVehicleRole.DeicingTruck,
            "baggageloader" => GroundVehicleRole.UldLoader,
            "gsxloaderman" =>
                GroundVehicleRole.BaggageLoader,
            "baggagewagon" or "cargowagon" =>
                GroundVehicleRole.BaggageCart,
            "passengerbus" => GroundVehicleRole.Cobus,
            "staircase" =>
                GroundVehicleRole.BoardingStairs,
            "pushback" or "pushbackremote" =>
                GroundVehicleRole.PushbackTug,
            "followme" => GroundVehicleRole.FollowMe,
            "gsxmarshaller" => GroundVehicleRole.Marshaller,
            "gsxwingwalker" => GroundVehicleRole.Wingwalker,
            "gsxjetwaypassenger" =>
                GroundVehicleRole.Passenger,
            "gsxjetwaycrew" or "gsxcargoloaderman" or
            "gsxstaircaseman" or "gsxfuelman" =>
                GroundVehicleRole.RampAgent,
            "uld" => GroundVehicleRole.CargoUld,
            _ => Classify(title)
        };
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
            t.Contains("passenger_bus_") ||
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
        if (t.Contains("van_passengers"))
            return GroundVehicleRole.CrewVan;
        if (t.Contains("passenger") && !t.Contains("seated") &&
            !t.Contains("_bus_") && !t.Contains("bus_3000"))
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
