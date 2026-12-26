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
    GroundAnimChannel[]? Channels = null, string? Folder = null,
    bool CargoOnly = false, string? ModelName = null,
    bool PaxOnly = false, string[]? Conditions = null,
    // Test 179 (ChatGPT/Apron analysis verified against
    // Jon's sim.cfg files): Couatl geometry, not title lore.
    double? TowOffsetFrontM = null,
    double? TowOffsetBackM = null,
    double? WorkZoneLengthM = null,
    double? WorkZoneWidthM = null,
    double? CruiseSpeedMps = null,
    double? FrontWheelsM = null,
    double? RearWheelsM = null,
    string? FuelmanTitle = null,
    // Test 182: staircase platform geometry from Couatl.
    // Extension/height are paired interpolation tables: the
    // top platform sits Extension metres ahead of the model
    // origin at that door-sill height. Parking the ORIGIN at
    // the door (pre-182) drove the platform metres past it,
    // under the wing on an A380.
    string? Tags = null,
    double[]? StairExtensionM = null,
    double[]? StairHeightM = null,
    double? StairLateralOffsetM = null);

/// Aircraft context Couatl conditions are evaluated against
/// (Test 165 lupa): pushback by aircraftWeight (lb, verified
/// in FSDT forum examples), fuel by capacity, ULD/stairs by
/// sill height, bus by passenger count, isCargo by role.
public sealed record GroundVehicleContext(
    bool Cargo = false, double? AircraftWeightLb = null,
    double? FuelCapacityKg = null, double? ExitAltMeters = null,
    int? Passengers = null, double? CargoAltMeters = null,
    double? CargoDoorWidthMeters = null, string? UldCode = null,
    double? FuelPointHeightMeters = null,
    bool? UndergroundRefueling = null,
    int? CrewMembers = null,
    // Couatl staircase gates: Aviramp is opt-in only, never
    // the default classic stair; cargo stands likewise.
    bool IsAviramp = false,
    bool IsCargoStand = false);

