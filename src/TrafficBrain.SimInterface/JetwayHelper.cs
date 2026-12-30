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
        // Test 209 LAB: flight-plan retract ya aplicado (o
        // brazo LAB-C). Un placeholder asi NO se adopta: su
        // pasarela esta en casa o el helper va a moverse;
        // DecideDock lo retira y crea uno fresco.
        public bool Retracted;
        // Test 209 LAB: brazo del experimento que toco este
        // helper ("toggle"/"delete"/"flightplan"), "" = no
        // tocado. Solo los no tocados son candidatos.
        public string LabArm = "";
        public DateTime LabArmUtc;
        // Correccion D-09.2: numero DENTRO de su brazo
        // (LAB-A#1, LAB-B#1, LAB-C#1), no secuencia global.
        public int LabSeq;
        // Correccion D-02: base y vigilancia LAB-C 15 min.
        public double LabBaseLat, LabBaseLon;
        public double LabMaxDisplacementM;
        public bool LabWatchClosed;
        // Fase2 F-02: excepcion SimConnect correlacionada
        // con el envio del plan LAB-C: la vigilancia queda
        // invalidada y nunca cierra COMPLETA (antes el
        // COMPLETA salia igual y solo la disciplina de
        // lectura del log lo salvaba).
        public bool LabWatchInvalidated;
        public bool LabAborted;
        public DateTime LabLastHeartbeatUtc;
        // Correccion R3-02: ultima posicion RECIBIDA tras
        // armar LAB-C. PositionSinceUtc no sirve: solo se
        // fija la primera vez que se conoce la posicion.
        // MinValue = ninguna posicion desde el brazo.
        public DateTime LabLastPositionUtc;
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
    // Test 209 LAB: SIN retract automatico. El 208 mando
    // TOGGLE_JETWAY a los 45 placeholders y las pasarelas
    // siguieron extendidas; el 209 original mandaba flight
    // plan a los 45 sin saber si eso mueve al helper. En
    // el laboratorio los placeholders quedan como baseline
    // (pasarela extendida, foto de Jon) y solo TRES
    // helpers concretos reciben toggle/borrado/flight-plan
    // desde los botones LAB. Nada se despliega en masa.
    private string? _jetwayPackageRoot;
    // Test 209 LAB: huella del paquete tal como quedo en
    // disco en el PC de Jon (version + SHA256; incluye
    // layout.json con FILETIME, D-09.3): identifica esa
    // escritura en esa sesion, NO prueba que el sim lo
    // cargara. La prueba de carga sigue siendo el titulo
    // versionado spawneando.
    private string _jetwayPackageHash = "(sin escribir aun)";
    // Correccion D-09.2: contador por brazo, para que la
    // foto de Jon case con el log (A#1/B#1/C#1).
    private readonly Dictionary<string, int>
        _jetwayLabSeqByArm = new();
    // Correccion D-02: ventana LAB-C. Una salida diferida
    // puede tardar minutos; 120 s no discriminaba nada.
    private const double JetwayLabCWatchSeconds = 900;
    // Correccion R3-02: la vigilancia solo cierra COMPLETA
    // con una posicion recibida hace <=10 s (poll a 1 Hz);
    // si no, INCOMPLETA y no vale como positivo.
    private const double JetwayLabCFreshPositionSeconds = 10;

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
            // Test 209 LAB: huella de sesion en disco
            // (manifest + layout + los archivos escritos en
            // ESTA pasada, en orden de ruta; NO la carpeta
            // entera: un residual que el sim cargue no cambia
            // la huella, R3-04). Identifica esa escritura,
            // no prueba que el sim la cargara.
            // Fase2 F-07: la huella es instrumentacion, nunca
            // fatal: si leer un archivo lanza (bloqueado por
            // el sim/antivirus), el paquete ya esta en disco
            // y el claim debe arrancar igual.
            try
            {
                using var sha = System.Security.Cryptography
                    .SHA256.Create();
                void Mix(string path)
                {
                    if (!File.Exists(path)) return;
                    var bytes = File.ReadAllBytes(path);
                    sha.TransformBlock(bytes, 0, bytes.Length,
                        null, 0);
                }
                Mix(Path.Combine(pkg, "manifest.json"));
                Mix(Path.Combine(pkg, "layout.json"));
                foreach (var w in written
                             .OrderBy(w => w.Item1))
                    Mix(Path.Combine(pkg,
                        w.Item1.Replace('/', Path.DirectorySeparatorChar)));
                sha.TransformFinalBlock(
                    Array.Empty<byte>(), 0, 0);
                _jetwayPackageHash = Convert.ToHexString(
                    sha.Hash!).ToLowerInvariant();
            }
            catch (Exception hashEx)
            {
                _jetwayPackageHash =
                    "(error calculando huella: " +
                    hashEx.Message + ")";
                _logger.LogWarning(hashEx,
                    "🧪 LAB huella del paquete no calculada " +
                    "(no fatal: el paquete esta en disco y " +
                    "el claim sigue)");
            }
            _logger.LogInformation(
                "🧪 LAB paquete helper version={Version} " +
                "sha256={Hash} archivos={Files} bytes={Bytes} " +
                "ruta={Pkg}",
                GroundLogic.JetwayHelperPackageVersion,
                _jetwayPackageHash, written.Count,
                written.Sum(w => w.Item2), pkg);
            var msg = "paquete helper " +
                GroundLogic.JetwayHelperPackageVersion +
                $" en {pkg} ({typeList.Count} tipos)" +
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
        // Fase 2: one read-only RequestJetwayData dump per
        // airport/session (LAB evidence; opt out with
        // TRAFFICBRAIN_JETWAY_DATA_AUTODUMP=0).
        MaybeAutoDumpJetwayData(icao);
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
            RemoveJetwayHelperObject(h.ObjectId,
                "placeholder de aeropuerto anterior");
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

    /// Test 209 LAB: unico camino de borrado de helpers.
    /// Loguea ObjectId + request + SendID del paquete para
    /// cruzar con excepciones y probar que el borrado salio
    /// (y hacia quien). Antes cada sitio encolaba su propio
    /// AIRemoveObject sin dejar rastro correlacionable.
    private void RemoveJetwayHelperObject(
        uint objectId, string why) =>
        Enqueue(sc => RemoveJetwayHelperObjectOnPump(
            sc, objectId, why));

    /// Correccion D-09.5: nucleo unico de borrado, ya en
    /// el pump. LAB-B lo llama directo (antes encolaba su
    /// propio AIRemoveObject y la afirmacion "unico camino"
    /// era falsa); el resto entra por el wrapper de arriba.
    private (uint Request, uint? SendId)
        RemoveJetwayHelperObjectOnPump(
            SimConnect sc, uint objectId, string why)
    {
        var request = _nextJetwayRequest++;
        sc.AIRemoveObject(objectId, (DataRequest)request);
        var sendId = LastSentPacketId(sc);
        _logger.LogInformation(
            "🧪 LAB AIRemoveObject ObjectId={ObjectId} " +
            "request={Request} SendID={SendID} " +
            "motivo={Why}",
            objectId, request,
            sendId?.ToString() ?? "?",
            why);
        if (sendId.HasValue)
            RegisterLabSendId(sendId.Value,
                $"AIRemoveObject ObjectId={objectId} ({why})",
                objectId);
        return (request, sendId);
    }

    private int JetwayParkedCount(string icao) =>
        _jetwayHelpers.Values.Count(h =>
            h.Icao == icao && h.PositionKnown);

    private void FinishJetwayClaim(string icao, string why)
    {
        _jetwayPreparing = false;
        _jetwayClaimAwaitingObjectId = 0;
        _logger.LogInformation(
            "🧰 Jetway helper: {Count} gates reclamados " +
            "en {Icao} con placeholders invisibles ({Why})",
            JetwayParkedCount(icao), icao, why);
        // Test 209 LAB: baseline intacta. Ningun retract en
        // masa (ni toggle 208 ni flight plan 209): Jon
        // fotografia las pasarelas extendidas y luego toca
        // SOLO tres helpers con los botones LAB.
        var held = _jetwayHelpers.Values.Count(h =>
            h.Icao == icao && h.DockKey.Length == 0 &&
            !h.Docked);
        _logger.LogInformation(
            "🧪 LAB claim terminado en {Icao}: {Held} " +
            "placeholders SIN retract automatico (baseline " +
            "para foto). Pulsa LAB DUMP (incluye dump " +
            "JetwayData) y luego LAB-A/B/C, uno cada uno; " +
            "tras cada brazo hay dump JetwayData " +
            "automatico a +30 s y LAB DUMP lo repite al " +
            "momento.", icao, held);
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
            RemoveJetwayHelperObject(objectId,
                "helper cancelado en vuelo");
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
        // Correccion R3-02: evidencia fresca para la
        // vigilancia LAB-C (cada posicion recibida, venga
        // del poll directo o del snapshot de trafico).
        if (h.LabArm == "flightplan")
            h.LabLastPositionUtc = now;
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
                RemoveJetwayHelperObject(objectId,
                    "duplicado en overflow del allocator");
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
        // Correccion D-02: desplazamiento desde la BASE del
        // brazo (no desde la ultima posicion logueada, que
        // se reescribia y podia ocultar un taxi lento).
        // >2 m = el plan es una salida: abort por borrado
        // (jefe D9), nunca dejar un taxi invisible suelto.
        if (h.LabArm == "flightplan" && !h.LabAborted)
        {
            var fromBase = GroundLogic.PlaceholderDistanceM(
                lat, lon, h.LabBaseLat, h.LabBaseLon);
            h.LabMaxDisplacementM = Math.Max(
                h.LabMaxDisplacementM, fromBase);
            if (fromBase > 2)
            {
                h.LabAborted = true;
                _logger.LogWarning(
                    "🧪 LAB-C#{Seq} helper ObjectId={ObjectId} " +
                    "SE MUEVE: {Dist:F1} m desde su base, " +
                    "ahora {Lat:F6},{Lon:F6} ({Sec:F0} s tras " +
                    "el flight plan). ABORT por borrado: el " +
                    "plan valido es una salida, no un retract; " +
                    "descartado en masa.",
                    h.LabSeq, objectId, fromBase, lat, lon,
                    (now - h.LabArmUtc).TotalSeconds);
                _jetwayHelpers.Remove(objectId);
                RemoveJetwayHelperObject(objectId,
                    $"LAB-C#{h.LabSeq} abort: se movio " +
                    $"{fromBase:F1} m");
                return;
            }
        }
        if (movedSinceLog < 25 &&
            h.LabArm != "flightplan") return;
        if (movedSinceLog < 2) return;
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
            RemoveJetwayHelperObject(h.ObjectId,
                "placeholder sin posicion en 8 s");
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
            // Correccion D-02: vigila 15 min al helper
            // LAB-C (antes 120 s); si el flight plan lo pone
            // en taxi, aunque sea tarde, su posicion lo
            // delata y NoteJetwayHelperPosition aborta.
            // Fase2 F-01: tras el cierre (COMPLETA o
            // INCOMPLETA) se sigue polleando con abort hasta
            // fin de sesion: el helper conserva un plan vivo
            // y una salida diferida a los 16 min no puede
            // quedar invisible. Un helper a 1 Hz es barato.
            var labElapsed = (now - h.LabArmUtc).TotalSeconds;
            var labWatch = h.LabArm == "flightplan" &&
                !h.LabAborted;
            if (h.LabArm == "flightplan" && !h.LabAborted &&
                !h.LabWatchClosed && !h.LabWatchInvalidated)
            {
                // Correccion R3-02: edad de la ultima
                // posicion recibida desde el brazo; sin
                // ninguna, la edad es todo lo vigilado. El
                // tiempo transcurrido solo no prueba nada
                // si el sim dejo de responder a los polls.
                var labPosAge = h.LabLastPositionUtc ==
                        DateTime.MinValue
                    ? labElapsed
                    : (now - h.LabLastPositionUtc)
                        .TotalSeconds;
                if (labElapsed >= JetwayLabCWatchSeconds)
                {
                    h.LabWatchClosed = true;
                    if (labPosAge <=
                        JetwayLabCFreshPositionSeconds)
                        _logger.LogInformation(
                            "🧪 LAB-C#{Seq} vigilancia 15 " +
                            "min COMPLETA: ObjectId=" +
                            "{ObjectId} sin moverse >2 m " +
                            "(desplazamiento max {Max:F1} " +
                            "m, ultima posicion hace " +
                            "{Age:F0} s). Solo ahora un " +
                            "LAB-C positivo vale para " +
                            "produccion. Se sigue vigilando " +
                            "con abort hasta fin de sesion " +
                            "(plan vivo, F-01).",
                            h.LabSeq, h.ObjectId,
                            h.LabMaxDisplacementM, labPosAge);
                    else
                        _logger.LogWarning(
                            "🧪 LAB-C#{Seq} vigilancia 15 " +
                            "min INCOMPLETA: ObjectId=" +
                            "{ObjectId} sin posicion desde " +
                            "hace {Age:F0} s (desplazamiento " +
                            "max observado {Max:F1} m). No " +
                            "vale como positivo: el helper " +
                            "no estuvo observado hasta el " +
                            "cierre.",
                            h.LabSeq, h.ObjectId, labPosAge,
                            h.LabMaxDisplacementM);
                }
                else if ((now - h.LabLastHeartbeatUtc)
                             .TotalSeconds >= 60)
                {
                    h.LabLastHeartbeatUtc = now;
                    _logger.LogInformation(
                        "🧪 LAB-C#{Seq} vigilancia t={Sec:F0}s/" +
                        "900s ObjectId={ObjectId} " +
                        "desplazamientoMax={Max:F1} m " +
                        "ultimaPosicionHace={Age:F0}s",
                        h.LabSeq, labElapsed, h.ObjectId,
                        h.LabMaxDisplacementM, labPosAge);
                }
            }
            if (h.PositionKnown && !dockPending && !fresh &&
                !labWatch)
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
            RemoveJetwayHelperObject(h.ObjectId,
                "stand compartido L/C/R");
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
            // Correccion D-09.7/jefe D12: un placeholder
            // tocado por LAB (toggle incluido) NO se adopta
            // como acoplado: si LAB-A demuestra que el toggle
            // retrae, adoptarlo seria marca falsa. Cae al
            // camino de helper fresco de abajo.
            if (!ph.Retracted && ph.LabArm.Length == 0 &&
                GroundLogic.AdoptPlaceholderAsDocked(
                    ph.Type, dock.Type, dist))
            {
                ph.Docked = true;
                ph.DockKey = dock.Key;
                // Test 209 LAB: NO toggle al adoptar. Sin
                // retract automatico la pasarela ya esta
                // acoplada al placeholder; el toggle del 208
                // aqui la mandaria a casa.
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
            RemoveJetwayHelperObject(ph.ObjectId,
                ph.Retracted || ph.LabArm.Length > 0
                    ? $"placeholder tocado LAB " +
                      $"({ph.LabArm}#{ph.LabSeq}): helper " +
                      "fresco en su gate"
                    : "placeholder no adoptable: helper del " +
                      "tipo en su gate");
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

    /// Retract del helper acoplado antes de pushback.
    /// Fase2 F-01: en el build LAB el undock NO despliega
    /// el flight plan valido: ese mecanismo es justo lo que
    /// LAB-C aun no ha probado, y desplegarlo en produccion
    /// lo dejaba taxiando invisible y sin abort (helper
    /// Retracted sin vigilancia, Poll no lo polleaba).
    /// Hasta el veredicto LAB-C, undock = borrado por el
    /// unico camino: la pasarela vuelve al desaparecer el
    /// helper y el gate queda sin placeholder (el siguiente
    /// dock crea helper fresco por el camino existente).
    /// Si LAB-C da positivo, el plan vuelve aqui CON la
    /// misma vigilancia/abort que LAB-C.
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
        helper.Retracted = true;
        Enqueue(sc =>
        {
            try
            {
                // F-02: primero sale el borrado y solo
                // despues se olvida el helper; si
                // AIRemoveObject lanza, sigue en el
                // diccionario (Retracted, no adoptable) y
                // DecideDock lo retirara creando uno fresco.
                RemoveJetwayHelperObjectOnPump(sc,
                    helper.ObjectId,
                    "undock LAB (F-01): borrado, sin plan " +
                    "vivo sin vigilar");
                _jetwayHelpers.Remove(helper.ObjectId);
                _logger.LogInformation(
                    "🧰 Jetway helper undock {Key}: helper " +
                    "ObjectId={ObjectId} borrado (build LAB, " +
                    "F-01: el flight plan valido no se " +
                    "despliega hasta el veredicto LAB-C; " +
                    "gate sin placeholder hasta el proximo " +
                    "dock)", key, helper.ObjectId);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "🧰 Jetway helper undock (borrado) failed");
            }
        });
    }

    /// Correccion D-02: destino del plan de retract.
    /// Generico, sin hardcodear ningun aeropuerto:
    /// 1) override configurable por entorno
    ///    TRAFFICBRAIN_LAB_C_DESTINATION (ICAO de 4 letras,
    ///    distinto del origen Y presente con coordenadas
    ///    en la lista Facility; correccion R3-01: sin
    ///    coordenadas se rechaza el brazo devolviendo
    ///    null, nunca waypoint destino con las coordenadas
    ///    del origen, que seria un plan circular);
    /// 2) el aeropuerto cercano mas proximo de la lista
    ///    Facility del sim (_airportList, la misma del
    ///    autodetect), ident de 4 letras, entre 8 y 400 km
    ///    del helper (fuera helipuertos pegados y saltos
    ///    absurdos). Sin candidato: null y el llamante NO
    ///    manda plan (antes: mismo ICAO, que no prueba el
    ///    mecanismo de la empiria externa y puede dar
    ///    LOAD_FLIGHTPLAN_FAILED o vuelo circular).
    private (string Ident, double Lat, double Lon,
        double DistKm, string Fuente)?
        ResolveRetractDestination(
            string originIcao, double lat, double lon)
    {
        var origin = (originIcao ?? "").Trim()
            .ToUpperInvariant();
        var env = Environment.GetEnvironmentVariable(
            "TRAFFICBRAIN_LAB_C_DESTINATION")?.Trim()
            .ToUpperInvariant();
        if (!string.IsNullOrEmpty(env))
        {
            if (env.Length == 4 && env.All(char.IsLetter) &&
                env != origin)
            {
                var known = _airportList.FirstOrDefault(a =>
                    string.Equals(a.Item1.Trim(), env,
                        StringComparison.OrdinalIgnoreCase));
                // Correccion R3-01: override sin
                // coordenadas en la lista Facility =
                // brazo rechazado (null, mismo camino que
                // sin destino: el llamante pide cercanos y
                // no manda plan). Antes devolvia las
                // coordenadas del origen: DestinationID
                // distinto pero waypoint sobre la salida,
                // plan circular que no prueba el mecanismo.
                if (known.Item1 == null ||
                    !double.IsFinite(known.Item2) ||
                    !double.IsFinite(known.Item3))
                {
                    _logger.LogWarning(
                        "🧪 LAB-C TRAFFICBRAIN_LAB_C_" +
                        "DESTINATION={Env} sin coordenadas " +
                        "en la lista Facility de cercanos: " +
                        "brazo RECHAZADO, no se genera plan " +
                        "circular con coords del origen " +
                        "{Origin}.",
                        env, origin);
                    return null;
                }
                return (env, known.Item2, known.Item3,
                    GroundLogic.PlaceholderDistanceM(
                        lat, lon, known.Item2,
                        known.Item3) / 1000.0,
                    "configurable TRAFFICBRAIN_LAB_C_" +
                    "DESTINATION");
            }
            _logger.LogWarning(
                "🧪 LAB-C TRAFFICBRAIN_LAB_C_DESTINATION=" +
                "{Env} invalido (4 letras, != origen {Origin}); " +
                "se ignora y se busca en Facility.",
                env, origin);
        }
        var best = _airportList
            .Select(a => (Ident: a.Item1.Trim()
                              .ToUpperInvariant(),
                          a.Item2, a.Item3,
                          DistM: GroundLogic
                              .PlaceholderDistanceM(
                                  lat, lon, a.Item2, a.Item3)))
            .Where(a => a.Ident.Length == 4 &&
                        a.Ident.All(char.IsLetter) &&
                        a.Ident != origin &&
                        a.DistM >= 8000 && a.DistM <= 400000)
            .OrderBy(a => a.DistM)
            .FirstOrDefault();
        if (best.Ident == null) return null;
        return (best.Ident, best.Item2, best.Item3,
            best.DistM / 1000.0,
            "aeropuerto cercano de la lista Facility");
    }

    private static string WorldPosition(
        double lat, double lon)
    {
        // Formato .pln clasico: N41° 17' 49.00",E2° 4' 42.00",
        // +000000.00 (altitud 0: el plan es de salida AI, el
        // sim resuelve el aeropuerto por ICAOIdent).
        static string Dms(double v, char pos, char neg)
        {
            var hemi = v >= 0 ? pos : neg;
            var a = Math.Abs(v);
            var d = (int)a;
            var mFull = (a - d) * 60;
            var m = (int)mFull;
            var sec = (mFull - m) * 60;
            return FormattableString.Invariant(
                $"{hemi}{d}° {m}' {sec:F2}\"");
        }
        return Dms(lat, 'N', 'S') + "," +
               Dms(lon, 'E', 'W') + ",+000000.00";
    }

    /// Plan valido origen->destino (otro aeropuerto), con
    /// waypoints de aeropuerto y path UNICO por uso (antes
    /// un solo trafficbrain-jetway-retract.pln compartido y
    /// mismo-ICAO). Devuelve path Y contenido (F-02: el
    /// llamante loguea sin re-leer el archivo tras enviar,
    /// lectura que podia lanzar con el brazo ya marcado).
    private static (string Path, string Content)
        WriteRetractPlan(
        string departure, string destination,
        double depLat, double depLon,
        double dstLat, double dstLon, string tag)
    {
        var safeTag = new string(tag.Where(c =>
            char.IsLetterOrDigit(c) || c == '-').ToArray());
        var path = Path.Combine(Path.GetTempPath(),
            $"trafficbrain-jetway-retract-{safeTag}-" +
            $"{departure}-{destination}.pln");
        var content =
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\r\n" +
            "<SimBase.Document Type=\"AceXML\" version=\"1,0\">\r\n" +
            "<Descr>AceXML Document</Descr>\r\n" +
            "<FlightPlan.FlightPlan>\r\n" +
            "<Title>TrafficBrain jetway retract " +
            departure + " to " + destination + "</Title>\r\n" +
            "<FPType>IFR</FPType>\r\n" +
            "<CruisingAlt>3000</CruisingAlt>\r\n" +
            "<DepartureID>" + departure + "</DepartureID>\r\n" +
            "<DestinationID>" + destination +
            "</DestinationID>\r\n" +
            "<Descr>retract</Descr>\r\n" +
            "<DepartureName>" + departure +
            "</DepartureName>\r\n" +
            "<DestinationName>" + destination +
            "</DestinationName>\r\n" +
            "<ATCWaypoint id=\"" + departure + "\">\r\n" +
            "<ATCWaypointType>Airport</ATCWaypointType>\r\n" +
            "<WorldPosition>" +
            WorldPosition(depLat, depLon) +
            "</WorldPosition>\r\n" +
            "<ICAO><ICAOIdent>" + departure +
            "</ICAOIdent></ICAO>\r\n</ATCWaypoint>\r\n" +
            "<ATCWaypoint id=\"" + destination + "\">\r\n" +
            "<ATCWaypointType>Airport</ATCWaypointType>\r\n" +
            "<WorldPosition>" +
            WorldPosition(dstLat, dstLon) +
            "</WorldPosition>\r\n" +
            "<ICAO><ICAOIdent>" + destination +
            "</ICAOIdent></ICAO>\r\n</ATCWaypoint>\r\n" +
            "<AppVersion><AppVersionMajor>11</AppVersionMajor>" +
            "<AppVersionBuild>282174</AppVersionBuild>" +
            "</AppVersion>\r\n" +
            "</FlightPlan.FlightPlan>\r\n" +
            "</SimBase.Document>\r\n";
        File.WriteAllText(path, content);
        return (path, content);
    }

    /// Pump-thread tick (VisualFrame): spawn due dock helpers,
    /// verify parked position, time out honestly at 90 s.
    public void UpdateJetwayHelpers()
    {
        TryStartJetwayClaim();
        PollJetwayHelperPositions();
        // Test 209 LAB: aqui iba el retract escalonado a
        // todos los placeholders (toggle en 208). Retirado
        // a proposito: en el laboratorio nadie toca un
        // helper salvo los botones LAB-A/B/C, uno a uno.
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
            RemoveJetwayHelperObject(deadId,
                "claim: allocator no aparco en 5 s");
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
                RemoveJetwayHelperObject(dh.ObjectId,
                    "dock helper sin aparcar en 15 s");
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

    // ---- Test 209 LAB: experimento discriminante ----
    //
    // Tres brazos sobre TRES helpers concretos y distintos,
    // nunca en masa:
    //   LAB-A toggle     TOGGLE_JETWAY a un placeholder
    //                    (control: el 208 ya lo vio fallar en
    //                    masa; aqui aislado y con SendID).
    //   LAB-B borrar     AIRemoveObject de un placeholder,
    //                    por el UNICO camino de borrado
    //                    (RemoveJetwayHelperObjectOnPump).
    //   LAB-C flightplan AISetAircraftFlightPlan con plan
    //                    VALIDO al aeropuerto cercano (no
    //                    mismo-ICAO; correccion D-02), en
    //                    UNO, vigilado 15 min con abort por
    //                    borrado si se mueve >2 m.
    // Correccion D-09.1: candidatos SOLO en stands con
    // registro JETWAY de Facility (join Name/Suffix/Number
    // contra ParkingGate/ParkingSuffix/ParkingSpot, D-04);
    // un stand sin pasarela daria un falso negativo.
    // Los brazos se agrupan: B y C eligen el placeholder
    // libre mas cercano al de A, para que una sola foto de
    // Jon compare los tres stands. Numeracion POR BRAZO
    // (A#1/B#1/C#1, D-09.2). Cada accion loguea ObjectId,
    // stand Facility (numero, tipo, radio, airlineCount,
    // jetwayFacility), request y SendID.

    private double _jetwayLabAnchorLat, _jetwayLabAnchorLon;
    private bool _jetwayLabAnchorSet;

    // Ronda 6: llamante manual + post-brazo de JetwayData.
    // El combinado LAB+c solo tenia el auto-dump pre-claim
    // (una foto por aeropuerto/sesion): el paso «tras cada
    // brazo pedir otro dump» no era ejecutable. Ahora LAB
    // DUMP pide ademas un dump JetwayData completo al
    // momento (repetible: no pasa por el dump-once del
    // auto-dump) y cada brazo A/B/C confirmado programa
    // otro a +30 s, cuando la foto de Jon (10-30 s) ya
    // toca y la animacion de la pasarela ha tenido tiempo.
    // Solo lectura: no cambia dock/retract ni veredictos.
    // TRAFFICBRAIN_JETWAY_DATA_AUTODUMP=0 NO bloquea estos
    // (solo el pre-claim); =off si, y el ack lo dice.
    // Ronda 8: contador del purpose manual. Sin el,
    // baseline/post-brazo/2 min/15 min compartian el mismo
    // purpose y solo se distinguian por orden en el log.
    // Cada pulsacion consume numero aunque coalesca o se
    // rechace: el ack dice que # no salio.
    private int _jetwayLabManualDumpSeq;
    private readonly List<Timer> _jetwayLabDumpTimers =
        new();
    private readonly object _jetwayLabDumpTimerLock = new();

    /// Pide un dump JetwayData completo del aeropuerto LAB
    /// y loguea el ack honesto (encolado/coalescido/
    /// rechazado y por que; el veredicto es la respuesta
    /// 🧰 JetwayData DUMP, no este ack). Seguro desde el
    /// pump y desde el timer post-brazo: la cola/transporte
    /// de JetwayDataClient ya serializa (managed encola al
    /// pump, nativo tiene su hilo) y coalesce un segundo
    /// «all» identico en vuelo/cola.
    private void RequestLabJetwayDataDump(
        string purpose, string? icaoOverride = null)
    {
        var icao = icaoOverride ?? _jetwayPreparedIcao;
        if (string.IsNullOrWhiteSpace(icao))
        {
            _logger.LogWarning(
                "🧪 LAB JetwayData dump ({Purpose}) NO " +
                "pedido: sin aeropuerto LAB preparado " +
                "(claim aun no lanzado).", purpose);
            return;
        }
        try
        {
            var ack = RequestJetwayDataDump(icao, purpose);
            // Ronda 8 (P1-1/P1-2): solo el ack «encolado»
            // promete cabecera con este purpose. Coalescido
            // (manda otro purpose, nombrado en el ack) y
            // rechazado (off/sin conexion/cola llena/ICAO
            // invalido) van a warning: si Jon no lo ve, la
            // foto no existe y no debe buscarla.
            if (JetwayDataAckQueued(ack))
                _logger.LogInformation(
                    "🧪 LAB JetwayData dump {Icao} " +
                    "({Purpose}): {Ack}. La respuesta es " +
                    "la cabecera 🧰 JetwayData con ese " +
                    "purpose seguida de las lineas DUMP " +
                    "(ParkingIndex/Status/" +
                    "AttachedObjectId). Espera esa " +
                    "cabecera antes del siguiente brazo/" +
                    "dump o coalescera con este.",
                    icao, purpose, ack);
            else
                _logger.LogWarning(
                    "🧪 LAB JetwayData dump {Icao} " +
                    "({Purpose}) NO encolado: {Ack}. No " +
                    "busques cabecera con ese purpose: " +
                    "espera la que mande (si la hay) y " +
                    "repulsa LAB DUMP.",
                    icao, purpose, ack);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "🧪 LAB JetwayData dump ({Purpose}) fallo " +
                "al pedirlo; el brazo LAB no se invalida " +
                "por esto.", purpose);
        }
    }

    /// Programa el dump post-brazo a +30 s. Guarda de
    /// sesion: si Jon desconecta, cambia de aeropuerto o
    /// reconecta antes de que dispare, se salta y lo dice
    /// (una foto de otra sesion no verdictaria este
    /// brazo). El timer se retira/dispone al disparar.
    private void ScheduleLabJetwayDataDump(
        string arm, int seq, string icao)
    {
        var label = arm switch
        {
            "toggle" => "A",
            "delete" => "B",
            "flightplan" => "C",
            _ => arm
        };
        var purpose = $"LAB post-{label}#{seq} +30s";
        var generation = _connectionGeneration;
        Timer? timer = null;
        timer = new Timer(_ =>
        {
            lock (_jetwayLabDumpTimerLock)
                _jetwayLabDumpTimers.Remove(timer!);
            timer!.Dispose();
            if (!_connected ||
                generation != _connectionGeneration ||
                !string.Equals(_jetwayPreparedIcao, icao,
                    StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning(
                    "🧪 LAB JetwayData dump ({Purpose}) " +
                    "saltado: sesion/aeropuerto cambio " +
                    "antes de los 30 s. Pulsa LAB DUMP " +
                    "para pedirlo a mano.", purpose);
                return;
            }
            RequestLabJetwayDataDump(purpose, icao);
        }, null, TimeSpan.FromSeconds(30),
            Timeout.InfiniteTimeSpan);
        lock (_jetwayLabDumpTimerLock)
            _jetwayLabDumpTimers.Add(timer);
        _logger.LogInformation(
            "🧪 LAB JetwayData dump programado en 30 s " +
            "({Purpose}); LAB DUMP lo pide al momento si " +
            "no quieres esperar.", purpose);
    }

    /// Parking Facility mas cercano al helper + si ese
    /// stand tiene jetway segun Facility. Null si no hay
    /// posicion/Facility o el mas cercano queda fuera de
    /// la tolerancia de gate (25 m: el vecino esta a ~43).
    private (FacilityParking Parking, double DistM,
        bool HasJetway)? JetwayLabNearestStand(
            JetwayHelperState h)
    {
        if (!h.PositionKnown || _facilityParkings.Count == 0)
            return null;
        var best = _facilityParkings
            .Select(p => (P: p, D: GroundLogic
                .PlaceholderDistanceM(
                    h.Lat, h.Lon, p.Latitude, p.Longitude)))
            .OrderBy(x => x.D).First();
        if (best.D > GroundLogic.JetwayGateToleranceM)
            return null;
        return (best.P, best.D, _facilityJetwaySpots.Contains(
            (best.P.Name, best.P.Suffix, best.P.Number)));
    }

    private string JetwayLabStandDesc(
        JetwayHelperState h)
    {
        var near = JetwayLabNearestStand(h);
        if (near == null)
            return "stand=? (sin posicion, sin Facility o " +
                   "fuera de tolerancia de gate) " +
                   "jetwayFacility=DESCONOCIDO";
        var (p, d, hasJetway) = near.Value;
        return $"stand~numero={p.Number} " +
            $"tipo={p.Type} idx={p.Index} " +
            $"nombreRaw={p.Name} sufijoRaw={p.Suffix} " +
            $"radio={p.RadiusMeters:F1}m " +
            $"airlineCount={p.AirlineCount} " +
            $"jetwayFacility={(hasJetway ? "SI" : "NO")} " +
            $"a {d:F1}m del placeholder";
    }

    /// Correccion R2-02: probe por reflexion de la
    /// superficie Jetway del wrapper managed REAL (el del
    /// PC de Jon), dentro del parche LAB. Solo loguea
    /// metodos/eventos cuyo nombre contiene "Jetway" y si
    /// existe RequestJetwayData; NO llama a nada ni inventa
    /// firma (leccion 196). Compila igual con el stub, que
    /// no expone ninguno: ahi loguea NINGUNO y eso es del
    /// stub, no del wrapper de Jon.
    private void ProbeJetwayWrapperSurface()
    {
        try
        {
            var t = typeof(SimConnect);
            var methods = t.GetMethods()
                .Where(m => m.Name.Contains("Jetway",
                    StringComparison.OrdinalIgnoreCase))
                .OrderBy(m => m.Name).ToList();
            var events = t.GetEvents()
                .Where(e => e.Name.Contains("Jetway",
                    StringComparison.OrdinalIgnoreCase))
                .OrderBy(e => e.Name).ToList();
            _logger.LogInformation(
                "🧪 LAB PROBE wrapper {Type} ({Assembly}): " +
                "metodosJetway={Methods} eventosJetway=" +
                "{Events} RequestJetwayData={Has}",
                t.FullName, t.Assembly.GetName().Name,
                methods.Count, events.Count,
                methods.Any(m => m.Name ==
                    "RequestJetwayData") ? "SI" : "NO");
            foreach (var m in methods)
                _logger.LogInformation(
                    "🧪 LAB PROBE metodo {Return} {Name}" +
                    "({Params})", m.ReturnType.FullName,
                    m.Name, string.Join(", ",
                        m.GetParameters().Select(p =>
                            p.ParameterType.FullName + " " +
                            p.Name)));
            foreach (var e in events)
                _logger.LogInformation(
                    "🧪 LAB PROBE evento {Name} {Type}",
                    e.Name, e.EventHandlerType?.FullName);
            if (methods.Count == 0 && events.Count == 0)
                _logger.LogInformation(
                    "🧪 LAB PROBE sin metodos/eventos Jetway " +
                    "en este wrapper (en el stub local es lo " +
                    "esperado; en el PC de Jon significaria " +
                    "que el managed no expone RequestJetway" +
                    "Data y toca decidir P/Invoke o foto)");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "🧪 LAB PROBE wrapper Jetway fallo");
        }
    }

    /// Botones LAB de la UI. Todo el trabajo va encolado al
    /// hilo pump de SimConnect (ahi viven los helpers y el
    /// SendID es correlacionable); la UI solo recibe el ack.
    public string JetwayLabExperiment(string arm)
    {
        var queued = Enqueue(sc =>
        {
            try { JetwayLabExperimentOnPump(sc, arm); }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "🧪 LAB {Arm} fallo", arm);
            }
        });
        // Correccion D-09.6: Enqueue solo devuelve false
        // por cola llena; sin conexion encola y el comando
        // se descarta por generacion. El ack no promete
        // ejecucion: la prueba es la linea LAB en el log.
        return queued
            ? arm + " encolado al pump (verifica la linea " +
              "🧪 LAB en el log; sin conexion se descarta)"
            : arm + " NO encolado (cola llena)";
    }

    private void JetwayLabExperimentOnPump(
        SimConnect sc, string arm)
    {
        if (arm == "dump")
        {
            // R2-02: el probe va en el DUMP para que la
            // sesion LAB lo devuelva seguro en el log.
            ProbeJetwayWrapperSurface();
            var helpers = _jetwayHelpers.Values
                .OrderBy(h => h.ObjectId).ToList();
            var conJetway = helpers.Count(h =>
                JetwayLabNearestStand(h)?.HasJetway == true);
            _logger.LogInformation(
                "🧪 LAB DUMP paquete version={Version} " +
                "sha256={Hash} (huella de sesion en disco, " +
                "no prueba de carga) ruta={Root} aeropuerto=" +
                "{Icao} helpers={Total} conPosicion={Known} " +
                "enStandConJetwayFacility={ConJetway} " +
                "spotsJetwayFacility={Spots} " +
                "docked={Docked} tocadosLAB={Touched}",
                GroundLogic.JetwayHelperPackageVersion,
                _jetwayPackageHash,
                _jetwayPackageRoot ?? "(ninguna)",
                _jetwayPreparedIcao, helpers.Count,
                helpers.Count(h => h.PositionKnown),
                conJetway, _facilityJetwaySpots.Count,
                helpers.Count(h => h.Docked),
                helpers.Count(h => h.LabArm.Length > 0));
            foreach (var h in helpers)
                _logger.LogInformation(
                    "🧪 LAB DUMP ObjectId={ObjectId} tipo=" +
                    "{Type} {Stand} lat={Lat:F6} lon={Lon:F6} " +
                    "docked={Docked} brazo={Arm} " +
                    "retracted={Retracted}",
                    h.ObjectId, h.Type,
                    JetwayLabStandDesc(h), h.Lat, h.Lon,
                    h.Docked,
                    h.LabArm.Length > 0
                        ? $"{h.LabArm}#{h.LabSeq}" : "-",
                    h.Retracted);
            // Correccion R2-01: todos los parkings, no solo
            // GATE_*: un codigo en un RAMP_* tambien cuenta
            // y el NINGUNO debe decir sobre que conjunto es.
            var gatesWithCodes = _facilityParkings
                .Where(p => p.AirlineCount > 0)
                .Select(p => $"tipo{p.Type}/" +
                    $"nombre{p.Name}/num{p.Number}" +
                    $"(x{p.AirlineCount})")
                .ToList();
            _logger.LogInformation(
                "🧪 LAB DUMP parkings (todos los tipos) con " +
                "airlineCount>0: {List}",
                gatesWithCodes.Count > 0
                    ? string.Join(" ", gatesWithCodes)
                    : "NINGUNO en ningun parking (todos 0: la " +
                      "hipotesis de codigos no explica el " +
                      "260 aqui)");
            // Ronda 6: LAB DUMP tambien es el llamante
            // manual de JetwayData (repetible tras cada
            // brazo; el auto-dump pre-claim era una sola
            // foto por sesion).
            RequestLabJetwayDataDump(
                $"LAB DUMP manual " +
                $"#{Interlocked.Increment(ref _jetwayLabManualDumpSeq)}");
            return;
        }

        if (arm is not ("toggle" or "delete" or "flightplan"))
        {
            _logger.LogWarning(
                "🧪 LAB brazo desconocido: {Arm}", arm);
            return;
        }

        // Fase2 F-03: ningun brazo con claim/layout/dock en
        // curso. LAB-B durante el claim liberaba un gate que
        // el allocator re-aparcaba (pasarela re-extendida =
        // falso negativo); con el layout a medias el stand
        // descrito puede ser otro; con dock pendiente,
        // DecideDock/ClearShared pueden tocar vecinos LAB.
        // Se rechaza sin consumir numeracion ni ancla, igual
        // que LAB-C sin destino.
        if (_jetwayPreparing || _jetwayClaimPending ||
            _facilityRequestInFlight ||
            _pendingDocks.Count > 0)
        {
            _logger.LogWarning(
                "🧪 LAB {Arm} NO ejecutado: claim/layout/" +
                "dock en curso (preparing={Preparing} " +
                "claimPending={ClaimPending} " +
                "facilityEnVuelo={Facility} " +
                "docksPendientes={Docks}). Espera a " +
                "🧪 LAB claim terminado, sin trafico " +
                "aparcando, y repulsa; no se consume " +
                "numeracion.", arm, _jetwayPreparing,
                _jetwayClaimPending, _facilityRequestInFlight,
                _pendingDocks.Count);
            return;
        }

        // Correccion D-09.1: solo stands CON jetway Facility.
        var libres = _jetwayHelpers.Values
            .Where(h => h.Icao == _jetwayPreparedIcao &&
                !h.Docked && h.DockKey.Length == 0 &&
                h.PositionKnown && !h.Retracted &&
                h.LabArm.Length == 0)
            .ToList();
        var candidates = libres
            .Where(h => JetwayLabNearestStand(h)
                            ?.HasJetway == true)
            .ToList();
        if (candidates.Count == 0)
        {
            _logger.LogWarning(
                "🧪 LAB {Arm}: SIN candidato en stand con " +
                "jetway Facility (helpers={Total}, libres=" +
                "{Libres}, spotsJetwayFacility={Spots}). " +
                "Espera a que termine el claim (🧪 LAB " +
                "claim terminado), pulsa LAB DUMP y mira " +
                "jetwayFacility por helper; sin spots " +
                "Facility ningun brazo se ejecuta (seria " +
                "falso negativo).", arm,
                _jetwayHelpers.Count, libres.Count,
                _facilityJetwaySpots.Count);
            return;
        }
        // Agrupa los brazos junto al primero para una sola
        // foto comparativa; el primero, el de menor ObjectId.
        var h2 = _jetwayLabAnchorSet
            ? candidates.OrderBy(h => GroundLogic
                .PlaceholderDistanceM(h.Lat, h.Lon,
                    _jetwayLabAnchorLat,
                    _jetwayLabAnchorLon)).First()
            : candidates.OrderBy(h => h.ObjectId).First();

        // Correccion D-02: LAB-C resuelve destino ANTES de
        // tocar/marcar el helper; sin destino no hay brazo
        // ni se consume numeracion.
        (string Ident, double Lat, double Lon, double DistKm,
            string Fuente)? labDest = null;
        if (arm == "flightplan")
        {
            labDest = ResolveRetractDestination(
                h2.Icao, h2.Lat, h2.Lon);
            if (labDest == null)
            {
                _logger.LogWarning(
                    "🧪 LAB-C NO ejecutado: sin aeropuerto " +
                    "destino resoluble desde {Icao} (lista " +
                    "Facility de cercanos vacia/sin candidato " +
                    "8-400 km, o override " +
                    "TRAFFICBRAIN_LAB_C_DESTINATION sin " +
                    "coordenadas en esa lista). Pido " +
                    "la lista de cercanos al sim: espera unos " +
                    "segundos y pulsa LAB-C otra vez. NO se " +
                    "manda el plan mismo-ICAO de antes.",
                    h2.Icao);
                RequestNearbyAirports();
                return;
            }
        }

        // Fase2 F-02: seq/ancla/marca se CONFIRMAN solo
        // tras el envio de cada brazo (CommitLabArm). Antes
        // se marcaba antes de enviar: un fallo dejaba el
        // brazo consumido en el DUMP, en LAB-B el placeholder
        // olvidado pero vivo en el sim (falso negativo) y en
        // LAB-C una vigilancia que podia cerrar COMPLETA sin
        // que ningun plan llegara al sim. Todo corre en el
        // pump: nada se intercala entre envio y marca.
        // Correccion D-09.2: numeracion por brazo.
        var seq = _jetwayLabSeqByArm.TryGetValue(arm,
                      out var prev) ? prev + 1 : 1;
        var stand = JetwayLabStandDesc(h2);
        void CommitLabArm()
        {
            if (!_jetwayLabAnchorSet)
            {
                _jetwayLabAnchorSet = true;
                _jetwayLabAnchorLat = h2.Lat;
                _jetwayLabAnchorLon = h2.Lon;
            }
            _jetwayLabSeqByArm[arm] = seq;
            h2.LabArm = arm;
            h2.LabSeq = seq;
            h2.LabArmUtc = DateTime.UtcNow;
        }
        switch (arm)
        {
            case "toggle":
                RegisterGroundVehicleDefinitions(sc);
                sc.TransmitClientEvent(h2.ObjectId,
                    GvEvent.ToggleJetway, 1,
                    TruckGroup.Highest,
                    SIMCONNECT_EVENT_FLAG
                        .GROUPID_IS_PRIORITY);
                CommitLabArm();
                var toggleSend = LastSentPacketId(sc);
                _logger.LogInformation(
                    "🧪 LAB-A#{Seq} TOGGLE ObjectId={ObjectId} " +
                    "{Stand} lat={Lat:F6} lon={Lon:F6} " +
                    "SendID={SendID} utc={Utc:HH:mm:ss}. " +
                    "Foto a ese stand en 10-30 s: ¿pasarela " +
                    "en casa o sigue extendida?",
                    seq, h2.ObjectId, stand, h2.Lat, h2.Lon,
                    toggleSend?.ToString() ?? "?",
                    DateTime.UtcNow);
                if (toggleSend.HasValue)
                    RegisterLabSendId(toggleSend.Value,
                        $"LAB-A#{seq} toggle " +
                        $"ObjectId={h2.ObjectId}",
                        h2.ObjectId, arm, seq);
                break;
            case "delete":
                // Correccion D-09.5: unico camino de borrado.
                // F-02: se olvida el helper solo tras salir
                // el AIRemoveObject; si lanza, sigue en el
                // diccionario y el brazo no se consume.
                var (delRequest, delSend) =
                    RemoveJetwayHelperObjectOnPump(sc,
                        h2.ObjectId,
                        $"LAB-B#{seq} delete");
                CommitLabArm();
                _jetwayHelpers.Remove(h2.ObjectId);
                _logger.LogInformation(
                    "🧪 LAB-B#{Seq} BORRAR ObjectId={ObjectId} " +
                    "{Stand} lat={Lat:F6} lon={Lon:F6} " +
                    "request={Request} SendID={SendID} " +
                    "utc={Utc:HH:mm:ss}. Foto a ese stand en " +
                    "10-30 s y a los 60 s: ¿pasarela en casa " +
                    "al desaparecer el placeholder?",
                    seq, h2.ObjectId, stand, h2.Lat, h2.Lon,
                    delRequest,
                    delSend?.ToString() ?? "?",
                    DateTime.UtcNow);
                break;
            case "flightplan":
                var dest = labDest!.Value;
                // F-02: escribir el .pln y enviar el plan
                // ANTES de armar marca/vigilancia; si algo
                // lanza, no hay brazo ni COMPLETA posible.
                var (pln, plnContent) = WriteRetractPlan(
                    h2.Icao, dest.Ident, h2.Lat, h2.Lon,
                    dest.Lat, dest.Lon,
                    $"lab-c-{seq}-{h2.ObjectId}");
                var fpRequest = _nextJetwayRequest++;
                sc.AISetAircraftFlightPlan(h2.ObjectId, pln,
                    (DataRequest)fpRequest);
                CommitLabArm();
                h2.Retracted = true;
                h2.LabBaseLat = h2.Lat;
                h2.LabBaseLon = h2.Lon;
                h2.LabMaxDisplacementM = 0;
                h2.LabWatchClosed = false;
                h2.LabWatchInvalidated = false;
                h2.LabAborted = false;
                h2.LabLastHeartbeatUtc = DateTime.UtcNow;
                // R3-02: solo cuentan posiciones recibidas
                // DESPUES de mandar el plan.
                h2.LabLastPositionUtc = DateTime.MinValue;
                var fpSend = LastSentPacketId(sc);
                _logger.LogInformation(
                    "🧪 LAB-C#{Seq} FLIGHTPLAN VALIDO " +
                    "{Dep}->{Dst} ({Fuente}, {DistKm:F0} km) " +
                    "ObjectId={ObjectId} {Stand} " +
                    "lat={Lat:F6} lon={Lon:F6} plan={Plan} " +
                    "request={Request} SendID={SendID} " +
                    "utc={Utc:HH:mm:ss}. Vigilado 15 min " +
                    "(heartbeat cada 60 s, abort por borrado " +
                    "si se mueve >2 m: 🧪 LAB-C SE MUEVE). " +
                    "Foto al stand en 10-30 s, a los 2 min " +
                    "y a los 15 min.",
                    seq, h2.Icao, dest.Ident, dest.Fuente,
                    dest.DistKm, h2.ObjectId, stand,
                    h2.Lat, h2.Lon, pln, fpRequest,
                    fpSend?.ToString() ?? "?",
                    DateTime.UtcNow);
                // Contenido exacto del plan, para que el log
                // baste sin adjuntar el .pln (jefe D9).
                _logger.LogInformation(
                    "🧪 LAB-C#{Seq} contenido plan {Plan}: " +
                    "{Content}", seq, pln,
                    plnContent.Replace("\r\n", " "));
                if (fpSend.HasValue)
                    RegisterLabSendId(fpSend.Value,
                        $"LAB-C#{seq} flightplan " +
                        $"{h2.Icao}->{dest.Ident} " +
                        $"ObjectId={h2.ObjectId}",
                        h2.ObjectId, arm, seq);
                PollJetwayHelperPosition(h2);
                break;
        }
        // Ronda 6: solo se llega aqui con el brazo ya
        // enviado y confirmado (CommitLabArm); los
        // rechazos F-03/sin candidato/C sin destino
        // retornan antes y no programan dump.
        ScheduleLabJetwayDataDump(arm, seq, h2.Icao);
    }
}
