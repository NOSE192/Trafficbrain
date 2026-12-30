using System.Text.Json;

namespace TrafficBrain.SimInterface;

/// Test 195: pure ground-handling decisions, extracted so the
/// tug/jetway/definition logic is unit-testable without MSFS.
/// SimConnectClient/GroundHandlingManager own the side effects;
/// everything here is arithmetic and string building only.
public static class GroundLogic
{
    /// Thread-safe one-shot claim for SimConnect data-definition
    /// registration. Definitions are per-connection and
    /// AddToDataDefinition APPENDS fields: registering the same
    /// definition twice makes every later SetDataOnSimObject
    /// fail INVALID_DATA_SIZE (parameter 5 = cbUnitSize) because
    /// the struct no longer matches the definition size. The old
    /// AircraftManager guard was a static bool checked under a
    /// PER-INSTANCE lock, so the pump thread (Connected) and the
    /// UI thread (spawn) could both claim it and register twice.
    public sealed class DefinitionGate
    {
        private readonly object _lock = new();
        private bool _claimed;
        private bool _committed;
        private int _generation;

        /// True for exactly one caller per generation.
        public bool TryClaim() => TryClaim(out _);

        public bool TryClaim(out int generation)
        {
            lock (_lock)
            {
                generation = _generation;
                if (_claimed) return false;
                _claimed = true;
                _committed = false;
                generation = ++_generation;
                return true;
            }
        }

        /// Registration reached the append-only definitions:
        /// from here a failure must NOT roll back, or a retry
        /// would append duplicate fields (INVALID_DATA_SIZE).
        public bool Commit(int generation)
        {
            lock (_lock)
            {
                if (!_claimed || generation != _generation)
                    return false;
                _committed = true;
                return true;
            }
        }

        /// Undo a claim whose queued registration was dropped
        /// (queue full / stale connection generation) or failed
        /// before Commit. Generation-checked so a late drop
        /// from an old session cannot unclaim a newer one.
        public bool Rollback(int generation)
        {
            lock (_lock)
            {
                if (!_claimed || _committed ||
                    generation != _generation) return false;
                _claimed = false;
                return true;
            }
        }

        /// New SimConnect session: definitions must register again.
        public void Reset()
        {
            lock (_lock) { _claimed = false; _committed = false; }
        }

        public int Generation
        {
            get { lock (_lock) return _generation; }
        }
    }

    /// One jetway verdict deadline: helper ParkedATC needs
    /// up to 90 s to park/dock, direct TOGGLE_JETWAY 20 s.
    /// The old generic 20 s Tick killed helper attempts at
    /// 20 s while TickArrivalShutdown waited 100 s.
    public static double JetwayTimeoutSec(bool helperPending) =>
        helperPending ? 100 : 20;

    // ---- Pushback tug coupling geometry (aircraft frame) ----

    /// Cradle on the nose gear: tug origin within the capture
    /// box ahead of the gear and near the axis. Overshoot past
    /// the gear (fwd < -0.6) is NOT coupled: the old fwd < 0.4
    /// test coupled a tug that had reversed metres through the
    /// gear, and a lateral miss stopped dead wedged forever.
    public static bool TugCoupled(double fwdM, double rightM) =>
        fwdM is >= -0.6 and <= 0.4 && Math.Abs(rightM) < 1.2;

    /// Coupling attempt is lost and must re-approach: overshot,
    /// lateral miss at the gear, or stalled reversing.
    public static bool TugCouplingNeedsRetry(
        double fwdM, double rightM, double speedMps,
        double phaseElapsedSec) =>
        fwdM < -0.6 ||
        (fwdM < 1.0 && Math.Abs(rightM) >= 1.2) ||
        (phaseElapsedSec > 25 && Math.Abs(speedMps) < 0.05 &&
         fwdM > 1.0);

    /// Approach arc is lost (orbiting / never aligning).
    public static bool TugApproachNeedsRetry(
        double phaseElapsedSec, double remainingM) =>
        phaseElapsedSec > 60 && remainingM > 4;

