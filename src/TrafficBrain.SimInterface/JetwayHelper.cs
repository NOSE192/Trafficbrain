using Microsoft.Extensions.Logging;
using Microsoft.FlightSimulator.SimConnect;

namespace TrafficBrain.SimInterface;

/// Test 195: invisible ParkedATC jetway helper.
///
/// MSFS only docks a jetway to an aircraft in its ATC parking
/// table (user / ParkedATC / EnrouteATC); TrafficBrain traffic
/// is NonATC and TOGGLE_JETWAY is ignored for it (DevSupport
/// 17529, Jon's tests 183-194). Known workaround, implemented
/// here with own code: invisible placeholder helpers claim the
/// jetway gates when the airport loads; when a TrafficBrain
/// aircraft parks, its gate's placeholder is removed and a
/// helper of the aircraft's type is created ParkedATC on the
/// freed gate under it, so the sim docks the bridge to the
/// helper's door = our aircraft's door. Before pushback the
/// helper gets a retract flight plan, the bridge goes home,
/// and the helper stays as the gate's placeholder.
///
/// The helper models live in a Community package this app
/// writes on Jon's PC (trafficbrain-jetway-helper): one
/// invisible SimObject per type, door geometry copied from
/// that type's FSLTL flight_model.cfg interactive_point.0
/// when found. Writing the package needs a sim restart before
/// titles exist; until then Dock reports unavailable and the
/// rear-stairs fallback stays. Nothing here fakes a docking:
/// JetwayConnected is only set when the helper object exists
/// parked within tolerance of the stand.
public partial class SimConnectClient
{
    private sealed class JetwayHelperState
    {
        public uint ObjectId;
        public string Icao = "";
        public string Type = "";
        public double Lat, Lon;
        public bool PositionKnown;
        public bool Docked;
        public string DockKey = "";
        public DateTime AssignedUtc = DateTime.UtcNow;
        public DateTime PositionSinceUtc;
        public DateTime LastPositionChangeUtc;
        public double LoggedLat, LoggedLon;
        public bool PositionLogged;
        public bool Cancelled;
        public DateTime LastPositionPollUtc;
    }

    private readonly Dictionary<uint, JetwayHelperState>
        _jetwayHelpers = new();
    private readonly Dictionary<uint, JetwayHelperState>
        _jetwayRequests = new();
    private uint _nextJetwayRequest = 2400;
    // Test 204: position asked directly on each helper
    // ObjectId (request range 3000-3999, one id per poll,
    // reply removes it). The traffic snapshot this used to
    // ride on never reported a helper in Jon's logs, so
    // every placeholder stayed position-unknown and dock
    // decisions were allocator lottery (log 204622).
    private readonly Dictionary<uint, (uint ObjectId,
        DateTime AskedUtc)> _jetwayPositionRequests = new();
    private uint _nextJetwayPositionRequest = 3000;
    private DateTime _jetwayLastPositionPollUtc =
        DateTime.MinValue;
    private string _jetwayPreparedIcao = "";
    private bool _jetwayPreparing;
    // Test 203: layout can arrive before the background
    // package write finishes (log 203827: layout 20:38:34,
    // package ready 20:38:35). The claim is remembered and
    // started by UpdateJetwayHelpers once titles/package are
    // present, instead of being silently dropped forever.
    private string _jetwayClaimIcao = "";
    private string _jetwayClaimType = "A20N";
    private bool _jetwayClaimPending;
    private readonly object _jetwayClaimLock = new();
    private DateTime _jetwayLastSpawnUtc = DateTime.MinValue;
    private int _jetwaySpawnCount;
    // Test 205: verified claim chain. The next placeholder
    // is only spawned once the previous one reports a parked
    // position; assigned-but-never-parked helpers (109 of
    // 200 at LEBL, log 235939) stop the claim instead of
    // flooding position polls with UNRECOGNIZED_ID.
    private uint _jetwayClaimAwaitingObjectId;
    private DateTime _jetwayClaimAwaitingSinceUtc;
    // Test 207: placeholders claim gates but their jetways
    // must stay home until an aircraft actually parks
    // there (photos 2026-12-27: every empty stand showed
    // jetway deployed + pushback tug). After the claim,
    // retract each placeholder's bridge staggered; adopt
    // re-docks with TOGGLE_JETWAY on the ParkedATC helper.
    private readonly Queue<uint> _jetwayRetractQueue =
        new();
    private DateTime _jetwayNextRetractUtc =
        DateTime.MinValue;
    private string? _jetwayPackageRoot;

    private sealed class PendingDock
    {
        public required string Key;
        public required string Icao;
        public required string Type;
        public double StandLat, StandLon;
        public double WingSpanM = 36;
        public required Action<bool, string> Done;
        public DateTime StartedUtc = DateTime.UtcNow;
        public DateTime SpawnAtUtc;
        public bool Spawned;
        public uint HelperObjectId;
        // Test 204: decision deferred until placeholder
        // positions are known (bounded, see GroundLogic).
        public bool DecisionPending;
        public DateTime DecisionWaitStartedUtc;
    }

    private readonly Dictionary<string, PendingDock>
        _pendingDocks = new();

    /// True when the helper package exists in a Community root
    /// (titles may still need a sim restart to load).
    public bool JetwayHelperPackagePresent =>
        _jetwayPackageRoot != null &&
        Directory.Exists(_jetwayPackageRoot);

