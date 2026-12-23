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
public class SimConnectClient : IDisposable
{
    private readonly ILogger<SimConnectClient> _logger;
    private readonly string _appName;
    private SimConnect? _simConnect;
    private Thread? _simThread;
    private readonly AutoResetEvent _simConnectEvent = new(false);
    private readonly ConcurrentQueue<Action<SimConnect>> _commandQueue = new();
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
        FacilityAirport = 100
    }

    private enum DataRequest
    {
        UserPosition = 0,
        FrameTick = 1,
        ObjectInfo = 2,
        Traffic = 3,
        FacilityAirport = 100,
        AirportList = 101,
        // Test 145: second Facility channel for flight-plan
        // origin/destination lookups. Separate request id so its
        // records never interleave into the loaded airport layout.
        FlightPlanAirport = 901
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
        public double PrecipState;     // mask: 2 rain, 4 snow
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi, Pack = 1)]
    private struct FrameTickData
    {
        public double SimulationTime; // seconds
    }

    public event EventHandler? Connected;
    public event EventHandler? Disconnected;
    public event EventHandler<UserPositionEventArgs>? UserPositionReceived;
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
        double Latitude, double Longitude);
    public sealed record FacilityRunway(
        string PrimaryName, string SecondaryName,
        double CenterLatitude, double CenterLongitude,
        double Heading, double LengthMeters, double WidthMeters,
        double AltitudeMeters = 0, double SlopeDeg = 0,
        double TrueSlopeDeg = 0);
    public sealed record FacilityProcedureLeg(
        string Fix, double Latitude, double Longitude);
    public sealed record FacilityProcedure(
        bool IsDeparture, string Name, int RunwayNumber,
        List<FacilityProcedureLeg> Legs);
    public sealed record FacilityAirportLayout(
        string Name, double Latitude, double Longitude,
        double AltitudeMeters,
        List<FacilityRunway> Runways,
        List<FacilityTaxiPoint> Points, List<FacilityTaxiPath> Paths,
        List<FacilityParking> Parkings, List<string> TaxiNames,
        List<FacilityProcedure> Procedures);
    public event Action<FacilityAirportLayout>? FacilityLayoutReceived;
    /// Test 145: airport + runways + procedures for one ICAO asked
    /// through the flight-plan channel (901). Taxi points/paths/
    /// parkings are not collected there: a plan needs the airport,
    /// its runways and its SID/STAR, not the ground graph, and the
    /// loaded airport layout stays untouched.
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
    private readonly List<string> _facilityNames = new();
    private readonly List<FacilityProcedure> _facilityProcedures = new();
    private FacilityProcedure? _currentProcedure;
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
    private readonly List<FacilityProcedure> _fpProcedures = new();
    private FacilityProcedure? _fpCurrentProcedure;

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
    }
    private readonly List<FireTruckState> _fireTrucks = new();
    private enum TruckEvent
    {
        FreezeLatLon = 1920, FreezeAlt = 1921, FreezeAtt = 1922
    }
    private enum TruckGroup { Highest = 1 }
    private double _lastTruckSimTime = -1;
    private bool _truckDefsRegistered;

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct TruckPositionData
    {
        public double Latitude;
        public double Longitude;
        public double Pitch;
        public double Heading;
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

    public void DispatchFireTrucks(
        double lat, double lon, double altFt, double heading, int level,
        double targetLat = 0, double targetLon = 0)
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
                sc.RegisterDataDefineStruct<TruckPositionData>(
                    (DataDefinition)1910);
                sc.MapClientEventToSimEvent(TruckEvent.FreezeLatLon,
                    "FREEZE_LATITUDE_LONGITUDE_SET");
                sc.MapClientEventToSimEvent(TruckEvent.FreezeAlt,
                    "FREEZE_ALTITUDE_SET");
                sc.MapClientEventToSimEvent(TruckEvent.FreezeAtt,
                    "FREEZE_ATTITUDE_SET");
            }
            var titles = new[] { "ASO_Firetruck02", "Truck Fire Airport Medium" };
            for (var i = 0; i < titles.Length; i++)
            {
                var pos = new SIMCONNECT_DATA_INITPOSITION
                {
                    Latitude = lat + i * 0.0002,
                    Longitude = lon,
                    Altitude = altFt,
                    Pitch = 0, Bank = 0, Heading = heading,
                    OnGround = 1, Airspeed = 0
                };
                sc.AICreateSimulatedObject(
                    titles[i], pos, (DataDefinition)(1900 + i));
                // Park beside the threshold, not on the centreline
                // and not on top of each other: +/-30 m sideways.
                var side = i == 0 ? -30.0 : 30.0;
                var sideRad = (heading + 90) * Math.PI / 180.0;
                var tLat = (targetLat == 0 ? lat : targetLat)
                    + side * Math.Cos(sideRad) / 111320.0;
                var tLon = (targetLon == 0 ? lon : targetLon)
                    + side * Math.Sin(sideRad)
                    / (111320.0 * Math.Cos(lat * Math.PI / 180.0));
                _fireTrucks.Add(new FireTruckState
                {
                    Lat = pos.Latitude, Lon = pos.Longitude,
                    HeadingDeg = heading,
                    TargetLat = tLat, TargetLon = tLon
                });
                _logger.LogInformation(
                    "🚒 Dispatch {Title} level {Level} to runway", titles[i], level);
            }
            if (level >= 2)
                _logger.LogInformation("🚒 Lights requested (beacon/strobe)");
            if (level >= 3)
                _logger.LogInformation(
                    "🚒 Water/siren requested: native trucks may not " +
                    "support it, will need custom effect");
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
                _logger.LogInformation(
                    "🚒 Truck arrived at runway holding position");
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
                new TruckPositionData
                {
                    Latitude = t.Lat, Longitude = t.Lon,
                    Pitch = 0, Heading = t.HeadingDeg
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
            _currentProcedure = null;
            _facilityRequestInFlight = true;
            _logger.LogInformation(
                "🏢 Facility API: requesting {Icao} from MSFS", icao);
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
        _fpCurrentProcedure = null;
        _logger.LogInformation(
            "🧭 Flight-plan airport: asking MSFS for {Icao}",
            _fpAirportInFlight);
        sc.RequestFacilityData(
            DataDefinition.FacilityAirport,
            DataRequest.FlightPlanAirport, _fpAirportInFlight, "");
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
    public void Enqueue(Action<SimConnect> command)
    {
        if (_commandQueue.Count > 1000)
        {
            _logger.LogWarning("SimConnect command queue full; dropping command");
            return;
        }
        _commandQueue.Enqueue(command);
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

        while (_commandQueue.TryDequeue(out var command))
        {
            try
            {
                command(_simConnect);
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
        _simConnect.RegisterDataDefineStruct<UserPositionData>(DataDefinition.UserPosition);
        _simConnect.RequestDataOnSimObject(DataRequest.UserPosition, DataDefinition.UserPosition,
            SimConnect.SIMCONNECT_OBJECT_ID_USER, SIMCONNECT_PERIOD.SECOND,
            SIMCONNECT_DATA_REQUEST_FLAG.DEFAULT, 0, 0, 0);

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
                     "N_TAXI_PATHS", "N_TAXI_NAMES",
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
                     "CLOSE TAXI_PARKING",
                     "OPEN TAXI_NAME", "NAME", "CLOSE TAXI_NAME",
                     "OPEN DEPARTURE", "NAME", "N_RUNWAY_TRANSITIONS",
                     "N_ENROUTE_TRANSITIONS", "N_APPROACH_LEGS",
                     "OPEN RUNWAY_TRANSITION", "RUNWAY_NUMBER",
                     "RUNWAY_DESIGNATOR", "N_APPROACH_LEGS",
                     "OPEN APPROACH_LEG", "FIX_ICAO", "FIX_LATITUDE",
                     "FIX_LONGITUDE", "CLOSE APPROACH_LEG",
                     "CLOSE RUNWAY_TRANSITION",
                     "OPEN ENROUTE_TRANSITION", "NAME", "N_APPROACH_LEGS",
                     "OPEN APPROACH_LEG", "FIX_ICAO", "FIX_LATITUDE",
                     "FIX_LONGITUDE", "CLOSE APPROACH_LEG",
                     "CLOSE ENROUTE_TRANSITION",
                     "OPEN APPROACH_LEG", "FIX_ICAO", "FIX_LATITUDE",
                     "FIX_LONGITUDE", "CLOSE APPROACH_LEG",
                     "CLOSE DEPARTURE",
                     "OPEN ARRIVAL", "NAME", "N_RUNWAY_TRANSITIONS",
                     "N_ENROUTE_TRANSITIONS", "N_APPROACH_LEGS",
                     "OPEN RUNWAY_TRANSITION", "RUNWAY_NUMBER",
                     "RUNWAY_DESIGNATOR", "N_APPROACH_LEGS",
                     "OPEN APPROACH_LEG", "FIX_ICAO", "FIX_LATITUDE",
                     "FIX_LONGITUDE", "CLOSE APPROACH_LEG",
                     "CLOSE RUNWAY_TRANSITION",
                     "OPEN ENROUTE_TRANSITION", "NAME", "N_APPROACH_LEGS",
                     "OPEN APPROACH_LEG", "FIX_ICAO", "FIX_LATITUDE",
                     "FIX_LONGITUDE", "CLOSE APPROACH_LEG",
                     "CLOSE ENROUTE_TRANSITION",
                     "OPEN APPROACH_LEG", "FIX_ICAO", "FIX_LATITUDE",
                     "FIX_LONGITUDE", "CLOSE APPROACH_LEG",
                     "CLOSE ARRIVAL",
                     "OPEN APPROACH", "TYPE", "SUFFIX", "RUNWAY_NUMBER",
                     "RUNWAY_DESIGNATOR", "FAF_ICAO", "FAF_ALTITUDE",
                     "N_FINAL_APPROACH_LEGS", "N_MISSED_APPROACH_LEGS",
                     "OPEN FINAL_APPROACH_LEG", "FIX_ICAO",
                     "FIX_LATITUDE", "FIX_LONGITUDE",
                     "CLOSE FINAL_APPROACH_LEG",
                     "OPEN MISSED_APPROACH_LEG", "FIX_ICAO",
                     "FIX_LATITUDE", "FIX_LONGITUDE",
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

        _logger.LogInformation("Data definitions registered + user position and visual-frame tick requested");
    }

    private void OnRecvOpen(SimConnect sender, SIMCONNECT_RECV_OPEN data)
    {
        _connected = true;
        _connectionAttempts = 0;
        _logger.LogInformation("Connected to {SimName} v{Major}.{Minor}.{Build}",
            data.szApplicationName, data.dwApplicationVersionMajor,
            data.dwApplicationVersionMinor, data.dwApplicationBuildMajor);
        RegisterDataDefinitions();
        Connected?.Invoke(this, EventArgs.Empty);
    }

    private void OnRecvQuit(SimConnect sender, SIMCONNECT_RECV data)
    {
        _logger.LogInformation("Sim quit signal received");
        HandleDisconnection();
    }

    private DateTime _lastExceptionLog = DateTime.MinValue;
    private int _suppressedExceptions;
    private void OnRecvException(SimConnect sender, SIMCONNECT_RECV_EXCEPTION data)
    {
        var exceptionName = ((SIMCONNECT_EXCEPTION)data.dwException).ToString();
        // Audit 137: surveillance re-asks every second, so one bad
        // field would otherwise flood the log per object per
        // second (the DATA_ERROR lesson). Log at most 1 per 10 s
        // and count what was suppressed.
        if (DateTime.UtcNow - _lastExceptionLog >= TimeSpan.FromSeconds(10))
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
        else _suppressedExceptions++;
        ExceptionReceived?.Invoke(this, exceptionName);
    }

    private void OnRecvAssignedObjectId(SimConnect sender, SIMCONNECT_RECV_ASSIGNED_OBJECT_ID data)
    {
        _logger.LogDebug("Object assigned: ID={ObjectId}, RequestID={RequestId}",
            data.dwObjectID, data.dwRequestID);
        // Fire trucks are not aircraft: keep their ids for removal
        // on re-dispatch and never report them as aircraft spawns.
        if (data.dwRequestID is 1900 or 1901)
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
                        _fpRunways.Clear();
                        _fpProcedures.Clear();
                        _fpCurrentProcedure = null;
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
                    case SIMCONNECT_FACILITY_DATA_TYPE.DEPARTURE:
                    case SIMCONNECT_FACILITY_DATA_TYPE.ARRIVAL:
                        var fpProc = (FacilityProcedureData)data.Data[0];
                        _fpCurrentProcedure = new FacilityProcedure(
                            (SIMCONNECT_FACILITY_DATA_TYPE)data.Type ==
                                SIMCONNECT_FACILITY_DATA_TYPE.DEPARTURE,
                            fpProc.Name?.Trim() ?? "", 0, new());
                        _fpProcedures.Add(_fpCurrentProcedure);
                        break;
                    case SIMCONNECT_FACILITY_DATA_TYPE.APPROACH_LEG:
                        var fpLeg = (FacilityLegData)data.Data[0];
                        if (_fpCurrentProcedure != null &&
                            Math.Abs(fpLeg.FixLatitude) > 0.01)
                            _fpCurrentProcedure.Legs.Add(
                                new FacilityProcedureLeg(
                                    fpLeg.FixIcao?.Trim() ?? "",
                                    fpLeg.FixLatitude,
                                    fpLeg.FixLongitude));
                        break;
                    case SIMCONNECT_FACILITY_DATA_TYPE.RUNWAY_TRANSITION:
                        var fpRt = (FacilityRunwayTransitionData)data.Data[0];
                        if (_fpCurrentProcedure != null)
                        {
                            _fpCurrentProcedure = _fpCurrentProcedure with
                            {
                                RunwayNumber = fpRt.RunwayNumber
                            };
                            if (_fpProcedures.Count > 0)
                                _fpProcedures[^1] = _fpCurrentProcedure;
                        }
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
                    _currentProcedure = null;
                    _expectedRunways = airport.RunwayCount;
                    _expectedPoints = airport.TaxiPointCount;
                    _expectedPaths = airport.TaxiPathCount;
                    _expectedParkings = airport.TaxiParkingCount;
                    _expectedNames = airport.TaxiNameCount;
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
                        parking.Heading, parking.Radius, kLat, kLon));
                    break;
                case SIMCONNECT_FACILITY_DATA_TYPE.DEPARTURE:
                case SIMCONNECT_FACILITY_DATA_TYPE.ARRIVAL:
                    var proc = (FacilityProcedureData)data.Data[0];
                    _currentProcedure = new FacilityProcedure(
                        (SIMCONNECT_FACILITY_DATA_TYPE)data.Type == SIMCONNECT_FACILITY_DATA_TYPE.DEPARTURE,
                        proc.Name?.Trim() ?? "", 0, new());
                    _facilityProcedures.Add(_currentProcedure);
                    _logger.LogInformation(
                        "🧭 Facility {Kind} {Name}: {Legs} legs",
                        data.Type, proc.Name, proc.ApproachLegs);
                    break;
                case SIMCONNECT_FACILITY_DATA_TYPE.APPROACH_LEG:
                    var leg = (FacilityLegData)data.Data[0];
                    if (_currentProcedure != null &&
                        Math.Abs(leg.FixLatitude) > 0.01)
                        _currentProcedure.Legs.Add(new FacilityProcedureLeg(
                            leg.FixIcao?.Trim() ?? "",
                            leg.FixLatitude, leg.FixLongitude));
                    _logger.LogInformation(
                        "🧭 Procedure leg {Fix} ({Lat:F4}, {Lon:F4})",
                        leg.FixIcao, leg.FixLatitude, leg.FixLongitude);
                    break;
                case SIMCONNECT_FACILITY_DATA_TYPE.RUNWAY_TRANSITION:
                    var rt = (FacilityRunwayTransitionData)data.Data[0];
                    if (_currentProcedure != null)
                        _currentProcedure = _currentProcedure with
                        {
                            RunwayNumber = rt.RunwayNumber
                        };
                    if (_facilityProcedures.Count > 0)
                        _facilityProcedures[^1] = _currentProcedure!;
                    _logger.LogInformation(
                        "🧭 Runway transition RWY {Number} desig {Desig}: {Legs} legs",
                        rt.RunwayNumber, rt.RunwayDesignator, rt.ApproachLegs);
                    break;
                case SIMCONNECT_FACILITY_DATA_TYPE.ENROUTE_TRANSITION:
                    var et = (FacilityEnrouteTransitionData)data.Data[0];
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
                        new List<FacilityTaxiPoint>(),
                        new List<FacilityTaxiPath>(),
                        new List<FacilityParking>(),
                        new List<string>(),
                        new List<FacilityProcedure>(_fpProcedures)));
            PumpFlightPlanAirportQueue(sender);
            return;
        }
        _facilityRequestInFlight = false;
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
            FacilityLayoutReceived?.Invoke(new FacilityAirportLayout(
                _facilityName, _facilityLat, _facilityLon,
                _facilityAltMeters,
                new List<FacilityRunway>(_facilityRunways),
                new List<FacilityTaxiPoint>(_facilityPoints),
                new List<FacilityTaxiPath>(_facilityPaths),
                new List<FacilityParking>(_facilityParkings),
                new List<string>(_facilityNames),
                new List<FacilityProcedure>(_facilityProcedures)));
        }
    }

    // Bias offsets from the airport reference point: X east,
    // Z north, in metres (verified against the satellite map:
    // the opposite sign mirrors the whole graph north-south).
    private (double Lat, double Lon) BiasToLatLon(float biasX, float biasZ)
    {
        var lat = _facilityLat + biasZ / 111320.0;
        var lon = _facilityLon + biasX /
            (111320.0 * Math.Cos(_facilityLat * Math.PI / 180.0));
        return (lat, lon);
    }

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
                PrecipState = (int)position.PrecipState
            });
        }
    }

    private void HandleDisconnection()
    {
        var wasConnected = _connected;
        _connected = false;
        CleanupConnection();
        if (wasConnected)
            Disconnected?.Invoke(this, EventArgs.Empty);
    }

    private void CleanupConnection()
    {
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
            // A layout stream cut by a disconnect never sends its
            // end marker; without this the retry timer would be
            // blocked by the in-flight guard forever.
            _facilityRequestInFlight = false;

            // Commands queued for a dead connection must not run against the
            // next one (stale spawns, stale despawns).
            var dropped = 0;
            while (_commandQueue.TryDequeue(out _)) dropped++;
            if (dropped > 0)
                _logger.LogWarning("Dropped {Count} queued SimConnect commands on disconnect", dropped);
        }
    }

    public void Dispose()
    {
        Stop();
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
    public int PrecipState { get; init; } // mask: 2 rain, 4 snow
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