    /// Aircraft may start pushback only with a real coupled tug
    /// (or bridge mode). A failed/absent tug blocks honestly
    /// instead of the old 75 s "proceeding without it".
    /// Receiver (cradle/towbar head) offset from tug origin,
    /// metres forward. GSX towbarless cradle sits BEHIND the
    /// origin (tow_offset_back); parking the origin on the
    /// gear (pre-195) left the cradle metres away visually.
    public static double TugReceiverOffsetM(
        double? towOffsetBackM, double? towOffsetFrontM) =>
        towOffsetBackM is > 0.3 ? -towOffsetBackM.Value
        : towOffsetFrontM is > 0.3 ? towOffsetFrontM.Value
        : -2.8; // native ASO pushback cradle

    public static bool PushbackMayStart(
        bool bridgeMode, bool tugExists, bool tugCoupled,
        bool tugFailed) =>
        bridgeMode || (tugExists && tugCoupled && !tugFailed);

    // ---- Jetway helper (invisible ParkedATC placeholder) ----

    /// Helper title per aircraft type; the door geometry comes
    /// from that type's flight_model.cfg interactive_point.0
    /// copied into the helper package on Jon's PC.
    public static string JetwayHelperTitle(string icaoType) =>
        "TrafficBrain Jetway Helper " +
        (string.IsNullOrWhiteSpace(icaoType)
            ? "A20N" : icaoType.Trim().ToUpperInvariant());

    public const string JetwayHelperPackageFolder =
        "trafficbrain-jetway-helper";

    /// Test 209 LAB: single source for the helper package
    /// version (manifest + log + LAB dump). Bump ONLY when
    /// package content changes: a bump forces Jon to restart
    /// MSFS, so the lab keeps 0.6.0 (same content as 208).
    public const string JetwayHelperPackageVersion = "0.6.0";

    /// manifest.json for the helper Community package.
    public static string JetwayHelperManifestJson(
        long totalPackageSize = 0) =>
        JsonSerializer.Serialize(new
        {
            dependencies = Array.Empty<object>(),
            content_type = "AIRCRAFT",
            title = "TrafficBrain Jetway Helper",
            manufacturer = "TrafficBrain",
            creator = "TrafficBrain",
            package_version = JetwayHelperPackageVersion,
            minimum_game_version = "1.18.6",
            total_package_size =
                totalPackageSize.ToString("D20"),
            release_notes = new
            {
                neutral = new
                {
                    LastUpdate = "",
                    OlderHistory = ""
                }
            }
        }, new JsonSerializerOptions { WriteIndented = true });

    /// layout.json entries (path/size/date) for package files.
    public static string JetwayHelperLayoutJson(
        IEnumerable<(string Path, long Size, long Date)> files) =>
        JsonSerializer.Serialize(new
        {
            content = files.Select(f => new
            {
                path = f.Path.Replace('\\', '/'),
                size = f.Size,
                // Test 201: real Windows FILETIME, as every
                // shipped package carries; date=0 (1601) is
                // not a file the VFS can trust.
                date = f.Date
            }).ToArray()
        }, new JsonSerializerOptions { WriteIndented = true });

    /// Test 201: model.cfg must name a model XML, never a
    /// glTF directly (MSFS docs, model.cfg [models] normal =
    /// "the model XML file to use for the exterior"; every
    /// FSLTL model.CFG points at its .xml). Test 195-200
    /// shipped normal=empty.gltf and MSFS answered
    /// OBJECT_CONTAINER on the first placeholder in both
    /// logs (192126 and 194755, package 0.2.0 complete).
    public static string JetwayHelperModelCfg() =>
        "[model.options]\r\n" +
        "withExterior_showInterior=false\r\n" +
        "withExterior_showInterior_hideFirstLod=false\r\n" +
        "withInterior_forceFirstLod=false\r\n" +
        "withInterior_showExterior=false\r\n\r\n" +
        "[models]\r\nnormal=empty.xml\r\n";

    /// Model XML for the invisible helper: one LOD whose
    /// glTF has a single empty node and no mesh.
    public static string JetwayHelperModelXml() =>
        "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n" +
        "<ModelInfo>\r\n  <LODS>\r\n" +
        "    <LOD minSize=\"0\" ModelFile=\"empty.gltf\"/>\r\n" +
        "  </LODS>\r\n</ModelInfo>\r\n";

    /// Empty glTF: one named root node, no mesh/material.
    public static string JetwayHelperEmptyGltf() =>
        "{\"asset\":{\"version\":\"2.0\"}," +
        "\"scene\":0,\"scenes\":[{\"nodes\":[0]}]," +
        "\"nodes\":[{\"name\":\"empty\"}]}";

