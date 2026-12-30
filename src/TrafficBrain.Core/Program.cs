using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Serilog;
using TrafficBrain.AirportData;
using TrafficBrain.SimInterface;

namespace TrafficBrain.Core;

/// <summary>
/// TrafficBrain H4 phase testing.
///
/// Fixes versus the previous version:
///  - TAXI no longer invents a straight-line "fake path". It routes with A*
///    over the repaired taxi graph from a parking node (P) to a hold-short
///    node (HSND), draws the route on the minimap before spawning, and only
///    accepts a parking/hold-short pair that actually has a route.
///  - TAKEOFF / LANDING called StartTaxiOut(), which silently did nothing
///    without a taxi path: the aircraft stayed Parked and the map marker
///    never moved. They now call StartTakeoff() / StartFinalApproach(), and
///    landing spawns airborne on a 5 km final instead of on the ground.
///  - Runway spawn points were wrong (41.2881, 2.0729 is not a threshold of
///    anything at LEBL, and the true runway heading is about 65.5 degrees,
///    not 70). Runway ends now come from MSFS Facility Data.
///  - The minimap now uses a world-metres layer with a scale/translate
///    transform. Follow mode only updates the transform, instead of
///    rebuilding thousands of Line shapes, and the projection is no longer
///    anisotropic. One 33 ms timer drives every phase; phase starts are
///    scheduled on the UI thread instead of Task.Delay thread-pool threads.
/// </summary>
public partial class ProgramH4
{
    private enum Phase { None, Taxi, Takeoff, Landing, Pattern }

    // Stage + test counter shown in the window title. TestNumber goes
    // up by one on every delivered change, so Jon can report exactly
    // which build he compiled and tested.
    private const string Stage = "H4";
    // Test 209 LAB: laboratorio jetway (instrumentacion +
    // experimento borrado/toggle/flight-plan en 3 helpers
    // concretos). NO despliega retract a todos los gates:
    // el 209 original (flight plan a 45 placeholders) queda
    // en suspenso hasta ver el resultado del laboratorio.
    private const int TestNumber = 209;

    private static SimConnectClient? _simConnect;
    // Test 173: last read-only GSX snapshot of the USER aircraft
    // (L:FSDT_GSX_*). UI readout only; never a proxy for the AI
    // fleet's own visible turnaround.
    private static GsxServiceSnapshot? _gsxSnapshot;
    private static GroundHandlingManager? _groundHandling;
    // Test 185 ATC: pure engine + local voice. Enabled by
    // default for Jon's small-airport-first test; toggle in the
    // panel returns instantly to plane-awareness-only behaviour.
    private static readonly AtcEngine _atc = new();
    private static readonly AtcVoice _atcVoice = new();
    private static bool _atcEnabled = true;
    private static bool _atcVoiceEnabled = true;
    private static readonly Dictionary<AircraftManager, DateTime>
        _staticTurnaroundReadyUtc = new();
    private static readonly List<string> _atcRadioLog = new();
    private static bool _atcLearningLoaded;
    private static DateTime _atcLearningSavedUtc = DateTime.MinValue;
    // Flight card (Test 149): shown on map click / traffic pick.
    internal static bool _flightCardVisible;
    private static readonly List<AircraftManager> _fleet = new();
    private static Microsoft.Extensions.Logging.ILoggerFactory?
        _loggerFactory;
    private static ListBox? _fleetListBox;
    private static readonly AircraftCodeEngine _codeEngine = new();
    private static int _selectedAircraft;
    private static int _nextRequestOffset;
    private static (double Lat, double Lon)? _userPosition;
    private static AircraftManager? _aircraftManager =>
        _fleet.Count == 0 ? null :
        _fleet[Math.Clamp(_selectedAircraft, 0, _fleet.Count - 1)];
    private static string _airportIdent = "";
    private static string _airportName = "";
    private static List<Parking>? _parkings;
    private static List<SimConnectClient.FacilityProcedure> _procedures = new();
    private static Dictionary<string, TaxiNode>? _taxiNodes;
    private static List<TaxiEdge>? _taxiEdges;
    // Test 160: TAXI_PATH 6 VEHICLE (airside service roads, the
    // primary vehicle network) + 7 ROAD (landside roads, fallback
    // only, filtered to the airport perimeter in VehicleNav).
    // Never mixed with the aircraft taxi graph.
    private static List<TaxiEdge>? _vehicleEdges;
    private static PreparedTaxiGraph? _taxiGraph;
    private static PreparedTaxiGraph? _runwayGraph;
    private static readonly HashSet<int> _occupiedParkingIds = new();
    // Who holds each occupied stand and where it is, so the stand
    // is freed when its aircraft actually leaves it (or is
    // deleted/despawned). Without this every spawn and every
    // arrival leaked a stand forever: in a chaos test the
    // compatible gates ran out and spawning fell back to any
    // parking node, occupied or cargo/GA included.
    private static readonly Dictionary<int,
        (AircraftManager Owner, double Lat, double Lon, bool AtStand,
         bool SeenSpawned)>
        _standReservations = new();

    private static Phase _phase = Phase.None;
    private static volatile bool _phaseRunning;
    private static volatile bool _paused;
    private static bool _definitionsRegistered;
    // One pending start per spawned aircraft: a single slot meant
    // spawning a second aircraft before the first one's start fired
    // silently cancelled the first (it sat parked / frozen forever).
    private static readonly List<(DateTime At, Action Start,
        AircraftManager? Manager)> _pendingStarts = new();
    private static DateTime? _completionAt;
    // Sim environment, synced every second from MSFS.
    private static bool _simEnvReceived;
    private static double _simWindDirectionDeg;
    private static double _simWindVelocityKt;
    private static double _simTemperatureC;
    private static double _simLocalTimeSeconds;
    private static double _simQnhHpa;
    private static double _simVisibilityMeters;
    private static int _simPrecipState;
    private static double _simPrecipRate;
    private static double _simWindGustKt;
    private static double _simWindEmaKt;
    private static double _simZuluTimeSeconds;
    private static (int D,int M,int Y) _simZuluDate;
    private static (int D,int M,int Y) _simLocalDate;
    private static double _simMagVarDeg;
    internal static bool SimEnvReceived => _simEnvReceived;
    internal static double SimWindFromMagneticDeg =>
        ((_simWindDirectionDeg - _simMagVarDeg) % 360 + 360) % 360;
    internal static double SimWindKt => _simWindVelocityKt;
    internal static double SimWindGustKt => _simWindGustKt;
    internal static string SimDateTimeText()
    {
        if (!_simEnvReceived) return "";
        static string T(double sec) =>
            $"{(int)(sec/3600)%24:00}:{(int)(sec%3600/60):00}";
        return $"{_simLocalDate.D:00}/{_simLocalDate.M:00}/" +
               $"{_simLocalDate.Y} {T(_simLocalTimeSeconds)} local · " +
               $"{_simZuluDate.D:00}/{_simZuluDate.M:00}/" +
               $"{_simZuluDate.Y} {T(_simZuluTimeSeconds)}Z";
    }
    private static bool _forceFollowMe;
    private static string _simEnvLogKey = "";
    internal static string PrecipText(int state) =>
        state == 8 ? "nieve" : state == 4 ? "lluvia" : "sin precip.";
    internal static string SimEnvText() => !_simEnvReceived ? "" :
        $"{SimDateTimeText()} · viento {SimWindFromMagneticDeg:000}°/" +
        $"{_simWindVelocityKt:F0} kt" +
        (_simWindGustKt > _simWindVelocityKt + 2
            ? $" G{_simWindGustKt:F0}" : "") +
        $" · {_simTemperatureC:F1} °C · QNH {_simQnhHpa:F0} hPa · " +
        $"Vis {(_simVisibilityMeters >= 9999 ? "10+" : (_simVisibilityMeters / 1000.0).ToString("F1"))} km · {PrecipText(_simPrecipState)}";
    // ONE runway configuration per airport (Test 131): every moving
    // spawn uses this end, never the nearest or the dropdown.
    private static (string Name,double Lat,double Lon,double Heading,double Length,double ThrElevFt,double FarElevFt)? _activeRunway;
    private static string _activeRunwayAirport = "";
    private static string _runwayCandidate = "";
    private static (string Name,double Lat,double Lon,double Heading,double Length,double ThrElevFt,double FarElevFt)? _arrivalRunway;
    private static (string Name,double Lat,double Lon,double Heading,double Length,double ThrElevFt,double FarElevFt)? _departureRunway;
    private static readonly HashSet<string> _dependentRunways = new(StringComparer.OrdinalIgnoreCase);
    private static string _runwayConfigKey = "";
    private static DateTime _runwayConfigPendingLogAt;
    private static DateTime _runwayCandidateSince;
    // Test 189 explicit configuration transition states.
    private static AtcRunwayConfigState _runwayConfigState =
        AtcRunwayConfigState.Active;
    private static string _proposedArrivalRunway = "";
    private static string _proposedDepartureRunway = "";
    private static DateTime _runwayEvalAt;

    // Map state: world coordinates are metres east/north of the airport
    // reference point, with Y negated so north is up on the canvas.
    private static Canvas? _mapCanvas;
    private static ComboBox? _runwayCombo;
    private static Canvas? _worldLayer;
    private static System.Windows.Shapes.Path? _aircraftMarker;
    private static System.Windows.Shapes.Path? _userMarker;
    private static double _userHeadingDeg;
    private static readonly Dictionary<object, TextBlock> _iconLabels = new();
    private static List<(string Ident, double Lat, double Lon)>? _nearbyAirports;
    private static readonly Dictionary<AircraftManager, System.Windows.Shapes.Path> _fleetMarkers = new();
    private static readonly Dictionary<uint, (SimConnectClient.SimTrafficInfo Info, DateTime Seen)> _simTraffic = new();
    private static readonly Dictionary<uint, System.Windows.Shapes.Path> _trafficMarkers = new();
    private static Polyline? _routeLine;
    private static Polyline? _routeCasing;
    private static Polyline? _lineupLine;
    private static Polyline? _lineupCasing;
    private static readonly List<TextBlock> _runwayLabels = new();

    // GSX-style dark palette. Route/marker colours are Jon's and do
    // not change: orange taxi, thin yellow line-up, grey arrival,
    // red ours, green selected, yellow other sim traffic.
    private static readonly SolidColorBrush UiBg =
        new(Color.FromRgb(24, 26, 31));
    private static readonly SolidColorBrush UiPanel =
        new(Color.FromRgb(32, 35, 42));
    private static readonly SolidColorBrush UiCard =
        new(Color.FromRgb(40, 44, 54));
    private static readonly SolidColorBrush UiBorder =
        new(Color.FromRgb(62, 68, 82));
    private static readonly SolidColorBrush UiText =
        new(Color.FromRgb(232, 235, 240));
    private static readonly SolidColorBrush UiMuted =
        new(Color.FromRgb(158, 166, 180));
    private static readonly SolidColorBrush UiAccent =
        new(Color.FromRgb(64, 170, 255));
    private static readonly SolidColorBrush RouteCasingBrush =
        new(Color.FromArgb(170, 12, 12, 14));
    private static Polyline? _flightPlanLine;
    private static Polyline? _arrivalLine;
    private static string _sessionLogPath = "";
    private static List<TaxiNode>? _lastArrivalPath;
    private static readonly List<Line> _mapLines = new();
    private static readonly List<Line> _runwayCentrelines = new();
    private static readonly List<Ellipse> _parkingMarkers = new();
    private static double _originLat;
    private static double _originLon;
    private static double _centerX;          // world metres
    private static double _centerY;
    private static double _pixelsPerMeter = 0.05;

    // Test 198: map labels live in world units (metres) under a
    // ScaleTransform, so a constant on-screen size is
    // screenPx / pixelsPerMeter. At world zoom (0.000025) that
    // exceeded WPF's FontRenderingEmSize maximum (35791) and
    // crashed layout. Clamp well below the limit; labels that
    // would need more are LOD-hidden or simply smaller.
    internal static double MapFontSize(double screenPx) =>
        Math.Clamp(screenPx / Math.Max(_pixelsPerMeter, 1e-9),
            0.1, 30000.0);
    private static bool _followAircraft = true;
    // Jon's aircraft: followed by default; manual pan turns it off,
    // double-click on the map turns it back on.
    private static bool _followUser = true;
    private static string _userStandText = "tu avión: sin posición";
    private static (double Lat, double Lon, DateTime At)? _prevUserPos;
    private static bool _mapBuilt;
    private static Canvas? _tileLayer;
    private static readonly HashSet<string> _loadedTiles = new();
    private static int _tileZoom = -1;
    // Last drawn route/plan, kept so rebuilding the map (when the
    // Facility layout arrives) does not erase the orange route the
    // user is looking at.
    private static List<TaxiNode>? _lastRoutePath;
    private static List<TaxiNode>? _lastLineUpPath;
    private static readonly Dictionary<string, double> _runwayWidthM = new();
    private static FlightPlan? _lastFlightPlan;
    private static DateTime _lastToolTipUpdate = DateTime.MinValue;

    // Runway ends from MSFS Facility Data.
    private static readonly List<(string Name, double Lat, double Lon, double Heading, double Length, double ThrElevFt, double FarElevFt)> _runwayEnds = new();
    private static double _groundAltitudeFt = 14.0;
    private static double _userLat, _userLon;

    [STAThread]
    public static void Main(string[] args)
    {
        try
        {
            var configuration = new ConfigurationBuilder()
                .SetBasePath(AppDomain.CurrentDomain.BaseDirectory)
                .AddJsonFile("appsettings.json", optional: false)
                .Build();

            // Always next to the executable, wherever it is
            // launched from, so the log is findable.
            _sessionLogPath = System.IO.Path.Combine(
                AppDomain.CurrentDomain.BaseDirectory, "logs",
                "trafficbrain-" +
                DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".log");

            Log.Logger = new LoggerConfiguration()
                .MinimumLevel.Debug()
                .WriteTo.File(_sessionLogPath, rollOnFileSizeLimit: false, retainedFileCountLimit: 30,
                    buffered: true, flushToDiskInterval: TimeSpan.FromSeconds(1),
                    outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{Level:u3}] {Message:lj}{NewLine}{Exception}")
                .CreateLogger();

            Log.Information("=== TrafficBrain H4 - Phase Testing ===");

            var loggerFactory = LoggerFactory.Create(builder => builder.AddSerilog(dispose: true));
            _loggerFactory = loggerFactory;

            // Full Facility Data reset: no airport database at all.
            // Runways, taxi points/paths, parkings and names are
            // requested from MSFS on connect and the graph is built
            // from that layout only, so it always matches the
            // installed scenery. Until it arrives there is no
            // graph and GATE-to-GATE waits.
            _airportIdent =
                configuration["AirportData:TestAirport"] ?? "";
            Log.Information(
                "Airport {Ident}: waiting for MSFS Facility Data layout " +
                "(auto-detect from user position on connect)",
                _airportIdent);

            _simConnect = new SimConnectClient(loggerFactory.CreateLogger<SimConnectClient>(), "TrafficBrain-H4");
            // Test 149: GSX/native ground vehicles + turnaround.
            GroundVehicleCatalog.Shared = new GroundVehicleCatalog(
                loggerFactory.CreateLogger<GroundVehicleCatalog>());
            _groundHandling = new GroundHandlingManager(
                loggerFactory.CreateLogger<GroundHandlingManager>(),
                _simConnect);
            var communityRoots = new[]
            {
                configuration["ModelCatalog:CommunityFolderPath"]
                    ?? "",
                System.IO.Path.Combine(
                    Environment.GetFolderPath(
                        Environment.SpecialFolder.ApplicationData),
                    "Microsoft Flight Simulator 2024",
                    "Packages", "Community"),
                System.IO.Path.Combine(
                    Environment.GetFolderPath(
                        Environment.SpecialFolder.LocalApplicationData),
                    "Packages",
                    "Microsoft.Limitless_8wekyb3d8bbwe",
                    "LocalCache", "Packages", "Community"),
            };
            // Test 179: scan real installed FSLTL titles
            // before building the catalog buttons. Invented
            // FSLTL_<TYPE>_<ICAO> titles do not exist for most
            // airlines (real: "FSLTL A20N BAW British Airways").
            FsltlCatalog.LoadIndex(communityRoots,
                System.IO.Path.Combine(
                    AppDomain.CurrentDomain.BaseDirectory,
                    "fsltl-titles-cache-v209.json"));
            _ = System.Threading.Tasks.Task.Run(() =>
                GsxAircraftProfiles.Load(communityRoots));
            // Test 181: door/cargo stations from the FSLTL
            // models' own interactive points.
            _ = System.Threading.Tasks.Task.Run(() =>
            {
                FsltlServiceProfiles.Load(communityRoots);
                Log.Information(
                    "🧰 Perfiles FSLTL service points: " +
                    "{Count} tipos (interactive points)",
                    FsltlServiceProfiles.Count);
            });
            _ = System.Threading.Tasks.Task.Run(() =>
                GroundVehicleCatalog.Shared.Load(communityRoots,
                    System.IO.Path.Combine(
                        AppDomain.CurrentDomain.BaseDirectory,
                        // v153: new roles (ACU/ASU/cobus/ULD/
                        // chocks) force a fresh GSX scan.
                        "ground-vehicles-cache-v209.json")));
            // Test 195: invisible ParkedATC jetway helper
            // package (written locally; sim restart loads it).
            _ = System.Threading.Tasks.Task.Run(() =>
                Log.Information("🧰 Jetway helper: {Status}",
                    _simConnect.EnsureJetwayHelperPackage(
                        communityRoots,
                        AircraftProfileCatalog.All.Values.Select(
                            t => (t.Type.IcaoType,
                                t.Type.WingspanMeters)))));
            var firstManager = new AircraftManager(
                loggerFactory.CreateLogger<AircraftManager>(), _simConnect, _nextRequestOffset);
            _nextRequestOffset += 10;
            firstManager.Identity = _codeEngine.Reserve(firstManager.Profile.Type);
            firstManager.Callsign = firstManager.Identity.Callsign;
            Log.Information("🪪 Identidad {Identity}", firstManager.Identity.Summary);
            firstManager.SetGroundAltitudeFt(_groundAltitudeFt);
            firstManager.AutoTakeoffAfterTaxi = false;
            _fleet.Add(firstManager);

            // Phase 2: LiveTraffic JSON bridge. When enabled, the
            // manager publishes trafficbrain-output.json and the
            // LiveTraffic fork spawns/moves the aircraft; direct
            // SimConnect writes stay off so there is no duplicate.
            var bridgeEnabled = bool.TryParse(
                configuration["LiveTrafficBridge:Enabled"], out var be) && be;
            firstManager.UseLiveTrafficBridge = bridgeEnabled;
            var bridgePath = configuration["LiveTrafficBridge:OutputPath"];
            if (!string.IsNullOrWhiteSpace(bridgePath))
                firstManager.BridgeOutputPath = bridgePath;
            Log.Information("LiveTraffic bridge: {State} -> {Path}",
                bridgeEnabled ? "ON" : "off", firstManager.BridgeOutputPath);

            // Kinematics run on the SimConnect pump thread, synchronised to
            // the simulator's visual frame. The UI timer below only refreshes
            // text/marker and checks phase completion.
            _simConnect.VisualFrame += simTime =>
            {
                // Always run kinematics (parked/static included) so
                // flap surfaces ramp and position holds; only Pause
                // stops it.
                if (!_paused)
                {
                    var fleet = _fleet.ToArray();
                    for (var i = 0; i < fleet.Length; i++)
                        // Priority/emergency custom no se borra
                        // cada frame con el índice de flota.
                        fleet[i].GroundPriority =
                            fleet[i].AtcSquawkOverride == 7700 ? -2
                            : fleet[i].AtcPriority ? -1 : i;
                    // Test 176 (folded from the prepared 175
                    // audit): build each traffic snapshot once
                    // and share it. The old per-aircraft LINQ
                    // rebuilt n*(n-1) snapshots with locks and
                    // closures on every visual frame, which the
                    // FSLTL catalog makes easy to reach.
                    var snapshots = new AircraftManager
                        .TrafficSnapshot[fleet.Length];
                    for (var i = 0; i < fleet.Length; i++)
                    {
                        var pos = fleet[i].GetPosition();
                        snapshots[i] = new AircraftManager
                            .TrafficSnapshot(pos.Lat, pos.Lon,
                                fleet[i].GetState(),
                                fleet[i].GetSpeedKts(),
                                fleet[i].GetHeading(), i,
                                fleet[i].Profile.Type.LengthMeters,
                                fleet[i].Profile.Type.WingspanMeters);
                    }
                    for (var i = 0; i < fleet.Length; i++)
                    {
                        var traffic = new List<AircraftManager
                            .TrafficSnapshot>(
                                Math.Max(0, fleet.Length - 1));
                        for (var j = 0; j < fleet.Length; j++)
                            if (j != i) traffic.Add(snapshots[j]);
                        fleet[i].SetTraffic(traffic);
                    }
                    foreach (var m in fleet)
                        m.UpdateKinematics(simTime);
                    _simConnect.UpdateFireTrucks(simTime);
                    _simConnect.UpdateTugs(simTime);
                    _simConnect.UpdateJetwayHelpers();
                    if (_groundHandling != null)
                        _groundHandling.VehicleEdges = _vehicleEdges;
                    _groundHandling?.Update(simTime, fleet,
                        _userPosition, StandHasJetway,
                        // Test 152 guidance environment.
                        _simEnvReceived
                            ? _simVisibilityMeters : 10000,
                        _simLocalTimeSeconds,
                        _parkings?.Count ?? 0,
                        _forceFollowMe,
                        m =>
                        {
                            // Test 193: destination stand pose
                            // wins; ParkingIds collide between
                            // airports, global lookup would point
                            // the marshaller at the loaded airport.
                            if (m.ArrivalStandPose.HasValue)
                                return m.ArrivalStandPose;
                            var pk = _parkings?.FirstOrDefault(
                                x => x.ParkingId ==
                                     m.ArrivalParkingId);
                            return pk == null
                                ? null
                                : (pk.Latitude, pk.Longitude,
                                    pk.Heading);
                        },
                        // Test 153 weather rules (deice/ACU).
                        _simEnvReceived
                            ? _simTemperatureC : null,
                        _simPrecipState,
                        // Taxi edges: the vehicles keep off them (Test 160).
                        _taxiNodes, _taxiEdges);
                }
                else
                    // Bridge mode: keep the JSON snapshot fresh while
                    // paused / parked, or LiveTraffic drops it as stale.
                    _aircraftManager?.PublishBridgeHeartbeat();
            };

            _simConnect.TrafficReceived += info =>
            {
                bool isNew;
                lock (_simTraffic)
                {
                    isNew = !_simTraffic.ContainsKey(info.ObjectId);
                    _simTraffic[info.ObjectId] = (info, DateTime.UtcNow);
                }
                if (isNew)
                    Log.Information(
                        "📡 Tráfico {Callsign} squawk {Squawk:0000} {Title} " +
                        "{Alt:F0} ft {Gs:F0} kt hdg {Hdg:F0}° {Ground}",
                        info.Callsign.Length > 0 ? info.Callsign : "(sin callsign)",
                        info.Squawk, info.Title, info.AltitudeFt,
                        info.GroundSpeedKt, info.HeadingDeg,
                        info.OnGround ? "en tierra" : "en vuelo");
            };
            _simConnect.AircraftSpawned += (s, e) =>
            {
                Log.Information("Aircraft spawned: ObjectId={ObjectId}", e.ObjectId);
                foreach (var m in _fleet.ToArray())
                    m.OnAircraftSpawned(e.ObjectId, e.RequestId);
            };

            _simConnect.UserPositionReceived += (s, e) =>
            {
                _userPosition = (e.Latitude, e.Longitude);
                // Audit 137: the feed already carries true heading;
                // the blue icon no longer guesses it from movement
                // (parked it pointed north).
                _userHeadingDeg = e.HeadingDegrees;
                TryAutoDetectAirport();
                System.Windows.Application.Current?.Dispatcher
                    ?.BeginInvoke(DrawUserMarker);
                _userLat = e.Latitude; _userLon = e.Longitude;
                // Sync wind/temperature/time from the sim: runway in
                // use and aircraft behaviour follow sim weather.
                // Test 190 sanity gate: every env field is
                // range-checked before it can poison wind,
                // runway choice or ATC storm logic. Gust has
                // no SimVar; it is derived from the variation
                // of the 1 Hz wind velocity (EMA deviation).
                static double Sane(double v, double lo, double hi,
                    double fallback) => double.IsFinite(v) &&
                    v >= lo && v <= hi ? v : fallback;
                _simWindDirectionDeg = Sane(e.WindDirectionDeg,
                    0, 360, _simWindDirectionDeg);
                _simWindVelocityKt = Sane(e.WindVelocityKt,
                    0, 80, _simWindVelocityKt);
                if (_simWindEmaKt <= 0) _simWindEmaKt =
                    _simWindVelocityKt;
                var gustIncKt = Math.Clamp(
                    Math.Abs(_simWindVelocityKt - _simWindEmaKt)
                    * 2.0, 0, 20);
                _simWindEmaKt += (_simWindVelocityKt -
                    _simWindEmaKt) * 0.08;
                _simWindGustKt = _simWindVelocityKt + gustIncKt;
                _simTemperatureC = Sane(e.TemperatureC,
                    -70, 60, _simTemperatureC);
                _simLocalTimeSeconds = e.LocalTimeSeconds;
                _simQnhHpa = Sane(e.QnhHpa, 850, 1100, _simQnhHpa);
                _simVisibilityMeters = Sane(e.VisibilityMeters,
                    0, 200000, _simVisibilityMeters);
                _simPrecipState = e.PrecipState is 2 or 4 or 8
                    ? e.PrecipState : 2;
                _simPrecipRate = Sane(e.PrecipRate, 0, 100, 0);
                _simZuluTimeSeconds = e.ZuluTimeSeconds;
                _simZuluDate = (e.ZuluDay, e.ZuluMonth, e.ZuluYear);
                _simLocalDate = (e.LocalDay, e.LocalMonth, e.LocalYear);
                _simMagVarDeg = e.MagVarDeg;
                // After the values: the UI timer must never paint
                // a one-frame "QNH 0 hPa" (audit 137).
                _simEnvReceived = true;
                // Log environment only when it changes materially.
                var envKey = $"{e.QnhHpa:F0}|{e.VisibilityMeters / 500:F0}|{e.PrecipState}";
                if (envKey != _simEnvLogKey)
                {
                    _simEnvLogKey = envKey;
                    Log.Information("🌦 Sim env: QNH {Qnh:F0} hPa, visibilidad {Vis:F0} m, {Precip}, viento {WindDir:F0}°/{WindKt:F0} kt, {Temp:F0} °C",
                        _simQnhHpa, _simVisibilityMeters,
                        PrecipText(_simPrecipState),
                        _simWindDirectionDeg, _simWindVelocityKt,
                        _simTemperatureC);
                }
                if (_runwayEnds.Count > 0 && (DateTime.UtcNow-_runwayEvalAt).TotalSeconds>5)
                { _runwayEvalAt=DateTime.UtcNow; SelectRunwayInUse(new AircraftInstance(AircraftTypeProfile.A320Neo, FlightLoad.Random(AircraftTypeProfile.A320Neo,new Random(),300))); }
                foreach (var m in _fleet.ToArray())
                {
                    m.WindDirectionDeg = e.WindDirectionDeg;
                    m.WindSpeedKt = e.WindVelocityKt;
                    m.WindGustKt = Math.Max(0,
                        _simWindGustKt - _simWindVelocityKt);
                    // Test 146: OAT+QNH feed density/performance.
                    m.OutsideAirTempC = e.TemperatureC;
                    m.QnhHpa = e.QnhHpa;
                }
                // Siren volume follows the user live (Test 108
                // baked it once at the click, so walking away
                // changed nothing) and markers follow the trucks.
                var trucks = _simConnect?.FireTruckPositions;
                if (trucks is { Length: > 0 })
                {
                    var dispatcher =
                        System.Windows.Application.Current?.Dispatcher;
                    dispatcher?.BeginInvoke(() =>
                    {
                        DrawFireTruckMarkers(
                            trucks[0].Lat, trucks[0].Lon);
                        if (_sirenActive)
                            PlaySirenAt(trucks[0].Lat, trucks[0].Lon,
                                onlyIfVolumeChanged: true);
                    });
                }
            };

            // CREATE_OBJECT_FAILED is attributed by SendID to the
            // exact create that failed inside SimConnectClient
            // (P0-2): the old handler retried the SELECTED
            // aircraft for any failure, so a truck/vehicle title
            // could burn an aircraft candidate and a non-selected
            // spawn that failed never retried. Nothing to do here;
            // the client logs throttled with SendID/Index.

            _simConnect.GsxStateReceived += snapshot =>
                _gsxSnapshot = snapshot;

            _simConnect.Start();

            var app = new Application();
            var window = new Window
            {
                Title = $"TrafficBrain {Stage} - Test {TestNumber}",
                Width = 1280, Height = 800,
                MinWidth = 980, MinHeight = 640,
                Background = UiBg,
                Foreground = UiText,
                FontFamily = new FontFamily("Segoe UI")
            };
            ApplyDarkTheme(window);

            var mainGrid = new Grid { Background = UiBg };
            mainGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(400) });
            mainGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var leftPanel = new StackPanel { Margin = new Thickness(16), Background = UiPanel };

            var statusText = new TextBlock
            {
                Text = $"TrafficBrain H4 - Phase Testing\n\n" +
                       $"Airport: {_airportName} ({_airportIdent})\n" +
                       "Taxi graph: waiting for MSFS layout\n\n" +
                       "Test phases (independent):\n" +
                       "  TAXI: Parking -> Hold short (A* route)\n" +
                       "  TAKEOFF: Threshold -> Airborne\n" +
                       "  LANDING: 5 km final -> Rollout\n\n" +
                       "Waiting for SimConnect...",
                TextWrapping = TextWrapping.Wrap,
                FontSize = 11,
                FontFamily = new FontFamily("Consolas"),
                Foreground = UiMuted,
                Margin = new Thickness(0, 0, 0, 10)
            };

            var stateText = new TextBlock
            {
                Text = "State: Not started",
                FontSize = 13,
                FontWeight = FontWeights.Bold,
                Foreground = UiAccent,
                Margin = new Thickness(0, 10, 0, 10)
            };

            var coordText = new TextBlock
            {
                Text = "Position: --",
                FontSize = 11,
                Margin = new Thickness(0, 5, 0, 10)
            };
            var gsxReadoutText = new TextBlock
            {
                Text = "GSX · avión del usuario: esperando datos reales de GSX…",
                TextWrapping = TextWrapping.Wrap,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = UiAccent,
                Margin = new Thickness(0, 0, 0, 10)
            };

            Button MakeButton(string content) => new()
            {
                Content = content,
                Width = 100,
                Height = 32,
                Margin = new Thickness(0, 0, 6, 6)
            };

            var patternButton = MakeButton("GATE→GATE");
            var landingGateButton = MakeButton("LANDING→GATE");
            var taxiButton = MakeButton("TAXI Phase");
            var takeoffButton = MakeButton("TAKEOFF");
            var landingButton = MakeButton("LANDING");
            patternButton.IsEnabled = landingGateButton.IsEnabled = taxiButton.IsEnabled = takeoffButton.IsEnabled = landingButton.IsEnabled = false;

            var stopButton = MakeButton("Pause");
            var resetButton = MakeButton("Reset");
            stopButton.IsEnabled = resetButton.IsEnabled = false;

            var zoomInButton = MakeButton("Zoom In (+)");
            var zoomOutButton = MakeButton("Zoom Out (-)");
            var closeButton = MakeButton("Close");

            var followCheckBox = new CheckBox
            {
                Content = "Follow aircraft on map",
                IsChecked = true,
                Margin = new Thickness(0, 6, 0, 6)
            };

            var phaseRow = new WrapPanel();
            phaseRow.Children.Add(patternButton);
            phaseRow.Children.Add(landingGateButton);
            phaseRow.Children.Add(taxiButton);
            phaseRow.Children.Add(takeoffButton);
            phaseRow.Children.Add(landingButton);
            var sit1Button = MakeButton("SIT1: 2× GATE");
            var sit2Button = MakeButton("SIT2: GATE+LAND");
            var sit3Button = MakeButton("SIT3: FOLLOW");
            phaseRow.Children.Add(sit1Button);
            phaseRow.Children.Add(sit2Button);
            phaseRow.Children.Add(sit3Button);
            var rtoButton = MakeButton("🛑 RTO (abortar)");
            rtoButton.Click += (s, e) =>
                _aircraftManager?.RequestRejectedTakeoff();
            phaseRow.Children.Add(rtoButton);
            var pushbackButton = MakeButton("🚜 PUSHBACK");
            pushbackButton.Click += (s, e) =>
            {
                var m = _aircraftManager;
                if (m == null) return;
                var state = m.GetState();
                if (state == AircraftManager.AircraftState.Parked)
                {
                    // Test pushback from the gate, then taxi.
                    m.StartTaxiOut();
                }
                else if (state ==
                    AircraftManager.AircraftState.Complete)
                {
                    // RTO / emergency recovery: tow to a free
                    // suitable stand, clearing the runway.
                    var depPos = m.GetPosition();
                    var route = AssignArrivalStand(
                        depPos.Lat, depPos.Lon, m.Profile,
                        recovery: true);
                    if (route == null)
                    {
                        statusText.Text +=
                            "\n\n🚜 Sin stand libre para remolcar.";
                        return;
                    }
                    m.StartTowToStand(route.Value.Path,
                        route.Value.StandName);
                    statusText.Text +=
                        $"\n\n🚜 Remolcando {m.Callsign} a " +
                        $"{route.Value.StandName}";
                }
                else
                    statusText.Text +=
                        $"\n\n🚜 PUSHBACK: {m.Callsign} está en " +
                        $"{state}; vale en Parked (gate) o " +
                        "Complete (tras RTO).";
            };
            phaseRow.Children.Add(pushbackButton);
            var fullTurnaroundButton =
                MakeButton("⏸ TURNAROUND ESTÁTICO");
            fullTurnaroundButton.Width = 190;
            fullTurnaroundButton.Click += (s, e) =>
            {
                var m = _aircraftManager;
                if (m == null || _groundHandling == null) return;
                // Test 185 (Jon): vehicles parked for now. First
                // click re-enables the old FULL sequence; next
                // click parks it again and aircraft stay static
                // for a realistic scale.
                if (_groundHandling.StaticTurnaroundMode)
                {
                    _groundHandling.StaticTurnaroundMode = false;
                    fullTurnaroundButton.Content =
                        "🧰 FULL TURNAROUND";
                }
                else
                {
                    _groundHandling.StaticTurnaroundMode = true;
                    fullTurnaroundButton.Content =
                        "⏸ TURNAROUND ESTÁTICO";
                    statusText.Text +=
                        "\n\n⏸ Turnaround estático: sin vehículos; " +
                        "los aviones esperan la escala real.";
                    return;
                }
                var jetway = StandHasJetway(m);
                var ok = _groundHandling.StartFullTurnaround(
                    m, jetway,
                    _simEnvReceived ? _simTemperatureC : null,
                    _simPrecipState);
                statusText.Text += ok
                    ? $"\n\n🧰 FULL TURNAROUND {m.Callsign}: " +
                      $"jetwayStand={jetway}; " +
                      "servicios GSX/nativos en orden, deicing " +
                      "solo frío/nieve, pushback al final. " +
                      "Ground handling con referencia " +
                      "autorizada de Rampflow Team."
                    : $"\n\n🧰 FULL TURNAROUND: {m.Callsign} " +
                      "debe estar Parked en gate.";
            };
            phaseRow.Children.Add(fullTurnaroundButton);
            var jetwayTestButton =
                MakeButton("🧰 JETWAY TEST");
            jetwayTestButton.Click += (s, e) =>
            {
                var m = _aircraftManager;
                if (m == null || _groundHandling == null)
                {
                    statusText.Text +=
                        "\n\n🧰 JETWAY TEST: sin avión " +
                        "seleccionado.";
                    return;
                }
                EnsureStandIdentity(m);
                // Test 206: parking type/radius/codes decide
                // whether the sim allocator parks the helper
                // here at all (GATE 260 never claimed, log
                // 000858); log them with every test.
                var pk = _parkings?.FirstOrDefault(
                    p => p.ParkingId == m.StandParkingId);
                if (pk != null)
                    Log.Information(
                        "🧰 JETWAY TEST stand {Name} {Number} " +
                        "tipo={Type} radio={Radius:F1} m " +
                        "códigos={Codes} airlineCount={Count} " +
                        "parkingId={Id}",
                        pk.Name, pk.Number, pk.Type,
                        pk.Radius ?? 0,
                        pk.AirlineCodes ?? "-",
                        pk.AirlineCount, pk.ParkingId);
                statusText.Text += "\n\n🧰 JETWAY TEST " +
                    _groundHandling.ToggleJetwayTest(
                        m, StandHasJetway(m));
            };
            phaseRow.Children.Add(jetwayTestButton);
            // Test 209 LAB: experimento discriminante en
            // helpers concretos (uno por brazo), sin tocar
            // el resto de gates. Orden de Jon: DUMP, foto
            // baseline, A toggle, B borrar, C flight plan,
            // foto de los tres stands. LAB DUMP incluye
            // dump JetwayData manual repetible y cada
            // brazo confirmado programa otro a +30 s
            // (ronda 6). Ver guion en el informe
            // 10-test-laboratorio.md.
            foreach (var (label, arm) in new[]
                     {
                         ("🧪 LAB DUMP", "dump"),
                         ("🧪 LAB-A TOGGLE", "toggle"),
                         ("🧪 LAB-B BORRAR", "delete"),
                         ("🧪 LAB-C FLIGHTPLAN", "flightplan")
                     })
            {
                var labButton = MakeButton(label);
                var labArm = arm;
                labButton.Click += (s, e) =>
                {
                    statusText.Text += "\n\n🧪 LAB " +
                        (_simConnect?.JetwayLabExperiment(
                             labArm)
                         ?? "sin SimConnect: conecta primero") +
                        " (detalle y stand exacto en el log, " +
                        "busca 🧪 LAB)";
                };
                phaseRow.Children.Add(labButton);
            }
            phaseRow.Children.Add(new TextBlock
            {
                Text = "Ground handling: referencia " +
                    "autorizada © Rampflow Team · datos Apron",
                Margin = new Thickness(6, 8, 6, 0),
                FontSize = 10,
                Opacity = 0.7
            });
            var followMeButton = MakeButton("🚗 FOLLOW-ME");
            followMeButton.Click += (s, e) =>
            {
                _forceFollowMe = !_forceFollowMe;
                followMeButton.Content = _forceFollowMe
                    ? "🚗 FOLLOW-ME ON" : "🚗 FOLLOW-ME";
                statusText.Text += _forceFollowMe
                    ? "\n\n🚗 Follow-me forzado: coche guía " +
                      "50 m por delante en taxi."
                    : "\n\n🚗 Follow-me automático " +
                      "(baja visibilidad / noche).";
                Log.Information("🚗 Follow-me forced {State}",
                    _forceFollowMe);
            };
            phaseRow.Children.Add(followMeButton);
            // ---------------- Test 185 ATC panel ----------------
            var atcTitle = new TextBlock
            {
                Text = "🗼 ATC — DEL/GND/TWR/APP/DEP/ACC",
                FontSize = 13, FontWeight = FontWeights.Bold,
                Foreground = UiAccent,
                Margin = new Thickness(0, 12, 0, 4)
            };
            var atcStatusText = new TextBlock
            {
                Text = "ATC listo: prueba primero en aeropuerto " +
                       "pequeño y escala a hubs.",
                TextWrapping = TextWrapping.Wrap, FontSize = 11,
                Foreground = UiMuted,
                Margin = new Thickness(0, 0, 0, 6)
            };
            var atcToggleButton = MakeButton("🗼 ATC ON");
            atcToggleButton.Width = 110;
            var atcVoiceButton = MakeButton("🔊 VOZ ATC ON");
            atcVoiceButton.Width = 130;
            atcToggleButton.Click += (s2, e2) =>
            {
                _atcEnabled = !_atcEnabled;
                _atc.Enabled = _atcEnabled;
                atcToggleButton.Content =
                    _atcEnabled ? "🗼 ATC ON" : "🗼 ATC OFF";
                foreach (var m in _fleet)
                {
                    m.AtcControlled = _atcEnabled;
                    if (!_atcEnabled) m.ClearAtcOverrides();
                }
                atcStatusText.Text = _atcEnabled
                    ? "ATC activo: strips, secuencia y separación anticipada."
                    : "ATC OFF: solo plane awareness, como antes.";
                Log.Information("🗼 ATC {State}",
                    _atcEnabled ? "ON" : "OFF");
            };
            atcVoiceButton.Click += (s2, e2) =>
            {
                _atcVoiceEnabled = !_atcVoiceEnabled;
                _atcVoice.Enabled = _atcVoiceEnabled;
                atcVoiceButton.Content = _atcVoiceEnabled
                    ? "🔊 VOZ ATC ON" : "🔇 VOZ ATC OFF";
            };
            var atcRequestBox = new TextBox
            {
                Text = "request pushback", Width = 230,
                Margin = new Thickness(0, 0, 6, 6)
            };
            var atcRequestButton = MakeButton("🎙 REQUEST");
            atcRequestButton.Width = 105;
            var atcStripsText = new TextBox
            {
                Text = "Strips ATC…", IsReadOnly = true,
                Height = 150, Width = 360,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 10, TextWrapping = TextWrapping.NoWrap,
                VerticalScrollBarVisibility =
                    ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility =
                    ScrollBarVisibility.Auto,
                Margin = new Thickness(0, 0, 0, 6)
            };
            var atcRadioText = new TextBox
            {
                Text = "Radio ATC…", IsReadOnly = true,
                Height = 130, Width = 360,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 10, TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility =
                    ScrollBarVisibility.Auto,
                Margin = new Thickness(0, 0, 0, 6)
            };
            atcRequestButton.Click += (s2, e2) =>
            {
                var m = _aircraftManager;
                if (m == null) return;
                ConfigureAtcAirport();
                var decision = _atc.HandleCustomRequest(
                    DateTime.UtcNow, AtcSnapshotFor(m),
                    atcRequestBox.Text);
                atcStatusText.Text =
                    (decision.Approved ? "✅ " : "⛔ ") +
                    decision.Response + "  [" + decision.Reason + "]";
                Log.Information("🎙 Custom request {Callsign}: " +
                    "{Request} -> {Response} ({Reason})",
                    m.Callsign, atcRequestBox.Text,
                    decision.Response, decision.Reason);
                if (!decision.Approved) return;
                switch (decision.Action)
                {
                    case AtcClearanceKind.Pushback:
                    case AtcClearanceKind.Taxi:
                        m.AtcCustomHold = false;
                        m.AtcGroundHold = false;
                        if (m.GetState() ==
                            AircraftManager.AircraftState.Parked)
                            m.StartTaxiOut();
                        else
                            atcStatusText.Text +=
                                " (sin efecto físico: la siguiente" +
                                " salida se arma al terminar la" +
                                " escala estática)";
                        break;
                    case AtcClearanceKind.LineUp:
                        // No 60 s latch (P1): the next ATC tick
                        // re-validates sequence/weather and is
                        // the only authority that keeps it.
                        m.AtcLineUpCleared = true;
                        m.AtcCustomLineUpUntilUtc = DateTime.MinValue;
                        break;
                    case AtcClearanceKind.Landing:
                        // Custom landing = continue approach,
                        // expect late clearance. It is NOT a
                        // landing clearance until tower issues it.
                        m.AtcCustomLandingUntilUtc = DateTime.MinValue;
                        atcStatusText.Text +=
                            " (continue approach; clearance la " +
                            "emite torre por separación)";
                        break;
                    case AtcClearanceKind.Speed:
                        m.ApplyAtcInstruction(decision.Action,
                            decision.Value, decision.TextValue,
                            decision.Kind);
                        break;
                    case AtcClearanceKind.GoAround:
                        m.StartGoAround("custom request");
                        break;
                    default:
                        if (!m.ApplyAtcInstruction(decision.Action,
                                decision.Value, decision.TextValue,
                                decision.Kind))
                            atcStatusText.Text +=
                                " (aprobado en radio; sin efecto " +
                                "físico en este estado)";
                        break;
                }
            };
            phaseRow.Children.Add(atcToggleButton);
            phaseRow.Children.Add(atcVoiceButton);

            foreach (var level in new[] { 1, 2, 3 })
            {
                var emergButton = MakeButton($"🚒 EMERG {level}");
                var captured = level;
                emergButton.Click += async (s, e) =>
                {
                    // Optional integration: if TechN9ne225's
                    // Emergency Response On Demand is installed
                    // (user downloads it separately; we do not
                    // distribute it), let it dispatch, opening
                    // its EXE first if it is not running yet
                    // (Test 126). If it cannot be found or does
                    // not answer, our own dispatch runs.
                    if (await TryEmergencyModWithAutoLaunchAsync())
                    {
                        Log.Information(
                            "🚒 Dispatch via Emergency Response On " +
                            "Demand © TechN9ne225 (opcional, " +
                            "descarga aparte)");
                        return;
                    }
                    if (_runwayEnds.Count == 0) return;
                    var rwy = _runwayEnds[0];
                    // Own dispatch goes to the SELECTED aircraft
                    // (the optional mod cannot choose a target:
                    // it always responds to the user aircraft).
                    var target = _aircraftManager
                        ?.GetCurrentPosition();
                    var (tLat, tLon) = target.HasValue
                        ? (target.Value.Lat, target.Value.Lon)
                        : (rwy.Lat, rwy.Lon);
                    Log.Information(
                        "🚒 Dispatch propio al avión seleccionado " +
                        "{Callsign}", _aircraftManager?.Callsign);
                    var (spawnLat, spawnLon) = OffsetMeters(
                        tLat, tLon, rwy.Heading + 180, 400);
                    var ac = _aircraftManager;
                    var ring = ac == null ? 55.0 : Math.Max(45.0,
                        ac.Profile.Type.WingspanMeters * 1.15);
                    _simConnect?.DispatchFireTrucks(
                        spawnLat, spawnLon, _groundAltitudeFt,
                        rwy.Heading, captured,
                        tLat, tLon,
                        aircraftHeadingDeg:
                            ac?.GetHeading() ?? rwy.Heading,
                        windFromDeg: _simWindDirectionDeg,
                        ringRadiusM: ring,
                        fire: captured >= 3);
                    // Mark both trucks on the minimap (red squares);
                    // if they were not spawned, the app just did.
                    DrawFireTruckMarkers(spawnLat, spawnLon);
                    if (captured >= 3)
                        PlaySirenAt(spawnLat, spawnLon);
                    else
                        StopSiren();
                };
                phaseRow.Children.Add(emergButton);
            }

            var standDownButton = MakeButton("🛑 STAND DOWN");
            standDownButton.Click += async (s, e) =>
            {
                if (await TryEmergencyModAsync("standdownground"))
                {
                    Log.Information(
                        "🛑 Stand down via Emergency Response On " +
                        "Demand © TechN9ne225 (opcional, " +
                        "descarga aparte)");
                    return;
                }
                StopSiren();
                _simConnect?.StandDownFireTrucks();
                Log.Information(
                    "🛑 Stand down: camiones propios retirados y " +
                    "sirena parada (mod opcional no detectado)");
            };
            phaseRow.Children.Add(standDownButton);
            phaseRow.Children.Add(new TextBlock
            {
                Text = "Emergency Response On Demand " +
                    "© TechN9ne225 (opcional, descarga aparte)",
                Margin = new Thickness(6, 8, 6, 0),
                FontSize = 10,
                Opacity = 0.7
            });

            var icaoBox = new TextBox
            {
                Text = _airportIdent, Width = 70,
                Margin = new Thickness(4)
            };
            var icaoButton = MakeButton("✈ Cargar aeropuerto");
            icaoButton.Click += (s, e) =>
            {
                var ident = icaoBox.Text.Trim().ToUpperInvariant();
                if (ident.Length == 0) return;
                _airportIdent = ident;
                // Force the new layout to replace the old graph:
                // ApplyFacilityLayout ignores duplicates while a
                // graph is active.
                _taxiGraph = null;
                _runwayGraph = null;
                Log.Information("✈ Manual airport {Ident}", _airportIdent);
                _simConnect?.RequestAirportFacilityData(_airportIdent);
            };
            phaseRow.Children.Add(icaoBox);
            phaseRow.Children.Add(icaoButton);
            var waterButton = MakeButton("💦 AGUA");
            waterButton.Click += (s, e) =>
            {
                // Potato mod: L:POTATO_WS_CMD 1=start, 0=cancel.
                _simConnect?.SetWaterSalute(true);
                Log.Information("💦 Water on via L:POTATO_WS_CMD=1");
            };
            phaseRow.Children.Add(waterButton);
            foreach (var truck in new[] { 1, 2 })
            {
                var audioButton = MakeButton($"🔊 Audio camión {truck}");
                var capturedTruck = truck;
                audioButton.Click += (s, e) =>
                {
                    var dlg = new Microsoft.Win32.OpenFileDialog
                    {
                        Filter = "Audio|*.wav;*.mp3"
                    };
                    if (dlg.ShowDialog() != true) return;
                    var dir = System.IO.Path.Combine(
                        AppContext.BaseDirectory, "sounds");
                    System.IO.Directory.CreateDirectory(dir);
                    var dest = System.IO.Path.Combine(dir,
                        $"Camion_{capturedTruck}" +
                        System.IO.Path.GetExtension(dlg.FileName));
                    System.IO.File.Copy(dlg.FileName, dest, true);
                    Log.Information("🔊 Siren truck {Truck} saved {Path}",
                        capturedTruck, dest);
                };
                phaseRow.Children.Add(audioButton);
            }
            var controlRow = new WrapPanel();
            controlRow.Children.Add(stopButton);
            controlRow.Children.Add(resetButton);
            var logButton = MakeButton("Abrir log");
            logButton.Click += (s, e) =>
            {
                try
                {
                    System.Diagnostics.Process.Start(
                        new System.Diagnostics.ProcessStartInfo(
                            "explorer.exe",
                            "/select,\"" + _sessionLogPath + "\"")
                        { UseShellExecute = true });
                }
                catch (Exception ex)
                {
                    statusText.Text += "\n\nLog: " + _sessionLogPath +
                        " (" + ex.Message + ")";
                }
            };
            controlRow.Children.Add(logButton);

            var zoomRow = new WrapPanel();
            zoomRow.Children.Add(zoomInButton);
            zoomRow.Children.Add(zoomOutButton);
            zoomRow.Children.Add(closeButton);

            leftPanel.Children.Add(statusText);
            leftPanel.Children.Add(stateText);
            leftPanel.Children.Add(coordText);
            leftPanel.Children.Add(gsxReadoutText);

            // No runway selector for moving aircraft: GATE->GATE
            // chooses the runway in use itself, like a real airport
            // (wind, limits, length at this weight). The dropdown
            // further down is only for static spawn tests.
            var runwayCombo = new ComboBox { Width = 220, Margin = new Thickness(0, 0, 0, 6) };
            _runwayCombo = runwayCombo;
            foreach (var r in _runwayEnds)
                runwayCombo.Items.Add(
                    $"RWY {RunwayDesignator(r)}  hdg {r.Heading:F0}");


            // Test 177 fix (CS0165 on Jon's machine): fleetList is
            // declared before the FSLTL catalog because the catalog
            // button lambdas call ToggleCatalogSpawn, which reaches
            // fleetList through SpawnStatic/RemoveFleetManager; a
            // captured local must be definitely assigned before the
            // lambda that (transitively) uses it is created. The
            // SelectionChanged handler and panel insertion stay at
            // their original place further down.
            var fleetList = new ListBox { Height = 90, Width = 340, Margin = new Thickness(0, 0, 0, 6) };
            _fleetListBox = fleetList;
            fleetList.Items.Add(_fleet.Count > 0 ? _fleet[0].Callsign : "TBR001");
            fleetList.SelectedIndex = 0;

            // -------------------------------------- FSLTL CATALOG
            // Test 176 (Jon): Rush Hour is gone. First thing in
            // the test panel: one toggle button per FSLTL type,
            // and an airlines button whose 114 operators open
            // only that airline's FSLTL variants (206 combos
            // from airlinetypes.json). Click = spawn parked at
            // a compatible free stand; click again = despawn
            // that exact aircraft. No AIG / FS Traffic titles.
            var catalogTitle = new TextBlock
            {
                Text = "FSLTL — AVIONES Y AEROLÍNEAS (clic = spawn, " +
                       "clic otra vez = despawn)",
                FontSize = 12, FontWeight = FontWeights.Bold,
                Foreground = UiAccent,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 10, 0, 6)
            };
            var catalogSearch = new TextBox
            {
                Width = 340, Margin = new Thickness(0, 0, 0, 6),
                ToolTip = "Buscar tipo, modelo, aerolínea o código"
            };
            var catalogModeRow = new WrapPanel();
            var catalogTypeList = FsltlCatalog.IndexLoaded
                ? FsltlCatalog.InstalledTypes
                : FsltlCatalog.Types;
            var catalogAirlineMap = FsltlCatalog.IndexLoaded
                ? FsltlCatalog.InstalledAirlines
                : FsltlCatalog.AirlineVariants;
            var catalogTypesButton = MakeButton(
                $"✈ Aviones FSLTL ({catalogTypeList.Count})");
            catalogTypesButton.Width = 168;
            var catalogAirlinesButton = MakeButton(
                "🏢 Aerolíneas (" +
                $"{catalogAirlineMap.Count})");
            catalogAirlinesButton.Width = 168;
            catalogModeRow.Children.Add(catalogTypesButton);
            catalogModeRow.Children.Add(catalogAirlinesButton);
            var catalogStatus = new TextBlock
            {
                Text = "Solo FSLTL. El avión aparece aparcado en " +
                       "un stand libre compatible con su tamaño/rol.",
                FontSize = 11, TextWrapping = TextWrapping.Wrap,
                Foreground = UiMuted,
                Margin = new Thickness(0, 2, 0, 6)
            };
            var catalogTypePanel = new WrapPanel();
            var catalogAirlinePanel = new WrapPanel();
            var catalogVariantTitle = new TextBlock
            {
                Text = "", FontSize = 12,
                FontWeight = FontWeights.Bold,
                Foreground = UiAccent,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 8, 0, 6),
                Visibility = Visibility.Collapsed
            };
            var catalogVariantPanel = new WrapPanel();
            ScrollViewer CatalogScroll(WrapPanel panel,
                double height) => new()
            {
                Content = panel, Height = height, Width = 348,
                VerticalScrollBarVisibility =
                    ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility =
                    ScrollBarVisibility.Disabled,
                Margin = new Thickness(0, 0, 0, 6)
            };
            var catalogTypeScroll =
                CatalogScroll(catalogTypePanel, 230);
            var catalogAirlineScroll =
                CatalogScroll(catalogAirlinePanel, 230);
            catalogAirlineScroll.Visibility = Visibility.Collapsed;
            var catalogVariantScroll =
                CatalogScroll(catalogVariantPanel, 170);
            catalogVariantScroll.Visibility = Visibility.Collapsed;

            var catalogSpawned =
                new Dictionary<string, AircraftManager>();
            var catalogPending = new HashSet<string>();
            var catalogButtons = new Dictionary<string,
                (Button Button, string Label)>();
            var catalogSearchable =
                new List<(Button Button, string Text)>();
            void RefreshCatalogButtons()
            {
                foreach (var (key, entry) in catalogButtons)
                    entry.Button.Content =
                        catalogSpawned.ContainsKey(key)
                            ? "✓ " + entry.Label
                            : catalogPending.Contains(key)
                                ? "⏳ " + entry.Label
                                : entry.Label;
                catalogStatus.Text =
                    $"Solo FSLTL · títulos reales instalados: " +
                    $"{FsltlCatalog.InstalledCount} · spawneados: " +
                    $"{catalogSpawned.Count}. Clic otra vez en " +
                    "un botón ✓ para despawnear ese avión.";
            }
            void ApplyCatalogSearch()
            {
                var q = catalogSearch.Text.Trim();
                foreach (var (button, text) in catalogSearchable)
                    button.Visibility = q.Length == 0 ||
                        text.Contains(q,
                            StringComparison.OrdinalIgnoreCase)
                        ? Visibility.Visible
                        : Visibility.Collapsed;
            }
            catalogSearch.TextChanged += (s2, e2) =>
                ApplyCatalogSearch();
            Button CatalogButton(string label, double width,
                string searchText)
            {
                var b = new Button
                {
                    Content = label, Width = width, Height = 34,
                    Margin = new Thickness(0, 0, 6, 6),
                    ToolTip = searchText
                };
                catalogSearchable.Add((b, searchText));
                return b;
            }
            foreach (var type in catalogTypeList)
            {
                var captured = type;
                var label = $"{type.IcaoType} · {type.Model}";
                var b = CatalogButton(label, 168,
                    $"{label} {FsltlCatalog.Title(type.IcaoType, null)}");
                var key = "TYPE:" + type.IcaoType;
                catalogButtons[key] = (b, label);
                b.Click += (s2, e2) => ToggleCatalogSpawn(key,
                    captured.IcaoType, null);
                catalogTypePanel.Children.Add(b);
            }
            void ShowCatalogAirline(string airline)
            {
                var staleVariantButtons = catalogVariantPanel
                    .Children.OfType<Button>().ToHashSet();
                catalogVariantPanel.Children.Clear();
                catalogSearchable.RemoveAll(x =>
                    staleVariantButtons.Contains(x.Button));
                foreach (var key in catalogButtons.Keys
                             .Where(k => k.StartsWith("VAR:"))
                             .ToList())
                    catalogButtons.Remove(key);
                var name = ShellAirlineTiles.AirlineName(airline);
                catalogVariantTitle.Text =
                    $"{airline} · {name} — variantes FSLTL";
                catalogVariantTitle.Visibility = Visibility.Visible;
                catalogVariantScroll.Visibility = Visibility.Visible;
                var airlineVariants = catalogAirlineMap
                    .TryGetValue(airline, out var foundVariants)
                    ? foundVariants
                    : Array.Empty<(string Type, int Count)>();
                foreach (var (type, count) in
                         airlineVariants.OrderBy(v => v.Type))
                {
                    var capturedType = type;
                    var model = FsltlCatalog.TypeProfile(type).Model;
                    var label = $"{type} · {model} ×{count}";
                    var b = CatalogButton(label, 168,
                        $"{airline} {name} {label} " +
                        FsltlCatalog.Title(type, airline));
                    var key = $"VAR:{airline}:{type}";
                    catalogButtons[key] = (b, label);
                    b.Click += (s2, e2) => ToggleCatalogSpawn(
                        key, capturedType, airline);
                    catalogVariantPanel.Children.Add(b);
                }
                RefreshCatalogButtons();
                ApplyCatalogSearch();
            }
            foreach (var airline in catalogAirlineMap
                         .Keys.OrderBy(a => a))
            {
                var captured = airline;
                var name = ShellAirlineTiles.AirlineName(airline);
                var variants = catalogAirlineMap
                    .TryGetValue(airline, out var found)
                    ? found.Length : 0;
                var label = $"{airline} · {name}";
                var b = CatalogButton(label, 168,
                    $"{label} {variants} variantes FSLTL");
                b.Click += (s2, e2) => ShowCatalogAirline(captured);
                catalogAirlinePanel.Children.Add(b);
            }
            catalogTypesButton.Click += (s2, e2) =>
            {
                catalogTypeScroll.Visibility = Visibility.Visible;
                catalogAirlineScroll.Visibility =
                    Visibility.Collapsed;
                catalogVariantTitle.Visibility =
                    Visibility.Collapsed;
                catalogVariantScroll.Visibility =
                    Visibility.Collapsed;
            };
            catalogAirlinesButton.Click += (s2, e2) =>
            {
                catalogTypeScroll.Visibility =
                    Visibility.Collapsed;
                catalogAirlineScroll.Visibility =
                    Visibility.Visible;
            };
            leftPanel.Children.Add(catalogTitle);
            leftPanel.Children.Add(catalogSearch);
            leftPanel.Children.Add(catalogModeRow);
            leftPanel.Children.Add(catalogStatus);
            leftPanel.Children.Add(catalogTypeScroll);
            leftPanel.Children.Add(catalogAirlineScroll);
            leftPanel.Children.Add(catalogVariantTitle);
            leftPanel.Children.Add(catalogVariantScroll);
            leftPanel.Children.Add(atcTitle);
            leftPanel.Children.Add(atcStatusText);
            var atcRequestRow = new WrapPanel();
            atcRequestRow.Children.Add(atcRequestBox);
            atcRequestRow.Children.Add(atcRequestButton);
            leftPanel.Children.Add(atcRequestRow);
            leftPanel.Children.Add(atcStripsText);
            leftPanel.Children.Add(atcRadioText);

            leftPanel.Children.Add(phaseRow);
            leftPanel.Children.Add(controlRow);
            leftPanel.Children.Add(followCheckBox);
            leftPanel.Children.Add(zoomRow);

            // Static spawn test only: parked aircraft that stays put,
            // for lights/systems testing. The runway button spawns on
            // the runway in use selected above; this section does not
            // choose the departure runway for moving aircraft.
            var spawnTitle = new TextBlock
            {
                Text = "STATIC SPAWN TEST",
                FontSize = 12, FontWeight = FontWeights.Bold, Foreground = UiAccent,
                Margin = new Thickness(0, 14, 0, 6)
            };
            leftPanel.Children.Add(spawnTitle);
            if (runwayCombo.Items.Count > 0) runwayCombo.SelectedIndex = 0;
            leftPanel.Children.Add(runwayCombo);

            var spawnRow = new WrapPanel();
            var spawnStandButton = MakeButton("Stand");
            var spawnTaxiwayButton = MakeButton("Taxiway");
            var spawnRunwayButton = MakeButton("Runway");
            spawnStandButton.IsEnabled = spawnTaxiwayButton.IsEnabled =
                spawnRunwayButton.IsEnabled = false;
            spawnRow.Children.Add(spawnStandButton);
            spawnRow.Children.Add(spawnTaxiwayButton);
            spawnRow.Children.Add(spawnRunwayButton);
            leftPanel.Children.Add(spawnRow);

            var fleetTitle = new TextBlock
            {
                Text = "AIRCRAFT (select + delete)",
                FontSize = 12, FontWeight = FontWeights.Bold, Foreground = UiAccent,
                Margin = new Thickness(0, 10, 0, 6)
            };
            leftPanel.Children.Add(fleetTitle);
            var profileText = new TextBlock
            {
                Text = "Profile: select an aircraft",
                FontSize = 11, TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 8, 0, 6)
            };
            // fleetList itself is declared above the FSLTL catalog
            // (Test 177 CS0165 fix); handler + panel order unchanged.
            fleetList.SelectionChanged += (s2, e2) =>
            {
                if (fleetList.SelectedIndex >= 0)
                {
                    _selectedAircraft = fleetList.SelectedIndex;
                    RefreshProfile();
                    RedrawSelectedRoute();
                }
            };
            leftPanel.Children.Add(fleetList);
            var deleteAircraftButton = MakeButton("Delete selected");
            leftPanel.Children.Add(deleteAircraftButton);

            leftPanel.Children.Add(profileText);

            void RefreshProfile()
            {
                var m = _aircraftManager;
                if (m == null) { profileText.Text = "Profile: -"; return; }
                var pos = m.GetCurrentPosition();
                profileText.Text =
                    $"✈ {m.Callsign}  {m.RouteFrom} → {m.RouteTo}\n" +
                    (m.CurrentFlightPlan == null
                        ? ""
                        : $"Plan: {m.CurrentFlightPlan.Route}\n" +
                          $"Leg: {m.ActiveFlightPlanLeg}   " +
                          (m.CurrentFlightPlan.Kind == FlightPlanKind.LocalCircuit
                              ? $"Circuito {m.CurrentFlightPlan.CruiseAltitudeFt:F0} ft   "
                              : $"FL{m.CurrentFlightPlan.CruiseAltitudeFt / 100:F0}   ") +
                          $"EET {m.CurrentFlightPlan.EstimatedEnrouteTime:hh\\:mm}\n" +
                          (m.CurrentFlightPlan.Ofp == null
                              ? ""
                              : $"OFP: {m.CurrentFlightPlan.Ofp.Summary()}\n")) +
                    $"Stand: {m.OriginStand}   State: {m.GetState()}\n" +
                    $"{m.Profile.LoadSheet()}\n" +
                    $"Departure: {m.DepartureTime?.ToString("HH:mm") ?? "--:--"}   " +
                    $"Arrival: {m.ArrivalTime?.ToString("HH:mm") ?? "--:--"}\n" +
                    $"Speed: {m.GetSpeedKts():F0} kt   Alt: {m.GetAltitudeFt():F0} ft   " +
                    $"RA: {m.RadioAltitudeFt:F0} ft   Thr: {m.ThresholdElevationFt:F0} ft   " +
                    $"Cat {m.Profile.Type.ApproachCategory} EWH {m.Profile.Type.EyeToWheelHeightMeters:F1} m   " +
                    (m.TakeoffPerf == null
                        ? $"V1 - VR {m.Profile.RotationSpeedKts:F0} V2 {m.Profile.V2SpeedKts:F0} kt   "
                        : $"V1 {m.TakeoffPerf.V1Kts:F0} VR {m.TakeoffPerf.VrKts:F0} V2 {m.TakeoffPerf.V2Kts:F0} kt   ") +
                    $"Hdg: {m.GetHeading():F0}°";
            }

            // Lights test panel, EXT LT style: click cycles the light.
            // Most are OFF/ON; NAV, LOGO, CABIN and PANEL also have a
            // bright/max level, LANDING and TAXI/NOSE a third position.
            var lightsTitle = new TextBlock
            {
                Text = "LIGHTS TEST (click cycles)",
                FontSize = 12, FontWeight = FontWeights.Bold, Foreground = UiAccent,
                Margin = new Thickness(0, 14, 0, 6)
            };
            leftPanel.Children.Add(lightsTitle);

            var lightsPanel = new WrapPanel();
            foreach (var (label, light, levels) in new (string, AircraftManager.AircraftLight, string[])[]
            {
                ("NAV", AircraftManager.AircraftLight.Nav, new[] { "OFF", "1", "2" }),
                ("LOGO", AircraftManager.AircraftLight.Logo, new[] { "OFF", "1", "2" }),
                ("BEACON", AircraftManager.AircraftLight.Beacon, new[] { "OFF", "ON" }),
                ("STROBE", AircraftManager.AircraftLight.Strobe, new[] { "OFF", "AUTO", "ON" }),
                ("WING", AircraftManager.AircraftLight.Wing, new[] { "OFF", "ON" }),
                ("LANDING", AircraftManager.AircraftLight.Landing, new[] { "RETRACT", "OFF", "ON" }),
                ("TAXI/NOSE", AircraftManager.AircraftLight.Taxi, new[] { "OFF", "TAXI", "T.O." }),
                ("CABIN", AircraftManager.AircraftLight.Cabin, new[] { "OFF", "DIM", "BRIGHT" }),
                ("PANEL", AircraftManager.AircraftLight.Panel, new[] { "OFF", "DIM", "BRIGHT" }),
                ("RECOG", AircraftManager.AircraftLight.Recognition, new[] { "OFF", "ON" }),
            })
            {
                var level = 0;
                var button = new Button
                {
                    Content = $"{label}: {levels[0]}",
                    Width = 118, Height = 32,
                    Margin = new Thickness(0, 0, 6, 6)
                };
                var captured = light;
                var capturedLevels = levels;
                button.Click += (s2, e2) =>
                {
                    level = (level + 1) % capturedLevels.Length;
                    button.Content = $"{label}: {capturedLevels[level]}";
                    // 3-position switches: middle position is level 1
                    // except LANDING where RETRACT/OFF both mean off.
                    var value = captured == AircraftManager.AircraftLight.Landing
                        ? (level == 2 ? 1 : 0)
                        : level;
                    _aircraftManager?.SetLight(captured, value);
                };
                lightsPanel.Children.Add(button);
            }
            leftPanel.Children.Add(lightsPanel);

            // Wind menu: preset intervals (not fully custom), direction
            // slider like the sim weather panel. Applies at all
            // altitudes for now; later synced with the sim.
            var windTitle = new TextBlock
            {
                Text = "VIENTO / WIND",
                FontSize = 12, FontWeight = FontWeights.Bold, Foreground = UiAccent,
                Margin = new Thickness(0, 14, 0, 6)
            };
            leftPanel.Children.Add(windTitle);

            var windReadout = new TextBlock
            {
                Text = "Calma · 270° · 0 kt",
                FontSize = 11, Margin = new Thickness(0, 0, 0, 6)
            };
            leftPanel.Children.Add(windReadout);

            var windPresets = new (string Name, double Speed, double Gust)[]
            {
                ("Calma", 0, 0),
                ("Brisa 5G8", 5, 3),
                ("Moderado 12G18", 12, 6),
                ("Fuerte 20G30", 20, 10),
                ("Muy fuerte 28G42", 28, 14),
                ("Extremo 35G53", 35, 18),
            };
            var windPanel = new WrapPanel();
            foreach (var preset in windPresets)
            {
                var b = new Button
                {
                    Content = preset.Name, Width = 118, Height = 30,
                    Margin = new Thickness(0, 0, 6, 6)
                };
                var captured = preset;
                b.Click += (s2, e2) =>
                {
                    if (_aircraftManager == null) return;
                    foreach (var m in _fleet)
                    {
                        m.WindSpeedKt = captured.Speed;
                        m.WindGustKt = captured.Gust;
                    }
                    windReadout.Text =
                        $"{captured.Name} · {_aircraftManager.WindDirectionDeg:F0}° · " +
                        $"{captured.Speed:F0} kt rachas +{captured.Gust:F0}";
                    Log.Information("Wind preset {Name}: {Speed} kt gust +{Gust}",
                        captured.Name, captured.Speed, captured.Gust);
                };
                windPanel.Children.Add(b);
            }
            leftPanel.Children.Add(windPanel);

            var windDirLabel = new TextBlock
            {
                Text = "Dirección (desde): 270°",
                FontSize = 11, Margin = new Thickness(0, 4, 0, 2)
            };
            leftPanel.Children.Add(windDirLabel);
            var windDirSlider = new Slider
            {
                Minimum = 0, Maximum = 360, Value = 270,
                TickFrequency = 10, IsSnapToTickEnabled = true,
                Width = 340, Margin = new Thickness(0, 0, 0, 10)
            };
            windDirSlider.ValueChanged += (s2, e2) =>
            {
                windDirLabel.Text = $"Dirección (desde): {e2.NewValue:F0}°";
                foreach (var m in _fleet)
                    m.WindDirectionDeg = e2.NewValue;
            };
            leftPanel.Children.Add(windDirSlider);

            // Systems test panel: gear, flaps, spoilers, reverse.
            var systemsTitle = new TextBlock
            {
                Text = "SYSTEMS TEST",
                FontSize = 12, FontWeight = FontWeights.Bold, Foreground = UiAccent,
                Margin = new Thickness(0, 14, 0, 6)
            };
            leftPanel.Children.Add(systemsTitle);
            var systemsPanel = new WrapPanel();

            var gearLevel = 1;
            var gearButton = new Button { Content = "GEAR: DOWN", Width = 118, Height = 32, Margin = new Thickness(0, 0, 6, 6) };
            gearButton.Click += (s2, e2) =>
            {
                gearLevel = 1 - gearLevel;
                gearButton.Content = gearLevel == 1 ? "GEAR: DOWN" : "GEAR: UP";
                _aircraftManager?.SetGear(gearLevel == 1);
            };
            systemsPanel.Children.Add(gearButton);

            var flapLevel = 0;
            var flapButton = new Button { Content = "FLAPS: 0", Width = 118, Height = 32, Margin = new Thickness(0, 0, 6, 6) };
            flapButton.Click += (s2, e2) =>
            {
                flapLevel = (flapLevel + 1) % 5;
                flapButton.Content = $"FLAPS: {flapLevel}";
                _aircraftManager?.SetFlaps(flapLevel);
            };
            systemsPanel.Children.Add(flapButton);

            var spoilerLevel = 0;
            var spoilerButton = new Button { Content = "SPOILERS: OFF", Width = 118, Height = 32, Margin = new Thickness(0, 0, 6, 6) };
            spoilerButton.Click += (s2, e2) =>
            {
                spoilerLevel = (spoilerLevel + 1) % 3;
                spoilerButton.Content = spoilerLevel switch
                { 0 => "SPOILERS: OFF", 1 => "SPOILERS: HALF", _ => "SPOILERS: FULL" };
                _aircraftManager?.SetSpoilers(spoilerLevel);
            };
            systemsPanel.Children.Add(spoilerButton);

            var reverseButton = new Button { Content = "REVERSE THRUST", Width = 118, Height = 32, Margin = new Thickness(0, 0, 6, 6) };
            reverseButton.Click += (s2, e2) => _aircraftManager?.ToggleReverseThrust();
            systemsPanel.Children.Add(reverseButton);

            leftPanel.Children.Add(systemsPanel);

            // Test 162 (Jon): one button per GSX/native service,
            // apart at the very bottom of the test panel, to
            // check each vehicle appears complete, wheels turn
            // and its animation deploys. Click again = remove
            // that service; the red button despawns them all.
            var servicesTitle = new TextBlock
            {
                Text = "SERVICIOS GSX (uno a uno)",
                FontSize = 12, FontWeight = FontWeights.Bold,
                Foreground = UiAccent,
                Margin = new Thickness(0, 14, 0, 6)
            };
            leftPanel.Children.Add(servicesTitle);
            var servicesPanel = new WrapPanel();
            foreach (var (label, role) in new
                (string, GroundVehicleRole)[]
            {
                ("GPU", GroundVehicleRole.GroundPowerUnit),
                ("Chocks/conos", GroundVehicleRole.ChocksCones),
                ("Escaleras", GroundVehicleRole.BoardingStairs),
                ("Cobus", GroundVehicleRole.Cobus),
                ("Ambulift", GroundVehicleRole.Ambulift),
                ("Catering", GroundVehicleRole.Catering),
                ("Belt loader", GroundVehicleRole.BaggageLoader),
                ("Carros equipaje x3",
                    GroundVehicleRole.BaggageCart),
                ("ULD/carga x2", GroundVehicleRole.UldLoader),
                ("Fuel", GroundVehicleRole.FuelTruck),
                ("Lavatory", GroundVehicleRole.LavatoryTruck),
                ("Agua potable",
                    GroundVehicleRole.PotableWaterTruck),
                ("Limpieza", GroundVehicleRole.CleaningTruck),
                ("Deicing", GroundVehicleRole.DeicingTruck),
                ("ACU/PCA", GroundVehicleRole.AirConditioningUnit),
                ("ASU", GroundVehicleRole.AirStartUnit),
                ("Pushback", GroundVehicleRole.PushbackTug),
                ("Follow-me", GroundVehicleRole.FollowMe),
                ("Marshaller", GroundVehicleRole.Marshaller),
                ("Wingwalker", GroundVehicleRole.Wingwalker),
                ("Pasajero", GroundVehicleRole.Passenger),
                ("Agente rampa", GroundVehicleRole.RampAgent),
                ("Crew van", GroundVehicleRole.CrewVan),
            })
            {
                var b = new Button
                {
                    Content = label, Width = 118, Height = 32,
                    Margin = new Thickness(0, 0, 6, 6)
                };
                var capturedRole = role;
                var capturedLabel = label;
                b.Click += (s2, e2) =>
                {
                    if (_groundHandling == null) return;
                    var m = _aircraftManager;
                    var pos = m?.GetCurrentPosition()
                        ?? _userPosition;
                    if (pos == null)
                    {
                        statusText.Text +=
                            "\n\n🧪 Sin avión ni posición: " +
                            "spawnea un avión o entra en el sim.";
                        return;
                    }
                    var on = _groundHandling.ToggleServiceTest(
                        capturedRole, pos.Value.Lat,
                        pos.Value.Lon, m?.GetHeading() ?? 0,
                        _groundAltitudeFt);
                    b.Content = on
                        ? capturedLabel + " ✓" : capturedLabel;
                    statusText.Text += on
                        ? $"\n\n🧪 {capturedLabel}: spawneado a " +
                          "la derecha del avión, círculo lento " +
                          "+ animación; mira el log 🧪."
                        : $"\n\n🧪 {capturedLabel}: retirado.";
                };
                servicesPanel.Children.Add(b);
            }
            var despawnServicesButton = new Button
            {
                Content = "🗑 DESPAWNEAR SERVICIOS",
                Width = 242, Height = 34,
                Margin = new Thickness(0, 0, 6, 6)
            };
            despawnServicesButton.Click += (s2, e2) =>
            {
                _groundHandling?.ClearServiceTests();
                foreach (var child in servicesPanel.Children)
                    if (child is Button bb &&
                        bb.Content is string txt)
                        bb.Content = txt.Replace(" ✓", "");
                statusText.Text +=
                    "\n\n🧪 Servicios de prueba despawneados.";
            };
            servicesPanel.Children.Add(despawnServicesButton);
            leftPanel.Children.Add(servicesPanel);

            var leftScroll = new ScrollViewer
            {
                Content = leftPanel,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
            Grid.SetColumn(leftScroll, 0);
            mainGrid.Children.Add(leftScroll);

            var mapBorder = new Border
            {
                Background = UiBg,
                BorderBrush = UiBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Margin = new Thickness(10)
            };

            _mapCanvas = new Canvas
            {
                Background = new SolidColorBrush(Color.FromRgb(18, 20, 24)),
                ClipToBounds = true
            };
            _worldLayer = new Canvas();
            _mapCanvas.Children.Add(_worldLayer);

            // Screen-space overlays (legend + north): siblings of the
            // map canvas, so pan/zoom/follow never moves them and the
            // map mouse handlers stay exactly as they were.
            var mapHost = new Grid();
            mapHost.Children.Add(_mapCanvas);
            var legend = new Border
            {
                Background = new SolidColorBrush(
                    Color.FromArgb(205, 24, 26, 31)),
                BorderBrush = UiBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 7, 10, 7),
                Margin = new Thickness(10),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                IsHitTestVisible = false,
                Child = new TextBlock
                {
                    FontSize = 11,
                    Foreground = UiText,
                    Text = "— taxi   — line-up   — llegada\n" +
                           "● tu avión (azul)   ● seleccionado   ● TrafficBrain   ● otro tráfico"
                }
            };
            mapHost.Children.Add(legend);
            var north = new TextBlock
            {
                Text = "N ↑",
                FontSize = 13,
                FontWeight = FontWeights.Bold,
                Foreground = UiText,
                Margin = new Thickness(10),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                IsHitTestVisible = false
            };
            mapHost.Children.Add(north);
            mapBorder.Child = mapHost;
            Grid.SetColumn(mapBorder, 1);
            mainGrid.Children.Add(mapBorder);

            window.Content = mainGrid;
            AttachFinalShell(window, mainGrid, leftScroll, mapBorder, args,
                resetButton, stopButton, icaoBox, icaoButton, fleetList,
                followCheckBox);

            void SetPhaseButtonsEnabled(bool enabled)
            {
                // Spawn buttons stay enabled while aircraft are
                // moving: Jon spawns as many as he wants, of every
                // kind (gate, landing, taxi, takeoff, pattern), to
                // watch the logic cope.
                _ = enabled;
                patternButton.IsEnabled = true;
                landingGateButton.IsEnabled = true;
                taxiButton.IsEnabled = true;
                takeoffButton.IsEnabled = true;
                landingButton.IsEnabled = true;
                spawnStandButton.IsEnabled = true;
                spawnTaxiwayButton.IsEnabled = true;
                spawnRunwayButton.IsEnabled = true;
            }

            void EnsureDefinitionsRegistered()
            {
                if (_definitionsRegistered) return;
                _definitionsRegistered = true;
                _aircraftManager?.RegisterDataDefinitions();
            }

            var everConnected = false;
            void OnConnected()
            {
                EnsureDefinitionsRegistered();
                // Ask MSFS for the airport layout only after the
                // facility definition is registered; asking earlier
                // silently returns nothing and, with no database
                // fallback, leaves no map and no graph.
                if (_airportIdent.Length == 0)
                    _simConnect?.RequestNearbyAirports();
                else
                    _simConnect?.RequestAirportFacilityData(_airportIdent);
                // P0-1 reconnect: Jon may have restarted MSFS at a
                // different airport. Re-ask the nearby list so
                // auto-detect can move us; the layout request
                // above covers the same-airport case, and the
                // retry timer keeps asking until a graph exists.
                if (everConnected)
                    _simConnect?.RequestNearbyAirports();
                everConnected = true;
                // Test 199: BeginInvoke, never Invoke from the
                // SimConnect pump (a busy UI would stall the
                // visual-frame kinematics behind it).
                window.Dispatcher.BeginInvoke(() =>
                {
                    SetPhaseButtonsEnabled(true);
                    statusText.Text = statusText.Text.Replace(
                        "Waiting for SimConnect...",
                        "SimConnect connected! Select a phase to test.");
                });
            }

            // Ground layout straight from MSFS (Facility Data):
            // replaces the Little Navmap taxi graph with the sim's
            // own taxi points/paths/parkings/names, the graph real
            // taxi routing runs on, add-on scenery included.
            _simConnect.AirportListReceived += airports =>
            {
                _nearbyAirports = airports;
                TryAutoDetectAirport();
            };
            _simConnect.FlightPlanAirportReceived +=
                OnFlightPlanAirportReceived;
            _simConnect.FacilityLayoutReceived += layout =>
            {
                try
                {
                    ApplyFacilityLayout(layout);
                    if (_groundHandling != null &&
                        _airportIdent.Length >= 3)
                    {
                        _groundHandling.AirportIcao =
                            _airportIdent;
                        _simConnect.PrepareJetwayPlaceholders(
                            _airportIdent);
                    }
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Failed to apply facility layout");
                }
            };

            _simConnect.Connected += (s, e) =>
            {
                try { OnConnected(); }
                catch (Exception ex) { Log.Error(ex, "Failed to handle Connected event"); }
            };

            // P0-1: MSFS closed/crashed without closing
            // TrafficBrain. Everything tied to the dead session
            // is forgotten here (SimConnectClient already reset
            // its own definitions/objects/layout); what survives
            // is app-side intent: fleet managers (NotSpawned,
            // re-spawn manually), airport ident and settings.
            // Runs on the pump thread: state only, WPF via
            // Dispatcher.
            _simConnect.Disconnected += (s, e) =>
            {
                try
                {
                    _definitionsRegistered = false;
                    AircraftManager.ResetDefinitionsRegistered();
                    foreach (var m in _fleet.ToArray())
                        m.OnConnectionLost();
                    _groundHandling?.ClearAll();
                    _pendingStarts.Clear();
                    _completionAt = null;
                    _phaseRunning = false;
                    _phase = Phase.None;
                    _paused = false;
                    _occupiedParkingIds.Clear();
                    _standReservations.Clear();
                    // _fpAirportCache is UI-thread state since
                    // 198; cleared in the BeginInvoke below,
                    // not from the pump (Test 199).
                    lock (_simTraffic) _simTraffic.Clear();
                    // Layout invalidated: graph/runways/parkings
                    // are re-requested from the new session, so
                    // ApplyFacilityLayout's duplicate guard and
                    // the layout retry timer both work again.
                    _taxiGraph = null;
                    _runwayGraph = null;
                    _taxiNodes = null;
                    _taxiEdges = null;
                    _parkings = null;
                    _procedures = new();
                    _runwayEnds.Clear();
                    _runwayWidthM.Clear();
                    _activeRunway = null; _arrivalRunway = null; _departureRunway = null; _dependentRunways.Clear(); _runwayConfigKey = "";
                    _activeRunwayAirport = "";
                    _runwayCandidate = "";
                    _runwayConfigState = AtcRunwayConfigState.Active;
                    _proposedArrivalRunway = "";
                    _proposedDepartureRunway = "";
                    _nearbyAirports = null;
                    _simEnvReceived = false;
                    _userPosition = null;
                    Log.Warning(
                        "🔌 MSFS desconectado: flota a NotSpawned, " +
                        "layout invalidado; al reconectar se " +
                        "re-registra todo y se re-pide el aeropuerto");
                    window.Dispatcher.BeginInvoke(() =>
                    {
                        _fpAirportCache.Clear();
                        StopSiren();
                        SetPhaseButtonsEnabled(false);
                        ClearRoute();
                        foreach (var dot in _fleetMarkers.Values)
                            _worldLayer?.Children.Remove(dot);
                        _fleetMarkers.Clear();
                        foreach (var dot in _trafficMarkers.Values)
                            _worldLayer?.Children.Remove(dot);
                        _trafficMarkers.Clear();
                        catalogSpawned.Clear();
                        RefreshCatalogButtons();
                        statusText.Text =
                            "MSFS desconectado. Esperando reconexión…";
                    });
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Failed to handle Disconnected event");
                }
            };

            var connectionPollTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(100)
            };
            var pollAttempts = 0;
            connectionPollTimer.Tick += (s, e) =>
            {
                pollAttempts++;
                if (!_definitionsRegistered && _simConnect is { IsConnected: true })
                {
                    OnConnected();
                    connectionPollTimer.Stop();
                }
                if (pollAttempts >= 100)
                    connectionPollTimer.Stop();
            };
            connectionPollTimer.Start();

            // Keep asking for the layout until MSFS answers (the
            // scenery may still be loading when we connect).
            var layoutRetryTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(5)
            };
            layoutRetryTimer.Tick += (s, e) =>
            {
                if (_taxiGraph != null)
                {
                    // Keep ticking: a later manual airport load
                    // still needs its retries.
                    return;
                }
                if (_simConnect is { IsConnected: true })
                {
                    Log.Information(
                        "🏢 Facility layout not received yet, asking again");
                    if (_airportIdent.Length == 0)
                        _simConnect.RequestNearbyAirports();
                    else
                        _simConnect.RequestAirportFacilityData(
                            _airportIdent);
                }
            };
            layoutRetryTimer.Start();

            followCheckBox.Checked += (s, e) => _followAircraft = true;
            followCheckBox.Unchecked += (s, e) => _followAircraft = false;

            zoomInButton.Click += (s, e) => Zoom(1.6);
            zoomOutButton.Click += (s, e) => Zoom(1.0 / 1.6);

            void BeginPhase(Phase phase, string statusLine)
            {
                _phase = phase;
                _phaseRunning = true;
                _paused = false;
                _completionAt = null;
                stopButton.Content = "Pause";
                stopButton.IsEnabled = true;
                resetButton.IsEnabled = true;
                SetPhaseButtonsEnabled(true);
                statusText.Text += "\n\n" + statusLine;
            }

            void CompletePhase(string message, bool despawn)
            {
                if (!_phaseRunning) return;
                _phaseRunning = false;
                _phase = Phase.None;
                _completionAt = null;
                if (despawn) _aircraftManager?.Despawn();
                statusText.Text += "\n\n" + message;
                stopButton.IsEnabled = false;
                resetButton.IsEnabled = true;
                Log.Information("Phase complete: {Message}", message);
            }

            void ScheduleStart(Action start, double delaySeconds = 2.5,
                AircraftManager? manager = null)
            {
                _pendingStarts.Add((DateTime.UtcNow.AddSeconds(delaySeconds),
                    start, manager));
            }

            // Test 190 landing slot: spawn distance from ETA +
            // wake separation, not a 2.5 km counter increment
            // that put every follower inside wake minima and
            // manufactured go-arounds for all but the leader.
            double LandingSlotDistanceM(
                (string Name,double Lat,double Lon,double Heading,double Length,double ThrElevFt,double FarElevFt) rwy,
                AircraftInstance aircraft, double baseM)
            {
                static double WakeNm(char l, char fo) => (l, fo) switch
                {
                    ('J','H') => 6, ('J','M') => 7, ('J',_) => 8,
                    ('H','M') => 5, ('H','L') => 6, ('M','L') => 5,
                    _ => 3
                };
                var speedMs = Math.Max(55,
                    aircraft.ApproachSpeedKts + 12) * 0.514444;
                var requiredEtaSec = baseM / speedMs;
                var myWake = AircraftProfileCatalog
                    .GetOrDefault(aircraft.Type.IcaoType).WakeCategory;
                foreach (var o in _fleet)
                {
                    var st = o.GetState();
                    var pos = o.GetPosition();
                    var distM = PreparedTaxiGraph.DistanceMeters(
                        pos.Lat, pos.Lon, rwy.Lat, rwy.Lon);
                    var oWake = AircraftProfileCatalog
                        .GetOrDefault(o.Profile.Type.IcaoType)
                        .WakeCategory;
                    if (st is AircraftManager.AircraftState.FinalApproach
                            or AircraftManager.AircraftState.Final
                            or AircraftManager.AircraftState.Base
                            or AircraftManager.AircraftState.Downwind
                            or AircraftManager.AircraftState.GoAround
                            or AircraftManager.AircraftState.Landing
                            or AircraftManager.AircraftState.Rollout
                            or AircraftManager.AircraftState.RunwayExit)
                    {
                        var pathM = distM + st switch
                        {
                            AircraftManager.AircraftState.Downwind => 9000,
                            AircraftManager.AircraftState.Base => 4500,
                            AircraftManager.AircraftState.GoAround => 12000,
                            _ => 0
                        };
                        var leaderEta = pathM / Math.Max(55,
                            o.GetSpeedKts()) / 0.514444;
                        var wakeSec = WakeNm(oWake, myWake) * 1852.0
                            / speedMs;
                        requiredEtaSec = Math.Max(requiredEtaSec,
                            leaderEta + wakeSec + 10);
                    }
                    else if (st is AircraftManager.AircraftState.LineUp
                            or AircraftManager.AircraftState.Takeoff
                            or AircraftManager.AircraftState.TakingOff)
                    {
                        // Do not teleport into a protected
                        // departure gap (deadlock in Jon's log).
                        requiredEtaSec = Math.Max(requiredEtaSec,
                            115 + WakeNm(oWake, myWake) * 10);
                    }
                }
                return requiredEtaSec * speedMs;
            }

            void ReserveStand(AircraftManager owner, Parking? stand,
                bool atStand)
            {
                if (stand == null) return;
                _standReservations[stand.ParkingId] =
                    (owner, stand.Latitude, stand.Longitude, atStand, false);
                _occupiedParkingIds.Add(stand.ParkingId);
                // Test 202: every spawn at a stand carries its
                // real ParkingId + pose. GATE/TAXI/static only
                // reserved occupancy, so JETWAY TEST saw
                // parkingId=-1 / sin pose and fell back to the
                // ignored NonATC toggle (log 200600) even though
                // 40 placeholders had claimed gates.
                if (atStand)
                {
                    owner.StandParkingId = stand.ParkingId;
                    owner.ArrivalStandPose =
                        (stand.Latitude, stand.Longitude,
                         stand.Heading);
                    if (owner.OriginStand == "-")
                        owner.OriginStand =
                            StandAllocator.Describe(stand);
                }
            }

            // Free stands whose aircraft left, was deleted or was
            // despawned; adopt arrival reservations (made inside
            // AssignArrivalStand, which does not know the owner)
            // from the fleet. An arrival stand is held from
            // assignment until the aircraft has been at it and
            // leaves again, never freed just for being far away
            // while still taxiing in.
            void UpdateStandReservations()
            {
                foreach (var m in _fleet)
                {
                    var pid = m.ArrivalParkingId;
                    if (pid < 0 || _standReservations.ContainsKey(pid))
                        continue;
                    var stand = _parkings?.FirstOrDefault(
                        pk => pk.ParkingId == pid);
                    if (stand != null) ReserveStand(m, stand, false);
                }
                foreach (var (pid, res) in
                         _standReservations.ToArray())
                {
                    // NotSpawned alone is not "gone": Spawn() leaves
                    // the state NotSpawned until SimConnect creates
                    // the object, so a fresh reservation would free
                    // itself before the aircraft appears and the
                    // next spawn could stack on the same stand.
                    // Only a reservation whose aircraft was seen
                    // spawned and is NotSpawned again was despawned.
                    var state = res.Owner.GetState();
                    var seen = res.SeenSpawned ||
                        state != AircraftManager.AircraftState.NotSpawned;
                    var gone = !_fleet.Contains(res.Owner) ||
                        (seen && state ==
                            AircraftManager.AircraftState.NotSpawned);
                    var pos = res.Owner.GetCurrentPosition();
                    var dist = pos.HasValue
                        ? PreparedTaxiGraph.DistanceMeters(
                            res.Lat, res.Lon, pos.Value.Lat, pos.Value.Lon)
                        : double.NaN;
                    // An arrival only counts as at its stand once it
                    // has actually parked there: passing within
                    // 80 m on the way in must not arm the
                    // freed-when-it-leaves rule.
                    var parkedAtStand = dist <= 80 && state is
                        AircraftManager.AircraftState.Complete or
                        AircraftManager.AircraftState.Parked;
                    if (!gone && parkedAtStand && !res.AtStand)
                        _standReservations[pid] =
                            (res.Owner, res.Lat, res.Lon, true, seen);
                    else if (!gone && seen != res.SeenSpawned)
                        _standReservations[pid] =
                            (res.Owner, res.Lat, res.Lon, res.AtStand, seen);
                    else if (gone || (res.AtStand && dist > 80))
                    {
                        _standReservations.Remove(pid);
                        _occupiedParkingIds.Remove(pid);
                        Log.Information(
                            "Stand parking {ParkingId} freed ({Reason})",
                            pid, gone ? "aircraft gone" : "aircraft left");
                    }
                }
            }

            // ------------------------------------------- STATIC SPAWN
            AircraftManager? SpawnStatic(double lat, double lon,
                double heading, string where,
                AircraftInstance? profile = null,
                string? exactTitle = null,
                string[]? exactTitles = null,
                Action? onConfirmed = null,
                Action? onFailed = null)
            {
                if (_simConnect == null) return null;
                var manager = new AircraftManager(
                    loggerFactory.CreateLogger<AircraftManager>(), _simConnect,
                    _nextRequestOffset);
                _nextRequestOffset += 10;
                if (profile != null) manager.Profile = profile;
                manager.ExactSpawnTitle = exactTitle;
                manager.ExactSpawnTitles = exactTitles;
                if (onConfirmed != null)
                    manager.SpawnConfirmed += onConfirmed;
                if (onFailed != null)
                    manager.SpawnFailedFinal += onFailed;
                manager.Identity = _codeEngine.Reserve(manager.Profile.Type);
                manager.Callsign = manager.Identity.Callsign;
                Log.Information("🪪 Identidad {Identity}", manager.Identity.Summary);
                manager.SetGroundAltitudeFt(_groundAltitudeFt);
                manager.AutoTakeoffAfterTaxi = false;
                if (_fleet.Count > 0)
                {
                    manager.WindDirectionDeg = _fleet[0].WindDirectionDeg;
                    manager.WindSpeedKt = _fleet[0].WindSpeedKt;
                    manager.WindGustKt = _fleet[0].WindGustKt;
                }
                if (_simEnvReceived)
                {
                    manager.OutsideAirTempC = _simTemperatureC;
                    manager.QnhHpa = _simQnhHpa;
                }
                manager.RegisterDataDefinitions();
                _fleet.Add(manager);
                _selectedAircraft = _fleet.Count - 1;
                fleetList.Items.Add(manager.Callsign);
                fleetList.SelectedIndex = _selectedAircraft;
                CentreMapOn(lat, lon, pixelsPerMeter: 0.15);
                manager.SpawnAtParking(lat, lon, heading);
                statusText.Text += $"\n\n{manager.Callsign} spawned: {where}. " +
                                   "It stays parked; test lights/systems.";
                resetButton.IsEnabled = true;
                return manager;
            }

            // One removal path for Delete selected and for a
            // catalog toggle-off: despawn, map marker/label,
            // identity release, fleet/list and catalog state
            // can never drift apart.
            void RemoveFleetManager(AircraftManager manager,
                string reason)
            {
                var idx = _fleet.IndexOf(manager);
                if (idx < 0) return;
                manager.Despawn();
                if (_fleetMarkers.TryGetValue(manager, out var dot))
                {
                    _worldLayer?.Children.Remove(dot);
                    _fleetMarkers.Remove(manager);
                }
                if (_iconLabels.TryGetValue(manager, out var lbl))
                {
                    _worldLayer?.Children.Remove(lbl);
                    _iconLabels.Remove(manager);
                }
                foreach (var key in catalogSpawned
                             .Where(kv => kv.Value == manager)
                             .Select(kv => kv.Key).ToList())
                {
                    catalogSpawned.Remove(key);
                    catalogPending.Remove(key);
                }
                statusText.Text +=
                    $"\n\n{manager.Callsign} despawneado ({reason}).";
                Log.Information(
                    "🗑 {Callsign} despawneado ({Reason})",
                    manager.Callsign, reason);
                _codeEngine.Release(manager.Identity);
                _fleet.RemoveAt(idx);
                if (idx < fleetList.Items.Count)
                    fleetList.Items.RemoveAt(idx);
                _selectedAircraft = Math.Max(0,
                    Math.Min(idx, _fleet.Count - 1));
                if (_fleet.Count > 0)
                    fleetList.SelectedIndex = _selectedAircraft;
                RefreshCatalogButtons();
            }

            // Test 176 FSLTL catalog toggle. Spawn parked at
            // the best compatible free stand (role + wingspan
            // + radius via StandAllocator), never on Jon's own
            // stand and never on a fresh external-traffic
            // position. Exact FSLTL title only.
            void ToggleCatalogSpawn(string key, string type,
                string? airline)
            {
                if (catalogSpawned.TryGetValue(key, out var existing))
                {
                    RemoveFleetManager(existing, "catálogo FSLTL");
                    return;
                }
                var titles = FsltlCatalog.IndexLoaded
                    ? FsltlCatalog.ResolveTitles(type, airline)
                    : new[] { FsltlCatalog.Title(type, airline) };
                if (titles.Length == 0)
                {
                    catalogStatus.Text =
                        $"{type}" +
                        (airline == null ? "" : $" · {airline}") +
                        " no está instalado en tu FSLTL; " +
                        "no se marca ni se sustituye por otro.";
                    Log.Warning(
                        "✈ FSLTL {Type} {Airline}: sin título " +
                        "real instalado", type, airline ?? "-");
                    return;
                }
                var title = titles[0];
                if (_parkings == null || _taxiGraph == null)
                {
                    catalogStatus.Text =
                        "Espera al layout del aeropuerto para " +
                        $"spawnear {title}.";
                    statusText.Text +=
                        $"\n\n✈ {title}: espera al layout MSFS.";
                    return;
                }
                var instance = FsltlCatalog.Instance(type, airline);
                bool StandBlocked(Parking stand)
                {
                    if (_userPosition is { } user &&
                        PreparedTaxiGraph.DistanceMeters(
                            user.Lat, user.Lon,
                            stand.Latitude, stand.Longitude) < 60)
                        return true;
                    lock (_simTraffic)
                        return _simTraffic.Values.Any(t =>
                            t.Info.OnGround &&
                            (DateTime.UtcNow - t.Seen)
                                .TotalSeconds < 15 &&
                            PreparedTaxiGraph.DistanceMeters(
                                t.Info.Latitude, t.Info.Longitude,
                                stand.Latitude,
                                stand.Longitude) < 60);
                }
                Parking? chosen = null;
                TaxiNode? node = null;
                foreach (var stand in StandAllocator.RankedStands(
                             _parkings, instance,
                             _occupiedParkingIds))
                {
                    if (StandBlocked(stand)) continue;
                    node = _taxiGraph.Nodes.FirstOrDefault(
                        n => n.ParkingId == stand.ParkingId);
                    if (node == null) continue;
                    chosen = stand;
                    break;
                }
                if (chosen == null || node == null)
                {
                    // Test 179: heavies (A359/A388/B747) were
                    // vetoed by stand radius/kind at many
                    // airports and never spawned. This is a
                    // test catalog: fall back to the largest
                    // free stand, warned in log/status, rather
                    // than silently not spawning.
                    foreach (var stand in _parkings
                                 .Where(st => !_occupiedParkingIds
                                     .Contains(st.ParkingId))
                                 .OrderByDescending(st =>
                                     st.Radius ?? 0))
                    {
                        if (StandBlocked(stand)) continue;
                        node = _taxiGraph.Nodes.FirstOrDefault(
                            n => n.ParkingId == stand.ParkingId);
                        if (node == null) continue;
                        chosen = stand;
                        break;
                    }
                    if (chosen != null)
                        Log.Warning(
                            "✈ FSLTL {Title}: sin stand compatible " +
                            "para {Type}; uso el stand libre más " +
                            "grande {Stand} (test)",
                            title, type,
                            StandAllocator.Describe(chosen));
                }
                if (chosen == null || node == null)
                {
                    catalogStatus.Text =
                        $"Sin ningún stand libre para {type} " +
                        "en este aeropuerto.";
                    Log.Warning(
                        "✈ FSLTL {Title}: sin stand libre",
                        title);
                    return;
                }
                catalogPending.Add(key);
                RefreshCatalogButtons();
                AircraftManager? spawned = null;
                spawned = SpawnStatic(node.Latitude,
                    node.Longitude, chosen.Heading,
                    $"FSLTL {title} en stand " +
                    StandAllocator.Describe(chosen),
                    instance, title, titles,
                    onConfirmed: () =>
                        System.Windows.Application.Current
                            ?.Dispatcher?.BeginInvoke(() =>
                        {
                            catalogPending.Remove(key);
                            if (spawned != null)
                                catalogSpawned[key] = spawned;
                            RefreshCatalogButtons();
                            catalogStatus.Text =
                                $"✓ {title} creado en " +
                                $"{spawned?.OriginStand}. Clic " +
                                "otra vez para despawnear.";
                        }),
                    onFailed: () =>
                        System.Windows.Application.Current
                            ?.Dispatcher?.BeginInvoke(() =>
                        {
                            catalogPending.Remove(key);
                            catalogStatus.Text =
                                $"✗ {title} no se pudo crear " +
                                "(ver log); no queda marcado.";
                            if (spawned != null)
                                RemoveFleetManager(spawned,
                                    "FSLTL create falló");
                            RefreshCatalogButtons();
                        }));
                if (spawned == null)
                {
                    catalogPending.Remove(key);
                    RefreshCatalogButtons();
                    return;
                }
                spawned.OriginStand = StandNameOf(chosen);
                spawned.StandParkingId = chosen.ParkingId;
                spawned.ArrivalStandPose =
                    (chosen.Latitude, chosen.Longitude,
                     chosen.Heading);
                ReserveStand(spawned, chosen, atStand: true);
                RefreshCatalogButtons();
                catalogStatus.Text =
                    $"⏳ Creando {title} en " +
                    $"{spawned.OriginStand}… el ✓ sale solo " +
                    "cuando MSFS confirma el objeto.";
                Log.Information(
                    "✈ FSLTL catálogo {Title} {Callsign} stand {Stand}",
                    title, spawned.Callsign, spawned.OriginStand);
            }

            deleteAircraftButton.Click += (s, e) =>
            {
                var idx = fleetList.SelectedIndex;
                if (idx < 0 || idx >= _fleet.Count) return;
                RemoveFleetManager(_fleet[idx], "Delete selected");
            };

            spawnStandButton.Click += (s, e) =>
            {
                var ranked = _parkings == null
                    ? new List<Parking>()
                    : StandAllocator.RankedStands(
                        _parkings, AircraftInstance.DefaultA320);
                var stand = ranked.FirstOrDefault(
                    st => !_occupiedParkingIds.Contains(st.ParkingId));
                var node = stand == null
                    ? _taxiGraph?.Nodes.FirstOrDefault(n => n.ParkingId.HasValue)
                    : _taxiGraph?.Nodes.FirstOrDefault(
                        n => n.ParkingId == stand.ParkingId);
                if (stand == null && node?.ParkingId is { } nodePid)
                    stand = _parkings?.FirstOrDefault(
                        pk => pk.ParkingId == nodePid);
                if (node != null && stand == null &&
                    node.ParkingId.HasValue &&
                    _occupiedParkingIds.Contains(node.ParkingId.Value))
                {
                    statusText.Text +=
                        "\n\nNo free compatible stand for static spawn.";
                    return;
                }
                if (node != null)
                {
                    var spawned = SpawnStatic(node.Latitude, node.Longitude,
                        stand?.Heading ?? 90,
                        stand == null ? $"stand {node.NodeId}"
                                      : $"stand {StandAllocator.Describe(stand)}");
                    if (spawned != null) ReserveStand(spawned, stand, true);
                }
            };

            spawnTaxiwayButton.Click += (s, e) =>
            {
                var node = _taxiGraph?.Nodes.FirstOrDefault(n => n.NodeType == "N")
                           ?? _taxiGraph?.Nodes.FirstOrDefault();
                if (node != null)
                    SpawnStatic(node.Latitude, node.Longitude, 90, $"taxiway {node.NodeId}");
            };

            spawnRunwayButton.Click += (s, e) =>
            {
                var idx = Math.Max(0, runwayCombo.SelectedIndex);
                if (idx >= _runwayEnds.Count) return;
                var rwy = _runwayEnds[idx];
                var (lat, lon) = OffsetMeters(rwy.Lat, rwy.Lon, rwy.Heading, 60);
                _aircraftManager?.SetRunwayAxis(rwy.Lat, rwy.Lon, rwy.Heading, rwy.Length, rwy.ThrElevFt, rwy.FarElevFt);
                SpawnStatic(lat, lon, rwy.Heading, $"runway {rwy.Name} start");
            };

            // --------------------------------------------- GATE TO GATE
            void Click(Button b) => b.RaiseEvent(
                new RoutedEventArgs(Button.ClickEvent));
            sit1Button.Click += (s, e) =>
            {
                // Two departures: second must hold for the first.
                Click(patternButton);
                ScheduleStart(() => Click(patternButton), 20);
            };
            sit2Button.Click += (s, e) =>
            {
                // Departure + arrival: no takeoff with arrival close.
                Click(patternButton);
                ScheduleStart(() => Click(landingGateButton), 30);
            };
            sit3Button.Click += (s, e) =>
            {
                // Two taxiing out: follower keeps distance / stops.
                Click(patternButton);
                ScheduleStart(() => Click(patternButton), 45);
            };
            // Any installed FSLTL type/airline can fly the
            // operational tests now, not only A20N/Generic.
            // Candidates that do not fit this runway/wind/stands
            // are rejected before identity/title are reserved.
            FsltlCatalog.OperationalChoice? ChooseFlight(
                double sectorKm, bool landing = false,
                bool needsStand = true)
            {
                // Foto pura de la cabecera activa: evaluar
                // candidatos NUNCA cambia la configuración ni
                // manda go-around a tráfico real (auditoría 185).
                if (!_activeRunway.HasValue && _runwayEnds.Count > 0)
                    SelectRunwayInUse(new AircraftInstance(
                        AircraftTypeProfile.A320Neo,
                        FlightLoad.Random(
                            AircraftTypeProfile.A320Neo,
                            new Random(), sectorKm)));
                var rwySnap = _activeRunway;
                var choice = FsltlCatalog.ChooseOperational(
                    new Random(), sectorKm, inst =>
                    {
                        if (!rwySnap.HasValue) return false;
                        var rwy = rwySnap.Value;
                        var lengthM = rwy.Length > 6000
                            ? rwy.Length * 0.3048 : rwy.Length;
                        var required = (landing
                            ? inst.RequiredLandingDistanceMeters
                            : inst.RequiredTakeoffDistanceMeters)
                            * 1.15;
                        if (lengthM < required) return false;
                        var windDir = _simEnvReceived
                            ? _simWindDirectionDeg : 270;
                        var windKt = _simEnvReceived
                            ? _simWindVelocityKt : 0;
                        var rel = (windDir - rwy.Heading) *
                                  Math.PI / 180.0;
                        if (-windKt * Math.Cos(rel) >
                                inst.Type.MaxTailwindKts ||
                            Math.Abs(windKt * Math.Sin(rel)) >
                                inst.Type.MaxCrosswindKts)
                            return false;
                        return !needsStand || _parkings == null ||
                            StandAllocator.RankedStands(
                                _parkings, inst,
                                _occupiedParkingIds).Any();
                    },
                    // Test 187 (Jon): país + tamaño del
                    // aeropuerto mandan en tipo/aerolínea,
                    // ponderados con su airlinetypes.json.
                    airportIcao: _airportIdent,
                    parkingCount: _parkings?.Count ?? 0,
                    longestRunwayM: _runwayEnds.Count == 0 ? 0
                        : _runwayEnds.Max(r => r.Length > 6000
                            ? r.Length * 0.3048 : r.Length));
                if (choice != null)
                {
                    Log.Information(
                        "✈ Vuelo operacional {Type}/{Airline} " +
                        "en {Icao} ({Country}/{Size}, {Stands} " +
                        "stands) título {Title}: {Sheet}",
                        choice.Type, choice.Airline,
                        _airportIdent,
                        FsltlCatalog.AirportCountry(_airportIdent),
                        FsltlCatalog.SizeOf(
                            _parkings?.Count ?? 0,
                            _runwayEnds.Count == 0 ? 0
                                : _runwayEnds.Max(r =>
                                    r.Length > 6000
                                        ? r.Length * 0.3048
                                        : r.Length)),
                        _parkings?.Count ?? 0,
                        choice.Titles[0],
                        choice.Instance.LoadSheet());
                    return choice;
                }
                // Sin índice FSLTL escaneado o sin candidato que
                // quepa: no se inventa avión/título. El caller
                // lo dice y no spawnea.
                Log.Warning("✈ Sin vuelo operacional: índice " +
                    "FSLTL no escaneado o ningún tipo cabe en " +
                    "pista/viento/stands de este aeropuerto.");
                statusText.Text += "\n\n✈ Sin avión FSLTL " +
                    "compatible (índice sin escanear o ninguno " +
                    "cabe en pista/viento/stand). No spawneo " +
                    "un sustituto inventado.";
                return null;
            }

            AircraftManager NewFleetManager(
                FsltlCatalog.OperationalChoice? choice = null)
            {
                var manager = new AircraftManager(
                    loggerFactory.CreateLogger<AircraftManager>(),
                    _simConnect, _nextRequestOffset);
                _nextRequestOffset += 10;
                if (choice != null)
                {
                    manager.Profile = choice.Instance;
                    manager.ExactSpawnTitles = choice.Titles;
                    manager.ExactSpawnTitle = choice.Titles[0];
                }
                manager.Identity = _codeEngine.Reserve(manager.Profile.Type);
                manager.Callsign = manager.Identity.Callsign;
                Log.Information("🪪 Identidad {Identity}", manager.Identity.Summary);
                manager.SetGroundAltitudeFt(_groundAltitudeFt);
                if (_fleet.Count > 0)
                {
                    manager.WindDirectionDeg = _fleet[0].WindDirectionDeg;
                    manager.WindSpeedKt = _fleet[0].WindSpeedKt;
                    manager.WindGustKt = _fleet[0].WindGustKt;
                }
                manager.RegisterDataDefinitions();
                _fleet.Add(manager);
                _selectedAircraft = _fleet.Count - 1;
                fleetList.Items.Add(manager.Callsign);
                fleetList.SelectedIndex = _selectedAircraft;
                return manager;
            }

            patternButton.Click += (s, e) =>
            {
                if (_taxiGraph == null || _aircraftManager == null) return;
                if (_runwayEnds.Count == 0) return;
                // New cycle, new occupancy: without this, stands
                // reserved by earlier GATE->GATE runs stayed occupied
                // forever and the allocator ran out of gates.
                // This flight's aircraft and load: every GATE->GATE
                // weighs different, so VR, VAPP, acceleration, climb
                // and gust response differ too.
                var choice = ChooseFlight(300);
                if (choice == null) return;
                var aircraft = choice.Instance;
                Log.Information("🧾 Load sheet: {Sheet}", aircraft.LoadSheet());
                // Runway in use chosen by the airport, not the user:
                // wind into the nose, crosswind/tailwind within the
                // type limits, length enough at this weight.
                // Stand and runway chosen together, like a real
                // airport: every runway end that wind/limits/length
                // allow gets its best taxi route, and the coherent
                // one wins (no runway crossings, shortest taxi).
                // Choosing the runway by wind alone sent the taxi
                // across the transverse runway from the far stands.
                (List<TaxiNode> Path, TaxiNode Start, TaxiNode End,
                    Parking? Stand)? route = null;
                // Single active configuration (Test 131): only the
                // runway in use is evaluated. The old joint-scoring
                // loop over a one-element array (and a second
                // SelectRunwayInUse call) was dead structure
                // (Test 146); scoring/log kept for diagnosis.
                var candidate = SelectRunwayInUse(aircraft);
                var rwySel = candidate;
                var windFrom = _aircraftManager?.WindDirectionDeg ?? 270;
                var windKt = _aircraftManager?.WindSpeedKt ?? 0;
                var rel = (windFrom - candidate.Heading) *
                          Math.PI / 180.0;
                var head = windKt * Math.Cos(rel);
                var cross = Math.Abs(windKt * Math.Sin(rel));
                if (-head <= aircraft.Type.MaxTailwindKts &&
                    cross <= aircraft.Type.MaxCrosswindKts &&
                    candidate.Length >=
                        aircraft.RequiredTakeoffDistanceMeters)
                {
                    var candidateRoute = FindTestTaxiRoute(
                        _taxiGraph, aircraft, candidate.Lat,
                        candidate.Lon, candidate.Heading,
                        runwayLengthM: candidate.Length);
                    if (candidateRoute != null)
                    {
                        // Score the FULL route the aircraft will
                        // drive: stand -> holding -> runway entry
                        // -> centreline. Crossings stay on the taxi
                        // part: the entry legitimately touches the
                        // centreline.
                        var fullPath = AppendRunwayEntry(
                            candidateRoute.Value.Path,
                            candidateRoute.Value.End, candidate,
                            aircraft);
                        var crossings = CountRunwayCrossings(
                            candidateRoute.Value.Path);
                        var turnPenalty =
                            RouteTurnPenaltyMeters(fullPath);
                        var jointScore = crossings * 4000.0 +
                            turnPenalty +
                            PathLengthMeters(fullPath) +
                            Math.Max(0.0, -head) * 150.0 +
                            cross * 20.0;
                        Log.Information(
                            "🛫 Candidate RWY {Designator}: crossings " +
                            "{Crossings}, taxi {Length:F0} m, turns " +
                            "{Turns:F0} m, headwind " +
                            "{Head:F0} kt, score {Score:F0}",
                            RunwayDesignator(candidate), crossings,
                            PathLengthMeters(fullPath), turnPenalty,
                            head, jointScore);
                        route = (fullPath,
                                 candidateRoute.Value.Start,
                                 candidateRoute.Value.End,
                                 candidateRoute.Value.Stand);
                    }
                }
                LogRunwaySuitability(rwySel, aircraft);
                if (route == null)
                {
                    statusText.Text += "\n\nNo route/runway for GATE→GATE.";
                    return;
                }
                var (path, startNode, endNode, stand) = route.Value;
                var rwy = rwySel;
                // path already includes the runway entry and the
                // centreline point from AppendRunwayEntry above.
                var heading = Bearing(path[0].Latitude, path[0].Longitude,
                                      path[Math.Min(2, path.Count - 1)].Latitude,
                                      path[Math.Min(2, path.Count - 1)].Longitude);
                var m = NewFleetManager(choice);
                m.FullPattern = true;
                ReserveStand(m, stand, atStand: true);
                m.RunwayExitProvider = (lat, lon, heading) =>
                    FindRunwayExitRoute(lat, lon, heading, aircraft);
                m.StandRouteProvider = (lat, lon) =>
                    AssignArrivalStand(lat, lon, aircraft);
                m.ArrivalReplanProvider =
                    (lat, lon, heading, remaining, parkingId) =>
                        ReplanArrivalRoute(lat, lon, heading,
                            remaining, parkingId, aircraft);
                m.OriginStand = stand == null
                    ? startNode.NodeId
                    : StandAllocator.Describe(stand);
                // Flight plan for this flight: local circuit from the
                // selected runway back to the same runway, built only
                // from DB airport/runway data. Climb/Cruise follow its
                // legs (DEP01 -> XWIND -> DWIND) and hand over to the
                // approach states; taxi/takeoff/landing are unchanged.
                var planAirport = new FlightPlanAirport(
                    _airportIdent,
                    _originLat,
                    _originLon,
                    _groundAltitudeFt);
                var planRunway = new FlightPlanRunway(
                    RunwayDesignator(rwy),
                    rwy.Lat, rwy.Lon, rwy.Heading, rwy.Length,
                    rwy.ThrElevFt, rwy.FarElevFt);
                var arrRwy = _arrivalRunway ?? rwy;
                var planArrivalRunway = new FlightPlanRunway(
                    RunwayDesignator(arrRwy),
                    arrRwy.Lat, arrRwy.Lon, arrRwy.Heading, arrRwy.Length,
                    arrRwy.ThrElevFt, arrRwy.FarElevFt);
                // Real SID from the sim for this runway, when the
                // airport publishes one.
                // Test 193: compose runway+common+enroute
                // branches with published restrictions, least
                // detour from the airport (local circuit).
                var composedSid = ComposeProcedure(
                    _procedures, isDeparture: true,
                    RunwayDesignator(rwy), _originLat, _originLon);
                var sidLegs = composedSid?.Legs.Where(l =>
                    PreparedTaxiGraph.DistanceMeters(
                        l.Latitude, l.Longitude,
                        _originLat, _originLon) < 10000).ToList();
                if (composedSid != null && sidLegs != null &&
                    sidLegs.Count < composedSid.Value.Legs.Count)
                    sidLegs = null;
                var sidPlan = composedSid == null ||
                    sidLegs == null || sidLegs.Count < 2
                    ? null : new ProcedurePlan(
                        composedSid.Value.Name,
                        sidLegs.Select(ToProcedureLeg).ToList());
                if (sidPlan != null)
                    Log.Information("🧭 Flying real SID {Sid} RWY {Rwy}",
                        sidPlan.Name, RunwayDesignator(rwy));
                // Plan for this aircraft at this load, not the
                // generic A320 default: speeds, weights, seats
                // and climb gradient in the plan/OFP/guidance
                // follow the instance that is about to fly.
                var flightPlan = FlightPlanEngine.Create(
                    new FlightPlanRequest(
                        planAirport, planAirport, planRunway, planArrivalRunway,
                        Performance:
                            AircraftPerformanceProfile.FromInstance(
                                aircraft),
                        PayloadKg: aircraft.Load.PayloadKg,
                        Passengers: aircraft.Load.Passengers,
                        DepartureProcedure: sidPlan));
                m.SetFlightPlan(flightPlan);
                m.DepartureTime = DateTime.Now;
                m.ArrivalTime = DateTime.Now +
                    flightPlan.EstimatedEnrouteTime +
                    TimeSpan.FromMinutes(15);
                // `path` may already carry a runway entry from
                // AppendRunwayEntry (kept for scoring): the aircraft
                // is driven only to the hold-short, and the entry
                // lives in the line-up route, driven in LineUp state
                // once the runway is free. Before Test 116 the yellow
                // line was only drawn and UpdateLineUp drove its own
                // straight chord to threshold + 60 m.
                var holdIdx = path.FindIndex(
                    n => n.NodeId == endNode.NodeId);
                var taxiPath = holdIdx >= 0
                    ? path.GetRange(0, holdIdx + 1) : path;
                var lineUp = BuildLineUpRoute(taxiPath, rwy, aircraft);
                Log.Information(
                    "🟨 Line-up {Mode} ({Reason}): requerido {Req:F0} m, " +
                    "directo {Dir:F0} m, completo {Full:F0} m, {Count} nodos",
                    lineUp.Decision.Backtrack ? "BACKTRACK" : "DIRECTO",
                    lineUp.Decision.Reason, lineUp.Decision.RequiredM,
                    lineUp.Decision.DirectM, lineUp.Decision.FullM,
                    lineUp.Route.Count);
                m.SetTaxiPath(taxiPath);
                m.SetLineUpPath(lineUp.Route);
                m.SetRunwayAxis(rwy.Lat, rwy.Lon, rwy.Heading, rwy.Length, rwy.ThrElevFt, rwy.FarElevFt);
                m.AssignedRunway = RunwayDesignator(rwy);
                DrawRoute(taxiPath);
                DrawLineUp(lineUp.Route);
                DrawFlightPlan(flightPlan);
                CentreMapOn(path[0].Latitude, path[0].Longitude, pixelsPerMeter: 0.08);
                m.SpawnAtParking(path[0].Latitude, path[0].Longitude,
                    stand?.Heading ?? heading);
                BeginPhase(Phase.Pattern,
                    $"GATE→GATE: stand {m.OriginStand} → taxi via {string.Join(", ", _taxiGraph.RouteTaxiwayNames(taxiPath))} → RWY {RunwayDesignator(rwy)} → circuit → land → stand\n" +
                    $"Flight plan: {flightPlan.Summary()}\n" +
                    $"OFP navlog: {string.Join(" | ", flightPlan.Ofp!.NavLog.Select(n => $"{n.Fix} {n.Stage} {n.AltitudeFt:F0}ft {n.TrueAirspeedKts:F0}kt"))}");
                ScheduleStart(() => m.StartTaxiOut(), manager: m);
                RefreshProfile();
            };


            // ------------------------------------------------------ TAXI
            taxiButton.Click += (s, e) =>
            {
                if (_taxiGraph == null || _aircraftManager == null) return;

                var choice = ChooseFlight(300);
                if (choice == null) return;
                var aircraft = choice.Instance;
                Log.Information("🧾 Load sheet: {Sheet}", aircraft.LoadSheet());
                var taxiRwy = SelectRunwayInUse(aircraft);
                var route = FindTestTaxiRoute(_taxiGraph, aircraft, taxiRwy.Lat, taxiRwy.Lon, taxiRwy.Heading, runwayLengthM: taxiRwy.Length);
                if (route == null)
                {
                    statusText.Text += "\n\nNo parking -> hold-short route found. " +
                                       "Check the taxi graph diagnostics in the log.";
                    return;
                }

                var (path, startNode, endNode, stand) = route.Value;
                var heading = Bearing(path[0].Latitude, path[0].Longitude,
                                      path[Math.Min(2, path.Count - 1)].Latitude,
                                      path[Math.Min(2, path.Count - 1)].Longitude);

                Log.Information("TAXI: {Start} ({StartType}) -> {End} ({EndType}), {Count} nodes",
                    startNode.NodeId, startNode.NodeType, endNode.NodeId, endNode.NodeType, path.Count);

                var m = NewFleetManager(choice);
                ReserveStand(m, stand, atStand: true);
                m.OriginStand = stand == null
                    ? startNode.NodeId
                    : StandAllocator.Describe(stand);
                m.SetTaxiPath(path);
                DrawRoute(path);
                CentreMapOn(path[0].Latitude, path[0].Longitude, pixelsPerMeter: 0.15);
                m.SpawnAtParking(path[0].Latitude, path[0].Longitude,
                    stand?.Heading ?? heading);

                BeginPhase(Phase.Taxi,
                    $"TAXI Phase: {m.Callsign} {startNode.NodeId} -> {endNode.NodeId} ({path.Count} nodes, orange route)");
                ScheduleStart(() => m.StartTaxiOut(), manager: m);
            };

            // --------------------------------------------------- TAKEOFF
            takeoffButton.Click += (s, e) =>
            {
                if (_aircraftManager == null) return;

                if (_runwayEnds.Count == 0)
                {
                    statusText.Text += "\n\nNo runways from MSFS yet; wait for the facility layout.";
                    return;
                }

                var choice = ChooseFlight(600, needsStand: false);
                if (choice == null) return;
                var rwy = SelectRunwayInUse(choice.Instance);
                // Queue the spawn itself while the runway is busy:
                // spawning first and holding meant the second
                // aircraft sat ON the threshold, stacked on the
                // first / in the way of a landing one (Parked is
                // invisible to RunwayBusy).
                bool RunwayOccupied() => _fleet.Any(o =>
                    o.GetState() is
                        AircraftManager.AircraftState.TakingOff or
                        AircraftManager.AircraftState.Takeoff or
                        AircraftManager.AircraftState.LineUp or
                        AircraftManager.AircraftState.Rollout or
                        AircraftManager.AircraftState.RunwayExit or
                        AircraftManager.AircraftState.Landing ||
                    (o.GetState() is
                        AircraftManager.AircraftState.FinalApproach or
                        AircraftManager.AircraftState.Final or
                        AircraftManager.AircraftState.Base ||
                     (o.GetState() is
                        AircraftManager.AircraftState.NotSpawned or
                        AircraftManager.AircraftState.Airborne) &&
                     o.GetAltitudeFt() > _groundAltitudeFt + 500) &&
                    PreparedTaxiGraph.DistanceMeters(
                        rwy.Lat, rwy.Lon,
                        o.GetPosition().Lat, o.GetPosition().Lon) < 8000);
                if (RunwayOccupied())
                {
                    statusText.Text += "\n\nTAKEOFF queued: runway busy, " +
                        "spawning when clear.";
                    ScheduleStart(() => Click(takeoffButton), 5);
                    return;
                }
                // Spawn 60 m inside the physical runway end, on the centreline.
                var (spawnLat, spawnLon) = OffsetMeters(rwy.Lat, rwy.Lon, rwy.Heading, 60);

                Log.Information("TAKEOFF: runway {Name}, spawn {Lat:F6}, {Lon:F6}, hdg {Hdg:F1}",
                    rwy.Name, spawnLat, spawnLon, rwy.Heading);

                var m = NewFleetManager(choice);
                m.SetRunwayAxis(rwy.Lat, rwy.Lon, rwy.Heading, rwy.Length, rwy.ThrElevFt, rwy.FarElevFt);
                m.AssignedRunway = RunwayDesignator(rwy);
                CentreMapOn(spawnLat, spawnLon, pixelsPerMeter: 0.08);
                m.SpawnAtParking(spawnLat, spawnLon, rwy.Heading);

                BeginPhase(Phase.Takeoff,
                    $"TAKEOFF Phase: {m.Callsign} runway {rwy.Name}");
                // Same rule as the line-up: no roll while another
                // aircraft is taking off / landing / close on final.
                void StartWhenClear()
                {
                    if (m.IsRunwayBusyForTakeoff())
                    {
                        Log.Information(
                            "✋ {Callsign} holding for traffic before takeoff",
                            m.Callsign);
                        ScheduleStart(StartWhenClear, 5, m);
                        return;
                    }
                    m.StartTakeoff();
                }
                ScheduleStart(StartWhenClear, manager: m);
            };

            // --------------------------------------------------- LANDING
            landingButton.Click += (s, e) =>
            {
                if (_aircraftManager == null) return;

                if (_runwayEnds.Count == 0)
                {
                    statusText.Text += "\n\nNo runways from MSFS yet; wait for the facility layout.";
                    return;
                }

                var choice = ChooseFlight(800, landing: true,
                    needsStand: false);
                if (choice == null) return;
                var aircraft = choice.Instance;
                var rwy = SelectRunwayInUse(aircraft, arrival: true);
                var finalDistanceM = LandingSlotDistanceM(
                    rwy, aircraft, 5000);
                if (finalDistanceM > 22000)
                {
                    statusText.Text += "\n\nLANDING queued: no wake slot yet.";
                    ScheduleStart(() => Click(landingButton), 5);
                    return;
                }
                var (spawnLat, spawnLon) = OffsetMeters(rwy.Lat, rwy.Lon, rwy.Heading, -finalDistanceM);
                var spawnAltFt = rwy.ThrElevFt + aircraft.Type.WheelThresholdCrossingHeightFt +
                                 finalDistanceM * Math.Tan(3.0 * Math.PI / 180.0) * 3.28084;

                Log.Information("LANDING: runway {Name}, spawn {Lat:F6}, {Lon:F6}, alt {Alt:F0} ft, hdg {Hdg:F1}",
                    rwy.Name, spawnLat, spawnLon, spawnAltFt, rwy.Heading);

                var m = NewFleetManager(choice);
                m.SetRunwayAxis(rwy.Lat, rwy.Lon, rwy.Heading, rwy.Length, rwy.ThrElevFt, rwy.FarElevFt);
                m.AssignedRunway = RunwayDesignator(rwy);
                CentreMapOn(spawnLat, spawnLon, pixelsPerMeter: 0.03);
                m.Spawn(spawnLat, spawnLon, rwy.Heading,
                        spawnAltFt, onGround: false,
                        speedKts: (int)Math.Min(195,
                            aircraft.ApproachSpeedKts + 12));

                BeginPhase(Phase.Landing,
                    $"LANDING Phase: {m.Callsign} runway {rwy.Name}, {finalDistanceM / 1000:F1} km final");
                ScheduleStart(() =>
                    m.StartFinalApproach(rwy.Lat, rwy.Lon, rwy.Heading),
                    delaySeconds: 1.0, manager: m);
            };

            // ------------------------------------------ LANDING→GATE
            landingGateButton.Click += (s, e) =>
            {
                if (_aircraftManager == null) return;
                if (_runwayEnds.Count == 0)
                {
                    statusText.Text += "\n\nNo runways from MSFS yet; wait for the facility layout.";
                    return;
                }
                var choice = ChooseFlight(800, landing: true);
                if (choice == null) return;
                var aircraft = choice.Instance;
                var rwy = SelectRunwayInUse(aircraft, arrival: true);
                // Queue behind arrivals already on final instead of
                // spawning stacked on the same point.
                var finalDistanceM = LandingSlotDistanceM(
                    rwy, aircraft, 8000);
                if (finalDistanceM > 22000)
                {
                    statusText.Text += "\n\nLANDING→GATE queued: no wake slot yet.";
                    ScheduleStart(() => Click(landingGateButton), 5);
                    return;
                }
                Log.Information(
                    "🛬 Landing slot {Callsign}: final {Km:F1} km (wake-spaced)",
                    aircraft.Type.IcaoType, finalDistanceM / 1000.0);
                var (spawnLat, spawnLon) = OffsetMeters(
                    rwy.Lat, rwy.Lon, rwy.Heading, -finalDistanceM);
                var spawnAltFt = rwy.ThrElevFt + aircraft.Type.WheelThresholdCrossingHeightFt +
                    finalDistanceM * Math.Tan(3.0 * Math.PI / 180.0) * 3.28084;
                var m = NewFleetManager(choice);
                m.FullPattern = true;
                m.RunwayExitProvider = (lat, lon, heading) =>
                    FindRunwayExitRoute(lat, lon, heading, aircraft);
                m.StandRouteProvider = (lat, lon) =>
                    AssignArrivalStand(lat, lon, aircraft);
                m.ArrivalReplanProvider =
                    (lat, lon, heading, remaining, parkingId) =>
                        ReplanArrivalRoute(lat, lon, heading,
                            remaining, parkingId, aircraft);
                m.SetRunwayAxis(rwy.Lat, rwy.Lon, rwy.Heading, rwy.Length, rwy.ThrElevFt, rwy.FarElevFt);
                m.AssignedRunway = RunwayDesignator(rwy);
                CentreMapOn(spawnLat, spawnLon, pixelsPerMeter: 0.03);
                m.Spawn(spawnLat, spawnLon, rwy.Heading,
                        spawnAltFt, onGround: false, speedKts: (int)Math.Min(195, aircraft.ApproachSpeedKts + 18));
                BeginPhase(Phase.Pattern,
                    $"LANDING→GATE: RWY {RunwayDesignator(rwy)} → land → exit → await → stand");
                ScheduleStart(() =>
                    m.StartFinalApproach(rwy.Lat, rwy.Lon, rwy.Heading),
                    delaySeconds: 1.0, manager: m);
            };

            // ------------------------------------------------- STOP / RESET
            stopButton.Click += (s, e) =>
            {
                if (!_phaseRunning) return;
                _paused = !_paused;
                stopButton.Content = _paused ? "Resume" : "Pause";
                statusText.Text += _paused ? "\n\nPaused" : "\n\nResumed";
                Log.Information("Phase {Action} by user", _paused ? "paused" : "resumed");
            };

            resetButton.Click += (s, e) =>
            {
                // Whole fleet, not just the selected one: with
                // unlimited spawn Reset left the rest alive and
                // moving, stands occupied forever.
                _groundHandling?.ClearAll();
                foreach (var m in _fleet.ToArray()) m.Despawn();
                foreach (var m in _fleet.Skip(1)) _codeEngine.Release(m.Identity);
                if (_fleet.Count > 1) _fleet.RemoveRange(1, _fleet.Count - 1);
                _selectedAircraft = 0;
                fleetList.Items.Clear();
                fleetList.Items.Add(_fleet.Count > 0 ? _fleet[0].Callsign : "TBR001");
                fleetList.SelectedIndex = 0;
                _occupiedParkingIds.Clear();
                _standReservations.Clear();
                foreach (var dot in _fleetMarkers.Values)
                    _worldLayer?.Children.Remove(dot);
                _fleetMarkers.Clear();
                // Audit 137: labels of removed aircraft (keep the
                // surviving first manager's, it is still flying).
                foreach (var key in _iconLabels.Keys
                             .Where(k => k is AircraftManager am &&
                                         !_fleet.Contains(am)).ToList())
                {
                    _worldLayer?.Children.Remove(_iconLabels[key]);
                    _iconLabels.Remove(key);
                }
                _phaseRunning = false;
                _phase = Phase.None;
                _paused = false;
                _pendingStarts.Clear();
                catalogSpawned.Clear();
                RefreshCatalogButtons();
                _completionAt = null;
                ClearRoute();
                CentreMapOn(_originLat, _originLon, pixelsPerMeter: 0.05);

                statusText.Text =
                    $"TrafficBrain H4 - Phase Testing\n\n" +
                    $"Airport: {_airportName} ({_airportIdent})\n\n" +
                    "SimConnect connected! Select a phase to test.";
                stateText.Text = "State: Not started";
                coordText.Text = "Position: --";
                SetPhaseButtonsEnabled(true);
                stopButton.IsEnabled = false;
                resetButton.IsEnabled = false;
                Log.Information("Phase reset");
            };

            closeButton.Click += (s, e) =>
            {
                foreach (var m in _fleet.ToArray()) m.Despawn();
                window.Close();
            };

            window.Closed += (s, e) =>
            {
                foreach (var m in _fleet.ToArray()) m.Despawn();
                _simConnect?.Stop();
            };

            window.Loaded += (s, e) =>
            {
                BuildMap();
                CentreMapOn(_originLat, _originLon, pixelsPerMeter: 0.05);
            };

            _mapCanvas.SizeChanged += (s, e) => ApplyMapTransform();
            _mapCanvas.MouseWheel += (s, e) =>
            {
                Zoom(e.Delta > 0 ? 1.2 : 1.0 / 1.2);
                e.Handled = true;
            };
            var dragging = false;
            var dragStart = new System.Windows.Point();
            _mapCanvas.MouseLeftButtonDown += (s, e) =>
            {
                if (e.ClickCount == 2)
                {
                    _followUser = true;
                    DrawUserMarker();
                    return;
                }
                dragging = true;
                dragStart = e.GetPosition(_mapCanvas);
                _followAircraft = false;
                _followUser = false;
                followCheckBox.IsChecked = false;
                _mapCanvas.CaptureMouse();
            };
            _mapCanvas.MouseMove += (s, e) =>
            {
                if (!dragging) return;
                var pos = e.GetPosition(_mapCanvas);
                _centerX -= (pos.X - dragStart.X) / _pixelsPerMeter;
                _centerY -= (pos.Y - dragStart.Y) / _pixelsPerMeter;
                dragStart = pos;
                ApplyMapTransform();
            };
            _mapCanvas.MouseLeftButtonUp += (s, e) =>
            {
                var wasDragging = dragging;
                dragging = false;
                _mapCanvas.ReleaseMouseCapture();
                // Test 149: a click (not a pan) on an aircraft
                // selects it and opens its flight card.
                var pos = e.GetPosition(_mapCanvas);
                if (!wasDragging ||
                    Math.Abs(pos.X - dragStart.X) +
                    Math.Abs(pos.Y - dragStart.Y) > 6)
                    return;
                var wx = _centerX +
                    (pos.X - _mapCanvas.ActualWidth / 2) /
                    _pixelsPerMeter;
                var wy = _centerY +
                    (pos.Y - _mapCanvas.ActualHeight / 2) /
                    _pixelsPerMeter;
                var best = -1;
                var bestPx = 28.0;
                for (var i = 0; i < _fleet.Count; i++)
                {
                    var fp = _fleet[i].GetPosition();
                    if (fp.Lat == 0 && fp.Lon == 0) continue;
                    var (fx, fy) = ToWorldMeters(fp.Lat, fp.Lon);
                    var px = Math.Sqrt(
                        Math.Pow((fx - wx) * _pixelsPerMeter, 2) +
                        Math.Pow((fy - wy) * _pixelsPerMeter, 2));
                    if (px < bestPx) { bestPx = px; best = i; }
                }
                if (best >= 0)
                {
                    _selectedAircraft = best;
                    _flightCardVisible = true;
                    if (fleetList.Items.Count > best)
                        fleetList.SelectedIndex = best;
                    RedrawSelectedRoute();
                }
            };

            // UI refresh timer only (33 ms). Kinematics are driven by the
            // SimConnect VisualFrame event on the pump thread.
            var kinematicTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(33)
            };

            var profileTick = 0;
            var gsxUiTick = 0;
            var atcTick = 0;
            kinematicTimer.Tick += (s, e) =>
            {
                // Test 173: real GSX counters/states of Jon's own
                // aircraft, even with no AI aircraft selected.
                // Stale (>4 s) shows as no data, never invented.
                if (++gsxUiTick % 15 == 0)
                {
                    var gsx = _gsxSnapshot;
                    gsxReadoutText.Text = gsx != null &&
                        DateTime.UtcNow - gsx.ReceivedUtc <
                            TimeSpan.FromSeconds(4)
                        ? $"GSX · avión usuario (LVars reales) · objetivo {gsx.PassengerTarget} pax" +
                          $" · desembarque {gsx.DeboardingTotal} total / {gsx.DeboardingCurrent} en curso" +
                          $" · embarque {gsx.BoardingTotal} total / {gsx.BoardingCurrent} en curso" +
                          $"\nEstados GSX: desembarque {gsx.DeboardingState} · catering {gsx.CateringState}" +
                          $" · fuel {gsx.RefuelingState} · embarque {gsx.BoardingState}" +
                          $" · salida {gsx.DepartureState} · deicing {gsx.DeicingState}" +
                          $" · carga {gsx.BoardingCargoPercent:F0}% / descarga {gsx.DeboardingCargoPercent:F0}%"
                        : "GSX · avión del usuario: sin datos recientes; " +
                          "no se muestra un recuento inventado.";
                }
                if (_aircraftManager == null) return;
                // Keep the aircraft profile live (~2 Hz), not only on
                // selection clicks.
                if (++profileTick % 15 == 0)
                {
                    RefreshProfile();
                    UpdateStandReservations();
                }

                // Runway occupancy per assigned runway/timeline:
                // segregated parallels do not block each other;
                // dependent/crossing runways share protection.
                foreach (var m in _fleet)
                {
                    var myRwy = RunwayEndByDesignator(m.AssignedRunway)
                        ?? _activeRunway
                        ?? (_runwayEnds.Count > 0 ? _runwayEnds[0] : default);
                    m.RunwayOccupied = (myRwy.Name != null &&
                        UserOnRunway(myRwy)) || _fleet.Any(other =>
                    {
                        if (ReferenceEquals(other, m)) return false;
                        if (!SameRunwayTimeline(m.AssignedRunway,
                                other.AssignedRunway)) return false;
                        var pos = other.GetCurrentPosition();
                        if (!pos.HasValue) return false;
                        var oRwy = RunwayEndByDesignator(
                            other.AssignedRunway) ?? myRwy;
                        if (oRwy.Name == null) return false;
                        var east = (pos.Value.Lon - oRwy.Lon) * 111320.0 *
                                   Math.Cos(oRwy.Lat * Math.PI / 180.0);
                        var north = (pos.Value.Lat - oRwy.Lat) * 111320.0;
                        var hdgRad = oRwy.Heading * Math.PI / 180.0;
                        var along = east * Math.Sin(hdgRad) + north * Math.Cos(hdgRad);
                        var cross = east * Math.Cos(hdgRad) - north * Math.Sin(hdgRad);
                        var lenM = oRwy.Length > 6000 ? oRwy.Length * 0.3048 : oRwy.Length;
                        return along > -100 && along < lenM + 100 && Math.Abs(cross) < 60;
                    });
                }

                // Test 185 ATC at 2 Hz on the UI timer: snapshot,
                // strips/decisions, radio text + local voice. The
                // SimConnect pump and kinematics are untouched.
                if (++atcTick % 15 == 0)
                {
                    // Completed arrival + static scale elapsed:
                    // arm its next departure from the same stand
                    // (fresh route to holding + line-up), then
                    // ATC clearance/taxi proceeds normally.
                    if (_atcEnabled && _taxiGraph != null &&
                        _departureRunway.HasValue)
                        foreach (var m in _fleet.ToArray())
                        {
                            if (m.IsRemoteFlightPlanFlight) continue;
                            var ready =
                                StaticTurnaroundReadyUtc(m);
                            if (!ready.HasValue ||
                                ready.Value > DateTime.UtcNow)
                                continue;
                            var depPos = m.GetPosition();
                            var start = _taxiGraph.Nodes
                                .OrderBy(n =>
                                    PreparedTaxiGraph.DistanceMeters(
                                        depPos.Lat, depPos.Lon,
                                        n.Latitude, n.Longitude))
                                .FirstOrDefault();
                            var depRwy = _departureRunway!.Value;
                            // Test 194: same entry plan as a
                            // fresh departure (heavy = runway
                            // end, medium = intersection if it
                            // fits), not nearest-threshold for
                            // everyone.
                            var depEntry = m.Profile
                                .PlanDepartureEntry(depRwy.Length);
                            var depMaxAlong = depEntry.FullLength
                                ? 500.0
                                : Math.Min(depEntry.MaxJoinAlongMeters + 400.0,
                                           depRwy.Length * 0.6);
                            var hold = _taxiGraph.Nodes
                                .Where(n => n.NodeType == "HSND")
                                .Select(n => (Node: n,
                                    Coords: RunwayCoords(n.Latitude, n.Longitude, depRwy)))
                                .Where(x => x.Coords.Along > -400 && x.Coords.Along < depMaxAlong &&
                                            Math.Abs(x.Coords.Cross) < 300)
                                .OrderBy(x => EntryHoldingPenalty(
                                             m.Profile, depRwy, x.Node) +
                                         Math.Abs(x.Coords.Cross))
                                .Select(x => x.Node).FirstOrDefault();
                            if (start == null || hold == null)
                                continue;
                            // Nodo inicial lejos = taxi desde
                            // otro sitio: no armar salida.
                            if (PreparedTaxiGraph.DistanceMeters(
                                    depPos.Lat, depPos.Lon,
                                    start.Latitude,
                                    start.Longitude) > 150)
                                continue;
                            var path = _taxiGraph.FindPathNodes(
                                start.NodeId, hold.NodeId,
                                m.Profile.Type.MinimumTaxiwayWidthMeters);
                            if (path == null || path.Count < 2)
                                continue;
                            // La ruta no puede cruzar la pista
                            // activa rodando (regla taxi Jon).
                            if (CountRunwayCrossings(path) > 0)
                            {
                                Log.Warning("🗼 Siguiente salida " +
                                    "{Callsign}: ruta cruza pista, " +
                                    "no se arma", m.Callsign);
                                continue;
                            }
                            var lineUp = BuildLineUpRoute(path,
                                depRwy, m.Profile);
                            if (lineUp.Decision.Reason ==
                                    "sin entrada" ||
                                lineUp.Route.Count < 2)
                            {
                                // No consumir el ready: se
                                // reintenta, no queda bloqueando
                                // el holding para siempre.
                                Log.Warning("🗼 Siguiente salida " +
                                    "{Callsign}: sin entrada a " +
                                    "pista fiable, no se arma",
                                    m.Callsign);
                                continue;
                            }
                            m.SetRunwayAxis(depRwy.Lat, depRwy.Lon,
                                depRwy.Heading, depRwy.Length,
                                depRwy.ThrElevFt, depRwy.FarElevFt);
                            m.AssignedRunway = RunwayDesignator(depRwy);
                            if (m.PrepareNextDeparture(
                                    path, lineUp.Route))
                            {
                                _staticTurnaroundReadyUtc
                                    .Remove(m);
                                ScheduleStart(
                                    () => m.StartTaxiOut(),
                                    manager: m);
                            }
                        }
                    ConfigureAtcAirport();
                    var snapshots = _fleet
                        .Where(m => !m.IsRemoteFlightPlanFlight)
                        .Select(AtcSnapshotFor).ToList();
                    // External sim traffic + Jon are ATC
                    // obstacles/strips: a real aircraft on the
                    // runway or final protects the sequence,
                    // even though TrafficBrain does not fly it.
                    var fleetCalls = _fleet.Select(m =>
                            m.Callsign).ToHashSet(
                            StringComparer.OrdinalIgnoreCase);
                    List<(SimConnectClient.SimTrafficInfo Info,
                        DateTime Seen)> external;
                    lock (_simTraffic)
                        external = _simTraffic.Values.ToList();
                    var fleetObjectIds = _fleet
                        .Where(m => m.ObjectId.HasValue)
                        .Select(m => m.ObjectId!.Value)
                        .ToHashSet();
                    foreach (var (info, seen) in external)
                    {
                        // Dedupe by ObjectId and by position
                        // (192): NonATC fleet aircraft come back
                        // through surveillance with empty/other
                        // ATC id, and a duplicate of the arrival
                        // itself became its own wake leader /
                        // runway occupant (ghost go-around).
                        var isOwnDuplicate =
                            fleetObjectIds.Contains(info.ObjectId) ||
                            _fleet.Any(m =>
                            {
                                var fp = m.GetCurrentPosition();
                                return fp.HasValue &&
                                    PreparedTaxiGraph.DistanceMeters(
                                        fp.Value.Lat, fp.Value.Lon,
                                        info.Latitude,
                                        info.Longitude) < 150 &&
                                    Math.Abs(m.GetAltitudeFt() -
                                        info.AltitudeFt) < 300;
                            });
                        if ((DateTime.UtcNow - seen)
                                .TotalSeconds > 15 ||
                            fleetCalls.Contains(info.Callsign) ||
                            isOwnDuplicate)
                            continue;
                        var extRwy = NearestActiveRunway(
                            info.Latitude, info.Longitude);
                        var dist = extRwy.HasValue
                            ? PreparedTaxiGraph.DistanceMeters(
                                info.Latitude, info.Longitude,
                                extRwy.Value.Lat, extRwy.Value.Lon)
                            : double.MaxValue;
                        if (dist > 30000) continue;
                        // Sobre la pista = ocupante aunque vaya
                        // a 0-35 kt (antes Parked/TaxiOut y no
                        // protegía separación). Caja sobre el
                        // eje de la cabecera activa.
                        // Occupant only inside a real runway
                        // box, checked on BOTH active ends and
                        // assigned to that runway (192): nearest
                        // threshold mis-assigned parallels, and
                        // any ground traffic >35 kt anywhere
                        // (taxiway!) used to be a Rollout
                        // occupant. Airborne = final only when
                        // aligned with the axis, not merely
                        // within 14 km (pattern/downwind traffic
                        // was a phantom arrival leader).
                        var onRunway = false;
                        var alignedFinal = false;
                        foreach (var ar in new[]
                            { _arrivalRunway, _departureRunway }
                            .Where(r => r.HasValue)
                            .Select(r => r!.Value)
                            .GroupBy(r => RunwayDesignator(r))
                            .Select(g => g.First()))
                        {
                            var east = (info.Longitude - ar.Lon) *
                                111320.0 * Math.Cos(
                                    ar.Lat * Math.PI / 180.0);
                            var north = (info.Latitude - ar.Lat) *
                                        111320.0;
                            var hr = ar.Heading * Math.PI / 180.0;
                            var along = east * Math.Sin(hr) +
                                        north * Math.Cos(hr);
                            var cross = east * Math.Cos(hr) -
                                        north * Math.Sin(hr);
                            var lenM = ar.Length > 6000
                                ? ar.Length * 0.3048 : ar.Length;
                            if (info.OnGround && along > -100 &&
                                along < lenM + 100 &&
                                Math.Abs(cross) < 45)
                            {
                                onRunway = true;
                                extRwy = ar;
                                dist = PreparedTaxiGraph
                                    .DistanceMeters(info.Latitude,
                                        info.Longitude, ar.Lat, ar.Lon);
                            }
                            var hdgErr = Math.Abs(
                                ((info.HeadingDeg - ar.Heading +
                                  540) % 360) - 180);
                            if (!info.OnGround && along < 0 &&
                                along > -14000 &&
                                Math.Abs(cross) < 350 &&
                                hdgErr < 30)
                            {
                                alignedFinal = true;
                                extRwy = ar;
                                dist = Math.Abs(along);
                            }
                        }
                        var extState = onRunway
                            ? AircraftManager.AircraftState.Rollout
                            : info.OnGround
                            ? info.GroundSpeedKt > 3
                                ? AircraftManager.AircraftState.TaxiOut
                                : AircraftManager.AircraftState.Parked
                            : alignedFinal
                                ? AircraftManager.AircraftState.FinalApproach
                                : AircraftManager.AircraftState.Cruise;
                        var type = info.Title.Split(
                                new[] { ' ', '_', '-' },
                                StringSplitOptions.RemoveEmptyEntries)
                            .FirstOrDefault(t => t.Length is >= 3
                                and <= 5 && t.All(char.IsLetterOrDigit)
                                && t != "FSLTL") ?? "UNK";
                        var eta = extState ==
                                AircraftManager.AircraftState.FinalApproach
                            ? dist / Math.Max(35,
                                info.GroundSpeedKt * 0.514444)
                            : (double?)null;
                        snapshots.Add(new AtcFlightSnapshot(
                            "EXT|" + info.ObjectId,
                            string.IsNullOrWhiteSpace(info.Callsign)
                                ? "EXT" + info.ObjectId
                                : info.Callsign,
                            info.Callsign, "", type.ToUpperInvariant(),
                            AircraftProfileCatalog.GetOrDefault(type)
                                .WakeCategory,
                            extState, info.Latitude, info.Longitude,
                            info.AltitudeFt, info.GroundSpeedKt,
                            info.HeadingDeg, _airportIdent,
                            _airportIdent, "external", info.Squawk,
                            dist, eta, null, null, 500, null,
                            Emergency: info.Squawk == 7700,
                            External: true,
                            AssignedRunway: extRwy.HasValue
                                ? RunwayDesignator(extRwy.Value) : ""));
                    }
                    // User occupant only inside an actual
                    // runway box (192), assigned to THAT
                    // runway, not the nearest threshold.
                    var userRwy = _userPosition.HasValue
                        ? new[] { _arrivalRunway, _departureRunway }
                            .Where(r => r.HasValue)
                            .Select(r => r!.Value)
                            .GroupBy(r => RunwayDesignator(r))
                            .Select(g => g.First())
                            .Where(r => UserOnRunway(r))
                            .Select(r => ((string,double,double,
                                double,double,double,double)?)r)
                            .FirstOrDefault()
                        : null;
                    if (_userPosition.HasValue && userRwy.HasValue)
                        snapshots.Add(new AtcFlightSnapshot(
                            "USER|JON", "JON", "Jon", "", "USER",
                            'M',
                            AircraftManager.AircraftState.Rollout,
                            _userPosition.Value.Lat,
                            _userPosition.Value.Lon,
                            _groundAltitudeFt, 0, 0,
                            _airportIdent, _airportIdent, "user",
                            7000, 0, null, null, null, 0, null,
                            UserAircraft: true,
                            AssignedRunway: RunwayDesignator(userRwy!.Value)));
                    var result = _atc.Tick(DateTime.UtcNow,
                        snapshots);
                    foreach (var d in result.Decisions)
                    {
                        var m = _fleet.FirstOrDefault(x =>
                            AtcKey(x) == d.Key);
                        if (m == null) continue;
                        m.AtcControlled = _atcEnabled;
                        m.AtcGroundHold = d.GroundHold ||
                                          m.AtcCustomHold;
                        m.AtcLineUpCleared = d.LineUpCleared;
                        m.AtcTakeoffCleared = d.TakeoffCleared;
                        m.AtcLandingCleared = d.LandingCleared;
                        if (d.GoAroundOrdered)
                            m.AtcGoAroundOrdered = true;
                        if (m.AtcTargetSpeedKt.HasValue &&
                            DateTime.UtcNow > m.AtcSpeedUntilUtc)
                            m.AtcTargetSpeedKt = null;
                        // Speed custom no lo pisa el cap del tick.
                        m.AtcSpeedCapKt = m.AtcTargetSpeedKt ??
                                          d.SpeedCapKt;
                        m.AtcReason = d.Reason;
                    }
                    if (result.Transmissions.Count > 0)
                    {
                        foreach (var t in result.Transmissions)
                        {
                            _atcRadioLog.Add(t.Display);
                            Log.Information("🗼 {Transmission}",
                                t.Display);
                        }
                        while (_atcRadioLog.Count > 80)
                            _atcRadioLog.RemoveAt(0);
                        _atcVoice.Enqueue(result.Transmissions);
                        atcRadioText.Text = string.Join("\n",
                            _atcRadioLog.TakeLast(28));
                        atcRadioText.ScrollToEnd();
                    }
                    if (DateTime.UtcNow - _atcLearningSavedUtc >
                        TimeSpan.FromSeconds(30))
                    {
                        _atcLearningSavedUtc = DateTime.UtcNow;
                        try
                        {
                            var dir = System.IO.Path.Combine(
                                Environment.GetFolderPath(
                                    Environment.SpecialFolder
                                        .LocalApplicationData),
                                "TrafficBrain");
                            System.IO.Directory.CreateDirectory(dir);
                            System.IO.File.WriteAllText(
                                System.IO.Path.Combine(dir,
                                    "atc-learning.json"),
                                _atc.ExportLearningJson());
                        }
                        catch { /* learning is best-effort local */ }
                    }
                    atcStatusText.Text = result.Summary + " · " +
                        _atcVoice.LastStatus;
                    atcStripsText.Text = result.Strips.Count == 0
                        ? "Sin strips: spawnea un avión."
                        : string.Join("\n", result.Strips
                            .OrderBy(x => x.Position)
                            .ThenBy(x => x.Sequence)
                            .Select(x => x.Display));
                }

                if (!_paused)
                {
                    // Every spawned aircraft starts on its own clock,
                    // even if another phase completed meanwhile.
                    foreach (var pending in _pendingStarts.ToArray())
                    {
                        if (DateTime.UtcNow < pending.At) continue;
                        if (pending.Manager != null &&
                            !_fleet.Contains(pending.Manager))
                        {
                            _pendingStarts.Remove(pending);
                            continue;
                        }
                        if (pending.Manager != null &&
                            pending.Manager.GetState() is not
                                (AircraftManager.AircraftState.Parked or
                                 AircraftManager.AircraftState.Airborne))
                            continue;
                        _pendingStarts.Remove(pending);
                        pending.Start();
                    }
                }

                var state = _aircraftManager.GetState();
                var pos = _aircraftManager.GetCurrentPosition();

                stateText.Text = _simEnvReceived
                    ? $"State: {state}  ·  Sim {Math.Floor(_simLocalTimeSeconds / 3600):F0}:" +
                      $"{Math.Floor(_simLocalTimeSeconds % 3600 / 60):00}  ·  " +
                      $"Wind {_simWindDirectionDeg:F0}°/{_simWindVelocityKt:F0} kt  ·  " +
                      $"{_simTemperatureC:F0} °C  ·  {SimEnvText()}  ·  Fleet {_fleet.Count}"
                    : $"State: {state}";
                if (pos.HasValue)
                {
                    coordText.Text = string.Create(CultureInfo.InvariantCulture,
                        $"Pos: {pos.Value.Lat:F6}, {pos.Value.Lon:F6}  " +
                        $"Hdg {_aircraftManager.GetHeading():F0}  " +
                        $"{_aircraftManager.GetSpeedKts():F0} kt  " +
                        $"{_aircraftManager.GetAltitudeFt():F0} ft");
                    UpdateAircraftMarker(pos.Value.Lat, pos.Value.Lon);
                }

                if (!_phaseRunning || _paused) return;

                switch (_phase)
                {
                    case Phase.Taxi when state == AircraftManager.AircraftState.HoldingShort:
                        CompletePhase("TAXI Phase complete: stopped at hold short. " +
                                      "Aircraft left spawned for inspection; Reset to clear.",
                                      despawn: false);
                        break;

                    case Phase.Takeoff when state == AircraftManager.AircraftState.Climb:
                        _completionAt ??= DateTime.UtcNow.AddSeconds(5);
                        if (DateTime.UtcNow >= _completionAt.Value)
                            CompletePhase("TAKEOFF Phase complete! Aircraft kept flying.", despawn: false);
                        break;

                    case Phase.Landing when state == AircraftManager.AircraftState.Complete:
                        CompletePhase("LANDING Phase complete! Aircraft kept on runway.", despawn: false);
                        break;

                    case Phase.Pattern when state == AircraftManager.AircraftState.Complete:
                        // Leave the aircraft parked at the stand; Jon
                        // asked for no despawn until it gets there, and
                        // it stays for inspection afterwards.
                        CompletePhase("GATE→GATE complete: back at the stand.",
                                      despawn: false);
                        break;
                }
            };
            kinematicTimer.Start();

            app.Run(window);
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Application crashed");
            MessageBox.Show($"Error: {ex.Message}\n\nCheck logs for details.", "TrafficBrain Error",
                            MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _simConnect?.Stop();
            Log.CloseAndFlush();
        }
    }

    // ------------------------------------------------------------ taxi route

    private static void ApplyFacilityLayout(
        SimConnectClient.FacilityAirportLayout layout)
    {
        // A retry that was already in flight when the first layout
        // arrived must not rebuild the graph or yank the map back
        // to the airport centre while Jon is inspecting a route.
        if (_taxiGraph != null)
        {
            Log.Information(
                "🏢 Duplicate facility layout ignored; graph already active");
            return;
        }
        // Full Facility Data: runways, airport reference and ground
        // altitude also come from MSFS, so nothing about the
        // airport layout depends on the Little Navmap database
        // once the layout arrives. Thresholds are centre ±
        // half-length along the runway heading.
        if (layout.Runways.Count > 0)
        {
            _runwayEnds.Clear();
            _runwayWidthM.Clear();
            // Test 199: no synchronous Dispatcher.Invoke from
            // the pump to clear the combo; the fill at the end
            // of this method clears + refills in one
            // BeginInvoke with the map rebuild.
            foreach (var rwy in layout.Runways)
            {
                // Skip grass strips / ultralight runways the sim
                // also reports (LOWI shows three): airliners use
                // paved runways of real length.
                if (rwy.LengthMeters < 1200) continue;
                var (pLat, pLon) = OffsetMeters(
                    rwy.CenterLatitude, rwy.CenterLongitude,
                    rwy.Heading + 180.0, rwy.LengthMeters / 2.0);
                var (sLat, sLon) = OffsetMeters(
                    rwy.CenterLatitude, rwy.CenterLongitude,
                    rwy.Heading, rwy.LengthMeters / 2.0);
                // Threshold elevations from Facility centre altitude
                // + slope. Slope sign convention is not documented
                // and some scenery reports nonsense, so cap the
                // gradient at 2% here; each aircraft then calibrates
                // the profile against GROUND ALTITUDE sampled on
                // the runway itself (Test 132).
                var centreFt = rwy.AltitudeMeters > 0
                    ? rwy.AltitudeMeters * 3.28084 : _groundAltitudeFt;
                var slopeDeg = Math.Abs(rwy.TrueSlopeDeg) > 0.001
                    ? rwy.TrueSlopeDeg : rwy.SlopeDeg;
                var gradient = Math.Clamp(
                    Math.Tan(slopeDeg * Math.PI / 180.0), -0.015, 0.015);
                var halfRiseFt = gradient * rwy.LengthMeters / 2.0 * 3.28084;
                // Positive slope = uphill in the primary heading
                // direction: primary threshold lower, far end higher.
                _runwayEnds.Add((rwy.PrimaryName, pLat, pLon,
                                 rwy.Heading, rwy.LengthMeters,
                                 centreFt - halfRiseFt,
                                 centreFt + halfRiseFt));
                _runwayEnds.Add((rwy.SecondaryName, sLat, sLon,
                                 (rwy.Heading + 180.0) % 360.0,
                                 rwy.LengthMeters,
                                 centreFt + halfRiseFt,
                                 centreFt - halfRiseFt));
                _runwayWidthM[rwy.PrimaryName] = rwy.WidthMeters;
                _runwayWidthM[rwy.SecondaryName] = rwy.WidthMeters;
            }
        }
        _airportName = layout.Name;
        _procedures = layout.Procedures;
        try
        {
            System.IO.Directory.CreateDirectory("fixtures");
            System.IO.File.WriteAllText(
                $"fixtures/{_airportIdent}-layout.json",
                System.Text.Json.JsonSerializer.Serialize(layout));
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not dump layout fixture");
        }
        _originLat = layout.Latitude;
        _originLon = layout.Longitude;
        PrepareAmdbTopology(layout);
        if (layout.AltitudeMeters > 0)
            _groundAltitudeFt = layout.AltitudeMeters * 3.28084;
        var nodes = new Dictionary<string, TaxiNode>();
        foreach (var point in layout.Points)
        {
            var id = $"FP{point.Index}";
            nodes[id] = new TaxiNode
            {
                NodeId = id,
                Latitude = point.Latitude,
                Longitude = point.Longitude,
                // Taxi point types: 2/5 HOLD_SHORT (+no-draw),
                // 4/6 ILS_HOLD_SHORT (+no-draw), 1 NORMAL. Keep ILS
                // hold-shorts distinct ("IHSND", as the Little
                // Navmap graph already did): a departure clearance
                // ends at a normal hold-short, not at an ILS
                // protection point further back on the taxiway.
                NodeType = point.Type switch
                {
                    2 or 5 => "HSND",
                    4 or 6 => "IHSND",
                    _ => "N"
                }
            };
        }
        var parkings = new List<Parking>();
        foreach (var spot in layout.Parkings)
        {
            var id = $"FK{spot.Index}";
            nodes[id] = new TaxiNode
            {
                NodeId = id,
                Latitude = spot.Latitude,
                Longitude = spot.Longitude,
                NodeType = "P",
                ParkingId = spot.Index
            };
            parkings.Add(new Parking
            {
                ParkingId = spot.Index,
                Type = spot.Type switch
                {
                    1 => "RAMP_GA", 2 => "RAMP_GA_SMALL",
                    3 => "RAMP_GA_MEDIUM", 4 => "RAMP_GA_LARGE",
                    5 => "RAMP_CARGO", 6 => "RAMP_MIL_CARGO",
                    7 => "RAMP_MIL_COMBAT", 8 => "GATE_SMALL",
                    9 => "GATE_MEDIUM", 10 => "GATE_HEAVY",
                    11 => "DOCK_GA", 12 => "FUEL", 13 => "VEHICLE",
                    14 => "RAMP_GA_EXTRA", 15 => "GATE_EXTRA",
                    _ => "UNKNOWN"
                },
                Name = ParkingNameText(spot.Name),
                Number = spot.Number,
                Suffix = ParkingNameText(spot.Suffix),
                Radius = spot.RadiusMeters,
                // Facility Data gives no jetway flag: GATE_*
                // parking types are the jetway stands (Test 153).
                HasJetway = spot.Type is 8 or 9 or 10 or 15,
                        AirlineCodes = spot.AirlineCodes,
                        AirlineCount = spot.AirlineCount,
                Heading = spot.Heading,
                Latitude = spot.Latitude,
                Longitude = spot.Longitude
            });
        }
        var edges = new List<TaxiEdge>();
        var vehicleEdges = new List<TaxiEdge>();
        Log.Information("🚗 {Icao} TAXI_PATH por tipo: {Types}",
            _airportIdent, string.Join(" ", layout.Paths
                .GroupBy(p => p.Type).OrderBy(g => g.Key)
                .Select(g => $"{g.Key}={g.Count()}")));
        foreach (var path in layout.Paths)
        {
            // Path types: 1 TAXI, 2 RUNWAY, 3 PARKING, 4 PATH,
            // 5 CLOSED, 6 VEHICLE, 7 ROAD, 8 PAINTEDLINE.
            if (path.Type is 6 or 7)
            {
                if (nodes.TryGetValue($"FP{path.Start}", out var vFrom) &&
                    nodes.TryGetValue($"FP{path.End}", out var vTo))
                    vehicleEdges.Add(new TaxiEdge
                    {
                        FromNodeId = vFrom.NodeId, ToNodeId = vTo.NodeId,
                        Distance = PreparedTaxiGraph.DistanceMeters(vFrom, vTo),
                        // Keep the type: VEHICLE is the network,
                        // ROAD only a filtered fallback (Test 160).
                        PathType = path.Type == 6 ? "VEHICLE" : "ROAD",
                        Width = path.WidthMeters
                    });
                continue;
            }
            if (path.Type is not (1 or 2 or 3 or 4)) continue;
            var fromId = $"FP{path.Start}";
            // PARKING paths end at a parking spot, not a taxi point.
            var toId = path.Type == 3 ? $"FK{path.End}" : $"FP{path.End}";
            if (!nodes.TryGetValue(fromId, out var from) ||
                !nodes.TryGetValue(toId, out var to))
                continue;
            edges.Add(new TaxiEdge
            {
                FromNodeId = fromId,
                ToNodeId = toId,
                Distance = PreparedTaxiGraph.DistanceMeters(from, to),
                PathType = path.Type switch
                {
                    2 => "RUNWAY", 3 => "PARKING", 4 => "PATH",
                    _ => "TAXI"
                },
                Width = path.WidthMeters,
                Name = path.NameIndex >= 0 &&
                       path.NameIndex < layout.TaxiNames.Count
                    ? layout.TaxiNames[path.NameIndex]
                    : null
            });
        }
        InsertVirtualWaitPoints(nodes, edges);
        BuildAmdbZonesAndWaitPoints(nodes, edges, parkings);
        var pathfinder = new TaxiPathfinder(null);
        _taxiNodes = nodes;
        _taxiEdges = edges;
        _vehicleEdges = vehicleEdges;
        Log.Information(
            "🚗 {Icao} red de vehículos: {Vehicle} VEHICLE + " +
            "{Road} ROAD (fallback)",
            _airportIdent,
            vehicleEdges.Count(e => e.PathType == "VEHICLE"),
            vehicleEdges.Count(e => e.PathType == "ROAD"));
        _parkings = parkings;
        _taxiGraph = pathfinder.Prepare(nodes, edges,
            snapMeters: 0.5, maxBridgeMeters: 0);
        _runwayGraph = pathfinder.Prepare(nodes, edges,
            snapMeters: 0.5, maxBridgeMeters: 0,
            includeRunwayEdges: true);
        // BeginInvoke, not Invoke: this runs on the SimConnect pump
        // thread, and rebuilding the map (thousands of shapes) must
        // not stall the visual-frame tick that drives kinematics.
        // Snapshot for the UI thread: _runwayEnds is pump-side
        // state and may be rebuilt before the delegate runs.
        var runwayEndsSnapshot = _runwayEnds.ToList();
        (_mapCanvas?.Dispatcher ?? _runwayCombo?.Dispatcher)
            ?.BeginInvoke(() =>
        {
            _mapBuilt = false;
            BuildMap();
            CentreMapOn(_originLat, _originLon, pixelsPerMeter: 0.05);
            RefreshStrokeThicknesses();
            ApplyMapTransform();
            // Test 199: combo fill rides the SAME BeginInvoke
            // (was a synchronous Invoke from the pump).
            if (_runwayCombo != null)
            {
                _runwayCombo.Items.Clear();
                foreach (var r in runwayEndsSnapshot)
                    _runwayCombo.Items.Add(
                        $"RWY {RunwayDesignator(r)}  hdg {r.Heading:F0}");
                if (_runwayCombo.Items.Count > 0)
                    _runwayCombo.SelectedIndex = 0;
            }
        });
        Log.Information(
            "🏢 Facility taxi graph active: {Nodes} nodes, {Edges} " +
            "edges, {Parkings} parkings, {HoldShorts} hold-shorts " +
            "({IlsHoldShorts} ILS), names: {Names}",
            nodes.Count, edges.Count, parkings.Count,
            layout.Points.Count(pt => pt.Type is 2 or 5),
            layout.Points.Count(pt => pt.Type is 4 or 6),
            string.Join(", ", layout.TaxiNames.Take(20)));
    }

    /// Test 193: ground context of ANY airport from its Facility
    /// layout (origin/destination of an ICAO->ICAO flight), so
    /// taxi-out, line-up, runway exit and stand assignment reuse
    /// the loaded-airport machinery without touching its globals.
    internal sealed record AirportGround(
        PreparedTaxiGraph TaxiGraph,
        PreparedTaxiGraph RunwayGraph,
        List<Parking> Parkings,
        HashSet<int> Occupied,
        List<(string Name,double Lat,double Lon,double Heading,double Length,double ThrElevFt,double FarElevFt)> RunwayEnds,
        Dictionary<string, double> RunwayWidths);

    internal static AirportGround? BuildAirportGround(
        SimConnectClient.FacilityAirportLayout layout)
    {
        if (layout.Points.Count == 0 || layout.Paths.Count == 0 ||
            layout.Parkings.Count == 0)
            return null;
        var nodes = new Dictionary<string, TaxiNode>();
        foreach (var point in layout.Points)
            nodes[$"FP{point.Index}"] = new TaxiNode
            {
                NodeId = $"FP{point.Index}",
                Latitude = point.Latitude,
                Longitude = point.Longitude,
                NodeType = point.Type switch
                {
                    2 or 5 => "HSND",
                    4 or 6 => "IHSND",
                    _ => "N"
                }
            };
        var parkings = new List<Parking>();
        foreach (var spot in layout.Parkings)
        {
            nodes[$"FK{spot.Index}"] = new TaxiNode
            {
                NodeId = $"FK{spot.Index}",
                Latitude = spot.Latitude,
                Longitude = spot.Longitude,
                NodeType = "P",
                ParkingId = spot.Index
            };
            parkings.Add(new Parking
            {
                ParkingId = spot.Index,
                Type = spot.Type switch
                {
                    1 => "RAMP_GA", 2 => "RAMP_GA_SMALL",
                    3 => "RAMP_GA_MEDIUM", 4 => "RAMP_GA_LARGE",
                    5 => "RAMP_CARGO", 6 => "RAMP_MIL_CARGO",
                    7 => "RAMP_MIL_COMBAT", 8 => "GATE_SMALL",
                    9 => "GATE_MEDIUM", 10 => "GATE_HEAVY",
                    11 => "DOCK_GA", 12 => "FUEL", 13 => "VEHICLE",
                    14 => "RAMP_GA_EXTRA", 15 => "GATE_EXTRA",
                    _ => "UNKNOWN"
                },
                Name = ParkingNameText(spot.Name),
                Number = spot.Number,
                Suffix = ParkingNameText(spot.Suffix),
                Radius = spot.RadiusMeters,
                HasJetway = spot.Type is 8 or 9 or 10 or 15,
                        AirlineCodes = spot.AirlineCodes,
                        AirlineCount = spot.AirlineCount,
                Heading = spot.Heading,
                Latitude = spot.Latitude,
                Longitude = spot.Longitude
            });
        }
        var edges = new List<TaxiEdge>();
        foreach (var path in layout.Paths)
        {
            if (path.Type is not (1 or 2 or 3 or 4)) continue;
            var fromId = $"FP{path.Start}";
            var toId = path.Type == 3 ? $"FK{path.End}"
                                      : $"FP{path.End}";
            if (!nodes.TryGetValue(fromId, out var from) ||
                !nodes.TryGetValue(toId, out var to))
                continue;
            edges.Add(new TaxiEdge
            {
                FromNodeId = fromId, ToNodeId = toId,
                Distance = PreparedTaxiGraph.DistanceMeters(from, to),
                PathType = path.Type switch
                {
                    2 => "RUNWAY", 3 => "PARKING", 4 => "PATH",
                    _ => "TAXI"
                },
                Width = path.WidthMeters,
                Name = path.NameIndex >= 0 &&
                       path.NameIndex < layout.TaxiNames.Count
                    ? layout.TaxiNames[path.NameIndex] : null
            });
        }
        if (edges.Count == 0) return null;
        var pathfinder = new TaxiPathfinder(null);
        var ends = new List<(string,double,double,double,double,double,double)>();
        var widths = new Dictionary<string, double>();
        foreach (var rwy in layout.Runways)
        {
            var hRad = rwy.Heading * Math.PI / 180.0;
            var half = rwy.LengthMeters / 2.0;
            double LatAt(double along) => rwy.CenterLatitude +
                along * Math.Cos(hRad) / 111320.0;
            double LonAt(double along) => rwy.CenterLongitude +
                along * Math.Sin(hRad) /
                (111320.0 * Math.Cos(
                    rwy.CenterLatitude * Math.PI / 180.0));
            var centreFt = (rwy.AltitudeMeters > 0
                ? rwy.AltitudeMeters : layout.AltitudeMeters) * 3.28084;
            var gradient = Math.Clamp(
                Math.Tan(rwy.SlopeDeg * Math.PI / 180.0),
                -0.015, 0.015);
            var halfRiseFt = gradient * rwy.LengthMeters / 2.0 *
                3.28084;
            ends.Add((rwy.PrimaryName, LatAt(-half), LonAt(-half),
                rwy.Heading, rwy.LengthMeters,
                centreFt - halfRiseFt, centreFt + halfRiseFt));
            ends.Add((rwy.SecondaryName, LatAt(half), LonAt(half),
                (rwy.Heading + 180.0) % 360.0, rwy.LengthMeters,
                centreFt + halfRiseFt, centreFt - halfRiseFt));
            widths[rwy.PrimaryName] = rwy.WidthMeters;
            widths[rwy.SecondaryName] = rwy.WidthMeters;
        }
        return new AirportGround(
            pathfinder.Prepare(nodes, edges,
                snapMeters: 0.5, maxBridgeMeters: 0),
            pathfinder.Prepare(nodes, edges,
                snapMeters: 0.5, maxBridgeMeters: 0,
                includeRunwayEdges: true),
            parkings, new HashSet<int>(), ends, widths);
    }

    /// Test 193: actually fly an ICAO->ICAO plan. Spawns at a
    /// compatible origin stand, taxis to the departure holding
    /// point over the origin Facility graph, lines up through the
    /// taxiway entry, flies the plan guidance, and at destination
    /// vacates + taxis to an assigned stand over the destination
    /// graph (dynamic providers, same machinery as GATE->GATE).
    /// Returns null + reason instead of inventing a route.
    internal static (AircraftManager? Manager, string Detail)
        SpawnIcaoFlight(
            FlightPlan plan,
            SimConnectClient.FacilityAirportLayout originLayout,
            SimConnectClient.FacilityAirportLayout destLayout,
            AircraftInstance aircraft, string[]? exactTitles)
    {
        var originGround = BuildAirportGround(originLayout);
        // Loaded airport shares the global occupied set so local
        // spawns and this flight cannot double-book a stand.
        if (originGround != null && string.Equals(
                plan.Origin.Ident, _airportIdent,
                StringComparison.OrdinalIgnoreCase))
            originGround = originGround with
                { Occupied = _occupiedParkingIds };
        if (originGround == null)
            return (null, "sin grafo de suelo Facility en origen " +
                "(puntos/paths/parkings vacíos): plan dibujado, " +
                "no se inventa taxi");
        var destGround = BuildAirportGround(destLayout);
        if (destGround != null && string.Equals(
                plan.Destination.Ident, _airportIdent,
                StringComparison.OrdinalIgnoreCase))
            destGround = destGround with
                { Occupied = _occupiedParkingIds };
        if (destGround == null)
            return (null, "sin grafo de suelo Facility en destino: " +
                "no podría salir de pista ni llegar a stand");
        // Test 199: arrival elevations from the destination
        // ground layout actually used for exit/stand, stamped
        // into the plan so TransitionToDownwind sets the
        // destination axis (LEMD ~2,000 ft, not origin ~12 ft).
        var arrEnd = destGround.RunwayEnds.FirstOrDefault(r =>
            string.Equals(r.Name, plan.ArrivalRunway.Name,
                StringComparison.OrdinalIgnoreCase));
        if (arrEnd.Name != null)
            plan = plan.WithArrivalElevations(
                arrEnd.ThrElevFt, arrEnd.FarElevFt);
        var depEnd = originGround.RunwayEnds.FirstOrDefault(r =>
            string.Equals(r.Name, plan.DepartureRunway.Name,
                StringComparison.OrdinalIgnoreCase));
        if (depEnd.Name == null)
            return (null, $"pista salida {plan.DepartureRunway.Name} " +
                "no está en el layout Facility de origen");
        var route = FindTestTaxiRoute(
            originGround.TaxiGraph, aircraft,
            depEnd.Lat, depEnd.Lon, depEnd.Heading, originGround,
            depEnd.Length);
        if (route == null)
            return (null, "sin ruta stand→holding coherente en " +
                "origen para este tipo (stand compatible o " +
                "holding point no encontrados)");
        var (path, startNode, endNode, stand) = route.Value;
        var lineUp = BuildLineUpRoute(
            path, depEnd, aircraft, originGround);
        if (lineUp.Route.Count == 0 ||
            Math.Abs(RunwaySideMeters(
                lineUp.Route[^1].Latitude,
                lineUp.Route[^1].Longitude,
                depEnd.Lat, depEnd.Lon, depEnd.Heading)) > 8.0)
            return (null, "sin entrada a pista por taxiway en " +
                "origen (line-up no llega al eje): no se inventa " +
                "una diagonal");
        if (_loggerFactory == null || _simConnect == null)
            return (null, "app aún sin inicializar");
        var m = new AircraftManager(
            _loggerFactory.CreateLogger<AircraftManager>(),
            _simConnect, _nextRequestOffset);
        _nextRequestOffset += 10;
        m.Profile = aircraft;
        if (exactTitles is { Length: > 0 })
        {
            m.ExactSpawnTitles = exactTitles;
            m.ExactSpawnTitle = exactTitles[0];
        }
        m.Identity = _codeEngine.Reserve(m.Profile.Type);
        m.Callsign = m.Identity.Callsign;
        m.IsRemoteFlightPlanFlight =
            !string.Equals(plan.Origin.Ident, _airportIdent,
                StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(plan.Destination.Ident, _airportIdent,
                StringComparison.OrdinalIgnoreCase);
        m.SetGroundAltitudeFt(plan.Origin.ElevationFt);
        if (_fleet.Count > 0)
        {
            m.WindDirectionDeg = _fleet[0].WindDirectionDeg;
            m.WindSpeedKt = _fleet[0].WindSpeedKt;
            m.WindGustKt = _fleet[0].WindGustKt;
        }
        m.RegisterDataDefinitions();
        _fleet.Add(m);
        _selectedAircraft = _fleet.Count - 1;
        _fleetListBox?.Items.Add(m.Callsign);
        if (_fleetListBox != null)
            _fleetListBox.SelectedIndex = _selectedAircraft;
        if (stand != null)
            originGround.Occupied.Add(stand.ParkingId);
        m.OriginStand = stand == null
            ? startNode.NodeId : StandAllocator.Describe(stand);
        m.StandParkingId = stand?.ParkingId ?? -1;
        m.RunwayExitProvider = (lat, lon, heading) =>
            FindRunwayExitRoute(lat, lon, heading, aircraft,
                destGround);
        m.StandRouteProvider = (lat, lon) =>
        {
            var assigned = AssignArrivalStand(lat, lon, aircraft,
                ground: destGround);
            if (assigned != null)
            {
                var spot = destGround.Parkings.FirstOrDefault(
                    pk => pk.ParkingId == assigned.Value.ParkingId);
                if (spot != null)
                    m.ArrivalStandPose = (spot.Latitude,
                        spot.Longitude, spot.Heading);
            }
            return assigned;
        };
        m.ArrivalReplanProvider =
            (lat, lon, heading, remaining, parkingId) =>
                ReplanArrivalRoute(lat, lon, heading, remaining,
                    parkingId, aircraft, destGround);
        m.SetFlightPlan(plan);
        m.DepartureTime = DateTime.Now;
        m.ArrivalTime = DateTime.Now +
            plan.EstimatedEnrouteTime + TimeSpan.FromMinutes(15);
        m.SetTaxiPath(path);
        m.SetLineUpPath(lineUp.Route);
        m.SetRunwayAxis(depEnd.Lat, depEnd.Lon, depEnd.Heading,
            depEnd.Length, depEnd.ThrElevFt, depEnd.FarElevFt);
        m.AssignedRunway = depEnd.Name;
        var heading = Bearing(path[0].Latitude, path[0].Longitude,
            path[Math.Min(2, path.Count - 1)].Latitude,
            path[Math.Min(2, path.Count - 1)].Longitude);
        m.SpawnAtParking(path[0].Latitude, path[0].Longitude,
            stand?.Heading ?? heading);
        _pendingStarts.Add((DateTime.UtcNow.AddSeconds(2.5),
            () => m.StartTaxiOut(), m));
        Log.Information(
            "🧭 ICAO→ICAO volando: {Callsign} {From} stand " +
            "{Stand} → RWY {Rwy} → {To} (stand destino se asigna " +
            "al salir de pista)", m.Callsign, plan.Origin.Ident,
            m.OriginStand, depEnd.Name, plan.Destination.Ident);
        return (m, $"{m.Callsign} en stand {m.OriginStand} de " +
            $"{plan.Origin.Ident}, taxi a RWY {depEnd.Name}, " +
            $"vuelo a {plan.Destination.Ident} y stand al llegar");
    }

    private static string? ParkingNameText(int name) => name switch
    {
        0 => null, 1 => "PARKING", 2 => "N", 3 => "NE", 4 => "E",
        5 => "SE", 6 => "S", 7 => "SW", 8 => "W", 9 => "NW",
        10 => "GATE", 11 => "DOCK",
        >= 12 and <= 37 => ((char)('A' + name - 12)).ToString(),
        _ => null
    };

    // How many runway centrelines a taxi route geometrically
    // crosses. Taxiway edges that cross a runway exist in the
    // graph (real crossing taxiways), so edge type alone does not
    // catch them; segment intersection does.
    // Sharp turns in a route, in equivalent metres: a route that
    // loops around an apron or U-turns onto the runway is not a
    // coherent clearance even if it is short.
    private static double RouteTurnPenaltyMeters(List<TaxiNode> path)
    {
        // Simplify first: graph nodes can sit a few metres apart,
        // and raw bearings between them invent sharp turns that
        // are not in the clearance. Keep anchors >= 20 m apart.
        var anchors = new List<TaxiNode>();
        foreach (var node in path)
        {
            if (anchors.Count == 0 ||
                PreparedTaxiGraph.DistanceMeters(anchors[^1], node) >= 20.0)
                anchors.Add(node);
        }
        if (path.Count > 0 &&
            (anchors.Count == 0 || anchors[^1] != path[^1]))
            anchors.Add(path[^1]);

        var penalty = 0.0;
        for (var i = 1; i + 1 < anchors.Count; i++)
        {
            // Local metres, not raw degrees: a degree of longitude
            // is shorter than a degree of latitude, so degree-space
            // bearings distort every turn angle.
            var metersPerDegreeLon = 111320.0 * Math.Cos(
                anchors[i].Latitude * Math.PI / 180.0);
            var inBearing = Math.Atan2(
                (anchors[i].Longitude - anchors[i - 1].Longitude) *
                    metersPerDegreeLon,
                (anchors[i].Latitude - anchors[i - 1].Latitude) * 111320.0);
            var outBearing = Math.Atan2(
                (anchors[i + 1].Longitude - anchors[i].Longitude) *
                    metersPerDegreeLon,
                (anchors[i + 1].Latitude - anchors[i].Latitude) * 111320.0);
            var turn = Math.Abs(
                (outBearing - inBearing) * 180.0 / Math.PI);
            if (turn > 180) turn = 360 - turn;
            // A hairpin is not bought back with a few hundred
            // metres of shorter taxi: near-hard, but still a
            // fallback when it is the only route that exists.
            if (turn > 120) penalty += 1000.0;
            else if (turn > 75) penalty += 200.0;
            else if (turn > 45) penalty += 50.0;
        }
        return penalty;
    }

    // Holding point -> runway centreline, over real taxiway/runway
    // edges, ending inside the runway past the threshold. Runs for
    // every candidate during joint selection so the entry turn is
    // part of the score, not an afterthought on the winner.

    // ======================= LINE-UP / BACKTRACK =======================
    // Claude's runway-entry engine (2026-12-21), wired in Test 116:
    // Test 115 added the follower in AircraftManager but nothing ever
    // called SetLineUpPath, so the aircraft kept driving the old
    // straight chord and the yellow line stayed a drawing.

    private readonly record struct LineUpDecision(
        bool Backtrack, double RequiredM, double DirectM, double FullM,
        string Reason);

    // Along: m from the runway origin towards the takeoff end.
    // Cross: m to the right of the runway heading.
    private static (double Along, double Cross) RunwayCoords(
        double lat, double lon,
        (string Name, double Lat, double Lon, double Heading,
            double Length, double ThrElevFt, double FarElevFt) rwy)
    {
        var east = (lon - rwy.Lon) * 111320.0 *
            Math.Cos(rwy.Lat * Math.PI / 180.0);
        var north = (lat - rwy.Lat) * 111320.0;
        var h = rwy.Heading * Math.PI / 180.0;
        return (east * Math.Sin(h) + north * Math.Cos(h),
                east * Math.Cos(h) - north * Math.Sin(h));
    }

    private static TaxiNode RwyNode(
        string id,
        (string Name, double Lat, double Lon, double Heading,
            double Length, double ThrElevFt, double FarElevFt) rwy,
        double along, double rightMeters = 0.0)
    {
        var (lat, lon) = OffsetMeters(rwy.Lat, rwy.Lon, rwy.Heading, along);
        if (rightMeters != 0.0)
            (lat, lon) = OffsetMeters(lat, lon, rwy.Heading + 90.0,
                rightMeters);
        return new TaxiNode
        {
            NodeId = id, Latitude = lat, Longitude = lon,
            NodeType = "RUNWAY"
        };
    }

    private static double TurnRadiusMeters(AircraftTypeProfile t) =>
        0.55 * t.LengthMeters; // heuristic

    // Runway "lost" aligning after a turn of turnDeg (180 = U-turn).
    private static double LineUpLossMeters(
        AircraftTypeProfile t, double turnDeg)
    {
        var r = TurnRadiusMeters(t);
        var half = Math.Clamp(turnDeg, 0.0, 179.0) * Math.PI / 360.0;
        return Math.Min(r * Math.Tan(half),
            2.0 * r + 0.5 * t.LengthMeters);
    }

    // Test 194: price of a holding point for this flight's
    // entry plan (see PlanDepartureEntry). Full-length flights
    // pay heavily past the threshold end; a medium pays 0.45 m
    // of taxi per metre of runway sacrificed, and past its
    // MaxJoin (needs backtrack) it is a last resort.
    private static double EntryHoldingPenalty(
        AircraftInstance ac,
        (string Name, double Lat, double Lon, double Heading,
            double Length, double ThrElevFt, double FarElevFt) rwy,
        TaxiNode hold)
    {
        var plan = ac.PlanDepartureEntry(rwy.Length);
        var (along, _) = RunwayCoords(
            hold.Latitude, hold.Longitude, rwy);
        var sacrificed = Math.Max(0.0, along);
        return plan.FullLength
            ? sacrificed <= plan.MaxJoinAlongMeters
                ? sacrificed * 2.0
                : 8000.0 + (sacrificed -
                    plan.MaxJoinAlongMeters) * 20.0
            : sacrificed <= plan.MaxJoinAlongMeters
                ? sacrificed * 0.45
                : 8000.0 + (sacrificed -
                    plan.MaxJoinAlongMeters) * 10.0;
    }

    private static LineUpDecision DecideLineUp(
        AircraftInstance ac, double runwayLengthM, double runwayWidthM,
        double joinAlongM, double turnForwardDeg)
    {
        var t = ac.Type;
        // Test 194: entry by size/weight/required runway. A
        // heavy (or any flight needing most of this runway)
        // starts at the threshold end: if its entry joins past
        // it, backtrack for the full length instead of accepting
        // the medium's intersection. A medium goes direct only
        // with planning distance + buffer still ahead.
        var entry = ac.PlanDepartureEntry(runwayLengthM);
        var required = entry.PlanningRequiredMeters;
        var direct = runwayLengthM - Math.Max(joinAlongM, 0.0)
            - LineUpLossMeters(t, turnForwardDeg);
        var full = runwayLengthM - LineUpLossMeters(t, 180.0);
        var uTurnFits = runwayWidthM >= 2.0 * TurnRadiusMeters(t) + 4.0;
        if (entry.FullLength &&
            joinAlongM > entry.MaxJoinAlongMeters)
            // Test 199: Backtrack ALWAYS in this branch. With
            // Backtrack=uTurnFits a heavy whose U-turn did not
            // fit the width formula silently departed from
            // the intersection while the Reason claimed it
            // needed the runway end. The backtrack arc is
            // built at radius width/2-2, so it fits the
            // pavement by construction; full length wins.
            return new LineUpDecision(true, required, direct,
                full, uTurnFits
                    ? $"{entry.Reason}: backtrack al origen"
                    : $"{entry.Reason}: backtrack al origen " +
                      "(U estrecha, arco a width/2-2; nunca " +
                      "salida por intersección)");
        if (full - direct < 60.0)
            return new LineUpDecision(false, required, direct, full,
                "entrada junto al origen: backtrack no aporta");
        if (direct < required + entry.IntersectionBufferMeters)
            return new LineUpDecision(true, required, direct, full,
                uTurnFits ? "desde la entrada no llega: backtrack"
                    : "no llega y la vuelta en U no cabe: hace falta zona de giro");
        if (turnForwardDeg > 100.0 && uTurnFits)
            return new LineUpDecision(true, required, direct, full,
                "entrada en ángulo obtuso: backtrack con arco, no pivote");
        return new LineUpDecision(false, required, direct, full,
            entry.FullLength
                ? $"{entry.Reason}: entrada en cabecera"
                : $"intersección: quedan {direct:F0} m >= " +
                  $"{required + entry.IntersectionBufferMeters:F0} m");
    }

    // Hold-short -> centreline node over real graph edges; without a
    // graph path, extend the last taxi leg to the axis, or a short
    // perpendicular when that leg runs parallel to the runway.
    private static List<TaxiNode> BuildRunwayEntry(
        List<TaxiNode> taxiPath,
        (string Name, double Lat, double Lon, double Heading,
            double Length, double ThrElevFt, double FarElevFt) rwy,
        AircraftInstance ac, AirportGround? ground = null)
    {
        var hold = taxiPath[^1];
        var (holdAlong, holdCross) = RunwayCoords(
            hold.Latitude, hold.Longitude, rwy);
        // Test 188 (Jon screenshot): a hold node merely within
        // 30 m of the axis is NOT an entry. Accepting it made
        // BuildLineUpRoute append a straight perpendicular chord
        // RWY-JOIN -> RWY-LINEUP across the entry corner. Only a
        // hold already ON the centreline is its own entry; every
        // other hold must reach the runway over graph edges.
        if (Math.Abs(holdCross) <= 3.0)
            return new List<TaxiNode> { hold };

        List<TaxiNode>? best = null;
        var bestCost = double.MaxValue;
        var runwayGraph = ground?.RunwayGraph ?? _runwayGraph;
        if (runwayGraph != null)
        {
            var targets = runwayGraph.Nodes
                .Where(n =>
                {
                    var (a0, c0) = RunwayCoords(n.Latitude, n.Longitude, rwy);
                    return Math.Abs(c0) < 30.0 && a0 > -50.0 &&
                        a0 < rwy.Length * 0.6;
                })
                .OrderBy(n => PreparedTaxiGraph.DistanceMeters(n, hold))
                .Take(8)
                .ToList();
            foreach (var target in targets)
            {
                var straight = PreparedTaxiGraph.DistanceMeters(target, hold);
                var p = runwayGraph.FindPathNodes(hold.NodeId, target.NodeId,
                    ac.Type.MinimumTaxiwayWidthMeters,
                    5.0 * ac.Type.WingspanMeters / 35.8);
                if (p is not { Count: >= 2 } ||
                    CountRunwayCrossings(p, ground?.RunwayEnds) > 1)
                    continue;
                var plen = PathLengthMeters(p);
                // A real entry taxiway curves; the old tight
                // detour cap rejected curved entries and left
                // only the chord. Allow a genuinely curved leg.
                if (plen > 4.0 * straight + 150.0) continue;
                var (a1, c1) = RunwayCoords(
                    target.Latitude, target.Longitude, rwy);
                // Test 194: a full-length flight pays heavily
                // for every metre joined past the threshold, so
                // its entry is the runway-end taxiway, not the
                // intersection a medium would accept.
                var entryPlan = ac.PlanDepartureEntry(rwy.Length);
                var alongWeight = entryPlan.FullLength ? 6.0 : 0.5;
                var cost = plen + RouteTurnPenaltyMeters(p) +
                    alongWeight * Math.Max(a1, 0.0) +
                    2.0 * Math.Abs(c1);
                if (cost < bestCost) { bestCost = cost; best = p; }
            }
        }
        if (best != null) return best;
        // Test 186 (Jon): runway entry ONLY through the taxiway
        // graph. No synthetic perpendicular/prolongation: without
        // a graph path the aircraft holds short and the log says
        // why, instead of driving straight/diagonal to the axis.
        Log.Warning("Runway entry: {Hold} a {Cross:F0} m del eje y " +
            "sin camino en el grafo; sin entrada, espera en holding",
            hold.NodeId, Math.Abs(holdCross));
        return new List<TaxiNode> { hold };
    }


    // Test 188: round every real corner of the graph entry with a
    // sampled fillet (quadratic Bezier through the corner node),
    // like the painted taxiway centreline. Sparse Facility nodes
    // joined by straight chords cut the entry curve in Jon's
    // screenshot; the driven/drawn route now follows the curve.
    // Cut is capped so the fillet stays on the entry pavement.
    private static List<TaxiNode> FilletEntryCorners(
        List<TaxiNode> entry, AircraftTypeProfile t)
    {
        if (entry.Count < 3) return entry;
        var outNodes = new List<TaxiNode> { entry[0] };
        for (var i = 1; i + 1 < entry.Count; i++)
        {
            var a = entry[i - 1]; var b = entry[i];
            var c = entry[i + 1];
            var inBrg = Bearing(a.Latitude, a.Longitude,
                b.Latitude, b.Longitude);
            var outBrg = Bearing(b.Latitude, b.Longitude,
                c.Latitude, c.Longitude);
            var turn = Math.Abs(WrapDeg(outBrg - inBrg));
            var lenIn = PreparedTaxiGraph.DistanceMeters(a, b);
            var lenOut = PreparedTaxiGraph.DistanceMeters(b, c);
            if (turn < 8.0 || lenIn < 12.0 || lenOut < 12.0)
            { outNodes.Add(b); continue; }
            var radius = Math.Clamp(
                0.45 * t.LengthMeters, 12.0, 30.0);
            var cut = Math.Min(
                radius * Math.Tan(
                    Math.Min(turn, 150.0) * Math.PI / 360.0),
                0.38 * Math.Min(lenIn, lenOut));
            cut = Math.Min(cut, 26.0);
            if (cut < 3.0) { outNodes.Add(b); continue; }
            var (pLat, pLon) = OffsetMeters(
                b.Latitude, b.Longitude, inBrg + 180.0, cut);
            var (qLat, qLon) = OffsetMeters(
                b.Latitude, b.Longitude, outBrg, cut);
            for (var k = 0; k <= 8; k++)
            {
                var f = k / 8.0; var g = 1.0 - f;
                outNodes.Add(new TaxiNode
                {
                    NodeId = $"RWY-ENTRY-FILLET{i}-{k}",
                    Latitude = g * g * pLat +
                        2 * g * f * b.Latitude + f * f * qLat,
                    Longitude = g * g * pLon +
                        2 * g * f * b.Longitude + f * f * qLon,
                    NodeType = "RUNWAY_ENTRY_ARC"
                });
            }
        }
        outNodes.Add(entry[^1]);
        return outNodes;
    }

    // Test 188: tangent arc (cubic Bezier in runway coords) from
    // the last graph entry node onto the centreline / backtrack
    // lane. Initial tangent = last taxiway leg, final tangent =
    // runway heading (or its opposite for backtrack), so the
    // aircraft rolls through the painted entry curve instead of
    // the old straight RWY-JOIN chord.
    private static List<TaxiNode> EntryTangentArc(
        (string Name, double Lat, double Lon, double Heading,
            double Length, double ThrElevFt, double FarElevFt) rwy,
        double fromAlong, double fromCross, double fromHeadingDeg,
        double toAlong, double toCross, double toHeadingDeg,
        AircraftTypeProfile t)
    {
        (double A, double C) Vec(double headingDeg)
        {
            var d = WrapDeg(headingDeg - rwy.Heading) *
                Math.PI / 180.0;
            return (Math.Cos(d), Math.Sin(d));
        }
        var v0 = Vec(fromHeadingDeg);
        var v1 = Vec(toHeadingDeg);
        var dist = Math.Sqrt(
            Math.Pow(toAlong - fromAlong, 2) +
            Math.Pow(toCross - fromCross, 2));
        var handle = Math.Clamp(
            Math.Max(dist * 0.55,
                0.6 * t.LengthMeters), 14.0, 90.0);
        var c0 = (A: fromAlong + v0.A * handle,
                  C: fromCross + v0.C * handle);
        var c1 = (A: toAlong - v1.A * handle,
                  C: toCross - v1.C * handle);
        var nodes = new List<TaxiNode>();
        for (var k = 1; k <= 16; k++)
        {
            var f = k / 16.0; var g = 1.0 - f;
            var along = g * g * g * fromAlong +
                3 * g * g * f * c0.A + 3 * g * f * f * c1.A +
                f * f * f * toAlong;
            var cross = g * g * g * fromCross +
                3 * g * g * f * c0.C + 3 * g * f * f * c1.C +
                f * f * f * toCross;
            nodes.Add(RwyNode($"RWY-ENTRY-ARC{k}", rwy,
                along, cross));
            nodes[^1].NodeType = "RUNWAY_ENTRY_ARC";
        }
        return nodes;
    }

    private static (List<TaxiNode> Route, LineUpDecision Decision)
        BuildLineUpRoute(
            List<TaxiNode> taxiPath,
            (string Name, double Lat, double Lon, double Heading,
                double Length, double ThrElevFt, double FarElevFt) rwy,
            AircraftInstance ac, AirportGround? ground = null)
    {
        var t = ac.Type;
        var entry = BuildRunwayEntry(taxiPath, rwy, ac, ground);
        var join = entry[^1];
        var (joinAlong, joinCross) = RunwayCoords(
            join.Latitude, join.Longitude, rwy);
        if (Math.Abs(joinCross) > 30.0)
        {
            Log.Error(
                "Line-up: sin entrada fiable a pista desde {Hold}; " +
                "no se inventa ruta", join.NodeId);
            return (entry,
                new LineUpDecision(false, 0, 0, 0, "sin entrada"));
        }

        var approach = entry.Count >= 2 ? entry : taxiPath;
        var legHdg = approach.Count >= 2
            ? Bearing(approach[^2].Latitude, approach[^2].Longitude,
                      approach[^1].Latitude, approach[^1].Longitude)
            : rwy.Heading;
        var turnFwd = Math.Abs(WrapDeg(legHdg - rwy.Heading));
        var width = (ground?.RunwayWidths ?? _runwayWidthM)
            .TryGetValue(rwy.Name ?? "", out var w) &&
            w > 0 ? w : 45.0;
        var decision = DecideLineUp(
            ac, rwy.Length, width, joinAlong, turnFwd);

        var route = FilletEntryCorners(entry, t);
        if (decision.Backtrack)
        {
            var loss180 = LineUpLossMeters(t, 180.0);
            // Smooth U-turn arc like the painted turning pad,
            // offset to the side instead of pivoting on the spot.
            var side = joinCross >= 0 ? 1.0 : -1.0;
            var radius = Math.Max(18.0, width / 2.0 - 2.0);
            // Lane back along the runway from the actual join
            // point (not a diagonal to the threshold arc), then
            // the turning-pad arc at the end.
            var laneCross = side * Math.Min(radius, Math.Abs(joinCross));
            var laneFrom = Math.Max(joinAlong, loss180);
            // Curve from the taxiway leg onto the backtrack lane
            // heading back down the runway; no straight join.
            route.AddRange(EntryTangentArc(rwy,
                joinAlong, joinCross, legHdg,
                laneFrom, laneCross, rwy.Heading + 180.0, t));
            for (var a = laneFrom - 80; a > loss180 + 40; a -= 80)
                route.Add(RwyNode("RWY-BACKTRACK", rwy, a, laneCross));
            for (var i = 1; i <= 12; i++)
            {
                var frac = i / 12.0;
                var along = loss180 - 0.5 * loss180 *
                    (1.0 - Math.Cos(frac * Math.PI));
                var cross = side * radius *
                    Math.Sin(frac * Math.PI);
                route.Add(RwyNode($"RWY-ARC{i}", rwy,
                    Math.Max(along, 0), cross));
            }
            route.Add(RwyNode("RWY-LINEUP", rwy, loss180));
        }
        else
        {
            // End the arc far enough ahead that the fillet from
            // the taxiway leg onto the axis is a real curve at
            // this type's turn radius, not a chord.
            var lineupAlong = Math.Max(
                Math.Max(joinAlong, 0.0) +
                    LineUpLossMeters(t, turnFwd),
                joinAlong + Math.Abs(joinCross) * 1.15 +
                    0.5 * t.LengthMeters);
            if (Math.Abs(joinCross) <= 3.0 &&
                Math.Abs(WrapDeg(legHdg - rwy.Heading)) <= 8.0)
            {
                route.Add(RwyNode("RWY-LINEUP", rwy, lineupAlong));
            }
            else
            {
                route.AddRange(EntryTangentArc(rwy,
                    joinAlong, joinCross, legHdg,
                    lineupAlong, 0.0, rwy.Heading, t));
                route[^1] = RwyNode("RWY-LINEUP", rwy, lineupAlong);
            }
        }
        return (route, decision);
    }

    private static void DrawLineUp(List<TaxiNode> nodes)
    {
        _lastLineUpPath = nodes;
        if (_lineupLine == null) return;
        RunOnUi(() =>
        {
            if (_lineupLine == null) return;
            _lineupLine.Points = new PointCollection(nodes.Select(n =>
            {
                var (x, y) = ToWorldMeters(n.Latitude, n.Longitude);
                return new Point(x, y);
            }));
            if (_lineupCasing != null)
                _lineupCasing.Points = _lineupLine.Points;
        });
    }

    private static List<TaxiNode> AppendRunwayEntry(
        List<TaxiNode> taxiPath, TaxiNode endNode,
        (string Name, double Lat, double Lon, double Heading,
            double Length, double ThrElevFt, double FarElevFt) rwy,
        AircraftInstance aircraft)
    {
        var path = new List<TaxiNode>(taxiPath);
        if (_runwayGraph != null)
        {
            var hRad = rwy.Heading * Math.PI / 180.0;
            var entryLat = rwy.Lat + 150 / 111320.0 * Math.Cos(hRad);
            var entryLon = rwy.Lon + 150 / (111320.0 * Math.Cos(rwy.Lat * Math.PI / 180.0)) * Math.Sin(hRad);
            // Entry node must lie ON the runway (incident to a
            // RUNWAY edge): the merely nearest node can be on
            // the parallel taxiway, and line-up then drives
            // straight across the grass to the threshold.
            var runwayNodeIds = new HashSet<string>();
            if (_taxiEdges != null)
                foreach (var edge in _taxiEdges)
                {
                    if (edge.PathType == null ||
                        !edge.PathType.Contains(
                            "RUNWAY",
                            StringComparison.OrdinalIgnoreCase))
                        continue;
                    var fromId = _runwayGraph.CanonicalId(
                        edge.FromNodeId);
                    var toId = _runwayGraph.CanonicalId(
                        edge.ToNodeId);
                    if (fromId != null) runwayNodeIds.Add(fromId);
                    if (toId != null) runwayNodeIds.Add(toId);
                }
            var entryCandidates = runwayNodeIds.Count > 0
                ? _runwayGraph.Nodes.Where(
                    n => runwayNodeIds.Contains(n.NodeId))
                : _runwayGraph.Nodes;
            // On the centreline, not just incident to a
            // runway edge: crossing links touch the runway
            // at its edge and the entry path then overshoots
            // across it to the far taxiway.
            var entryNode = entryCandidates
                .Where(n => Math.Abs(RunwaySideMeters(
                    n.Latitude, n.Longitude,
                    rwy.Lat, rwy.Lon, rwy.Heading)) < 30.0)
                .OrderBy(n => PreparedTaxiGraph.DistanceMeters(
                    n.Latitude, n.Longitude, entryLat, entryLon))
                .FirstOrDefault();
            var entryPath = entryNode == null ? null
                : _runwayGraph.FindPathNodes(
                    endNode.NodeId, entryNode.NodeId,
                    aircraft.Type.MinimumTaxiwayWidthMeters,
                    5.0 * aircraft.Type.WingspanMeters / 35.8);
            if (entryPath is { Count: > 1 } &&
                CountRunwayCrossings(entryPath) <= 1)
            {
                path = path.Concat(entryPath.Skip(1)).ToList();
                Log.Information("Runway entry path: {Count} nodes to {Entry}",
                                entryPath.Count, entryNode!.NodeId);
            }
            else
            {
                Log.Warning("No runway entry path from {End}: entryNode={Entry}, nodes={Count}, crossings={Cross}",
                    endNode.NodeId, entryNode?.NodeId ?? "none",
                    entryPath?.Count ?? 0,
                    entryPath == null ? -1 : CountRunwayCrossings(entryPath));
            }
        }
        // The taxi route must end INSIDE the runway, on the
        // centreline past the threshold: ending at the
        // holding point leaves the aircraft short of the
        // runway and the line-up gets lost.
        // Only append it if the route does not already end
        // further down the runway: appending a point behind
        // the entry node would send the aircraft backwards.
        // Test 188: no synthetic centreline node is ever
        // appended here (the old if(false) chord is deleted);
        // entry to the axis is BuildLineUpRoute's tangent arc
        // over the graph entry, driven in LineUp state.
        return path;
    }

    private static int CountRunwayCrossings(List<TaxiNode> path,
        List<(string Name,double Lat,double Lon,double Heading,double Length,double ThrElevFt,double FarElevFt)>? ends = null)
    {
        var runwayEnds = ends ?? _runwayEnds;
        var crossings = 0;
        for (var r = 0; r + 1 < runwayEnds.Count; r += 2)
        {
            var a = ToWorldMeters(runwayEnds[r].Lat, runwayEnds[r].Lon);
            var b = ToWorldMeters(
                runwayEnds[r + 1].Lat, runwayEnds[r + 1].Lon);
            for (var i = 0; i + 1 < path.Count; i++)
            {
                var p1 = ToWorldMeters(
                    path[i].Latitude, path[i].Longitude);
                var p2 = ToWorldMeters(
                    path[i + 1].Latitude, path[i + 1].Longitude);
                if (SegmentsIntersect(a, b, p1, p2)) crossings++;
                // Touch crossing: scenery often splits the crossing
                // at a node ON the centreline, so neither segment
                // strictly intersects it. Count arriving at such a
                // node from off the line.
                else if (DistanceToSegmentMeters(p2, a, b) < 5.0 &&
                         DistanceToSegmentMeters(p1, a, b) >= 5.0)
                    crossings++;
            }
        }
        return crossings;
    }

    private static double DistanceToSegmentMeters(
        (double X, double Y) p, (double X, double Y) a,
        (double X, double Y) b)
    {
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        var len2 = dx * dx + dy * dy;
        var t = len2 == 0 ? 0 :
            Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / len2,
                       0.0, 1.0);
        var cx = a.X + t * dx - p.X;
        var cy = a.Y + t * dy - p.Y;
        return Math.Sqrt(cx * cx + cy * cy);
    }

    private static bool SegmentsIntersect(
        (double X, double Y) a, (double X, double Y) b,
        (double X, double Y) c, (double X, double Y) d)
    {
        double Cross((double X, double Y) o,
                     (double X, double Y) p,
                     (double X, double Y) q) =>
            (p.X - o.X) * (q.Y - o.Y) - (p.Y - o.Y) * (q.X - o.X);
        var d1 = Cross(c, d, a);
        var d2 = Cross(c, d, b);
        var d3 = Cross(a, b, c);
        var d4 = Cross(a, b, d);
        return ((d1 > 0) != (d2 > 0)) && ((d3 > 0) != (d4 > 0));
    }

    private static (List<TaxiNode> Path, TaxiNode Start, TaxiNode End,
        Parking? Stand)? FindTestTaxiRoute(
        PreparedTaxiGraph graph, AircraftInstance aircraft,
        double? nearLat = null, double? nearLon = null,
        double? runwayHeadingDeg = null,
        AirportGround? ground = null,
        double runwayLengthM = 0.0)
    {
        var parkings = ground?.Parkings ?? _parkings;
        var occupied = ground?.Occupied ?? _occupiedParkingIds;
        var random = new Random();
        // Stand allocation by role and size: an A320 only spawns on
        // passenger gates that fit its wingspan, smallest sufficient
        // first so heavy gates stay free. Random among the best few
        // so tests do not always use the same stand.
        var ranked = parkings == null
            ? new List<Parking>()
            : StandAllocator.RankedStands(
                parkings, aircraft, occupied);
        var nodeByParking = graph.Nodes
            .Where(n => n.ParkingId.HasValue)
            .GroupBy(n => n.ParkingId!.Value)
            .ToDictionary(g => g.Key, g => g.First());
        var standByNode = new Dictionary<string, Parking>();
        var starts = new List<TaxiNode>();
        foreach (var stand in ranked.Take(24))
        {
            if (!nodeByParking.TryGetValue(stand.ParkingId, out var node))
                continue;
            starts.Add(node);
            standByNode[node.NodeId] = stand;
        }
        Log.Information(
            "🅿 Stand allocation for {Type} (span {Span:F1} m, needs " +
            "r>={Radius:F1} m): {Compatible} compatible of {Total} parkings; " +
            "best: {Best}",
            aircraft.Type.IcaoType, aircraft.Type.WingspanMeters,
            aircraft.Type.RequiredStandRadiusMeters,
            ranked.Count, parkings?.Count ?? 0,
            string.Join(", ", ranked.Take(5).Select(StandAllocator.Describe)));
        if (starts.Count == 0)
        {
            // Compatible stands exist but all are taken: wait for
            // one to free instead of spawning on cargo/GA or on
            // top of another aircraft. The any-parking fallback
            // stays only for scenery whose stand types classify
            // as unknown, where no stand is ever "compatible".
            var compatibleIgnoringOccupied = parkings == null
                ? 0
                : StandAllocator.RankedStands(parkings, aircraft).Count;
            if (compatibleIgnoringOccupied > 0)
            {
                Log.Warning(
                    "All {Count} compatible stands occupied; " +
                    "not spawning {Type} on an incompatible stand",
                    compatibleIgnoringOccupied, aircraft.Type.IcaoType);
                return null;
            }
            Log.Warning("No compatible stand for {Type}; falling back to " +
                        "any free parking node", aircraft.Type.IcaoType);
            starts = graph.Nodes
                .Where(n => (n.NodeType == "P" || n.ParkingId.HasValue) &&
                    !(n.ParkingId.HasValue &&
                      occupied.Contains(n.ParkingId.Value)))
                .OrderBy(_ => random.Next())
                .ToList();
        }
        var holdShorts = graph.Nodes
            .Where(n => n.NodeType == "HSND")
            .ToList();
        if (nearLat.HasValue && nearLon.HasValue)
        {
            // Holding point of the selected runway: nearest HSND nodes
            // to its threshold, so line-up is a short straight entry.
            // Keep a wider pool: the same-side filter below discards
            // holding points across the runway, which would force the
            // taxi route to cross the runway just to line up.
            // Test 194: holding pool by entry plan. Full-length
            // flights (heavy / needs most of the runway) only
            // get threshold-end holdings; a medium also gets
            // intersection holdings, but only as far along as
            // its required distance + buffer still fits ahead.
            // Before, everyone shared -300..+500 m and the
            // shortest taxi won, so a heavy joined where a
            // medium would (Jon's EGLL 27R screenshot).
            var entryPlan = aircraft.PlanDepartureEntry(
                runwayLengthM);
            var maxAlong = entryPlan.FullLength
                ? 500.0
                : Math.Min(
                    entryPlan.MaxJoinAlongMeters + 400.0,
                    runwayLengthM > 0
                        ? runwayLengthM * 0.6 : 500.0);
            Log.Information(
                "🛫 Entry {Type} TOW {Tow:F0} t: {Kind} " +
                "({Reason}), holding hasta {Max:F0} m del umbral",
                aircraft.Type.IcaoType,
                aircraft.TakeoffWeightKg / 1000.0,
                entryPlan.Kind, entryPlan.Reason, maxAlong);
            holdShorts = holdShorts
                .Where(n =>
                {
                    if (!runwayHeadingDeg.HasValue) return true;
                    var hRad = runwayHeadingDeg.Value * Math.PI / 180.0;
                    var east = (n.Longitude - nearLon.Value) * 111320.0 *
                        Math.Cos(nearLat.Value * Math.PI / 180.0);
                    var north = (n.Latitude - nearLat.Value) * 111320.0;
                    var along = east * Math.Sin(hRad) +
                                north * Math.Cos(hRad);
                    var cross = east * Math.Cos(hRad) -
                                north * Math.Sin(hRad);
                    return along > -400.0 && along < maxAlong &&
                           Math.Abs(cross) < 300.0;
                })
                .OrderBy(n => Math.Pow(n.Latitude - nearLat.Value, 2) +
                              Math.Pow(n.Longitude - nearLon.Value, 2))
                .Take(40)
                .ToList();
        }

        if (starts.Count == 0 || holdShorts.Count == 0)
        {
            Log.Warning("Taxi test needs P and HSND nodes; found {Starts} P, {Ends} HSND",
                        starts.Count, holdShorts.Count);
            return null;
        }

        // Coherent taxi clearance, like real ATC: assigned runway,
        // route via named taxiways, hold short at the holding point.
        // Evaluate stand/holding-point combinations and take the
        // shortest valid route; a route far longer than the direct
        // distance is a detour, not a taxi clearance, and is rejected
        // while any coherent alternative exists. No randomness: the
        // same stand and runway always produce the same clearance.
        (List<TaxiNode> Path, TaxiNode Start, TaxiNode End, Parking? Stand)?
            best = null;
        var bestScore = double.MaxValue;

        foreach (var start in starts.Take(24))
        {
            var usableHoldShorts = holdShorts;
            if (nearLat.HasValue && nearLon.HasValue &&
                runwayHeadingDeg.HasValue)
            {
                var startSide = RunwaySideMeters(
                    start.Latitude, start.Longitude,
                    nearLat.Value, nearLon.Value, runwayHeadingDeg.Value);
                var sameSide = holdShorts
                    .Where(end =>
                    {
                        var endSide = RunwaySideMeters(
                            end.Latitude, end.Longitude,
                            nearLat.Value, nearLon.Value,
                            runwayHeadingDeg.Value);
                        return Math.Sign(endSide) ==
                               Math.Sign(startSide);
                    })
                    .ToList();
                if (sameSide.Count > 0)
                    usableHoldShorts = sameSide;
            }

            foreach (var end in usableHoldShorts.Take(24))
            {
                var straight = PreparedTaxiGraph.DistanceMeters(start, end);
                if (straight < 150) continue;
                var path = graph.FindPathNodes(
                    start.NodeId, end.NodeId,
                    aircraft.Type.MinimumTaxiwayWidthMeters,
                    5.0 * aircraft.Type.WingspanMeters / 35.8);
                if (path is not { Count: >= 2 }) continue;

                var length = PathLengthMeters(path);
                var detourRatio = length / Math.Max(1.0, straight);
                // Score: real distance, plus a heavy charge for
                // detouring beyond a coherent taxi route.
                // Crossing a runway needs an explicit ATC crossing
                // clearance and is never the coherent taxi route
                // while an alternative exists: charge each runway
                // centreline the route geometrically crosses like
                // several kilometres of taxi. This is the piece
                // that made routes cut across the transverse runway
                // and loop around the far side.
                var crossings = CountRunwayCrossings(path, ground?.RunwayEnds);
                // Test 194: runway given up at this holding is
                // priced. Full-length: an intersection holding
                // is a last resort (backtrack). Medium: each
                // metre sacrificed costs 0.45 m of taxi, so an
                // intersection only wins when it genuinely
                // saves taxi; past MaxJoin it needs backtrack
                // and is likewise a last resort.
                var entryPenalty = 0.0;
                if (nearLat.HasValue && nearLon.HasValue &&
                    runwayHeadingDeg.HasValue && runwayLengthM > 0)
                {
                    var plan = aircraft.PlanDepartureEntry(
                        runwayLengthM);
                    var hRad = runwayHeadingDeg.Value *
                        Math.PI / 180.0;
                    var east = (end.Longitude - nearLon.Value) *
                        111320.0 * Math.Cos(
                            nearLat.Value * Math.PI / 180.0);
                    var north = (end.Latitude - nearLat.Value) *
                        111320.0;
                    var sacrificed = Math.Max(0.0,
                        east * Math.Sin(hRad) +
                        north * Math.Cos(hRad));
                    entryPenalty = plan.FullLength
                        ? sacrificed <= plan.MaxJoinAlongMeters
                            ? sacrificed * 2.0
                            : 8000.0 + (sacrificed -
                                plan.MaxJoinAlongMeters) * 20.0
                        : sacrificed <= plan.MaxJoinAlongMeters
                            ? sacrificed * 0.45
                            : 8000.0 + (sacrificed -
                                plan.MaxJoinAlongMeters) * 10.0;
                }
                var score = length + crossings * 4000.0 +
                    Math.Max(0.0, detourRatio - 1.35) * 2000.0 +
                    entryPenalty;
                if (score < bestScore)
                {
                    bestScore = score;
                    best = (path, start, end,
                        standByNode.GetValueOrDefault(start.NodeId));
                }
            }
        }

        if (best != null)
        {
            var length = PathLengthMeters(best.Value.Path);
            var straight = PreparedTaxiGraph.DistanceMeters(
                best.Value.Start, best.Value.End);
            Log.Information(
                "🧭 Taxi clearance: stand {Stand} via {Streets} to " +
                "holding point {End}; {Length:F0} m, detour ratio " +
                "{Ratio:F2}, runway crossings {Crossings}",
                best.Value.Stand == null
                    ? best.Value.Start.NodeId
                    : StandAllocator.Describe(best.Value.Stand),
                string.Join(", ",
                    graph.RouteTaxiwayNames(best.Value.Path)),
                best.Value.End.NodeId, length,
                length / Math.Max(1.0, straight),
                CountRunwayCrossings(best.Value.Path, ground?.RunwayEnds));
        }
        return best;
    }

    // Runway exit: holding/await point ahead of the rollout position,
    // close to the centreline, reached over real taxiway edges.
    private static List<TaxiNode>? FindRunwayExitRoute(
        double lat, double lon, double runwayHeadingDeg,
        AircraftInstance aircraft, AirportGround? ground = null)
    {
        var runwayGraph = ground?.RunwayGraph ?? _runwayGraph;
        if (runwayGraph == null) return null;
        var hRad = runwayHeadingDeg * Math.PI / 180.0;
        double Along(double nLat, double nLon) =>
            ((nLat - lat) * 111320.0) * Math.Cos(hRad) +
            ((nLon - lon) * 111320.0 *
             Math.Cos(lat * Math.PI / 180.0)) * Math.Sin(hRad);
        var exits = runwayGraph.Nodes
            .Where(n => n.NodeType == "HSND")
            .Select(n => (Node: n, Along: Along(n.Latitude, n.Longitude),
                          Cross: Math.Abs(RunwaySideMeters(
                              n.Latitude, n.Longitude, lat, lon,
                              runwayHeadingDeg))))
            .Where(c => c.Along is > 200 and < 3500 && c.Cross < 300)
            .OrderBy(c => c.Along + c.Cross * 2.0)
            // Wide pool: perpendicular crossing links are now
            // rejected as exits, and the nearest holding points
            // can all sit on those links (both sides of the
            // runway). With only 8 candidates every one could be
            // rejected while a real semi-horizontal exit sat
            // further ahead, leaving no exit route at all.
            .Take(24)
            .ToList();
        var startNode = runwayGraph.Nodes
            .OrderBy(n => PreparedTaxiGraph.DistanceMeters(
                n.Latitude, n.Longitude, lat, lon))
            .FirstOrDefault();
        if (startNode == null) return null;
        foreach (var exit in exits)
        {
            var path = runwayGraph.FindPathNodes(
                startNode.NodeId, exit.Node.NodeId,
                aircraft.Type.MinimumTaxiwayWidthMeters,
                5.0 * aircraft.Type.WingspanMeters / 35.8);
            // Cut the route where the aircraft actually vacates:
            // first holding point off the runway. Routing to a
            // far HSND made A* leave early and tour taxiways.
            if (path is { Count: >= 2 })
            {
                var cut = path.FindIndex(1, n =>
                    n.NodeType is "HSND" or "IHSND" &&
                    Math.Abs(RunwaySideMeters(
                        n.Latitude, n.Longitude, lat, lon,
                        runwayHeadingDeg)) > 35.0);
                if (cut > 0) path = path.GetRange(0, cut + 1);
            }
            // Monotonic exit route only: every node further along
            // the runway than the previous, first node ahead of
            // the aircraft. A route that goes backwards is what
            // drew the loop after touchdown.
            var monotonic = path is { Count: >= 2 } &&
                Along(path[0].Latitude, path[0].Longitude) > -20.0;
            var exitAngleDeg = -1.0;
            if (monotonic)
            {
                var prevAlong = double.NegativeInfinity;
                foreach (var node in path!)
                {
                    var nodeAlong = Along(node.Latitude, node.Longitude);
                    if (nodeAlong < prevAlong - 5.0)
                    {
                        monotonic = false;
                        break;
                    }
                    prevAlong = Math.Max(prevAlong, nodeAlong);
                }
                // Real exit, not a crossing link: the route must
                // leave the centreline to ONE side and never cross
                // it. Crossing links take the aircraft across the
                // runway instead of vacating it.
                var exitSide = 0;
                foreach (var node in path!)
                {
                    var nodeCross = RunwaySideMeters(
                        node.Latitude, node.Longitude, lat, lon,
                        runwayHeadingDeg);
                    if (Math.Abs(nodeCross) < 25.0) continue;
                    var side = Math.Sign(nodeCross);
                    if (exitSide == 0) exitSide = side;
                    else if (side != exitSide)
                    {
                        monotonic = false;
                        break;
                    }
                }
                if (exitSide == 0) monotonic = false;
                // Perpendicular links are for crossing the runway
                // during taxi, never for vacating it: the exit
                // itself must be semi-horizontal (within 60 deg
                // of runway heading). Measure the chord from the
                // last centreline node to the first node clear of
                // the runway (>= 60 m to the side, or the cut end
                // of the route), not one graph segment: a curved
                // angled exit can have a steep tangent where it
                // crosses 25 m and still be a real exit, while a
                // crossing link's chord stays near 90 deg.
                var centrelineNode = path![0];
                var clearNode = path[^1];
                foreach (var node in path)
                {
                    var nodeCross = Math.Abs(RunwaySideMeters(
                        node.Latitude, node.Longitude,
                        lat, lon, runwayHeadingDeg));
                    if (nodeCross < 15.0) centrelineNode = node;
                    if (nodeCross >= 60.0)
                    {
                        clearNode = node;
                        break;
                    }
                }
                if (!ReferenceEquals(centrelineNode, clearNode))
                {
                    exitAngleDeg = Math.Abs(WrapDeg(
                        Bearing(centrelineNode.Latitude,
                                centrelineNode.Longitude,
                                clearNode.Latitude,
                                clearNode.Longitude) -
                        runwayHeadingDeg));
                    if (exitAngleDeg > 60.0) monotonic = false;
                }
            }
            if (!monotonic || PathLengthMeters(path!) >= 1800)
                Log.Information(
                    "Runway exit candidate {Node} rejected: " +
                    "monotonic={Monotonic}, exit angle={Angle:F0} deg, " +
                    "nodes={Count}",
                    exit.Node.NodeId, monotonic, exitAngleDeg,
                    path?.Count ?? 0);
            if (monotonic && PathLengthMeters(path!) < 1800)
            {
                Log.Information(
                    "🛬 Runway exit via holding point {Node} " +
                    "({Along:F0} m ahead, exit angle {Angle:F0} deg, " +
                    "{Count} nodes)",
                    path[^1].NodeId, exit.Along, exitAngleDeg,
                    path.Count);
                return path;
            }
        }
        return null;
    }

    // Arrival stand assignment from the await point: suitable for
    // the aircraft, free, and reachable by a coherent taxi route.
    private static (List<TaxiNode> Path, string StandName,
        int ParkingId)? AssignArrivalStand(
            double lat, double lon, AircraftInstance aircraft,
            bool recovery = false, AirportGround? ground = null)
    {
        var taxiGraph = ground?.TaxiGraph ?? _taxiGraph;
        var parkings = ground?.Parkings ?? _parkings;
        var occupied = ground?.Occupied ?? _occupiedParkingIds;
        if (taxiGraph == null || parkings == null) return null;
        var ranked = StandAllocator.RankedStands(
            parkings, aircraft, occupied);
        var startNode = taxiGraph.Nodes
            .OrderBy(n => PreparedTaxiGraph.DistanceMeters(
                n.Latitude, n.Longitude, lat, lon))
            .FirstOrDefault();
        if (startNode == null) return null;
        var nodeByParking = taxiGraph.Nodes
            .Where(n => n.ParkingId.HasValue)
            .GroupBy(n => n.ParkingId!.Value)
            .ToDictionary(g => g.Key, g => g.First());
        // Candidate stands: best size fit AND nearest compatible.
        // Ranking only by size fit meant the 12 candidates could
        // all be across the apron while a suitable stand sat next
        // to the exit, drawing the long grey loop Jon keeps
        // seeing. Route cost below still decides, so a nearer
        // stand only wins when its coherent route is better.
        // Recovery destination by airport size (Test 150):
        // international (many stands / 2+ runways) -> remote or
        // maintenance-style stand away from gates, freeing the
        // terminal; small airport -> nearest suitable stand,
        // there may be no maintenance apron at all.
        var international = (parkings?.Count ?? 0) >= 80 ||
            (ground?.RunwayEnds ?? _runwayEnds).Count >= 4;
        var candidates = ranked.Take(recovery ? 48 : 12)
            .Concat(ranked
                .OrderBy(p => PreparedTaxiGraph.DistanceMeters(
                    p.Latitude, p.Longitude, lat, lon))
                .Take(24))
            .GroupBy(p => p.ParkingId)
            .Select(g => g.First())
            .ToList();
        (List<TaxiNode> Path, Parking Stand, double Cost)? best = null;
        foreach (var stand in candidates)
        {
            if (!nodeByParking.TryGetValue(stand.ParkingId, out var node))
                continue;
            var path = taxiGraph.FindPathNodes(
                startNode.NodeId, node.NodeId,
                aircraft.Type.MinimumTaxiwayWidthMeters,
                120.0 * aircraft.Type.WingspanMeters / 35.8);
            if (path is not { Count: >= 2 }) continue;
            var cost = StandAllocator.Score(stand, aircraft) * 20.0 +
                       PathLengthMeters(path) +
                       RouteTurnPenaltyMeters(path) +
                       CountRunwayCrossings(path, ground?.RunwayEnds) * 4000.0;
            if (recovery && international)
            {
                // Prefer no-jetway remote stands ~1.2 km out:
                // maintenance/remote apron, not a contact gate.
                if (stand.HasJetway) cost += 900;
                var d = PreparedTaxiGraph.DistanceMeters(
                    stand.Latitude, stand.Longitude, lat, lon);
                cost += Math.Abs(d - 1200) * 0.25;
            }
            if (best == null || cost < best.Value.Cost)
                best = (path, stand, cost);
        }
        if (best == null) return null;
        occupied.Add(best.Value.Stand.ParkingId);
        Log.Information(
            recovery
                ? "🚜 Recovery tow to {Stand} via {Streets} " +
                  "({Length:F0} m)"
                : "🅿 Arrival stand {Stand} via {Streets} " +
                  "({Length:F0} m)",
            StandAllocator.Describe(best.Value.Stand),
            string.Join(", ", taxiGraph.RouteTaxiwayNames(best.Value.Path)),
            PathLengthMeters(best.Value.Path));
        // Pull fully into the stand: extend 12 m past the parking
        // node along the entry direction (20 m).
        var arrivalPath = best.Value.Path;
        if (arrivalPath.Count >= 2)
        {
            var last = arrivalPath[^1];
            var prev = arrivalPath[^2];
            var dLat = last.Latitude - prev.Latitude;
            var dLon = last.Longitude - prev.Longitude;
            var len = Math.Sqrt(dLat * dLat + dLon * dLon);
            if (len > 0)
            {
                var scale = 20.0 / 111320.0 / len;
                arrivalPath = arrivalPath.Concat(new[]
                {
                    new TaxiNode
                    {
                        NodeId = last.NodeId + "-IN",
                        Latitude = last.Latitude + dLat * scale,
                        Longitude = last.Longitude + dLon * scale,
                        NodeType = "P"
                    }
                }).ToList();
            }
        }
        if (ground == null) DrawArrivalRoute(arrivalPath);
        return (arrivalPath,
                StandAllocator.Describe(best.Value.Stand),
                best.Value.Stand.ParkingId);
    }

    // Jon's rule (2026-12-20): after vacating, if a pathfinding
    // point nearer than the start the app created gives a route
    // to the assigned stand sooner, recalculate -- counting
    // traffic and airport conditions. Same stand (never switches
    // or double-books), same coherence costs as assignment
    // (named streets via the A* change penalty, sharp turns,
    // runway crossings at 4000 m), no U-turn back toward a point
    // behind the nose, and only adopted when clearly better
    // (>15% and >50 m) so it cannot flip-flop. Occupied stands
    // and the runway-in-use crossing charge are the traffic /
    // airport-condition terms available today; plane-awareness
    // separation plugs into this same cost when it lands.
    private static (List<TaxiNode> Path, string StandName,
        int ParkingId)? ReplanArrivalRoute(
            double lat, double lon, double headingDeg,
            List<TaxiNode> remaining, int parkingId,
            AircraftInstance aircraft, AirportGround? ground = null)
    {
        var taxiGraph = ground?.TaxiGraph ?? _taxiGraph;
        var parkings = ground?.Parkings ?? _parkings;
        if (taxiGraph == null || parkings == null ||
            remaining.Count < 2)
            return null;
        var stand = parkings.FirstOrDefault(
            p => p.ParkingId == parkingId);
        var standNode = taxiGraph.Nodes.FirstOrDefault(
            n => n.ParkingId == parkingId);
        // Only a real taxiway point close to the aircraft: a
        // parking/runway node, or one far away, would make the
        // follower cut straight across grass/apron to reach it --
        // exactly the incoherent shortcut Jon keeps rejecting.
        var nearest = taxiGraph.Nodes
            .Where(n => !n.ParkingId.HasValue &&
                n.NodeType != "RUNWAY" && n.NodeType != "PARKING")
            .OrderBy(n => PreparedTaxiGraph.DistanceMeters(
                n.Latitude, n.Longitude, lat, lon))
            .FirstOrDefault();
        if (stand == null || standNode == null || nearest == null)
            return null;
        // Already on the remaining route: nothing nearer to gain.
        if (remaining.Any(n => n.NodeId == nearest.NodeId))
            return null;
        var toNearest = PreparedTaxiGraph.DistanceMeters(
            nearest.Latitude, nearest.Longitude, lat, lon);
        if (toNearest > 40.0) return null;
        if (toNearest > 5.0)
        {
            var bearing = Bearing(lat, lon,
                nearest.Latitude, nearest.Longitude);
            var turn = Math.Abs(
                (bearing - headingDeg + 540.0) % 360.0 - 180.0);
            if (turn > 100.0) return null;
        }
        var path = taxiGraph.FindPathNodes(
            nearest.NodeId, standNode.NodeId,
            aircraft.Type.MinimumTaxiwayWidthMeters,
            120.0 * aircraft.Type.WingspanMeters / 35.8);
        if (path is not { Count: >= 2 }) return null;
        // The new route's first leg must not demand a U-turn
        // either: a node ahead whose only route doubles back
        // is the same incoherence in disguise.
        var firstLeg = Bearing(path[0].Latitude, path[0].Longitude,
            path[1].Latitude, path[1].Longitude);
        var legTurn = Math.Abs(
            (firstLeg - headingDeg + 540.0) % 360.0 - 180.0);
        if (legTurn > 120.0) return null;
        double RouteCost(List<TaxiNode> route) =>
            PathLengthMeters(route) +
            RouteTurnPenaltyMeters(route) +
            CountRunwayCrossings(route, ground?.RunwayEnds) * 4000.0;
        var remainingCost =
            PreparedTaxiGraph.DistanceMeters(
                lat, lon,
                remaining[0].Latitude, remaining[0].Longitude) +
            RouteCost(remaining);
        var newCost = toNearest + RouteCost(path);
        if (newCost >= remainingCost * 0.85 ||
            remainingCost - newCost <= 50.0)
            return null;
        Log.Information(
            "🅿 Arrival replan via {Node}: {New:F0} m vs " +
            "{Old:F0} m remaining to {Stand}",
            nearest.NodeId, newCost, remainingCost,
            StandAllocator.Describe(stand));
        if (ground == null) DrawArrivalRoute(path);
        return (path, StandAllocator.Describe(stand), parkingId);
    }

    // Real designator (06R, 24L...) from navdata when available;
    // the DB runway name field is an internal id, not a designator.
    private static string RunwayDesignator(
        (string Name, double Lat, double Lon, double Heading, double Length, double ThrElevFt, double FarElevFt) rwy)
    {
        // Facility Data names the ends directly (06R/24L); only
        // database-era internal names need the navdata lookup.
        if (!string.IsNullOrWhiteSpace(rwy.Name) &&
            !rwy.Name.StartsWith("RWY", StringComparison.Ordinal))
            return rwy.Name;
        var number = (int)Math.Round(rwy.Heading / 10.0) % 36;
        if (number == 0) number = 36;
        return number.ToString("D2");
    }

    // Test 186 runway CONFIGURATION (manual Jon): direction +
    // segregated parallel arrival/departure runways when geometry
    // allows; crossing/close parallels share one protected
    // timeline; transversal only punctual when the main runway
    // cannot serve the arrival (never a standard segregated pair,
    // never in low visibility). Generic from Facility Data.
    private static string[] ActiveRunwayDesignators() =>
        new[] { _arrivalRunway, _departureRunway }
            .Where(r => r.HasValue)
            .Select(r => RunwayDesignator(r!.Value))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    private static (string Name,double Lat,double Lon,double Heading,double Length,double ThrElevFt,double FarElevFt)?
        RunwayEndByDesignator(string? designator) =>
        string.IsNullOrWhiteSpace(designator) ? null :
        _runwayEnds.Where(r => string.Equals(
            RunwayDesignator(r), designator,
            StringComparison.OrdinalIgnoreCase))
            .Select(r => ((string,double,double,double,double,double,double)?)r)
            .FirstOrDefault();

    private static bool SameRunwayTimeline(string? a, string? b) =>
        string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b) ||
        string.Equals(a, b, StringComparison.OrdinalIgnoreCase) ||
        (_dependentRunways.Contains(a) && _dependentRunways.Contains(b));

    private static (string Name,double Lat,double Lon,double Heading,double Length,double ThrElevFt,double FarElevFt)?
        NearestActiveRunway(double lat, double lon)
    {
        var ends = new[] { _arrivalRunway, _departureRunway }
            .Where(r => r.HasValue).Select(r => r!.Value)
            .GroupBy(r => RunwayDesignator(r)).Select(g => g.First())
            .ToList();
        if (ends.Count == 0)
            return _activeRunway ?? (_runwayEnds.Count > 0
                ? _runwayEnds[0] : null);
        return ends.OrderBy(r => PreparedTaxiGraph.DistanceMeters(
            lat, lon, r.Lat, r.Lon)).First();
    }

    private static double RunwayLengthM(
        (string Name,double Lat,double Lon,double Heading,double Length,double ThrElevFt,double FarElevFt) r) =>
        r.Length > 6000 ? r.Length * 0.3048 : r.Length;

    private static ((string Name,double Lat,double Lon,double Heading,double Length,double ThrElevFt,double FarElevFt) Arr,
        (string Name,double Lat,double Lon,double Heading,double Length,double ThrElevFt,double FarElevFt) Dep,
        HashSet<string> Dependent) ComputeRunwayConfiguration(
        AircraftInstance aircraft, double windDir, double windKt)
    {
        (double Head,double Cross) Comp(
            (string,double,double,double,double,double,double) r)
        {
            var rel = (windDir - r.Item4) * Math.PI / 180.0;
            return (windKt * Math.Cos(rel),
                    Math.Abs(windKt * Math.Sin(rel)));
        }
        bool Suitable(
            (string Name,double Lat,double Lon,double Heading,double Length,double ThrElevFt,double FarElevFt) r,
            bool arrival)
        {
            var c = Comp(r);
            return -c.Head <= aircraft.Type.MaxTailwindKts &&
                   c.Cross <= aircraft.Type.MaxCrosswindKts &&
                   RunwayLengthM(r) >= (arrival
                       ? aircraft.RequiredLandingDistanceMeters
                       : aircraft.RequiredTakeoffDistanceMeters);
        }
        double Score(
            (string Name,double Lat,double Lon,double Heading,double Length,double ThrElevFt,double FarElevFt) r) =>
            Comp(r).Head - Comp(r).Cross * 0.2 +
            Math.Min(RunwayLengthM(r), 4000) / 1000.0;
        // One end per physical runway: best into-wind direction.
        var physical = new List<(string Name,double Lat,double Lon,double Heading,double Length,double ThrElevFt,double FarElevFt)>();
        foreach (var end in _runwayEnds.OrderByDescending(Score))
        {
            var centreLat = end.Lat + Math.Cos(end.Heading*Math.PI/180.0) *
                RunwayLengthM(end) / 2 / 111320.0;
            var centreLon = end.Lon + Math.Sin(end.Heading*Math.PI/180.0) *
                RunwayLengthM(end) / 2 /
                (111320.0 * Math.Cos(end.Lat*Math.PI/180.0));
            bool samePhysical = physical.Any(p =>
            {
                var pLat = p.Lat + Math.Cos(p.Heading*Math.PI/180.0) *
                    RunwayLengthM(p) / 2 / 111320.0;
                var pLon = p.Lon + Math.Sin(p.Heading*Math.PI/180.0) *
                    RunwayLengthM(p) / 2 /
                    (111320.0 * Math.Cos(p.Lat*Math.PI/180.0));
                var axisDiff = Math.Abs(WrapDeg(end.Heading - p.Heading));
                axisDiff = Math.Min(axisDiff, Math.Abs(180 - axisDiff));
                return axisDiff < 20 && PreparedTaxiGraph.DistanceMeters(
                    centreLat, centreLon, pLat, pLon) < 400;
            });
            if (!samePhysical) physical.Add(end);
        }
        var depPool = physical.Where(r => Suitable(r, false)).ToList();
        if (depPool.Count == 0) depPool = physical;
        var dep = depPool.OrderByDescending(Score).First();
        var parallels = physical.Where(r =>
            Math.Abs(WrapDeg(r.Heading - dep.Heading)) <= 20 &&
            Suitable(r, true)).OrderByDescending(Score).ToList();
        (string Name,double Lat,double Lon,double Heading,double Length,double ThrElevFt,double FarElevFt) arr;
        var dependent = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (parallels.Count >= 2)
        {
            // Segregated: longest suitable parallel departs,
            // best other parallel arrives.
            dep = parallels.OrderByDescending(r =>
                RunwayLengthM(r) + Score(r) * 100).First();
            arr = parallels.First(r =>
                RunwayDesignator(r) != RunwayDesignator(dep));
        }
        else
        {
            arr = dep;
            // Transversal punctual only: main cannot land this
            // type, crossing can, visibility not low, no storm.
            var crossing = physical.Where(r =>
                Math.Abs(WrapDeg(r.Heading - dep.Heading)) > 20 &&
                Suitable(r, true) && Comp(r).Head > -5)
                .OrderByDescending(Score).ToList();
            if (!Suitable(dep, true) && crossing.Count > 0 &&
                (!_simEnvReceived || _simVisibilityMeters >= 550) &&
                !(_simPrecipState == 4 && _simPrecipRate >= 3))
                arr = crossing[0];
        }
        if (RunwayDesignator(arr) != RunwayDesignator(dep))
        {
            var (_, crossSep) = RunwayCoords(arr.Lat, arr.Lon, dep);
            var parallel = Math.Abs(WrapDeg(arr.Heading - dep.Heading)) <= 20;
            // Crossing always dependent; parallels dependent
            // below independent-parallel separation.
            if (!parallel || Math.Abs(crossSep) < 1035)
            {
                dependent.Add(RunwayDesignator(arr));
                dependent.Add(RunwayDesignator(dep));
            }
        }
        return (arr, dep, dependent);
    }

    private static (string Name, double Lat, double Lon, double Heading,
        double Length, double ThrElevFt, double FarElevFt) SelectRunwayInUse(
        AircraftInstance aircraft, bool arrival = false)
    {
        var windDir = _simEnvReceived ? _simWindDirectionDeg : 270;
        var windKt = _simEnvReceived ? _simWindVelocityKt : 0;
        var (candArr, candDep, candDepSet) =
            ComputeRunwayConfiguration(aircraft, windDir, windKt);
        var candKey = RunwayDesignator(candArr) + "|" +
            RunwayDesignator(candDep) + "|" +
            string.Join(",", candDepSet.OrderBy(x => x));
        (string,double,double,double,double,double,double) Role(
            (string,double,double,double,double,double,double) a,
            (string,double,double,double,double,double,double) d) =>
            arrival ? a : d;
        if (_activeRunway == null || _arrivalRunway == null ||
            _departureRunway == null ||
            _activeRunwayAirport != _airportIdent)
        {
            _arrivalRunway = candArr; _departureRunway = candDep;
            _activeRunway = candDep; _runwayConfigKey = candKey;
            _dependentRunways.Clear();
            foreach (var d in candDepSet) _dependentRunways.Add(d);
            _activeRunwayAirport = _airportIdent;
            _runwayConfigState = AtcRunwayConfigState.Active;
            _proposedArrivalRunway = _proposedDepartureRunway = "";
            Log.Information("🛫 Configuración pistas: ARR {Arr} DEP {Dep}{Seg} " +
                "(viento {Dir:F0}°/{Kt:F0} kt)",
                RunwayDesignator(candArr), RunwayDesignator(candDep),
                candDepSet.Count > 0 ? " dependientes" :
                    RunwayDesignator(candArr) != RunwayDesignator(candDep)
                        ? " segregadas" : "",
                windDir, windKt);
            return Role(candArr, candDep);
        }
        if (candKey == _runwayConfigKey)
        {
            _runwayConfigState = AtcRunwayConfigState.Active;
            _proposedArrivalRunway = _proposedDepartureRunway = "";
            return Role(_arrivalRunway.Value, _departureRunway.Value);
        }
        (double Head,double Cross) Comp(
            (string,double,double,double,double,double,double) r)
        {
            var rel = (windDir - r.Item4) * Math.PI / 180.0;
            return (windKt * Math.Cos(rel),
                    Math.Abs(windKt * Math.Sin(rel)));
        }
        var curDep = Comp(_departureRunway.Value);
        var curArr = Comp(_arrivalRunway.Value);
        bool outside =
            -curDep.Head > aircraft.Type.MaxTailwindKts ||
            curDep.Cross > aircraft.Type.MaxCrosswindKts ||
            -curArr.Head > aircraft.Type.MaxTailwindKts ||
            curArr.Cross > aircraft.Type.MaxCrosswindKts;
        bool better = Comp(candDep).Head - curDep.Head > 5 ||
                      Comp(candArr).Head - curArr.Head > 5;
        if (windKt < 5 || (!outside && !better))
        {
            _runwayCandidate = "";
            _runwayConfigState = AtcRunwayConfigState.Active;
            _proposedArrivalRunway = _proposedDepartureRunway = "";
            return Role(_arrivalRunway.Value, _departureRunway.Value);
        }
        _proposedArrivalRunway = RunwayDesignator(candArr);
        _proposedDepartureRunway = RunwayDesignator(candDep);
        _runwayConfigState = outside
            ? AtcRunwayConfigState.Applying
            : AtcRunwayConfigState.Evaluating;
        if (_runwayCandidate != candKey)
        { _runwayCandidate = candKey; _runwayCandidateSince = DateTime.UtcNow;
          _runwayConfigState = AtcRunwayConfigState.Proposed; }
        if (!outside &&
            (DateTime.UtcNow - _runwayCandidateSince).TotalSeconds < 120)
            return Role(_arrivalRunway.Value, _departureRunway.Value);
        // Safe change: if current direction is still legal, wait
        // until nobody is committed (final/line-up/roll). If it
        // is outside limits, change now: finals go around and
        // re-sequence, taxi re-routes, line-up clearance dies.
        var committed = _fleet.Any(m => m.GetState() is
            AircraftManager.AircraftState.Final or
            AircraftManager.AircraftState.FinalApproach or
            AircraftManager.AircraftState.Landing or
            AircraftManager.AircraftState.LineUp or
            AircraftManager.AircraftState.TakingOff or
            AircraftManager.AircraftState.Takeoff or
            AircraftManager.AircraftState.Rollout);
        if (committed && !outside)
        {
            _runwayConfigState =
                AtcRunwayConfigState.ProtectingCommitted;
            if ((DateTime.UtcNow - _runwayConfigPendingLogAt)
                    .TotalSeconds > 30)
            {
                _runwayConfigPendingLogAt = DateTime.UtcNow;
                Log.Information("🛫 Cambio configuración pendiente " +
                    "ARR {Arr} DEP {Dep}: tráfico comprometido, " +
                    "se espera (dirección actual legal)",
                    RunwayDesignator(candArr), RunwayDesignator(candDep));
            }
            return Role(_arrivalRunway.Value, _departureRunway.Value);
        }
        Log.Warning("🛫 CAMBIO CONFIGURACIÓN: ARR {OldA}->{NewA} " +
            "DEP {OldD}->{NewD} (viento {Dir:F0}°/{Kt:F0} kt{Unsafe})",
            RunwayDesignator(_arrivalRunway.Value),
            RunwayDesignator(candArr),
            RunwayDesignator(_departureRunway.Value),
            RunwayDesignator(candDep), windDir, windKt,
            outside ? ", actual fuera de límites" : "");
        _runwayConfigState = AtcRunwayConfigState.Applying;
        var oldDesignators = ActiveRunwayDesignators();
        _arrivalRunway = candArr; _departureRunway = candDep;
        _activeRunway = candDep; _runwayConfigKey = candKey;
        _dependentRunways.Clear();
        foreach (var d in candDepSet) _dependentRunways.Add(d);
        _runwayCandidate = "";
        ApplyRunwayChange(candArr, candDep, outside);
        // Union of dependencies while old-epoch occupants
        // remain: a crossing old runway still protects the new
        // arrival timeline until it vacates.
        if (_fleet.Any(m => m.AssignedRunway != null &&
                oldDesignators.Contains(m.AssignedRunway) &&
                !ActiveRunwayDesignators().Contains(
                    m.AssignedRunway)))
        {
            foreach (var d in oldDesignators.Concat(
                         ActiveRunwayDesignators()))
                _dependentRunways.Add(d);
        }
        _runwayConfigState = AtcRunwayConfigState.Active;
        _proposedArrivalRunway = _proposedDepartureRunway = "";
        return Role(candArr, candDep);
    }


    // ---------------- Test 185 ATC helpers ----------------
    private static string AtcKey(AircraftManager m) =>
        m.Callsign + "|" + (m.Identity?.Registration ?? "");

    private static AtcRunwayWeather[] BuildRunwayWeather()
    {
        // Per-runway-end components from the sim wind. No
        // convective cell position exists in env data, so none
        // is invented; precip/vis ride along per runway and the
        // engine restricts operation/type on that end.
        return new[] { _arrivalRunway, _departureRunway }
            .Where(r => r.HasValue).Select(r => r!.Value)
            .GroupBy(r => RunwayDesignator(r))
            .Select(g => g.First()).Select(r =>
            {
                var rel = (_simWindDirectionDeg - r.Heading) *
                          Math.PI / 180.0;
                var head = _simWindVelocityKt * Math.Cos(rel);
                return new AtcRunwayWeather(
                    RunwayDesignator(r), r.Heading, head,
                    Math.Abs(_simWindVelocityKt * Math.Sin(rel)),
                    Math.Max(0, -head), _simWindGustKt,
                    _simEnvReceived ? _simPrecipState : 2,
                    _simPrecipRate,
                    _simEnvReceived ? _simVisibilityMeters : 10000);
            }).ToArray();
    }

    private static void ConfigureAtcAirport()
    {
        if (!_atcLearningLoaded)
        {
            _atcLearningLoaded = true;
            try
            {
                var path = System.IO.Path.Combine(
                    Environment.GetFolderPath(
                        Environment.SpecialFolder.LocalApplicationData),
                    "TrafficBrain", "atc-learning.json");
                if (System.IO.File.Exists(path))
                    _atc.ImportLearningJson(
                        System.IO.File.ReadAllText(path));
            }
            catch { /* priors remain if file is unreadable */ }
        }
        var rwy = _activeRunway ??
            (_runwayEnds.Count > 0 ? _runwayEnds[0] : default);
        _atc.Enabled = _atcEnabled;
        _atc.ConfigureAirport(new AtcAirportSnapshot(
            _airportIdent, _airportName,
            rwy.Name == null ? "" : RunwayDesignator(rwy),
            _runwayEnds.Count, _parkings?.Count ?? 0,
            _taxiEdges?.Count ?? 0,
            _simWindDirectionDeg, _simWindVelocityKt,
            _simEnvReceived ? _simQnhHpa : 1013,
            _simEnvReceived ? _simVisibilityMeters : 10000,
            _simTemperatureC,
            ArrivalRunway: _arrivalRunway.HasValue
                ? RunwayDesignator(_arrivalRunway.Value) : "",
            DepartureRunway: _departureRunway.HasValue
                ? RunwayDesignator(_departureRunway.Value) : "",
            ActiveRunways: ActiveRunwayDesignators(),
            DependentRunways: _dependentRunways.ToArray(),
            PrecipState: _simEnvReceived ? _simPrecipState : 2,
            PrecipRate: _simPrecipRate,
            WindGustKt: _simWindGustKt,
            ConfigurationState: _runwayConfigState,
            ProposedArrivalRunway: _proposedArrivalRunway,
            ProposedDepartureRunway: _proposedDepartureRunway,
            RunwayWeather: BuildRunwayWeather()));
    }

    private static DateTime? StaticTurnaroundReadyUtc(
        AircraftManager m)
    {
        if (_groundHandling?.StaticTurnaroundMode != true)
            return null;
        if (m.GetState() !=
                AircraftManager.AircraftState.Complete ||
            !m.MarshallerReleased)
            return null;
        // Solo en su stand asignado y parado: un Complete en
        // pista o en el aire no tiene escala ni siguiente
        // salida (auditoría 185).
        var pose = m.ArrivalStandPose;
        var posNow = m.GetCurrentPosition();
        if (!pose.HasValue || !posNow.HasValue ||
            m.GetSpeedKts() > 1 ||
            PreparedTaxiGraph.DistanceMeters(
                posNow.Value.Lat, posNow.Value.Lon,
                pose.Value.Lat, pose.Value.Lon) > 80)
            return null;
        if (_staticTurnaroundReadyUtc.TryGetValue(m, out var ready))
            return ready;
        // Realistic static scale by size/load, deterministic per
        // flight so the strip does not jump between ticks.
        var seats = m.Profile.Type.Seats;
        var pax = m.Profile.Load.Passengers;
        var minutes = seats >= 350 ? 85
            : seats >= 220 ? 65
            : seats >= 120 ? 48
            : seats > 0 ? 38 : 70;
        minutes += Math.Clamp(pax / 25, 0, 8);
        var hash = Math.Abs(m.Callsign.Aggregate(11,
            (a, c) => a * 31 + c));
        minutes += hash % 11 - 5;
        ready = DateTime.UtcNow.AddMinutes(minutes);
        _staticTurnaroundReadyUtc[m] = ready;
        Log.Information(
            "⏸ Turnaround estático {Callsign}: escala real " +
            "{Minutes} min, listo {Ready:HH:mm}Z, sin vehículos",
            m.Callsign, minutes, ready);
        return ready;
    }

    private static AtcFlightSnapshot AtcSnapshotFor(
        AircraftManager m)
    {
        var pos = m.GetCurrentPosition();
        var state = m.GetState();
        double? distance = null;
        double? eta = null;
        var rwy = RunwayEndByDesignator(m.AssignedRunway)
            ?? _arrivalRunway ?? _activeRunway
            ?? (_runwayEnds.Count > 0 ? _runwayEnds[0] : default);
        if (pos.HasValue && rwy.Name != null &&
            state is AircraftManager.AircraftState.FinalApproach or
                AircraftManager.AircraftState.Final or
                AircraftManager.AircraftState.Base or
                AircraftManager.AircraftState.Downwind)
        {
            distance = PreparedTaxiGraph.DistanceMeters(
                pos.Value.Lat, pos.Value.Lon, rwy.Lat, rwy.Lon);
            // Circuit legs fly farther than the straight line.
            var pathM = distance.Value + state switch
            {
                AircraftManager.AircraftState.Downwind => 9000,
                AircraftManager.AircraftState.Base => 4500,
                _ => 0,
            };
            // GetSpeedKts ya es velocidad sobre el suelo de la
            // cinemática: restar el viento otra vez falseaba
            // el ETA (pesimista con viento de cara).
            var groundKt = Math.Max(55, m.GetSpeedKts());
            eta = pathM / (groundKt * 0.514444);
        }
        var blocks = m.GetAtcGroundBlocks();
        double? heightAboveThr = pos.HasValue && rwy.Name != null
            ? m.HeightAboveThresholdFt : null;
        // SIMULATED_DECISION_HEIGHT (Test 191): fixed
        // simulation minima, not published DA/DH and not a
        // function of visibility. Visual reference is the
        // separate condition visibility actually drives.
        const double simulatedDecisionHeight = 200.0;
        var visualReference = !_simEnvReceived ||
            _simVisibilityMeters >= 550;
        m.AtcSimulatedDecisionHeightFt = simulatedDecisionHeight;
        m.AtcVisualReferenceAcquired = visualReference;
        var wake = AircraftProfileCatalog
            .GetOrDefault(m.Profile.Type.IcaoType).WakeCategory;
        return new AtcFlightSnapshot(
            AtcKey(m), m.Callsign,
            m.Identity?.RadioCallsign ?? m.Callsign,
            m.Identity?.AirlineIcao ?? "",
            m.Profile.Type.IcaoType, wake, state,
            pos?.Lat ?? 0, pos?.Lon ?? 0, m.GetAltitudeFt(),
            m.GetSpeedKts(), m.GetHeading(),
            m.RouteFrom, m.RouteTo, m.OriginStand,
            m.AtcSquawkOverride ?? m.Identity?.Squawk ?? 2000,
            distance, eta, blocks.Current, blocks.Next,
            m.GroundPriority, StaticTurnaroundReadyUtc(m),
            Emergency: m.AtcSquawkOverride == 7700,
            PlanLegs: m.CurrentFlightPlan?.Legs
                .Select(l => l.Name).ToArray(),
            AssignedRunway: m.AssignedRunway ?? "",
            HeightAboveThresholdFt: heightAboveThr,
            VerticalSpeedFpm: m.GetVerticalSpeedFpm(),
            SimulatedDecisionHeightFt: simulatedDecisionHeight,
            VisualReferenceAcquired: visualReference,
            // No published MAPt is extracted yet; threshold
            // distance must not masquerade as one.
            MissedApproachPointDistanceM: null,
            MissedApproachPointIsPublished: false,
            ApproachName: m.CurrentFlightPlan
                ?.ArrivalProcedureName ?? "",
            MissedApproachLegs: m.CurrentFlightPlan
                ?.MissedApproachLegs.Select(l => l.Name).ToArray(),
            MaxCrosswindKt: m.Profile.Type.MaxCrosswindKts,
            MaxTailwindKt: m.Profile.Type.MaxTailwindKts);
    }

    // Transition on configuration change: arrivals re-sequence
    // to the new arrival runway (final only goes around when the
    // old direction is unsafe; a legal change waits for a gap),
    // departures re-route taxi to the new departure runway,
    // line-up clearance is cancelled, rolls continue.
    private static void ApplyRunwayChange(
        (string Name,double Lat,double Lon,double Heading,double Length,double ThrElevFt,double FarElevFt) arrRwy,
        (string Name,double Lat,double Lon,double Heading,double Length,double ThrElevFt,double FarElevFt) depRwy,
        bool unsafeOld)
    {
        foreach (var m in _fleet.ToArray())
        {
            if (m.IsRemoteFlightPlanFlight) continue;
            var st = m.GetState();
            var target = st is
                AircraftManager.AircraftState.Final or
                AircraftManager.AircraftState.FinalApproach or
                AircraftManager.AircraftState.Base or
                AircraftManager.AircraftState.Downwind or
                AircraftManager.AircraftState.Cruise or
                AircraftManager.AircraftState.GoAround
                ? arrRwy : depRwy;
            switch (st)
            {
              case AircraftManager.AircraftState.Final:
              case AircraftManager.AircraftState.FinalApproach:
                m.AtcLandingCleared = false;
                m.AtcCustomLandingUntilUtc = DateTime.MinValue;
                // Go around on the OLD axis first; only then
                // re-sequence to the new arrival runway.
                if (unsafeOld) m.StartGoAround("runway configuration change");
                m.ReassignArrivalRunway(
                    RunwayDesignator(target), target.Lat,
                    target.Lon, target.Heading, target.Length,
                    target.ThrElevFt, target.FarElevFt);
                break;
              case AircraftManager.AircraftState.Base:
              case AircraftManager.AircraftState.Downwind:
              case AircraftManager.AircraftState.Cruise:
              case AircraftManager.AircraftState.GoAround:
                m.ReassignArrivalRunway(
                    RunwayDesignator(target), target.Lat,
                    target.Lon, target.Heading, target.Length,
                    target.ThrElevFt, target.FarElevFt);
                break;
              case AircraftManager.AircraftState.TaxiOut:
              case AircraftManager.AircraftState.HoldingShort:
              case AircraftManager.AircraftState.Parked:
                m.SetRunwayAxis(target.Lat,target.Lon,target.Heading,
                    target.Length,target.ThrElevFt,target.FarElevFt);
                m.AssignedRunway = RunwayDesignator(target);
                m.AtcLineUpCleared = false; m.AtcTakeoffCleared = false;
                if (st != AircraftManager.AircraftState.Parked)
                    RerouteTaxiToRunway(m, target);
                break;
              case AircraftManager.AircraftState.LineUp:
                m.AtcLineUpCleared = false; m.AtcTakeoffCleared = false;
                m.AtcCustomLineUpUntilUtc = DateTime.MinValue;
                m.SetLineUpPath(null);
                m.AssignedRunway = RunwayDesignator(depRwy);
                m.SetRunwayAxis(depRwy.Lat,depRwy.Lon,depRwy.Heading,
                    depRwy.Length,depRwy.ThrElevFt,depRwy.FarElevFt);
                Log.Warning("✋ {C} en line-up: autorización cancelada, " +
                    "espera nueva configuración DEP RWY {D}",
                    m.Callsign, RunwayDesignator(depRwy));
                break;
              default:
                Log.Information("🛫 {C} en {S} continúa " +
                    "(cambio configuración no le afecta)", m.Callsign, st);
                break;
            }
        }
    }

    private static void RerouteTaxiToRunway(AircraftManager m,
        (string Name,double Lat,double Lon,double Heading,double Length,double ThrElevFt,double FarElevFt) rwy)
    {
        if (_taxiGraph == null) return;
        var pos = m.GetPosition();
        var start = _taxiGraph.Nodes.OrderBy(n =>
            PreparedTaxiGraph.DistanceMeters(pos.Lat, pos.Lon,
                n.Latitude, n.Longitude)).FirstOrDefault();
        // Same holding filter as the coherent taxi-out: near the
        // threshold, same side as the aircraft, never the far
        // side or another runway's holding.
        var (_, posCross) = RunwayCoords(pos.Lat, pos.Lon, rwy);
        // Test 194: re-route keeps this flight's entry plan.
        var entryPlan = m.Profile.PlanDepartureEntry(rwy.Length);
        var maxAlong = entryPlan.FullLength
            ? 500.0
            : Math.Min(entryPlan.MaxJoinAlongMeters + 400.0,
                       rwy.Length * 0.6);
        var hold = _taxiGraph.Nodes.Where(n => n.NodeType == "HSND")
            .Select(n => (Node: n, Coords: RunwayCoords(
                n.Latitude, n.Longitude, rwy)))
            .Where(x => x.Coords.Along > -400 && x.Coords.Along < maxAlong &&
                        Math.Abs(x.Coords.Cross) < 300 &&
                        (Math.Abs(posCross) < 60 ||
                         Math.Sign(x.Coords.Cross) == Math.Sign(posCross)))
            .OrderBy(x => EntryHoldingPenalty(m.Profile, rwy, x.Node) +
                          Math.Abs(x.Coords.Cross))
            .Select(x => x.Node).FirstOrDefault();
        if (start == null || hold == null)
        {
            Log.Warning("🧭 Sin holding válido RWY {D} para {C}: " +
                "se queda esperando, no se inventa entrada",
                RunwayDesignator(rwy), m.Callsign);
            return;
        }
        var path = _taxiGraph.FindPathNodes(start.NodeId, hold.NodeId,
            m.Profile.Type.MinimumTaxiwayWidthMeters);
        if (path == null || path.Count < 2 ||
            CountRunwayCrossings(path) > 0)
        {
            Log.Warning("🧭 Sin re-ruta taxi coherente a RWY {D} " +
                "para {C}", RunwayDesignator(rwy), m.Callsign);
            return;
        }
        m.SetTaxiPath(path);
        var lineUp = BuildLineUpRoute(path, rwy, m.Profile);
        m.SetLineUpPath(lineUp.Route);
        DrawRoute(path); DrawLineUp(lineUp.Route);
        Log.Information("🧭 {C} re-ruta taxi a holding RWY {D} ({N} nodos)",
            m.Callsign, RunwayDesignator(rwy), path.Count);
    }

    // Runway suitability for this flight at its actual weight: wind
    // components against the type limits and length against the
    // distance this load needs. Logged, not enforced, while Jon
    // picks the runway manually for tests; ATC will enforce later.
    private static void LogRunwaySuitability(
        (string Name, double Lat, double Lon, double Heading, double Length, double ThrElevFt, double FarElevFt) rwy,
        AircraftInstance aircraft)
    {
        var manager = _aircraftManager;
        var windDir = manager?.WindDirectionDeg ?? 0;
        var windKt = (manager?.WindSpeedKt ?? 0) + (manager?.WindGustKt ?? 0);
        var rel = (windDir - rwy.Heading) * Math.PI / 180.0;
        var headwind = windKt * Math.Cos(rel);
        var crosswind = Math.Abs(windKt * Math.Sin(rel));
        // DB runway length units vary by source; >6000 can only be feet.
        var lengthMeters = rwy.Length > 6000 ? rwy.Length * 0.3048 : rwy.Length;
        Log.Information(
            "🛬 Runway {Name} hdg {Heading:F0}: wind {WindDir:F0}°/{WindKt:F0} kt " +
            "-> head {Head:F0} kt, cross {Cross:F0} kt (limits tail {Tail:F0}, " +
            "cross {CrossLimit:F0}); length {Length:F0} m vs required " +
            "TO {To:F0} m / LDG {Ldg:F0} m at this weight{Warning}",
            rwy.Name, rwy.Heading, windDir, windKt, headwind, crosswind,
            aircraft.Type.MaxTailwindKts, aircraft.Type.MaxCrosswindKts,
            lengthMeters, aircraft.RequiredTakeoffDistanceMeters,
            aircraft.RequiredLandingDistanceMeters,
            headwind < -aircraft.Type.MaxTailwindKts
                ? "  ⚠ TAILWIND OVER LIMIT"
                : crosswind > aircraft.Type.MaxCrosswindKts
                    ? "  ⚠ CROSSWIND OVER LIMIT"
                    : lengthMeters < aircraft.RequiredTakeoffDistanceMeters
                        ? "  ⚠ SHORT FOR THIS WEIGHT"
                        : "");
    }

    private static double WrapDeg(double deg)
    {
        while (deg > 180.0) deg -= 360.0;
        while (deg < -180.0) deg += 360.0;
        return deg;
    }

    // Signed cross-track distance (metres) of a point from the runway
    // axis through the threshold: the sign says which side it is on.
    private static double RunwaySideMeters(
        double lat, double lon,
        double thresholdLat, double thresholdLon, double headingDeg)
    {
        var metersPerDegreeLon =
            111320.0 * Math.Cos(thresholdLat * Math.PI / 180.0);
        var dx = (lon - thresholdLon) * metersPerDegreeLon;
        var dy = (lat - thresholdLat) * 111320.0;
        var hRad = headingDeg * Math.PI / 180.0;
        var dirX = Math.Sin(hRad);
        var dirY = Math.Cos(hRad);
        return dirX * dy - dirY * dx;
    }

    private static double PathLengthMeters(List<TaxiNode> path)
    {
        var total = 0.0;
        for (var i = 1; i < path.Count; i++)
            total += PreparedTaxiGraph.DistanceMeters(path[i - 1], path[i]);
        return total;
    }

    // ------------------------------------------------------------------- map

    private static string StandNameOf(Parking pk) =>
        $"{pk.Name ?? "stand"} {pk.Number}{pk.Suffix}".Trim();

    /// Test 202: aircraft spawned before stand identity was
    /// recorded (or by a path that only reserved occupancy)
    /// adopt the real gate they are physically on: nearest
    /// GATE parking within 90 m sets ParkingId + pose, so the
    /// helper dock targets that claimed gate, not a toggle.
    private static void EnsureStandIdentity(AircraftManager m)
    {
        if (_parkings == null ||
            (m.StandParkingId >= 0 &&
             m.ArrivalStandPose.HasValue)) return;
        var pos = m.GetPosition();
        if (pos.Lat == 0) return;
        var gate = _parkings
            .Where(pk => pk.HasJetway ||
                (pk.Type?.StartsWith("GATE") ?? false))
            .OrderBy(pk => PreparedTaxiGraph.DistanceMeters(
                pos.Lat, pos.Lon, pk.Latitude, pk.Longitude))
            .FirstOrDefault();
        if (gate == null || PreparedTaxiGraph.DistanceMeters(
                pos.Lat, pos.Lon,
                gate.Latitude, gate.Longitude) > 90) return;
        m.StandParkingId = gate.ParkingId;
        m.ArrivalStandPose =
            (gate.Latitude, gate.Longitude, gate.Heading);
        m.OriginStand = StandNameOf(gate);
        _occupiedParkingIds.Add(gate.ParkingId);
        Log.Information(
            "🧰 Stand real adoptado {Callsign}: {Stand} " +
            "parkingId={ParkingId}", m.Callsign,
            m.OriginStand, gate.ParkingId);
    }

    /// Jetway stand for this aircraft: HasJetway / GATE_* type,
    /// matched by arrival ParkingId first, stand name second.
    private static bool StandHasJetway(AircraftManager m)
    {
        // Test 193: ParkingIds collide between airports; a
        // remote arrival must not inherit a loaded-airport gate.
        if (m.IsRemoteFlightPlanFlight &&
            !string.Equals(m.RouteTo, _airportIdent,
                StringComparison.OrdinalIgnoreCase) &&
            m.ArrivalParkingId >= 0)
            return false;
        if (_parkings == null) return false;
        bool Gate(Parking pk) => pk.HasJetway ||
            (pk.Type?.StartsWith("GATE") ?? false);
        var exact = _parkings.FirstOrDefault(pk =>
                m.StandParkingId >= 0 &&
                pk.ParkingId == m.StandParkingId) ??
            _parkings.FirstOrDefault(pk =>
                m.ArrivalParkingId >= 0 &&
                pk.ParkingId == m.ArrivalParkingId);
        if (exact != null) return Gate(exact);
        if (_parkings.Any(pk => Gate(pk) &&
                 StandNameOf(pk) == m.OriginStand))
            return true;
        // Test 159: cobus only at remote stands. If the stand
        // id/name did not match (spawned/static aircraft), the
        // nearest parking to the aircraft decides: a GATE_*
        // within 70 m means jetway, never a bus at a finger.
        var pos = m.GetPosition();
        if (pos.Lat == 0) return false;
        // Nearest GATE, not nearest parking overall: an
        // adjacent ramp point a metre closer used to veto
        // the jetway stand the aircraft is actually on.
        var nearestGate = _parkings.Where(Gate)
            .OrderBy(pk => PreparedTaxiGraph.DistanceMeters(
                pos.Lat, pos.Lon, pk.Latitude, pk.Longitude))
            .FirstOrDefault();
        return nearestGate != null &&
            PreparedTaxiGraph.DistanceMeters(pos.Lat, pos.Lon,
                nearestGate.Latitude,
                nearestGate.Longitude) <= 90;
    }

    private static (double X, double Y) ToWorldMeters(double lat, double lon)
    {
        var metersPerDegreeLon = 111320.0 * Math.Cos(_originLat * Math.PI / 180.0);
        return ((lon - _originLon) * metersPerDegreeLon,
                -(lat - _originLat) * 111320.0);
    }

    // GSX-style dark theme via implicit styles on the window: every
    // existing control picks it up without touching handlers, layout
    // or the confirmed map colours. No external packages, no XAML.
    private static void ApplyDarkTheme(Window window)
    {
        Style MakeStyle(Type target,
            params (DependencyProperty Prop, object Value)[] setters)
        {
            var style = new Style(target);
            foreach (var (prop, value) in setters)
                style.Setters.Add(new Setter(prop, value));
            return style;
        }

        var button = MakeStyle(typeof(Button),
            (Control.BackgroundProperty, UiCard),
            (Control.ForegroundProperty, UiText),
            (Control.BorderBrushProperty, UiBorder),
            (Control.BorderThicknessProperty, new Thickness(1)),
            (Control.PaddingProperty, new Thickness(6, 3, 6, 3)),
            (Control.FontWeightProperty, FontWeights.SemiBold),
            (FrameworkElement.CursorProperty,
                System.Windows.Input.Cursors.Hand));
        button.Triggers.Add(new Trigger
        {
            Property = UIElement.IsMouseOverProperty,
            Value = true,
            Setters =
            {
                new Setter(Control.BackgroundProperty,
                    new SolidColorBrush(Color.FromRgb(52, 58, 72))),
                new Setter(Control.BorderBrushProperty, UiAccent)
            }
        });
        button.Triggers.Add(new Trigger
        {
            Property = UIElement.IsEnabledProperty,
            Value = false,
            Setters =
            {
                new Setter(Control.ForegroundProperty, UiMuted),
                new Setter(UIElement.OpacityProperty, 0.55)
            }
        });
        window.Resources[typeof(Button)] = button;

        window.Resources[typeof(TextBlock)] = MakeStyle(
            typeof(TextBlock),
            (TextBlock.ForegroundProperty, UiText));
        window.Resources[typeof(CheckBox)] = MakeStyle(
            typeof(CheckBox),
            (Control.ForegroundProperty, UiText));
        window.Resources[typeof(ComboBox)] = MakeStyle(
            typeof(ComboBox),
            (Control.BackgroundProperty, UiCard),
            (Control.ForegroundProperty, UiText),
            (Control.BorderBrushProperty, UiBorder));
        window.Resources[typeof(TextBox)] = MakeStyle(
            typeof(TextBox),
            (Control.BackgroundProperty, UiCard),
            (Control.ForegroundProperty, UiText),
            (Control.BorderBrushProperty, UiBorder),
            (Control.PaddingProperty, new Thickness(4, 2, 4, 2)));
        window.Resources[typeof(ListBox)] = MakeStyle(
            typeof(ListBox),
            (Control.BackgroundProperty, UiCard),
            (Control.ForegroundProperty, UiText),
            (Control.BorderBrushProperty, UiBorder));
        window.Resources[typeof(ToolTip)] = MakeStyle(
            typeof(ToolTip),
            (Control.BackgroundProperty, UiPanel),
            (Control.ForegroundProperty, UiText),
            (Control.BorderBrushProperty, UiAccent),
            (Control.PaddingProperty, new Thickness(8, 5, 8, 5)));
    }

    private static void BuildMap()
    {
        if (_worldLayer == null || _mapBuilt ||
            (_originLat == 0 && _originLon == 0)) return;
        _mapBuilt = true;
        _worldLayer.Children.Clear();
        _fleetMarkers.Clear();
        _trafficMarkers.Clear();
        // Audit 137: children were just cleared above; these
        // dictionaries still pointed at detached elements.
        _iconLabels.Clear();
        _fireTruckMarkers.Clear();
        _userMarker = null;
        _loadedTiles.Clear();
        // Real satellite map under the airport drawing (Esri World
        // Imagery tiles, cached by WPF). If there is no internet the
        // dark background and the taxi drawing still work.
        _tileLayer = new Canvas { Opacity = 0.92 };
        _worldLayer.Children.Add(_tileLayer);
        _satelliteRunwayLayer = new Canvas();
        _worldLayer.Children.Add(_satelliteRunwayLayer);
        _amdbLayer = new Canvas();
        _amdbBuilt = false;
        _worldLayer.Children.Add(_amdbLayer);
        _mapLines.Clear();
        _runwayCentrelines.Clear();
        _parkingMarkers.Clear();
        _runwayLabels.Clear();

        // Runways: primary/secondary end pairs, 45 m wide with centreline.
        for (var i = 0; i + 1 < _runwayEnds.Count; i += 2)
        {
            var (rx1, ry1) = ToWorldMeters(_runwayEnds[i].Lat, _runwayEnds[i].Lon);
            var (rx2, ry2) = ToWorldMeters(_runwayEnds[i + 1].Lat, _runwayEnds[i + 1].Lon);
            _satelliteRunwayLayer.Children.Add(new Line
            {
                X1 = rx1, Y1 = ry1, X2 = rx2, Y2 = ry2,
                Stroke = new SolidColorBrush(Color.FromRgb(55, 55, 60)),
                StrokeThickness = 45,
                StrokeStartLineCap = PenLineCap.Square,
                StrokeEndLineCap = PenLineCap.Square
            });
            // Centreline thickness/dashes are refreshed on zoom (see
            // RefreshStrokeThicknesses): fixed at build time they came
            // out as a 30 m white band with 240 m dashes.
            var centreline = new Line
            {
                X1 = rx1, Y1 = ry1, X2 = rx2, Y2 = ry2,
                Stroke = Brushes.White
            };
            _runwayCentrelines.Add(centreline);
            _satelliteRunwayLayer.Children.Add(centreline);
            // Designator label at each threshold, screen-sized via
            // RefreshStrokeThicknesses like every other map stroke.
            foreach (var end in new[] { _runwayEnds[i], _runwayEnds[i + 1] })
            {
                var (lx, ly) = ToWorldMeters(end.Lat, end.Lon);
                var label = new TextBlock
                {
                    Text = RunwayDesignator(end),
                    Foreground = Brushes.White,
                    Background = RouteCasingBrush,
                    FontWeight = FontWeights.Bold,
                    Tag = (lx, ly),
                    IsHitTestVisible = false
                };
                _runwayLabels.Add(label);
                _satelliteRunwayLayer.Children.Add(label);
            }
        }

        if (_taxiEdges != null && _taxiNodes != null)
        {
            var stroke = new SolidColorBrush(Color.FromRgb(90, 90, 90));
            foreach (var edge in _taxiEdges)
            {
                if (!_taxiNodes.TryGetValue(edge.FromNodeId, out var a) ||
                    !_taxiNodes.TryGetValue(edge.ToNodeId, out var b))
                    continue;

                var (x1, y1) = ToWorldMeters(a.Latitude, a.Longitude);
                var (x2, y2) = ToWorldMeters(b.Latitude, b.Longitude);

                var line = new Line
                {
                    X1 = x1, Y1 = y1, X2 = x2, Y2 = y2,
                    Stroke = stroke,
                    StrokeThickness = 1.2 / _pixelsPerMeter
                };
                _mapLines.Add(line);
                // Not drawn: satellite + orange route only.
            }
        }

        if (_parkings != null)
        {
            foreach (var parking in _parkings)
            {
                var (x, y) = ToWorldMeters(parking.Latitude, parking.Longitude);
                // Constant screen size, refreshed on zoom; a fixed world
                // size made these 40 m discs. Centre kept in Tag so the
                // refresh can re-centre them at the new size.
                var marker = new Ellipse
                {
                    Fill = parking.Type != null && parking.Type.StartsWith("G")
                        ? Brushes.Yellow
                        : Brushes.Gray,
                    Tag = (x, y)
                };
                _parkingMarkers.Add(marker);
                // Not drawn: satellite + orange route only.
            }
        }

        // Dark casing under each route so orange/yellow stay readable
        // over bright satellite tiles; colours themselves unchanged.
        _routeCasing = new Polyline
        {
            Stroke = RouteCasingBrush,
            StrokeThickness = 4.5 / _pixelsPerMeter,
            StrokeLineJoin = PenLineJoin.Round,
            IsHitTestVisible = false
        };
        _worldLayer.Children.Add(_routeCasing);
        _routeLine = new Polyline
        {
            Stroke = Brushes.Orange,
            StrokeThickness = 2.5 / _pixelsPerMeter,
            StrokeLineJoin = PenLineJoin.Round
        };
        _worldLayer.Children.Add(_routeLine);
        _lineupCasing = new Polyline
        {
            Stroke = RouteCasingBrush,
            StrokeThickness = 3.6 / _pixelsPerMeter,
            StrokeLineJoin = PenLineJoin.Round,
            IsHitTestVisible = false
        };
        _worldLayer.Children.Add(_lineupCasing);
        _lineupLine = new Polyline
        {
            Stroke = Brushes.Yellow,
            // Thinner than the taxi route, as Jon asked.
            StrokeThickness = 1.8 / _pixelsPerMeter,
            StrokeLineJoin = PenLineJoin.Round
        };
        _worldLayer.Children.Add(_lineupLine);
        if (_lastRoutePath != null) DrawRoute(_lastRoutePath);
        if (_lastLineUpPath != null) DrawLineUp(_lastLineUpPath);

        // Flight-plan legs in cyan, under the aircraft marker: the
        // circuit the plan will fly, visible before takeoff.
        _flightPlanLine = new Polyline
        {
            Stroke = Brushes.DeepSkyBlue,
            StrokeThickness = 2.0 / _pixelsPerMeter,
            StrokeLineJoin = PenLineJoin.Round
        };
        _worldLayer.Children.Add(_flightPlanLine);
        if (_lastFlightPlan != null) DrawFlightPlan(_lastFlightPlan);

        // Arrival taxi route in grey: calculated during the
        // approach (stand assigned before touchdown, like ATC
        // would), driven after runway exit and the await point.
        _arrivalLine = new Polyline
        {
            Stroke = Brushes.Gray,
            StrokeThickness = 1.2 / _pixelsPerMeter,
            StrokeLineJoin = PenLineJoin.Round
        };
        _worldLayer.Children.Add(_arrivalLine);
        if (_lastArrivalPath != null) DrawArrivalRoute(_lastArrivalPath);

        _aircraftMarker = AircraftIcons.Build(
            AircraftSilhouette.Medium2, 35.8, 37.6, Brushes.Red);
        _aircraftMarker.ToolTip = "TBR001";
        // Audit 137: the fleet loop already draws the selected
        // aircraft green with its real silhouette; this fixed
        // medium red copy underneath only peeked out around it.
        _aircraftMarker.Visibility = Visibility.Collapsed;
        ToolTipService.SetInitialShowDelay(_aircraftMarker, 100);
        _worldLayer.Children.Add(_aircraftMarker);
        UpdateMarkerSize();
        if (_amdbMode) SetAmdbMode(true);
        else if (_amdbLayer != null)
            _amdbLayer.Visibility = Visibility.Collapsed;
    }

    private static readonly List<System.Windows.Shapes.Rectangle>
        _fireTruckMarkers = new();


    // Optional mod integration (Test 124): Emergency Response On
    // Demand by TechN9ne225 listens on 127.0.0.1:24780 and its
    // panel sends GET commands (/spawnground, /dispatchground,
    // /standdownground). We only call it if the user installed it
    // separately; nothing of the mod is distributed with
    // TrafficBrain. Short timeout: no answer = our own dispatch.
    private static readonly System.Net.Http.HttpClient _modHttp =
        new() { Timeout = TimeSpan.FromSeconds(3) };

    private static async System.Threading.Tasks.Task<bool>
        TryEmergencyModAsync(params string[] commands)
    {
        // Once the mod accepts one command it owns the dispatch:
        // falling back to our own trucks after a partial success
        // (spawn accepted, dispatch timed out) would send both
        // fleets. Only a clean no-answer on the first command
        // means "mod not running" and allows our fallback.
        var accepted = false;
        try
        {
            for (var i = 0; i < commands.Length; i++)
            {
                if (i > 0)
                    // Give the spawned SimObjects a moment to
                    // exist before asking them to dispatch.
                    await System.Threading.Tasks.Task.Delay(1200);
                using var response = await _modHttp.GetAsync(
                    $"http://127.0.0.1:24780/{commands[i]}");
                if (!response.IsSuccessStatusCode)
                {
                    if (accepted)
                        Log.Warning(
                            "🚒 Mod aceptó el spawn pero no el " +
                            "{Command}; no lanzo también el " +
                            "dispatch propio", commands[i]);
                    return accepted;
                }
                accepted = true;
            }
            return true;
        }
        catch (Exception ex)
        {
            if (accepted)
                Log.Warning(ex,
                    "🚒 Mod aceptó el spawn y luego no respondió; " +
                    "no lanzo también el dispatch propio");
            return accepted;
        }
    }

    // Test 126: EMERG also opens the optional mod when it is not
    // running yet. Jon asked for the app to launch
    // MSFS_EmergencyResponder.exe itself; the Test 125 build only
    // talked to an already-running mod, so with the mod closed it
    // silently fell back to our own trucks. Nothing of the mod is
    // distributed: we only start the copy the user downloaded.
    private const string EmergencyModExeName =
        "MSFS_EmergencyResponder.exe";
    private const string EmergencyModPathFileName =
        "trafficbrain-emergencymod.path";
    private static bool _emergencyModBusy;

    private static async System.Threading.Tasks.Task<bool>
        TryEmergencyModWithAutoLaunchAsync()
    {
        // One EMERG at a time: a second click while we search /
        // launch / wait must not start a second copy of the mod
        // or fall back to our own trucks on top of the first.
        if (_emergencyModBusy)
        {
            Log.Information(
                "🚒 Ya estoy abriendo el mod opcional; espera " +
                "a que responda antes de pulsar EMERG otra vez");
            return true;
        }
        _emergencyModBusy = true;
        try
        {
            // Already running? Same as Test 125, anti-double-
            // dispatch guard inside TryEmergencyModAsync intact.
            if (await TryEmergencyModAsync(
                    "spawnground", "dispatchground"))
                return true;

            Log.Information(
                "🚒 Mod opcional no responde; busco {Exe} para " +
                "abrirlo yo (Emergency Response On Demand " +
                "© TechN9ne225, descarga aparte)",
                EmergencyModExeName);
            // Searching Downloads can take a while; keep it off
            // the UI thread.
            var exe = await System.Threading.Tasks.Task.Run(
                FindEmergencyModExe);
            if (exe == null)
            {
                Log.Warning(
                    "🚒 No encuentro {Exe}. Ponlo junto a " +
                    "TrafficBrain (en {Dir}) o ábrelo a mano " +
                    "antes de pulsar EMERG; mientras tanto uso " +
                    "el dispatch propio",
                    EmergencyModExeName, AppContext.BaseDirectory);
                return false;
            }

            RememberEmergencyModPath(exe);
            if (!LaunchEmergencyMod(exe))
                return false;

            Log.Information(
                "🚒 {Exe} abierto minimizado desde {Path}; " +
                "espero hasta 10 s a que responda",
                EmergencyModExeName, exe);
            if (!await WaitForEmergencyModAsync())
            {
                Log.Warning(
                    "🚒 Abrí {Exe} pero no respondió en 10 s. " +
                    "Mira si Windows pide permiso (UAC) o si su " +
                    "ventana espera algo; ábrelo a mano si hace " +
                    "falta. Uso el dispatch propio",
                    EmergencyModExeName);
                return false;
            }

            // Port answers: send the commands once, with the
            // same anti-double-dispatch guard as always.
            if (await TryEmergencyModAsync(
                    "spawnground", "dispatchground"))
            {
                Log.Information(
                    "🚒 Mod abierto por TrafficBrain y comandos " +
                    "aceptados: Emergency Response On Demand " +
                    "© TechN9ne225 (opcional, descarga aparte)");
                return true;
            }
            Log.Warning(
                "🚒 El mod abrió el puerto pero no aceptó el " +
                "dispatch; ábrelo a mano y revisa su ventana. " +
                "Uso el dispatch propio");
            return false;
        }
        finally
        {
            _emergencyModBusy = false;
        }
    }

    private static string? FindEmergencyModExe()
    {
        var appDir = AppContext.BaseDirectory;

        // 1) Path remembered from a previous successful find.
        try
        {
            var pathFile = System.IO.Path.Combine(
                appDir, EmergencyModPathFileName);
            if (System.IO.File.Exists(pathFile))
            {
                var saved = System.IO.File
                    .ReadAllText(pathFile).Trim();
                if (saved.Length > 0
                    && System.IO.File.Exists(saved))
                {
                    Log.Information(
                        "🚒 Ruta guardada del mod: {Path}", saved);
                    return saved;
                }
                Log.Information(
                    "🚒 La ruta guardada del mod ya no existe " +
                    "({Path}); busco de nuevo", saved);
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex,
                "🚒 No pude leer la ruta guardada del mod; " +
                "busco de nuevo");
        }

        // 2) Usual places, each at most 3 folders deep so a
        // huge Downloads cannot stall the search forever.
        var roots = new List<(string Label, string Dir)>
        {
            ("carpeta de TrafficBrain", appDir),
            ("Escritorio", Environment.GetFolderPath(
                Environment.SpecialFolder.Desktop)),
            ("Descargas", System.IO.Path.Combine(
                Environment.GetFolderPath(
                    Environment.SpecialFolder.UserProfile),
                "Downloads")),
            ("Documentos", Environment.GetFolderPath(
                Environment.SpecialFolder.MyDocuments)),
            ("Community MSFS 2024 (Steam)",
                System.IO.Path.Combine(
                    Environment.GetFolderPath(
                        Environment.SpecialFolder.ApplicationData),
                    "Microsoft Flight Simulator 2024",
                    "Packages", "Community")),
            ("Community MSFS 2024 (Microsoft Store)",
                System.IO.Path.Combine(
                    Environment.GetFolderPath(
                        Environment.SpecialFolder
                            .LocalApplicationData),
                    "Packages",
                    "Microsoft.Limitless_8wekyb3d8bbwe",
                    "LocalCache", "Packages", "Community")),
        };
        var seen = new HashSet<string>(
            StringComparer.OrdinalIgnoreCase);
        foreach (var (label, dir) in roots)
        {
            if (string.IsNullOrWhiteSpace(dir)
                || !seen.Add(dir))
                continue;
            if (!System.IO.Directory.Exists(dir))
            {
                Log.Information(
                    "🚒 Busco el mod en {Label}: {Dir} " +
                    "(no existe, salto)", label, dir);
                continue;
            }
            Log.Information(
                "🚒 Busco el mod en {Label}: {Dir}", label, dir);
            var found = SearchEmergencyModExe(dir, 3);
            if (found != null)
            {
                Log.Information(
                    "🚒 Mod encontrado en {Label}: {Path}",
                    label, found);
                return found;
            }
        }
        return null;
    }

    private static string? SearchEmergencyModExe(
        string root, int maxDepth)
    {
        // Iterative walk; unreadable folders and junctions /
        // symlinks are skipped instead of aborting the search.
        var pending = new Stack<(string Dir, int Depth)>();
        pending.Push((root, 0));
        while (pending.Count > 0)
        {
            var (dir, depth) = pending.Pop();
            try
            {
                foreach (var file in System.IO.Directory
                             .EnumerateFiles(
                                 dir, EmergencyModExeName))
                    return file;
            }
            catch (Exception)
            {
                continue;
            }
            if (depth >= maxDepth) continue;
            try
            {
                foreach (var sub in System.IO.Directory
                             .EnumerateDirectories(dir))
                {
                    try
                    {
                        if ((new System.IO.DirectoryInfo(sub)
                                 .Attributes
                             & System.IO.FileAttributes
                                 .ReparsePoint) != 0)
                            continue;
                    }
                    catch (Exception)
                    {
                        continue;
                    }
                    pending.Push((sub, depth + 1));
                }
            }
            catch (Exception)
            {
                // Unreadable folder: keep searching elsewhere.
            }
        }
        return null;
    }

    private static void RememberEmergencyModPath(string exe)
    {
        try
        {
            System.IO.File.WriteAllText(
                System.IO.Path.Combine(
                    AppContext.BaseDirectory,
                    EmergencyModPathFileName),
                exe);
            Log.Information(
                "🚒 Ruta del mod guardada para la próxima vez: " +
                "{Path}", exe);
        }
        catch (Exception ex)
        {
            Log.Warning(ex,
                "🚒 No pude guardar la ruta del mod; lo " +
                "buscaré de nuevo la próxima vez");
        }
    }

    private static bool LaunchEmergencyMod(string exe)
    {
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory =
                    System.IO.Path.GetDirectoryName(exe)
                    ?? AppContext.BaseDirectory,
                UseShellExecute = true,
                WindowStyle =
                    System.Diagnostics.ProcessWindowStyle
                        .Minimized
            };
            var process =
                System.Diagnostics.Process.Start(start);
            Log.Information(
                "🚒 Lanzando {Path} minimizado (pid {Pid})",
                exe, process?.Id);
            return true;
        }
        catch (Exception ex)
        {
            Log.Warning(ex,
                "🚒 No pude abrir {Path}. Ábrelo a mano antes " +
                "de pulsar EMERG; uso el dispatch propio", exe);
            return false;
        }
    }

    private static async System.Threading.Tasks.Task<bool>
        WaitForEmergencyModAsync()
    {
        // Probe the port only (no command sent) every ~400 ms
        // for up to 10 s, so spawnground is sent exactly once
        // and cannot duplicate ground objects while the mod
        // is still starting.
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var client =
                    new System.Net.Sockets.TcpClient();
                using var timeout =
                    new System.Threading
                        .CancellationTokenSource(300);
                await client.ConnectAsync(
                    "127.0.0.1", 24780, timeout.Token);
                if (client.Connected) return true;
            }
            catch (Exception)
            {
                // Not up yet; keep waiting.
            }
            await System.Threading.Tasks.Task.Delay(400);
        }
        return false;
    }

    private static void DrawFireTruckMarkers(double lat, double lon)
    {
        if (_worldLayer == null) return;
        foreach (var old in _fireTruckMarkers)
            _worldLayer.Children.Remove(old);
        _fireTruckMarkers.Clear();
        for (var i = 0; i < 2; i++)
        {
            var (x, y) = ToWorldMeters(lat + i * 0.0002, lon);
            var size = 14 / _pixelsPerMeter;
            var marker = new System.Windows.Shapes.Rectangle
            {
                Width = size, Height = size,
                Fill = Brushes.Red, Stroke = Brushes.White,
                StrokeThickness = 1.5 / _pixelsPerMeter,
                ToolTip = i == 0 ? "🚒 ASO_Firetruck02"
                                 : "🚒 Truck Fire Airport Medium",
                Tag = (x, y)
            };
            Canvas.SetLeft(marker, x - size / 2);
            Canvas.SetTop(marker, y - size / 2);
            _worldLayer.Children.Add(marker);
            _fireTruckMarkers.Add(marker);
        }
    }

    // Positional siren: volume falls with distance from the
    // user aircraft to the trucks; generated tone, no assets.
    // SoundPlayer has no volume knob, so the distance volume is
    // baked into the samples; it loops until EMERG 1/2 stops it.
    private static System.Media.SoundPlayer? _sirenPlayer;
    private static bool _sirenActive;
    private static double _sirenVolume = -1;

    private static void PlaySirenAt(double lat, double lon,
        bool onlyIfVolumeChanged = false)
    {
        try
        {
            var dist = _userLat == 0 ? 200
                : PreparedTaxiGraph.DistanceMeters(
                    _userLat, _userLon, lat, lon);
            var volume = Math.Clamp(1.0 - dist / 1500.0, 0.05, 1.0);
            // Rebuilding the loop every second would restart the
            // tone audibly; only when the change is noticeable.
            if (onlyIfVolumeChanged
                && Math.Abs(volume - _sirenVolume) < 0.08)
                return;
            StopSiren();
            _sirenActive = true;
            _sirenVolume = volume;
            _sirenPlayer = new System.Media.SoundPlayer(
                new System.IO.MemoryStream(BuildSirenWav(volume)));
            _sirenPlayer.PlayLooping();
            Log.Information(
                "🚨 Siren at trucks, {Dist:F0} m from user, vol {Vol:P0}",
                dist, volume);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Siren failed");
        }
    }

    private static void StopSiren()
    {
        _sirenActive = false;
        _sirenVolume = -1;
        _sirenPlayer?.Stop();
        _sirenPlayer?.Dispose();
        _sirenPlayer = null;
    }

    private static byte[] BuildSirenWav(double volume)
    {
        const int rate = 22050, seconds = 4;
        using var ms = new System.IO.MemoryStream();
        using var bw = new System.IO.BinaryWriter(ms);
        var samples = rate * seconds;
        bw.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(36 + samples * 2);
        bw.Write(System.Text.Encoding.ASCII.GetBytes("WAVEfmt "));
        bw.Write(16); bw.Write((short)1); bw.Write((short)1);
        bw.Write(rate); bw.Write(rate * 2);
        bw.Write((short)2); bw.Write((short)16);
        bw.Write(System.Text.Encoding.ASCII.GetBytes("data"));
        bw.Write(samples * 2);
        var phase = 0.0;
        for (var i = 0; i < samples; i++)
        {
            var t = i / (double)rate;
            var freq = 700 + 400 * Math.Sin(2 * Math.PI * 0.5 * t);
            // Integrate phase: sin(2*pi*freq*t) with a moving freq
            // clicks and warps; the integral loops seamlessly.
            phase += 2 * Math.PI * freq / rate;
            var v = (short)(Math.Sin(phase) * 12000 * volume);
            bw.Write(v);
        }
        bw.Flush();
        return ms.ToArray();
    }

    // Route of the SELECTED aircraft, not the first spawned:
    // redraw taxi/line-up/flight-plan from its own manager.
    private static void RedrawSelectedRoute()
    {
        // Test 199: whole redraw on the UI thread like its
        // Draw* siblings; the clear branches and CentreMapOn
        // touched WPF directly from wherever this was called.
        RunOnUi(RedrawSelectedRouteOnUi);
    }

    private static void RedrawSelectedRouteOnUi()
    {
        var m = _aircraftManager;
        if (m == null) return;
        // Audit 137: clear every layer the new selection does not
        // own, casing included, or the previous aircraft's route
        // ghost stays on the map.
        var taxi = m.GetTaxiPath();
        if (taxi is { Count: >= 2 }) DrawRoute(taxi);
        else
        {
            if (_routeLine != null)
                _routeLine.Points = new PointCollection();
            if (_routeCasing != null)
                _routeCasing.Points = new PointCollection();
            _lastRoutePath = null;
        }
        var lineup = m.GetLineUpPath();
        if (lineup is { Count: >= 2 }) DrawLineUp(lineup);
        else
        {
            if (_lineupLine != null)
                _lineupLine.Points = new PointCollection();
            if (_lineupCasing != null)
                _lineupCasing.Points = new PointCollection();
            _lastLineUpPath = null;
        }
        if (m.CurrentFlightPlan != null)
            DrawFlightPlan(m.CurrentFlightPlan);
        else
        {
            if (_flightPlanLine != null)
                _flightPlanLine.Points = new PointCollection();
            _lastFlightPlan = null;
        }
        var pos = m.GetCurrentPosition();
        if (pos.HasValue)
            CentreMapOn(pos.Value.Lat, pos.Value.Lon,
                pixelsPerMeter: _pixelsPerMeter);
    }

    // P0-3: route drawing is called from the SimConnect pump
    // thread (runway-change re-route, arrival providers) and
    // from the UI thread (spawn buttons). Writing Polyline.Points
    // off the UI thread throws InvalidOperationException inside
    // the pump, whose catch-all tears the connection down. All
    // route draws go through here: state (_last*Path) mutates
    // immediately, WPF mutation is marshalled like
    // DrawArrivalRoute already did.
    private static void RunOnUi(Action draw)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
            dispatcher.BeginInvoke(draw);
        else draw();
    }

    private static void DrawRoute(List<TaxiNode> path)
    {
        _lastRoutePath = path;
        if (_routeLine == null) return;
        RunOnUi(() =>
        {
            if (_routeLine == null) return;
            _routeLine.Points = new PointCollection(
                path.Select(n =>
                {
                    var (x, y) = ToWorldMeters(n.Latitude, n.Longitude);
                    return new Point(x, y);
                }));
            if (_routeCasing != null)
                _routeCasing.Points = _routeLine.Points;
        });
    }

    private static void DrawArrivalRoute(List<TaxiNode> path)
    {
        _lastArrivalPath = path;
        if (_arrivalLine == null) return;
        RunOnUi(() =>
        {
            if (_arrivalLine == null) return;
            _arrivalLine.Points = new PointCollection(
                path.Select(n =>
                {
                    var (x, y) = ToWorldMeters(n.Latitude, n.Longitude);
                    return new Point(x, y);
                }));
        });
    }

    private static void DrawFlightPlan(FlightPlan plan)
    {
        _lastFlightPlan = plan;
        if (_flightPlanLine == null) return;
        var points = new List<Point>();
        var (tx, ty) = ToWorldMeters(
            plan.DepartureRunway.ThresholdLatitude,
            plan.DepartureRunway.ThresholdLongitude);
        points.Add(new Point(tx, ty));
        foreach (var leg in plan.Legs)
        {
            var (x, y) = ToWorldMeters(leg.Latitude, leg.Longitude);
            points.Add(new Point(x, y));
        }
        // Test 199: WPF mutation marshalled like DrawRoute.
        RunOnUi(() =>
        {
            if (_flightPlanLine != null)
                _flightPlanLine.Points =
                    new PointCollection(points);
        });
    }

    private static void ClearRoute()
    {
        _lastLineUpPath = null;
        _lastRoutePath = null;
        _lastFlightPlan = null;
        _lastArrivalPath = null;
        RunOnUi(() =>
        {
            if (_lineupLine != null)
                _lineupLine.Points = new PointCollection();
            if (_lineupCasing != null)
                _lineupCasing.Points = new PointCollection();
            if (_routeCasing != null)
                _routeCasing.Points = new PointCollection();
            if (_arrivalLine != null)
                _arrivalLine.Points = new PointCollection();
            if (_routeLine != null)
                _routeLine.Points = new PointCollection();
            if (_flightPlanLine != null)
                _flightPlanLine.Points = new PointCollection();
        });
    }

    private static bool UserOnRunway(
        (string Name, double Lat, double Lon, double Heading, double Length, double ThrElevFt, double FarElevFt) rwy)
    {
        if (!_userPosition.HasValue || rwy.Name == null) return false;
        var east = (_userPosition.Value.Lon - rwy.Lon) * 111320.0 *
                   Math.Cos(rwy.Lat * Math.PI / 180.0);
        var north = (_userPosition.Value.Lat - rwy.Lat) * 111320.0;
        var hdgRad = rwy.Heading * Math.PI / 180.0;
        var along = east * Math.Sin(hdgRad) + north * Math.Cos(hdgRad);
        var cross = east * Math.Cos(hdgRad) - north * Math.Sin(hdgRad);
        return along > -100 && along < 4000 && Math.Abs(cross) < 45;
    }

    private static void CentreMapOn(double lat, double lon, double pixelsPerMeter)
    {
        (_centerX, _centerY) = ToWorldMeters(lat, lon);
        // Test 199: same clamp as Zoom. Callers passing the
        // current ppm (or a fit-to-route value) could push it
        // past the world-zoom floor / street ceiling that
        // 198's label clamp and stroke maths assume.
        _pixelsPerMeter = Math.Clamp(pixelsPerMeter,
            0.000025, 2.0);
        RefreshStrokeThicknesses();
        ApplyMapTransform();
    }

    private static void Zoom(double factor)
    {
        _pixelsPerMeter = Math.Clamp(_pixelsPerMeter * factor, 0.000025, 2.0);
        RefreshStrokeThicknesses();
        ApplyMapTransform();
    }

    private static void RefreshStrokeThicknesses()
    {
        foreach (var line in _mapLines)
            line.StrokeThickness = 1.2 / _pixelsPerMeter;
        foreach (var centreline in _runwayCentrelines)
        {
            centreline.StrokeThickness = 1.5 / _pixelsPerMeter;
            // Dash units are multiples of the thickness: scale them so
            // dashes stay ~30 m with ~20 m gaps at any zoom.
            centreline.StrokeDashArray = new DoubleCollection
                { 20.0 * _pixelsPerMeter, 13.3 * _pixelsPerMeter };
        }
        foreach (var marker in _parkingMarkers)
        {
            if (marker.Tag is not (double x, double y)) continue;
            var size = 5.0 / _pixelsPerMeter;
            marker.Width = size;
            marker.Height = size;
            Canvas.SetLeft(marker, x - size / 2);
            Canvas.SetTop(marker, y - size / 2);
        }
        if (_routeCasing != null)
            _routeCasing.StrokeThickness = 4.5 / _pixelsPerMeter;
        if (_routeLine != null)
            _routeLine.StrokeThickness = 2.5 / _pixelsPerMeter;
        if (_lineupCasing != null)
            _lineupCasing.StrokeThickness = 3.6 / _pixelsPerMeter;
        if (_lineupLine != null)
            _lineupLine.StrokeThickness = 1.8 / _pixelsPerMeter;
        if (_flightPlanLine != null)
            _flightPlanLine.StrokeThickness = 2.0 / _pixelsPerMeter;
        // Was missing here: the grey arrival line kept its build-time
        // thickness at every zoom (same bug as the yellow line, T99).
        if (_arrivalLine != null)
            _arrivalLine.StrokeThickness = 1.2 / _pixelsPerMeter;
        foreach (var label in _runwayLabels)
        {
            if (label.Tag is not (double lx, double ly)) continue;
            label.Visibility = _pixelsPerMeter < 0.0015
                ? Visibility.Collapsed : Visibility.Visible;
            label.FontSize = MapFontSize(13.0);
            Canvas.SetLeft(label, lx + 18.0 / _pixelsPerMeter);
            Canvas.SetTop(label, ly - 8.0 / _pixelsPerMeter);
        }
        foreach (var marker in _fireTruckMarkers)
        {
            if (marker.Tag is not (double x, double y)) continue;
            var size = 14.0 / _pixelsPerMeter;
            marker.Width = size;
            marker.Height = size;
            marker.StrokeThickness = 1.5 / _pixelsPerMeter;
            Canvas.SetLeft(marker, x - size / 2);
            Canvas.SetTop(marker, y - size / 2);
        }
        UpdateMarkerSize();
        RefreshAmdbStrokes();
    }

    private static void UpdateMarkerSize()
    {
        // Silhouettes are true-scale metres; Place() applies the
        // minimum on-screen size on every position update.
    }

    // Callsign tag beside an icon, nudged to the first candidate
    // spot that does not overlap a tag placed this frame.
    private static readonly List<(double X, double Y, double W, double H)>
        _labelRects = new();
    private static void PlaceIconLabel(object key, string text,
        double x, double y, double wingspanM)
    {
        if (_worldLayer == null || text.Length == 0) return;
        if (!_iconLabels.TryGetValue(key, out var label) ||
            label.Parent == null)
        {
            label = new TextBlock
            {
                Foreground = Brushes.White,
                Background = new SolidColorBrush(
                    Color.FromArgb(150, 10, 12, 16)),
                FontWeight = FontWeights.Bold,
                IsHitTestVisible = false
            };
            _iconLabels[key] = label;
            _worldLayer.Children.Add(label);
        }
        label.Text = text;
        // LOD (Test 145): at continental/world zoom callsign tags
        // are clutter over the route; silhouettes stay.
        label.Visibility = _pixelsPerMeter < 0.0015
            ? Visibility.Collapsed : Visibility.Visible;
        label.FontSize = MapFontSize(11.0);
        var w = text.Length * 7.0 / _pixelsPerMeter;
        var h = 14.0 / _pixelsPerMeter;
        var off = Math.Max(wingspanM / 2, 10.0 / _pixelsPerMeter);
        var candidates = new[]
        {
            (x - w / 2, y + off), (x + off, y - h / 2),
            (x - w / 2, y - off - h), (x - off - w, y - h / 2)
        };
        var (lx, ly) = candidates[^1];
        foreach (var c in candidates)
        {
            if (_labelRects.Any(r => c.Item1 < r.X + r.W &&
                    c.Item1 + w > r.X && c.Item2 < r.Y + r.H &&
                    c.Item2 + h > r.Y)) continue;
            (lx, ly) = c; break;
        }
        _labelRects.Add((lx, ly, w, h));
        Canvas.SetLeft(label, lx);
        Canvas.SetTop(label, ly);
    }

    private static void ApplyMapTransform()
    {
        if (_mapCanvas == null || _worldLayer == null) return;

        var width = _mapCanvas.ActualWidth;
        var height = _mapCanvas.ActualHeight;
        if (width < 10 || height < 10) return;

        var transform = new TransformGroup();
        transform.Children.Add(new ScaleTransform(_pixelsPerMeter, _pixelsPerMeter));
        transform.Children.Add(new TranslateTransform(
            width / 2 - _centerX * _pixelsPerMeter,
            height / 2 - _centerY * _pixelsPerMeter));
        _worldLayer.RenderTransform = transform;
        RefreshSatelliteTiles(width, height);
    }

    // Satellite tiles covering the visible world rectangle. Tile
    // zoom follows the map scale; tiles are placed in world metres
    // so pan/zoom/follow need no extra work.
    private static void RefreshSatelliteTiles(double width, double height)
    {
        if (_tileLayer == null) return;
        var metersPerPixel = 1.0 / _pixelsPerMeter;
        // Web-mercator ground resolution at the airport latitude.
        // Test 145: down to zoom 0, the whole world like Jon's
        // Esri screenshot; the old floor of 10 stopped at a region.
        var zoom = (int)Math.Clamp(Math.Round(Math.Log2(
            156543.03392 * Math.Cos(_originLat * Math.PI / 180.0) /
            metersPerPixel)), 0, 18);
        var n = Math.Pow(2, zoom);
        var tileMeters = 40075016.686 *
            Math.Cos(_originLat * Math.PI / 180.0) / n;
        var halfW = width / 2 / _pixelsPerMeter;
        var halfH = height / 2 / _pixelsPerMeter;
        // World metres -> lat/lon of the visible corners.
        double LatOf(double y) => _originLat - y / 111320.0;
        double LonOf(double x) => _originLon + x /
            (111320.0 * Math.Cos(_originLat * Math.PI / 180.0));
        int TileX(double lon) => (int)Math.Floor((lon + 180.0) / 360.0 * n);
        int TileY(double lat)
        {
            var rad = lat * Math.PI / 180.0;
            return (int)Math.Floor(
                (1 - Math.Log(Math.Tan(rad) + 1 / Math.Cos(rad)) /
                 Math.PI) / 2 * n);
        }
        if (zoom != _tileZoom)
        {
            // Zoom changed: tiles from the old level would otherwise
            // stack under/over the new ones forever (follow mode
            // crosses levels as the aircraft climbs away).
            _tileZoom = zoom;
            _tileLayer.Children.Clear();
            _loadedTiles.Clear();
        }
        // Clamp corners to the mercator world: at world zoom the
        // visible rectangle runs past +-180 / the poles, and tile
        // indices outside [0, n) would request tiles that do not
        // exist and blank the map.
        var x0 = Math.Clamp(TileX(Math.Clamp(
            LonOf(_centerX - halfW), -180, 179.999)), 0, (int)n - 1);
        var x1 = Math.Clamp(TileX(Math.Clamp(
            LonOf(_centerX + halfW), -180, 179.999)), 0, (int)n - 1);
        var y0 = Math.Clamp(TileY(Math.Clamp(
            LatOf(_centerY - halfH), -85.0511, 85.0511)), 0, (int)n - 1);
        var y1 = Math.Clamp(TileY(Math.Clamp(
            LatOf(_centerY + halfH), -85.0511, 85.0511)), 0, (int)n - 1);
        if ((x1 - x0 + 1) * (y1 - y0 + 1) > 256) return;
        for (var tx = x0; tx <= x1; tx++)
        for (var ty = y0; ty <= y1; ty++)
        {
            var key = $"{zoom}/{tx}/{ty}";
            if (!_loadedTiles.Add(key)) continue;
            var lonWest = tx / n * 360.0 - 180.0;
            var latNorth = Math.Atan(Math.Sinh(
                Math.PI * (1 - 2 * ty / n))) * 180.0 / Math.PI;
            var latSouth = Math.Atan(Math.Sinh(
                Math.PI * (1 - 2 * (ty + 1) / n))) * 180.0 / Math.PI;
            var (wx, wy) = ToWorldMeters(latNorth, lonWest);
            var image = new Image
            {
                Width = tileMeters,
                // Equirectangular height: tile corners land on
                // their real lat/lon in world metres. A square
                // mercator tile stretched over the whole world
                // would misplace continents vertically.
                Height = (latNorth - latSouth) * 111320.0,
                Stretch = Stretch.Fill,
                Source = new BitmapImage(new Uri(
                    "https://server.arcgisonline.com/ArcGIS/rest/" +
                    $"services/World_Imagery/MapServer/tile/{zoom}/{ty}/{tx}"))
            };
            Canvas.SetLeft(image, wx);
            Canvas.SetTop(image, wy);
            _tileLayer.Children.Add(image);
        }
    }


    // Jon's own aircraft: blue dot, always, fleet or no fleet.
    private static void DrawUserMarker()
    {
        if (_worldLayer == null || !_userPosition.HasValue) return;
        if (_userMarker == null || _userMarker.Parent == null)
        {
            // BuildMap clears the world layer on layout load; the
            // old marker object survived but was detached, so Jon's
            // blue dot never came back (Test 129 report).
            if (_userMarker?.Parent is Canvas oldParent)
                oldParent.Children.Remove(_userMarker);
            _userMarker = AircraftIcons.Build(
                AircraftSilhouette.Medium2, 35.8, 37.6,
                Brushes.DodgerBlue);
            _userMarker.ToolTip = "Tu avión";
            _worldLayer.Children.Add(_userMarker);
        }
        var (ux, uy) = ToWorldMeters(
            _userPosition.Value.Lat, _userPosition.Value.Lon);
        // Heading comes from the user feed (audit 137). Type
        // unknown: medium silhouette.
        AircraftIcons.Place(_userMarker, ux, uy, _userHeadingDeg,
            35.8, _pixelsPerMeter, 18.0);
        UpdateUserStand();
        _userMarker.ToolTip = $"Tu avión · {_userStandText}";
        if (_followUser)
        {
            _centerX += (ux - _centerX) * 0.35;
            _centerY += (uy - _centerY) * 0.35;
            ApplyMapTransform();
        }
    }

    // Where is Jon parked? Nearest Facility parking when (nearly)
    // stopped; speed from position delta (1 Hz user feed).
    private static void UpdateUserStand()
    {
        if (!_userPosition.HasValue) return;
        var (lat, lon) = _userPosition.Value;
        var now = DateTime.UtcNow;
        double speedKt = 0;
        if (_prevUserPos is { } prev)
        {
            var dt = (now - prev.At).TotalSeconds;
            if (dt > 0.2)
            {
                var m = Math.Sqrt(
                    Math.Pow((lat - prev.Lat) * 111320.0, 2) +
                    Math.Pow((lon - prev.Lon) * 111320.0 *
                        Math.Cos(lat * Math.PI / 180.0), 2));
                speedKt = m / dt * 1.944;
            }
        }
        _prevUserPos = (lat, lon, now);
        if (_parkings is not { Count: > 0 })
        {
            _userStandText = "tu avión: sin layout de aeropuerto";
            return;
        }
        var best = _parkings
            .Select(pk => (Pk: pk, M: Math.Sqrt(
                Math.Pow((pk.Latitude - lat) * 111320.0, 2) +
                Math.Pow((pk.Longitude - lon) * 111320.0 *
                    Math.Cos(lat * Math.PI / 180.0), 2))))
            .OrderBy(x => x.M).First();
        var limit = Math.Max(60.0, (best.Pk.Radius ?? 0) + 25.0);
        if (speedKt > 3.0)
            _userStandText = $"tu avión: en movimiento ({speedKt:F0} kt)";
        else if (best.M <= limit)
        {
            var name = $"{best.Pk.Name} {best.Pk.Number}{best.Pk.Suffix}"
                .Trim();
            _userStandText =
                $"tu avión: stand {(name.Length > 0 ? name : best.Pk.Type)}" +
                $" ({best.M:F0} m)";
        }
        else
            _userStandText =
                $"tu avión: parado, sin stand cercano " +
                $"(más cercano {best.M:F0} m)";
    }

    // Auto-detect: nearest airport to Jon wins (<25 km). Retried
    // whenever the airport list or Jon's position arrives, so the
    // order SimConnect answers in no longer matters.
    private static void TryAutoDetectAirport()
    {
        if (!_userPosition.HasValue ||
            _nearbyAirports is not { Count: > 0 } ||
            _simConnect == null)
            return;
        var (uLat, uLon) = _userPosition.Value;
        var best = _nearbyAirports
            .Select(a => (a.Ident, Km: Math.Sqrt(
                Math.Pow((a.Lat - uLat) * 111.32, 2) +
                Math.Pow((a.Lon - uLon) * 111.32 *
                    Math.Cos(uLat * Math.PI / 180.0), 2))))
            .OrderBy(a => a.Km).First();
        if (best.Km > 25.0 || best.Ident == _airportIdent)
            return;
        Log.Information(
            "✈ Auto-detect: {Ident} at {Km:F1} km, loading it",
            best.Ident, best.Km);
        _airportIdent = best.Ident;
        _taxiGraph = null;
        _runwayGraph = null;
        _simConnect.RequestAirportFacilityData(_airportIdent);
    }

    private static void UpdateAircraftMarker(double lat, double lon)
    {
        if (_aircraftMarker == null) return;
        var m = _aircraftManager;
        // Refresh the hover card at 2 Hz: assigning ToolTip every
        // 33 ms tick makes WPF restart the tooltip instead of
        // letting it open and stay readable.
        // Audit 137: fleet/traffic tooltips were still assigned
        // every 33 ms tick, restarting them before they could
        // open. One shared 2 Hz gate for every icon.
        var refreshTips =
            (DateTime.UtcNow - _lastToolTipUpdate).TotalMilliseconds >= 500;
        if (refreshTips) _lastToolTipUpdate = DateTime.UtcNow;
        if (m != null && refreshTips)
        {
            _aircraftMarker.ToolTip =
                $"{m.BridgeCallsign} · {m.Profile.Type.IcaoType}\n" +
                $"{m.RouteFrom} → {m.RouteTo}\n" +
                $"{m.GetSpeedKts():F0} kt · {m.GetAltitudeFt():F0} ft · " +
                $"hdg {m.GetHeading():F0}°";
        }

        // Every fleet aircraft on the map: selected green, ours red.
        if (_worldLayer != null)
        {
            _labelRects.Clear();
            foreach (var fm in _fleet.ToArray())
            {
                if (!_fleetMarkers.TryGetValue(fm, out var dot) ||
                    dot.Parent == null)
                {
                    dot = AircraftIcons.Build(
                        AircraftIcons.Classify(fm.Profile.Type.IcaoType,
                            fm.Profile.Type.Model,
                            fm.Profile.Type.WingspanMeters),
                        fm.Profile.Type.WingspanMeters,
                        fm.Profile.Type.LengthMeters, Brushes.Red);
                    _fleetMarkers[fm] = dot;
                    _worldLayer.Children.Add(dot);
                }
                dot.Fill = fm == m ? Brushes.LimeGreen : Brushes.Red;
                var pos = fm.GetPosition();
                var (fx, fy) = ToWorldMeters(pos.Lat, pos.Lon);
                AircraftIcons.Place(dot, fx, fy, fm.GetHeading(),
                    fm.Profile.Type.WingspanMeters, _pixelsPerMeter);
                PlaceIconLabel(fm, fm.Callsign, fx, fy,
                    fm.Profile.Type.WingspanMeters);
                if (refreshTips) dot.ToolTip =
                    $"{fm.Callsign} · {fm.Profile.Type.IcaoType}\n" +
                    $"{fm.RouteFrom} → {fm.RouteTo} · {fm.GetState()}\n" +
                    $"{fm.GetSpeedKts():F0} kt · {fm.GetAltitudeFt():F0} ft · " +
                    $"hdg {fm.GetHeading():F0}°";
            }
            // Drop markers of aircraft that left the fleet.
            foreach (var stale in _fleetMarkers.Keys
                         .Where(k => !_fleet.Contains(k)).ToList())
            {
                _worldLayer.Children.Remove(_fleetMarkers[stale]);
                _fleetMarkers.Remove(stale);
                if (_iconLabels.TryGetValue(stale, out var staleLabel))
                {
                    _worldLayer.Children.Remove(staleLabel);
                    _iconLabels.Remove(stale);
                }
            }
            // Other sim traffic: yellow dots.
            List<KeyValuePair<uint, (SimConnectClient.SimTrafficInfo Info, DateTime Seen)>> traffic;
            lock (_simTraffic)
                traffic = _simTraffic.ToList();
            // Audit 137: the 50 km AIRCRAFT snapshot includes our
            // own AI (and the user, id 0); without this filter a
            // yellow icon+label draws over the red/green/blue one.
            var ownIds = new HashSet<uint>(
                _fleet.Select(fm => fm.ObjectId)
                      .Where(o => o.HasValue).Select(o => o!.Value));
            foreach (var (id, t) in traffic)
            {
                if (id == 0 || ownIds.Contains(id))
                {
                    if (_trafficMarkers.TryGetValue(id, out var dup))
                    {
                        _worldLayer.Children.Remove(dup);
                        _trafficMarkers.Remove(id);
                    }
                    if (_iconLabels.TryGetValue(id, out var dupLabel))
                    {
                        _worldLayer.Children.Remove(dupLabel);
                        _iconLabels.Remove(id);
                    }
                    continue;
                }
                if ((DateTime.UtcNow - t.Seen).TotalSeconds > 10)
                {
                    // Audit 137: prune the dictionary too, not just
                    // the marker, or it grows forever and a reused
                    // id never logs/classifies as a new contact.
                    lock (_simTraffic) _simTraffic.Remove(id);
                    if (_trafficMarkers.TryGetValue(id, out var old))
                    {
                        _worldLayer.Children.Remove(old);
                        _trafficMarkers.Remove(id);
                    }
                    if (_iconLabels.TryGetValue(id, out var oldLabel))
                    {
                        _worldLayer.Children.Remove(oldLabel);
                        _iconLabels.Remove(id);
                    }
                    continue;
                }
                if (!_trafficMarkers.TryGetValue(id, out var dot) ||
                    dot.Parent == null)
                {
                    // External type from its title; size estimated
                    // per silhouette until WING SPAN is requested.
                    var kind = AircraftIcons.Classify(
                        "", t.Info.Title, 35.8);
                    var (spanM, lengthM) =
                        AircraftIcons.Dimensions(kind);
                    dot = AircraftIcons.Build(
                        kind, spanM, lengthM, Brushes.Yellow);
                    dot.Tag = spanM;
                    _trafficMarkers[id] = dot;
                    _worldLayer.Children.Add(dot);
                }
                var (tx, ty) = ToWorldMeters(t.Info.Latitude, t.Info.Longitude);
                var extSpan = dot.Tag is double tagSpan
                    ? tagSpan : 35.8;
                AircraftIcons.Place(dot, tx, ty, t.Info.HeadingDeg,
                    extSpan, _pixelsPerMeter, 14.0);
                PlaceIconLabel(id, t.Info.Callsign, tx, ty, extSpan);
                if (refreshTips) dot.ToolTip =
                    $"{(t.Info.Callsign.Length > 0 ? t.Info.Callsign : "Tráfico")} · " +
                    $"squawk {t.Info.Squawk:0000}\n" +
                    $"{t.Info.Title}\n" +
                    $"{t.Info.GroundSpeedKt:F0} kt GS · {t.Info.AltitudeFt:F0} ft · " +
                    $"hdg {t.Info.HeadingDeg:F0}° · VS {t.Info.VerticalSpeedFpm:F0} fpm" +
                    (t.Info.OnGround ? " · en tierra" : "");
            }
        }

        var (x, y) = ToWorldMeters(lat, lon);
        if (m != null)
            AircraftIcons.Place(_aircraftMarker, x, y, m.GetHeading(),
                m.Profile.Type.WingspanMeters, _pixelsPerMeter);

        if (_followAircraft && _phaseRunning)
        {
            // Smooth follow: ease the centre towards the aircraft.
            _centerX += (x - _centerX) * 0.15;
            _centerY += (y - _centerY) * 0.15;
            ApplyMapTransform();
        }
    }

    // --------------------------------------------------------------- helpers

    private static (double Lat, double Lon) OffsetMeters(
        double lat, double lon, double headingTrue, double meters)
    {
        var hdgRad = headingTrue * Math.PI / 180.0;
        var newLat = lat + meters / 111320.0 * Math.Cos(hdgRad);
        var newLon = lon + meters / (111320.0 * Math.Cos(lat * Math.PI / 180.0)) * Math.Sin(hdgRad);
        return (newLat, newLon);
    }

    private static double Bearing(double lat1, double lon1, double lat2, double lon2)
    {
        var dLon = (lon2 - lon1) * Math.PI / 180.0;
        var lat1Rad = lat1 * Math.PI / 180.0;
        var lat2Rad = lat2 * Math.PI / 180.0;
        var y = Math.Sin(dLon) * Math.Cos(lat2Rad);
        var x = Math.Cos(lat1Rad) * Math.Sin(lat2Rad) -
                Math.Sin(lat1Rad) * Math.Cos(lat2Rad) * Math.Cos(dLon);
        var bearing = Math.Atan2(y, x) * 180.0 / Math.PI;
        return (bearing + 360.0) % 360.0;
    }
}
