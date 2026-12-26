using System.IO;
using System.Text.Json;
using Serilog;
using TrafficBrain.SimInterface;

namespace TrafficBrain.Core;

/// Test 176 FSLTL-only test catalog. Airline variants are the
/// 114 operators / 206 type combinations in Jon's
/// airlinetypes.json; the type list is those 49 types plus the
/// 78-type FSLTL profile catalog (97 unique types). No AIG or
/// FS Traffic titles are ever generated here: every spawn asks
/// SimConnect for one exact FSLTL_<TYPE>_<AIRLINE> title (or
/// FSLTL_<TYPE>_ZZZZ for a type-only button) and fails visibly
/// instead of substituting another model if it is not installed.
internal static class FsltlCatalog
{
    public static readonly IReadOnlyDictionary<string,
        (string Type, int Count)[]> AirlineVariants =
        new Dictionary<string, (string Type, int Count)[]>(
            StringComparer.OrdinalIgnoreCase)
    {
        ["AAL"] = new[] { ("A21N", 1), ("B772", 2), ("B788", 2) },
        ["ACA"] = new[] { ("A333", 1) },
        ["ACR"] = new[] { ("C172", 1) },
        ["AEA"] = new[] { ("A320", 1), ("B38M", 7), ("B738", 21), ("B788", 3), ("B789", 6) },
        ["AEE"] = new[] { ("A21N", 2) },
        ["AFR"] = new[] { ("A320", 4), ("A321", 1), ("B772", 1), ("BCS1", 1), ("BCS3", 4) },
        ["AME"] = new[] { ("A332", 1) },
        ["AMX"] = new[] { ("B788", 1), ("B789", 3) },
        ["ANE"] = new[] { ("AT76", 2), ("CRJX", 24) },
        ["AOM"] = new[] { ("H25B", 1) },
        ["ARG"] = new[] { ("A332", 1) },
        ["AVA"] = new[] { ("B788", 4) },
        ["AZG"] = new[] { ("B77L", 1) },
        ["AZU"] = new[] { ("B788", 1) },
        ["BAW"] = new[] { ("A20N", 1), ("A21N", 2), ("A319", 1), ("B78X", 1) },
        ["BCS"] = new[] { ("A306", 1) },
        ["BEL"] = new[] { ("A319", 1), ("A320", 2), ("A333", 3) },
        ["BVR"] = new[] { ("GLEX", 1) },
        ["CCA"] = new[] { ("A359", 1), ("B789", 2) },
        ["CFG"] = new[] { ("A20N", 1), ("A320", 1), ("A321", 1) },
        ["CSN"] = new[] { ("B789", 1) },
        ["CTN"] = new[] { ("BCS1", 1) },
        ["CXI"] = new[] { ("B738", 1) },
        ["DAH"] = new[] { ("B737", 1), ("B738", 4) },
        ["DLH"] = new[] { ("A20N", 2), ("A319", 1), ("A320", 5), ("A321", 2), ("A359", 1) },
        ["EAX"] = new[] { ("P06T", 1), ("P208", 5), ("SIRA", 2) },
        ["EDW"] = new[] { ("A20N", 1), ("A320", 2) },
        ["EFW"] = new[] { ("A321", 1) },
        ["EIN"] = new[] { ("A320", 1) },
        ["EJU"] = new[] { ("A20N", 2), ("A21N", 1), ("A319", 9), ("A320", 7), ("C172", 1) },
        ["ELI"] = new[] { ("E55P", 1) },
        ["ELY"] = new[] { ("B739", 1) },
        ["ENT"] = new[] { ("B38M", 3) },
        ["ETR"] = new[] { ("A333", 1) },
        ["EVE"] = new[] { ("A333", 1), ("A339", 1), ("A359", 1) },
        ["EWG"] = new[] { ("A20N", 1), ("A21N", 2), ("A319", 1), ("A320", 5) },
        ["EXS"] = new[] { ("B738", 1) },
        ["EZS"] = new[] { ("A20N", 2), ("A21N", 1), ("A320", 3) },
        ["EZY"] = new[] { ("A319", 8), ("A320", 4) },
        ["FFN"] = new[] { ("C172", 1) },
        ["FIN"] = new[] { ("A321", 1) },
        ["FJO"] = new[] { ("E550", 1) },
        ["FPO"] = new[] { ("B738", 1) },
        ["FYS"] = new[] { ("C172", 15), ("DA42", 1), ("P06T", 1) },
        ["GTI"] = new[] { ("B744", 1) },
        ["HOP"] = new[] { ("E190", 3) },
        ["IBB"] = new[] { ("E295", 4) },
        ["IBE"] = new[] { ("A20N", 19), ("A21N", 2), ("A319", 3), ("A320", 6), ("A321", 7), ("A332", 6), ("A333", 1), ("A359", 7) },
        ["IBS"] = new[] { ("A21N", 6), ("A320", 7) },
        ["INI"] = new[] { ("C560", 1) },
        ["ITY"] = new[] { ("A320", 1), ("A339", 1), ("BCS3", 1) },
        ["JAF"] = new[] { ("E295", 1) },
        ["JDI"] = new[] { ("CL35", 1) },
        ["KAC"] = new[] { ("A339", 1) },
        ["KAL"] = new[] { ("B789", 1) },
        ["KLM"] = new[] { ("A21N", 3), ("B738", 1) },
        ["LAN"] = new[] { ("B789", 1) },
        ["LGL"] = new[] { ("E295", 1) },
        ["LHX"] = new[] { ("A319", 1) },
        ["LOT"] = new[] { ("B38M", 1) },
        ["LPE"] = new[] { ("B789", 1) },
        ["LUC"] = new[] { ("E550", 1) },
        ["LVL"] = new[] { ("A332", 2) },
        ["MAC"] = new[] { ("A320", 5) },
        ["MAF"] = new[] { ("B752", 1) },
        ["MBU"] = new[] { ("A20N", 2) },
        ["MSC"] = new[] { ("A20N", 2) },
        ["MSR"] = new[] { ("A20N", 1), ("A21N", 1), ("B738", 1) },
        ["NIA"] = new[] { ("A320", 1) },
        ["NJE"] = new[] { ("C56X", 1), ("C68A", 1), ("E55P", 1) },
        ["NMA"] = new[] { ("A320", 1), ("A321", 2) },
        ["NOS"] = new[] { ("B38M", 1) },
        ["NOZ"] = new[] { ("B38M", 2), ("B738", 3) },
        ["NSZ"] = new[] { ("B38M", 5), ("B738", 7) },
        ["OCN"] = new[] { ("A320", 2) },
        ["PAV"] = new[] { ("C525", 1) },
        ["PGT"] = new[] { ("A20N", 2), ("A21N", 1) },
        ["QFY"] = new[] { ("P06T", 1), ("P208", 4) },
        ["QTR"] = new[] { ("A359", 1), ("B77L", 1), ("B77W", 2), ("B789", 1) },
        ["RAM"] = new[] { ("B38M", 9), ("B738", 13), ("B789", 1), ("E190", 3) },
        ["RIS"] = new[] { ("DA42", 1) },
        ["RJA"] = new[] { ("A20N", 1) },
        ["ROG"] = new[] { ("DA42", 2) },
        ["ROT"] = new[] { ("B738", 1) },
        ["RYR"] = new[] { ("A320", 3), ("B38M", 28), ("B738", 63) },
        ["SAS"] = new[] { ("A20N", 3) },
        ["SAZ"] = new[] { ("CL60", 1) },
        ["SIA"] = new[] { ("A359", 1) },
        ["SVA"] = new[] { ("A21N", 1) },
        ["SVW"] = new[] { ("GLEX", 1) },
        ["SWR"] = new[] { ("A20N", 1), ("BCS1", 1) },
        ["SWT"] = new[] { ("B752", 1) },
        ["TAM"] = new[] { ("B789", 3) },
        ["TAP"] = new[] { ("A20N", 2), ("A21N", 2), ("A319", 3), ("A320", 3), ("A321", 1), ("E190", 1), ("E195", 2) },
        ["TDR"] = new[] { ("A320", 1) },
        ["THY"] = new[] { ("A21N", 4), ("A321", 2), ("A333", 1) },
        ["TRA"] = new[] { ("A21N", 1), ("B738", 3) },
        ["TSC"] = new[] { ("A21N", 1) },
        ["TUI"] = new[] { ("B38M", 2), ("B738", 3) },
        ["TVF"] = new[] { ("A20N", 3), ("B738", 6) },
        ["UAE"] = new[] { ("A388", 1), ("B77L", 1), ("B77W", 1) },
        ["ULC"] = new[] { ("GLEX", 1) },
        ["UNI"] = new[] { ("LJ45", 1) },
        ["VIR"] = new[] { ("A339", 1) },
        ["VJH"] = new[] { ("E35L", 2) },
        ["VJT"] = new[] { ("GLEX", 1) },
        ["VLG"] = new[] { ("A20N", 1), ("A21N", 3), ("A319", 1), ("A320", 41), ("A321", 10) },
        ["VOE"] = new[] { ("A320", 5) },
        ["VOR"] = new[] { ("DA62", 1) },
        ["WFA"] = new[] { ("G2CA", 2), ("P208", 1) },
        ["WFL"] = new[] { ("A359", 2) },
        ["WMT"] = new[] { ("A21N", 10), ("A320", 3), ("A321", 1) },
        ["WUK"] = new[] { ("A21N", 2) },
        ["WZZ"] = new[] { ("A21N", 4), ("A321", 1) },
    };