    /// aircraft.cfg for one invisible helper type. No model
    /// LODs are referenced (model.cfg points at an empty glTF),
    /// wing span is the real type span so the sim allocates a
    /// gate that fits, and the title matches JetwayHelperTitle.
    public static string JetwayHelperAircraftCfg(
        string icaoType, double wingSpanM)
    {
        var type = string.IsNullOrWhiteSpace(icaoType)
            ? "A20N" : icaoType.Trim().ToUpperInvariant();
        return
            "[VERSION]\r\nmajor=1\r\nminor=0\r\n\r\n" +
            "[GENERAL]\r\nicao_type_designator=\"" + type +
            "\"\r\nicao_manufacturer=\"TrafficBrain\"\r\n" +
            "icao_model=\"Jetway Helper\"\r\n" +
            "icao_engine_type=\"Jet\"\r\n" +
            "icao_engine_count=2\r\n" +
            "icao_WTC=\"M\"\r\n\r\n" +
            "[SERVICES]\r\nJETWAY=1\r\n" +
            "BOARDING_RAMP=0\r\nPUSHBACK=0\r\n\r\n" +
            "[FLTSIM.0]\r\n" +
            "title=\"" + JetwayHelperTitle(type) + "\"\r\n" +
            "model=\"\"\r\npanel=\"\"\r\nsound=\"\"\r\n" +
            "texture=\"\"\r\nkb_checklists=\"\"\r\n" +
            "kb_reference=\"\"\r\ndescription=\"Invisible " +
            "ParkedATC placeholder so MSFS docks the jetway " +
            "to the TrafficBrain aircraft on this gate.\"\r\n" +
            "ui_manufacturer=\"TrafficBrain\"\r\n" +
            "ui_type=\"Jetway Helper " + type + "\"\r\n" +
            "ui_variation=\"Helper\"\r\n" +
            "ui_createdby=\"TrafficBrain\"\r\n" +
            "atc_id=\"TBJW\"\r\natc_airline=\"\"\r\n" +
            "atc_flight_number=\"\"\r\n" +
            "isAirTraffic=1\r\nisUserSelectable=0\r\n" +
            "atc_parking_types=\"GATE\"\r\n\r\n" +
            "[aircraft_geometry]\r\n" +
            "wing_span=" +
            (Math.Min(wingSpanM, JetwayHelperMaxWingSpanM) * 3.28084).ToString("F1",
                System.Globalization.CultureInfo.InvariantCulture) +
            "\r\n";
    }

