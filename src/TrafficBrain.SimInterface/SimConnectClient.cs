using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.FlightSimulator.SimConnect;

namespace TrafficBrain.SimInterface;

/// <summary>
/// SimConnect client running on a dedicated thread with a message pump.
///
/// H4 changes:
///  - Command queue: other threads (UI, timers) must not call SimConnect
///    directly. They Enqueue() an action and it runs here, on the pump
///    thread, in FIFO order. AircraftManager spawn/despawn/registration go
///    through this queue now.
///  - Visual-frame tick: user-aircraft simulation time is requested with
///    SIMCONNECT_PERIOD_VISUAL_FRAME and each callback raises
///    <see cref="VisualFrame"/> on the pump thread. Driving kinematics from
///    there synchronises position writes with the simulator's render loop
///    instead of an unrelated UI timer, which was part of the jitter.
///  - Connection retries no longer give up after 10 attempts, so starting
///    TrafficBrain before MSFS is ready is fine.
/// </summary>
public partial class SimConnectClient : IDisposable
{
    private readonly ILogger<SimConnectClient> _logger;
    private readonly string _appName;
    private SimConnect? _simConnect;
    private Thread? _simThread;
    private readonly AutoResetEvent _simConnectEvent = new(false);
    // Commands carry the connection generation they were queued
    // in: a spawn/despawn queued against a dead session (or while
    // MSFS was closed) must never run against the next connection.
    private readonly ConcurrentQueue<(int Generation,
        Action<SimConnect> Command, Action? OnDropped)>
        _commandQueue = new();
    private volatile int _connectionGeneration;
    private volatile bool _running;
    private volatile bool _connected;
    private int _connectionAttempts;
    private DateTime _openDeadline;
    private DateTime _lastTrafficRequest = DateTime.MinValue;

    private enum DataDefinition
    {
        UserPosition = 0,
        FrameTick = 1,
        ObjectInfo = 2,
        Traffic = 3,
        // Test 173: GSX Pro public L: variables, read-only.
        GsxState = 4,
        // Test 204: jetway helper position asked directly on
        // each helper ObjectId; the 50 km traffic snapshot
        // never reported them (log 204622: 40 claimed,
        // 0 with position).
        JetwayHelperPosition = 5,
        FacilityAirport = 100,
        FacilityWaypoint = 101
    }

    private enum DataRequest
    {
        UserPosition = 0,
        FrameTick = 1,
        ObjectInfo = 2,
        Traffic = 3,
        GsxState = 4,
        FacilityAirport = 100,
        AirportList = 101,
        // Test 145: second Facility channel for flight-plan
        // origin/destination lookups. Separate request id so its
        // records never interleave into the loaded airport layout.
        FlightPlanAirport = 901,
        FlightPlanWaypoint = 902
    }