    // FSLTL types in airlinetypes.json that have no entry in the
    // 78-type airliner profile catalog yet (GA / business jets).
    // Approximate public dimensions/weights; enough for stand
    // fit and a static test spawn, to refine per type later.
    private static readonly Dictionary<string, AircraftTypeProfile>
        ExtraTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["C172"] = Small("C172", "Cessna 172 Skyhawk", 11.0, 8.3, 4, 767, 1157, 62, 0.43),
        ["C525"] = Biz("C525", "Cessna CitationJet CJ1", 14.3, 12.9, 7, 2998, 4867, 108, 0.71),
        ["C560"] = Biz("C560", "Cessna Citation V", 15.9, 14.9, 9, 4395, 7394, 112, 0.75),
        ["C56X"] = Biz("C56X", "Cessna Citation Excel", 16.9, 15.8, 9, 5450, 9163, 112, 0.75),
        ["C68A"] = Biz("C68A", "Cessna Citation Latitude", 22.1, 18.9, 9, 8150, 13890, 112, 0.80),
        ["CL35"] = Biz("CL35", "Bombardier Challenger 350", 21.0, 20.9, 10, 9400, 18416, 120, 0.83),
        ["CL60"] = Biz("CL60", "Bombardier Challenger 604", 19.6, 20.9, 12, 12202, 21863, 120, 0.82),
        ["DA42"] = Small("DA42", "Diamond DA42 Twin Star", 13.4, 8.6, 4, 1350, 1999, 76, 0.44),
        ["DA62"] = Small("DA62", "Diamond DA62", 14.5, 9.2, 7, 1600, 2300, 78, 0.44),
        ["E35L"] = Biz("E35L", "Embraer Legacy 600", 21.2, 26.3, 13, 13400, 22500, 125, 0.80),
        ["E550"] = Biz("E550", "Embraer Legacy 500", 20.2, 20.4, 9, 10100, 17400, 115, 0.83),
        ["E55P"] = Biz("E55P", "Embraer Phenom 300", 15.9, 15.9, 7, 5400, 8150, 110, 0.78),
        ["G2CA"] = Small("G2CA", "Tecnam P2002 Sierra", 8.5, 6.6, 2, 380, 600, 55, 0.35),
        ["GLEX"] = Biz("GLEX", "Bombardier Global Express", 28.6, 30.3, 14, 23800, 45132, 135, 0.88),
        ["H25B"] = Biz("H25B", "Hawker 800XP", 15.7, 15.6, 9, 7090, 12701, 115, 0.80),
        ["LJ45"] = Biz("LJ45", "Learjet 45", 14.6, 17.7, 9, 5800, 9752, 115, 0.81),
        ["P06T"] = Small("P06T", "Tecnam P2006T", 11.4, 8.7, 4, 920, 1230, 68, 0.42),
        ["P208"] = Small("P208", "Cessna 208 Caravan", 15.9, 12.7, 13, 2145, 3970, 79, 0.48),
        ["SIRA"] = Small("SIRA", "Tecnam P2002 Sierra", 8.5, 6.6, 2, 380, 600, 55, 0.35),
    };

    private static AircraftTypeProfile Small(string type, string model,
        double span, double length, int seats, double oew, double mtow,
        double vapp, double mach) => new(type, model, "Generic", "EU",
        AircraftRole.GeneralAviation, span, length, seats, oew,
        mtow * 0.96, mtow, mtow * 0.98, mtow * 0.92, mtow * 0.90,
        vapp - 7, vapp, mach, 25, 10);

    private static AircraftTypeProfile Biz(string type, string model,
        double span, double length, int seats, double oew, double mtow,
        double vapp, double mach) => new(type, model, "Generic", "US",
        AircraftRole.GeneralAviation, span, length, seats, oew,
        mtow * 0.90, mtow, mtow * 0.92, mtow * 0.88, mtow * 0.82,
        vapp - 7, vapp, mach, 32, 10);

    public static IReadOnlyList<AircraftTypeProfile> Types =>
        AircraftProfileCatalog.All.Values.Select(p => p.Type)
            .Concat(ExtraTypes.Values)
            .GroupBy(t => t.IcaoType, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderBy(t => t.IcaoType, StringComparer.OrdinalIgnoreCase)
            .ToList();

    public static AircraftTypeProfile TypeProfile(string type)
    {
        type = type.ToUpperInvariant();
        if (ExtraTypes.TryGetValue(type, out var extra))
            return extra;
        if (AircraftProfileCatalog.All.TryGetValue(type,
                out var known))
            return known.Type;
        // Scanned cargo variants (B77LF, A332F, B738F...):
        // base profile, cargo role, real ICAO code kept.
        var baseType = type.EndsWith("F") ? type[..^1] : type;
        if (baseType == "B77L") baseType = "B77F";
        var profile = AircraftProfileCatalog
            .GetOrDefault(baseType).Type;
        return profile with
        {
            IcaoType = type,
            Role = type.EndsWith("F")
                ? AircraftRole.CargoAirliner : profile.Role,
            // Un carguero no lleva pasajeros aunque herede el
            // perfil base de pasaje (B738F no son 189 pax).
            Seats = type.EndsWith("F") ? 0 : profile.Seats
        };
    }

    /// One spawnable instance: the real type profile (stand fit,
    /// speeds, weights) carrying the chosen airline so identity,
    /// callsign, timetable logo and stand preference agree.
    public static AircraftInstance Instance(string type,
        string? airlineIcao)
    {
        var profile = TypeProfile(type);
        if (!string.IsNullOrWhiteSpace(airlineIcao))
            profile = profile with
            {
                Airline = airlineIcao.Trim().ToUpperInvariant()
            };
        var passengers = (int)Math.Round(profile.Seats * 0.85);
        var load = new FlightLoad(
            Passengers: passengers,
            BaggageKg: passengers * 16.0,
            CargoKg: Math.Min(1800, profile.MaxTakeoffWeightKg * 0.02),
            CateringKg: Math.Min(900, 40 + passengers * 2.0),
            FuelKg: profile.MaxTakeoffWeightKg * 0.22,
            LandingFuelKg: profile.MaxTakeoffWeightKg * 0.10);
        return new AircraftInstance(profile, load);
    }


    // ---- Test 179: real installed-title index ----
    // Jon's sim proved the invented FSLTL_<TYPE>_<ICAO> pattern
    // wrong: airline titles are e.g. "FSLTL A20N BAW British
    // Airways" and "FSLTL_A388_UAE-Emirates", many catalog types
    // are not in FSLTL at all, and B38M lives inside B738 cfg
    // variations. So scan the installed fsltl* packages'
    // aircraft.cfg files (same idea as the GSX scan) and spawn
    // only titles that really exist on this machine.
    public sealed record InstalledTitle(string Title, string Type,
        string Airline, string Folder);
    private static List<InstalledTitle> _installed = new();
    public static bool IndexLoaded => _installed.Count > 0;
    public static int InstalledCount => _installed.Count;

    public static void LoadIndex(IEnumerable<string> communityRoots,
        string? cachePath = null)
    {
        try
        {
            if (cachePath != null && File.Exists(cachePath) &&
                (DateTime.UtcNow -
                 File.GetLastWriteTimeUtc(cachePath)).TotalDays < 7)
            {
                var cached = JsonSerializer.Deserialize
                    <List<InstalledTitle>>(
                        File.ReadAllText(cachePath));
                if (cached is { Count: > 0 })
                {
                    _installed = Dedupe(cached);
                    Log.Information(
                        "✈ FSLTL títulos reales: {Count} desde caché",
                        _installed.Count);
                    return;
                }
            }
            var found = new List<InstalledTitle>();
            foreach (var root in communityRoots.Distinct(
                         StringComparer.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(root) ||
                    !Directory.Exists(root)) continue;
                foreach (var pkg in Directory.EnumerateDirectories(
                             root, "fsltl*"))
                {
                    var dir = Path.Combine(pkg, "SimObjects",
                        "Airplanes");
                    if (!Directory.Exists(dir)) continue;
                    foreach (var cfg in Directory.EnumerateFiles(
                                 dir, "aircraft.cfg",
                                 SearchOption.AllDirectories))
                    {
                        try { ParseCfg(cfg, found); }
                        catch { /* unreadable cfg: skip */ }
                    }
                }
            }
            _installed = Dedupe(found);
            Log.Information(
                "✈ FSLTL títulos reales escaneados: {Count} " +
                "({Types} tipos, {Airlines} aerolíneas)",
                _installed.Count,
                _installed.Select(t => t.Type).Distinct().Count(),
                _installed.Select(t => t.Airline).Distinct().Count());
            if (cachePath != null && _installed.Count > 0)
                File.WriteAllText(cachePath,
                    JsonSerializer.Serialize(_installed));
        }
        catch (Exception ex)
        {
            Log.Warning(ex,
                "✈ FSLTL scan falló; catálogo sin verificar");
        }
    }

    private static List<InstalledTitle> Dedupe(
        List<InstalledTitle> list) => list
        .Where(t => !string.IsNullOrWhiteSpace(t.Title) &&
            !t.Title.Contains("STUB",
                StringComparison.OrdinalIgnoreCase) &&
            !t.Title.Contains("Asobo",
                StringComparison.OrdinalIgnoreCase))
        .GroupBy(t => t.Title, StringComparer.OrdinalIgnoreCase)
        .Select(g => g.First()).ToList();

    private static void ParseCfg(string cfg,
        List<InstalledTitle> into)
    {
        var folder = Path.GetFileName(
            Path.GetDirectoryName(cfg) ?? "");
        string? generalType = null;
        string? title = null, airline = null, type = null;
        var inFltsim = false;
        void Flush()
        {
            if (title != null)
                into.Add(new InstalledTitle(title,
                    (type ?? generalType ?? "").ToUpperInvariant(),
                    (airline ?? "ZZZZ").ToUpperInvariant(),
                    folder));
            title = airline = type = null;
        }
        foreach (var raw in File.ReadLines(cfg))
        {
            var line = raw.Trim();
            if (line.StartsWith("["))
            {
                if (inFltsim) Flush();
                inFltsim = line.StartsWith("[FLTSIM",
                    StringComparison.OrdinalIgnoreCase);
                continue;
            }
            var eq = line.IndexOf('=');
            if (eq < 0) continue;
            var key = line[..eq].Trim().TrimStart(';')
                .ToLowerInvariant();
            var value = line[(eq + 1)..].Split(';')[0]
                .Trim().Trim('"');
            if (!inFltsim)
            {
                if (key == "icao_type_designator")
                    generalType = value;
                continue;
            }
            if (key == "title") title = value;
            else if (key == "icao_airline") airline = value;
            else if (key == "icao_type_designator") type = value;
        }
        if (inFltsim) Flush();
    }

    /// Scanned types, unique (no duplicates), with a profile.
    public static IReadOnlyList<AircraftTypeProfile>
        InstalledTypes => _installed
            .Select(t => t.Type)
            .Where(t => t.Length >= 3)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(t => t, StringComparer.OrdinalIgnoreCase)
            .Select(TypeProfile).ToList();

    /// Scanned airlines -> unique types with title counts.
    public static IReadOnlyDictionary<string,
        (string Type, int Count)[]> InstalledAirlines =>
        _installed
            .Where(t => t.Airline.Length == 3 &&
                        t.Airline != "ZZZZ")
            .GroupBy(t => t.Airline,
                StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key.ToUpperInvariant(),
                g => g.GroupBy(t => t.Type,
                        StringComparer.OrdinalIgnoreCase)
                    .Select(x => (Type: x.Key.ToUpperInvariant(),
                        Count: x.Count()))
                    .OrderBy(x => x.Type).ToArray(),
                StringComparer.OrdinalIgnoreCase);

    /// Real titles to try, best first. Airline button: that
    /// airline+type titles, then generic ZZZZ of the type.
    /// Type button: ZZZZ first, then any livery of the type.
    /// Empty = not installed; caller must say so, not mark ✓.
    public static string[] ResolveTitles(string type,
        string? airline)
    {
        type = type.ToUpperInvariant();
        var ofType = _installed.Where(t => t.Type.Equals(
            type, StringComparison.OrdinalIgnoreCase)).ToList();
        if (ofType.Count == 0) return Array.Empty<string>();
        int Rank(InstalledTitle t)
        {
            var plain = t.Title.Equals(
                $"FSLTL_{type}_{t.Airline}",
                StringComparison.OrdinalIgnoreCase) ? 0 : 1;
            var special = t.Folder.Contains("_VA") ||
                t.Folder.Contains("_VTSM") ||
                t.Folder.Contains("WHITETAIL") ||
                t.Folder.EndsWith("_NC") ||
                t.Folder.EndsWith("_OC") ? 2 : 0;
            return plain + special;
        }
        IEnumerable<InstalledTitle> ordered;
        if (!string.IsNullOrWhiteSpace(airline))
        {
            var al = airline.Trim().ToUpperInvariant();
            ordered = ofType
                .Where(t => t.Airline == al)
                .OrderBy(Rank).ThenBy(t => t.Title.Length)
                .Concat(ofType.Where(t => t.Airline == "ZZZZ"));
        }
        else
        {
            ordered = ofType
                .OrderBy(t => t.Airline == "ZZZZ" ? 0 : 1)
                .ThenBy(Rank).ThenBy(t => t.Title.Length);
        }
        return ordered.Select(t => t.Title)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(6).ToArray();
    }

    public static string Title(string type, string? airlineIcao) =>
        $"FSLTL_{type.ToUpperInvariant()}_" +
        (string.IsNullOrWhiteSpace(airlineIcao)
            ? "ZZZZ"
            : airlineIcao.Trim().ToUpperInvariant());

    // ---- Operational fleet choice (Test 185 surprise round) ----
    // GATE/TAXI/TAKEOFF/LANDING used to be A20N/Generic forever:
    // identity rotated airlines but the model/profile did not.
    // Choose from titles that really exist in Jon's FSLTL install
    // (type + airline together), weighted like a real airport
    // (narrowbodies common, heavies rare, cargo/GA occasional),
    // and let the caller reject candidates that do not fit the
    // runway/stand/wind. The profile, load, identity, exact
    // SimConnect titles and ATC wake/speeds then all describe
    // the same aircraft.
    public sealed record OperationalChoice(
        AircraftInstance Instance, string[] Titles,
        string Type, string Airline);

    /// True only when the type has an explicit profile (catalog
    /// or extra GA/biz list, cargo variant of a known base).
    /// Unknown scanned types must not fly with an A320 profile
    /// under another name (auditoría 185).
    public static bool HasRealProfile(string type)
    {
        type = type.ToUpperInvariant();
        if (ExtraTypes.ContainsKey(type) ||
            AircraftProfileCatalog.All.ContainsKey(type))
            return true;
        var baseType = type.EndsWith("F") ? type[..^1] : type;
        if (baseType == "B77L") baseType = "B77F";
        return type.EndsWith("F") &&
               AircraftProfileCatalog.All.ContainsKey(baseType);
    }

    public static OperationalChoice? ChooseOperational(
        Random random, double sectorKm,
        Func<AircraftInstance, bool>? fits = null,
        int attempts = 80)
    {
        // Auditoría 184: sin índice escaneado NO se inventan
        // títulos FSLTL_<tipo>_<aerolínea> (Test 179 demostró
        // que la mayoría no existen). Sin escaneo, no hay
        // vuelo operacional y el caller lo dice.
        if (!IndexLoaded) return null;
        var pool = new List<(string Type, string Airline,
            int Weight)>();
        foreach (var g in _installed
                     .Where(t => t.Type.Length >= 3 &&
                                 t.Airline.Length == 3 &&
                                 t.Airline != "ZZZZ" &&
                                 HasRealProfile(t.Type))
                     .GroupBy(t => (t.Type, t.Airline)))
            pool.Add((g.Key.Type, g.Key.Airline,
                Math.Min(12, g.Count())));
        if (pool.Count == 0) return null;

        double TypeWeight(string type)
        {
            var p = TypeProfile(type);
            return p.Role switch
            {
                AircraftRole.GeneralAviation => 0.35,
                AircraftRole.CargoAirliner => 0.8,
                _ when p.WingspanMeters >= 60 => 0.55,
                _ when p.WingspanMeters >= 45 => 1.1,
                _ when p.WingspanMeters <= 30 => 1.5,
                _ => 3.2,
            };
        }

        for (var i = 0; i < attempts; i++)
        {
            var total = pool.Sum(x =>
                x.Weight * TypeWeight(x.Type));
            var roll = random.NextDouble() * total;
            var pick = pool[^1];
            foreach (var x in pool)
            {
                roll -= x.Weight * TypeWeight(x.Type);
                if (roll <= 0) { pick = x; break; }
            }
            var profile = TypeProfile(pick.Type) with
            {
                Airline = pick.Airline
            };
            var instance = new AircraftInstance(profile,
                FlightLoad.Random(profile, random, sectorKm));
            // Solo títulos de ESA aerolínea+tipo: si el título
            // de aerolínea falla no debe spawnear el genérico
            // ZZZZ manteniendo callsign/logo de la aerolínea.
            var titles = ResolveTitles(pick.Type, pick.Airline)
                .Where(t => !t.Contains("_ZZZZ",
                    StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (titles.Length == 0) continue;
            var choice = new OperationalChoice(
                instance, titles, pick.Type, pick.Airline);
            if (fits == null || fits(instance)) return choice;
        }
        // Auditoría 184: si ningún candidato cabe (pista,
        // viento, stand) se devuelve null. Antes se devolvía
        // el primer candidato que NO cabía y spawneaba igual.
        return null;
    }
}