    /// Test 200: aircraft.cfg derived from the type's own
    /// FSLTL base cfg (local copy on Jon's PC): keep its
    /// [GENERAL]/[SERVICES] head (JETWAY=1, real category),
    /// drop every [FLTSIM.n] livery, emit ONE helper entry
    /// pointing at the empty model. The 195 package shipped
    /// only aircraft.cfg+flight_model.cfg+empty glTF and
    /// MSFS rejected the container (OBJECT_CONTAINER, log
    /// 192126) even after a restart: a ParkedATC container
    /// needs the full cfg set (ai/engines/systems/...).
    public static string JetwayHelperDerivedAircraftCfg(
        string sourceCfg, string icaoType)
    {
        var type = string.IsNullOrWhiteSpace(icaoType)
            ? "A20N" : icaoType.Trim().ToUpperInvariant();
        var head = sourceCfg ?? "";
        var cut = head.IndexOf("[FLTSIM.",
            StringComparison.OrdinalIgnoreCase);
        if (cut >= 0) head = head[..cut];
        if (!head.Contains("[GENERAL]",
                StringComparison.OrdinalIgnoreCase))
            return JetwayHelperAircraftCfg(type, 36);
        if (!head.Contains("JETWAY",
                StringComparison.OrdinalIgnoreCase))
            head += "\r\n[SERVICES]\r\nJETWAY=1\r\n";
        // Test 207 (photos 2026-12-27): every claimed stand
        // showed its jetway deployed plus a pushback tug,
        // remote stands included. The sim services the
        // placeholder like a real parked aircraft: keep
        // JETWAY, kill PUSHBACK/BOARDING_RAMP, and claim
        // GATE parkings only (atc_parking_types below).
        head = System.Text.RegularExpressions.Regex.Replace(
            head, @"(?im)^\s*PUSHBACK\s*=\s*[0-9]+",
            "PUSHBACK=0");
        head = System.Text.RegularExpressions.Regex.Replace(
            head, @"(?im)^\s*BOARDING_RAMP\s*=\s*[0-9]+",
            "BOARDING_RAMP=0");
        foreach (var svc in new[]
                 {
                     "SMALL_PUSHBACK", "FUELTRUCK",
                     "BAGGAGE_LOADER", "CATERING_TRUCK",
                     "GROUND_POWER_UNIT", "MARSHALLER"
                 })
            head = System.Text.RegularExpressions.Regex.Replace(
                head, @"(?im)^\s*" + svc + @"\s*=\s*[0-9]+",
                svc + "=0");
        // Test 208: wing_span cap also in aircraft.cfg
        // [aircraft_geometry], where ParkedATC reads it.
        if (!head.Contains("[aircraft_geometry]",
                StringComparison.OrdinalIgnoreCase))
            head += "\r\n[aircraft_geometry]\r\n" +
                "wing_span=" + (JetwayHelperMaxWingSpanM * 3.28084).ToString(
                    "0.0",
                    System.Globalization.CultureInfo
                        .InvariantCulture) + "\r\n";
        return head.TrimEnd() + "\r\n\r\n[FLTSIM.0]\r\n" +
            "title=\"" + JetwayHelperTitle(type) + "\"\r\n" +
            "model=\"\"\r\ntexture=\"\"\r\npanel=\"\"\r\n" +
            "sound=\"\"\r\n" +
            "ui_manufacturer=\"TrafficBrain\"\r\n" +
            "ui_type=\"Jetway Helper " + type + "\"\r\n" +
            "ui_variation=\"Helper\"\r\n" +
            "atc_id=\"TBJW\"\r\natc_airline=\"\"\r\n" +
            "atc_flight_number=\"\"\r\n" +
            "description=\"Invisible ParkedATC placeholder " +
            "so MSFS docks the jetway to the TrafficBrain " +
            "aircraft on this gate.\"\r\n" +
            "kb_checklists=\"\"\r\nkb_reference=\"\"\r\n" +
            "atc_parking_types=\"GATE\"\r\n" +
            "isAirTraffic=1\r\nisUserSelectable=0\r\n";
    }

    /// Minimal ai.cfg when no FSLTL base folder exists.
    public static string JetwayHelperAiCfg() =>
        "[VERSION]\r\nmajor=1\r\nminor=0\r\n\r\n" +
        "[WAYPOINT]\r\nFrontRadiusMeters=17\r\n";

    /// Test 206 (log 000858): 200 placeholders claimed at
    /// LEBL but only 89 unique positions; 112 stacked on one
    /// overflow coordinate and GATE 260 was never claimed
    /// (nearest placeholder 43 m away, at GATE 258). The
    /// allocator parks by parking radius vs wing span: an
    /// A20N-span helper does not fit a small gate. Cap the
    /// helper wing span so it fits small gates too; the
    /// jetway door geometry lives in [INTERACTIVE POINTS],
    /// untouched. Package 0.4.0, MSFS restart required.
    public const double JetwayHelperMaxWingSpanM = 24.4;

    public static string JetwayHelperFlightModelCfg(
        string sourceCfg)
    {
        var cfg = sourceCfg ?? "";
        return System.Text.RegularExpressions.Regex.Replace(
            cfg, @"(?im)^\s*wing_span\s*=\s*[0-9.]+",
            "wing_span=" +
            (JetwayHelperMaxWingSpanM * 3.28084).ToString(
                "F1", System.Globalization
                    .CultureInfo.InvariantCulture));
    }

    /// A placeholder reporting (nearly) the same position
    /// as one already parked is stacked on the allocator
    /// overflow point, not holding a gate.
    public static bool JetwayPositionDuplicate(
        double distanceM) => distanceM <= 5;

    /// Shared stands (Jon, photo 2026-12-27): one heavy
    /// stand can be two/three medium sub-stands. A heavy
    /// docking there must clear every placeholder inside
    /// its wingspan (L/C/R group) or the allocator re-parks
    /// the helper on a sub-stand; a medium keeps its
    /// neighbours' placeholders. 0 = clear only the target.
    public static double JetwaySharedStandClearRadiusM(
        double wingSpanM) =>
        wingSpanM > 40 ? wingSpanM / 2.0 + 5 : 0;