    /// Write/refresh the helper package in the first existing
    /// Community root. Returns a status line for the log/UI.
    /// Copying flight_model.cfg happens locally on Jon's PC
    /// from his own FSLTL install; nothing is redistributed.
    public string EnsureJetwayHelperPackage(
        IEnumerable<string> communityRoots,
        IEnumerable<(string Type, double WingSpanM)> types)
    {
        try
        {
            var root = communityRoots.FirstOrDefault(r =>
                !string.IsNullOrWhiteSpace(r) &&
                Directory.Exists(r));
            if (root == null)
                return "sin carpeta Community: helper no escrito";
            var pkg = Path.Combine(root,
                GroundLogic.JetwayHelperPackageFolder);
            var written = new List<(string, long, long)>();
            var typeList = types
                .GroupBy(t => t.Type.ToUpperInvariant())
                .Select(g => g.First()).ToList();
            foreach (var (type, span) in typeList)
            {
                var dir = Path.Combine(pkg, "SimObjects",
                    "Airplanes",
                    "TrafficBrainJetwayHelper_" + type);
                Directory.CreateDirectory(
                    Path.Combine(dir, "model"));
                void Write(string rel, string content)
                {
                    var path = Path.Combine(dir, rel);
                    Directory.CreateDirectory(
                        Path.GetDirectoryName(path)!);
                    if (!File.Exists(path) ||
                        File.ReadAllText(path) != content)
                        File.WriteAllText(path, content);
                    written.Add((
                        "SimObjects/Airplanes/" +
                        "TrafficBrainJetwayHelper_" + type +
                        "/" + rel.Replace('\\', '/'),
                        new FileInfo(path).Length,
                        File.GetLastWriteTimeUtc(path)
                            .ToFileTimeUtc()));
                }
                // Test 200: clone the type's FULL cfg set
                // from its FSLTL base folder (local copy).
                // 195 shipped aircraft+flight_model only and
                // MSFS answered OBJECT_CONTAINER on the first
                // placeholder (log 192126, after restart):
                // the container was incomplete, not unloaded.
                var baseDir = FindFsltlBaseFolder(root, type);
                string? Src(string name) => baseDir == null
                    ? null
                    : File.Exists(Path.Combine(baseDir, name))
                        ? Path.Combine(baseDir, name) : null;
                var srcCfg = Src("aircraft.cfg");
                Write("aircraft.cfg", srcCfg != null
                    ? GroundLogic.JetwayHelperDerivedAircraftCfg(
                        File.ReadAllText(srcCfg), type)
                    : GroundLogic.JetwayHelperAircraftCfg(
                        type, span));
                // Test 201: invisible model the way MSFS
                // expects it: model.cfg names a model XML
                // (normal=empty.xml), the XML declares one
                // LOD, the glTF is one empty node, no mesh.
                // 195-200 named the glTF directly in
                // model.cfg and the container was rejected
                // (OBJECT_CONTAINER, logs 192126/194755).
                Write("model/model.cfg",
                    GroundLogic.JetwayHelperModelCfg());
                Write("model/empty.xml",
                    GroundLogic.JetwayHelperModelXml());
                Write("model/empty.gltf",
                    GroundLogic.JetwayHelperEmptyGltf());
                foreach (var name in new[]
                    { "ai.cfg", "engines.cfg", "systems.cfg",
                      "flight_model.cfg", "cameras.cfg" })
                {
                    var src = Src(name);
                    if (src != null)
                    {
                        var dst = Path.Combine(dir, name);
                        // Test 206: cap wing_span in the
                        // cloned flight_model.cfg so the
                        // allocator also parks the helper
                        // at small gates (GATE 260, log
                        // 000858); door points untouched.
                        var content = name ==
                                "flight_model.cfg"
                            ? GroundLogic
                                .JetwayHelperFlightModelCfg(
                                    File.ReadAllText(src))
                            : File.ReadAllText(src);
                        if (!File.Exists(dst) ||
                            File.ReadAllText(dst) != content)
                            File.WriteAllText(dst, content);
                        written.Add((
                            "SimObjects/Airplanes/" +
                            "TrafficBrainJetwayHelper_" + type +
                            "/" + name,
                            new FileInfo(dst).Length,
                            File.GetLastWriteTimeUtc(dst)
                                .ToFileTimeUtc()));
                    }
                    else if (name == "ai.cfg")
                        Write(name,
                            GroundLogic.JetwayHelperAiCfg());
                }
                // Test 201: panel.cfg cloned from the base
                // folder when it has one; soundai/texture
                // stay empty folders. 195-200 invented
                // panel/soundai/texture .cfg files with a
                // bare [VERSION] section, a format none of
                // those files has; stale copies from that
                // package are removed so layout and disk
                // agree.
                Directory.CreateDirectory(
                    Path.Combine(dir, "panel"));
                var panelSrc = baseDir == null ? null
                    : Path.Combine(baseDir, "panel",
                        "panel.cfg");
                Write("panel/panel.cfg",
                    panelSrc != null && File.Exists(panelSrc)
                        ? File.ReadAllText(panelSrc)
                        : "// TrafficBrain jetway helper: " +
                          "no panel\r\n");
                foreach (var sub in new[]
                    { "soundai", "texture" })
                {
                    Directory.CreateDirectory(
                        Path.Combine(dir, sub));
                    var stale = Path.Combine(dir, sub,
                        sub + ".cfg");
                    if (File.Exists(stale)) File.Delete(stale);
                }
            }
            // Write-if-changed: touching manifest/layout on
            // every app start makes the package look modified
            // to a running sim for no reason.
            void WritePkg(string name, string content)
            {
                var path = Path.Combine(pkg, name);
                if (!File.Exists(path) ||
                    File.ReadAllText(path) != content)
                    File.WriteAllText(path, content);
            }
            WritePkg("manifest.json",
                GroundLogic.JetwayHelperManifestJson(
                    written.Sum(w => w.Item2)));
            WritePkg("layout.json",
                GroundLogic.JetwayHelperLayoutJson(written));
            var isNew = _jetwayPackageRoot != pkg ||
                written.Count > 0; // Test 200: cfg set changed
            _jetwayPackageRoot = pkg;
            var msg = $"paquete helper 0.6.0 en {pkg} " +
                $"({typeList.Count} tipos)" +
                (isNew
                    ? "; si es nuevo o cambió, reinicia " +
                      "MSFS para que cargue los títulos"
                    : "");
            _logger.LogInformation("🧰 Jetway helper: {Msg}", msg);
            return msg;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "🧰 Jetway helper package write failed");
            return "error escribiendo paquete helper: " +
                ex.Message;
        }
    }

    private static string? FindFsltlBaseFolder(
        string communityRoot, string type)
    {
        try
        {
            string? fallback = null;
            foreach (var pkg in Directory.EnumerateDirectories(
                         communityRoot, "fsltl*"))
            {
                var airplanes = Path.Combine(pkg, "SimObjects",
                    "Airplanes");
                if (!Directory.Exists(airplanes)) continue;
                foreach (var dir in Directory
                             .EnumerateDirectories(airplanes))
                {
                    var name = Path.GetFileName(dir);
                    if (!File.Exists(Path.Combine(dir,
                            "flight_model.cfg"))) continue;
                    if (name.EndsWith("_" + type,
                            StringComparison.OrdinalIgnoreCase))
                        return dir;
                    if (fallback == null && name.Contains(type,
                            StringComparison.OrdinalIgnoreCase))
                        fallback = dir;
                }
            }
            return fallback;
        }
        catch { /* best effort */ }
        return null;
    }

    /// Claim jetway gates with invisible placeholders, one at
    /// a time (the sim parks each on a free gate; spawning all
    /// at once races its parking allocator). Stops when a
    /// create fails (gates full) or the safety cap exists
    /// (Test 204: 40 left LEBL target gates unclaimed). Call
    /// once per airport after layout load; no-op without the
    /// package.
    public void PrepareJetwayPlaceholders(
        string icao, string type = "A20N")
    {
        if (string.IsNullOrWhiteSpace(icao)) return;
        icao = icao.Trim().ToUpperInvariant();
        type = string.IsNullOrWhiteSpace(type)
            ? "A20N" : type.Trim().ToUpperInvariant();
        List<JetwayHelperState> stale;
        lock (_jetwayClaimLock)
        {
            var sameAirport = _jetwayPreparedIcao == icao;
            var alreadyClaimed = _jetwayPreparing ||
                _jetwayClaimPending ||
                _jetwayHelpers.Values.Any(h =>
                    h.Icao == icao);
            // A failed first create (0 helpers, not preparing)
            // may be retried by a later layout/manual call;
            // a live/completed claim is never duplicated.
            if (sameAirport && alreadyClaimed) return;
            stale = sameAirport
                ? new List<JetwayHelperState>()
                : _jetwayHelpers.Values
                    .Where(h => h.Icao != icao).ToList();
            foreach (var h in stale)
                _jetwayHelpers.Remove(h.ObjectId);
            if (!sameAirport)
                foreach (var req in _jetwayRequests.Values
                             .Where(r => r.Icao != icao))
                    req.Cancelled = true;
            _jetwayPreparedIcao = icao;
            _jetwayClaimIcao = icao;
            _jetwayClaimType = type;
            _jetwayClaimPending = true;
            _jetwayPreparing = false;
            _jetwaySpawnCount = 0;
            _jetwayClaimAwaitingObjectId = 0;
        }
        foreach (var h in stale)
        {
            var objectId = h.ObjectId;
            var request = _nextJetwayRequest++;
            Enqueue(sc => sc.AIRemoveObject(objectId,
                (DataRequest)request));
        }
        if (stale.Count > 0)
            _logger.LogInformation(
                "🧰 Jetway helper: {Count} placeholders del " +
                "aeropuerto anterior retirados antes de " +
                "reclamar {Icao}", stale.Count, icao);
        if (!TryStartJetwayClaim())
            _logger.LogInformation(
                "🧰 Jetway helper: reclamo de gates en {Icao} " +
                "pendiente hasta que el paquete helper esté " +
                "listo (no se pierde)", icao);
    }

    private bool TryStartJetwayClaim()
    {
        string icao, type;
        lock (_jetwayClaimLock)
        {
            // Cheap gate first: this runs every visual frame,
            // Directory.Exists only while a claim is pending.
            if (!_jetwayClaimPending || _jetwayPreparing)
                return false;
            if (!GroundLogic.JetwayClaimCanStart(
                    JetwayHelperPackagePresent,
                    _jetwayClaimPending, _jetwayPreparing))
                return false;
            _jetwayClaimPending = false;
            _jetwayPreparing = true;
            _jetwaySpawnCount = 0;
            icao = _jetwayClaimIcao;
            type = _jetwayClaimType;
        }
        _logger.LogInformation(
            "🧰 Jetway helper: reclamando gates en {Icao} " +
            "con placeholders invisibles", icao);
        SpawnJetwayHelper(icao, type, dockKey: "");
        return true;
    }

    private void SpawnJetwayHelper(
        string icao, string type, string dockKey)
    {
        Enqueue(sc =>
        {
            var request = _nextJetwayRequest++;
            var state = new JetwayHelperState
            {
                Icao = icao, Type = type, DockKey = dockKey
            };
            _jetwayRequests[request] = state;
            _jetwayLastSpawnUtc = DateTime.UtcNow;
            sc.AICreateParkedATCAircraft(
                GroundLogic.JetwayHelperTitle(type),
                dockKey.Length > 0 ? "TBJW" : "TBJP",
                icao, (DataRequest)request);
            TrackPendingCreate(sc, request,
                $"jetway helper {type} @{icao}",
                () => OnJetwayHelperCreateFailed(request),
                timeoutSeconds: 12);
        });
    }

    private int JetwayParkedCount(string icao) =>
        _jetwayHelpers.Values.Count(h =>
            h.Icao == icao && h.PositionKnown);

    private void FinishJetwayClaim(string icao, string why)
    {
        _jetwayPreparing = false;
        _jetwayClaimAwaitingObjectId = 0;
        foreach (var h in _jetwayHelpers.Values
                     .Where(h => h.Icao == icao &&
                         h.DockKey.Length == 0 && !h.Docked))
            _jetwayRetractQueue.Enqueue(h.ObjectId);
        _logger.LogInformation(
            "🧰 Jetway helper: {Count} gates reclamados " +
            "en {Icao} con placeholders invisibles ({Why})",
            JetwayParkedCount(icao), icao, why);
    }

    private void OnJetwayHelperCreateFailed(uint request)
    {
        if (!_jetwayRequests.Remove(request, out var state))
            return;
        if (state.DockKey.Length > 0 &&
            _pendingDocks.Remove(state.DockKey, out var dock))
        {
            dock.Done(false,
                "helper ParkedATC no creado (¿paquete sin " +
                "cargar? reinicia MSFS)");
            return;
        }
        // Placeholder create failed: gates full or titles not
        // loaded. Stop claiming; dock attempts will report.
        FinishJetwayClaim(state.Icao,
            "create rechazado, gates llenos o títulos sin cargar");
    }

    /// Called from OnRecvAssignedObjectId for helper requests.
    private bool TryJetwayHelperAssigned(
        uint requestId, uint objectId)
    {
        if (!_jetwayRequests.Remove(requestId, out var state))
            return false;
        state.ObjectId = objectId;
        state.AssignedUtc = DateTime.UtcNow;
        if (state.Cancelled)
        {
            var removeRequest = _nextJetwayRequest++;
            Enqueue(sc => sc.AIRemoveObject(objectId,
                (DataRequest)removeRequest));
            _logger.LogWarning(
                "🧰 Jetway helper {ObjectId} de {Icao} llegó " +
                "tras cambiar de aeropuerto; retirado",
                objectId, state.Icao);
            return true;
        }
        _jetwayHelpers[objectId] = state;
        _logger.LogInformation(
            "🧰 Jetway helper asignado: ObjectId={ObjectId} " +
            "tipo={Type} icao={Icao} rol={Role}; esperando " +
            "posición del allocator", objectId, state.Type,
            state.Icao,
            state.DockKey.Length > 0
                ? "dock " + state.DockKey : "placeholder");
        if (state.DockKey.Length > 0)
        {
            if (_pendingDocks.TryGetValue(state.DockKey,
                    out var dock))
                dock.HelperObjectId = objectId;
            else
            {
                // Dock cancelled while create was in flight:
                // keep it as a gate placeholder, never let it
                // advance the placeholder claim chain.
                _logger.LogWarning(
                    "🧰 Jetway helper {ObjectId}: dock " +
                    "cancelado en vuelo; queda como placeholder",
                    objectId);
                state.DockKey = "";
            }
        }
        else if (_jetwayPreparing)
        {
            // Verified chain (Test 205): wait for this
            // placeholder's parked position before spawning
            // the next; NoteJetwayHelperPosition advances,
            // UpdateJetwayHelpers stops the claim on timeout.
            _jetwaySpawnCount++;
            if (_jetwaySpawnCount >=
                GroundLogic.JetwayPlaceholderCap)
                FinishJetwayClaim(state.Icao,
                    "tope de seguridad alcanzado");
            else
            {
                _jetwayClaimAwaitingObjectId = objectId;
                _jetwayClaimAwaitingSinceUtc = DateTime.UtcNow;
                PollJetwayHelperPosition(state);
            }
        }
        return true;
    }

    /// Helper positions, from the direct per-object poll
    /// below (traffic snapshot kept as a second source).
    internal void NoteJetwayHelperPosition(
        uint objectId, string title, double lat, double lon)
    {
        if (!_jetwayHelpers.TryGetValue(objectId, out var h))
            return;
        var now = DateTime.UtcNow;
        if (!h.PositionKnown)
        {
            h.PositionSinceUtc = now;
            h.LastPositionChangeUtc = now;
        }
        else if (GroundLogic.PlaceholderDistanceM(
                     lat, lon, h.Lat, h.Lon) > 1)
            h.LastPositionChangeUtc = now;
        h.Lat = lat; h.Lon = lon; h.PositionKnown = true;
        // Verified claim chain: this placeholder parked, so
        // the next gate can be claimed.
        if (_jetwayPreparing &&
            _jetwayClaimAwaitingObjectId == objectId &&
            h.Icao == _jetwayClaimIcao)
        {
            _jetwayClaimAwaitingObjectId = 0;
            // Stacked on the allocator overflow point
            // (112 placeholders on one coordinate, log
            // 000858): no real gate was claimed, so the
            // claim ends instead of piling up helpers.
            var duplicate = _jetwayHelpers.Values.Any(o =>
                o.ObjectId != objectId && o.Icao == h.Icao &&
                o.PositionKnown &&
                GroundLogic.JetwayPositionDuplicate(
                    GroundLogic.PlaceholderDistanceM(
                        lat, lon, o.Lat, o.Lon)));
            if (duplicate)
            {
                _jetwayHelpers.Remove(objectId);
                var removeRequest = _nextJetwayRequest++;
                Enqueue(sc => sc.AIRemoveObject(objectId,
                    (DataRequest)removeRequest));
                FinishJetwayClaim(h.Icao,
                    "allocator sin más gates para este tipo");
            }
            else
                SpawnJetwayHelper(h.Icao, h.Type, "");
        }
        var movedSinceLog = !h.PositionLogged
            ? double.PositiveInfinity
            : GroundLogic.PlaceholderDistanceM(
                lat, lon, h.LoggedLat, h.LoggedLon);
        if (movedSinceLog < 25) return;
        h.PositionLogged = true;
        h.LoggedLat = lat; h.LoggedLon = lon;
        var dockNote = "";
        if (h.DockKey.Length > 0 &&
            _pendingDocks.TryGetValue(h.DockKey, out var dock))
            dockNote = $"; {GroundLogic.PlaceholderDistanceM(lat, lon, dock.StandLat, dock.StandLon):F1} m del stand {dock.StandLat:F6},{dock.StandLon:F6}";
        _logger.LogInformation(
            "🧰 Jetway helper posición allocator: " +
            "ObjectId={ObjectId} tipo={Type} rol={Role} " +
            "lat={Lat:F6} lon={Lon:F6}{DockNote}",
            objectId, h.Type,
            h.DockKey.Length > 0
                ? "dock " + h.DockKey : "placeholder",
            lat, lon, dockNote);
    }

    /// Test 204: ask each helper where the allocator parked
    /// it, directly on its ObjectId, once a second while its
    /// position is unknown, freshly known (allocator may
    /// still settle it) or a dock verdict depends on it.
    /// Settled placeholders are not polled again.
    private void PollJetwayHelperPosition(
        JetwayHelperState h)
    {
        var now = DateTime.UtcNow;
        h.LastPositionPollUtc = now;
        var request = _nextJetwayPositionRequest;
        _nextJetwayPositionRequest =
            request >= 3999 ? 3000 : request + 1;
        var objectId = h.ObjectId;
        _jetwayPositionRequests[request] = (objectId, now);
        Enqueue(sc => sc.RequestDataOnSimObject(
            (DataRequest)request,
            DataDefinition.JetwayHelperPosition,
            objectId, SIMCONNECT_PERIOD.ONCE,
            SIMCONNECT_DATA_REQUEST_FLAG.DEFAULT,
            0, 0, 0));
    }

    private void PollJetwayHelperPositions()
    {
        var now = DateTime.UtcNow;
        if ((now - _jetwayLastPositionPollUtc)
                .TotalSeconds < 1)
            return;
        _jetwayLastPositionPollUtc = now;
        // Prune polls the sim never answered.
        foreach (var stale in _jetwayPositionRequests
                     .Where(kv => (now - kv.Value.AskedUtc)
                         .TotalSeconds > 10)
                     .Select(kv => kv.Key).ToList())
            _jetwayPositionRequests.Remove(stale);
        // Test 205: retire helpers the allocator never
        // parked instead of polling them into an
        // UNRECOGNIZED_ID flood. Dock helpers and the claim
        // chain's awaiting placeholder have their own
        // verdicts/timeouts.
        var notParked = _jetwayHelpers.Values
            .Where(h => h.DockKey.Length == 0 &&
                h.ObjectId != _jetwayClaimAwaitingObjectId &&
                GroundLogic.JetwayHelperNotParked(
                    h.PositionKnown,
                    (now - h.AssignedUtc).TotalSeconds))
            .ToList();
        foreach (var h in notParked)
        {
            _jetwayHelpers.Remove(h.ObjectId);
            var objectId = h.ObjectId;
            var removeRequest = _nextJetwayRequest++;
            Enqueue(sc => sc.AIRemoveObject(objectId,
                (DataRequest)removeRequest));
        }
        if (notParked.Count > 0)
            _logger.LogWarning(
                "🧰 Jetway helper: {Count} placeholders sin " +
                "posición en 8 s retirados (no aparcados por " +
                "el allocator)", notParked.Count);
        foreach (var h in _jetwayHelpers.Values.ToList())
        {
            var dockPending = h.DockKey.Length > 0 &&
                _pendingDocks.ContainsKey(h.DockKey);
            var fresh = h.PositionKnown &&
                (now - h.PositionSinceUtc).TotalSeconds < 5;
            if (h.PositionKnown && !dockPending && !fresh)
                continue;
            if ((now - h.LastPositionPollUtc)
                    .TotalSeconds < 1)
                continue;
            PollJetwayHelperPosition(h);
        }
    }

    /// Reply to PollJetwayHelperPositions. The ObjectId in
    /// the packet is authoritative; the request map only
    /// retires the poll id.
    internal void NoteJetwayHelperPositionReply(
        uint requestId, uint objectId, double lat, double lon)
    {
        _jetwayPositionRequests.Remove(requestId);
        if (!double.IsFinite(lat) || !double.IsFinite(lon) ||
            Math.Abs(lat) > 90 || Math.Abs(lon) > 180)
            return;
        NoteJetwayHelperPosition(objectId, "", lat, lon);
    }

    /// Dock the bridge to the aircraft parked at the stand:
    /// remove that gate's placeholder, wait 3 s, create the
    /// helper of the aircraft's type on the freed gate.
    /// Done(true) only when the helper exists parked within
    /// the gate tolerance of the stand (Test 205: 25 m, the
    /// adjacent gate is ~43 m away); Done(false) otherwise.
    public void DockJetwayHelper(string key, string icao,
        string type, double standLat, double standLon,
        Action<bool, string> done, double wingSpanM = 36)
    {
        if (!JetwayHelperPackagePresent)
        {
            done(false, "paquete helper no instalado");
            return;
        }
        var dock = new PendingDock
        {
            Key = key, Icao = icao.Trim().ToUpperInvariant(),
            Type = type,
            StandLat = standLat, StandLon = standLon,
            WingSpanM = wingSpanM,
            Done = done,
            SpawnAtUtc = DateTime.UtcNow.AddSeconds(3),
            DecisionPending = true,
            DecisionWaitStartedUtc = DateTime.UtcNow
        };
        _pendingDocks[key] = dock;
        // Decide now if positions already allow it; otherwise
        // UpdateJetwayHelpers decides when they land (Test
        // 204: deciding blind was the one-yes-one-no lottery).
        if (JetwayDockDecisionReady(dock))
            DecideDock(dock);
        else
            _logger.LogInformation(
                "🧰 Jetway helper: decisión de acople {Key} " +
                "esperando posiciones de placeholders " +
                "(máx 15 s)", key);
    }

    private bool JetwayDockDecisionReady(PendingDock dock)
    {
        var helpers = _jetwayHelpers.Values
            .Where(h => h.Icao == dock.Icao && !h.Docked)
            .ToList();
        // A known placeholder already holding this gate
        // decides now, even mid-claim (Test 205).
        if (helpers.Any(h => h.PositionKnown &&
                GroundLogic.JetwayHelperAtGate(
                    GroundLogic.PlaceholderDistanceM(
                        h.Lat, h.Lon,
                        dock.StandLat, dock.StandLon))))
            return true;
        // While the claim chain is still parking placeholders
        // the target gate may yet be claimed; same 15 s bound.
        if ((_jetwayPreparing || _jetwayClaimPending) &&
            (DateTime.UtcNow - dock.DecisionWaitStartedUtc)
                .TotalSeconds < 15)
            return false;
        return GroundLogic.JetwayDockDecisionReady(
            helpers.Count,
            helpers.Count(h => h.PositionKnown),
            (DateTime.UtcNow - dock.DecisionWaitStartedUtc)
                .TotalSeconds);
    }

    /// Shared stand: a heavy clears the whole L/C/R
    /// placeholder group inside its wingspan (except an
    /// adopted helper) so the allocator can park its helper
    /// on the centre stand, not a sub-stand.
    private void ClearSharedStandPlaceholders(
        PendingDock dock, uint exceptObjectId = 0)
    {
        var radius = GroundLogic
            .JetwaySharedStandClearRadiusM(dock.WingSpanM);
        if (radius <= 0) return;
        var group = _jetwayHelpers.Values
            .Where(h => h.Icao == dock.Icao && !h.Docked &&
                h.ObjectId != exceptObjectId &&
                h.PositionKnown &&
                GroundLogic.PlaceholderDistanceM(
                    h.Lat, h.Lon,
                    dock.StandLat, dock.StandLon) <= radius)
            .ToList();
        foreach (var h in group)
        {
            _jetwayHelpers.Remove(h.ObjectId);
            var objectId = h.ObjectId;
            var removeRequest = _nextJetwayRequest++;
            Enqueue(sc => sc.AIRemoveObject(objectId,
                (DataRequest)removeRequest));
        }
        if (group.Count > 0)
            _logger.LogInformation(
                "🧰 Jetway helper: stand compartido de {Key}: " +
                "{Count} placeholders L/C/R retirados en " +
                "{Radius:F0} m (span {Span:F0} m)",
                dock.Key, group.Count, radius,
                dock.WingSpanM);
    }

    /// Adopt the placeholder already under the aircraft,
    /// free its gate for a helper of the aircraft's type,
    /// or (no placeholder held this gate) try direct and let
    /// the position verdict decide honestly.
    private void DecideDock(PendingDock dock)
    {
        dock.DecisionPending = false;
        var airportHelpers = _jetwayHelpers.Values
            .Where(h => h.Icao == dock.Icao && !h.Docked)
            .ToList();
        var placeholders = airportHelpers
            .Where(h => h.PositionKnown).ToList();
        var idx = GroundLogic.NearestPlaceholderIndex(
            placeholders.Select(h => (h.Lat, h.Lon)).ToList(),
            dock.StandLat, dock.StandLon,
            GroundLogic.JetwayGateToleranceM);
        if (idx >= 0)
        {
            var ph = placeholders[idx];
            var dist = GroundLogic.PlaceholderDistanceM(
                ph.Lat, ph.Lon, dock.StandLat, dock.StandLon);
            if (GroundLogic.AdoptPlaceholderAsDocked(
                    ph.Type, dock.Type, dist))
            {
                ph.Docked = true;
                ph.DockKey = dock.Key;
                // Bridge was retracted after the claim;
                // ParkedATC helper accepts TOGGLE_JETWAY.
                ToggleJetway(ph.ObjectId);
                ClearSharedStandPlaceholders(dock, ph.ObjectId);
                _pendingDocks.Remove(dock.Key);
                _logger.LogInformation(
                    "🧰 Jetway helper acoplado {Key}: placeholder " +
                    "{Type} ya bajo el avión ({Dist:F1} m del " +
                    "stand), adoptado sin re-spawn",
                    dock.Key, dock.Type, dist);
                dock.Done(true,
                    "placeholder adoptado bajo el avión");
                return;
            }
            dock.SpawnAtUtc = DateTime.UtcNow.AddSeconds(3);
            _jetwayHelpers.Remove(ph.ObjectId);
            var removeRequest = _nextJetwayRequest++;
            Enqueue(sc => sc.AIRemoveObject(ph.ObjectId,
                (DataRequest)removeRequest));
            _logger.LogInformation(
                "🧰 Jetway helper: placeholder {ObjectId} " +
                "fuera del gate de {Key} ({Dist:F1} m del " +
                "stand, {Lat:F6},{Lon:F6}), helper {Type} en 3 s",
                ph.ObjectId, dock.Key, dist, ph.Lat, ph.Lon,
                dock.Type);
            ClearSharedStandPlaceholders(dock);
        }
        else
        {
            dock.SpawnAtUtc = DateTime.UtcNow;
            var nearest = placeholders.Count == 0
                ? -1
                : placeholders.Min(h =>
                    GroundLogic.PlaceholderDistanceM(
                        h.Lat, h.Lon,
                        dock.StandLat, dock.StandLon));
            ClearSharedStandPlaceholders(dock);
            if (GroundLogic.JetwaySharedStandClearRadiusM(
                    dock.WingSpanM) > 0)
                dock.SpawnAtUtc =
                    DateTime.UtcNow.AddSeconds(3);
            _logger.LogWarning(
                "🧰 Jetway helper: sin placeholder en el gate " +
                "de {Key}; intento directo (helpers={Helpers}, " +
                "con posición={Known}, placeholder más cercano=" +
                "{Nearest:F1} m, stand={Lat:F6},{Lon:F6})",
                dock.Key, airportHelpers.Count,
                placeholders.Count, nearest,
                dock.StandLat, dock.StandLon);
        }
    }

    /// Retract: give the docked helper a flight plan out, the
    /// bridge goes home, helper stays as gate placeholder.
    public void UndockJetwayHelper(string key)
    {
        // Test 199: a dock still pending (helper not yet
        // parked/verified) is cancelled too, or it would
        // dock AFTER access release / teardown and stay.
        _pendingDocks.Remove(key);
        foreach (var pending in _jetwayHelpers.Values.Where(
                     h => h.DockKey == key && !h.Docked))
            pending.DockKey = "";
        var helper = _jetwayHelpers.Values.FirstOrDefault(
            h => h.DockKey == key && h.Docked);
        if (helper == null) return;
        helper.Docked = false;
        helper.DockKey = "";
        Enqueue(sc =>
        {
            try
            {
                var pln = WriteRetractPlan(helper.Icao);
                // Real managed wrapper signature (Jon's PC,
                // Test 196 CS7036): (ObjectID, flight-plan
                // path, RequestID). Unique jetway-range id so
                // an exception reply is attributable and never
                // collides with a pending helper create.
                sc.AISetAircraftFlightPlan(
                    helper.ObjectId, pln,
                    (DataRequest)_nextJetwayRequest++);
                _logger.LogInformation(
                    "🧰 Jetway helper: retract plan a {Icao}, " +
                    "pasarela a casa", helper.Icao);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "🧰 Jetway helper retract failed");
            }
        });
    }

    private static string WriteRetractPlan(string icao)
    {
        var path = Path.Combine(Path.GetTempPath(),
            "trafficbrain-jetway-retract.pln");
        File.WriteAllText(path,
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\r\n" +
            "<SimBase.Document Type=\"AceXML\" version=\"1,0\">\r\n" +
            "<Descr>AceXML Document</Descr>\r\n" +
            "<FlightPlan.FlightPlan>\r\n" +
            "<Title>TrafficBrain jetway retract</Title>\r\n" +
            "<FPType>IFR</FPType>\r\n" +
            "<CruisingAlt>3000</CruisingAlt>\r\n" +
            "<DepartureID>" + icao + "</DepartureID>\r\n" +
            "<DestinationID>" + icao + "</DestinationID>\r\n" +
            "<Descr>retract</Descr>\r\n" +
            "<DepartureName>" + icao + "</DepartureName>\r\n" +
            "<DestinationName>" + icao +
            "</DestinationName>\r\n" +
            "<AppVersion><AppVersionMajor>11</AppVersionMajor>" +
            "<AppVersionBuild>282174</AppVersionBuild>" +
            "</AppVersion>\r\n" +
            "</FlightPlan.FlightPlan>\r\n</SimBase.Document>\r\n");
        return path;
    }

    /// Pump-thread tick (VisualFrame): spawn due dock helpers,
    /// verify parked position, time out honestly at 90 s.
    public void UpdateJetwayHelpers()
    {
        TryStartJetwayClaim();
        PollJetwayHelperPositions();
        if (_jetwayRetractQueue.Count > 0 &&
            DateTime.UtcNow >= _jetwayNextRetractUtc)
        {
            _jetwayNextRetractUtc =
                DateTime.UtcNow.AddMilliseconds(200);
            var retractId = _jetwayRetractQueue.Dequeue();
            if (_jetwayHelpers.TryGetValue(retractId,
                    out var rh) && !rh.Docked &&
                rh.DockKey.Length == 0)
                // Test 208: symmetric toggle, no flight
                // plan (helper must never taxi out).
                ToggleJetway(retractId);
        }
        // Verified claim chain timeout: the awaiting
        // placeholder never parked (gates full), so the
        // claim ends with the parked count it reached.
        if (_jetwayPreparing &&
            _jetwayClaimAwaitingObjectId != 0 &&
            (DateTime.UtcNow - _jetwayClaimAwaitingSinceUtc)
                .TotalSeconds > 5)
        {
            var deadId = _jetwayClaimAwaitingObjectId;
            var icao = _jetwayClaimIcao;
            if (_jetwayHelpers.Remove(deadId, out var dead))
                icao = dead.Icao;
            var removeRequest = _nextJetwayRequest++;
            Enqueue(sc => sc.AIRemoveObject(deadId,
                (DataRequest)removeRequest));
            FinishJetwayClaim(icao,
                "el allocator ya no aparca más placeholders");
        }
        if (_pendingDocks.Count == 0) return;
        foreach (var dock in _pendingDocks.Values.ToList())
        {
            if (dock.DecisionPending)
            {
                if (JetwayDockDecisionReady(dock))
                    DecideDock(dock);
                // Adopted inside DecideDock removes the dock;
                // a deferred decision never spawns blind.
                continue;
            }
            if (!dock.Spawned &&
                DateTime.UtcNow >= dock.SpawnAtUtc)
            {
                dock.Spawned = true;
                SpawnJetwayHelper(dock.Icao, dock.Type,
                    dock.Key);
                continue;
            }
            // Dock helper assigned but never parked: fail in
            // 15 s instead of polling a dead object for 90 s.
            if (dock.HelperObjectId != 0 &&
                _jetwayHelpers.TryGetValue(
                    dock.HelperObjectId, out var dh) &&
                !dh.PositionKnown &&
                (DateTime.UtcNow - dh.AssignedUtc)
                    .TotalSeconds >= 15)
            {
                _pendingDocks.Remove(dock.Key);
                _jetwayHelpers.Remove(dh.ObjectId);
                var removeRequest = _nextJetwayRequest++;
                Enqueue(sc => sc.AIRemoveObject(dh.ObjectId,
                    (DataRequest)removeRequest));
                _logger.LogWarning(
                    "🧰 Jetway helper NO acoplado {Key}: el " +
                    "allocator no aparcó ObjectId={ObjectId} " +
                    "en 15 s", dock.Key, dh.ObjectId);
                dock.Done(false,
                    "allocator no aparcó el helper en 15 s");
                continue;
            }
            if (dock.HelperObjectId != 0 &&
                _jetwayHelpers.TryGetValue(
                    dock.HelperObjectId, out var h) &&
                h.PositionKnown)
            {
                var dist = GroundLogic.PlaceholderDistanceM(
                    h.Lat, h.Lon, dock.StandLat, dock.StandLon);
                if (GroundLogic.JetwayHelperAtGate(dist))
                {
                    h.Docked = true;
                    _pendingDocks.Remove(dock.Key);
                    _logger.LogInformation(
                        "🧰 Jetway helper acoplado {Key} " +
                        "({Type} en el gate, ObjectId={ObjectId}, " +
                        "{Dist:F1} m del stand, {Lat:F6},{Lon:F6})",
                        dock.Key, dock.Type, h.ObjectId, dist,
                        h.Lat, h.Lon);
                    dock.Done(true, "helper en el gate");
                    continue;
                }
                var stableSec = (DateTime.UtcNow -
                    (h.LastPositionChangeUtc > h.AssignedUtc
                        ? h.LastPositionChangeUtc
                        : h.AssignedUtc)).TotalSeconds;
                if (GroundLogic.JetwayHelperAllocatorMiss(
                        dist, stableSec))
                {
                    // ParkedATC does not relocate: the allocator
                    // chose another gate. Fail honestly now
                    // instead of hiding it for 90 s; the helper
                    // stays claiming that other gate.
                    _pendingDocks.Remove(dock.Key);
                    h.DockKey = "";
                    _logger.LogWarning(
                        "🧰 Jetway helper NO acoplado {Key}: el " +
                        "allocator aparcó ObjectId={ObjectId} a " +
                        "{Dist:F1} m del stand " +
                        "({Lat:F6},{Lon:F6} vs stand " +
                        "{StandLat:F6},{StandLon:F6})",
                        dock.Key, h.ObjectId, dist, h.Lat, h.Lon,
                        dock.StandLat, dock.StandLon);
                    dock.Done(false,
                        $"allocator aparcó el helper a {dist:F0} m del gate");
                    continue;
                }
            }
            if ((DateTime.UtcNow - dock.StartedUtc)
                    .TotalSeconds > 90)
            {
                _pendingDocks.Remove(dock.Key);
                var helper = dock.HelperObjectId != 0 &&
                    _jetwayHelpers.TryGetValue(
                        dock.HelperObjectId, out var hh)
                    ? hh : null;
                if (helper != null) helper.DockKey = "";
                _logger.LogWarning(
                    "🧰 Jetway helper timeout {Key}: " +
                    "ObjectId={ObjectId} posiciónConocida={Known} " +
                    "lat={Lat:F6} lon={Lon:F6} stand=" +
                    "{StandLat:F6},{StandLon:F6}",
                    dock.Key, dock.HelperObjectId,
                    helper?.PositionKnown ?? false,
                    helper?.Lat ?? 0, helper?.Lon ?? 0,
                    dock.StandLat, dock.StandLon);
                dock.Done(false,
                    "helper no aparcó en este gate en 90 s");
            }
        }
    }
}
