using Microsoft.Extensions.Logging;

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
    }

    private readonly Dictionary<uint, JetwayHelperState>
        _jetwayHelpers = new();
    private readonly Dictionary<uint, JetwayHelperState>
        _jetwayRequests = new();
    private uint _nextJetwayRequest = 2400;
    private string _jetwayPreparedIcao = "";
    private bool _jetwayPreparing;
    private DateTime _jetwayLastSpawnUtc = DateTime.MinValue;
    private int _jetwaySpawnCount;
    private string? _jetwayPackageRoot;

    private sealed class PendingDock
    {
        public required string Key;
        public required string Icao;
        public required string Type;
        public double StandLat, StandLon;
        public required Action<bool, string> Done;
        public DateTime StartedUtc = DateTime.UtcNow;
        public DateTime SpawnAtUtc;
        public bool Spawned;
        public uint HelperObjectId;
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
                        if (!File.Exists(dst) ||
                            File.ReadAllText(dst) !=
                            File.ReadAllText(src))
                            File.Copy(src, dst, overwrite: true);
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
            var msg = $"paquete helper 0.3.0 en {pkg} " +
                $"({typeList.Count} tipos)" +
                (isNew
                    ? "; si es nuevo, reinicia MSFS para que " +
                      "cargue los títulos"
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
    /// create fails or 40 placeholders exist. Call once per
    /// airport after layout load; no-op without the package.
    public void PrepareJetwayPlaceholders(
        string icao, string type = "A20N")
    {
        if (!JetwayHelperPackagePresent ||
            string.IsNullOrWhiteSpace(icao) ||
            _jetwayPreparedIcao == icao)
            return;
        _jetwayPreparedIcao = icao;
        _jetwayPreparing = true;
        _jetwaySpawnCount = 0;
        _logger.LogInformation(
            "🧰 Jetway helper: reclamando gates en {Icao} " +
            "con placeholders invisibles", icao);
        SpawnJetwayHelper(icao, type, dockKey: "");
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
        _jetwayPreparing = false;
        _logger.LogWarning(
            "🧰 Jetway helper: fin de placeholders en {Icao} " +
            "({Count} reclamados)", state.Icao,
            _jetwayHelpers.Count);
    }

    /// Called from OnRecvAssignedObjectId for helper requests.
    private bool TryJetwayHelperAssigned(
        uint requestId, uint objectId)
    {
        if (!_jetwayRequests.Remove(requestId, out var state))
            return false;
        state.ObjectId = objectId;
        _jetwayHelpers[objectId] = state;
        if (state.DockKey.Length > 0 &&
            _pendingDocks.TryGetValue(state.DockKey,
                out var dock))
            dock.HelperObjectId = objectId;
        else if (_jetwayPreparing &&
                 ++_jetwaySpawnCount < 40)
            SpawnJetwayHelper(state.Icao, state.Type, "");
        else
        {
            _jetwayPreparing = false;
            if (state.DockKey.Length == 0)
                _logger.LogInformation(
                    "🧰 Jetway helper: {Count} gates reclamados " +
                    "en {Icao} con placeholders invisibles",
                    _jetwayHelpers.Count, state.Icao);
        }
        return true;
    }

    /// Traffic snapshot positions for helper objects.
    internal void NoteJetwayHelperPosition(
        uint objectId, string title, double lat, double lon)
    {
        if (_jetwayHelpers.TryGetValue(objectId, out var h))
        {
            h.Lat = lat; h.Lon = lon; h.PositionKnown = true;
        }
    }

    /// Dock the bridge to the aircraft parked at the stand:
    /// remove that gate's placeholder, wait 3 s, create the
    /// helper of the aircraft's type on the freed gate.
    /// Done(true) only when the helper exists parked within
    /// 60 m of the stand; Done(false, reason) otherwise.
    public void DockJetwayHelper(string key, string icao,
        string type, double standLat, double standLon,
        Action<bool, string> done)
    {
        if (!JetwayHelperPackagePresent)
        {
            done(false, "paquete helper no instalado");
            return;
        }
        var placeholders = _jetwayHelpers.Values
            .Where(h => h.PositionKnown && !h.Docked)
            .ToList();
        var idx = GroundLogic.NearestPlaceholderIndex(
            placeholders.Select(h => (h.Lat, h.Lon)).ToList(),
            standLat, standLon, 60);
        var dock = new PendingDock
        {
            Key = key, Icao = icao, Type = type,
            StandLat = standLat, StandLon = standLon,
            Done = done,
            SpawnAtUtc = DateTime.UtcNow.AddSeconds(3)
        };
        if (idx >= 0)
        {
            var ph = placeholders[idx];
            var dist = GroundLogic.PlaceholderDistanceM(
                ph.Lat, ph.Lon, standLat, standLon);
            if (GroundLogic.AdoptPlaceholderAsDocked(
                    ph.Type, type, dist))
            {
                ph.Docked = true;
                ph.DockKey = key;
                _logger.LogInformation(
                    "🧰 Jetway helper acoplado {Key}: placeholder " +
                    "{Type} ya bajo el avión ({Dist:F1} m del " +
                    "stand), adoptado sin re-spawn",
                    key, type, dist);
                done(true, "placeholder adoptado bajo el avión");
                return;
            }
            _pendingDocks[key] = dock;
            _jetwayHelpers.Remove(ph.ObjectId);
            Enqueue(sc => sc.AIRemoveObject(ph.ObjectId,
                (DataRequest)2499));
            _logger.LogInformation(
                "🧰 Jetway helper: placeholder fuera del gate " +
                "de {Key}, helper {Type} en 3 s", key, type);
        }
        else
        {
            // No placeholder held this gate: still try, the
            // sim may park the helper on it if it is the free
            // jetway gate; position check decides honestly.
            _pendingDocks[key] = dock;
            dock.SpawnAtUtc = DateTime.UtcNow;
            _logger.LogWarning(
                "🧰 Jetway helper: sin placeholder en el gate " +
                "de {Key}; intento directo", key);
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
        if (_pendingDocks.Count == 0) return;
        foreach (var dock in _pendingDocks.Values.ToList())
        {
            if (!dock.Spawned &&
                DateTime.UtcNow >= dock.SpawnAtUtc)
            {
                dock.Spawned = true;
                SpawnJetwayHelper(dock.Icao, dock.Type,
                    dock.Key);
                continue;
            }
            if (dock.HelperObjectId != 0 &&
                _jetwayHelpers.TryGetValue(
                    dock.HelperObjectId, out var h) &&
                h.PositionKnown)
            {
                var idx = GroundLogic.NearestPlaceholderIndex(
                    new[] { (h.Lat, h.Lon) },
                    dock.StandLat, dock.StandLon, 60);
                if (idx == 0)
                {
                    h.Docked = true;
                    _pendingDocks.Remove(dock.Key);
                    _logger.LogInformation(
                        "🧰 Jetway helper acoplado {Key} " +
                        "({Type} en el gate)", dock.Key,
                        dock.Type);
                    dock.Done(true, "helper en el gate");
                    continue;
                }
            }
            if ((DateTime.UtcNow - dock.StartedUtc)
                    .TotalSeconds > 90)
            {
                _pendingDocks.Remove(dock.Key);
                dock.Done(false,
                    "helper no aparcó en este gate en 90 s");
            }
        }
    }
}