    /// Placeholder selection: the placeholder parked nearest the
    /// target stand (within tolerance) is the one holding it.
    /// Test 202: a placeholder already parked under the
    /// visible aircraft (same type, within 20 m of the stand)
    /// IS the docked helper: adopt it instead of removing it
    /// and hoping the sim allocator re-parks a new helper on
    /// the same freed gate.
    /// Test 203: a gate claim requested before the helper
    /// package finished writing starts as soon as the package
    /// is present; it is never dropped by that race.
    public static bool JetwayClaimCanStart(
        bool packagePresent, bool claimPending,
        bool alreadyPreparing) =>
        packagePresent && claimPending && !alreadyPreparing;

    /// Test 204 (log 204622): 40 placeholders were claimed at
    /// LEBL but none reported a position, so neither target
    /// gate could be identified and both docks fell to the
    /// allocator lottery (one jetway docked, one did not).
    /// Claim until the sim refuses (gates full) with a safety
    /// cap, so the target gate is held and can be adopted or
    /// freed deterministically instead of by luck.
    public const int JetwayPlaceholderCap = 200;

    /// A dock decision made while placeholder positions are
    /// still unknown is a lottery: wait for every helper at
    /// the airport to report, bounded so a dead position feed
    /// still falls through to the honest direct attempt.
    public static bool JetwayDockDecisionReady(
        int helpersAtAirport, int helpersWithPosition,
        double waitedSeconds) =>
        helpersAtAirport == 0 ||
        helpersWithPosition >= helpersAtAirport ||
        waitedSeconds >= 15;

    /// Test 205 (log 235939): adjacent LEBL gates are ~43 m
    /// apart, so the old 60 m tolerance removed GATE 258's
    /// placeholder for a GATE 260 dock, the allocator
    /// re-parked the helper at 258 and the verdict still said
    /// ACOPLADO at 43 m. A helper holding THIS gate sits on
    /// the stand pose (metres, not tens of metres).
    public const double JetwayGateToleranceM = 25;

    public static bool JetwayHelperAtGate(double distanceM) =>
        distanceM <= JetwayGateToleranceM;

    /// ParkedATC allocator verdict: parked stable beyond the
    /// gate tolerance for 10 s means another gate was chosen;
    /// it will not relocate by waiting.
    public static bool JetwayHelperAllocatorMiss(
        double distanceM, double stableSeconds) =>
        distanceM > JetwayGateToleranceM &&
        stableSeconds >= 10;

    /// Test 205: of 200 placeholders assigned at LEBL only
    /// 91 ever reported a position; the other 109 were not
    /// parked by the allocator and polling them flooded the
    /// log with UNRECOGNIZED_ID (~110/s). A helper with no
    /// position after this long is not parked: retire it
    /// instead of polling it forever.
    public static bool JetwayHelperNotParked(
        bool positionKnown, double ageSeconds) =>
        !positionKnown && ageSeconds >= 8;

    public static bool AdoptPlaceholderAsDocked(
        string placeholderType, string aircraftType,
        double distanceM) =>
        distanceM <= 20 &&
        string.Equals(placeholderType?.Trim(),
            aircraftType?.Trim(),
            StringComparison.OrdinalIgnoreCase);

    public static double PlaceholderDistanceM(
        double lat1, double lon1, double lat2, double lon2)
    {
        var north = (lat1 - lat2) * 111320.0;
        var east = (lon1 - lon2) * 111320.0 *
            Math.Cos(lat2 * Math.PI / 180.0);
        return Math.Sqrt(north * north + east * east);
    }

    public static int NearestPlaceholderIndex(
        IReadOnlyList<(double Lat, double Lon)> placeholders,
        double lat, double lon, double toleranceM)
    {
        var best = -1;
        var bestDist = toleranceM;
        for (var i = 0; i < placeholders.Count; i++)
        {
            var north = (placeholders[i].Lat - lat) * 111320.0;
            var east = (placeholders[i].Lon - lon) * 111320.0 *
                Math.Cos(lat * Math.PI / 180.0);
            var d = Math.Sqrt(north * north + east * east);
            if (d < bestDist) { bestDist = d; best = i; }
        }
        return best;
    }
}