    // Facility Data API records (built into MSFS, no external data
    // files): the sim itself hands over airport/runway data for any
    // ICAO, add-on scenery included. Field order in the struct must
    // match the definition order registered below.
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi, Pack = 1)]
    private struct FacilityAirportData
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string Name;
        public double Latitude;
        public double Longitude;
        public double AltitudeMeters;
        public int RunwayCount;
        public int TaxiPointCount;
        public int TaxiParkingCount;
        public int TaxiPathCount;
        public int TaxiNameCount;
        public int JetwayCount;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct FacilityRunwayData
    {
        public double CenterLatitude;
        public double CenterLongitude;
        public float Heading;
        public float LengthMeters;
        public float WidthMeters;
        public double AltitudeMeters;
        public float SlopeDeg;
        public float TrueSlopeDeg;
        public int PrimaryNumber;
        public int PrimaryDesignator;
        public int SecondaryNumber;
        public int SecondaryDesignator;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct FacilityTaxiPointData
    {
        public int Type;
        public int Orientation;
        public float BiasX;
        public float BiasZ;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct FacilityTaxiPathData
    {
        public int Type;
        public float Width;
        public int RunwayNumber;
        public int RunwayDesignator;
        public int Start;
        public int End;
        public uint NameIndex;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct FacilityTaxiParkingData
    {
        public int Type;
        public int Name;
        public int Suffix;
        public uint Number;
        public float Heading;
        public float Radius;
        public float BiasX;
        public float BiasZ;
        public int AirlineCount;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi, Pack = 1)]
    private struct FacilityAirlineData
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 8)]
        public string Name;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct FacilityJetwayData
    {
        public int ParkingGate;
        public int ParkingSuffix;
        public int ParkingSpot;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi, Pack = 1)]
    private struct FacilityTaxiNameData
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string Name;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi, Pack = 1)]
    private struct FacilityApproachData
    {
        public int Type;
        public int Suffix;
        public int RunwayNumber;
        public int RunwayDesignator;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 8)]
        public string FafIcao;
        public double FafAltitude;
        public int FinalLegs;
        public int MissedLegs;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi, Pack = 1)]
    private struct FacilityProcedureData
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 8)]
        public string Name;
        public int RunwayTransitions;
        public int EnrouteTransitions;
        public int ApproachLegs;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi, Pack = 1)]
    private struct FacilityLegData
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 8)]
        public string FixIcao;
        public double FixLatitude;
        public double FixLongitude;
        // Test 193: published restrictions (MSFS Facility docs).
        // APPROACH_ALT_DESC 0 none,1 AT,2 AT_OR_ABOVE,
        // 3 AT_OR_BELOW,4 IN_BETWEEN; ALTITUDE1/2 metres.
        // SPEED_LIMIT kias; APPROACH_SPEED_DESC 0/1/2/3.
        public int FlyOver;
        public int AltDesc;
        public float Altitude1Meters;
        public float Altitude2Meters;
        public float SpeedLimitKias;
        public int SpeedDesc;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi, Pack = 1)]
    private struct FacilityWaypointData
    {
        public double Latitude;
        public double Longitude;
        public double AltitudeMeters;
        public int Type;
        public float MagVar;
        public int RouteCount;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 8)]
        public string Icao;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 8)]
        public string Region;
        public int IsTerminal;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi, Pack = 1)]
    private struct FacilityRouteData
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string Name;
        public int Type;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 8)]
        public string NextIcao;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 8)]
        public string NextRegion;
        public int NextType;
        public double NextLatitude;
        public double NextLongitude;
        public float NextAltitudeMeters;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 8)]
        public string PrevIcao;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 8)]
        public string PrevRegion;
        public int PrevType;
        public double PrevLatitude;
        public double PrevLongitude;
        public float PrevAltitudeMeters;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi, Pack = 1)]
    private struct FacilityRunwayTransitionData
    {
        public int RunwayNumber;
        public int RunwayDesignator;
        public int ApproachLegs;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi, Pack = 1)]
    private struct FacilityEnrouteTransitionData
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 8)]
        public string Name;
        public int ApproachLegs;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi, Pack = 1)]
    private struct ObjectInfoData
    {
        public double PlaneAltitudeFt;
        public double GroundAltitudeFt;
        public double StaticCgToGroundFt;
        public double SimOnGround;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi, Pack = 1)]
    private struct UserPositionData
    {
        public double Latitude;       // degrees
        public double Longitude;      // degrees
        public double Altitude;       // meters
        public double Heading;        // degrees
        public double SimulationTime; // seconds since sim started
        public int SimulationRate;
        public double WindDirectionDeg;
        public double WindVelocityKt;
        public double TemperatureC;
        public double LocalTimeSeconds;
        public double QnhHpa;          // SEA LEVEL PRESSURE, millibars = hPa
        public double VisibilityMeters;
        public double PrecipState;     // mask: 2 none, 4 rain, 8 snow
        public double PrecipRate;      // millimeters of water
        public double ZuluTimeSeconds;
        public double ZuluDay; public double ZuluMonth; public double ZuluYear;
        public double LocalDay; public double LocalMonth; public double LocalYear;
        public double MagVarDeg;
    }

    // Test 173: order MUST match the GsxState definition below.
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct GsxStateData
    {
        public double PassengerTarget;
        public double BoardingCurrent;
        public double DeboardingCurrent;
        public double BoardingTotal;
        public double DeboardingTotal;
        public double DeboardingState;
        public double CateringState;
        public double RefuelingState;
        public double BoardingState;
        public double DepartureState;
        public double DeicingState;
        public double BoardingCargoActive;
        public double DeboardingCargoActive;
        public double BoardingCargoPercent;
        public double DeboardingCargoPercent;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi, Pack = 1)]
    private struct FrameTickData
    {
        public double SimulationTime; // seconds
    }

    public event EventHandler? Connected;
    public event EventHandler? Disconnected;
    public event EventHandler<UserPositionEventArgs>? UserPositionReceived;
    /// Test 173: GSX LVars of the USER aircraft, read-only.
    public event Action<GsxServiceSnapshot>? GsxStateReceived;
    public event Action<uint, double, double>? TrafficPositionReceived;

    /// Full surveillance picture of one sim aircraft (Test 134):
    /// the SSR/ADS-B equivalent TrafficBrain can actually use.
    /// Base for TCAS/STCA: position, altitude, speeds, heading,
    /// vertical speed, on-ground, squawk, callsign and model title.
    public sealed record SimTrafficInfo(
        uint ObjectId, double Latitude, double Longitude,
        double AltitudeFt, double GroundSpeedKt, double IndicatedKt,
        double HeadingDeg, double VerticalSpeedFpm, bool OnGround,
        int Squawk, string Callsign, string Title);
    public event Action<SimTrafficInfo>? TrafficReceived;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi, Pack = 1)]
    private struct TrafficData
    {
        public double Latitude;
        public double Longitude;
        public double AltitudeFt;
        public double GroundSpeedKt;
        public double IndicatedKt;
        public double HeadingDeg;
        public double VerticalSpeedFpm;
        public double SimOnGround;
        public int TransponderCode;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string AtcId;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string Title;
    }

    // Test 204: field order must match the JetwayHelperPosition
    // definition registered below (lat, lon only).
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct JetwayHelperPositionData
    {
        public double Latitude;
        public double Longitude;
    }
    public event EventHandler<AircraftSpawnedEventArgs>? AircraftSpawned;
    public event EventHandler<string>? ExceptionReceived;

    /// <summary>
    /// Raised on the SimConnect pump thread once per visual frame while
    /// connected. Handlers must be fast and must not block.
    /// </summary>
    // Carries the simulator clock (seconds) so kinematics integrate
    // on sim time, not jittery wall-clock dt.
    public event Action<double>? VisualFrame;
    public event EventHandler<ObjectInfoEventArgs>? ObjectInfoReceived;

    /// Complete ground layout of an airport as MSFS itself reports it
    /// (Facility Data): taxi points, paths, parkings and taxiway
    /// names. This is the routable graph the sim uses, add-on
    /// scenery included; no external database involved.
    public sealed record FacilityTaxiPoint(
        int Index, int Type, double Latitude, double Longitude);
    public sealed record FacilityTaxiPath(
        int Type, double WidthMeters, int Start, int End,
        int NameIndex, int RunwayNumber, int RunwayDesignator);
    public sealed record FacilityParking(
        int Index, int Type, int Name, int Suffix, int Number,
        double Heading, double RadiusMeters,
        double Latitude, double Longitude,
        string AirlineCodes = "",
        // Test 209 LAB: N_AIRLINES crudo de Facility (el
        // struct ya lo traia; se descartaba al construir el
        // record y AirlineCodes quedaba siempre vacio).
        int AirlineCount = 0);
    public sealed record FacilityRunway(
        string PrimaryName, string SecondaryName,
        double CenterLatitude, double CenterLongitude,
        double Heading, double LengthMeters, double WidthMeters,
        double AltitudeMeters = 0, double SlopeDeg = 0,
        double TrueSlopeDeg = 0);
    public sealed record FacilityProcedureLeg(
        string Fix, double Latitude, double Longitude,
        int AltDesc = 0, double Altitude1Ft = 0,
        double Altitude2Ft = 0, double SpeedLimitKias = 0,
        int SpeedDesc = 0, bool FlyOver = false);
    /// Branch: COMMON legs, RUNWAY transition (number+designator)
    /// or ENROUTE transition (TransitionName). Test 193: branches
    /// are kept apart; composing a SID/STAR picks one runway
    /// branch + common + one enroute branch instead of the old
    /// concatenation of every transition in sequence.
    public sealed record FacilityProcedure(
        bool IsDeparture, string Name, int RunwayNumber,
        List<FacilityProcedureLeg> Legs,
        string Branch = "COMMON", int RunwayDesignator = 0,
        string TransitionName = "");
    /// One airway segment touching a waypoint (Facility ROUTE).
    public sealed record FacilityAirwayRoute(
        string Airway, int Type,
        string NextFix, string NextRegion,
        double NextLatitude, double NextLongitude,
        double NextMinAltitudeFt,
        string PrevFix, string PrevRegion,
        double PrevLatitude, double PrevLongitude,
        double PrevMinAltitudeFt);
    public sealed record FacilityWaypointInfo(
        string Fix, string Region, double Latitude,
        double Longitude, List<FacilityAirwayRoute> Routes);
    public sealed record FacilityAirportLayout(
        string Name, double Latitude, double Longitude,
        double AltitudeMeters,
        List<FacilityRunway> Runways,
        List<FacilityTaxiPoint> Points, List<FacilityTaxiPath> Paths,
        List<FacilityParking> Parkings, List<string> TaxiNames,
        List<FacilityProcedure> Procedures,
        // Fase 2 jetway: Facility JETWAY records + N_JETWAYS
        // of the main channel (optional so existing
        // constructors keep compiling; flight-plan channel
        // leaves them empty/-1).
        List<FacilityJetwaySpot>? JetwaySpots = null,
        int JetwayCount = -1);
    public event Action<FacilityAirportLayout>? FacilityLayoutReceived;
    /// Test 145/193: full airport layout for one ICAO through the
    /// flight-plan channel (901), ground graph included, so an
    /// ICAO->ICAO flight can taxi out at origin and taxi to a
    /// stand at destination. Loaded airport layout untouched.
    public event Action<string, FacilityAirportLayout>?
        FlightPlanAirportReceived;
    /// Airports around the user (ident, lat, lon), for auto-detecting
    /// which airport Jon is at instead of a hard-coded test airport.
    public event Action<List<(string Ident, double Lat, double Lon)>>?
        AirportListReceived;
    private readonly List<(string, double, double)> _airportList = new();
    private int _airportListPackets;

    private string _facilityName = "";
    private double _facilityLat, _facilityLon, _facilityAltMeters;
    private readonly List<FacilityRunway> _facilityRunways = new();
    private readonly List<FacilityTaxiPoint> _facilityPoints = new();
    private readonly List<FacilityTaxiPath> _facilityPaths = new();
    private readonly List<FacilityParking> _facilityParkings = new();
    // Correccion D-09.1: stands con jetway segun Facility,
    // clave (ParkingGate, ParkingSuffix, ParkingSpot) =
    // (Parking.Name, Parking.Suffix, Parking.Number)
    // (join D-04). Solo canal principal; el canal 901
    // (otro aeropuerto) no contamina este conjunto.
    private readonly HashSet<(int Gate, int Suffix, int Spot)>
        _facilityJetwaySpots = new();
    private readonly List<string> _facilityNames = new();
    private readonly List<FacilityProcedure> _facilityProcedures = new();
    private FacilityProcedure? _currentProcedure;
    private FacilityProcedure? _currentProcedureBase;
    private int _currentBranchLegsLeft;
    private int _commonLegsLeft;
    // One layout request at a time: a second request with the same
    // request ID interleaves its records into the same lists, and
    // taxi points are indexed by arrival order while paths refer
    // to the sim's own indices, so interleaving corrupts the graph.
    private bool _facilityRequestInFlight;
    private bool _facilityLayoutReceived;
    private int _expectedRunways, _expectedPoints, _expectedPaths,
        _expectedParkings, _expectedNames;

    // Flight-plan channel (901) state: one lookup at a time, the
    // rest queue. Only airport/runways/procedures are kept.
    private readonly Queue<string> _fpAirportQueue = new();
    private string? _fpAirportInFlight;
    private DateTime _fpAirportAskedAt = DateTime.MinValue;
    private string _fpName = "";
    private double _fpLat, _fpLon, _fpAltMeters;
    private readonly List<FacilityRunway> _fpRunways = new();
    private readonly List<FacilityTaxiPoint> _fpPoints = new();
    private readonly List<FacilityTaxiPath> _fpPaths = new();
    private readonly List<FacilityParking> _fpParkings = new();
    private readonly List<string> _fpNames = new();
    private readonly List<FacilityProcedure> _fpProcedures = new();
    private FacilityProcedure? _fpCurrentProcedure;
    private FacilityProcedure? _fpCurrentProcedureBase;
    private int _fpBranchLegsLeft;
    private int _fpCommonLegsLeft;
    // Waypoint/airway channel (902): one lookup at a time.
    private readonly Queue<(string Fix, string Region,
        TaskCompletionSource<FacilityWaypointInfo?> Done)>
        _waypointQueue = new();
    private (string Fix, string Region,
        TaskCompletionSource<FacilityWaypointInfo?> Done)?
        _waypointInFlight;
    private DateTime _waypointAskedAt = DateTime.MinValue;
    private FacilityWaypointInfo? _waypointCollecting;

    /// <summary>Ask the sim for an object's resting height data (1 Hz).</summary>
    public void RequestObjectInfo(uint objectId, int requestOffset = 0)
    {
        // One request id per aircraft: sharing id 2 meant each new
        // spawn replaced the previous aircraft's 1 Hz feed.
        Enqueue(sc => sc.RequestDataOnSimObject(
            (DataRequest)(200 + requestOffset),
            DataDefinition.ObjectInfo, objectId, SIMCONNECT_PERIOD.SECOND,
            SIMCONNECT_DATA_REQUEST_FLAG.DEFAULT, 0, 0, 0));
    }

    public bool IsConnected => _connected;

    private readonly Dictionary<int, uint> _fireTruckObjectIds = new();

    // Fire trucks actually drive: state integrated on the pump
    // thread in UpdateFireTrucks (VisualFrame), position written
    // every frame like the aircraft, frozen so the sim AI does
    // not fight us. Test 108 only spawned them 400 m behind the
    // threshold and never used the target.
    private sealed class FireTruckState
    {
        public uint ObjectId;
        public double Lat, Lon, HeadingDeg;
        public double TargetLat, TargetLon;
        public double SpeedMps;
        public bool Arrived;
        public bool Failed;
        public bool Fire;
        public double AimLat, AimLon;
    }
    private readonly List<FireTruckState> _fireTrucks = new();
    private enum TruckEvent
    {
        FreezeLatLon = 1920, FreezeAlt = 1921, FreezeAtt = 1922
    }
    private enum TruckGroup { Highest = 1 }
    private double _lastTruckSimTime = -1;
    private bool _truckDefsRegistered;

    // Test 173 (ChatGPT diff, real bug): the old shared
    // TruckPositionData had SIX doubles (an Altitude nobody
    // wrote) but definitions 1910 (fire truck) and 1960 (tug)
    // define FIVE fields, so every write was shifted one field:
    // pitch got 0-altitude, heading got pitch(0) and the water /
    // wheel-speed field got the heading in degrees. Split into
    // exact 5-field structs per definition.
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct FireTruckPositionData
    {
        public double Latitude;
        public double Longitude;
        public double Pitch;
        public double Heading;
        // Own water VFX command (package still pending, honest):
        // L:TRAFFICBRAIN_AGUA=1 while a truck is in position on a
        // fire, aimed at the engines; no visual jet until Jon
        // creates the VFX in DevMode and pastes its FX_GUID.
        public double WaterCommand;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct TugPositionData
    {
        public double Latitude;
        public double Longitude;
        public double Pitch;
        public double Heading;
        public double VelocityBodyZ; // metres/second
    }

    /// Current truck positions for minimap markers / siren.
    public (double Lat, double Lon)[] FireTruckPositions =>
        _fireTrucks.Select(t => (t.Lat, t.Lon)).ToArray();

    /// Dispatch the two native MSFS fire trucks to a position.
    /// Level 1: plain. Level 2: lights. Level 3: lights + water
    /// attempt (effect event; native trucks may ignore it).
    /// Re-dispatch removes the previous pair first, so pressing
    /// EMERG again never stacks duplicate trucks. Runs on the
    /// SimConnect pump thread via Enqueue, never the UI thread.
    public void SetWaterSalute(bool on)
    {
        // Potato mod listens to L:POTATO_WS_CMD (1=start, 0=cancel)
        // set from its EFB app or a hardware binding; TrafficBrain
        // logs the request until LVar write is wired.
        _logger.LogInformation(
            "💦 Water salute {State}: set L:POTATO_WS_CMD={Value} " +
            "in EFB > Water Salute", on ? "start" : "cancel", on ? 1 : 0);
    }

    /// Test 150 emergency ring: trucks surround the aircraft
    /// upwind-biased (ARFF: approach upwind/uphill, protect the
    /// fuselage and escape path, foam on spill/engines), instead
    /// of parking beside a threshold. fire=true aims water/foam
    /// at both engines once in position.
    public void DispatchFireTrucks(
        double lat, double lon, double altFt, double heading, int level,
        double targetLat = 0, double targetLon = 0,
        double aircraftHeadingDeg = -1, double windFromDeg = -1,
        double ringRadiusM = 55, bool fire = false)
    {
        Enqueue(sc =>
        {
            foreach (var oldId in _fireTruckObjectIds.Values)
                sc.AIRemoveObject(oldId, (DataRequest)1905);
            _fireTruckObjectIds.Clear();
            _fireTrucks.Clear();
            _lastTruckSimTime = -1;
            if (!_truckDefsRegistered)
            {
                _truckDefsRegistered = true;
                sc.AddToDataDefinition((DataDefinition)1910,
                    "PLANE LATITUDE", "degrees",
                    SIMCONNECT_DATATYPE.FLOAT64, 0.0f,
                    SimConnect.SIMCONNECT_UNUSED);
                sc.AddToDataDefinition((DataDefinition)1910,
                    "PLANE LONGITUDE", "degrees",
                    SIMCONNECT_DATATYPE.FLOAT64, 0.0f,
                    SimConnect.SIMCONNECT_UNUSED);
                sc.AddToDataDefinition((DataDefinition)1910,
                    "PLANE PITCH DEGREES", "degrees",
                    SIMCONNECT_DATATYPE.FLOAT64, 0.0f,
                    SimConnect.SIMCONNECT_UNUSED);
                sc.AddToDataDefinition((DataDefinition)1910,
                    "PLANE HEADING DEGREES TRUE", "degrees",
                    SIMCONNECT_DATATYPE.FLOAT64, 0.0f,
                    SimConnect.SIMCONNECT_UNUSED);
                sc.AddToDataDefinition((DataDefinition)1910,
                    "L:TRAFFICBRAIN_AGUA", "bool",
                    SIMCONNECT_DATATYPE.FLOAT64, 0.0f,
                    SimConnect.SIMCONNECT_UNUSED);
                sc.RegisterDataDefineStruct<FireTruckPositionData>(
                    (DataDefinition)1910);
                sc.MapClientEventToSimEvent(TruckEvent.FreezeLatLon,
                    "FREEZE_LATITUDE_LONGITUDE_SET");
                sc.MapClientEventToSimEvent(TruckEvent.FreezeAlt,
                    "FREEZE_ALTITUDE_SET");
                sc.MapClientEventToSimEvent(TruckEvent.FreezeAtt,
                    "FREEZE_ATTITUDE_SET");
            }
            var titles = new[] { "ASO_Firetruck02",
                "Truck Fire Airport Medium", "ASO_Firetruck02",
                "Truck Fire Airport Medium" };
            var count = fire || level >= 3 ? 4 : 2;
            var acHdg = aircraftHeadingDeg >= 0
                ? aircraftHeadingDeg : heading;
            // Ring slots relative to aircraft nose, rotated so
            // the pair covering the fuselage sits upwind.
            var upwind = windFromDeg >= 0 ? windFromDeg : acHdg;
            for (var i = 0; i < count; i++)
            {
                var slotDeg = upwind + i * (360.0 / count) + 45;
                var slotRad = slotDeg * Math.PI / 180.0;
                var cLat = targetLat == 0 ? lat : targetLat;
                var cLon = targetLon == 0 ? lon : targetLon;
                var tLat = cLat + ringRadiusM *
                    Math.Cos(slotRad) / 111320.0;
                var tLon = cLon + ringRadiusM *
                    Math.Sin(slotRad) / (111320.0 *
                    Math.Cos(cLat * Math.PI / 180.0));
                // Spawn upwind outside the ring, drive in.
                var spawnRad = upwind * Math.PI / 180.0;
                var sLat = cLat + (ringRadiusM + 350) *
                    Math.Cos(spawnRad) / 111320.0 +
                    i * 18 * Math.Cos(spawnRad + Math.PI / 2) /
                    111320.0;
                var sLon = cLon + (ringRadiusM + 350) *
                    Math.Sin(spawnRad) / (111320.0 *
                    Math.Cos(cLat * Math.PI / 180.0)) +
                    i * 18 * Math.Sin(spawnRad + Math.PI / 2) /
                    (111320.0 * Math.Cos(cLat * Math.PI / 180.0));
                var pos = new SIMCONNECT_DATA_INITPOSITION
                {
                    Latitude = sLat, Longitude = sLon,
                    Altitude = altFt, Pitch = 0, Bank = 0,
                    Heading = (upwind + 180) % 360,
                    OnGround = 1, Airspeed = 0
                };
                // Aim at the nearer engine (wing root offset).
                var side = i % 2 == 0 ? -1 : 1;
                var aimRad = (acHdg + side * 90) *
                    Math.PI / 180.0;
                var truck = new FireTruckState
                {
                    Lat = sLat, Lon = sLon,
                    HeadingDeg = pos.Heading,
                    TargetLat = tLat, TargetLon = tLon,
                    Fire = fire,
                    AimLat = cLat + 14 * Math.Cos(aimRad) /
                        111320.0,
                    AimLon = cLon + 14 * Math.Sin(aimRad) /
                        (111320.0 *
                        Math.Cos(cLat * Math.PI / 180.0))
                };
                _fireTrucks.Add(truck);
                sc.AICreateSimulatedObject(
                    titles[i], pos, (DataDefinition)(1900 + i));
                var slot = i;
                var truckTitle = titles[i];
                TrackPendingCreate(sc, (uint)(1900 + slot),
                    $"fire truck slot {slot} '{truckTitle}'",
                    () =>
                    {
                        // No candidate list for trucks: mark
                        // this exact truck dead and log it; the
                        // next EMERG re-dispatches. Identity
                        // check: a late failure must not kill a
                        // re-dispatched ring's truck. Never
                        // charged to a vehicle/aircraft (P0-2).
                        if (_fireTrucks.Contains(truck))
                            truck.Failed = true;
                        _logger.LogWarning(
                            "🚒 Fire truck title '{Title}' not in " +
                            "this sim (slot {Slot}); ring continues " +
                            "without it", truckTitle, slot);
                    },
                    timeoutSeconds: 15);
                _logger.LogInformation(
                    "🚒 Ring slot {Slot}: {Title} level {Level} " +
                    "fire={Fire}", i, titles[i], level, fire);
            }
            if (level >= 2)
                _logger.LogInformation("🚒 Lights requested (beacon/strobe)");
            if (level >= 3)
                _logger.LogInformation(
                    "🚒 Water/foam on engines when in position " +
                    "(L:TRAFFICBRAIN_AGUA; own VFX package pending, " +
                    "no visual jet yet)");
        });
    }

    /// Stand down our own trucks: remove them from the sim and
    /// forget them, so STAND DOWN works without the optional mod.
    public void StandDownFireTrucks()
    {
        Enqueue(sc =>
        {
            foreach (var oldId in _fireTruckObjectIds.Values)
                sc.AIRemoveObject(oldId, (DataRequest)1905);
            _fireTruckObjectIds.Clear();
            _fireTrucks.Clear();
            _lastTruckSimTime = -1;
            _logger.LogInformation("🛑 Fire trucks stood down");
        });
    }


    // ---- Generic ground vehicles (Test 149 turnaround) ----
    // Same takeover pattern as trucks/tug: AIReleaseControl +
    // freeze, position written per frame by GroundHandlingManager.
    // VELOCITY BODY Z is written ONLY for these ground vehicles
    // (wheel-spin animation); aircraft velocity writes stay off
    // (Test 7 magnet). Animation simvars are the documented
    // ground-service vars; a model without the animation simply
    // ignores them. Candidate titles retry on CREATE_OBJECT_FAILED.
    private sealed class GroundVehicleState
    {
        public required string Key;
        public uint ObjectId;
        public string[] Titles = Array.Empty<string>();
        public int TitleIndex;
        // Desired pose, updated every frame even while the
        // create is still in flight, so a retry/late creation
        // lands where the vehicle logically is, not where it
        // was first requested.
        public double Lat, Lon, AltFt, HeadingDeg, SpeedMps;
        public DateTime AskedAtUtc;
        public volatile bool Failed;
        // Removed before the sim answered: the pending create
        // is a tombstone. Its late object is removed on
        // arrival and its late failure is consumed, never
        // retried and never orphaned frozen in the sim.
        public volatile bool Cancelled;
        public bool DesiredLights;
        public bool LightsSent;
        public bool AwaitingCreate;
        // Test 161: FSDT/GSX animation LVars of the title
        // actually created (from its model.xml).
        public string[] AnimVars = Array.Empty<string>();
        public double[] LastLVar = Array.Empty<double>();
        // Test 163: GSX frame channels + companions
        // (fuel trailer, attach_object driver).
        public GroundAnimChannel[] Channels =
            Array.Empty<GroundAnimChannel>();
        public double[] LastFrame = Array.Empty<double>();
        // Test 165: per-channel animation clock. GSX segments
        // advance at their cfg fps (belt unload 645->4213
        // @30 = 119 s); scrubbing them with Anim01 over 6 s
        // played the man at ~20x real speed.
        public double[] ChannelFrame = Array.Empty<double>();
        public string[] ChannelSegment = Array.Empty<string>();
        public double[] ChannelTarget = Array.Empty<double>();
        public bool[] ChannelEntry = Array.Empty<bool>();
        public bool[] ChannelStowed = Array.Empty<bool>();
        public bool[] ChannelDeployed = Array.Empty<bool>();
        public DateTime LastChannelUtc = DateTime.MinValue;
        public List<CompanionState> Companions = new();
    }
    // One piece of a GSX assembly. Trailer = towed behind
    // the root through a hitch (drawbar kinematics, never
    // heading copy); Lead = tractor towing the root wagon;
    // otherwise glued at attach_xyz (driver/operator).
    private sealed class CompanionState
    {
        public required string Key;
        public bool Trailer;
        public bool Lead;
        public double[]? Xyz;
        public double Lat, Lon, Heading;
        // Hitch geometry from sim.cfg couatl.towoffset*:
        // root hitch behind its origin, drawbar length to
        // the trailer origin.
        public double HitchBackM = 3.0;
        public double DrawbarM = 4.5;
    }
    private readonly ConcurrentDictionary<string, GroundVehicleState>
        _groundVehicles = new();
    // Request id -> the exact state instance that asked.
    // Keying by string let a reused key (bubble cull/respawn)
    // or a wrapped request id adopt another vehicle's object.
    private readonly Dictionary<uint, GroundVehicleState>
        _gvRequestStates = new();
    // Every create still unanswered, tombstones included, in
    // ask order: CREATE_OBJECT_FAILED carries no request id,
    // so the oldest unanswered create owns the failure.
    private readonly List<GroundVehicleState> _gvPending = new();
    private DateTime _lastGvTimeoutCheckUtc = DateTime.MinValue;
    private uint _nextGvRequest = 2100;
    private bool _gvDefsRegistered;
    private enum GvEvent
    {
        ToggleJetway = 2180, ToggleExit = 2181,
        BeaconOn = 2182, BeaconOff = 2183,
        StrobesOn = 2184, StrobesOff = 2185
    }

    // Test 195: marshaller definition 2191 deleted.
    // MARSHALLER AIRCRAFT HEADING ERROR does not exist in
    // MSFS and DISTANCE is not settable: the sim dropped the
    // unknown datum, definition became 8 bytes, and every
    // 16-byte write failed INVALID_DATA_SIZE Index=5 every
    // frame during marshaller guidance (hundreds/10 s).
    // Marshaller animation is driven locally via GSX
    // channel segments (stop/left/right/slow/straight).

    // Test 155 ROOT CAUSE (Jon's log: 70,909 INVALID_DATA_SIZE
    // from the first vehicle): position and the four ground-
    // service animation simvars shared ONE definition. At
    // least one animation var is not a valid FLOAT64 datum on
    // these objects, so SimConnect rejected the WHOLE write
    // every frame: vehicles spawned and then never moved.
    // Position now travels alone (known-good vars, same as
    // fire trucks); each animation var has its own definition
    // so a bad one can only lose its own animation.
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    // Test 161: driving vehicles do NOT write PLANE
    // ALTITUDE. It was the aircraft's ground altitude, not
    // the vehicle's terrain, and pinning a frozen vehicle
    // to it fought the model's own ground contact/animation
    // (sunk/floating, ramps frozen). Frozen lat/lon + the
    // spawn altitude keep it on the apron. People climbing
    // stairs keep the altitude definition (2192).
    private struct GroundVehicleData
    {
        public double Latitude;
        public double Longitude;
        public double Pitch;
        public double Heading;
        public double VelocityBodyZ;      // metres/second (Test 173)
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct GroundVehicleAltData
    {
        public double Latitude;
        public double Longitude;
        public double Altitude;           // feet (stairs climb)
        public double Pitch;
        public double Heading;
        public double VelocityBodyZ;      // metres/second (Test 173)
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct GroundAnimData { public double Value; }

    public bool GroundVehicleFailed(string key) =>
        _groundVehicles.TryGetValue(key, out var v) && v.Failed;
    public bool GroundVehicleReady(string key) =>
        _groundVehicles.TryGetValue(key, out var v) &&
        v.ObjectId != 0;

    // A GSX service is an assembly, not just its root title:
    // trailers, attached operators and the native belt-loader
    // companion must all exist before the parent may dock/work.
    public bool GroundVehicleAssemblyReady(string key)
    {
        if (!_groundVehicles.TryGetValue(key, out var root) ||
            root.ObjectId == 0) return false;
        return root.Companions.All(c =>
            _groundVehicles.TryGetValue(c.Key, out var child) &&
            child.ObjectId != 0);
    }

    public bool GroundVehicleAssemblyFailed(string key)
    {
        if (!_groundVehicles.TryGetValue(key, out var root))
            return false;
        return root.Failed || root.Companions.Any(c =>
            _groundVehicles.TryGetValue(c.Key, out var child) &&
            child.Failed);
    }

    /// Movement gate (165 lupa): every GSX channel is back
    /// at its stowed/drive pose. No object / failed / no
    /// channels counts as stowed (invisible service); a
    /// create still in flight does not.
    public bool GroundVehicleChannelsStowed(string key)
    {
        if (!_groundVehicles.TryGetValue(key, out var v))
            return false;
        if (v.Failed || v.ObjectId == 0) return false;
        bool OwnStowed(GroundVehicleState state) =>
            state.Channels.Length == 0 ||
            state.ChannelStowed.Length == state.Channels.Length &&
            state.Channels.Select((channel, i) =>
                _channelRejected.Contains(
                    ChannelKey(state, channel.SimVar)) ||
                state.ChannelStowed[i]).All(x => x);
        return OwnStowed(v) && v.Companions.All(c =>
            _groundVehicles.TryGetValue(c.Key, out var child) &&
            child.ObjectId != 0 && !child.Failed &&
            OwnStowed(child));
    }

    /// Deploy gate: every channel reached its deployed/work
    /// pose (belt man at/past mantoposition end, unload/load
    /// running; lift/open segments at their end frame).
    public bool GroundVehicleChannelsDeployed(string key)
    {
        if (!_groundVehicles.TryGetValue(key, out var v))
            return false;
        if (v.Failed || v.ObjectId == 0) return false;
        bool OwnDeployed(GroundVehicleState state) =>
            state.Channels.Length == 0 ||
            state.ChannelDeployed.Length == state.Channels.Length &&
            state.Channels.Select((channel, i) =>
                _channelRejected.Contains(
                    ChannelKey(state, channel.SimVar)) ||
                state.ChannelDeployed[i]).All(x => x);
        return OwnDeployed(v) && v.Companions.All(c =>
            _groundVehicles.TryGetValue(c.Key, out var child) &&
            child.ObjectId != 0 && !child.Failed &&
            OwnDeployed(child));
    }

    // Test 162 service-test diagnostics: exact title created,
    // object id, animation LVars and wheel-speed write, so
    // Jon's log shows what actually appeared (or failed).
    public string GroundVehicleDiagnostic(string key)
    {
        if (!_groundVehicles.TryGetValue(key, out var root))
            return "sin estado (no pedido o retirado)";

        string Describe(GroundVehicleState state, int depth)
        {
            var title = state.Titles.Length == 0
                ? "(sin candidatos)"
                : state.Titles[Math.Min(state.TitleIndex,
                    state.Titles.Length - 1)];
            var channels = string.Join(",", state.Channels
                .Select((channel, i) =>
                    channel.Name + ":" + channel.SimVar + "=" +
                    (i < state.ChannelFrame.Length
                        ? state.ChannelFrame[i].ToString("F0") : "?") +
                    "/" + (i < state.ChannelSegment.Length
                        ? state.ChannelSegment[i] : "init") +
                    (_channelRejected.Contains(
                        ChannelKey(state, channel.SimVar))
                        ? "(fallback-estatico)" : "")));
            var children = depth >= 3 ? "…" : string.Join(";",
                state.Companions.Select(c =>
                    _groundVehicles.TryGetValue(c.Key, out var child)
                        ? Describe(child, depth + 1)
                        : $"key={c.Key} estado=missing"));
            return $"key={state.Key} titulo='{title}' candidato=" +
                $"{Math.Min(state.TitleIndex + 1, state.Titles.Length)}/" +
                $"{state.Titles.Length} objectId={state.ObjectId} " +
                $"ready={state.ObjectId != 0} failed={state.Failed} " +
                $"vel={state.SpeedMps:F1}m/s " +
                $"hdg={state.HeadingDeg:F0} canales=[{channels}] " +
                $"companions=[{children}]";
        }
        return Describe(root, 0);
    }

    public void SpawnGroundVehicle(string key, string[] titles,
        double lat, double lon, double altFt, double heading)
    {
        // Test 173: drop blank/duplicate candidates so a repeated
        // title never burns a create retry. Empty stays empty:
        // registration below still runs and Create marks it
        // Failed, so callers see the failure instead of hanging.
        titles = (titles ?? Array.Empty<string>())
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        // Register synchronously, create asynchronously: from
        // this instant Ready/Failed/Remove see this exact
        // vehicle. Before, the entry only appeared when the
        // queued command drained, so GroundHandling drove,
        // docked and even removed vehicles the sim had never
        // heard of, then the object popped in at the stale
        // spawn point (or was orphaned by an early remove).
        if (_groundVehicles.TryGetValue(key, out var old) &&
            !old.Failed && !old.Cancelled)
            return; // already created/creating: keep it (154)
        var v = new GroundVehicleState
        {
            Key = key, Titles = titles, Lat = lat, Lon = lon,
            AltFt = altFt, HeadingDeg = heading,
            AskedAtUtc = DateTime.UtcNow
        };
        _groundVehicles[key] = v;
        Enqueue(sc =>
        {
            if (v.Cancelled ||
                !_groundVehicles.TryGetValue(key, out var cur) ||
                cur != v)
                return; // superseded/removed before draining
            RegisterGroundVehicleDefinitions(sc);
            CreateGroundVehicleLocked(sc, v);
        });
    }

    private void RegisterGroundVehicleDefinitions(SimConnect sc)
    {
        if (_gvDefsRegistered) return;
        _gvDefsRegistered = true;
        void Add(string name, string unit) =>
            sc.AddToDataDefinition((DataDefinition)2190, name, unit,
                SIMCONNECT_DATATYPE.FLOAT64, 0.0f,
                SimConnect.SIMCONNECT_UNUSED);
        Add("PLANE LATITUDE", "degrees");
        Add("PLANE LONGITUDE", "degrees");
        Add("PLANE PITCH DEGREES", "degrees");
        Add("PLANE HEADING DEGREES TRUE", "degrees");
        Add("VELOCITY BODY Z", "meters per second"); // Test 173: native unit m/s
        sc.RegisterDataDefineStruct<GroundVehicleData>(
            (DataDefinition)2190);
        // People only (2192): altitude written so they climb
        // the boarding stairs step by step (Test 158).
        void AddAlt(string name, string unit) =>
            sc.AddToDataDefinition((DataDefinition)2192, name,
                unit, SIMCONNECT_DATATYPE.FLOAT64, 0.0f,
                SimConnect.SIMCONNECT_UNUSED);
        AddAlt("PLANE LATITUDE", "degrees");
        AddAlt("PLANE LONGITUDE", "degrees");
        AddAlt("PLANE ALTITUDE", "feet");
        AddAlt("PLANE PITCH DEGREES", "degrees");
        AddAlt("PLANE HEADING DEGREES TRUE", "degrees");
        AddAlt("VELOCITY BODY Z", "meters per second"); // Test 173
        sc.RegisterDataDefineStruct<GroundVehicleAltData>(
            (DataDefinition)2192);
        // Test 164: wheel-steering writes (2210/2211)
        // removed: thousands of DATA_ERROR in Jon's log
        // (GEAR CENTER STEER ANGLE is not writable). GSX
        // ASOBO_Wheel_Turn stays un-driven until its input
        // var is verified in the sim.
        sc.MapClientEventToSimEvent(GvEvent.BeaconOn,
            "BEACON_LIGHTS_ON");
        sc.MapClientEventToSimEvent(GvEvent.BeaconOff,
            "BEACON_LIGHTS_OFF");
        sc.MapClientEventToSimEvent(GvEvent.StrobesOn,
            "STROBES_ON");
        sc.MapClientEventToSimEvent(GvEvent.StrobesOff,
            "STROBES_OFF");
        sc.MapClientEventToSimEvent(GvEvent.ToggleJetway,
            "TOGGLE_JETWAY");
        sc.MapClientEventToSimEvent(GvEvent.ToggleExit,
            "TOGGLE_AIRCRAFT_EXIT");
        sc.MapClientEventToSimEvent(TruckEvent.FreezeLatLon,
            "FREEZE_LATITUDE_LONGITUDE_SET");
        sc.MapClientEventToSimEvent(TruckEvent.FreezeAlt,
            "FREEZE_ALTITUDE_SET");
        sc.MapClientEventToSimEvent(TruckEvent.FreezeAtt,
            "FREEZE_ATTITUDE_SET");
    }

    // Test 164: GSX frame channels are A-vars, not LVars.
    // Test 163 wrote L:VELOCITY BODY Y etc., so nothing
    // animated. Units verified in GSX behavior XML on
    // Jon's PC: VELOCITY BODY Y is m/s (Marshaller_beh.xml),
    // WAGON FRONT/BACK LINK ORIENTATION are number
    // (lavatory tank / baggage wagon XML); frame numbers
    // are plain numbers for the rest.
    private readonly Dictionary<string, int> _avarDefs =
        new(StringComparer.OrdinalIgnoreCase);
    private int _nextAVarDef = 2300;
    // Test 167 write probe (Gemini/ChatGPT/Claude agree):
    // SDK Settable column is empty for WAGON/TOUCHDOWN/
    // HEADLIGHT vars, yet people DO move via VELOCITY BODY
    // Y since 164, so writability is per-var and only the
    // sim decides. Track each channel write's packet id;
    // an exception naming it marks the var rejected for
    // the session and stops writing it (capability gate),
    // instead of thousands of DATA_ERROR. No exception =
    // accepted OR silently ignored: visual still rules.
    private readonly Dictionary<uint,
        (string Title, string SimVar, string Details)> _probeWrites =
        new();
    private readonly Queue<uint> _probeOrder = new();
    // Position packets are a separate definition from animation.
    // Keep their send ids too: the old generic exception logger
    // could not tell whether the frame-rate DATA_ERROR came from
    // a pose field or a GSX animation A-var.
    private readonly Dictionary<uint, string> _poseWrites = new();
    private readonly Queue<uint> _poseOrder = new();
    private readonly HashSet<string> _reportedPoseErrors =
        new(StringComparer.OrdinalIgnoreCase);
    // A SimVar can be writable on one SimObject title and rejected
    // on another. Quarantine/probe per exact title + A-var, never
    // globally by variable name.
    private readonly HashSet<string> _channelRejected =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _channelProbed =
        new(StringComparer.OrdinalIgnoreCase);
    // Test 171: channels whose cfg has no recognised deploy
    // segment (cleaning crew walk/idle/action/pivot/turn180)
    // count as deployed once Anim01 reaches 1; log once each.
    private readonly HashSet<string> _channelFallbackLogged =
        new(StringComparer.OrdinalIgnoreCase);

    private static string ChannelKey(GroundVehicleState state,
        string simVar)
    {
        var title = state.Titles.Length > state.TitleIndex &&
            state.TitleIndex >= 0
                ? state.Titles[state.TitleIndex] : "(unknown-title)";
        return title + "|" + simVar;
    }

    private int AVarDef(SimConnect sc, string name)
    {
        if (_avarDefs.TryGetValue(name, out var id)) return id;
        id = _nextAVarDef++;
        _avarDefs[name] = id;
        // Test 173: body-velocity channels are m/s (Y vertical,
        // Z longitudinal); frame numbers are plain numbers.
        var unit = name.Equals("VELOCITY BODY Y",
                StringComparison.OrdinalIgnoreCase) ||
            name.Equals("VELOCITY BODY Z",
                StringComparison.OrdinalIgnoreCase)
            ? "meters per second" : "number";
        sc.AddToDataDefinition((DataDefinition)id, name, unit,
            SIMCONNECT_DATATYPE.FLOAT64, 0f,
            SimConnect.SIMCONNECT_UNUSED);
        sc.RegisterDataDefineStruct<GroundAnimData>(
            (DataDefinition)id);
        return id;
    }

    private void CreateGroundVehicleLocked(SimConnect sc,
        GroundVehicleState v)
    {
        if (v.Cancelled) return;
        while (v.TitleIndex < v.Titles.Length &&
               string.IsNullOrWhiteSpace(v.Titles[v.TitleIndex]))
            v.TitleIndex++;
        if (v.TitleIndex >= v.Titles.Length)
        {
            v.Failed = true;
            v.AwaitingCreate = false;
            _logger.LogError(
                "🧰 No ground vehicle title for {Key} " +
                "(GSX/native absent); turnaround stays blocked, " +
                "no invisible service completion",
                v.Key);
            return;
        }
        // Never reuse a request id still awaiting an answer:
        // the late answer would be adopted by the wrong state.
        var request = _nextGvRequest;
        for (var i = 0; i < 80 &&
             _gvRequestStates.ContainsKey(request); i++)
            request = request >= 2179 ? 2100 : request + 1;
        _nextGvRequest = request >= 2179 ? 2100 : request + 1;
        _gvRequestStates[request] = v;
        if (!_gvPending.Contains(v)) _gvPending.Add(v);
        v.AskedAtUtc = DateTime.UtcNow;
        v.AwaitingCreate = true;
        sc.AICreateSimulatedObject(v.Titles[v.TitleIndex],
            new SIMCONNECT_DATA_INITPOSITION
            {
                Latitude = v.Lat, Longitude = v.Lon,
                Altitude = v.AltFt, Pitch = 0, Bank = 0,
                Heading = v.HeadingDeg, OnGround = 1, Airspeed = 0
            }, (DataDefinition)request);
        var askedTitle = v.TitleIndex;
        TrackPendingCreate(sc, request,
            $"ground vehicle {v.Key} '{v.Titles[askedTitle]}'",
            () => FailGroundVehicleCreate(sender: sc, v, askedTitle),
            timeoutSeconds: 0); // own 12 s/title timeout above
        _logger.LogInformation("🧰 Vehicle {Title} requested {Key}",
            v.Titles[v.TitleIndex], v.Key);
    }

    /// A create the sim never answers (dropped queue command,
    /// title hanging) must not wedge the vehicle at its staging
    /// point forever, nor leave GroundHandling waiting on a
    /// Ready that never comes: after 12 s per title, move to
    /// the next candidate; a state that never even got asked
    /// (queue drop) is asked now. Runs on the pump thread.
    private void CheckGroundVehicleTimeouts(SimConnect sc)
    {
        var now = DateTime.UtcNow;
        if ((now - _lastGvTimeoutCheckUtc).TotalSeconds < 1)
            return;
        _lastGvTimeoutCheckUtc = now;
        foreach (var v in _groundVehicles.Values.ToList())
        {
            if (v.ObjectId != 0 || v.Failed || v.Cancelled)
                continue;
            if ((now - v.AskedAtUtc).TotalSeconds < 12)
                continue;
            if (v.AwaitingCreate)
            {
                // The unanswered request stays mapped: if its
                // object still arrives it is adopted (or, once
                // a retry exists, removed as the duplicate).
                v.AwaitingCreate = false;
                _gvPending.Remove(v);
                v.TitleIndex++;
                _logger.LogWarning(
                    "🧰 Vehicle create timeout {Key} title " +
                    "{Index}; trying next candidate",
                    v.Key, v.TitleIndex);
            }
            RegisterGroundVehicleDefinitions(sc);
            CreateGroundVehicleLocked(sc, v);
        }
    }

    // Desired segment + target frame for one GSX channel.
    // Sequence matters and frames NEVER snap (165 lupa):
    // belt man drive -> mantoposition (324->645) ->
    // unload <-> load, and back out through 645 ->
    // mantoposition reverse -> drive pose. AdvanceChannel
    // walks the frame through every intermediate pose at
    // the segment fps, including entering a loop segment.
    // (A loop still wraps To->From at its own boundary;
    // that is the segment as authored, not a phase jump
    // we introduce.)
    private static double StowTarget(GroundAnimSegment seg) =>
        seg.Name is "unload" or "load"
            ? Math.Min(seg.From, seg.To) : seg.From;

    // Segment names PickSegment knows how to deploy. A channel
    // with non-loop segments outside this list (cleaning crew
    // pivot/turn180, unknown cobus/deice/lavatory/water/fuel
    // poses) used to sit in its idle loop with
    // ChannelDeployed=false forever: service time never
    // counted and the phase never finished (Test 171 audit).
    private static readonly string[] DeploySegmentNames =
    {
        "mantoposition", "unload", "load", "lift", "extend",
        "up", "open", "openclose", "raiselower", "close",
        "closearms", "right", "adjust", "towbarclose"
    };

    private static bool HasRecognisedDeploySegment(
        GroundAnimChannel ch) =>
        ch.Segments.Any(x => !x.Loop &&
            DeploySegmentNames.Contains(x.Name,
                StringComparer.OrdinalIgnoreCase));

    private static (GroundAnimSegment? Seg, double Target)
        PickSegment(GroundAnimChannel ch, double speed,
            double deploy, double frame, string current)
    {
        GroundAnimSegment? Loop(params string[] k) =>
            ch.Segments.FirstOrDefault(x => x.Loop &&
                k.Any(w => x.Name.Contains(w,
                    StringComparison.OrdinalIgnoreCase)));
        GroundAnimSegment? Named(string n) =>
            ch.Segments.FirstOrDefault(x => x.Name == n);

        // Stowed sequence, shared by withdraw (deploy 0)
        // and any movement request: work segment back to
        // its exit frame (belt: 645), mantoposition back
        // to drive pose, deploy segment back to From, and
        // only then the idle/drive loop.
        (GroundAnimSegment?, double) Stow()
        {
            if (Named(current) is { Loop: false } cur &&
                Math.Abs(frame - StowTarget(cur)) > 1)
                return (cur, StowTarget(cur));
            if (Named("mantoposition") is { } mp &&
                frame > mp.From + 1)
                return (mp, mp.From);
            foreach (var n in new[] { "unload", "load",
                         "lift", "extend", "up", "open",
                         "openclose", "raiselower", "close",
                         "closearms", "right", "adjust",
                         "towbarclose" })
                if (Named(n) is { Loop: false } d &&
                    Math.Abs(frame - StowTarget(d)) > 1 &&
                    frame > Math.Min(d.From, d.To) + 1)
                    return (d, StowTarget(d));
            // Motion loops are for movement only. At a stand,
            // play an authored idle loop; if none exists, hold the
            // cfg initial pose instead of animating wheels/legs in place.
            var loop = speed > 0.1
                ? Loop("walk", "drive", "ahead") ?? Loop("idle")
                : Loop("idle");
            return (loop, loop?.To ?? ch.Initial);
        }

        if (deploy <= 0.01) return Stow();
        if (speed > 0.1 &&
            Loop("walk", "drive", "ahead") is { } mv)
        {
            var lo = Math.Min(mv.From, mv.To);
            var hi = Math.Max(mv.From, mv.To);
            // Still in a work pose: stow first, drive after.
            // The manager gate holds the vehicle still
            // meanwhile; this is the second line of defence.
            if (frame < lo - 1 || frame > hi + 1)
                return Stow();
            return (mv, mv.To);
        }
        if (Named("mantoposition") is { } mp2 &&
            current is not ("unload" or "load") &&
            frame < mp2.To - 1)
            return (mp2, mp2.To);
        if (Named("unload") is { } un &&
            Named("load") is { } lo2)
        {
            // Work cycle at cfg fps, ping-ponging
            // unload/load for as long as docked. Entry
            // alignment in AdvanceChannel walks to the
            // next segment's From when it differs, so the
            // 645 exit / cycle change never jumps.
            if (current == "load" &&
                Math.Abs(frame - lo2.To) <= 1)
                return (un, un.To);
            if (current == "unload" &&
                Math.Abs(frame - un.To) <= 1)
                return (lo2, lo2.To);
            if (current == "load") return (lo2, lo2.To);
            return (un, un.To);
        }
        foreach (var n in new[] { "lift", "extend", "up",
            "open", "openclose", "raiselower", "close",
            "closearms", "unload", "load", "right",
            "adjust", "towbarclose" })
            if (Named(n) is { Loop: false } d)
                return (d, d.To);
        // Test 171: no recognised deploy segment (cleaning
        // crew and friends) still parks in its idle loop here;
        // the deployed gate is satisfied by the Anim01>=1
        // fallback in UpdateGroundVehicle, with a log line.
        // Playing an authored action loop is deliberately not
        // done yet: entering/leaving it would scrub frames
        // across unrelated segment ranges on withdraw.
        var idle = Loop("idle");
        return (idle, idle?.To ?? ch.Initial);
    }

    private static double AdvanceChannel(
        GroundVehicleState v, int i, GroundAnimChannel ch,
        GroundAnimSegment? seg, double target, double dt)
    {
        if (i >= v.ChannelFrame.Length)
            return seg == null ? ch.Initial : seg.From;
        var frame = v.ChannelFrame[i];
        if (seg == null)
        {
            v.ChannelSegment[i] = "";
            v.ChannelFrame[i] = ch.Initial;
            v.ChannelTarget[i] = ch.Initial;
            v.ChannelEntry[i] = false;
            v.ChannelStowed[i] = true;
            v.ChannelDeployed[i] =
                !ch.Segments.Any(x => !x.Loop);
            return ch.Initial;
        }
        var changed = v.ChannelSegment[i] != seg.Name;
        v.ChannelSegment[i] = seg.Name;
        v.ChannelTarget[i] = target;
        var fps = seg.Fps > 0 ? seg.Fps : 24;
        var lo = Math.Min(seg.From, seg.To);
        var hi = Math.Max(seg.From, seg.To);
        if (changed)
            // Entering a segment from outside its range, or
            // at its end frame when the target is that same
            // end (unload->load sharing a range), first walk
            // to From: mantoposition is entered through its
            // start pose, never snapped to 324/645.
            v.ChannelEntry[i] =
                Math.Abs(frame - seg.From) > 1 &&
                (frame < lo - 1 || frame > hi + 1 ||
                 (!seg.Loop &&
                  Math.Abs(target - seg.To) < 0.01 &&
                  Math.Abs(frame - seg.To) <= 1));
        if (v.ChannelEntry[i])
        {
            var step = fps * dt;
            frame = frame < seg.From
                ? Math.Min(seg.From, frame + step)
                : Math.Max(seg.From, frame - step);
            if (Math.Abs(frame - seg.From) <= 0.01)
                v.ChannelEntry[i] = false;
        }
        else if (seg.Loop)
        {
            var span = seg.To - seg.From;
            if (Math.Abs(span) < 0.01) frame = seg.From;
            else if (frame < lo || frame > hi)
            {
                // Walk into the loop range, no reset snap.
                var bound = frame < lo ? lo : hi;
                var step = fps * dt;
                frame = frame < bound
                    ? Math.Min(bound, frame + step)
                    : Math.Max(bound, frame - step);
            }
            else
            {
                frame += Math.Sign(span) * fps * dt;
                if (frame > hi) frame = lo + (frame - hi);
                if (frame < lo) frame = hi - (lo - frame);
            }
        }
        else
        {
            var step = fps * dt;
            frame = frame < target
                ? Math.Min(target, frame + step)
                : Math.Max(target, frame - step);
        }
        v.ChannelFrame[i] = frame;
        var work = seg.Name is "unload" or "load";
        v.ChannelStowed[i] = !v.ChannelEntry[i] &&
            (seg.Loop
                ? frame >= lo - 1 && frame <= hi + 1 &&
                    seg.Name.Contains("idle",
                        StringComparison.OrdinalIgnoreCase) ||
                    frame >= lo - 1 && frame <= hi + 1 &&
                    (seg.Name.Contains("drive",
                        StringComparison.OrdinalIgnoreCase) ||
                     seg.Name.Contains("walk",
                        StringComparison.OrdinalIgnoreCase) ||
                     seg.Name.Contains("ahead",
                        StringComparison.OrdinalIgnoreCase))
                : Math.Abs(frame - StowTarget(seg)) <= 1 &&
                    Math.Abs(target - StowTarget(seg)) <= 1);
        v.ChannelDeployed[i] = work
            ? frame >= Math.Min(seg.From, seg.To) - 1
            : !v.ChannelEntry[i] && (seg.Loop
                    ? !ch.Segments.Any(x => !x.Loop)
                    : Math.Abs(frame - seg.To) <= 1 &&
                        Math.Abs(target - seg.To) <= 1);
        return frame;
    }

    private static (double Lat, double Lon) OffsetM(
        double lat, double lon, double headingDeg,
        double fwdM, double rightM)
    {
        var h = headingDeg * Math.PI / 180;
        var north = fwdM * Math.Cos(h) - rightM * Math.Sin(h);
        var east = fwdM * Math.Sin(h) + rightM * Math.Cos(h);
        return (lat + north / 111320.0,
            lon + east / (111320.0 *
                Math.Cos(lat * Math.PI / 180)));
    }

    private static double DistM(double la1, double lo1,
        double la2, double lo2) => Math.Sqrt(
        Math.Pow((la2 - la1) * 111320, 2) +
        Math.Pow((lo2 - lo1) * 111320 *
            Math.Cos(la1 * Math.PI / 180), 2));

    /// Per-frame write from the pump thread (VisualFrame).
    public void UpdateGroundVehicle(string key, double lat,
        double lon, double heading, double speedMps,
        double cateringOpen01, double baggageRamp01,
        double boardingRamp01, double fuelHose01,
        double? marshallerDistanceM = null,
        double? marshallerHeadingErrorDeg = null,
        double? altitudeFt = null, double deploy = 0,
        bool stow = false, int? luggageCount = null)
    {
        if (!_groundVehicles.TryGetValue(key, out var v) ||
            v.Cancelled)
            return;
        // Desired pose is recorded even before the object
        // exists; creation/retry and the first write on
        // assignment use it, so the vehicle never pops in at
        // a stale point and teleports to its logical pose.
        v.Lat = lat; v.Lon = lon; v.HeadingDeg = heading;
        v.SpeedMps = speedMps;
        if (altitudeFt.HasValue) v.AltFt = altitudeFt.Value;
        if (_simConnect == null || v.ObjectId == 0) return;
        if (altitudeFt.HasValue)
            _simConnect.SetDataOnSimObject(
                (DataDefinition)2192, v.ObjectId,
                SIMCONNECT_DATA_SET_FLAG.DEFAULT,
                new GroundVehicleAltData
                {
                    Latitude = lat, Longitude = lon,
                    Altitude = v.AltFt, Pitch = 0,
                    Heading = heading,
                    VelocityBodyZ = speedMps // m/s (Test 173)
                });
        else
            _simConnect.SetDataOnSimObject(
                (DataDefinition)2190, v.ObjectId,
                SIMCONNECT_DATA_SET_FLAG.DEFAULT,
                new GroundVehicleData
                {
                    Latitude = lat, Longitude = lon, Pitch = 0,
                    Heading = heading,
                    VelocityBodyZ = speedMps // m/s (Test 173)
                });
        var poseSendId = LastSentPacketId(_simConnect);
        if (poseSendId.HasValue)
        {
            _poseWrites[poseSendId.Value] = altitudeFt.HasValue
                ? $"def=2192 object={v.ObjectId} key={v.Key} " +
                  "fields=LAT,LON,ALT,PITCH,HEADING,VELOCITY_BODY_Z"
                : $"def=2190 object={v.ObjectId} key={v.Key} " +
                  "fields=LAT,LON,PITCH,HEADING,VELOCITY_BODY_Z";
            _poseOrder.Enqueue(poseSendId.Value);
            while (_poseOrder.Count > 4000)
                _poseWrites.Remove(_poseOrder.Dequeue());
        }
        // Test 168: do not write legacy generic SimVars such as
        // CATERINGTRUCK OPEN / FUELTRUCK HOSE DEPLOYED. They are
        // not the A-vars/frames declared by each GSX sim.cfg and
        // produced repetitive DATA_ERRORs on unrelated models.
        // All animation writes below are isolated per cfg channel.
        // Explicit stow overrides every deploy scalar so the player
        // reverses through the authored segments before driving out.
        var deploy01 = stow ? 0 : Math.Max(deploy,
            Math.Max(Math.Max(cateringOpen01, baggageRamp01),
            Math.Max(boardingRamp01, fuelHose01)));
        var nowUtc = DateTime.UtcNow;
        var channelDt = v.LastChannelUtc == DateTime.MinValue
            ? 0
            : Math.Clamp((nowUtc - v.LastChannelUtc)
                .TotalSeconds, 0, 0.25);
        v.LastChannelUtc = nowUtc;
        for (var i = 0; i < v.Channels.Length; i++)
        {
            var ch = v.Channels[i];
            double frame;
            if (marshallerDistanceM.HasValue &&
                ch.Segments.Any(x => x.Name == "stop"))
            {
                var segName = marshallerDistanceM.Value <= 0.4
                    ? "stop"
                    : marshallerHeadingErrorDeg is > 4
                        ? "left"
                        : marshallerHeadingErrorDeg is < -4
                            ? "right"
                            : marshallerDistanceM.Value < 10
                                ? "slow" : "straight";
                var seg = ch.Segments.FirstOrDefault(x =>
                    x.Name == segName) ?? ch.Segments[0];
                frame = AdvanceChannel(v, i, ch, seg,
                    seg.To, channelDt);
            }
            else
            {
                var curFrame = i < v.ChannelFrame.Length
                    ? v.ChannelFrame[i] : ch.Initial;
                var curSeg = i < v.ChannelSegment.Length
                    ? v.ChannelSegment[i] : "";
                var (seg, target) = PickSegment(ch,
                    v.SpeedMps, deploy01, curFrame, curSeg);
                frame = AdvanceChannel(v, i, ch, seg, target,
                    channelDt);
                // Test 171 deploy fallback: docked (speed ~0),
                // Anim01 fully deployed, but this channel has
                // non-loop segments PickSegment does not know
                // (cleaning crew pivot/turn180; same mechanism
                // would wedge cobus/deicing/lavatory/water/fuel
                // variants with unknown pose names). Count the
                // channel deployed so service time can run; the
                // vehicle still has to finish its duration and
                // physically drive away before Done. Channels
                // with a recognised deploy segment (belt
                // loader mantoposition/unload, catering lift...)
                // are untouched. Stow already worked: these
                // channels sit in idle/action loops, which count
                // as stowed on withdraw.
                if (deploy01 >= 0.99 && v.SpeedMps <= 0.1 &&
                    i < v.ChannelDeployed.Length &&
                    !v.ChannelDeployed[i] &&
                    ch.Segments.Any(x => !x.Loop) &&
                    !HasRecognisedDeploySegment(ch))
                {
                    v.ChannelDeployed[i] = true;
                    var fbKey = ChannelKey(v, ch.SimVar);
                    if (_channelFallbackLogged.Add(fbKey))
                        _logger.LogWarning(
                            "🧰 Canal sin segmento de despliegue " +
                            "reconocible {Var} title={Title} " +
                            "segmentos=[{Segments}]: cuenta " +
                            "desplegado con Anim>=1 (fallback 171)",
                            ch.SimVar,
                            v.Titles.Length > v.TitleIndex &&
                            v.TitleIndex >= 0
                                ? v.Titles[v.TitleIndex]
                                : "(unknown-title)",
                            string.Join(",", ch.Segments
                                .Select(x => x.Name)));
                }
                // Baggage wagon luggage visibility (synthetic
                // channel, Test 165): always full in service.
                if (ch.Name == "luggage")
                    frame = Math.Clamp(luggageCount ?? 11, 0, 11);
            }
            if (i < v.LastFrame.Length &&
                Math.Abs(frame - v.LastFrame[i]) < 0.25)
                continue;
            var channelKey = ChannelKey(v, ch.SimVar);
            if (_channelRejected.Contains(channelKey))
                continue;
            if (i < v.LastFrame.Length) v.LastFrame[i] = frame;
            _simConnect.SetDataOnSimObject(
                (DataDefinition)AVarDef(_simConnect, ch.SimVar),
                v.ObjectId, SIMCONNECT_DATA_SET_FLAG.DEFAULT,
                new GroundAnimData { Value = frame });
            var title = v.Titles.Length > v.TitleIndex &&
                v.TitleIndex >= 0
                    ? v.Titles[v.TitleIndex] : "(unknown-title)";
            var sendId = LastSentPacketId(_simConnect);
            if (sendId.HasValue)
            {
                _probeWrites[sendId.Value] =
                    (title, ch.SimVar,
                     $"{ch.SimVar}={frame:F0} obj={v.ObjectId} {v.Key}");
                _probeOrder.Enqueue(sendId.Value);
                while (_probeOrder.Count > 4000)
                    _probeWrites.Remove(_probeOrder.Dequeue());
            }
            if (_channelProbed.Add(channelKey))
                _logger.LogInformation(
                    "🧪 probe canal {Var} title={Title}: primera " +
                    "escritura frame {Frame:F0} en {Key}; si el sim " +
                    "la rechaza saldrá 🧪 RECHAZADO, si no, " +
                    "aceptada o ignorada en silencio (manda lo visual)",
                    ch.SimVar, title, frame, v.Key);
        }
        // Companions: articulated assemblies. A trailer
        // follows its hitch point with drawbar kinematics:
        // its origin stays DrawbarM from the hitch and its
        // heading is the drawbar direction, so in a curve
        // it cuts in like a real trailer instead of copying
        // the tractor heading (ChatGPT/Apron point, verified
        // geometry: couatl.towoffsetfront/back in sim.cfg).
        foreach (var c in v.Companions)
        {
            double cLat, cLon, cHdg;
            if (c.Trailer)
            {
                var hitch = OffsetM(lat, lon, heading,
                    -c.HitchBackM, 0);
                if (c.Lat == 0)
                {
                    var back = OffsetM(hitch.Lat, hitch.Lon,
                        heading, -c.DrawbarM, 0);
                    cLat = back.Lat; cLon = back.Lon;
                    cHdg = heading;
                }
                else
                {
                    // Project previous origin onto the
                    // drawbar circle around the new hitch.
                    var dx = (c.Lon - hitch.Lon) * 111320.0 *
                        Math.Cos(hitch.Lat * Math.PI / 180);
                    var dy = (c.Lat - hitch.Lat) * 111320.0;
                    var d = Math.Max(0.01,
                        Math.Sqrt(dx * dx + dy * dy));
                    var ux = dx / d; var uy = dy / d;
                    cLat = hitch.Lat +
                        uy * c.DrawbarM / 111320.0;
                    cLon = hitch.Lon + ux * c.DrawbarM /
                        (111320.0 * Math.Cos(
                            hitch.Lat * Math.PI / 180));
                    cHdg = (Math.Atan2(ux, uy) * 180 /
                        Math.PI + 360) % 360;
                }
            }
            else if (c.Lead)
            {
                // Tractor ahead of the wagon: hitch in front
                // of the wagon, tractor origin one drawbar
                // beyond it, heading lagging the wagon by
                // the articulation the curve demands.
                var hitch = OffsetM(lat, lon, heading,
                    c.HitchBackM, 0);
                var ahead = OffsetM(hitch.Lat, hitch.Lon,
                    c.Heading == 0 ? heading : c.Heading,
                    c.DrawbarM, 0);
                cLat = ahead.Lat; cLon = ahead.Lon;
                var err = ((heading - c.Heading + 540) %
                    360) - 180;
                cHdg = c.Lat == 0 ? heading
                    : (c.Heading + Math.Clamp(err,
                        -25 * Math.Abs(v.SpeedMps) * 0.016,
                        25 * Math.Abs(v.SpeedMps) * 0.016) +
                       360) % 360;
                if (Math.Abs(v.SpeedMps) < 0.05)
                    cHdg = c.Lat == 0 ? heading : c.Heading;
            }
            else
            {
                var xyz = c.Xyz ?? new double[] { 0, 0, 0 };
                var o = OffsetM(lat, lon, heading,
                    xyz.Length > 2 ? -xyz[2] : 0,
                    xyz.Length > 0 ? xyz[0] : 0);
                cLat = o.Lat; cLon = o.Lon; cHdg = heading;
            }
            c.Lat = cLat; c.Lon = cLon; c.Heading = cHdg;
            UpdateGroundVehicle(c.Key, cLat, cLon, cHdg,
                v.SpeedMps, deploy01, deploy01, deploy01,
                deploy01, deploy: deploy01, stow: stow,
                luggageCount: luggageCount);
        }
    }

    /// Beacon/strobe for guidance vehicles (follow-me amber
    /// rotatives, marshaller wands at night/low visibility).
    /// Stored until the object exists; sent on transitions only.
    public void SetGroundVehicleLights(string key, bool on)
    {
        Enqueue(sc =>
        {
            RegisterGroundVehicleDefinitions(sc);
            if (!_groundVehicles.TryGetValue(key, out var v))
                return;
            v.DesiredLights = on;
            ApplyGroundVehicleLightsLocked(sc, v);
        });
    }

    private void ApplyGroundVehicleLightsLocked(SimConnect sc,
        GroundVehicleState v)
    {
        if (v.ObjectId == 0 || v.LightsSent == v.DesiredLights)
            return;
        v.LightsSent = v.DesiredLights;
        foreach (var ev in v.DesiredLights
                     ? new[] { GvEvent.BeaconOn, GvEvent.StrobesOn }
                     : new[] { GvEvent.BeaconOff, GvEvent.StrobesOff })
            sc.TransmitClientEvent(v.ObjectId, ev, 1,
                TruckGroup.Highest,
                SIMCONNECT_EVENT_FLAG.GROUPID_IS_PRIORITY);
    }

    public void RemoveGroundVehicle(string key)
    {
        // Cancel synchronously: a respawn of the same key in
        // the same frame gets a fresh state, and this state's
        // late create answer is recognised as a tombstone and
        // removed on arrival instead of orphaned in the sim.
        if (!_groundVehicles.TryRemove(key, out var v)) return;
        v.Cancelled = true;
        foreach (var c in v.Companions.ToList())
            RemoveGroundVehicle(c.Key);
        var objectId = v.ObjectId;
        v.ObjectId = 0;
        if (objectId != 0)
            Enqueue(sc => sc.AIRemoveObject(objectId,
                (DataRequest)2195));
    }

    /// Jetway / aircraft exit toggles on an AI aircraft object.
    public void ToggleJetway(uint aircraftObjectId) =>
        Enqueue(sc =>
        {
            // Test 183: log the exact target. MSFS only docks
            // TOGGLE_JETWAY for the user / ATC-parked aircraft;
            // our fleet is AICreateNonATCAircraft, so this event
            // is expected to be ignored by the sim (DevSupport
            // 17529). The log proves we sent it to the right id.
            _logger.LogInformation(
                "🧰 TOGGLE_JETWAY -> ObjectId {ObjectId} " +
                "(NonATC: MSFS puede ignorarlo)",
                aircraftObjectId);
            RegisterGroundVehicleDefinitions(sc);
            sc.TransmitClientEvent(aircraftObjectId,
                GvEvent.ToggleJetway, 1, TruckGroup.Highest,
                SIMCONNECT_EVENT_FLAG.GROUPID_IS_PRIORITY);
            // Test 209 LAB: SendID del paquete, para cruzar
            // con una excepcion posterior (dwSendID) y probar
            // que el toggle salio hacia ese ObjectId.
            var sendId = LastSentPacketId(sc);
            _logger.LogInformation(
                "🧪 LAB TOGGLE_JETWAY enviado ObjectId=" +
                "{ObjectId} SendID={SendID}",
                aircraftObjectId,
                sendId?.ToString() ?? "? (wrapper sin " +
                "GetLastSentPacketID)");
            if (sendId.HasValue)
                RegisterLabSendId(sendId.Value,
                    $"TOGGLE_JETWAY ObjectId={aircraftObjectId}",
                    aircraftObjectId);
        });

    public void ToggleAircraftExit(uint aircraftObjectId,
        uint exitIndex = 0) =>
        Enqueue(sc =>
        {
            RegisterGroundVehicleDefinitions(sc);
            sc.TransmitClientEvent(aircraftObjectId,
                GvEvent.ToggleExit, exitIndex, TruckGroup.Highest,
                SIMCONNECT_EVENT_FLAG.GROUPID_IS_PRIORITY);
        });

    // ---- Pushback tug (147/148; Test 149 GSX/native catalog) ----
    // Titles come from GroundVehicleCatalog: GSX vehicles scanned
    // from Community (airline match first), native MSFS titles as
    // fallback. No external GLB/package needed. If none exists the
    // pushback still moves with an invisible tug (logged).
    //
    // The tug is a vehicle with its own physics, not a marker
    // glued to the nose: it spawns at a staging point beside the
    // nose gear, drives in with Ackermann steering (wheelbase
    // 6.83 m measured on the model, steer clamp/rate, accel and
    // braking limits), aligns ahead of the gear and reverses the
    // cradle onto it at walking pace. Only then does the aircraft
    // move (AircraftManager waits for TugCoupled). Coupled, the
    // receiver point is rigidly at the nose gear: position from
    // the gear, heading tracking the aircraft with a rate limit,
    // speed/steer derived from the gear's motion. Release is an
    // unhitch (drive forward until the gear leaves the cradle),
    // a turn away and a drive-off before despawn; the aircraft
    // waits for TugClear before taxiing.
    //
    // Geometry of Jon's model (measured from the GLB): 9.21 m
    // long, receiver/cradle centre ~0.84 m ahead of the origin
    // towards -Z, forks opening at +0.55 m behind the origin,
    // cab/front at -8.04 m, rear at +1.17 m, front axle -6.83 m,
    // rear axle at the origin. So the origin sits in the cradle
    // where the nose gear goes, the body extends ahead of the
    // gear under the nose, and tug heading = aircraft heading
    // when coupled (Test 147 had it backwards at +180).
    private string[] TugTitlesFor(string? airline,
        bool cargo = false, double aircraftWeightLb = 0) =>
        GroundVehicleCatalog.Shared.Candidates(
            GroundVehicleRole.PushbackTug, airline, cargo,
            new GroundVehicleContext(cargo,
                aircraftWeightLb > 0
                    ? aircraftWeightLb : null));

    private enum TugPhase
    {
        Approach,   // arc drive to the align point ahead
        Reapproach, // retry: drive back to align/staging
        Coupling,   // reversing the cradle onto the gear
        Coupled,    // rigid at the nose gear
        Unhitching, // driving forward out of the cradle
        Withdrawing,// turning away and driving off
        Done
    }

    private sealed class TugState
    {
        public uint ObjectId;
        public int TitleIndex;
        public string[] Titles = Array.Empty<string>();
        public DateTime AskedAtUtc;
        public volatile bool Failed;
        public double AltFt;
        public double NoseGearOffsetM = 13.5;
        public string AircraftType = "";
        public Func<(double Lat, double Lon, double Heading,
            bool Active)> Follow = () => (0, 0, 0, false);
        // Vehicle state (receiver/cradle point is the origin).
        public TugPhase Phase = TugPhase.Approach;
        public double Lat, Lon, HeadingDeg;
        public double SpeedMps;      // signed: + forward
        public double WheelbaseM = 6.83;
        public double ReceiverOffsetM = -2.8;
        public double SteerDeg;
        public DateTime PhaseSinceUtc = DateTime.UtcNow;
        public volatile bool Coupled;
        public volatile bool Clear;
        public bool LightsOn;
        public double LastGearLat, LastGearLon;
        public bool HasLastGear;
        public double WithdrawLat, WithdrawLon;
        public bool HasWithdrawTarget;
        public int ApproachSeg;
        public bool TimeoutLogged;
        public int CouplingAttempts;
    }

    private readonly ConcurrentDictionary<string, TugState> _tugs =
        new();
    private readonly Dictionary<uint, string> _tugRequestKeys =
        new();
    private uint _nextTugRequest = 1950;
    private bool _tugDefsRegistered;
    private double _lastTugSimTime = -1;

    private enum TugEvent
    {
        LandingOn = 1970, LandingOff = 1971,
        StrobesOn = 1972, StrobesOff = 1973
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct TugLightsData
    {
        public double Headlight; // LIGHT HEADLIGHT INTENSITY
        public double Backlight; // LIGHT BACKLIGHT INTENSITY
        public double Gyrolight; // LIGHT GYROLIGHT INTENSITY
    }

    /// True once the cradle is on the nose gear (or the tug is
    /// invisible/failed, so the aircraft is never wedged).
    public bool TugCoupled(string key) =>
        !_tugs.TryGetValue(key, out var tug) || tug.Coupled ||
        tug.Failed;

    /// True once the tug has unhitched and driven clear (or is
    /// gone/invisible), so the aircraft may taxi.
    public bool TugClear(string key) =>
        !_tugs.TryGetValue(key, out var tug) || tug.Clear ||
        tug.Failed;

    /// Test 195: honest tug state for AircraftManager. The old
    /// TugCoupled() returned true for a FAILED tug, so pushback
    /// moved with no tug at all.
    public (bool Exists, bool Coupled, bool Failed)
        TugStatus(string key) =>
        _tugs.TryGetValue(key, out var tug)
            ? (true, tug.Coupled, tug.Failed)
            : (false, false, false);

    // Point offset from a lat/lon: forward/right metres in the
    // frame of headingDeg. Returns lat/lon.
    private static (double Lat, double Lon) OffsetPoint(
        double lat, double lon, double headingDeg,
        double forwardM, double rightM)
    {
        var h = headingDeg * Math.PI / 180.0;
        var north = forwardM * Math.Cos(h) - rightM * Math.Sin(h);
        var east = forwardM * Math.Sin(h) + rightM * Math.Cos(h);
        return (lat + north / 111320.0,
            lon + east / (111320.0 *
                Math.Cos(lat * Math.PI / 180.0)));
    }

    private static double TugDistanceM(
        double lat1, double lon1, double lat2, double lon2)
    {
        var north = (lat2 - lat1) * 111320.0;
        var east = (lon2 - lon1) * 111320.0 *
            Math.Cos(lat1 * Math.PI / 180.0);
        return Math.Sqrt(north * north + east * east);
    }

    private static double TugBearingDeg(
        double lat1, double lon1, double lat2, double lon2)
    {
        var north = (lat2 - lat1) * 111320.0;
        var east = (lon2 - lon1) * 111320.0 *
            Math.Cos(lat1 * Math.PI / 180.0);
        return (Math.Atan2(east, north) * 180.0 / Math.PI + 360)
            % 360;
    }

    private static double WrapDeg(double deg) =>
        ((deg + 540) % 360) - 180;

    /// Dispatch a tug to an aircraft: it spawns at a staging
    /// point beside/ahead of the nose gear and drives itself in.
    /// follow() returns the aircraft reference position/heading
    /// and whether tow is still wanted; noseGearOffsetM is the
    /// gear's distance ahead of that reference point, per type.
    public void DispatchTug(string key, double lat, double lon,
        double altFt, double heading, double noseGearOffsetM,
        string aircraftType,
        Func<(double Lat, double Lon, double Heading,
            bool Active)> follow, string? airlineIcao = null,
        bool cargo = false, double aircraftWeightLb = 0)
    {
        Enqueue(sc =>
        {
            if (_tugs.TryGetValue(key, out var old) &&
                old.ObjectId != 0)
                sc.AIRemoveObject(old.ObjectId, (DataRequest)1965);
            RegisterTugDefinitions(sc);
            // Nose gear point, then staging ahead-right of it.
            // The approach is an arc (see ApproachPath) ending
            // 16 m ahead of the gear aligned with the aircraft,
            // then a straight reverse onto the cradle. Beside
            // the nose, not in front of it: at a nose-in gate
            // the terminal is ahead.
            var gear = OffsetPoint(lat, lon, heading,
                noseGearOffsetM, 0);
            var staging = OffsetPoint(gear.Lat, gear.Lon, heading,
                30.0, 24.0);
            var preCouple = OffsetPoint(gear.Lat, gear.Lon,
                heading, 22.0, 22.0);
            var tug = new TugState
            {
                AltFt = altFt, Follow = follow,
                NoseGearOffsetM = noseGearOffsetM,
                AircraftType = aircraftType,
                Lat = staging.Lat, Lon = staging.Lon,
                HeadingDeg = TugBearingDeg(staging.Lat,
                    staging.Lon, preCouple.Lat, preCouple.Lon),
                AskedAtUtc = DateTime.UtcNow,
                Titles = TugTitlesFor(airlineIcao, cargo,
                    aircraftWeightLb)
            };
            _tugs[key] = tug;
            _logger.LogInformation(
                "🚜 Tug dispatched for {Key} ({Type}): nose gear " +
                "{Offset:F1} m ahead of datum, staging beside " +
                "the gear, driving in", key, aircraftType,
                noseGearOffsetM);
            CreateTugLocked(sc, key, tug);
        });
    }

    private void RegisterTugDefinitions(SimConnect sc)
    {
        if (_tugDefsRegistered) return;
        _tugDefsRegistered = true;
        foreach (var name in new[]
                 {
                     "PLANE LATITUDE", "PLANE LONGITUDE",
                     "PLANE PITCH DEGREES",
                     "PLANE HEADING DEGREES TRUE"
                 })
            sc.AddToDataDefinition((DataDefinition)1960, name,
                "degrees", SIMCONNECT_DATATYPE.FLOAT64, 0.0f,
                SimConnect.SIMCONNECT_UNUSED);
        // TugPositionData: five doubles matching this definition
        // (Test 173 split). VELOCITY BODY Z in metres/second,
        // its native unit; values written are SpeedMps as-is.
        sc.AddToDataDefinition((DataDefinition)1960,
            "VELOCITY BODY Z", "meters per second",
            SIMCONNECT_DATATYPE.FLOAT64, 0.0f,
            SimConnect.SIMCONNECT_UNUSED);
        sc.RegisterDataDefineStruct<TugPositionData>(
            (DataDefinition)1960);
        // Lights: intensity simvars + landing/strobe events,
        // written only on transitions (DATA_ERROR lesson).
        foreach (var name in new[]
                 {
                     "LIGHT HEADLIGHT INTENSITY",
                     "LIGHT BACKLIGHT INTENSITY",
                     "LIGHT GYROLIGHT INTENSITY"
                 })
            sc.AddToDataDefinition((DataDefinition)1961, name,
                "percent over 100", SIMCONNECT_DATATYPE.FLOAT64,
                0.0f, SimConnect.SIMCONNECT_UNUSED);
        sc.RegisterDataDefineStruct<TugLightsData>(
            (DataDefinition)1961);
        sc.MapClientEventToSimEvent(TruckEvent.FreezeLatLon,
            "FREEZE_LATITUDE_LONGITUDE_SET");
        sc.MapClientEventToSimEvent(TruckEvent.FreezeAlt,
            "FREEZE_ALTITUDE_SET");
        sc.MapClientEventToSimEvent(TruckEvent.FreezeAtt,
            "FREEZE_ATTITUDE_SET");
        sc.MapClientEventToSimEvent(TugEvent.LandingOn,
            "LANDING_LIGHTS_ON");
        sc.MapClientEventToSimEvent(TugEvent.LandingOff,
            "LANDING_LIGHTS_OFF");
        sc.MapClientEventToSimEvent(TugEvent.StrobesOn,
            "STROBES_ON");
        sc.MapClientEventToSimEvent(TugEvent.StrobesOff,
            "STROBES_OFF");
    }

    private void CreateTugLocked(SimConnect sc, string key,
        TugState tug)
    {
        while (tug.TitleIndex < tug.Titles.Length &&
               string.IsNullOrWhiteSpace(tug.Titles[tug.TitleIndex]))
            tug.TitleIndex++;
        if (tug.TitleIndex >= tug.Titles.Length)
        {
            tug.Failed = true;
            _logger.LogError(
                "🚜 No tug title for {Key}; pushback blocked, " +
                "no invisible tug", key);
            return;
        }
        var request = _nextTugRequest++;
        if (_nextTugRequest > 1959) _nextTugRequest = 1950;
        _tugRequestKeys[request] = key;
        tug.AskedAtUtc = DateTime.UtcNow;
        var pos = new SIMCONNECT_DATA_INITPOSITION
        {
            Latitude = tug.Lat, Longitude = tug.Lon,
            Altitude = tug.AltFt,
            Pitch = 0, Bank = 0, Heading = tug.HeadingDeg,
            OnGround = 1, Airspeed = 0
        };
        sc.AICreateSimulatedObject(
            tug.Titles[tug.TitleIndex], pos, (DataDefinition)request);
        var askedTitle = tug.TitleIndex;
        TrackPendingCreate(sc, request,
            $"tug {key} '{tug.Titles[askedTitle]}'",
            () => FailTugCreate(sc, key, tug, askedTitle),
            timeoutSeconds: 0); // own 8 s/title timeout in UpdateTugs
        _logger.LogInformation(
            "🚜 Tug {Title} requested for {Key}",
            tug.Titles[tug.TitleIndex], key);
    }

    private void SetTugLights(TugState tug, bool on)
    {
        if (_simConnect == null || tug.ObjectId == 0 ||
            tug.LightsOn == on)
            return;
        tug.LightsOn = on;
        var v = on ? 1.0 : 0.0;
        _simConnect.SetDataOnSimObject((DataDefinition)1961,
            tug.ObjectId, SIMCONNECT_DATA_SET_FLAG.DEFAULT,
            new TugLightsData
            {
                Headlight = v, Backlight = v,
                Gyrolight = v
            });
        foreach (var ev in on
                     ? new[] { TugEvent.LandingOn, TugEvent.StrobesOn }
                     : new[] { TugEvent.LandingOff, TugEvent.StrobesOff })
            _simConnect.TransmitClientEvent(tug.ObjectId, ev, 1,
                TruckGroup.Highest,
                SIMCONNECT_EVENT_FLAG.GROUPID_IS_PRIORITY);
        _logger.LogInformation(
            "🚜 Tug lights {State} (beacon/head/tail)",
            on ? "ON" : "OFF");
    }

    /// Release = unhitch and withdraw, not despawn in place.
    /// The aircraft waits for TugClear. If the tug never coupled
    /// (approach aborted) it just drives off from where it is.
    public void ReleaseTug(string key)
    {
        Enqueue(sc =>
        {
            if (!_tugs.TryGetValue(key, out var tug)) return;
            if (tug.Failed || tug.ObjectId == 0)
            {
                tug.Clear = true;
                _tugs.TryRemove(key, out _);
                return;
            }
            if (tug.Phase is TugPhase.Unhitching or
                TugPhase.Withdrawing or TugPhase.Done)
                return;
            tug.Phase = tug.Coupled
                ? TugPhase.Unhitching : TugPhase.Withdrawing;
            tug.PhaseSinceUtc = DateTime.UtcNow;
            tug.Coupled = false;
            _logger.LogInformation(
                "🚜 Tug unhitching from {Key}", key);
        });
    }

    /// Immediate removal (despawn/reset): no withdrawal drive.
    public void RemoveTug(string key)
    {
        Enqueue(sc =>
        {
            if (!_tugs.TryRemove(key, out var tug)) return;
            if (tug.ObjectId != 0)
                sc.AIRemoveObject(tug.ObjectId, (DataRequest)1965);
            _logger.LogInformation("🚜 Tug removed {Key}", key);
        });
    }

    // Approach arc in aircraft frame (forward/right metres
    // from the nose gear), as lat/lon points.
    private static List<(double Lat, double Lon)> ApproachPath(
        (double Lat, double Lon) gear, double heading,
        double wheelbaseM = 3.5)
    {
        // Arc radius must exceed the tug's turning radius
        // (wheelbase/tan32): at 7.5 m wheelbase the old fixed
        // 11 m arc never aligned and the tug orbited.
        var r = Math.Max(11.0, wheelbaseM * 1.9);
        var offsets = new List<(double Fwd, double Right)>
            { (16 + r + 3, r + 13), (16 + r * 0.55, r + 11) };
        for (var a = 0; a >= -180; a -= 10)
        {
            var rad = a * Math.PI / 180.0;
            offsets.Add((16 + r * Math.Sin(rad),
                r + r * Math.Cos(rad)));
        }
        return offsets.Select(o => OffsetPoint(gear.Lat,
            gear.Lon, heading, o.Fwd, o.Right)).ToList();
    }

    // Tug position in the aircraft frame at the gear:
    // forward/right metres.
    private static (double Fwd, double Right) LocalFrame(
        (double Lat, double Lon) gear, double heading,
        double lat, double lon)
    {
        var north = (lat - gear.Lat) * 111320.0;
        var east = (lon - gear.Lon) * 111320.0 *
            Math.Cos(gear.Lat * Math.PI / 180.0);
        var h = heading * Math.PI / 180.0;
        return (east * Math.Sin(h) + north * Math.Cos(h),
            east * Math.Cos(h) - north * Math.Sin(h));
    }

    // Pure-pursuit carrot 6 m ahead along the path from the
    // nearest projection (segment index only moves forward),
    // plus path metres remaining.
    private static ((double Lat, double Lon) Carrot,
        double Remaining) PathCarrot(TugState tug,
        List<(double Lat, double Lon)> path)
    {
        var cum = new double[path.Count];
        for (var i = 1; i < path.Count; i++)
            cum[i] = cum[i - 1] + TugDistanceM(path[i - 1].Lat,
                path[i - 1].Lon, path[i].Lat, path[i].Lon);
        var bestDist = double.MaxValue;
        var bestSeg = tug.ApproachSeg;
        var bestAlong = 0.0;
        for (var i = tug.ApproachSeg;
             i < Math.Min(path.Count - 1, tug.ApproachSeg + 8);
             i++)
        {
            // Project in local metres around the segment start.
            var a = path[i];
            var b = path[i + 1];
            var vx = (b.Lon - a.Lon) * 111320.0 *
                Math.Cos(a.Lat * Math.PI / 180.0);
            var vy = (b.Lat - a.Lat) * 111320.0;
            var px = (tug.Lon - a.Lon) * 111320.0 *
                Math.Cos(a.Lat * Math.PI / 180.0);
            var py = (tug.Lat - a.Lat) * 111320.0;
            var len2 = vx * vx + vy * vy;
            var t = len2 > 0
                ? Math.Clamp((px * vx + py * vy) / len2, 0, 1)
                : 0;
            var dx = px - vx * t;
            var dy = py - vy * t;
            var d = Math.Sqrt(dx * dx + dy * dy);
            if (d < bestDist)
            {
                bestDist = d;
                bestSeg = i;
                bestAlong = cum[i] + Math.Sqrt(len2) * t;
            }
        }
        tug.ApproachSeg = bestSeg;
        var carrotAlong = Math.Min(cum[^1], bestAlong + 6);
        var ci = bestSeg;
        while (ci < path.Count - 2 && cum[ci + 1] < carrotAlong)
            ci++;
        var segLen = cum[ci + 1] - cum[ci];
        var f = segLen > 0 ? (carrotAlong - cum[ci]) / segLen : 0;
        var carrot = (path[ci].Lat +
                (path[ci + 1].Lat - path[ci].Lat) * f,
            path[ci].Lon +
                (path[ci + 1].Lon - path[ci].Lon) * f);
        return (carrot, cum[^1] - bestAlong);
    }

    // Ackermann bicycle model: steer towards a target point,
    // speed limited by braking distance to it. Wheelbase is
    // the model's front-to-rear axle distance (6.83 m).
    private void DriveTugTowards(TugState tug,
        double targetLat, double targetLon, double maxSpeedMps,
        double dt, bool reverse = false, bool stopAtTarget = true)
    {
        var wheelbaseM = tug.WheelbaseM;
        var dist = TugDistanceM(tug.Lat, tug.Lon,
            targetLat, targetLon);
        var bearing = TugBearingDeg(tug.Lat, tug.Lon,
            targetLat, targetLon);
        // In reverse the nose points away from travel: steer
        // the rear towards the target.
        var desiredHeading = reverse
            ? (bearing + 180) % 360 : bearing;
        var headingErr = WrapDeg(desiredHeading - tug.HeadingDeg);
        // Reverse Ackermann: front wheels steer opposite to
        // the desired nose rotation while backing up.
        var wantSteer = Math.Clamp(
            (reverse ? -headingErr : headingErr) * 1.2, -32, 32);
        tug.SteerDeg += Math.Clamp(wantSteer - tug.SteerDeg,
            -45 * dt, 45 * dt);
        // Brake so it can stop at the target (a = 1.1 m/s^2),
        // and slow right down when badly misaligned.
        var wantSpeed = stopAtTarget
            ? Math.Min(maxSpeedMps,
                Math.Sqrt(2 * 1.1 * Math.Max(0, dist - 0.3)))
            : maxSpeedMps;
        if (Math.Abs(headingErr) > 60)
            wantSpeed = Math.Min(wantSpeed, 0.8);
        var wantSigned = reverse ? -wantSpeed : wantSpeed;
        tug.SpeedMps += Math.Clamp(wantSigned - tug.SpeedMps,
            -1.1 * dt, 0.8 * dt);
        var yawRateDeg = tug.SpeedMps / wheelbaseM *
            Math.Tan(tug.SteerDeg * Math.PI / 180.0) *
            180.0 / Math.PI;
        tug.HeadingDeg = (tug.HeadingDeg + yawRateDeg * dt + 360)
            % 360;
        var h = tug.HeadingDeg * Math.PI / 180.0;
        tug.Lat += tug.SpeedMps * dt * Math.Cos(h) / 111320.0;
        tug.Lon += tug.SpeedMps * dt * Math.Sin(h) /
            (111320.0 * Math.Cos(tug.Lat * Math.PI / 180.0));
    }

    private void SetTugPhase(TugState tug, TugPhase phase,
        string key, string why)
    {
        tug.Phase = phase;
        tug.TimeoutLogged = false;
        tug.PhaseSinceUtc = DateTime.UtcNow;
        _logger.LogInformation("🚜 Tug {Key}: {Phase} ({Why})",
            key, phase, why);
    }

    /// Tug movement engine. Pump thread, visual frame.
    public void UpdateTugs(double simTime)
    {
        if (_tugs.Count == 0 || _simConnect == null) return;
        var dt = _lastTugSimTime < 0
            ? 0.016
            : Math.Clamp(simTime - _lastTugSimTime, 0, 0.1);
        _lastTugSimTime = simTime;
        foreach (var (key, tug) in _tugs.ToList())
        {
            var (lat, lon, heading, active) = tug.Follow();
            // A title the sim never answers for: try the next
            // candidate, then invisible (coupled virtually).
            if (tug.ObjectId == 0 && !tug.Failed &&
                (DateTime.UtcNow - tug.AskedAtUtc)
                    .TotalSeconds > 8)
            {
                if (tug.TitleIndex + 1 < tug.Titles.Length)
                {
                    tug.TitleIndex++;
                    CreateTugLocked(_simConnect, key, tug);
                }
                else
                {
                    tug.Failed = true;
            _logger.LogError(
                        "🚜 No tug title in this sim " +
                        "(GSX/native exhausted); pushback blocked " +
                        "for {Key}, no invisible tug", key);
                }
                continue;
            }
            if (tug.Failed) continue;
            if (!active && tug.Phase is TugPhase.Approach or
                    TugPhase.Coupling)
            {
                // Aircraft no longer wants tow before coupling:
                // drive off instead of vanishing.
                SetTugPhase(tug, TugPhase.Withdrawing, key,
                    "tow cancelled before coupling");
            }
            var gear = OffsetPoint(lat, lon, heading,
                tug.NoseGearOffsetM, 0);
            switch (tug.Phase)
            {
                case TugPhase.Approach:
                {
                    // Pure-pursuit along an arc that ends 16 m
                    // ahead of the gear heading along the
                    // aircraft axis: staging ahead-right, south
                    // along the right side, then a clockwise
                    // arc (centre 16 ahead / 11 right, r 11)
                    // through beside the gear to the align
                    // point. Simulated offline: couples in
                    // ~37 s at any aircraft heading; point
                    // pursuit orbited the waypoint instead.
                    var path = ApproachPath(gear, heading, tug.WheelbaseM);
                    var (carrot, remaining) = PathCarrot(tug, path);
                    DriveTugTowards(tug, carrot.Lat, carrot.Lon,
                        3.5, dt, stopAtTarget: false);
                    if (remaining < 4)
                        tug.SpeedMps = Math.Min(tug.SpeedMps, 1.2);
                    var align = path[^1];
                    if (TugDistanceM(tug.Lat, tug.Lon,
                            align.Lat, align.Lon) < 1.5 &&
                        Math.Abs(WrapDeg(heading -
                            tug.HeadingDeg)) < 12)
                        SetTugPhase(tug, TugPhase.Coupling, key,
                            "aligned ahead of gear, reversing " +
                            "cradle on");
                    else if (GroundLogic.TugApproachNeedsRetry(
                                 (DateTime.UtcNow -
                                  tug.PhaseSinceUtc)
                                     .TotalSeconds, remaining))
                    {
                        // Test 195: lost arc retries from the
                        // align point instead of orbiting/log
                        // only until the aircraft gives up.
                        if (++tug.CouplingAttempts > 3)
                        {
                            tug.Failed = true;
                            _logger.LogError(
                                "🚜 Tug approach failed 3x " +
                                "{Key}; pushback held", key);
                        }
                        else
                        {
                            tug.ApproachSeg = 0;
                            SetTugPhase(tug,
                                TugPhase.Reapproach, key,
                                "approach lost, retry " +
                                tug.CouplingAttempts);
                        }
                    }
                    break;
                }
                case TugPhase.Coupling:
                {
                    // Reverse along the aircraft axis with a
                    // lateral controller: desired heading tilts
                    // by the sideways offset from the axis.
                    // Point pursuit in reverse is trailer-
                    // unstable and missed the gear sideways.
                    var (fwd, right) = LocalFrame(gear, heading,
                        tug.Lat, tug.Lon);
                    var desired = (heading +
                        Math.Clamp(right * 3, -15, 15) + 360) % 360;
                    var err = WrapDeg(desired - tug.HeadingDeg);
                    var wantSteer = Math.Clamp(-err * 1.2, -32, 32);
                    tug.SteerDeg += Math.Clamp(
                        wantSteer - tug.SteerDeg, -45 * dt, 45 * dt);
                    var originFwd = -tug.ReceiverOffsetM;
                    var want = Math.Min(0.9,
                        Math.Sqrt(2 * 0.5 * Math.Max(0,
                            fwd - originFwd)));
                    tug.SpeedMps += Math.Clamp(-want - tug.SpeedMps,
                        -1.1 * dt, 0.8 * dt);
                    var yawRate = tug.SpeedMps / tug.WheelbaseM *
                        Math.Tan(tug.SteerDeg * Math.PI / 180.0) *
                        180.0 / Math.PI;
                    tug.HeadingDeg = (tug.HeadingDeg +
                        yawRate * dt + 360) % 360;
                    var hRad = tug.HeadingDeg * Math.PI / 180.0;
                    tug.Lat += tug.SpeedMps * dt *
                        Math.Cos(hRad) / 111320.0;
                    tug.Lon += tug.SpeedMps * dt * Math.Sin(hRad) /
                        (111320.0 * Math.Cos(
                            tug.Lat * Math.PI / 180.0));
                    if (GroundLogic.TugCoupled(fwd + tug.ReceiverOffsetM, right))
                    {
                        tug.SpeedMps = 0;
                        tug.Coupled = true;
                        tug.HasLastGear = false;
                        SetTugPhase(tug, TugPhase.Coupled, key,
                            $"cradle on nose gear, offset " +
                            $"{tug.NoseGearOffsetM:F1} m " +
                            $"({tug.AircraftType}), lateral " +
                            $"{right:F2} m");
                    }
                    else if (GroundLogic
                                 .TugCouplingNeedsRetry(
                                     fwd + tug.ReceiverOffsetM,
                                     right, tug.SpeedMps,
                                     (DateTime.UtcNow -
                                      tug.PhaseSinceUtc)
                                         .TotalSeconds))
                    {
                        // Test 195: overshoot / lateral miss /
                        // stall used to wedge the tug at the
                        // gear forever. Drive forward to the
                        // align point and reverse again.
                        if (++tug.CouplingAttempts > 3)
                        {
                            tug.Failed = true;
                            _logger.LogError(
                                "🚜 Tug coupling failed 3x " +
                                "{Key} fwd={Fwd:F1} " +
                                "right={Right:F1}; pushback held",
                                key, fwd, right);
                        }
                        else
                            SetTugPhase(tug,
                                TugPhase.Reapproach, key,
                                $"coupling retry fwd={fwd:F1} " +
                                $"right={right:F1}");
                    }
                    break;
                }
                case TugPhase.Reapproach:
                {
                    // Forward to the align point 16 m ahead of
                    // the gear, then reverse on again. Heading
                    // must roughly match the aircraft axis.
                    var alignPt = OffsetPoint(gear.Lat, gear.Lon,
                        heading, 16.0, 0);
                    DriveTugTowards(tug, alignPt.Lat,
                        alignPt.Lon, 2.0, dt);
                    if (TugDistanceM(tug.Lat, tug.Lon,
                            alignPt.Lat, alignPt.Lon) < 1.5 &&
                        Math.Abs(WrapDeg(heading -
                            tug.HeadingDeg)) < 12)
                    {
                        tug.SpeedMps = 0;
                        SetTugPhase(tug, TugPhase.Coupling, key,
                            "re-aligned, reversing cradle on");
                    }
                    else if ((DateTime.UtcNow - tug.PhaseSinceUtc)
                                 .TotalSeconds > 45)
                    {
                        tug.Failed = true;
                        _logger.LogError(
                            "🚜 Tug reapproach timeout {Key}; " +
                            "pushback held", key);
                    }
                    break;
                }
                case TugPhase.Coupled:
                {
                    // Rigid cradle constraint: receiver at the
                    // gear. Speed/steer derived from gear motion
                    // so the physics state stays truthful.
                    if (tug.HasLastGear && dt > 0)
                    {
                        var moved = TugDistanceM(tug.LastGearLat,
                            tug.LastGearLon, gear.Lat, gear.Lon);
                        var dir = TugBearingDeg(tug.LastGearLat,
                            tug.LastGearLon, gear.Lat, gear.Lon);
                        var along = moved / dt * Math.Cos(
                            WrapDeg(dir - heading) *
                            Math.PI / 180.0);
                        tug.SpeedMps += Math.Clamp(
                            along - tug.SpeedMps, -2 * dt, 2 * dt);
                    }
                    tug.LastGearLat = gear.Lat;
                    tug.LastGearLon = gear.Lon;
                    tug.HasLastGear = true;
                    // Origin sits receiver-offset from gear
                    // (cradle behind origin on towbarless).
                    var origin = OffsetPoint(gear.Lat, gear.Lon,
                        heading, -tug.ReceiverOffsetM, 0);
                    tug.Lat = origin.Lat;
                    tug.Lon = origin.Lon;
                    var err = WrapDeg(heading - tug.HeadingDeg);
                    tug.SteerDeg = Math.Clamp(err * 1.5, -32, 32);
                    tug.HeadingDeg = (tug.HeadingDeg +
                        Math.Clamp(err, -20 * dt, 20 * dt) + 360)
                        % 360;
                    break;
                }
                case TugPhase.Unhitching:
                {
                    // Drive forward until the gear is out of the
                    // cradle (receiver 9 m ahead of it), then
                    // turn away. Forward, because the cradle
                    // opens at the rear.
                    var clearPoint = OffsetPoint(gear.Lat, gear.Lon,
                        heading, 9.0, 0);
                    DriveTugTowards(tug, clearPoint.Lat,
                        clearPoint.Lon, 1.5, dt);
                    if (TugDistanceM(tug.Lat, tug.Lon,
                            gear.Lat, gear.Lon) > 8.5)
                    {
                        tug.Clear = true;
                        SetTugPhase(tug, TugPhase.Withdrawing,
                            key, "gear clear of cradle");
                    }
                    else if ((DateTime.UtcNow - tug.PhaseSinceUtc)
                                 .TotalSeconds > 25 &&
                                 !tug.TimeoutLogged)
                    {
                        tug.TimeoutLogged = true;
                        _logger.LogWarning(
                            "🚜 Tug unhitch timeout {Key}; still " +
                            "driving clear, not clear yet", key);
                    }
                    break;
                }
                case TugPhase.Withdrawing:
                {
                    // Away to the right of the aircraft axis and
                    // off; lights out once well clear, then
                    // despawn. Target is fixed from the gear at
                    // phase entry via the follow position, which
                    // is parked by then.
                    // Fixed target: the aircraft taxis away once
                    // clear, a gear-relative target would make
                    // the tug chase it across the apron.
                    if (!tug.HasWithdrawTarget)
                    {
                        var away = OffsetPoint(gear.Lat, gear.Lon,
                            heading, 16.0, 34.0);
                        tug.WithdrawLat = away.Lat;
                        tug.WithdrawLon = away.Lon;
                        tug.HasWithdrawTarget = true;
                    }
                    DriveTugTowards(tug, tug.WithdrawLat,
                        tug.WithdrawLon, 4.5, dt);
                    var distGear = TugDistanceM(tug.Lat, tug.Lon,
                        gear.Lat, gear.Lon);
                    if (distGear > 30)
                    {
                        tug.Clear = true;
                        SetTugLights(tug, false);
                        SetTugPhase(tug, TugPhase.Done, key,
                            "clear and driving off");
                    }
                    else if ((DateTime.UtcNow - tug.PhaseSinceUtc)
                                 .TotalSeconds > 40 &&
                                 !tug.TimeoutLogged)
                    {
                        tug.TimeoutLogged = true;
                        _logger.LogWarning(
                            "🚜 Tug withdrawal timeout {Key}; still " +
                            "driving away, not despawning in place",
                            key);
                    }
                    break;
                }
                case TugPhase.Done:
                {
                    if (tug.ObjectId != 0)
                        _simConnect.AIRemoveObject(tug.ObjectId,
                            (DataRequest)1965);
                    _tugs.TryRemove(key, out _);
                    _logger.LogInformation(
                        "🚜 Tug withdrawn and removed {Key}", key);
                    continue;
                }
            }
            if (tug.ObjectId == 0) continue;
            _simConnect.SetDataOnSimObject((DataDefinition)1960,
                tug.ObjectId, SIMCONNECT_DATA_SET_FLAG.DEFAULT,
                new TugPositionData
                {
                    Latitude = tug.Lat, Longitude = tug.Lon,
                    Pitch = 0, Heading = tug.HeadingDeg,
                    // VELOCITY BODY Z in m/s (wheel spin).
                    VelocityBodyZ = tug.SpeedMps
                });
            NotePoseWrite(_simConnect,
                $"def=1960 tug object={tug.ObjectId} key={key}");
        }
    }

    /// Drive the trucks to their target. Pump thread only
    /// (called from the VisualFrame handler). ~12 m/s cruise,
    /// gentle accel/braking, heading turns towards the target;
    /// straight-line for now, taxi-graph routing is next.
    public void UpdateFireTrucks(double simTime)
    {
        if (_fireTrucks.Count == 0 || _simConnect == null) return;
        var dt = _lastTruckSimTime < 0
            ? 0.016 : Math.Clamp(simTime - _lastTruckSimTime, 0, 0.1);
        _lastTruckSimTime = simTime;
        foreach (var t in _fireTrucks)
        {
            if (t.ObjectId == 0 || t.Arrived) continue;
            var dLat = (t.TargetLat - t.Lat) * 111320.0;
            var dLon = (t.TargetLon - t.Lon) * 111320.0
                * Math.Cos(t.Lat * Math.PI / 180.0);
            var dist = Math.Sqrt(dLat * dLat + dLon * dLon);
            if (dist < 3)
            {
                t.Arrived = true;
                t.SpeedMps = 0;
                // Face the engine aim point and open water/foam.
                var aLat = (t.AimLat - t.Lat) * 111320.0;
                var aLon = (t.AimLon - t.Lon) * 111320.0 *
                    Math.Cos(t.Lat * Math.PI / 180.0);
                t.HeadingDeg = (Math.Atan2(aLon, aLat) *
                    180.0 / Math.PI + 360) % 360;
                _simConnect.SetDataOnSimObject(
                    (DataDefinition)1910, t.ObjectId,
                    SIMCONNECT_DATA_SET_FLAG.DEFAULT,
                    new FireTruckPositionData
                    {
                        Latitude = t.Lat, Longitude = t.Lon,
                        Pitch = 0, Heading = t.HeadingDeg,
                        WaterCommand = t.Fire ? 1 : 0
                    });
                _logger.LogInformation(
                    "🚒 Truck in ring position, aiming at engine; " +
                    "water={Water}", t.Fire);
                continue;
            }
            var bearing = (Math.Atan2(dLon, dLat) * 180.0 / Math.PI
                + 360) % 360;
            var turn = ((bearing - t.HeadingDeg + 540) % 360) - 180;
            t.HeadingDeg = (t.HeadingDeg
                + Math.Clamp(turn, -25 * dt, 25 * dt) + 360) % 360;
            // Brake so it can stop at the target (a = 1.2 m/s^2).
            var want = Math.Min(12.0, Math.Sqrt(2 * 1.2 * dist));
            t.SpeedMps += Math.Clamp(want - t.SpeedMps,
                -1.2 * dt, 1.5 * dt);
            var hRad = t.HeadingDeg * Math.PI / 180.0;
            t.Lat += t.SpeedMps * dt * Math.Cos(hRad) / 111320.0;
            t.Lon += t.SpeedMps * dt * Math.Sin(hRad)
                / (111320.0 * Math.Cos(t.Lat * Math.PI / 180.0));
            _simConnect.SetDataOnSimObject((DataDefinition)1910,
                t.ObjectId, SIMCONNECT_DATA_SET_FLAG.DEFAULT,
                new FireTruckPositionData
                {
                    Latitude = t.Lat, Longitude = t.Lon,
                    Pitch = 0, Heading = t.HeadingDeg,
                    WaterCommand = 0
                });
        }
    }

    /// Ask MSFS itself (Facility Data API) for an airport and its
    /// runways. Results are logged; this is the first step of moving
    /// TrafficBrain's data source from external databases to the sim
    /// alone, so only the game is needed.
    public void RequestAirportFacilityData(string icao)
    {
        if (string.IsNullOrWhiteSpace(icao)) return;
        Enqueue(sc =>
        {
            if (_facilityRequestInFlight)
                return;
            // A new ICAO (manual load / auto-detect) must replace the
            // previous airport: the old guard on _facilityLayoutReceived
            // silently swallowed every manual load after the first.
            _facilityLayoutReceived = false;
            _facilityRunways.Clear(); _facilityPoints.Clear();
            _facilityPaths.Clear(); _facilityParkings.Clear();
            _facilityNames.Clear(); _facilityProcedures.Clear();
            // Correccion D-09.4: conteos Facility y spots
            // limpios entre layouts (antes un segundo
            // aeropuerto acumulaba tipos del anterior).
            _labFacilityTypeCounts.Clear();
            _facilityJetwaySpots.Clear();
            // Fase2 F-08: ancla/numeracion/SendIDs LAB solo
            // se resetean si cambia el aeropuerto. En recarga
            // del MISMO los helpers tocados sobreviven con su
            // LabArm y resetear creaba dos "LAB-A#1" en la
            // misma sesion (fotos ambiguas); limpiar los
            // SendIDs ademas romperia la invalidacion F-02
            // de una vigilancia LAB-C en curso.
            if (!string.Equals(
                    icao.Trim().ToUpperInvariant(),
                    _jetwayPreparedIcao,
                    StringComparison.Ordinal))
            {
                _jetwayLabAnchorSet = false;
                _jetwayLabSeqByArm.Clear();
                ClearLabSendIds();
            }
            _currentProcedure = null; _currentProcedureBase = null;
            _facilityRequestInFlight = true;
            _logger.LogInformation(
                "🏢 Facility API: requesting {Icao} from MSFS", icao);
            NoteJetwayDataFacilityRequest(icao);
            sc.RequestFacilityData(
                DataDefinition.FacilityAirport,
                DataRequest.FacilityAirport, icao, "");
        });
    }

    /// Test 145: ask MSFS (Facility Data, channel 901) for one
    /// airport's runways and procedures for a flight plan, without
    /// touching the loaded airport layout. Lookups queue one at a
    /// time; a lookup the sim never answers (unknown ICAO) is
    /// dropped after 12 s so the queue cannot wedge forever, and
    /// the caller times out on its side too.
    public void RequestFlightPlanAirport(string icao)
    {
        if (string.IsNullOrWhiteSpace(icao)) return;
        var ident = icao.Trim().ToUpperInvariant();
        Enqueue(sc =>
        {
            if (_fpAirportInFlight == ident ||
                _fpAirportQueue.Contains(ident)) return;
            _fpAirportQueue.Enqueue(ident);
            PumpFlightPlanAirportQueue(sc);
        });
    }

    private void PumpFlightPlanAirportQueue(SimConnect sc)
    {
        if (_fpAirportInFlight != null &&
            (DateTime.UtcNow - _fpAirportAskedAt).TotalSeconds > 12)
        {
            _logger.LogWarning(
                "🧭 Flight-plan airport {Icao}: no answer from MSFS, dropped",
                _fpAirportInFlight);
            _fpAirportInFlight = null;
        }
        if (_fpAirportInFlight != null ||
            _fpAirportQueue.Count == 0) return;
        _fpAirportInFlight = _fpAirportQueue.Dequeue();
        _fpAirportAskedAt = DateTime.UtcNow;
        _fpName = ""; _fpLat = _fpLon = _fpAltMeters = 0;
        _fpRunways.Clear(); _fpProcedures.Clear();
        _fpPoints.Clear(); _fpPaths.Clear();
        _fpParkings.Clear(); _fpNames.Clear();
        _fpCurrentProcedure = null; _fpCurrentProcedureBase = null;
        _logger.LogInformation(
            "🧭 Flight-plan airport: asking MSFS for {Icao}",
            _fpAirportInFlight);
        sc.RequestFacilityData(
            DataDefinition.FacilityAirport,
            DataRequest.FlightPlanAirport, _fpAirportInFlight, "");
    }

    /// Test 193: ask MSFS Facility Data for one waypoint and its
    /// airway ROUTE children (next/prev fixes + minimum altitude).
    /// This is how RoutePlanner gets real airways with zero
    /// external data. One lookup at a time; unanswered lookups
    /// complete null after 8 s so A* never wedges.
    public Task<FacilityWaypointInfo?> RequestWaypointRoutesAsync(
        string fix, string? region = null)
    {
        var done = new TaskCompletionSource<FacilityWaypointInfo?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        if (string.IsNullOrWhiteSpace(fix))
        {
            done.TrySetResult(null);
            return done.Task;
        }
        var ident = fix.Trim().ToUpperInvariant();
        var reg = (region ?? "").Trim().ToUpperInvariant();
        Enqueue(sc =>
        {
            _waypointQueue.Enqueue((ident, reg, done));
            PumpWaypointQueue(sc);
        });
        return done.Task;
    }

    private void PumpWaypointQueue(SimConnect sc)
    {
        if (_waypointInFlight != null &&
            (DateTime.UtcNow - _waypointAskedAt).TotalSeconds > 8)
        {
            _logger.LogWarning(
                "🧭 Waypoint {Fix}: no answer from MSFS, dropped",
                _waypointInFlight.Value.Fix);
            _waypointInFlight.Value.Done.TrySetResult(null);
            _waypointInFlight = null;
            _waypointCollecting = null;
        }
        if (_waypointInFlight != null || _waypointQueue.Count == 0)
            return;
        _waypointInFlight = _waypointQueue.Dequeue();
        _waypointAskedAt = DateTime.UtcNow;
        _waypointCollecting = null;
        sc.RequestFacilityData(
            DataDefinition.FacilityWaypoint,
            DataRequest.FlightPlanWaypoint,
            _waypointInFlight.Value.Fix,
            _waypointInFlight.Value.Region);
    }

    /// Ask MSFS which airports are around the user aircraft.
    /// EX1 returns only the reality bubble; the plain call returns
    /// every airport in the world (~40k), so prefer EX1 when the
    /// managed wrapper exposes it (reflection: name varies by SDK).
    public void RequestNearbyAirports()
    {
        Enqueue(sc =>
        {
            _airportList.Clear();
            _airportListPackets = 0;
            var method = typeof(SimConnect).GetMethod(
                             "RequestFacilitiesList_EX1")
                         ?? typeof(SimConnect).GetMethod(
                             "RequestFacilitiesListEX1")
                         ?? typeof(SimConnect).GetMethod(
                             "RequestFacilitiesListEx1")
                         ?? typeof(SimConnect).GetMethod(
                             "RequestFacilitiesList");
            if (method == null)
            {
                _logger.LogWarning(
                    "✈ No facilities-list method in SimConnect wrapper");
                return;
            }
            _logger.LogInformation(
                "✈ Auto-detect: asking MSFS for nearby airports ({Method})",
                method.Name);
            method.Invoke(sc, new object[]
            {
                SIMCONNECT_FACILITY_LIST_TYPE.AIRPORT,
                DataRequest.AirportList
            });
        });
    }

    private void OnRecvAirportList(
        SimConnect sender, SIMCONNECT_RECV_AIRPORT_LIST data)
    {
        if (data.dwRequestID != (uint)DataRequest.AirportList) return;
        foreach (var entry in data.rgData)
        {
            // Field casing differs between SDK generations; read by
            // reflection instead of betting the build on one spelling.
            var t = entry.GetType();
            string? ident = (t.GetField("ident") ?? t.GetField("Ident")
                             ?? t.GetField("Icao"))?.GetValue(entry)
                            as string;
            var lat = t.GetField("Latitude")?.GetValue(entry) as double?;
            var lon = t.GetField("Longitude")?.GetValue(entry) as double?;
            if (!string.IsNullOrWhiteSpace(ident) && lat.HasValue
                && lon.HasValue)
                _airportList.Add((ident.Trim(), lat.Value, lon.Value));
        }
        _airportListPackets++;
        if (_airportListPackets >= (int)data.dwOutOf)
        {
            _logger.LogInformation(
                "✈ Auto-detect: {Count} airports from MSFS",
                _airportList.Count);
            AirportListReceived?.Invoke(
                new List<(string, double, double)>(_airportList));
        }
    }

    /// <summary>
    /// Queue work to run on the SimConnect pump thread. This is the only
    /// supported way for other threads to touch SimConnect.
    /// </summary>
    /// Returns false when dropped (queue full). onDropped
    /// also runs if the command is discarded as belonging to
    /// a dead connection generation, so one-shot claims
    /// (data definitions) can roll back instead of wedging.
    public bool Enqueue(Action<SimConnect> command,
        Action? onDropped = null)
    {
        if (_commandQueue.Count > 1000)
        {
            _logger.LogWarning("SimConnect command queue full; dropping command");
            onDropped?.Invoke();
            return false;
        }
        _commandQueue.Enqueue(
            (_connectionGeneration, command, onDropped));
        return true;
    }

    /// <summary>
    /// Direct instance access. Only safe on the pump thread (inside Enqueue
    /// actions and VisualFrame handlers); kept for AircraftManager's
    /// per-frame position writes, which already run there.
    /// </summary>
    internal SimConnect? GetSimConnectInstance() => _connected ? _simConnect : null;

    public SimConnectClient(ILogger<SimConnectClient> logger, string appName)
    {
        _logger = logger;
        _appName = appName;
        _connectionAttempts = 0;
        _openDeadline = DateTime.MinValue;
    }

    public void Start()
    {
        if (_simThread != null)
        {
            _logger.LogWarning("SimConnect thread already running");
            return;
        }

        _running = true;
        _simThread = new Thread(SimConnectThreadProc)
        {
            Name = "SimConnect",
            IsBackground = true
        };
        _simThread.Start();

        _logger.LogInformation("SimConnect thread started");
    }

    public void Stop()
    {
        _running = false;
        _simThread?.Join(TimeSpan.FromSeconds(5));
        _simThread = null;
        _logger.LogInformation("SimConnect thread stopped");
    }

    private void SimConnectThreadProc()
    {
        try
        {
            while (_running)
            {
                try
                {
                    if (_simConnect == null)
                    {
                        if (!TryConnect())
                        {
                            Thread.Sleep(2000);
                            continue;
                        }
                    }

                    // Short wait so queued commands run promptly; the event
                    // still wakes us immediately when SimConnect has data.
                    if (_simConnectEvent.WaitOne(10))
                        _simConnect?.ReceiveMessage();

                    DrainCommandQueue();
                    if (_connected && _simConnect != null)
                    {
                        CheckGroundVehicleTimeouts(_simConnect);
                        CheckPendingCreateTimeouts();
                        CheckJetwayDataTimeouts();
                    }

                    // Surveillance refresh at 1 Hz on this same pump
                    // thread (threading unchanged).
                    if (_connected && _simConnect != null &&
                        DateTime.UtcNow - _lastTrafficRequest >= TimeSpan.FromSeconds(1))
                        RequestTrafficSnapshot();

                    if (!_connected && DateTime.UtcNow > _openDeadline)
                    {
                        _logger.LogWarning("Connection handshake timeout - no OnRecvOpen after 10 seconds");
                        CleanupConnection();
                    }
                }
                catch (COMException ex) when (ex.Message.Contains("0xC00000B0"))
                {
                    _logger.LogWarning("SimConnect disconnected: {Message}", ex.Message);
                    HandleDisconnection();
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error in SimConnect message loop");
                    CleanupConnection();
                    Thread.Sleep(2000);
                }
            }
        }
        finally
        {
            CleanupConnection();
        }
    }

    private void DrainCommandQueue()
    {
        if (!_connected || _simConnect == null) return;

        while (_commandQueue.TryDequeue(out var queued))
        {
            if (queued.Generation != _connectionGeneration)
            {
                queued.OnDropped?.Invoke();
                continue;
            } // queued for a dead session: drop it
            try
            {
                queued.Command(_simConnect);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error executing queued SimConnect command");
            }
        }
    }

    private bool TryConnect()
    {
        try
        {
            _connectionAttempts++;
            _connected = false;
            _simConnectEvent.Reset();
            _openDeadline = DateTime.UtcNow.AddSeconds(10);

            _simConnect = new SimConnect(_appName, IntPtr.Zero, 0, _simConnectEvent, 0);

            _simConnect.OnRecvOpen += OnRecvOpen;
            _simConnect.OnRecvQuit += OnRecvQuit;
            _simConnect.OnRecvException += OnRecvException;
            _simConnect.OnRecvSimobjectData += OnRecvSimobjectData;
            _simConnect.OnRecvAssignedObjectId += OnRecvAssignedObjectId;
            _simConnect.OnRecvFacilityData += OnRecvFacilityData;
            _simConnect.OnRecvFacilityDataEnd += OnRecvFacilityDataEnd;
            _simConnect.OnRecvAirportList += OnRecvAirportList;

            _logger.LogInformation(
                "SimConnect connection attempt #{Attempt} - waiting for OnRecvOpen...",
                _connectionAttempts);
            return true;
        }
        catch (COMException ex)
        {
            // MSFS not running yet (or still in menus). Keep retrying; log
            // sparingly so the log does not fill up while waiting.
            if (_connectionAttempts == 1 || _connectionAttempts % 15 == 0)
            {
                _logger.LogInformation(
                    "SimConnect not available yet (attempt #{Attempt}): {Message}. " +
                    "Waiting for MSFS 2024 with an aircraft loaded...",
                    _connectionAttempts, ex.Message);
            }
            CleanupConnection();
            return false;
        }
    }

    private void RequestTrafficSnapshot()
    {
        if (_simConnect == null) return;
        _lastTrafficRequest = DateTime.UtcNow;
        _simConnect.RequestDataOnSimObjectType(DataRequest.Traffic,
            DataDefinition.Traffic, 50000, SIMCONNECT_SIMOBJECT_TYPE.AIRCRAFT);
    }

    // TRANSPONDER CODE may arrive BCD-packed (0x1200 for squawk 1200)
    // or plain decimal depending on the wrapper/sim build. BCD digits
    // are all 0-7 in hex; a plain decimal squawk rarely is.
    private static int DecodeSquawk(int raw)
    {
        if (raw <= 0) return 0;
        var hex = raw.ToString("X");
        if (hex.Length <= 4 && hex.All(c => c >= '0' && c <= '7') &&
            int.TryParse(hex, out var bcd) && bcd != raw)
            return bcd;
        return raw;
    }

    private void RegisterDataDefinitions()
    {
        if (_simConnect == null) return;

        _simConnect.AddToDataDefinition(DataDefinition.UserPosition, "PLANE LATITUDE", "degrees", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
        _simConnect.AddToDataDefinition(DataDefinition.UserPosition, "PLANE LONGITUDE", "degrees", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
        _simConnect.AddToDataDefinition(DataDefinition.UserPosition, "PLANE ALTITUDE", "meters", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
        _simConnect.AddToDataDefinition(DataDefinition.UserPosition, "PLANE HEADING DEGREES TRUE", "degrees", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
        _simConnect.AddToDataDefinition(DataDefinition.UserPosition, "SIMULATION TIME", "seconds", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
        _simConnect.AddToDataDefinition(DataDefinition.UserPosition, "SIMULATION RATE", "number", SIMCONNECT_DATATYPE.INT32, 0.0f, SimConnect.SIMCONNECT_UNUSED);
        _simConnect.AddToDataDefinition(DataDefinition.UserPosition, "AMBIENT WIND DIRECTION", "degrees", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
        _simConnect.AddToDataDefinition(DataDefinition.UserPosition, "AMBIENT WIND VELOCITY", "knots", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
        _simConnect.AddToDataDefinition(DataDefinition.UserPosition, "AMBIENT TEMPERATURE", "celsius", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
        _simConnect.AddToDataDefinition(DataDefinition.UserPosition, "LOCAL TIME", "seconds", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
        // Environment surveillance (Test 134): QNH, visibility and
        // precipitation from the sim, same 1 Hz request as wind/temp.
        _simConnect.AddToDataDefinition(DataDefinition.UserPosition, "SEA LEVEL PRESSURE", "millibars", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
        _simConnect.AddToDataDefinition(DataDefinition.UserPosition, "AMBIENT VISIBILITY", "meters", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
        _simConnect.AddToDataDefinition(DataDefinition.UserPosition, "AMBIENT PRECIP STATE", "mask", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
        // Test 186 sync: date/Zulu/gust/precip-rate/magvar in the
        // same 1 Hz packet; order must match UserPositionData.
        _simConnect.AddToDataDefinition(DataDefinition.UserPosition, "AMBIENT PRECIP RATE", "millimeters of water", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
        // Test 190: AMBIENT WIND GUST does not exist as a SimVar.
        // Registering it made SimConnect omit the field and shift
        // every later field one slot: gust read ZULU TIME seconds
        // (~42000 "kt"), which poisoned turbulence, windshear,
        // storm suspension and lateral drift (Jon logs 2026-12-26:
        // wind 42442 kt, go-around headwind loss 7116 kt). Gust is
        // now derived in Program from wind-velocity variation.
        _simConnect.AddToDataDefinition(DataDefinition.UserPosition, "ZULU TIME", "seconds", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
        _simConnect.AddToDataDefinition(DataDefinition.UserPosition, "ZULU DAY OF MONTH", "number", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
        _simConnect.AddToDataDefinition(DataDefinition.UserPosition, "ZULU MONTH OF YEAR", "number", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
        _simConnect.AddToDataDefinition(DataDefinition.UserPosition, "ZULU YEAR", "number", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
        _simConnect.AddToDataDefinition(DataDefinition.UserPosition, "LOCAL DAY OF MONTH", "number", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
        _simConnect.AddToDataDefinition(DataDefinition.UserPosition, "LOCAL MONTH OF YEAR", "number", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
        _simConnect.AddToDataDefinition(DataDefinition.UserPosition, "LOCAL YEAR", "number", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
        _simConnect.AddToDataDefinition(DataDefinition.UserPosition, "MAGVAR", "degrees", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
        _simConnect.RegisterDataDefineStruct<UserPositionData>(DataDefinition.UserPosition);
        _simConnect.RequestDataOnSimObject(DataRequest.UserPosition, DataDefinition.UserPosition,
            SimConnect.SIMCONNECT_OBJECT_ID_USER, SIMCONNECT_PERIOD.SECOND,
            SIMCONNECT_DATA_REQUEST_FLAG.DEFAULT, 0, 0, 0);

        // Test 173: GSX Pro public LVars, READ-ONLY, on the USER
        // aircraft only (passenger target/counters, service
        // states, cargo %). Never written: GSX creates/moves its
        // own passengers for Jon's aircraft; TrafficBrain AI
        // aircraft keep their own visible turnaround.
        void GsxField(string name) => _simConnect!.AddToDataDefinition(
            DataDefinition.GsxState, "L:FSDT_GSX_" + name, "number",
            SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
        GsxField("NUMPASSENGERS");
        GsxField("NUMPASSENGERS_BOARDING");
        GsxField("NUMPASSENGERS_DEBOARDING");
        GsxField("NUMPASSENGERS_BOARDING_TOTAL");
        GsxField("NUMPASSENGERS_DEBOARDING_TOTAL");
        GsxField("DEBOARDING_STATE");
        GsxField("CATERING_STATE");
        GsxField("REFUELING_STATE");
        GsxField("BOARDING_STATE");
        GsxField("DEPARTURE_STATE");
        GsxField("DEICING_STATE");
        GsxField("BOARDING_CARGO");
        GsxField("DEBOARDING_CARGO");
        GsxField("BOARDING_CARGO_PERCENT");
        GsxField("DEBOARDING_CARGO_PERCENT");
        _simConnect.RegisterDataDefineStruct<GsxStateData>(DataDefinition.GsxState);
        _simConnect.RequestDataOnSimObject(DataRequest.GsxState,
            DataDefinition.GsxState, SimConnect.SIMCONNECT_OBJECT_ID_USER,
            SIMCONNECT_PERIOD.SECOND, SIMCONNECT_DATA_REQUEST_FLAG.DEFAULT,
            0, 0, 0);

        // Frame tick: the heartbeat for kinematic updates.
        _simConnect.AddToDataDefinition(DataDefinition.FrameTick, "SIMULATION TIME", "seconds",
            SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
        _simConnect.RegisterDataDefineStruct<FrameTickData>(DataDefinition.FrameTick);
        _simConnect.RequestDataOnSimObject(DataRequest.FrameTick, DataDefinition.FrameTick,
            SimConnect.SIMCONNECT_OBJECT_ID_USER, SIMCONNECT_PERIOD.VISUAL_FRAME,
            SIMCONNECT_DATA_REQUEST_FLAG.DEFAULT, 0, 0, 0);

        // Object info: how high the sim rests an AI object on its gear.
        _simConnect.AddToDataDefinition(DataDefinition.ObjectInfo, "PLANE ALTITUDE", "feet", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
        _simConnect.AddToDataDefinition(DataDefinition.ObjectInfo, "GROUND ALTITUDE", "feet", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
        _simConnect.AddToDataDefinition(DataDefinition.ObjectInfo, "STATIC CG TO GROUND", "feet", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
        _simConnect.AddToDataDefinition(DataDefinition.ObjectInfo, "SIM ON GROUND", "bool", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
        _simConnect.RegisterDataDefineStruct<ObjectInfoData>(DataDefinition.ObjectInfo);

        // Test 204: helper position by ObjectId (see enum).
        _simConnect.AddToDataDefinition(DataDefinition.JetwayHelperPosition, "PLANE LATITUDE", "degrees", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
        _simConnect.AddToDataDefinition(DataDefinition.JetwayHelperPosition, "PLANE LONGITUDE", "degrees", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
        _simConnect.RegisterDataDefineStruct<JetwayHelperPositionData>(DataDefinition.JetwayHelperPosition);

        // All sim traffic within 50 km (yellow dots + surveillance).
        // Field order must match TrafficData. RequestDataOnSimObjectType
        // answers once per object, so the pump re-asks every second.
        void TrafficField(string name, string units, SIMCONNECT_DATATYPE type) =>
            _simConnect!.AddToDataDefinition(DataDefinition.Traffic, name, units,
                type, 0.0f, SimConnect.SIMCONNECT_UNUSED);
        TrafficField("PLANE LATITUDE", "degrees", SIMCONNECT_DATATYPE.FLOAT64);
        TrafficField("PLANE LONGITUDE", "degrees", SIMCONNECT_DATATYPE.FLOAT64);
        TrafficField("PLANE ALTITUDE", "feet", SIMCONNECT_DATATYPE.FLOAT64);
        TrafficField("GROUND VELOCITY", "knots", SIMCONNECT_DATATYPE.FLOAT64);
        TrafficField("AIRSPEED INDICATED", "knots", SIMCONNECT_DATATYPE.FLOAT64);
        TrafficField("PLANE HEADING DEGREES TRUE", "degrees", SIMCONNECT_DATATYPE.FLOAT64);
        TrafficField("VERTICAL SPEED", "feet per minute", SIMCONNECT_DATATYPE.FLOAT64);
        TrafficField("SIM ON GROUND", "bool", SIMCONNECT_DATATYPE.FLOAT64);
        TrafficField("TRANSPONDER CODE:1", "number", SIMCONNECT_DATATYPE.INT32);
        TrafficField("ATC ID", null!, SIMCONNECT_DATATYPE.STRING64);
        TrafficField("TITLE", null!, SIMCONNECT_DATATYPE.STRING256);
        _simConnect.RegisterDataDefineStruct<TrafficData>(DataDefinition.Traffic);
        RequestTrafficSnapshot();

        // Facility Data definition: airport with nested runways.
        foreach (var field in new[]
                 {
                     "OPEN AIRPORT", "NAME64", "LATITUDE", "LONGITUDE", "ALTITUDE",
                     "N_RUNWAYS", "N_TAXI_POINTS", "N_TAXI_PARKINGS",
                     "N_TAXI_PATHS", "N_TAXI_NAMES", "N_JETWAYS",
                     "OPEN RUNWAY", "LATITUDE", "LONGITUDE", "HEADING", "LENGTH", "WIDTH",
                     "ALTITUDE", "SLOPE", "TRUE_SLOPE",
                     "PRIMARY_NUMBER", "PRIMARY_DESIGNATOR",
                     "SECONDARY_NUMBER", "SECONDARY_DESIGNATOR",
                     "CLOSE RUNWAY",
                     "OPEN TAXI_POINT", "TYPE", "ORIENTATION",
                     "BIAS_X", "BIAS_Z", "CLOSE TAXI_POINT",
                     "OPEN TAXI_PATH", "TYPE", "WIDTH", "RUNWAY_NUMBER",
                     "RUNWAY_DESIGNATOR", "START", "END", "NAME_INDEX",
                     "CLOSE TAXI_PATH",
                     "OPEN TAXI_PARKING", "TYPE", "NAME", "SUFFIX",
                     "NUMBER", "HEADING", "RADIUS", "BIAS_X", "BIAS_Z",
                     "N_AIRLINES",
                     "OPEN AIRLINE", "NAME", "CLOSE AIRLINE",
                     "CLOSE TAXI_PARKING",
                     "OPEN TAXI_NAME", "NAME", "CLOSE TAXI_NAME",
                     "OPEN JETWAY", "PARKING_GATE",
                     "PARKING_SUFFIX", "PARKING_SPOT",
                     "CLOSE JETWAY",
                     "OPEN DEPARTURE", "NAME", "N_RUNWAY_TRANSITIONS",
                     "N_ENROUTE_TRANSITIONS", "N_APPROACH_LEGS",
                     "OPEN RUNWAY_TRANSITION", "RUNWAY_NUMBER",
                     "RUNWAY_DESIGNATOR", "N_APPROACH_LEGS",
                     "OPEN APPROACH_LEG", "FIX_ICAO", "FIX_LATITUDE",
                     "FIX_LONGITUDE", "FLY_OVER",
                     "APPROACH_ALT_DESC", "ALTITUDE1", "ALTITUDE2",
                     "SPEED_LIMIT", "APPROACH_SPEED_DESC",
                     "CLOSE APPROACH_LEG",
                     "CLOSE RUNWAY_TRANSITION",
                     "OPEN ENROUTE_TRANSITION", "NAME", "N_APPROACH_LEGS",
                     "OPEN APPROACH_LEG", "FIX_ICAO", "FIX_LATITUDE",
                     "FIX_LONGITUDE", "FLY_OVER",
                     "APPROACH_ALT_DESC", "ALTITUDE1", "ALTITUDE2",
                     "SPEED_LIMIT", "APPROACH_SPEED_DESC",
                     "CLOSE APPROACH_LEG",
                     "CLOSE ENROUTE_TRANSITION",
                     "OPEN APPROACH_LEG", "FIX_ICAO", "FIX_LATITUDE",
                     "FIX_LONGITUDE", "FLY_OVER",
                     "APPROACH_ALT_DESC", "ALTITUDE1", "ALTITUDE2",
                     "SPEED_LIMIT", "APPROACH_SPEED_DESC",
                     "CLOSE APPROACH_LEG",
                     "CLOSE DEPARTURE",
                     "OPEN ARRIVAL", "NAME", "N_RUNWAY_TRANSITIONS",
                     "N_ENROUTE_TRANSITIONS", "N_APPROACH_LEGS",
                     "OPEN RUNWAY_TRANSITION", "RUNWAY_NUMBER",
                     "RUNWAY_DESIGNATOR", "N_APPROACH_LEGS",
                     "OPEN APPROACH_LEG", "FIX_ICAO", "FIX_LATITUDE",
                     "FIX_LONGITUDE", "FLY_OVER",
                     "APPROACH_ALT_DESC", "ALTITUDE1", "ALTITUDE2",
                     "SPEED_LIMIT", "APPROACH_SPEED_DESC",
                     "CLOSE APPROACH_LEG",
                     "CLOSE RUNWAY_TRANSITION",
                     "OPEN ENROUTE_TRANSITION", "NAME", "N_APPROACH_LEGS",
                     "OPEN APPROACH_LEG", "FIX_ICAO", "FIX_LATITUDE",
                     "FIX_LONGITUDE", "FLY_OVER",
                     "APPROACH_ALT_DESC", "ALTITUDE1", "ALTITUDE2",
                     "SPEED_LIMIT", "APPROACH_SPEED_DESC",
                     "CLOSE APPROACH_LEG",
                     "CLOSE ENROUTE_TRANSITION",
                     "OPEN APPROACH_LEG", "FIX_ICAO", "FIX_LATITUDE",
                     "FIX_LONGITUDE", "FLY_OVER",
                     "APPROACH_ALT_DESC", "ALTITUDE1", "ALTITUDE2",
                     "SPEED_LIMIT", "APPROACH_SPEED_DESC",
                     "CLOSE APPROACH_LEG",
                     "CLOSE ARRIVAL",
                     "OPEN APPROACH", "TYPE", "SUFFIX", "RUNWAY_NUMBER",
                     "RUNWAY_DESIGNATOR", "FAF_ICAO", "FAF_ALTITUDE",
                     "N_FINAL_APPROACH_LEGS", "N_MISSED_APPROACH_LEGS",
                     "OPEN FINAL_APPROACH_LEG", "FIX_ICAO",
                     "FIX_LATITUDE", "FIX_LONGITUDE", "FLY_OVER",
                     "APPROACH_ALT_DESC", "ALTITUDE1", "ALTITUDE2",
                     "SPEED_LIMIT", "APPROACH_SPEED_DESC",
                     "CLOSE FINAL_APPROACH_LEG",
                     "OPEN MISSED_APPROACH_LEG", "FIX_ICAO",
                     "FIX_LATITUDE", "FIX_LONGITUDE", "FLY_OVER",
                     "APPROACH_ALT_DESC", "ALTITUDE1", "ALTITUDE2",
                     "SPEED_LIMIT", "APPROACH_SPEED_DESC",
                     "CLOSE MISSED_APPROACH_LEG",
                     "CLOSE APPROACH",
                     "CLOSE AIRPORT"
                 })
            _simConnect.AddToFacilityDefinition(
                DataDefinition.FacilityAirport, field);
        _simConnect.RegisterFacilityDataDefineStruct<FacilityAirportData>(
            SIMCONNECT_FACILITY_DATA_TYPE.AIRPORT);
        _simConnect.RegisterFacilityDataDefineStruct<FacilityRunwayData>(
            SIMCONNECT_FACILITY_DATA_TYPE.RUNWAY);
        _simConnect.RegisterFacilityDataDefineStruct<FacilityTaxiPointData>(
            SIMCONNECT_FACILITY_DATA_TYPE.TAXI_POINT);
        _simConnect.RegisterFacilityDataDefineStruct<FacilityTaxiPathData>(
            SIMCONNECT_FACILITY_DATA_TYPE.TAXI_PATH);
        _simConnect.RegisterFacilityDataDefineStruct<FacilityTaxiParkingData>(
            SIMCONNECT_FACILITY_DATA_TYPE.TAXI_PARKING);
        _simConnect.RegisterFacilityDataDefineStruct<FacilityTaxiNameData>(
            SIMCONNECT_FACILITY_DATA_TYPE.TAXI_NAME);
        _simConnect.RegisterFacilityDataDefineStruct<FacilityJetwayData>(
            SIMCONNECT_FACILITY_DATA_TYPE.JETWAY);
        _simConnect.RegisterFacilityDataDefineStruct<FacilityProcedureData>(
            SIMCONNECT_FACILITY_DATA_TYPE.DEPARTURE);
        _simConnect.RegisterFacilityDataDefineStruct<FacilityProcedureData>(
            SIMCONNECT_FACILITY_DATA_TYPE.ARRIVAL);
        _simConnect.RegisterFacilityDataDefineStruct<FacilityLegData>(
            SIMCONNECT_FACILITY_DATA_TYPE.APPROACH_LEG);
        _simConnect.RegisterFacilityDataDefineStruct<FacilityRunwayTransitionData>(
            SIMCONNECT_FACILITY_DATA_TYPE.RUNWAY_TRANSITION);
        _simConnect.RegisterFacilityDataDefineStruct<FacilityEnrouteTransitionData>(
            SIMCONNECT_FACILITY_DATA_TYPE.ENROUTE_TRANSITION);
        _simConnect.RegisterFacilityDataDefineStruct<FacilityApproachData>(
            SIMCONNECT_FACILITY_DATA_TYPE.APPROACH);
        _simConnect.RegisterFacilityDataDefineStruct<FacilityLegData>(
            SIMCONNECT_FACILITY_DATA_TYPE.FINAL_APPROACH_LEG);
        _simConnect.RegisterFacilityDataDefineStruct<FacilityLegData>(
            SIMCONNECT_FACILITY_DATA_TYPE.MISSED_APPROACH_LEG);
        // Test 193 waypoint + airway routes.
        foreach (var field in new[]
                 {
                     "OPEN WAYPOINT", "LATITUDE", "LONGITUDE",
                     "ALTITUDE", "TYPE", "MAGVAR", "N_ROUTES",
                     "ICAO", "REGION", "IS_TERMINAL_WPT",
                     "OPEN ROUTE", "NAME", "TYPE",
                     "NEXT_ICAO", "NEXT_REGION", "NEXT_TYPE",
                     "NEXT_LATITUDE", "NEXT_LONGITUDE",
                     "NEXT_ALTITUDE",
                     "PREV_ICAO", "PREV_REGION", "PREV_TYPE",
                     "PREV_LATITUDE", "PREV_LONGITUDE",
                     "PREV_ALTITUDE",
                     "CLOSE ROUTE", "CLOSE WAYPOINT"
                 })
            _simConnect.AddToFacilityDefinition(
                DataDefinition.FacilityWaypoint, field);
        _simConnect.RegisterFacilityDataDefineStruct<FacilityWaypointData>(
            SIMCONNECT_FACILITY_DATA_TYPE.WAYPOINT);
        _simConnect.RegisterFacilityDataDefineStruct<FacilityRouteData>(
            SIMCONNECT_FACILITY_DATA_TYPE.ROUTE);

        _logger.LogInformation("Data definitions registered + user position and visual-frame tick requested");
    }

    private void OnRecvOpen(SimConnect sender, SIMCONNECT_RECV_OPEN data)
    {
        // New session, new generation BEFORE Connected handlers
        // enqueue re-registration/layout requests, so those run
        // and anything queued while disconnected does not.
        _connectionGeneration++;
        _connected = true;
        _connectionAttempts = 0;
        _logger.LogInformation("Connected to {SimName} v{Major}.{Minor}.{Build}",
            data.szApplicationName, data.dwApplicationVersionMajor,
            data.dwApplicationVersionMinor, data.dwApplicationBuildMajor);
        RegisterDataDefinitions();
        OnJetwayDataConnected(sender);
        Connected?.Invoke(this, EventArgs.Empty);
    }

    private void OnRecvQuit(SimConnect sender, SIMCONNECT_RECV data)
    {
        _logger.LogInformation("Sim quit signal received");
        HandleDisconnection();
    }

    // ---- P0-2: CREATE_OBJECT_FAILED attribution by SendID ----
    // SIMCONNECT_RECV_EXCEPTION.dwSendID is the id of the PACKET
    // that failed, not the request id. The only way to map it to
    // a create is SimConnect_GetLastSentPacketID read immediately
    // after the create call, on the same (pump) thread: every
    // create in TrafficBrain is issued there, so nothing can send
    // in between. The managed wrapper exposes it since SDK
    // 0.20.5; reflection (same pattern as the facilities list)
    // keeps the build working on older wrappers, where the
    // fallback below applies instead.
    private sealed class PendingCreate
    {
        public required uint RequestId;
        public required string Description;
        public required Action OnFailed;
        public DateTime AskedAtUtc = DateTime.UtcNow;
        // 0 = the owner has its own per-title timeout (ground
        // vehicles, tug); >0 = sweep fires OnFailed after this
        // many seconds unanswered (aircraft, fire trucks).
        public double TimeoutSeconds;
    }
    private readonly List<PendingCreate> _pendingCreates = new();
    private readonly Dictionary<uint, PendingCreate>
        _pendingCreatesBySendId = new();
    private System.Reflection.MethodInfo? _getLastSentPacketId;
    private bool _getLastSentPacketIdLookedUp;
    private bool _sendIdUnavailableLogged;

    private uint? LastSentPacketId(SimConnect sc)
    {
        try
        {
            if (!_getLastSentPacketIdLookedUp)
            {
                _getLastSentPacketIdLookedUp = true;
                _getLastSentPacketId = typeof(SimConnect)
                    .GetMethods()
                    .FirstOrDefault(m =>
                        m.Name == "GetLastSentPacketID" &&
                        m.GetParameters().Length <= 1);
                if (_getLastSentPacketId == null &&
                    !_sendIdUnavailableLogged)
                {
                    _sendIdUnavailableLogged = true;
                    _logger.LogWarning(
                        "SimConnect wrapper has no " +
                        "GetLastSentPacketID (SDK < 0.20.5): " +
                        "CREATE_OBJECT_FAILED attribution falls " +
                        "back to single-pending + timeouts");
                }
            }
            if (_getLastSentPacketId == null) return null;
            if (_getLastSentPacketId.GetParameters().Length == 1)
            {
                var args = new object[] { 0u };
                _getLastSentPacketId.Invoke(sc, args);
                return args[0] is uint id && id != 0 ? id : null;
            }
            var ret = _getLastSentPacketId.Invoke(sc, null);
            return ret is uint rid && rid != 0 ? rid : null;
        }
        catch (Exception ex)
        {
            if (!_sendIdUnavailableLogged)
            {
                _sendIdUnavailableLogged = true;
                _logger.LogWarning(ex,
                    "GetLastSentPacketID failed; CREATE_OBJECT_" +
                    "FAILED attribution falls back to " +
                    "single-pending + timeouts");
            }
            return null;
        }
    }

    /// Test 195: attribute a SetDataOnSimObject just issued on
    /// the pump thread, so INVALID_DATA_SIZE/DATA_ERROR names
    /// the exact definition instead of a bare Index=5. Call
    /// immediately after the write, same thread.
    private readonly Dictionary<string, int> _poseSample = new();
    public void NotePoseWrite(SimConnect sc, string what)
    {
        // Sample 1/60 per definition: attribution without a
        // reflection invoke per aircraft per frame (stutter).
        var n = _poseSample.TryGetValue(what, out var c)
            ? c + 1 : 1;
        _poseSample[what] = n;
        if (n % 60 != 1) return;
        var id = LastSentPacketId(sc);
        if (!id.HasValue) return;
        _poseWrites[id.Value] = what;
        _poseOrder.Enqueue(id.Value);
        while (_poseOrder.Count > 4000)
            _poseWrites.Remove(_poseOrder.Dequeue());
    }

    /// Register a create just issued on the pump thread so its
    /// CREATE_OBJECT_FAILED (or its timeout) reaches exactly the
    /// owner that asked: this aircraft, this vehicle, this tug,
    /// this truck slot -- never whoever happens to be oldest or
    /// selected. Call immediately after the AICreate* call.
    public void TrackPendingCreate(SimConnect sc, uint requestId,
        string description, Action onFailed,
        double timeoutSeconds = 15)
    {
        var pending = new PendingCreate
        {
            RequestId = requestId,
            Description = description,
            OnFailed = onFailed,
            TimeoutSeconds = timeoutSeconds
        };
        _pendingCreates.Add(pending);
        var sendId = LastSentPacketId(sc);
        if (sendId.HasValue)
            _pendingCreatesBySendId[sendId.Value] = pending;
    }

    private void ForgetPendingCreate(PendingCreate pending)
    {
        _pendingCreates.Remove(pending);
        foreach (var sendId in _pendingCreatesBySendId
                     .Where(kv => kv.Value == pending)
                     .Select(kv => kv.Key).ToList())
            _pendingCreatesBySendId.Remove(sendId);
    }

    private void AttributeCreateFailure(SimConnect sender,
        uint sendId)
    {
        // Exact packet match: the owner that asked retries its
        // next candidate; nobody else burns a title.
        if (sendId != 0 &&
            _pendingCreatesBySendId.TryGetValue(sendId,
                out var exact))
        {
            ForgetPendingCreate(exact);
            _logger.LogWarning(
                "CREATE_OBJECT_FAILED: {What} (SendID={SendID})",
                exact.Description, sendId);
            exact.OnFailed();
            return;
        }
        // No reliable correlation (UNKNOWN_SENDID=0, old wrapper,
        // or a create already timed out and retried): only charge
        // it when exactly ONE create is outstanding, where the
        // attribution is unambiguous. With several outstanding,
        // charging by order is how an aircraft title used to burn
        // Cobus candidates; instead nobody is charged and each
        // owner's own timeout advances it (vehicles 12 s/title,
        // tug 8 s/title, aircraft/trucks swept below).
        if (_pendingCreates.Count == 1)
        {
            var only = _pendingCreates[0];
            ForgetPendingCreate(only);
            _logger.LogWarning(
                "CREATE_OBJECT_FAILED: {What} (SendID={SendID}, " +
                "only pending create)", only.Description, sendId);
            only.OnFailed();
            return;
        }
        _logger.LogWarning(
            "CREATE_OBJECT_FAILED unattributed (SendID={SendID}, " +
            "{Count} creates pending: {Pending}); no candidate " +
            "burned, per-owner timeouts will advance them",
            sendId, _pendingCreates.Count,
            string.Join(", ",
                _pendingCreates.Select(p => p.Description)));
    }

    /// Aircraft and fire-truck creates have no other timeout: a
    /// create the sim never answers (or whose failure could not
    /// be attributed) must still retry/give up instead of leaving
    /// the aircraft NotSpawned with its stand reserved forever.
    /// Pump thread, 1 Hz gate inside.
    private DateTime _lastPendingCreateCheckUtc = DateTime.MinValue;
    private void CheckPendingCreateTimeouts()
    {
        var now = DateTime.UtcNow;
        if ((now - _lastPendingCreateCheckUtc).TotalSeconds < 1)
            return;
        _lastPendingCreateCheckUtc = now;
        foreach (var pending in _pendingCreates.ToList())
        {
            if (pending.TimeoutSeconds <= 0 ||
                (now - pending.AskedAtUtc).TotalSeconds <
                    pending.TimeoutSeconds)
                continue;
            ForgetPendingCreate(pending);
            _logger.LogWarning(
                "Create timeout: {What} unanswered for {Secs:F0} s; " +
                "treating as failed", pending.Description,
                pending.TimeoutSeconds);
            pending.OnFailed();
        }
    }

    private void FailGroundVehicleCreate(SimConnect sender,
        GroundVehicleState v, int askedTitle)
    {
        // A failure for a title already superseded by the 12 s
        // timeout retry is consumed here, never charged to the
        // retry (which would skip its good first title).
        if (v.TitleIndex != askedTitle || !v.AwaitingCreate)
            return;
        v.AwaitingCreate = false;
        _gvPending.Remove(v);
        if (!v.Cancelled &&
            _groundVehicles.TryGetValue(v.Key, out var cur) &&
            cur == v)
        {
            v.TitleIndex++;
            CreateGroundVehicleLocked(sender, v);
        }
        // Tombstone: consumed, not retried, not orphaned.
    }

    private void FailTugCreate(SimConnect sender, string key,
        TugState tug, int askedTitle)
    {
        if (tug.ObjectId != 0 || tug.Failed ||
            tug.TitleIndex != askedTitle ||
            !_tugs.TryGetValue(key, out var current) ||
            current != tug)
            return; // superseded by timeout retry or re-dispatch
        if (tug.TitleIndex + 1 < tug.Titles.Length)
        {
            tug.TitleIndex++;
            CreateTugLocked(sender, key, tug);
        }
        else
        {
            tug.Failed = true;
            _logger.LogError(
                        "🚜 No tug title in this sim " +
                        "(GSX/native exhausted); pushback blocked " +
                        "for {Key}, no invisible tug", key);
        }
    }

    // Test 209 LAB: SendID -> accion de laboratorio, para
    // que una excepcion nombre el brazo que la provoco en
    // vez de un Index suelto. Fase2 F-02: guarda tambien
    // ObjectId/brazo/seq para que una excepcion del plan
    // LAB-C invalide su vigilancia en el propio log.
    // Fase2 F-08: registra TODOS los ToggleJetway de
    // produccion, no decenas: se poda FIFO a 512 y se
    // limpia en CleanupConnection y al cambiar de
    // aeropuerto (un SendID reutilizado tras reconexion no
    // puede correlacionar una excepcion ajena).
    private readonly Dictionary<uint, (string What,
        uint ObjectId, string Arm, int Seq)> _labSendIds =
        new();
    private readonly Queue<uint> _labSendIdOrder = new();

    private void RegisterLabSendId(uint sendId, string what,
        uint objectId = 0, string arm = "", int seq = 0)
    {
        if (!_labSendIds.ContainsKey(sendId))
            _labSendIdOrder.Enqueue(sendId);
        _labSendIds[sendId] = (what, objectId, arm, seq);
        while (_labSendIds.Count > 512 &&
               _labSendIdOrder.Count > 0)
            _labSendIds.Remove(_labSendIdOrder.Dequeue());
    }

    private void ClearLabSendIds()
    {
        _labSendIds.Clear();
        _labSendIdOrder.Clear();
    }
    private readonly Dictionary<uint, int>
        _labFacilityTypeCounts = new();
    private DateTime _lastExceptionLog = DateTime.MinValue;
    private int _suppressedExceptions;
    private void OnRecvException(SimConnect sender, SIMCONNECT_RECV_EXCEPTION data)
    {
        // Fase 2: JETWAY_DATA (38) is named/correlated here,
        // never left as a bare number in the generic log.
        if (TryHandleJetwayDataException(data)) return;
        var exceptionName = ((SIMCONNECT_EXCEPTION)data.dwException).ToString();
        var poseMapped = _poseWrites.Remove(data.dwSendID,
            out var poseWhat);
        if (poseMapped && exceptionName is "DATA_ERROR" or
                "INVALID_DATA_SIZE")
        {
            var key = poseWhat + " index=" + data.dwIndex;
            if (_reportedPoseErrors.Add(key))
                _logger.LogError(
                    "🧭 RECHAZADO pose {Exception}: {Pose}. " +
                    "Index se conserva literal del SDK para aislar " +
                    "la definición de posición del probe de animación.",
                    exceptionName, key);
        }
        // Audit 137: surveillance re-asks every second, so one bad
        // field would otherwise flood the log per object per
        // second (the DATA_ERROR lesson). Log at most 1 per 10 s
        // and count what was suppressed.
        if (!(poseMapped && exceptionName is "DATA_ERROR" or
                "INVALID_DATA_SIZE") &&
            DateTime.UtcNow - _lastExceptionLog >= TimeSpan.FromSeconds(10))
        {
            _logger.LogWarning(
                "SimConnect exception: {Exception} (SendID={SendID}, Index={Index})" +
                (_suppressedExceptions > 0
                    ? $" (+{_suppressedExceptions} suppressed in last 10 s)"
                    : ""),
                exceptionName, data.dwSendID, data.dwIndex);
            _lastExceptionLog = DateTime.UtcNow;
            _suppressedExceptions = 0;
        }
        else if (!(poseMapped && exceptionName is "DATA_ERROR" or
                "INVALID_DATA_SIZE"))
            _suppressedExceptions++;
        if (_probeWrites.TryGetValue(data.dwSendID,
                out var probeWhat))
        {
            _probeWrites.Remove(data.dwSendID);
            var rejectedKey = probeWhat.Title + "|" +
                probeWhat.SimVar;
            if (_channelRejected.Add(rejectedKey))
            {
                foreach (var state in _groundVehicles.Values)
                    for (var i = 0; i < state.Channels.Length; i++)
                        if (string.Equals(
                                ChannelKey(state,
                                    state.Channels[i].SimVar),
                                rejectedKey,
                                StringComparison.OrdinalIgnoreCase))
                        {
                            if (i < state.ChannelStowed.Length)
                                state.ChannelStowed[i] = true;
                            if (i < state.ChannelDeployed.Length)
                                state.ChannelDeployed[i] = true;
                        }
                _logger.LogWarning(
                    "🧪 RECHAZADO canal {Var} title={Title} " +
                    "({Exception}): {What}; solo este título/variable " +
                    "queda en pose estática durante esta sesión",
                    probeWhat.SimVar, probeWhat.Title,
                    exceptionName, probeWhat.Details);
            }
        }
        if (_labSendIds.Remove(data.dwSendID, out var labSend))
        {
            _logger.LogWarning(
                "🧪 LAB excepcion correlacionada: {What} -> " +
                "{Exception} (SendID={SendID}, Index={Index})",
                labSend.What, exceptionName, data.dwSendID,
                data.dwIndex);
            // Fase2 F-02: si la excepcion es del plan LAB-C,
            // la vigilancia queda invalidada aqui mismo: no
            // cerrara COMPLETA (y si ya cerro, ese COMPLETA
            // queda anulado a posteriori en el log). Se
            // sigue polleando con abort por si acaso.
            if (labSend.Arm == "flightplan" &&
                _jetwayHelpers.TryGetValue(labSend.ObjectId,
                    out var labHelper) &&
                labHelper.LabArm == "flightplan" &&
                labHelper.LabSeq == labSend.Seq &&
                !labHelper.LabWatchInvalidated)
            {
                var yaCerro = labHelper.LabWatchClosed;
                labHelper.LabWatchInvalidated = true;
                _logger.LogWarning(
                    "🧪 LAB-C#{Seq} vigilancia INVALIDADA por " +
                    "excepcion correlacionada ({Exception}): " +
                    "{Cierre} El brazo no vale como positivo; " +
                    "revisar el plan/destino antes de " +
                    "descartar el mecanismo.",
                    labSend.Seq, exceptionName,
                    yaCerro
                        ? "el COMPLETA anterior queda ANULADO."
                        : "no habra COMPLETA.");
            }
        }
        if (exceptionName.Contains("CREATE_OBJECT_FAILED"))
            AttributeCreateFailure(sender, data.dwSendID);
        ExceptionReceived?.Invoke(this, exceptionName);
    }

    private void OnRecvAssignedObjectId(SimConnect sender, SIMCONNECT_RECV_ASSIGNED_OBJECT_ID data)
    {
        _logger.LogDebug("Object assigned: ID={ObjectId}, RequestID={RequestId}",
            data.dwObjectID, data.dwRequestID);
        // The create was answered: it can no longer fail.
        var answered = _pendingCreates.FirstOrDefault(
            p => p.RequestId == data.dwRequestID);
        if (answered != null) ForgetPendingCreate(answered);
        if (TryJetwayHelperAssigned(data.dwRequestID,
                data.dwObjectID))
            return;
        // Fire trucks are not aircraft: keep their ids for removal
        // on re-dispatch and never report them as aircraft spawns.
        if (data.dwRequestID is >= 1900 and <= 1903)
        {
            var idx = (int)data.dwRequestID - 1900;
            _fireTruckObjectIds[idx] = data.dwObjectID;
            if (idx < _fireTrucks.Count)
                _fireTrucks[idx].ObjectId = data.dwObjectID;
            // Take over like the aircraft: release + freeze, or
            // the sim AI holds it parked and our writes snap back.
            sender.AIReleaseControl(data.dwObjectID,
                (DataRequest)1906);
            foreach (var ev in new[]
                     {
                         TruckEvent.FreezeLatLon, TruckEvent.FreezeAlt,
                         TruckEvent.FreezeAtt
                     })
                sender.TransmitClientEvent(data.dwObjectID, ev,
                    1, TruckGroup.Highest,
                    SIMCONNECT_EVENT_FLAG.GROUPID_IS_PRIORITY);
            return;
        }
        if (_gvRequestStates.TryGetValue(data.dwRequestID,
                out var gv))
        {
            _gvRequestStates.Remove(data.dwRequestID);
            _gvPending.Remove(gv);
            var current = !gv.Cancelled &&
                _groundVehicles.TryGetValue(gv.Key, out var cur) &&
                cur == gv;
            if (!current ||
                (gv.ObjectId != 0 &&
                 gv.ObjectId != data.dwObjectID))
            {
                // Tombstone (removed while creating), a
                // superseded respawn, or the duplicate from a
                // timeout retry: remove the extra object now,
                // never leave it frozen on the apron.
                sender.AIRemoveObject(data.dwObjectID,
                    (DataRequest)2195);
                return;
            }
            gv.AwaitingCreate = false;
            gv.ObjectId = data.dwObjectID;
            var model = GroundVehicleCatalog.Shared.ModelFor(
                gv.Titles[Math.Min(gv.TitleIndex,
                    gv.Titles.Length - 1)]);
            gv.Channels = model?.Channels ??
                Array.Empty<GroundAnimChannel>();
            gv.LastFrame = Enumerable.Repeat(-9999.0,
                gv.Channels.Length).ToArray();
            gv.ChannelFrame = gv.Channels
                .Select(c => c.Initial).ToArray();
            gv.ChannelSegment = Enumerable.Repeat("",
                gv.Channels.Length).ToArray();
            gv.ChannelTarget = gv.Channels
                .Select(c => c.Initial).ToArray();
            gv.ChannelEntry =
                new bool[gv.Channels.Length];
            gv.ChannelStowed = Enumerable.Repeat(true,
                gv.Channels.Length).ToArray();
            gv.ChannelDeployed = gv.Channels
                .Select(c => !c.Segments.Any(x => !x.Loop))
                .ToArray();
            gv.LastChannelUtc = DateTime.MinValue;
            if (gv.Channels.Length > 0)
                _logger.LogInformation(
                    "🧰 {Key} canales GSX: {Vars}", gv.Key,
                    string.Join(", ", gv.Channels.Select(c =>
                        c.Name + "=" + c.SimVar + "@" +
                        c.Initial)));
            // Companions Couatl would spawn: fuel trailer
            // and attach_object driver, glued/articulated.
            if (model?.TrailerTitle is { } trailer)
            {
                var ck = gv.Key + "-trailer";
                var trailerModel = GroundVehicleCatalog
                    .Shared.ModelFor(trailer);
                gv.Companions.Add(new CompanionState
                {
                    Key = ck, Trailer = true,
                    Heading = gv.HeadingDeg,
                    HitchBackM = model.TowOffsetBackM ?? 3.0,
                    DrawbarM = (trailerModel?
                        .TowOffsetFrontM ?? 1.5) + 2.0
                });
                SpawnGroundVehicle(ck, new[] { trailer },
                    gv.Lat, gv.Lon, gv.AltFt, gv.HeadingDeg);
            }
            if (model?.AttachTitle is { } attachTitle)
            {
                var ck = gv.Key + "-driver";
                gv.Companions.Add(new CompanionState
                {
                    Key = ck, Xyz = model.AttachXyz,
                    Heading = gv.HeadingDeg
                });
                SpawnGroundVehicle(ck, new[] { attachTitle },
                    gv.Lat, gv.Lon, gv.AltFt, gv.HeadingDeg);
            }
            // Hydrant operator (fuelman= in sim.cfg) is a
            // separate piece from the attach helper.
            if (model?.FuelmanTitle is { } fuelman &&
                !gv.Companions.Any(c =>
                    c.Key == gv.Key + "-fuelman"))
            {
                var ck = gv.Key + "-fuelman";
                gv.Companions.Add(new CompanionState
                {
                    Key = ck, Xyz = new double[] { 0, 0, 0 },
                    Heading = gv.HeadingDeg
                });
                SpawnGroundVehicle(ck, new[] { fuelman },
                    gv.Lat, gv.Lon, gv.AltFt, gv.HeadingDeg);
            }
            // GPU assembly: GPUWagon + towbar + tractor,
            // three independent objects articulated at the
            // hitch (Jon: camión + generador conjunto).
            if (model?.CouatlType != null &&
                model.CouatlType.Equals("GPUWagon",
                    StringComparison.OrdinalIgnoreCase) &&
                !gv.Companions.Any(c => c.Lead))
            {
                var towbar = model.Title + "_towbar";
                if (GroundVehicleCatalog.Shared
                        .ModelFor(towbar) != null)
                {
                    var ck = gv.Key + "-towbar";
                    gv.Companions.Add(new CompanionState
                    {
                        Key = ck, Lead = true,
                        Heading = gv.HeadingDeg,
                        HitchBackM =
                            model.TowOffsetFrontM ?? 1.1,
                        DrawbarM = 1.2
                    });
                    SpawnGroundVehicle(ck,
                        new[] { towbar }, gv.Lat, gv.Lon,
                        gv.AltFt, gv.HeadingDeg);
                }
                var tractors = GroundVehicleCatalog.Shared
                    .Candidates(GroundVehicleRole.PushbackTug)
                    .Where(t => t.Contains("Tug_M1A",
                        StringComparison.OrdinalIgnoreCase) ||
                        t.Contains("Tug_660",
                            StringComparison.OrdinalIgnoreCase))
                    .Take(4).ToArray();
                if (tractors.Length > 0)
                {
                    var ck = gv.Key + "-tractor";
                    gv.Companions.Add(new CompanionState
                    {
                        Key = ck, Lead = true,
                        Heading = gv.HeadingDeg,
                        HitchBackM =
                            model.TowOffsetFrontM ?? 1.1,
                        DrawbarM = 3.4
                    });
                    SpawnGroundVehicle(ck, tractors,
                        gv.Lat, gv.Lon, gv.AltFt,
                        gv.HeadingDeg);
                    _logger.LogInformation(
                        "🧰 GPU assembly {Key}: wagon {Title} " +
                        "+ towbar + tractor articulado",
                        gv.Key, model.Title);
                }
            }
            // Test 165: GSX FSDT_Baggage_Loader_Man is ONLY
            // the man + suitcases (verified in its glTF node
            // list); Couatl pairs it with a belt-loader
            // vehicle. Spawn the native belt loader as a
            // glued companion so the service is complete and
            // visible, man animating on it at cfg fps.
            if (model?.Role == GroundVehicleRole.BaggageLoader &&
                model.Source == "GSX" &&
                !gv.Companions.Any(c =>
                    c.Key == gv.Key + "-belt"))
            {
                var ck = gv.Key + "-belt";
                gv.Companions.Add(new CompanionState
                {
                    Key = ck, Xyz = new double[] { 0, 0, 0 },
                    Heading = gv.HeadingDeg
                });
                SpawnGroundVehicle(ck,
                    new[] { "Aso_Baggage_Loader_01" },
                    gv.Lat, gv.Lon, gv.AltFt, gv.HeadingDeg);
                _logger.LogInformation(
                    "🧰 Belt loader companion for {Key}", gv.Key);
            }
            _logger.LogInformation(
                "🧰 Vehicle {Title} created {Key}",
                gv.Titles[Math.Min(gv.TitleIndex,
                    gv.Titles.Length - 1)], gv.Key);
            sender.AIReleaseControl(data.dwObjectID,
                (DataRequest)2196);
            foreach (var ev in new[]
                     {
                         TruckEvent.FreezeLatLon, TruckEvent.FreezeAlt,
                         TruckEvent.FreezeAtt
                     })
                sender.TransmitClientEvent(data.dwObjectID, ev,
                    1, TruckGroup.Highest,
                    SIMCONNECT_EVENT_FLAG.GROUPID_IS_PRIORITY);
            // First write immediately, at the current desired
            // pose (kept fresh while creating), not one frame
            // later from wherever the sim placed it.
            sender.SetDataOnSimObject((DataDefinition)2190,
                gv.ObjectId, SIMCONNECT_DATA_SET_FLAG.DEFAULT,
                new GroundVehicleData
                {
                    Latitude = gv.Lat, Longitude = gv.Lon,
                    Pitch = 0, Heading = gv.HeadingDeg,
                    VelocityBodyZ = gv.SpeedMps // m/s (Test 173)
                });
            ApplyGroundVehicleLightsLocked(sender, gv);
            return;
        }
        if (_tugRequestKeys.Remove(data.dwRequestID,
                out var tugKey))
        {
            // Late/superseded create: remove, never orphan a
            // frozen tug or overwrite the live ObjectId.
            if (!_tugs.TryGetValue(tugKey, out var existing) ||
                existing.ObjectId != 0)
            {
                sender.AIRemoveObject(data.dwObjectID,
                    (DataRequest)1967);
                return;
            }
            if (_tugs.TryGetValue(tugKey, out var tug))
            {
                tug.ObjectId = data.dwObjectID;
                // Per-model geometry from its sim.cfg
                // (front/rear wheel stations), not one
                // fixed 6.83 m for every tractor.
                var tugModel = GroundVehicleCatalog.Shared
                    .ModelFor(tug.Titles[Math.Min(
                        tug.TitleIndex,
                        tug.Titles.Length - 1)]);
                if (tugModel?.FrontWheelsM is { } fw &&
                    tugModel.RearWheelsM is { } rw)
                    tug.WheelbaseM = Math.Clamp(
                        fw + rw, 2.2, 7.5);
                tug.ReceiverOffsetM =
                    GroundLogic.TugReceiverOffsetM(
                        tugModel?.TowOffsetBackM,
                        tugModel?.TowOffsetFrontM);
                _logger.LogInformation(
                    "🚜 Tug {Title} created for {Key}, driving " +
                    "to the nose gear",
                    tug.Titles[tug.TitleIndex], tugKey);
            }
            sender.AIReleaseControl(data.dwObjectID,
                (DataRequest)1966);
            foreach (var ev in new[]
                     {
                         TruckEvent.FreezeLatLon, TruckEvent.FreezeAlt,
                         TruckEvent.FreezeAtt
                     })
                sender.TransmitClientEvent(data.dwObjectID, ev,
                    1, TruckGroup.Highest,
                    SIMCONNECT_EVENT_FLAG.GROUPID_IS_PRIORITY);
            if (_tugs.TryGetValue(tugKey, out var litTug))
                SetTugLights(litTug, true);
            return;
        }
        AircraftSpawned?.Invoke(this, new AircraftSpawnedEventArgs
        {
            ObjectId = data.dwObjectID,
            RequestId = data.dwRequestID
        });
    }

    private void OnRecvFacilityData(
        SimConnect sender, SIMCONNECT_RECV_FACILITY_DATA data)
    {
        try
        {
            // Test 145 flight-plan channel: keep only airport,
            // runways and procedures; taxi records are dropped so
            // they can never corrupt the loaded layout's indices.
            if (data.UserRequestId ==
                (uint)DataRequest.FlightPlanWaypoint)
            {
                switch ((SIMCONNECT_FACILITY_DATA_TYPE)data.Type)
                {
                    case SIMCONNECT_FACILITY_DATA_TYPE.WAYPOINT:
                        var wp = (FacilityWaypointData)data.Data[0];
                        _waypointCollecting = new FacilityWaypointInfo(
                            wp.Icao?.Trim() ?? "", wp.Region?.Trim() ?? "",
                            wp.Latitude, wp.Longitude, new());
                        break;
                    case SIMCONNECT_FACILITY_DATA_TYPE.ROUTE:
                        var rt2 = (FacilityRouteData)data.Data[0];
                        _waypointCollecting?.Routes.Add(
                            new FacilityAirwayRoute(
                                rt2.Name?.Trim() ?? "", rt2.Type,
                                rt2.NextIcao?.Trim() ?? "",
                                rt2.NextRegion?.Trim() ?? "",
                                rt2.NextLatitude, rt2.NextLongitude,
                                rt2.NextAltitudeMeters * 3.28084,
                                rt2.PrevIcao?.Trim() ?? "",
                                rt2.PrevRegion?.Trim() ?? "",
                                rt2.PrevLatitude, rt2.PrevLongitude,
                                rt2.PrevAltitudeMeters * 3.28084));
                        break;
                }
                return;
            }
            if (data.UserRequestId ==
                (uint)DataRequest.FlightPlanAirport)
            {
                switch ((SIMCONNECT_FACILITY_DATA_TYPE)data.Type)
                {
                    case SIMCONNECT_FACILITY_DATA_TYPE.AIRPORT:
                        var fpAirport = (FacilityAirportData)data.Data[0];
                        _fpName = fpAirport.Name;
                        _fpLat = fpAirport.Latitude;
                        _fpLon = fpAirport.Longitude;
                        _fpAltMeters = fpAirport.AltitudeMeters;
                        _fpRunways.Clear(); _fpProcedures.Clear();
                        _fpPoints.Clear(); _fpPaths.Clear();
                        _fpParkings.Clear(); _fpNames.Clear();
                        _fpCurrentProcedure = null;
                        _fpCurrentProcedureBase = null;
                        break;
                    case SIMCONNECT_FACILITY_DATA_TYPE.RUNWAY:
                        var fpRunway = (FacilityRunwayData)data.Data[0];
                        _fpRunways.Add(new FacilityRunway(
                            RunwayEndName(fpRunway.PrimaryNumber,
                                          fpRunway.PrimaryDesignator),
                            RunwayEndName(fpRunway.SecondaryNumber,
                                          fpRunway.SecondaryDesignator),
                            fpRunway.CenterLatitude,
                            fpRunway.CenterLongitude,
                            fpRunway.Heading, fpRunway.LengthMeters,
                            fpRunway.WidthMeters,
                            fpRunway.AltitudeMeters,
                            fpRunway.SlopeDeg, fpRunway.TrueSlopeDeg));
                        break;
                    case SIMCONNECT_FACILITY_DATA_TYPE.TAXI_POINT:
                        var fpPoint = (FacilityTaxiPointData)data.Data[0];
                        var (fpPLat, fpPLon) = BiasToLatLon(
                            fpPoint.BiasX, fpPoint.BiasZ, _fpLat, _fpLon);
                        _fpPoints.Add(new FacilityTaxiPoint(
                            _fpPoints.Count, fpPoint.Type,
                            fpPLat, fpPLon));
                        break;
                    case SIMCONNECT_FACILITY_DATA_TYPE.TAXI_PATH:
                        var fpPath = (FacilityTaxiPathData)data.Data[0];
                        _fpPaths.Add(new FacilityTaxiPath(
                            fpPath.Type, fpPath.Width, fpPath.Start,
                            fpPath.End, (int)fpPath.NameIndex,
                            fpPath.RunwayNumber,
                            fpPath.RunwayDesignator));
                        break;
                    case SIMCONNECT_FACILITY_DATA_TYPE.TAXI_PARKING:
                        var fpPark = (FacilityTaxiParkingData)data.Data[0];
                        var (fpKLat, fpKLon) = BiasToLatLon(
                            fpPark.BiasX, fpPark.BiasZ, _fpLat, _fpLon);
                        _fpParkings.Add(new FacilityParking(
                            _fpParkings.Count, fpPark.Type, fpPark.Name,
                            fpPark.Suffix, (int)fpPark.Number,
                            fpPark.Heading, fpPark.Radius,
                            fpKLat, fpKLon,
                            AirlineCount: fpPark.AirlineCount));
                        break;
                    case SIMCONNECT_FACILITY_DATA_TYPE.TAXI_NAME:
                        var fpName2 = (FacilityTaxiNameData)data.Data[0];
                        _fpNames.Add(fpName2.Name ?? "");
                        break;
                    case SIMCONNECT_FACILITY_DATA_TYPE.JETWAY:
                        var fpJw = (FacilityJetwayData)data.Data[0];
                        _logger.LogInformation(
                            "🧰 Facility JETWAY gate={Gate} " +
                            "suffix={Suffix} spot={Spot}",
                            fpJw.ParkingGate, fpJw.ParkingSuffix,
                            fpJw.ParkingSpot);
                        break;
                    case SIMCONNECT_FACILITY_DATA_TYPE.DEPARTURE:
                    case SIMCONNECT_FACILITY_DATA_TYPE.ARRIVAL:
                        var fpProc = (FacilityProcedureData)data.Data[0];
                        _fpCurrentProcedureBase = new FacilityProcedure(
                            (SIMCONNECT_FACILITY_DATA_TYPE)data.Type ==
                                SIMCONNECT_FACILITY_DATA_TYPE.DEPARTURE,
                            fpProc.Name?.Trim() ?? "", 0, new());
                        _fpCurrentProcedure = _fpCurrentProcedureBase;
                        _fpCommonLegsLeft = fpProc.ApproachLegs;
                        _fpBranchLegsLeft = fpProc.ApproachLegs;
                        _fpProcedures.Add(_fpCurrentProcedureBase);
                        break;
                    case SIMCONNECT_FACILITY_DATA_TYPE.RUNWAY_TRANSITION:
                        var fpRt = (FacilityRunwayTransitionData)data.Data[0];
                        if (_fpCurrentProcedureBase != null)
                        {
                            _fpCurrentProcedure =
                                _fpCurrentProcedureBase with
                                {
                                    RunwayNumber = fpRt.RunwayNumber,
                                    RunwayDesignator =
                                        fpRt.RunwayDesignator,
                                    Branch = "RUNWAY",
                                    Legs = new()
                                };
                            _fpBranchLegsLeft = fpRt.ApproachLegs;
                            _fpProcedures.Add(_fpCurrentProcedure);
                        }
                        break;
                    case SIMCONNECT_FACILITY_DATA_TYPE.ENROUTE_TRANSITION:
                        var fpEt = (FacilityEnrouteTransitionData)data.Data[0];
                        if (_fpCurrentProcedureBase != null)
                        {
                            _fpCurrentProcedure =
                                _fpCurrentProcedureBase with
                                {
                                    Branch = "ENROUTE",
                                    TransitionName =
                                        fpEt.Name?.Trim() ?? "",
                                    Legs = new()
                                };
                            _fpBranchLegsLeft = fpEt.ApproachLegs;
                            _fpProcedures.Add(_fpCurrentProcedure);
                        }
                        break;
                    case SIMCONNECT_FACILITY_DATA_TYPE.APPROACH_LEG:
                        var fpLeg = (FacilityLegData)data.Data[0];
                        if (_fpBranchLegsLeft <= 0 &&
                            _fpCurrentProcedureBase != null &&
                            !ReferenceEquals(_fpCurrentProcedure,
                                _fpCurrentProcedureBase))
                        {
                            // Transition branches exhausted: the
                            // remaining legs are the common part.
                            _fpCurrentProcedure =
                                _fpCurrentProcedureBase;
                            _fpBranchLegsLeft = _fpCommonLegsLeft;
                        }
                        if (_fpCurrentProcedure != null &&
                            LegHasPosition(fpLeg))
                            _fpCurrentProcedure.Legs.Add(
                                ConvertLeg(fpLeg));
                        if (_fpBranchLegsLeft > 0) _fpBranchLegsLeft--;
                        break;
                }
                return;
            }
            switch ((SIMCONNECT_FACILITY_DATA_TYPE)data.Type)
            {
                case SIMCONNECT_FACILITY_DATA_TYPE.AIRPORT:
                    var airport = (FacilityAirportData)data.Data[0];
                    _facilityName = airport.Name;
                    _facilityLat = airport.Latitude;
                    _facilityLon = airport.Longitude;
                    _facilityAltMeters = airport.AltitudeMeters;
                    _facilityRunways.Clear();
                    _facilityPoints.Clear();
                    _facilityPaths.Clear();
                    _facilityParkings.Clear();
                    _facilityNames.Clear();
                    _facilityProcedures.Clear();
                    _facilityJetwaySpots.Clear();
                    _currentProcedure = null;
                    _currentProcedureBase = null;
                    _expectedRunways = airport.RunwayCount;
                    _expectedPoints = airport.TaxiPointCount;
                    _expectedPaths = airport.TaxiPathCount;
                    _expectedParkings = airport.TaxiParkingCount;
                    _expectedNames = airport.TaxiNameCount;
                    NoteJetwayDataFacilityAirport(
                        airport.JetwayCount);
                    _logger.LogInformation(
                        "🏢 Facility API airport: {Name} " +
                        "({Lat:F4}, {Lon:F4}), {Runways} runways, " +
                        "{Points} taxi points, {Paths} paths, " +
                        "{Parkings} parkings, {Names} taxi names",
                        airport.Name, airport.Latitude,
                        airport.Longitude, airport.RunwayCount,
                        airport.TaxiPointCount, airport.TaxiPathCount,
                        airport.TaxiParkingCount, airport.TaxiNameCount);
                    break;
                case SIMCONNECT_FACILITY_DATA_TYPE.TAXI_POINT:
                    var point = (FacilityTaxiPointData)data.Data[0];
                    var (pLat, pLon) = BiasToLatLon(point.BiasX, point.BiasZ);
                    _facilityPoints.Add(new FacilityTaxiPoint(
                        _facilityPoints.Count, point.Type, pLat, pLon));
                    break;
                case SIMCONNECT_FACILITY_DATA_TYPE.TAXI_PATH:
                    var path = (FacilityTaxiPathData)data.Data[0];
                    _facilityPaths.Add(new FacilityTaxiPath(
                        path.Type, path.Width, path.Start, path.End,
                        (int)path.NameIndex, path.RunwayNumber,
                        path.RunwayDesignator));
                    break;
                case SIMCONNECT_FACILITY_DATA_TYPE.TAXI_PARKING:
                    var parking = (FacilityTaxiParkingData)data.Data[0];
                    var (kLat, kLon) = BiasToLatLon(
                        parking.BiasX, parking.BiasZ);
                    _facilityParkings.Add(new FacilityParking(
                        _facilityParkings.Count, parking.Type,
                        parking.Name, parking.Suffix, (int)parking.Number,
                        parking.Heading, parking.Radius, kLat, kLon,
                        AirlineCount: parking.AirlineCount));
                    break;
                case SIMCONNECT_FACILITY_DATA_TYPE.DEPARTURE:
                case SIMCONNECT_FACILITY_DATA_TYPE.ARRIVAL:
                    var proc = (FacilityProcedureData)data.Data[0];
                    _currentProcedureBase = new FacilityProcedure(
                        (SIMCONNECT_FACILITY_DATA_TYPE)data.Type == SIMCONNECT_FACILITY_DATA_TYPE.DEPARTURE,
                        proc.Name?.Trim() ?? "", 0, new());
                    _currentProcedure = _currentProcedureBase;
                    _commonLegsLeft = proc.ApproachLegs;
                    _currentBranchLegsLeft = proc.ApproachLegs;
                    _facilityProcedures.Add(_currentProcedureBase);
                    _logger.LogInformation(
                        "🧭 Facility {Kind} {Name}: {Legs} legs",
                        data.Type, proc.Name, proc.ApproachLegs);
                    break;
                case SIMCONNECT_FACILITY_DATA_TYPE.APPROACH_LEG:
                    var leg = (FacilityLegData)data.Data[0];
                    if (_currentBranchLegsLeft <= 0 &&
                        _currentProcedureBase != null &&
                        !ReferenceEquals(_currentProcedure,
                            _currentProcedureBase))
                    {
                        _currentProcedure = _currentProcedureBase;
                        _currentBranchLegsLeft = _commonLegsLeft;
                    }
                    if (_currentProcedure != null &&
                        LegHasPosition(leg))
                        _currentProcedure.Legs.Add(ConvertLeg(leg));
                    if (_currentBranchLegsLeft > 0)
                        _currentBranchLegsLeft--;
                    _logger.LogInformation(
                        "🧭 Procedure leg {Fix} ({Lat:F4}, {Lon:F4})",
                        leg.FixIcao, leg.FixLatitude, leg.FixLongitude);
                    break;
                case SIMCONNECT_FACILITY_DATA_TYPE.RUNWAY_TRANSITION:
                    var rt = (FacilityRunwayTransitionData)data.Data[0];
                    if (_currentProcedureBase != null)
                    {
                        _currentProcedure = _currentProcedureBase with
                        {
                            RunwayNumber = rt.RunwayNumber,
                            RunwayDesignator = rt.RunwayDesignator,
                            Branch = "RUNWAY",
                            Legs = new()
                        };
                        _currentBranchLegsLeft = rt.ApproachLegs;
                        _facilityProcedures.Add(_currentProcedure);
                    }
                    _logger.LogInformation(
                        "🧭 Runway transition RWY {Number} desig {Desig}: {Legs} legs",
                        rt.RunwayNumber, rt.RunwayDesignator, rt.ApproachLegs);
                    break;
                case SIMCONNECT_FACILITY_DATA_TYPE.ENROUTE_TRANSITION:
                    var et = (FacilityEnrouteTransitionData)data.Data[0];
                    if (_currentProcedureBase != null)
                    {
                        _currentProcedure = _currentProcedureBase with
                        {
                            Branch = "ENROUTE",
                            TransitionName = et.Name?.Trim() ?? "",
                            Legs = new()
                        };
                        _currentBranchLegsLeft = et.ApproachLegs;
                        _facilityProcedures.Add(_currentProcedure);
                    }
                    _logger.LogInformation(
                        "🧭 Enroute transition {Name}: {Legs} legs",
                        et.Name, et.ApproachLegs);
                    break;
                case SIMCONNECT_FACILITY_DATA_TYPE.APPROACH:
                    var app = (FacilityApproachData)data.Data[0];
                    _logger.LogInformation(
                        "🧭 Approach type {Type} RWY {Rwy} FAF {Faf} " +
                        "final {Final} missed {Missed}",
                        app.Type, app.RunwayNumber, app.FafIcao,
                        app.FinalLegs, app.MissedLegs);
                    break;
                case SIMCONNECT_FACILITY_DATA_TYPE.FINAL_APPROACH_LEG:
                case SIMCONNECT_FACILITY_DATA_TYPE.MISSED_APPROACH_LEG:
                    var aleg = (FacilityLegData)data.Data[0];
                    _logger.LogInformation(
                        "🧭 {Kind} leg {Fix} ({Lat:F4}, {Lon:F4})",
                        data.Type, aleg.FixIcao,
                        aleg.FixLatitude, aleg.FixLongitude);
                    break;
                case SIMCONNECT_FACILITY_DATA_TYPE.TAXI_NAME:
                    var taxiName = (FacilityTaxiNameData)data.Data[0];
                    _facilityNames.Add(taxiName.Name ?? "");
                    break;
                case SIMCONNECT_FACILITY_DATA_TYPE.JETWAY:
                    var jw = (FacilityJetwayData)data.Data[0];
                    _facilityJetwaySpots.Add(
                        (jw.ParkingGate, jw.ParkingSuffix,
                         jw.ParkingSpot));
                    _logger.LogInformation(
                        "🧰 Facility JETWAY gate={Gate} " +
                        "suffix={Suffix} spot={Spot}",
                        jw.ParkingGate, jw.ParkingSuffix,
                        jw.ParkingSpot);
                    NoteJetwayDataFacilitySpot(
                        jw.ParkingGate, jw.ParkingSuffix,
                        jw.ParkingSpot);
                    break;
                case SIMCONNECT_FACILITY_DATA_TYPE.RUNWAY:
                    var runway = (FacilityRunwayData)data.Data[0];
                    _logger.LogInformation(
                        "🏢 Facility API runway {Primary}/{Secondary}: " +
                        "{Length:F0} m x {Width:F0} m, heading {Heading:F0}, " +
                        "centre elev {Elev:F0} ft, slope {Slope:F2} deg " +
                        "(true {TrueSlope:F2})",
                        RunwayEndName(runway.PrimaryNumber,
                                      runway.PrimaryDesignator),
                        RunwayEndName(runway.SecondaryNumber,
                                      runway.SecondaryDesignator),
                        runway.LengthMeters, runway.WidthMeters,
                        runway.Heading, runway.AltitudeMeters * 3.28084,
                        runway.SlopeDeg, runway.TrueSlopeDeg);
                    _facilityRunways.Add(new FacilityRunway(
                        RunwayEndName(runway.PrimaryNumber,
                                      runway.PrimaryDesignator),
                        RunwayEndName(runway.SecondaryNumber,
                                      runway.SecondaryDesignator),
                        runway.CenterLatitude, runway.CenterLongitude,
                        runway.Heading, runway.LengthMeters,
                        runway.WidthMeters, runway.AltitudeMeters,
                        runway.SlopeDeg, runway.TrueSlopeDeg));
                    break;
                default:
                    _labFacilityTypeCounts[data.Type] =
                        _labFacilityTypeCounts.TryGetValue(
                            data.Type, out var labN)
                            ? labN + 1 : 1;
                    break;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Facility data parse failed");
        }
    }

    private void OnRecvFacilityDataEnd(
        SimConnect sender, SIMCONNECT_RECV_FACILITY_DATA_END data)
    {
        // Test 145 flight-plan channel end: hand the airport to
        // the caller and ask for the next queued lookup.
        if (data.RequestId == (uint)DataRequest.FlightPlanWaypoint)
        {
            var pending = _waypointInFlight;
            _waypointInFlight = null;
            if (pending != null)
            {
                _logger.LogInformation(
                    "🧭 Waypoint {Fix}: {Routes} airway routes",
                    pending.Value.Fix,
                    _waypointCollecting?.Routes.Count ?? 0);
                pending.Value.Done.TrySetResult(_waypointCollecting);
            }
            _waypointCollecting = null;
            PumpWaypointQueue(sender);
            return;
        }
        if (data.RequestId == (uint)DataRequest.FlightPlanAirport)
        {
            var ident = _fpAirportInFlight ?? "";
            _fpAirportInFlight = null;
            _logger.LogInformation(
                "🧭 Flight-plan airport {Icao}: {Name}, {Runways} " +
                "runways, {Procedures} procedures",
                ident, _fpName, _fpRunways.Count, _fpProcedures.Count);
            if (ident.Length > 0 && (_fpLat != 0 || _fpLon != 0))
                FlightPlanAirportReceived?.Invoke(ident,
                    new FacilityAirportLayout(
                        _fpName, _fpLat, _fpLon, _fpAltMeters,
                        new List<FacilityRunway>(_fpRunways),
                        new List<FacilityTaxiPoint>(_fpPoints),
                        new List<FacilityTaxiPath>(_fpPaths),
                        new List<FacilityParking>(_fpParkings),
                        new List<string>(_fpNames),
                        new List<FacilityProcedure>(_fpProcedures)));
            PumpFlightPlanAirportQueue(sender);
            return;
        }
        _facilityRequestInFlight = false;
        // Test 209 LAB: tabla completa de parkings con
        // airlineCount. Es EL dato que separa 258 de 260 si
        // el allocator filtra por codigos de aerolinea: si
        // un gate tiene count>0 y el helper no declara
        // atc_parking_codes, puede saltarselo.
        // Correccion R2-01: TODOS los parkings, no solo
        // GATE_* (8/9/10/15): si los stands con jetway de
        // una terminal son RAMP_*, filtrar por GATE los
        // hacia invisibles y la sesion no resolvia su tipo
        // ni codigos no-GATE. Es laboratorio: ~233 lineas.
        var labGates = _facilityParkings
            .Where(p => p.Type is 8 or 9 or 10 or 15).ToList();
        _logger.LogInformation(
            "🧪 LAB PARKING resumen: {Parkings} parkings, " +
            "{Gates} GATE, {WithCodes} GATE con " +
            "airlineCount>0, {Without} GATE con 0, " +
            "{JetwaySpots} spots con jetway Facility, " +
            "{GatesJetway} GATE con jetway Facility",
            _facilityParkings.Count, labGates.Count,
            labGates.Count(p => p.AirlineCount > 0),
            labGates.Count(p => p.AirlineCount == 0),
            _facilityJetwaySpots.Count,
            labGates.Count(p => _facilityJetwaySpots
                .Contains((p.Name, p.Suffix, p.Number))));
        _logger.LogInformation(
            "🧪 LAB PARKING tipos Facility sin parsear " +
            "(Type=count): {Types}",
            _labFacilityTypeCounts.Count > 0
                ? string.Join(" ", _labFacilityTypeCounts
                    .OrderBy(kv => kv.Key)
                    .Select(kv => $"{kv.Key}={kv.Value}"))
                : "ninguno");
        // R2-01: resumen por tipo de parking (cuantos de
        // cada tipo, cuantos con jetway Facility y cuantos
        // con airlineCount>0), para leer la T2 de un vistazo.
        foreach (var g in _facilityParkings
                     .GroupBy(p => p.Type).OrderBy(g => g.Key))
            _logger.LogInformation(
                "🧪 LAB PARKING tipoResumen tipo={Type} " +
                "parkings={Count} conJetwayFacility=" +
                "{Jetway} conAirlineCount>0={Codes}",
                g.Key, g.Count(),
                g.Count(p => _facilityJetwaySpots.Contains(
                    (p.Name, p.Suffix, p.Number))),
                g.Count(p => p.AirlineCount > 0));
        foreach (var p in _facilityParkings)
            _logger.LogInformation(
                "🧪 LAB PARKING idx={Index} tipo={Type} " +
                "nombreRaw={Name} numero={Number} " +
                "sufijoRaw={Suffix} radio={Radius:F1} m " +
                "airlineCount={Count} jetwayFacility=" +
                "{Jetway} lat={Lat:F6} lon={Lon:F6}",
                p.Index, p.Type, p.Name, p.Number, p.Suffix,
                p.RadiusMeters, p.AirlineCount,
                _facilityJetwaySpots.Contains(
                    (p.Name, p.Suffix, p.Number))
                    ? "SI" : "NO",
                p.Latitude, p.Longitude);
        _logger.LogInformation(
            "🏢 Facility API: layout complete, {Points} points, " +
            "{Paths} paths, {Parkings} parkings, {Names} names",
            _facilityPoints.Count, _facilityPaths.Count,
            _facilityParkings.Count, _facilityNames.Count);
        if (_facilityRunways.Count != _expectedRunways ||
            _facilityPoints.Count != _expectedPoints ||
            _facilityPaths.Count != _expectedPaths ||
            _facilityParkings.Count != _expectedParkings ||
            _facilityNames.Count != _expectedNames)
            _logger.LogWarning(
                "🏢 Facility counts mismatch: runways {R}/{ER}, " +
                "points {P}/{EP}, paths {Pa}/{EPa}, parkings " +
                "{K}/{EK}, names {N}/{EN}",
                _facilityRunways.Count, _expectedRunways,
                _facilityPoints.Count, _expectedPoints,
                _facilityPaths.Count, _expectedPaths,
                _facilityParkings.Count, _expectedParkings,
                _facilityNames.Count, _expectedNames);
        if (_facilityPoints.Count > 0 && _facilityPaths.Count > 0)
        {
            _facilityLayoutReceived = true;
            NoteJetwayDataLayoutComplete();
            FacilityLayoutReceived?.Invoke(new FacilityAirportLayout(
                _facilityName, _facilityLat, _facilityLon,
                _facilityAltMeters,
                new List<FacilityRunway>(_facilityRunways),
                new List<FacilityTaxiPoint>(_facilityPoints),
                new List<FacilityTaxiPath>(_facilityPaths),
                new List<FacilityParking>(_facilityParkings),
                new List<string>(_facilityNames),
                new List<FacilityProcedure>(_facilityProcedures),
                JetwayDataFacilitySpotsCopy(),
                JetwayDataFacilityJetwayCount));
        }
    }

    // Bias offsets from the airport reference point: X east,
    // Z north, in metres (verified against the satellite map:
    // the opposite sign mirrors the whole graph north-south).
    private (double Lat, double Lon) BiasToLatLon(float biasX, float biasZ) =>
        BiasToLatLon(biasX, biasZ, _facilityLat, _facilityLon);

    private static (double Lat, double Lon) BiasToLatLon(
        float biasX, float biasZ, double refLat, double refLon)
    {
        var lat = refLat + biasZ / 111320.0;
        var lon = refLon + biasX /
            (111320.0 * Math.Cos(refLat * Math.PI / 180.0));
        return (lat, lon);
    }

    private static FacilityProcedureLeg ConvertLeg(FacilityLegData leg) =>
        new(leg.FixIcao?.Trim() ?? "", leg.FixLatitude,
            leg.FixLongitude, leg.AltDesc,
            leg.Altitude1Meters * 3.28084,
            leg.Altitude2Meters * 3.28084,
            leg.SpeedLimitKias, leg.SpeedDesc, leg.FlyOver != 0);

    private static bool LegHasPosition(FacilityLegData leg) =>
        Math.Abs(leg.FixLatitude) > 0.0001 ||
        Math.Abs(leg.FixLongitude) > 0.0001;

    private static string RunwayEndName(int number, int designator) =>
        number.ToString("00") + designator switch
        {
            1 => "L",
            2 => "R",
            3 => "C",
            _ => ""
        };

    private void OnRecvSimobjectData(SimConnect sender, SIMCONNECT_RECV_SIMOBJECT_DATA data)
    {
        if (data.dwRequestID == (uint)DataRequest.FrameTick)
        {
            var tick = (FrameTickData)data.dwData[0];
            VisualFrame?.Invoke(tick.SimulationTime);
            return;
        }

        // Test 204: jetway helper position replies (dedicated
        // request range, see JetwayHelper.cs polling).
        if (data.dwRequestID >= 3000 && data.dwRequestID < 4000)
        {
            try
            {
                var pos = (JetwayHelperPositionData)data.dwData[0];
                NoteJetwayHelperPositionReply(
                    data.dwRequestID, data.dwObjectID,
                    pos.Latitude, pos.Longitude);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Jetway helper position packet dropped " +
                    "(object {ObjectId})", data.dwObjectID);
            }
            return;
        }

        if (data.dwRequestID >= 200 && data.dwRequestID < 1000)
        {
            var info = (ObjectInfoData)data.dwData[0];
            ObjectInfoReceived?.Invoke(this, new ObjectInfoEventArgs
            {
                ObjectId = data.dwObjectID,
                PlaneAltitudeFt = info.PlaneAltitudeFt,
                GroundAltitudeFt = info.GroundAltitudeFt,
                StaticCgToGroundFt = info.StaticCgToGroundFt,
                SimOnGround = info.SimOnGround != 0
            });
            return;
        }

        if (data.dwRequestID == (uint)DataRequest.Traffic)
        {
            // Audit 137: a malformed surveillance packet must drop
            // that packet, not tear the whole connection down via
            // the pump catch-all.
            TrafficData t;
            try { t = (TrafficData)data.dwData[0]; }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Traffic packet dropped (object {ObjectId})",
                    data.dwObjectID);
                return;
            }
            NoteJetwayHelperPosition(data.dwObjectID,
                t.Title ?? "", t.Latitude, t.Longitude);
            TrafficPositionReceived?.Invoke(
                data.dwObjectID, t.Latitude, t.Longitude);
            TrafficReceived?.Invoke(new SimTrafficInfo(
                data.dwObjectID, t.Latitude, t.Longitude, t.AltitudeFt,
                t.GroundSpeedKt, t.IndicatedKt, t.HeadingDeg,
                t.VerticalSpeedFpm, t.SimOnGround != 0,
                DecodeSquawk(t.TransponderCode),
                (t.AtcId ?? "").Trim(), (t.Title ?? "").Trim()));
            return;
        }

        if (data.dwRequestID == (uint)DataRequest.GsxState)
        {
            try
            {
                var g = (GsxStateData)data.dwData[0];
                static int Count(double value) =>
                    double.IsFinite(value) ? Math.Max(0, (int)Math.Round(value)) : 0;
                static double Percent(double value) =>
                    double.IsFinite(value) ? Math.Clamp(value, 0, 100) : 0;
                GsxStateReceived?.Invoke(new GsxServiceSnapshot(
                    Count(g.PassengerTarget),
                    Count(g.BoardingCurrent),
                    Count(g.DeboardingCurrent),
                    Count(g.BoardingTotal),
                    Count(g.DeboardingTotal),
                    Count(g.DeboardingState),
                    Count(g.CateringState),
                    Count(g.RefuelingState),
                    Count(g.BoardingState),
                    Count(g.DepartureState),
                    Count(g.DeicingState),
                    g.BoardingCargoActive >= 0.5,
                    g.DeboardingCargoActive >= 0.5,
                    Percent(g.BoardingCargoPercent),
                    Percent(g.DeboardingCargoPercent),
                    DateTime.UtcNow));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "GSX state packet dropped");
            }
            return;
        }

        if (data.dwRequestID == (uint)DataRequest.UserPosition)
        {
            var position = (UserPositionData)data.dwData[0];
            UserPositionReceived?.Invoke(this, new UserPositionEventArgs
            {
                Latitude = position.Latitude,
                Longitude = position.Longitude,
                AltitudeMeters = position.Altitude,
                HeadingDegrees = position.Heading,
                SimulationTimeSeconds = position.SimulationTime,
                SimulationRate = position.SimulationRate,
                WindDirectionDeg = position.WindDirectionDeg,
                WindVelocityKt = position.WindVelocityKt,
                TemperatureC = position.TemperatureC,
                LocalTimeSeconds = position.LocalTimeSeconds,
                QnhHpa = position.QnhHpa,
                VisibilityMeters = position.VisibilityMeters,
                PrecipState = (int)position.PrecipState,
                PrecipRate = position.PrecipRate,
                WindGustKt = 0, // derived in Program (Test 190)
                ZuluTimeSeconds = position.ZuluTimeSeconds,
                ZuluDay = (int)position.ZuluDay,
                ZuluMonth = (int)position.ZuluMonth,
                ZuluYear = (int)position.ZuluYear,
                LocalDay = (int)position.LocalDay,
                LocalMonth = (int)position.LocalMonth,
                LocalYear = (int)position.LocalYear,
                MagVarDeg = position.MagVarDeg
            });
        }
    }

    private void HandleDisconnection()
    {
        CleanupConnection();
    }

    // P0-1: a session that ends takes EVERYTHING SimConnect-side
    // with it: definitions/events registered on the old handle do
    // not exist on the new one, and object ids from the dead
    // session must never be written to or removed against the
    // new one. Reset all of it here, in one place, whichever way
    // the session died (quit, COM error, handshake timeout, pump
    // exception); Connected handlers then re-register and
    // re-request the layout on the fresh connection. What
    // survives is only app-side intent (fleet managers, airport
    // ident), reset by Program's Disconnected handler.
    private void CleanupConnection()
    {
        var wasConnected = _connected;
        try
        {
            _simConnect?.Dispose();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error disposing SimConnect");
        }
        finally
        {
            _simConnect = null;
            _connected = false;
            _connectionGeneration++;

            // Registration flags: without this the new connection
            // never re-registers truck/tug/vehicle definitions
            // and every write goes to an undefined definition.
            _truckDefsRegistered = false;
            _tugDefsRegistered = false;
            _gvDefsRegistered = false;
            _avarDefs.Clear();
            _probeWrites.Clear(); _probeOrder.Clear();
            _poseWrites.Clear(); _poseOrder.Clear();
            _reportedPoseErrors.Clear();
            _channelRejected.Clear(); _channelProbed.Clear();
            _nextAVarDef = 2300;

            // Live objects of the dead session.
            _fireTrucks.Clear();
            _fireTruckObjectIds.Clear();
            _lastTruckSimTime = -1;
            foreach (var tug in _tugs.Values)
            {
                // Unwedge any aircraft waiting on this tug.
                tug.Failed = true;
                tug.Coupled = true;
                tug.Clear = true;
                tug.ObjectId = 0;
            }
            _tugs.Clear();
            _tugRequestKeys.Clear();
            _lastTugSimTime = -1;
            // Ground vehicles die with the connection: mark
            // them Failed so GroundHandling stops waiting for a
            // Ready that can never come (it then runs the
            // service invisibly instead of wedging), and drop
            // the request bookkeeping.
            foreach (var gv in _groundVehicles.Values)
            {
                gv.Failed = true;
                gv.Cancelled = true;
                gv.AwaitingCreate = false;
                gv.ObjectId = 0;
            }
            _gvRequestStates.Clear();
            _gvPending.Clear();
            // Pending creates belong to the dead session; their
            // owners are reset app-side, no callbacks fire here.
            _jetwayHelpers.Clear();
            _jetwayRequests.Clear();
            _jetwayPositionRequests.Clear();
            _nextJetwayPositionRequest = 3000;
            _jetwayClaimAwaitingObjectId = 0;
            // Test 209 LAB: sin cola de retract; se
            // olvida el ancla del experimento. Correccion
            // D-09.4: conteos/spots/numeracion LAB tambien.
            _jetwayLabAnchorSet = false;
            _jetwayLabSeqByArm.Clear();
            ClearLabSendIds();
            _labFacilityTypeCounts.Clear();
            _facilityJetwaySpots.Clear();
            _pendingDocks.Clear();
            _jetwayPreparedIcao = "";
            _jetwayPreparing = false;
            lock (_jetwayClaimLock)
            {
                _jetwayClaimIcao = "";
                _jetwayClaimPending = false;
            }
            _pendingCreates.Clear();
            _pendingCreatesBySendId.Clear();

            // Layout/facility state: the app must not believe it
            // still has an airport. A stream cut by a disconnect
            // never sends its end marker either, so the in-flight
            // guard would block the retry timer forever.
            ResetJetwayDataSession();
            _facilityRequestInFlight = false;
            _facilityLayoutReceived = false;
            _facilityRunways.Clear();
            _facilityPoints.Clear();
            _facilityPaths.Clear();
            _facilityParkings.Clear();
            _facilityNames.Clear();
            _facilityProcedures.Clear();
            _currentProcedure = null;
            _fpAirportQueue.Clear();
            _fpAirportInFlight = null;
            _fpRunways.Clear();
            _fpProcedures.Clear();
            _fpCurrentProcedure = null;
            _airportList.Clear();
            _airportListPackets = 0;
            _lastTrafficRequest = DateTime.MinValue;

            // Commands queued for a dead connection must not run
            // against the next one (stale spawns, stale
            // despawns). The generation guard in
            // DrainCommandQueue also drops anything queued
            // while disconnected.
            var dropped = 0;
            while (_commandQueue.TryDequeue(out var stale))
        {
            stale.OnDropped?.Invoke();
            dropped++;
        }
            if (dropped > 0)
                _logger.LogWarning("Dropped {Count} queued SimConnect commands on disconnect", dropped);
        }
        if (wasConnected)
        {
            _logger.LogWarning(
                "🔌 SimConnect session ended: definitions, live " +
                "objects and layout forgotten; will re-register " +
                "and re-request on reconnect");
            Disconnected?.Invoke(this, EventArgs.Empty);
        }
    }

    public void Dispose()
    {
        Stop();
        DisposeJetwayData();
        _simConnectEvent.Dispose();
        GC.SuppressFinalize(this);
    }
}

public class UserPositionEventArgs : EventArgs
{
    public double Latitude { get; init; }
    public double Longitude { get; init; }
    public double AltitudeMeters { get; init; }
    public double HeadingDegrees { get; init; }
    public double SimulationTimeSeconds { get; init; }
    public int SimulationRate { get; init; }
    public double WindDirectionDeg { get; init; }
    public double WindVelocityKt { get; init; }
    public double TemperatureC { get; init; }
    public double LocalTimeSeconds { get; init; }
    public double QnhHpa { get; init; }
    public double VisibilityMeters { get; init; }
    public int PrecipState { get; init; } // mask: 2 none, 4 rain, 8 snow
    public double PrecipRate { get; init; }
    public double WindGustKt { get; init; }
    public double ZuluTimeSeconds { get; init; }
    public int ZuluDay { get; init; } public int ZuluMonth { get; init; }
    public int ZuluYear { get; init; }
    public int LocalDay { get; init; } public int LocalMonth { get; init; }
    public int LocalYear { get; init; }
    public double MagVarDeg { get; init; }
}

public class AircraftSpawnedEventArgs : EventArgs
{
    public uint ObjectId { get; init; }
    public uint RequestId { get; init; }
}


public class ObjectInfoEventArgs : EventArgs
{
    public uint ObjectId { get; init; }
    public double PlaneAltitudeFt { get; init; }
    public double GroundAltitudeFt { get; init; }
    public double StaticCgToGroundFt { get; init; }
    public bool SimOnGround { get; init; }
}
