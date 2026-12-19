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

    private enum DataDefinition
    {
        UserPosition = 0,
        FrameTick = 1,
        ObjectInfo = 2,
        FacilityAirport = 100
    }

    private enum DataRequest
    {
        UserPosition = 0,
        FrameTick = 1,
        ObjectInfo = 2,
        FacilityAirport = 100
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
        public int RunwayCount;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct FacilityRunwayData
    {
        public float Heading;
        public float LengthMeters;
        public float WidthMeters;
        public int PrimaryNumber;
        public int PrimaryDesignator;
        public int SecondaryNumber;
        public int SecondaryDesignator;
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
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi, Pack = 1)]
    private struct FrameTickData
    {
        public double SimulationTime; // seconds
    }

    public event EventHandler? Connected;
    public event EventHandler? Disconnected;
    public event EventHandler<UserPositionEventArgs>? UserPositionReceived;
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

    /// <summary>Ask the sim for an object's resting height data (1 Hz).</summary>
    public void RequestObjectInfo(uint objectId)
    {
        Enqueue(sc => sc.RequestDataOnSimObject(DataRequest.ObjectInfo,
            DataDefinition.ObjectInfo, objectId, SIMCONNECT_PERIOD.SECOND,
            SIMCONNECT_DATA_REQUEST_FLAG.DEFAULT, 0, 0, 0));
    }

    public bool IsConnected => _connected;

    /// Ask MSFS itself (Facility Data API) for an airport and its
    /// runways. Results are logged; this is the first step of moving
    /// TrafficBrain's data source from external databases to the sim
    /// alone, so only the game is needed.
    public void RequestAirportFacilityData(string icao)
    {
        Enqueue(sc =>
        {
            _logger.LogInformation(
                "🏢 Facility API: requesting {Icao} from MSFS", icao);
            sc.RequestFacilityData(
                DataDefinition.FacilityAirport,
                DataRequest.FacilityAirport, icao, "");
        });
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

    private void RegisterDataDefinitions()
    {
        if (_simConnect == null) return;

        _simConnect.AddToDataDefinition(DataDefinition.UserPosition, "PLANE LATITUDE", "degrees", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
        _simConnect.AddToDataDefinition(DataDefinition.UserPosition, "PLANE LONGITUDE", "degrees", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
        _simConnect.AddToDataDefinition(DataDefinition.UserPosition, "PLANE ALTITUDE", "meters", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
        _simConnect.AddToDataDefinition(DataDefinition.UserPosition, "PLANE HEADING DEGREES TRUE", "degrees", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
        _simConnect.AddToDataDefinition(DataDefinition.UserPosition, "SIMULATION TIME", "seconds", SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
        _simConnect.AddToDataDefinition(DataDefinition.UserPosition, "SIMULATION RATE", "number", SIMCONNECT_DATATYPE.INT32, 0.0f, SimConnect.SIMCONNECT_UNUSED);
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

        // Facility Data definition: airport with nested runways.
        foreach (var field in new[]
                 {
                     "OPEN AIRPORT", "NAME64", "LATITUDE", "LONGITUDE",
                     "N_RUNWAYS",
                     "OPEN RUNWAY", "HEADING", "LENGTH", "WIDTH",
                     "PRIMARY_NUMBER", "PRIMARY_DESIGNATOR",
                     "SECONDARY_NUMBER", "SECONDARY_DESIGNATOR",
                     "CLOSE RUNWAY", "CLOSE AIRPORT"
                 })
            _simConnect.AddToFacilityDefinition(
                DataDefinition.FacilityAirport, field);
        _simConnect.RegisterFacilityDataDefineStruct<FacilityAirportData>(
            SIMCONNECT_FACILITY_DATA_TYPE.AIRPORT);
        _simConnect.RegisterFacilityDataDefineStruct<FacilityRunwayData>(
            SIMCONNECT_FACILITY_DATA_TYPE.RUNWAY);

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

    private void OnRecvException(SimConnect sender, SIMCONNECT_RECV_EXCEPTION data)
    {
        var exceptionName = ((SIMCONNECT_EXCEPTION)data.dwException).ToString();
        _logger.LogWarning("SimConnect exception: {Exception} (SendID={SendID}, Index={Index})",
            exceptionName, data.dwSendID, data.dwIndex);
        ExceptionReceived?.Invoke(this, exceptionName);
    }

    private void OnRecvAssignedObjectId(SimConnect sender, SIMCONNECT_RECV_ASSIGNED_OBJECT_ID data)
    {
        _logger.LogDebug("Object assigned: ID={ObjectId}, RequestID={RequestId}",
            data.dwObjectID, data.dwRequestID);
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
            switch ((SIMCONNECT_FACILITY_DATA_TYPE)data.Type)
            {
                case SIMCONNECT_FACILITY_DATA_TYPE.AIRPORT:
                    var airport = (FacilityAirportData)data.Data[0];
                    _logger.LogInformation(
                        "🏢 Facility API airport: {Name} " +
                        "({Lat:F4}, {Lon:F4}), {Runways} runways",
                        airport.Name, airport.Latitude,
                        airport.Longitude, airport.RunwayCount);
                    break;
                case SIMCONNECT_FACILITY_DATA_TYPE.RUNWAY:
                    var runway = (FacilityRunwayData)data.Data[0];
                    _logger.LogInformation(
                        "🏢 Facility API runway {Primary}/{Secondary}: " +
                        "{Length:F0} m x {Width:F0} m, heading {Heading:F0}",
                        RunwayEndName(runway.PrimaryNumber,
                                      runway.PrimaryDesignator),
                        RunwayEndName(runway.SecondaryNumber,
                                      runway.SecondaryDesignator),
                        runway.LengthMeters, runway.WidthMeters,
                        runway.Heading);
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
        _logger.LogInformation("🏢 Facility API: airport data complete");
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

        if (data.dwRequestID == (uint)DataRequest.ObjectInfo)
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
                SimulationRate = position.SimulationRate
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