/// <summary>
/// Catalog of ground vehicles actually installed on Jon's machine.
/// Scans every fsdreamteam-gsx* package in Community and the Addon
/// Manager root (including world-of-jetways, not only gsx-pro),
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
    // Documented MSFS container titles only (SDK SimObjects
    // list). GSX titles come from the scan, never invented
    // here: a guessed FSDT_* title only burns a create retry.
    // Roles with no documented native title rely on GSX.
    private static readonly Dictionary<GroundVehicleRole, string[]>
        NativeTitles = new()
    {
        [GroundVehicleRole.Catering] =
            new[] { "ASO_Catering_Truck_01" },
        [GroundVehicleRole.BaggageLoader] =
            new[] { "Aso_Baggage_Loader_01" },
        [GroundVehicleRole.BaggageCart] =
            new[] { "ASO_Baggage_Cart01", "ASO_Baggage_Cart02",
                    "ASO_BaggageTruck01" },
        [GroundVehicleRole.BoardingStairs] =
            new[] { "ASO_Boarding_Stairs",
                    "ASO_Boarding_Stairs_Red",
                    "ASO_Boarding_Stairs_Yellow" },
        [GroundVehicleRole.FuelTruck] =
            new[] { "Microsoft_Truck_EUR_Fuel_Short",
                    "Microsoft_Truck_EUR_Fuel_Short_Blue",
                    "ASO_FuelTruck01_White",
                    "ASO_FuelTruck01_Black",
                    "ASO_FuelTruck02_White",
                    "ASO_FuelTruck02_Black" },
        // Test 178: native titles supplied by Apron
        // (credit in UI); candidates only, CREATE failure
        // falls through as with every native title.
        [GroundVehicleRole.LavatoryTruck] =
            new[] { "Microsoft_Truck_Lavatory",
                    "Microsoft_Truck_Lavatory_Blue" },
        [GroundVehicleRole.PotableWaterTruck] =
            new[] { "Microsoft_Truck_Water_02",
                    "Microsoft_Truck_Water_02_Blue" },
        [GroundVehicleRole.CleaningTruck] = Array.Empty<string>(),
        [GroundVehicleRole.DeicingTruck] =
            new[] { "Microsoft_Truck_DeIce_Large",
                    "Microsoft_Truck_EUR_DeIce_Small" },
        [GroundVehicleRole.GroundPowerUnit] =
            new[] { "ASO_Ground_Power_Unit",
                    "Car Ground Power Unit" },
        [GroundVehicleRole.AirConditioningUnit] =
            Array.Empty<string>(),
        [GroundVehicleRole.AirStartUnit] = Array.Empty<string>(),
        [GroundVehicleRole.Cobus] =
            new[] { "ASO_Shuttle_01",
                    "ASO_Shuttle_01_Gray",
                    "ASO_Shuttle_01_Yellow" },
        [GroundVehicleRole.UldLoader] = Array.Empty<string>(),
        [GroundVehicleRole.ChocksCones] = Array.Empty<string>(),
        [GroundVehicleRole.Marshaller] =
            new[] { "Marshaller_Male_Summer_Caucasian",
                    "Marshaller_Female_Summer_Caucasian" },
        [GroundVehicleRole.FollowMe] =
            new[] { "aso_operation_truck", "ASO_CarUtility01",
                    "ASO_CarFacillity01",
                    "ASO_CarFacillity01_Black" },
        [GroundVehicleRole.Wingwalker] =
            new[] { "Tarmac_Male_Summer_Caucasian",
                    "Tarmac_Female_Summer_Caucasian" },
        [GroundVehicleRole.Passenger] =
            new[] { "Tarmac_Male_Summer_Caucasian",
                    "Tarmac_Female_Summer_Caucasian" },
        [GroundVehicleRole.RampAgent] =
            new[] { "Tarmac_Male_Summer_Caucasian",
                    "Tarmac_Female_Summer_Caucasian" },
        [GroundVehicleRole.Ambulift] = Array.Empty<string>(),
        [GroundVehicleRole.CrewVan] =
            new[] { "ASO_CarUtility01", "ASO_TruckUtility01" },
        [GroundVehicleRole.CargoUld] = Array.Empty<string>(),
        [GroundVehicleRole.PushbackTug] =
            new[] { "ASO_Pushback_Blue", "ASO_Pushback_White",
                    "ASO_Tug01_White", "ASO_Tug02_White" },
    };

    // Test 178 (Apron-supplied data, credit in UI): exact
    // GSX titles as last GSX resort if the folder scan
    // missed them. Never ahead of scanned models, whose
    // sim.cfg channels/conditions we actually know.
    private static readonly Dictionary<GroundVehicleRole, string[]>
        ApronGsxTitles = new()
    {
        [GroundVehicleRole.BoardingStairs] = new[] {
            "FSDT_Staircase_TLD_ABS-1740",
            "FSDT_Staircase_CDS_2445",
            "FSDT_Staircase_CDS_2438" },
        [GroundVehicleRole.Cobus] = new[] {
            "FSDT_Cobus_3000", "FSDT_Cobus_2000" },
        [GroundVehicleRole.FuelTruck] = new[] {
            "FSDT_Fuel_TLD_ABS-350", "FSDT_Fuel_CDS_750" },
        [GroundVehicleRole.Catering] = new[] {
            "FSDT_Catering_EU" },
        [GroundVehicleRole.LavatoryTruck] = new[] {
            "FSDT_Lavatory_Truck" },
        [GroundVehicleRole.PotableWaterTruck] = new[] {
            "FSDT_Water_Truck" },
        [GroundVehicleRole.DeicingTruck] = new[] {
            "FSDT_DeIce_Safeaero_220" },
        // FSDT_Tug_660 is the belt-loader tractor (Couatl
        // type BaggageLoader, attach loader-man), not a cart.
        [GroundVehicleRole.BaggageLoader] = new[] {
            "FSDT_Tug_660" },
    };

    /// Ordered spawn candidates for a role. Open baggage
    /// wagon beats airline livery (a closed wagon of the
    /// right airline still hides the luggage); then GSX
    /// livery matching the flight, then other GSX, then
    /// documented native titles. Couatl conditions
    /// (condition/condition_1..3) are evaluated against the
    /// aircraft context when known: a condition that is
    /// definitely false excludes the model, an unknown
    /// variable only deprioritises it (never invents a no).
    public string[] Candidates(GroundVehicleRole role,
        string? airlineIcao = null, bool cargo = false,
        GroundVehicleContext? context = null)
    {
        var ctx = (context ?? new GroundVehicleContext()) with
            { Cargo = cargo };
        // Crew van capacity condition counts the crew being
        // carried (<=5), never the aircraft's 158 passengers:
        // evaluating it against load.Passengers excluded every
        // GSX van on a normal airliner (log 2026-12-25).
        if (role == GroundVehicleRole.CrewVan)
            ctx = ctx with
            { Passengers = ctx.CrewMembers ?? 4 };
        List<GroundVehicleModel> gsx;
        lock (_sync)
            // Test 165: Couatl isCargo / cargo-only liveries
            // (UPS/FedEx/DHL...) must never serve a passenger
            // aircraft, and PaxOnly models never a freighter.
            // A generic RampAgent is never the fuel man, a
            // hydrant operator, a catering-HALF man or a cabin
            // attendant: those have their own Couatl types.
            gsx = _models.Where(m => m.Role == role &&
                !IsEditorObject(m.Title) &&
                !HasPlaceholder(m.Title) &&
                (cargo
                    ? !IsPaxOnly(m)
                    : !IsCargoOnly(m, airlineIcao)) &&
                (role != GroundVehicleRole.RampAgent ||
                    !IsExcludedRampAgent(m)) &&
                (role != GroundVehicleRole.Passenger ||
                    !m.Title.Contains("SEATED",
                        StringComparison.OrdinalIgnoreCase)) &&
                // Test 171: missing profile geometry no longer
                // vetoes GSX. The manager supplies a logged size
                // heuristic for exitAlt/fuelCapacity; ULD code /
                // cargo width stay unknown, so their conditions
                // evaluate as unknown (deprioritised below via
                // UnknownConditions), never as a hard no. The
                // 168 veto left only static native titles with
                // no cfg animation for catering/stairs/ULD/fuel.
                ConditionsPass(m, ctx))
                .ToList();
        // Pin roles to their verified GSX folder when present.
        // Loader folder is cargo/pax specific and exact:
        // StartsWith admitted FSDT_Baggage_Loader_Man_CARGO
        // into passenger service, and the exact pax folder
        // excluded the cargo man from freighters (165 lupa).
        // Capability gate (Gemini/ChatGPT): Van_Catering only
        // reaches exitAlt <= 1.457 m; above that the high
        // trucks (CT8000/EU/01, world-of-jetways) must serve,
        // never the van glued to a high door. No high truck
        // installed -> native fallback, logged by caller via
        // Capability().
        var highDoor = ctx.ExitAltMeters is > 1.457;
        var folders = new Dictionary<GroundVehicleRole, string>
        {
            [GroundVehicleRole.Catering] = highDoor
                ? "FSDT_Catering_" : "FSDT_Van_Catering",
            [GroundVehicleRole.BoardingStairs] =
                "FSDT_Staircase_",
            [GroundVehicleRole.GroundPowerUnit] = "FSDT_GPU",
            [GroundVehicleRole.BaggageLoader] = cargo
                ? "FSDT_Tug_660_CARGO"
                : "FSDT_Tug_660",
            [GroundVehicleRole.BaggageCart] = cargo
                ? "FSDT_Cargo_Wagon" : "FSDT_BaggageWagon",
            [GroundVehicleRole.FuelTruck] =
                ctx.UndergroundRefueling == true &&
                ctx.FuelPointHeightMeters is >= 3.40
                    ? "FSDT_Fuel_Hydrant"
                    : "FSDT_FuelTruck_Mercedes",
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
            var exact = role == GroundVehicleRole.BaggageCart;
            var ok = gsx.Where(m => m.Folder != null &&
                (exact
                    ? m.Folder.Equals(dir,
                        StringComparison.OrdinalIgnoreCase)
                    : m.Folder.StartsWith(dir,
                        StringComparison.OrdinalIgnoreCase)))
                .ToList();
            // Belt assembly: Tug_660 root + loader-man attach
            // first; lone loader-man folder only as fallback
            // (native belt companion then completes it).
            if (role == GroundVehicleRole.BaggageLoader &&
                ok.Count == 0)
                ok = gsx.Where(m => (m.Folder ?? "").Equals(
                    cargo ? "FSDT_Baggage_Loader_Man_CARGO"
                          : "FSDT_Baggage_Loader_Man",
                    StringComparison.OrdinalIgnoreCase)).ToList();
            if (ok.Count > 0) gsx = ok;
            if (role == GroundVehicleRole.Catering && highDoor)
                gsx = gsx.Where(m =>
                    !(m.Folder ?? "").Contains("Half",
                        StringComparison.OrdinalIgnoreCase) &&
                    !(m.Folder ?? "").Contains("Van",
                        StringComparison.OrdinalIgnoreCase))
                    .ToList();
        }
        // Test 172 (ChatGPT merge, Jon rules kept): complete
        // assemblies first, never a loose towbar; TugGPU beats
        // a lone GPU wagon, exact cone caddy beats loose cones,
        // animated deicing beats a static shell. Native titles
        // remain appended below as Jon's fallback.
        gsx = gsx.Where(m =>
            !(role == GroundVehicleRole.GroundPowerUnit &&
              ModelText(m).Contains("GPUWAGONTOWBAR"))).ToList();
        if (role == GroundVehicleRole.ChocksCones &&
            gsx.Any(m => m.Title.Equals(
                "FSDT_Traffic_Cone_Caddy",
                StringComparison.OrdinalIgnoreCase)))
            gsx = gsx.Where(m => m.Title.Equals(
                "FSDT_Traffic_Cone_Caddy",
                StringComparison.OrdinalIgnoreCase)).ToList();
        var ordered = gsx
            .OrderBy(m => role == GroundVehicleRole.BoardingStairs
                ? StairRank(m, ctx.ExitAltMeters)
                : role == GroundVehicleRole.GroundPowerUnit
                // GPUWagon (hose channel + towbar geometry)
                // towed by an articulated tractor companion is
                // the complete assembly; TugGPU_LW is one static
                // shell with channels=[] (Jon log 13:15:23).
                ? (m.CouatlType ?? "").Equals("GPUWagon",
                    StringComparison.OrdinalIgnoreCase) ? 0
                  : (m.CouatlType ?? "").Equals("TugGPU",
                    StringComparison.OrdinalIgnoreCase) ? 1 : 2
                : role == GroundVehicleRole.DeicingTruck
                ? m.Channels.Any(c => c.Segments.Any(seg =>
                    !seg.Loop && seg.To > seg.From)) ? 0 : 1
                : 0)
            // Open/railing wagon BEFORE airline (165 lupa).
            .ThenBy(m => role == GroundVehicleRole.BaggageCart
                ? m.Title.Contains("Open",
                    StringComparison.OrdinalIgnoreCase) ? 0
                  : m.Title.Contains("Railing",
                    StringComparison.OrdinalIgnoreCase) ? 1 : 2
                : 0)
            .ThenByDescending(m => airlineIcao != null &&
                string.Equals(m.IcaoAirline, airlineIcao,
                    StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(m => cargo && m.CargoOnly)
            // Prefer a model whose own sim.cfg declares real animation
            // segments over a generic static shell with a shorter title.
            // This directly fixes cases such as a static GPU candidate
            // outranking FSDT_GPU even though the latter has cfg frames.
            .ThenByDescending(m => m.Channels.Any(c =>
                c.Segments.Length > 0))
            .ThenByDescending(m => m.Channels.Length > 0)
            .ThenBy(m => UnknownConditions(m, ctx))
            .ThenBy(m => (m.ModelName ?? "").Length)
            .ThenBy(m => m.Title.Length)
            .ThenBy(m => m.Title, StringComparer.OrdinalIgnoreCase)
            .Select(m => m.Title)
            .Concat(ApronGsxTitles.TryGetValue(role,
                out var apron) ? apron : Array.Empty<string>())
            .Concat(NativeTitles[role])
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return ordered;
    }

    /// Classic staircase first (Jon 2026-12-26: the Swissport
    /// TLD in his screenshot, not the Aviramp double ramp).
    /// Verified folders/conditions on his PC: TLD ABS-580/
    /// 1740 large (exitAlt>=2.915, identical geometry), CDS
    /// 2445 medium (2.30-4.33), CDS 2438 small (1.92-3.60),
    /// FW2458PE platform-operated (2.90-5.05), Aviramp only
    /// when isAviramp is explicitly true (condition below).
    private static int StairRank(GroundVehicleModel m,
        double? exitAlt)
    {
        var folder = (m.Folder ?? "").ToUpperInvariant();
        var alt = exitAlt ?? 3.3;
        if (folder.Contains("AVIRAMP")) return 90;
        if (folder.Contains("TLD_ABS"))
            return alt >= 2.915 ? 0 : 40;
        if (folder.Contains("CDS_2445"))
            return alt is >= 2.30 and <= 4.33 ? 1 : 41;
        if (folder.Contains("CDS_2438"))
            return alt is >= 1.92 and <= 3.60 ? 2 : 42;
        if (folder.Contains("FW2458")) return 3;
        return 10;
    }

    /// Platform offset of the staircase title that will be
    /// created first: (metres ahead of model origin, lateral
    /// metres to its right) at this door-sill height, from
    /// the model's own Couatl extension/height tables.
    /// Native titles declare no table: conservative classic
    /// estimate, logged by the caller as unverified.
    public (double ForwardM, double RightM, bool Verified)
        StairPlatformOffset(string title, double exitAlt)
    {
        var m = ModelFor(title);
        if (m?.StairExtensionM is { Length: > 0 } ext &&
            m.StairHeightM is { Length: > 0 } hgt)
        {
            var n = Math.Min(ext.Length, hgt.Length);
            double value;
            if (exitAlt <= hgt[0]) value = ext[0];
            else if (exitAlt >= hgt[n - 1]) value = ext[n - 1];
            else
            {
                var i = 1;
                while (i < n - 1 && hgt[i] < exitAlt) i++;
                var f = (exitAlt - hgt[i - 1]) /
                    Math.Max(0.001, hgt[i] - hgt[i - 1]);
                value = ext[i - 1] +
                    (ext[i] - ext[i - 1]) * Math.Clamp(f, 0, 1);
            }
            return (value, m.StairLateralOffsetM ?? 0, true);
        }
        return (4.2, 0, false);
    }

    /// Capability report: does installed GSX cover this role
    /// for this aircraft, or must native fallback serve?
    /// Test 171: diagnostic only (Candidates() no longer vetoes
    /// GSX for missing profile geometry; the manager logs this
    /// reason when a native title ends up first).
    public (bool Gsx, string Reason) Capability(
        GroundVehicleRole role,
        GroundVehicleContext? context = null)
    {
        var ctx = context ?? new GroundVehicleContext();
        lock (_sync)
        {
            var any = _models.Any(m => m.Role == role &&
                !IsEditorObject(m.Title));
            if (!any)
                return (false,
                    "sin modelo GSX en catálogo para el rol " +
                    "(o escaneo GSX aún en curso); nativo");
            if (role == GroundVehicleRole.Catering &&
                ctx.ExitAltMeters is > 1.457 &&
                !_models.Any(m => m.Role == role &&
                    (m.Folder ?? "").StartsWith(
                        "FSDT_Catering_",
                        StringComparison.OrdinalIgnoreCase) &&
                    !(m.Folder ?? "").Contains("Half",
                        StringComparison.OrdinalIgnoreCase)))
                return (false,
                    "puerta alta sin catering alto GSX; nativo");
            if (!ctx.ExitAltMeters.HasValue ||
                !ctx.FuelCapacityKg.HasValue)
                return (true,
                    "GSX cubre el rol; geometría de perfil " +
                    "ausente, variante elegida por heurística " +
                    "de tamaño logueada (171)");
            return (true, "GSX instalado cubre el rol");
        }
    }

    private static string ModelText(GroundVehicleModel m) =>
        (m.Folder + "_" + m.Title + "_" + m.ModelName + "_" +
         m.CouatlType).ToUpperInvariant();

    private static bool IsCargoOnly(GroundVehicleModel m,
        string? airlineIcao)
    {
        if (m.CargoOnly) return true;
        var text = ModelText(m);
        if (text.Contains("_CARGO") ||
            text.Contains("CARGOLOADERMAN"))
            return true;
        // Cargo brands are only right when the flight itself
        // is that brand; otherwise they are wrong-livery
        // people/vehicles on a passenger turnaround.
        foreach (var (token, icao) in new[]
                 {
                     ("UPS", "UPS"), ("FEDEX", "FDX"),
                     ("DHL", "DHL"), ("AMAZON", "GTI"),
                     ("CARGOLUX", "CLX"), ("KALITTA", "CKS"),
                     ("ABX", "ABX")
                 })
            if ((text.Contains("_" + token) ||
                 text.Contains(token + "_")) &&
                !string.Equals(airlineIcao, icao,
                    StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    private static bool IsPaxOnly(GroundVehicleModel m)
    {
        if (m.PaxOnly) return true;
        var text = ModelText(m);
        return text.Contains("JETWAYPASSENGER") ||
            text.Contains("JETWAYCREW") ||
            text.Contains("CLEANINGCREW") ||
            text.Contains("ATTENDANT") ||
            text.Contains("_PASSENGER") &&
                !text.Contains("PASSENGERBUS") &&
                !text.Contains("VAN_PASSENGERS");
    }

    private static bool IsExcludedRampAgent(GroundVehicleModel m)
    {
        var text = ModelText(m);
        return text.Contains("FUELMAN") ||
            text.Contains("FUEL_MAN") ||
            text.Contains("HYDRANT") ||
            // Staircase/catering/loader operators only ever
            // appear with their own vehicle; as generic ramp
            // agents Jon got FSDT_MAN1_Staircase_CDS x2.
            text.Contains("STAIRCASE") ||
            text.Contains("CATERING_MAN") ||
            text.Contains("CATERING_WOMAN") ||
            text.Contains("LOADER_MAN") ||
            text.Contains("LOADERMAN") ||
            text.Contains("ATTENDANT") ||
            text.Contains("JETWAYCREW") ||
            text.Contains("_HALF") ||
            text.Contains("HALF_") ||
            text.Contains("CATERINGHALF");
    }

    private static bool HasPlaceholder(string? text) =>
        text != null && (text.Contains("%(") ||
            text.Contains("%s") || text.Contains("{") ||
            text.Contains("}"));

    private static bool ConditionsPass(GroundVehicleModel m,
        GroundVehicleContext ctx) =>
        (m.Conditions ?? Array.Empty<string>())
            .All(c => EvaluateCondition(c, ctx) != false);

    private static int UnknownConditions(GroundVehicleModel m,
        GroundVehicleContext ctx) =>
        (m.Conditions ?? Array.Empty<string>())
            .Count(c => EvaluateCondition(c, ctx) == null);

    /// Basic Couatl condition evaluator: %(name)g/f/d/s
    /// placeholders, comparisons, and/or/not, parentheses,
    /// True/False. Returns null when a variable is unknown
    /// or the expression is beyond this grammar.
    private static bool? EvaluateCondition(string condition,
        GroundVehicleContext ctx)
    {
        try
        {
            var uld = Regex.Match(condition,
                @"(?:%\(\s*ULDCode\s*\)s|\bULDCode\b)\s*(==|!=|=)\s*['""]?([A-Za-z0-9_-]+)['""]?",
                RegexOptions.IgnoreCase);
            if (Regex.IsMatch(condition, @"\bULDCode\b",
                    RegexOptions.IgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(ctx.UldCode))
                    return null;
                if (!uld.Success) return true; // Couatl condition means a ULD is present.
                var equal = string.Equals(ctx.UldCode,
                    uld.Groups[2].Value,
                    StringComparison.OrdinalIgnoreCase);
                return uld.Groups[1].Value is "==" or "="
                    ? equal : !equal;
            }

            var expr = Regex.Replace(condition,
                @"%\((\w+)\)[a-zA-Z]",
                match =>
                {
                    var value = ConditionVariable(
                        match.Groups[1].Value, condition, ctx);
                    return value ?? "\u0001";
                });
            if (expr.Contains('\u0001')) return null;
            var tokens = Regex.Matches(expr,
                    @"\(|\)|==|!=|>=|<=|>|<|-?\d+(?:\.\d+)?|" +
                    @"[A-Za-z_]+")
                .Select(x => x.Value).ToList();
            var pos = 0;
            string? Peek() => pos < tokens.Count
                ? tokens[pos] : null;
            bool Eat(string t)
            {
                if (!string.Equals(Peek(), t,
                        StringComparison.OrdinalIgnoreCase))
                    return false;
                pos++;
                return true;
            }
            double Operand()
            {
                var t = Peek() ??
                    throw new FormatException();
                pos++;
                if (double.TryParse(t,
                        System.Globalization.NumberStyles.Any,
                        System.Globalization.CultureInfo
                            .InvariantCulture, out var n))
                    return n;
                if (t.Equals("True",
                        StringComparison.OrdinalIgnoreCase))
                    return 1;
                if (t.Equals("False",
                        StringComparison.OrdinalIgnoreCase))
                    return 0;
                throw new FormatException();
            }
            bool Primary()
            {
                if (Eat("not")) return !Primary();
                if (Eat("("))
                {
                    var v = Or();
                    if (!Eat(")")) throw new FormatException();
                    return v;
                }
                var left = Operand();
                var op = Peek();
                if (op is "==" or "!=" or ">=" or "<=" or
                    ">" or "<")
                {
                    pos++;
                    var right = Operand();
                    return op switch
                    {
                        "==" => Math.Abs(left - right) < 1e-9,
                        "!=" => Math.Abs(left - right) >= 1e-9,
                        ">=" => left >= right,
                        "<=" => left <= right,
                        ">" => left > right,
                        _ => left < right
                    };
                }
                return left != 0;
            }
            bool And()
            {
                var v = Primary();
                while (Eat("and")) v = Primary() && v;
                return v;
            }
            bool Or()
            {
                var v = And();
                while (Eat("or")) v = And() || v;
                return v;
            }
            var result = Or();
            return pos == tokens.Count ? result : null;
        }
        catch { return null; }
    }

    private static string? ConditionVariable(string name,
        string condition, GroundVehicleContext ctx)
    {
        var inv = System.Globalization.CultureInfo
            .InvariantCulture;
        string Num(double v) => v.ToString("0.###", inv);
        // Unit heuristics from the literal the cfg compares
        // against: sill heights are metres (<=8) or feet;
        // fuel capacity kg, lb (>=25000) or gallons (<12000).
        var literals = Regex.Matches(condition,
                @"(?<![\w.])-?\d+(?:\.\d+)?")
            .Select(x => double.Parse(x.Value, inv)).ToList();
        double Height(double meters) =>
            literals.Any(x => Math.Abs(x) > 8)
                ? meters * 3.28084 : meters;
        return name.ToLowerInvariant() switch
        {
            "iscargo" => ctx.Cargo ? "True" : "False",
            "aircraftweight" or "weight" or "totalweight" or
                "grossweight" => ctx.AircraftWeightLb is { } w
                    ? Num(w) : null,
            "fuelcapacity" or "maxfuel" or "fuelquantity" =>
                ctx.FuelCapacityKg is { } f
                    ? Num(literals.Any(x => x >= 25000)
                        ? f * 2.20462
                        : literals.Any(x => x is > 0 and < 12000)
                            ? f / 3.04 : f)
                    : null,
            "exitalt" or "dooralt" or "sillheight" =>
                ctx.ExitAltMeters is { } e
                    ? Num(Height(e)) : null,
            "cargoalt" or "cargodooralt" or "uldheight" or
                "holdalt" => (ctx.CargoAltMeters ??
                    ctx.ExitAltMeters) is { } c
                    ? Num(Height(c)) : null,
            "width" or "doorwidth" or "cargodoorwidth" =>
                ctx.CargoDoorWidthMeters is { } dw ? Num(dw) : null,
            "passengers" or "numpassengers" or
                "passengercount" or "pax" =>
                ctx.Passengers is { } p ? Num(p) : null,
            "fuelpointheight" =>
                ctx.FuelPointHeightMeters is { } fh
                    ? Num(Height(fh)) : null,
            "undergroundrefueling" =>
                ctx.UndergroundRefueling is { } ug
                    ? ug ? "True" : "False" : null,
            // Without these, isAviramp evaluated unknown and
            // the Aviramp passed every staircase filter.
            "isaviramp" => ctx.IsAviramp ? "True" : "False",
            "iscargostand" =>
                ctx.IsCargoStand ? "True" : "False",
            _ => null
        };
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
                            !IsEditorObject(m.Title) &&
                            !HasPlaceholder(m.Title)));
                        GsxFound = true;
                    }
                    _logger.LogInformation(
                        "🧰 Ground vehicles: {Count} GSX models " +
                        "from cache", cached.Count);
                    return;
                }
            }

            var found = new List<GroundVehicleModel>();
            // Test 167/168: full GSX package scan, including world-of-jetways:
            // high catering (CT8000/EU/01) and main stairs
            // (CDS/TLD/Aviramp) live in
            // fsdreamteam-gsx-world-of-jetways, NOT gsx-pro:
            // the old pro* pattern never saw them. Scan every
            // fsdreamteam-gsx* package, plus the Addon Manager
            // install root as fallback (Community entries are
            // junctions to it; titles deduped below).
            var roots = communityRoots.Concat(new[]
            {
                System.IO.Path.Combine(
                    Environment.GetFolderPath(
                        Environment.SpecialFolder
                            .ProgramFilesX86),
                    "Addon Manager", "MSFS"),
                System.IO.Path.Combine(
                    Environment.GetFolderPath(
                        Environment.SpecialFolder.ProgramFiles),
                    "Addon Manager", "MSFS"),
            });
            foreach (var root in roots.Distinct(
                         StringComparer.OrdinalIgnoreCase))
            {
                if (!Directory.Exists(root)) continue;
                foreach (var pkg in Directory.EnumerateDirectories(
                             root, "fsdreamteam-gsx*"))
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
            found = found
                .GroupBy(m => m.Title,
                    StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First()).ToList();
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
        public string? Title, Airline, Model, Texture,
            CouatlType, Trailer, Attach;
        public double? TowFront, TowBack, WorkLen, WorkWid,
            Cruise, FrontWheels, RearWheels, StairLateral;
        public string? Tags;
        public double[]? StairExt, StairHgt;
        public List<string> Conditions = new();
    }

    private static double? CfgNum(string v) =>
        double.TryParse(v.Split(',')[0].Trim(),
            System.Globalization.NumberStyles.Any,
            System.Globalization.CultureInfo.InvariantCulture,
            out var d) ? d : null;

    private static bool IsConditionKey(string key) =>
        key is "condition" or "condition_1" or "condition_2" or
            "condition_3" or "couatl.condition" or
            "couatl.condition_1" or "couatl.condition_2" or
            "couatl.condition_3";

    private static void ParseSimCfg(string cfgPath,
        List<GroundVehicleModel> into)
    {
        var folder = Path.GetFileName(
            Path.GetDirectoryName(cfgPath) ?? "");
        var entries = new List<CfgEntry>();
        CfgEntry? cur = null;
        var section = "";
        string? couatlType = null, attach = null,
            fuelman = null;
        double? towFront = null, towBack = null,
            workLen = null, workWid = null, cruise = null,
            frontWheels = null, rearWheels = null,
            stairLateral = null;
        string? tags = null;
        double[]? stairExt = null, stairHgt = null;
        double[]? NumList(string v) => v.Split(',')
            .Select(x => CfgNum(x)).Where(x => x.HasValue)
            .Select(x => x!.Value).ToArray() is { Length: > 0 } a
                ? a : null;
        var conditions = new List<string>();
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
                .Split(';')[0].Trim();
            var slash = value.IndexOf(" //",
                StringComparison.Ordinal);
            if (slash >= 0) value = value[..slash].Trim();
            value = value.Trim('"');
            if (section.StartsWith("fltsim") && cur != null)
            {
                if (key == "title") cur.Title = value;
                else if (key == "icao_airline")
                    cur.Airline = value;
                else if (key == "model") cur.Model = value;
                else if (key == "texture") cur.Texture = value;
                else if (key == "couatl.type")
                    cur.CouatlType = value;
                else if (key == "couatl.trailer")
                    cur.Trailer = value;
                else if (key == "couatl.attach_object")
                    cur.Attach = value.Split(',')[0].Trim();
                else if (key == "couatl.towoffsetfront")
                    cur.TowFront = CfgNum(value);
                else if (key == "couatl.towoffsetback")
                    cur.TowBack = CfgNum(value);
                else if (key == "couatl.work_zone")
                {
                    var wz = value.Split(',');
                    cur.WorkWid = CfgNum(value);
                    if (wz.Length > 1)
                        cur.WorkLen = CfgNum(wz[1]);
                }
                else if (key == "couatl.cruise_speed")
                    cur.Cruise = CfgNum(value);
                else if (key == "couatl.front_wheels")
                    cur.FrontWheels = CfgNum(value);
                else if (key == "couatl.rear_wheels")
                    cur.RearWheels = CfgNum(value);
                else if (key == "couatl.tags") cur.Tags = value;
                else if (key == "couatl.extension")
                    cur.StairExt = NumList(value);
                else if (key == "couatl.height")
                    cur.StairHgt = NumList(value);
                else if (key is "couatl.lateraladjust" or
                         "couatl.staircase_lateral_offset")
                    cur.StairLateral = CfgNum(value);
                else if (IsConditionKey(key))
                    cur.Conditions.Add(value);
                else if (key.StartsWith("couatl.anim_"))
                    ParseAnim(key[7..], value, channels);
            }
            else if (section == "couatl")
            {
                if (key == "type") couatlType = value;
                else if (IsConditionKey(key))
                    conditions.Add(value);
                else if (key == "attach_object")
                    attach = value.Split(',')[0].Trim();
                else if (key == "fuelman")
                    fuelman = value.Split(',')[0].Trim();
                else if (key == "towoffsetfront")
                    towFront = CfgNum(value);
                else if (key == "towoffsetback")
                    towBack = CfgNum(value);
                else if (key == "work_zone")
                {
                    var wz = value.Split(',');
                    workWid = CfgNum(value);
                    if (wz.Length > 1) workLen = CfgNum(wz[1]);
                }
                else if (key == "cruise_speed")
                    cruise = CfgNum(value);
                else if (key == "front_wheels")
                    frontWheels = CfgNum(value);
                else if (key == "rear_wheels")
                    rearWheels = CfgNum(value);
                else if (key == "tags") tags = value;
                else if (key == "extension")
                    stairExt = NumList(value);
                else if (key == "height")
                    stairHgt = NumList(value);
                else if (key is "lateraladjust" or
                         "staircase_lateral_offset")
                    stairLateral = CfgNum(value);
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
        // Test 165 ROOT CAUSE empty cart: BaggageWagon sim.cfg
        // declares NO anim channel, so the WAGON BACK=11
        // luggage-visibility write never ran. The behaviour
        // XML shows 11 dummies gated by that A-var; give the
        // wagon its synthetic channel at full luggage.
        if (folder.Equals("FSDT_BaggageWagon",
                StringComparison.OrdinalIgnoreCase) &&
            !channels.ContainsKey("luggage"))
            channels["luggage"] =
                ("WAGON BACK LINK ORIENTATION", 11,
                 new List<GroundAnimSegment>());
        var chans = channels
            .Where(kv => kv.Value.SimVar.Length > 0)
            .Select(kv => new GroundAnimChannel(kv.Key,
                kv.Value.SimVar, kv.Value.Initial,
                kv.Value.Segs.ToArray())).ToArray();
        foreach (var e in entries)
        {
            if (string.IsNullOrWhiteSpace(e.Title)) continue;
            var type = e.CouatlType ?? couatlType;
            var conds = conditions.Concat(e.Conditions)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var condText = string.Join(" and ", conds)
                .Replace(" ", "").ToLowerInvariant();
            var cargoOnly =
                Regex.IsMatch(condText,
                    @"\(iscargo\)[a-z]==true|not\(iscargo\)[a-z]==false") ||
                folder.Contains("_CARGO",
                    StringComparison.OrdinalIgnoreCase) ||
                (type?.Contains("CargoLoaderMan",
                    StringComparison.OrdinalIgnoreCase) ?? false);
            var paxOnly =
                Regex.IsMatch(condText,
                    @"\(iscargo\)[a-z]==false|not\(iscargo\)[a-z]==true") ||
                (type?.Contains("JetwayPassenger",
                    StringComparison.OrdinalIgnoreCase) ?? false) ||
                (type?.Contains("JetwayCrew",
                    StringComparison.OrdinalIgnoreCase) ?? false) ||
                (type?.Contains("CleaningCrew",
                    StringComparison.OrdinalIgnoreCase) ?? false);
            // Placeholder titles (passengers/cleaning crew
            // variants Couatl generates): expand %(model)s /
            // %(texture)s from the real model.*/texture.*
            // folders beside sim.cfg; a title still holding a
            // placeholder is never a spawnable SimObject.
            foreach (var title in ExpandTitle(e, cfgPath))
            {
                var role = RoleFor(folder, type, title);
                if (role == null) continue;
                if (into.Any(m => m.Title.Equals(title,
                        StringComparison.OrdinalIgnoreCase)))
                    continue;
                into.Add(new GroundVehicleModel(title,
                    role.Value,
                    string.IsNullOrWhiteSpace(e.Airline) ||
                        HasPlaceholder(e.Airline)
                        ? null : e.Airline, "GSX",
                    Array.Empty<string>(), type,
                    HasPlaceholder(e.Trailer) ? null : e.Trailer,
                    HasPlaceholder(e.Attach ?? attach)
                        ? null : e.Attach ?? attach,
                    attachXyz, chans, folder, cargoOnly,
                    HasPlaceholder(e.Model) ? null : e.Model,
                    paxOnly, conds,
                    e.TowFront ?? towFront,
                    e.TowBack ?? towBack,
                    e.WorkLen ?? workLen,
                    e.WorkWid ?? workWid,
                    e.Cruise ?? cruise,
                    e.FrontWheels ?? frontWheels,
                    e.RearWheels ?? rearWheels,
                    HasPlaceholder(fuelman) ? null : fuelman,
                    e.Tags ?? tags,
                    e.StairExt ?? stairExt,
                    e.StairHgt ?? stairHgt,
                    e.StairLateral ?? stairLateral));
            }
        }
    }

    private static IEnumerable<string> ExpandTitle(
        CfgEntry e, string cfgPath)
    {
        var title = e.Title!;
        if (!HasPlaceholder(title))
        {
            yield return title;
            yield break;
        }
        var dir = Path.GetDirectoryName(cfgPath) ?? "";
        List<string> Variants(string prefix, string? concrete)
        {
            if (!string.IsNullOrWhiteSpace(concrete) &&
                !HasPlaceholder(concrete))
                return new List<string> { concrete };
            try
            {
                return Directory.EnumerateDirectories(dir,
                        prefix + ".*")
                    .Select(d => Path.GetFileName(d)
                        [(prefix.Length + 1)..])
                    .Where(x => x.Length > 0)
                    .OrderBy(x => x,
                        StringComparer.OrdinalIgnoreCase)
                    .Take(32).ToList();
            }
            catch { return new List<string>(); }
        }
        var models = Variants("model", e.Model);
        var textures = Variants("texture", e.Texture);
        if (models.Count == 0) models.Add("");
        if (textures.Count == 0) textures.Add("");
        var made = 0;
        foreach (var model in models)
        foreach (var texture in textures)
        {
            var expanded = Regex.Replace(title,
                @"%\((model|texture)\)[a-zA-Z]|\{(model|texture)\}",
                m => (m.Groups[1].Success
                        ? m.Groups[1].Value
                        : m.Groups[2].Value)
                    .Equals("model",
                        StringComparison.OrdinalIgnoreCase)
                    ? model : texture,
                RegexOptions.IgnoreCase);
            if (HasPlaceholder(expanded) ||
                expanded.Contains("__")) continue;
            if (++made > 64) yield break;
            yield return expanded;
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
                "cargowagontowbar" or "gpuwagontowbar" ||
            f.Contains("_towbar") ||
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
        // Belt-loader man, pax and cargo folders alike: the
        // GsxCargoLoaderMan type alone mapped him to
        // RampAgent, leaving freighters with no loader man
        // and passenger turnarounds with a UPS agent.
        if (f.Contains("baggage_loader_man"))
            return GroundVehicleRole.BaggageLoader;
        // Tug_660: Couatl type BaggageLoader loader_type=0,
        // attach_object loader-man. Mapping the type to
        // UldLoader hid 698 belt tractors from passenger
        // service (log: UldLoader x4188).
        if (f.StartsWith("fsdt_tug_660"))
            return GroundVehicleRole.BaggageLoader;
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
            "baggageloader" => f.Contains("cargo_loader")
                ? GroundVehicleRole.UldLoader
                : GroundVehicleRole.BaggageLoader,
            "gpuwagon" or "tuggpu" =>
                GroundVehicleRole.GroundPowerUnit,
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
            // GsxFuelMan / GsxJetwayCrew (attendants) are
            // not generic ramp agents (165 lupa): unmapped,
            // they only ever appear with their own service.
            "gsxcargoloaderman" or "gsxstaircaseman" =>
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
