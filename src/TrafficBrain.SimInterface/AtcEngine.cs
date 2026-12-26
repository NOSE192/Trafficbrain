using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TrafficBrain.SimInterface;

/// <summary>
/// Test 191: universal, offline ATC brain (P1 audit 6/10).
///
/// The engine is deliberately independent from SimConnect and WPF. Program
/// publishes a fleet snapshot at 2 Hz and consumes decisions; AircraftManager
/// remains the only owner of kinematics and the state machine. The same
/// rules scale from a one-runway regional field to a multi-runway hub: the
/// airport snapshot only changes how many control positions are combined,
/// sector names/frequencies and the amount of sequencing pressure.
///
/// Important runway rule (Jon, 2026-12-26): an aircraft physically on the
/// runway does not automatically mean the next arrival cannot land. Tower
/// uses anticipated separation: landing clearance is issued when the runway
/// is predicted to be vacated, with wake and safety buffers, before the
/// arrival crosses the threshold. If that prediction stops being true, the
/// arrival is ordered around while there is still height/time to fly it.
/// </summary>
public enum AtcPosition
{
    Delivery, Apron, Ground, Tower, Departure, Approach, Area,
    Regional, National, International
}

public enum AtcAirportScale
{
    Small, Regional, National, InternationalHub
}

public enum AtcClearanceKind
{
    None, IfrClearance, Pushback, Taxi, LineUp, Takeoff, Landing,
    Vacate, CrossRunway, Hold, Climb, Descend, Heading, Speed,
    Direct, GoAround, FrequencyChange, Information
}

public enum AtcRequestKind
{
    Unknown, Pushback, Taxi, Takeoff, Landing, Climb, Descend,
    Heading, Speed, Direct, Runway, WeatherDeviation, Priority,
    Emergency, Hold, FrequencyChange, SquawkIdent, Information,
    GoAround
}

public enum AtcAuthorizationState
{
    Requested, Issued, Readback, Executing, Completed,
    Cancelled, Superseded
}

public enum AtcRunwayConfigState
{
    Active, Proposed, Evaluating, ProtectingCommitted,
    Applying
}

public enum AtcWakeOperation
{
    ArrivalArrival, DepartureDeparture,
    DepartureArrival, ArrivalDeparture
}

/// Weather as it applies to one runway end. MSFS env data has no
/// convective-cell position, so Program publishes the measurable
/// components per runway instead of inventing a cell; the engine
/// then restricts that runway/operation/type, not the whole field.
public sealed record AtcRunwayWeather(
    string Runway, double HeadingDeg, double HeadwindKt,
    double CrosswindKt, double TailwindKt, double GustKt,
    int PrecipState, double PrecipRate, double VisibilityMeters);

public sealed record AtcAirportSnapshot(
    string Ident, string Name, string Runway,
    int RunwayEnds, int ParkingCount, int TaxiEdgeCount,
    double WindDirectionDeg, double WindKt, double QnhHpa,
    double VisibilityMeters, double TemperatureC,
    // Test 186: segregated parallel configuration. Runway stays
    // the legacy primary; arrivals/departures may differ. A
    // crossing/close-parallel pair is listed as dependent and
    // shares one protected timeline despite different names.
    string ArrivalRunway = "", string DepartureRunway = "",
    string[]? ActiveRunways = null,
    string[]? DependentRunways = null,
    int PrecipState = 2, double PrecipRate = 0,
    double WindGustKt = 0,
    AtcRunwayConfigState ConfigurationState =
        AtcRunwayConfigState.Active,
    string ProposedArrivalRunway = "",
    string ProposedDepartureRunway = "",
    AtcRunwayWeather[]? RunwayWeather = null);

public sealed record AtcFlightSnapshot(
    string Key, string Callsign, string RadioCallsign,
    string AirlineIcao, string TypeIcao, char WakeCategory,
    AircraftManager.AircraftState State,
    double Lat, double Lon, double AltitudeFt, double SpeedKt,
    double HeadingDeg, string Origin, string Destination,
    string Stand, int Squawk,
    double? DistanceToThresholdM, double? EtaThresholdSec,
    string? GroundBlock, string? NextGroundBlock,
    int GroundPriority, DateTime? TurnaroundReadyUtc,
    bool Emergency = false, bool UserAircraft = false,
    string[]? PlanLegs = null, bool External = false,
    string AssignedRunway = "",
    // Test 191: three separate conditions, never conflated.
    // (1) Approach minima: SIMULATED_DECISION_HEIGHT (not a
    // published DA/DH) + visual reference acquired.
    // (2) ATC landing clearance. (3) Runway safety (occupancy,
    // wake, weather). MAPt distance only counts when a real
    // published MAPt exists; threshold distance is NOT a MAPt.
    double? HeightAboveThresholdFt = null,
    double VerticalSpeedFpm = 0,
    double SimulatedDecisionHeightFt = 200,
    bool VisualReferenceAcquired = true,
    double? MissedApproachPointDistanceM = null,
    bool MissedApproachPointIsPublished = false,
    string ApproachName = "",
    string[]? MissedApproachLegs = null,
    double MaxCrosswindKt = 35, double MaxTailwindKt = 10);

public sealed record AtcVoiceProfile(
    string Accent, string Language, string PiperModelHint,
    double Pitch, double Rate, string SpeakerKey);

public sealed record AtcTransmission(
    DateTime AtUtc, AtcPosition Position, double FrequencyMhz,
    string Speaker, string Text, bool IsPilot,
    AtcVoiceProfile Voice, int Priority, DateTime ExpiresUtc)
{
    public string Display =>
        $"{AtUtc:HH:mm:ss} {Position} {FrequencyMhz:F3}  " +
        $"{Speaker}: {Text}";
}

public sealed record AtcStrip(
    string Key, string Callsign, string TypeIcao, char WakeCategory,
    AtcPosition Position, double FrequencyMhz, string State,
    string Clearance, string Reason, string Stand,
    string Origin, string Destination, int Squawk,
    int Sequence, DateTime? ReadyUtc)
{
    public string Display =>
        $"{Position,-9} {FrequencyMhz:F3}  {Callsign,-9} " +
        $"{TypeIcao,-5} W{WakeCategory}  {State,-16}  " +
        $"{Clearance}  [{Reason}]";
}

public sealed record AtcDecision(
    string Key, bool GroundHold, bool LineUpCleared,
    bool TakeoffCleared, bool LandingCleared, bool GoAroundOrdered,
    double? SpeedCapKt, string Reason, AtcPosition Position);

public sealed record AtcTickResult(
    IReadOnlyList<AtcStrip> Strips,
    IReadOnlyList<AtcDecision> Decisions,
    IReadOnlyList<AtcTransmission> Transmissions,
    AtcAirportScale Scale, string Summary);

public sealed record AtcCustomDecision(
    bool Approved, AtcRequestKind Kind, string Response,
    string Readback, AtcClearanceKind Action,
    double? Value, string? TextValue, string Reason);

public sealed class AtcEngine
{
    private sealed class FlightMemory
    {
        public required AtcFlightSnapshot Last;
        public AtcPosition Position;
        public string Clearance = "—";
        public string Reason = "strip created";
        public DateTime FirstSeenUtc;
        public DateTime StateSinceUtc;
        public DateTime? ClearanceDelayedUntilUtc;
        public string LastTransmissionKey = "";
        public bool LandingClearanceIssued;
        public bool TakeoffClearanceIssued;
        public bool GoAroundIssued;
        public int Sequence;
        public DateTime? RunwaySinceUtc;
        public Dictionary<AtcClearanceKind, Authorization> Authorizations =
            new();
        public bool WakeEventRecorded;
    }

    private sealed class Authorization
    {
        public required AtcClearanceKind Kind;
        public required AtcAuthorizationState State;
        public required string Runway;
        public required string Text;
        public required DateTime IssuedUtc;
        public int Version;
        public string ReadbackText = "";
        public bool ReadbackCorrect;
    }

    private sealed class Learning
    {
        public Dictionary<string, double> RunwayOccupancySec { get; set; } = new();
        public Dictionary<string, int> Samples { get; set; } = new();
    }

    private readonly Dictionary<string, FlightMemory> _flights =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly List<AtcTransmission> _pending = new();
    private Learning _learning = new();
    private AtcAirportSnapshot _airport = new(
        "", "", "", 0, 0, 0, 0, 0, 1013, 10000, 15);
    private DateTime _lastTickUtc = DateTime.MinValue;
    private string _configKey = "";
    // Last wake-generating event per runway timeline key:
    // departure liftoff / arrival touchdown, for
    // departure-departure and arrival-departure separation
    // after the leader has already vacated.
    private readonly Dictionary<string,
        (char Wake, DateTime AtUtc, bool Departure, string Key,
         string Runway)>
        _lastWakeEvent = new(StringComparer.OrdinalIgnoreCase);

    public bool Enabled { get; set; } = true;
    public double HumanErrorRate { get; set; } = 0.03;
    public AtcAirportScale Scale { get; private set; } =
        AtcAirportScale.Small;
    public IReadOnlyDictionary<AtcPosition, double> Frequencies =>
        _frequencies;
    private Dictionary<AtcPosition, double> _frequencies = new();

    /// Legacy summary only: some runway/operation is restricted.
    /// Decisions use RunwayWeatherRestriction below (per runway,
    /// per operation, per aircraft limits), never this blanket.
    public bool StormSuspended =>
        _airport.RunwayWeather is { Length: > 0 } rw
            ? rw.Any(w => WeatherSeverity(w) >= 2)
            : WeatherSeverity(null) >= 2;

    private int WeatherSeverity(AtcRunwayWeather? w)
    {
        var precip = w?.PrecipState ?? _airport.PrecipState;
        var rate = w?.PrecipRate ?? _airport.PrecipRate;
        var vis = w?.VisibilityMeters ?? _airport.VisibilityMeters;
        var gust = w?.GustKt ?? _airport.WindGustKt;
        // Precip is a bit mask (2 none, 4 rain, 8 snow).
        if (((precip & 4) != 0 && rate >= 3) || gust >= 45 ||
            vis < 550) return 2;
        if ((precip & 12) != 0 || vis < 1500 || gust >= 35)
            return 1;
        return 0;
    }

    private AtcRunwayWeather? WeatherFor(string runway) =>
        _airport.RunwayWeather?.FirstOrDefault(w =>
            string.Equals(w.Runway, runway,
                StringComparison.OrdinalIgnoreCase));

    /// Null = usable. A strong headwind alone no longer closes
    /// the airport; cross/tail components are judged against
    /// this aircraft's limits on this runway end. Heavy precip
    /// suspends departures on the affected runway and makes an
    /// arrival expect a go-around; low-vis precip restricts
    /// arrivals. No universal storm distance is invented: the
    /// sim gives no cell position to measure one from.
    private string? RunwayWeatherRestriction(
        AtcFlightSnapshot f, bool arrival)
    {
        var runway = RunwayFor(f);
        var w = WeatherFor(runway);
        var cross = w?.CrosswindKt ?? 0;
        var tail = w?.TailwindKt ?? 0;
        var gustCross = cross > 0 && _airport.WindKt > 0
            ? cross * Math.Max(1,
                (w?.GustKt ?? _airport.WindGustKt) /
                Math.Max(1, _airport.WindKt)) : cross;
        if (gustCross > f.MaxCrosswindKt)
            return $"runway {runway} crosswind {gustCross:F0} kt " +
                   $"above {f.TypeIcao} limit {f.MaxCrosswindKt:F0}";
        if (tail > f.MaxTailwindKt)
            return $"runway {runway} tailwind {tail:F0} kt " +
                   $"above {f.TypeIcao} limit {f.MaxTailwindKt:F0}";
        var sev = WeatherSeverity(w);
        if (sev >= 2)
            return arrival
                ? $"runway {runway} thunderstorm/windshear"
                : $"runway {runway} departures suspended · " +
                  "thunderstorm/windshear";
        if (sev == 1 && arrival &&
            (w?.VisibilityMeters ?? _airport.VisibilityMeters) < 800)
            return $"runway {runway} visibility below approach minima";
        return null;
    }
    public string ArrivalRunway => string.IsNullOrWhiteSpace(
        _airport.ArrivalRunway) ? _airport.Runway :
        _airport.ArrivalRunway;
    public string DepartureRunway => string.IsNullOrWhiteSpace(
        _airport.DepartureRunway) ? _airport.Runway :
        _airport.DepartureRunway;
    private string RunwayFor(AtcFlightSnapshot f) =>
        !string.IsNullOrWhiteSpace(f.AssignedRunway)
            ? f.AssignedRunway
            : IsArrival(f) ? ArrivalRunway : DepartureRunway;
    private bool RunwaysDependent(string a, string b)
    {
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
            return true;
        var dep = _airport.DependentRunways;
        return dep != null && dep.Contains(a,
                   StringComparer.OrdinalIgnoreCase) &&
               dep.Contains(b, StringComparer.OrdinalIgnoreCase);
    }
    private bool SameTimeline(AtcFlightSnapshot a,
        AtcFlightSnapshot b) =>
        RunwaysDependent(RunwayFor(a), RunwayFor(b));

    public void ConfigureAirport(AtcAirportSnapshot airport)
    {
        if (!string.Equals(_airport.Ident, airport.Ident,
                StringComparison.OrdinalIgnoreCase) &&
            airport.Ident.Length > 0)
        {
            _flights.Clear();
            _pending.Clear();
        }
        var newConfigKey = airport.Ident + "|" +
            airport.ArrivalRunway + "|" + airport.DepartureRunway;
        if (_configKey.Length > 0 && newConfigKey != _configKey)
        {
            // Configuration transition by PHASE (Test 191):
            // future authorizations die and re-issue against
            // the new picture, but a committed final keeps its
            // landing clearance and a rolling departure keeps
            // its take-off clearance: cancelling those silently
            // would strand an aircraft mid-manoeuvre. Program
            // decides go-around/re-route; ATC never just erases.
            foreach (var mem in _flights.Values)
            {
                var st = mem.Last.State;
                var committedArrival = st is
                    AircraftManager.AircraftState.Final or
                    AircraftManager.AircraftState.FinalApproach or
                    AircraftManager.AircraftState.Landing or
                    AircraftManager.AircraftState.Rollout or
                    AircraftManager.AircraftState.RunwayExit;
                var rollingDeparture = st is
                    AircraftManager.AircraftState.Takeoff or
                    AircraftManager.AircraftState.TakingOff or
                    AircraftManager.AircraftState.RejectedTakeoff;
                if (!committedArrival)
                {
                    CancelAuthorization(mem, AtcClearanceKind.Landing);
                    mem.LandingClearanceIssued = false;
                }
                if (!rollingDeparture)
                {
                    // Line-up has not started rolling: cancel
                    // line-up + any take-off clearance.
                    CancelAuthorization(mem, AtcClearanceKind.LineUp);
                    CancelAuthorization(mem, AtcClearanceKind.Takeoff);
                    mem.TakeoffClearanceIssued = false;
                }
                mem.LastTransmissionKey = "";
            }
            // Wake events survive a configuration change: the
            // vortices do not care which end is now active.
            // WakeWaitSec matches dependent/opposite ends.
        }
        _configKey = newConfigKey;
        _airport = airport;
        // Auditoría 184: una pista normal tiene 2 ends; contar
        // pistas (ends/2), no ends, o Small era inalcanzable.
        var runways = Math.Max(1, airport.RunwayEnds / 2);
        Scale = airport.ParkingCount >= 180 || runways >= 3
            ? AtcAirportScale.InternationalHub
            : airport.ParkingCount >= 80 || runways >= 2
                ? AtcAirportScale.National
                : airport.ParkingCount >= 28
                    ? AtcAirportScale.Regional
                    : AtcAirportScale.Small;
        _frequencies = BuildFrequencies(airport.Ident);
    }


    private static bool SamePhysicalRunway(string a, string b)
    {
        // 24R <-> 06L, 09 <-> 27: opposite ends, same pavement.
        static (int Num, char Suffix) Parse(string r)
        {
            r = r.Trim().ToUpperInvariant();
            var digits = new string(r.TakeWhile(char.IsDigit).ToArray());
            var suffix = r.Length > digits.Length ? r[^1] : '\0';
            return (int.TryParse(digits, out var n) ? n : -1, suffix);
        }
        var (na, sa) = Parse(a); var (nb, sb) = Parse(b);
        if (na < 0 || nb < 0) return false;
        var mirrored = (sa, sb) switch
        {
            ('L', 'R') or ('R', 'L') or ('C', 'C') => true,
            ('\0', '\0') => true,
            _ => false
        };
        return mirrored && Math.Abs(na - nb) == 18;
    }

    private double WakeWaitSec(AtcFlightSnapshot f, DateTime now,
        bool followerArrival = false)
    {
        // Wake after the leader vacated (occupancy handled
        // separately). Events survive configuration changes
        // and apply across dependent / opposite ends.
        var runway = RunwayFor(f);
        var wait = 0.0;
        foreach (var ev in _lastWakeEvent.Values)
        {
            if (ev.Key == f.Key) continue;
            if (!RunwaysDependent(ev.Runway, runway) &&
                !SamePhysicalRunway(ev.Runway, runway)) continue;
            var op = (ev.Departure, followerArrival) switch
            {
                (true, true) => AtcWakeOperation.DepartureArrival,
                (true, false) => AtcWakeOperation.DepartureDeparture,
                (false, true) => AtcWakeOperation.ArrivalArrival,
                _ => AtcWakeOperation.ArrivalDeparture
            };
            var need = WakeSeparationSec(op, ev.Wake,
                f.WakeCategory, f.SpeedKt);
            wait = Math.Max(wait,
                need - (now - ev.AtUtc).TotalSeconds);
        }
        return Math.Max(0, wait);
    }

    // ---- Authorization state machine (P1) ----
    // Every clearance has a state and version. Issuing the same
    // clearance for the same runway again is a no-op (no duplicate
    // transmission); a contradictory clearance cancels/supersedes
    // the old one explicitly (go-around kills landing, take-off
    // supersedes line-up, hold-short kills both).
    private bool IssueAuthorization(FlightMemory mem,
        AtcClearanceKind kind, string runway, string text,
        DateTime now, bool readbackExpected = true)
    {
        if (mem.Authorizations.TryGetValue(kind, out var old) &&
            old.State is AtcAuthorizationState.Issued or
                AtcAuthorizationState.Readback or
                AtcAuthorizationState.Executing &&
            string.Equals(old.Runway, runway,
                StringComparison.OrdinalIgnoreCase) &&
            old.Text == text)
            return false; // duplicate: already issued
        // Contradictions.
        if (kind == AtcClearanceKind.GoAround)
            CancelAuthorization(mem, AtcClearanceKind.Landing);
        if (kind == AtcClearanceKind.Landing)
            CancelAuthorization(mem, AtcClearanceKind.GoAround);
        if (kind == AtcClearanceKind.Takeoff &&
            mem.Authorizations.TryGetValue(AtcClearanceKind.LineUp,
                out var lu))
            lu.State = AtcAuthorizationState.Superseded;
        if (kind == AtcClearanceKind.Hold)
        {
            CancelAuthorization(mem, AtcClearanceKind.LineUp);
            CancelAuthorization(mem, AtcClearanceKind.Takeoff);
        }
        if (kind is AtcClearanceKind.Taxi or
                AtcClearanceKind.Pushback)
            CancelAuthorization(mem, AtcClearanceKind.Hold);
        if (kind == AtcClearanceKind.LineUp)
            CancelAuthorization(mem, AtcClearanceKind.Hold);
        mem.Authorizations[kind] = new Authorization
        {
            Kind = kind,
            // Issued is not read back: Readback is only
            // reached when Transmit validates the pilot's
            // actual (simulated) readback, Test 191.
            State = AtcAuthorizationState.Issued,
            Runway = runway, Text = text, IssuedUtc = now,
            Version = (old?.Version ?? 0) + 1
        };
        return true;
    }

    private static void CancelAuthorization(FlightMemory mem,
        AtcClearanceKind kind)
    {
        if (mem.Authorizations.TryGetValue(kind, out var a) &&
            a.State is AtcAuthorizationState.Issued or
                AtcAuthorizationState.Readback or
                AtcAuthorizationState.Executing or
                AtcAuthorizationState.Requested)
            a.State = AtcAuthorizationState.Cancelled;
    }

    private static void CompleteAuthorization(FlightMemory mem,
        AtcClearanceKind kind)
    {
        if (mem.Authorizations.TryGetValue(kind, out var a) &&
            a.State is AtcAuthorizationState.Issued or
                AtcAuthorizationState.Readback or
                AtcAuthorizationState.Executing)
            a.State = AtcAuthorizationState.Completed;
    }

    private static string AuthorizationTag(FlightMemory mem)
    {
        var live = mem.Authorizations.Values
            .Where(a => a.State is AtcAuthorizationState.Issued or
                AtcAuthorizationState.Readback or
                AtcAuthorizationState.Executing)
            .OrderByDescending(a => a.IssuedUtc).FirstOrDefault();
        return live == null ? ""
            : $" [{live.Kind}:{live.State} v{live.Version}]";
    }

    public AtcTickResult Tick(DateTime nowUtc,
        IReadOnlyList<AtcFlightSnapshot> fleet)
    {
        if (!Enabled)
            return new AtcTickResult(Array.Empty<AtcStrip>(),
                Array.Empty<AtcDecision>(),
                Array.Empty<AtcTransmission>(), Scale,
                "ATC OFF — plane awareness only");
        _lastTickUtc = nowUtc;

        var live = fleet.Where(f =>
            f.State != AircraftManager.AircraftState.NotSpawned)
            .ToList();
        var liveKeys = live.Select(f => f.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var gone in _flights.Keys
                     .Where(k => !liveKeys.Contains(k)).ToList())
            _flights.Remove(gone);

        foreach (var f in live)
        {
            if (!_flights.TryGetValue(f.Key, out var mem))
            {
                mem = new FlightMemory
                {
                    Last = f, FirstSeenUtc = nowUtc,
                    StateSinceUtc = nowUtc,
                    Position = PositionFor(f.State)
                };
                _flights[f.Key] = mem;
                if (f.State == AircraftManager.AircraftState.Parked)
                    IssueIfrClearance(nowUtc, f, mem);
            }
            if (IsRunwayOccupant(f) && mem.RunwaySinceUtc == null)
                mem.RunwaySinceUtc = nowUtc;
            if (mem.Last.State != f.State)
            {
                RecordRunwayOccupancy(mem, f, nowUtc);
                if (!IsRunwayOccupant(f)) mem.RunwaySinceUtc = null;
                // Nueva salida tras escala: la transmisión de
                // line-up debe volver a locutarse.
                if (f.State == AircraftManager.AircraftState.Parked)
                    mem.LastTransmissionKey = "";
                mem.StateSinceUtc = nowUtc;
                if (f.State is AircraftManager.AircraftState.FinalApproach
                    or AircraftManager.AircraftState.Final)
                {
                    mem.LandingClearanceIssued = false;
                    mem.GoAroundIssued = false;
                }
                if (f.State == AircraftManager.AircraftState.HoldingShort)
                    mem.TakeoffClearanceIssued = false;
                if (f.State is AircraftManager.AircraftState.Takeoff or
                        AircraftManager.AircraftState.TakingOff)
                {
                    CompleteAuthorization(mem,
                        AtcClearanceKind.LineUp);
                    if (mem.Authorizations.TryGetValue(
                            AtcClearanceKind.Takeoff, out var tk))
                        tk.State = AtcAuthorizationState.Executing;
                }
                if (f.State is AircraftManager.AircraftState.Rollout or
                        AircraftManager.AircraftState.RunwayExit)
                    CompleteAuthorization(mem,
                        AtcClearanceKind.Landing);
                if (f.State == AircraftManager.AircraftState.GoAround)
                {
                    CancelAuthorization(mem,
                        AtcClearanceKind.Landing);
                    if (mem.Authorizations.TryGetValue(
                            AtcClearanceKind.GoAround, out var ga))
                        ga.State = AtcAuthorizationState.Executing;
                }
            }
            // Wake events (Test 191 cases): liftoff, touchdown,
            // bounce (Rollout->Landing re-touches: clock
            // restarts), balked landing / go-around from final
            // (vortices were generated on approach), and RTO
            // (no liftoff wake; occupancy blocks instead).
            var prevState = mem.Last.State;
            void RecordWake(bool departure) =>
                _lastWakeEvent[RunwayFor(f)] = (f.WakeCategory,
                    nowUtc, departure, f.Key, RunwayFor(f));
            if (f.State == AircraftManager.AircraftState.TakingOff &&
                !mem.WakeEventRecorded)
            { mem.WakeEventRecorded = true; RecordWake(true); }
            if (f.State == AircraftManager.AircraftState.Rollout &&
                prevState != AircraftManager.AircraftState.Rollout)
            { mem.WakeEventRecorded = true; RecordWake(false); }
            if (f.State == AircraftManager.AircraftState.Landing &&
                prevState == AircraftManager.AircraftState.Rollout)
                RecordWake(false); // bounce: fresh touchdown
            if (f.State == AircraftManager.AircraftState.GoAround &&
                prevState is AircraftManager.AircraftState.Final or
                    AircraftManager.AircraftState.FinalApproach or
                    AircraftManager.AircraftState.Landing or
                    AircraftManager.AircraftState.Rollout)
                RecordWake(false); // balked / touch-and-go wake
            if (f.State ==
                    AircraftManager.AircraftState.RejectedTakeoff &&
                _lastWakeEvent.TryGetValue(RunwayFor(f), out var rtoEv) &&
                rtoEv.Key == f.Key && rtoEv.Departure)
                _lastWakeEvent.Remove(RunwayFor(f)); // never lifted off
            if (f.State is AircraftManager.AircraftState.Parked or
                    AircraftManager.AircraftState.Complete or
                    AircraftManager.AircraftState.HoldingShort or
                    AircraftManager.AircraftState.FinalApproach)
                mem.WakeEventRecorded = false;
            mem.Last = f;
            mem.Position = PositionFor(f.State);
        }

        var groundHolds = GroundBlockHolds(live);
        var decisions = new List<AtcDecision>();
        var strips = new List<AtcStrip>();

        // Runway timeline. Occupants are predicted, not merely
        // observed: this is what allows a departure between two
        // arrivals, and an arrival to be cleared while the
        // preceding aircraft is still vacating.
        var occupants = live.Where(IsRunwayOccupant).ToList();
        // Emergencia/prioridad mandan en la secuencia, no solo
        // en el strip (auditoría 185). ETA desconocido/no
        // finito = obstáculo: ordena primero y bloquea.
        // Unknown ETA sorts LAST (Test 192): -1 made an
        // ETA-less strip the phantom leader of every final
        // and cancelled real landing clearances.
        static double EtaKey(AtcFlightSnapshot f) =>
            f.EtaThresholdSec is { } e && double.IsFinite(e)
                ? e : double.MaxValue;
        // Physical sequence (P1): an emergency behind another
        // arrival cannot land first by reordering a list. Order
        // is ETA/distance on the same timeline; emergency and
        // priority change the PLAN around that geometry (leader
        // expedited, no departure inserted, follower protected),
        // never the geometry itself.
        var arrivals = live.Where(IsArrival)
            .OrderBy(EtaKey)
            .ThenBy(f => f.DistanceToThresholdM ?? double.MaxValue)
            .ToList();
        // Departures at the holding point can be re-sequenced
        // (nobody has entered the runway yet); an aircraft
        // already lined up keeps its physical place.
        var departures = live.Where(f => f.State is
                AircraftManager.AircraftState.HoldingShort or
                AircraftManager.AircraftState.LineUp)
            .OrderByDescending(f => f.State ==
                AircraftManager.AircraftState.LineUp)
            .ThenByDescending(f => f.Emergency)
            .ThenBy(f => f.GroundPriority).ToList();
        // Sequence is per protected runway timeline: segregated
        // parallels sequence independently; crossing/close pairs
        // were marked dependent by Program and sequence together.
        foreach (var group in arrivals.GroupBy(f =>
                     string.Join("+", arrivals
                         .Where(o => SameTimeline(f, o))
                         .Select(RunwayFor)
                         .Distinct(StringComparer.OrdinalIgnoreCase)
                         .OrderBy(x => x))))
        {
            var ordered = group.ToList();
            for (var i = 0; i < ordered.Count; i++)
                _flights[ordered[i].Key].Sequence = i + 1;
        }
        foreach (var group in departures.GroupBy(f =>
                     string.Join("+", departures
                         .Where(o => SameTimeline(f, o))
                         .Select(RunwayFor)
                         .Distinct(StringComparer.OrdinalIgnoreCase)
                         .OrderBy(x => x))))
        {
            var ordered = group.ToList();
            for (var i = 0; i < ordered.Count; i++)
                _flights[ordered[i].Key].Sequence = i + 1;
        }
        var predictedRunwayClearSec = occupants.Count == 0
            ? 0
            : occupants.Max(f => PredictedRunwayClearSec(f, nowUtc));

        foreach (var f in live)
        {
            var mem = _flights[f.Key];
            var groundHold = groundHolds.TryGetValue(f.Key, out var why);
            var lineUp = false;
            var takeoff = false;
            var landing = false;
            var goAround = false;
            double? speedCap = null;
            var reason = "sequence normal";
            var runway = RunwayFor(f);
            var relOccupants = occupants
                .Where(o => SameTimeline(f, o)).ToList();
            var relArrivals = arrivals
                .Where(o => SameTimeline(f, o)).ToList();
            var relDepartures = departures
                .Where(o => SameTimeline(f, o)).ToList();
            var relClearSec = relOccupants.Count == 0 ? 0 :
                relOccupants.Max(o =>
                    PredictedRunwayClearSec(o, nowUtc));
            var firstArrivalEta = relArrivals.Count == 0
                ? (double?)null
                : EtaKey(relArrivals[0]) == double.MaxValue
                    ? (double?)null : EtaKey(relArrivals[0]);

            if (groundHold)
                reason = why!;
            else if (f.State == AircraftManager.AircraftState.Parked)
            {
                var ready = !f.TurnaroundReadyUtc.HasValue ||
                            f.TurnaroundReadyUtc.Value <= nowUtc;
                reason = ready
                    ? "ready for pushback on request"
                    : $"static turnaround until " +
                      $"{f.TurnaroundReadyUtc:HH:mm}Z";
                mem.Clearance = ready ? "DEL clearance issued" :
                    "DEL clearance issued · turnaround";
            }
            else if (f.State == AircraftManager.AircraftState.Complete)
            {
                var ready = !f.TurnaroundReadyUtc.HasValue ||
                            f.TurnaroundReadyUtc.Value <= nowUtc;
                reason = ready ? "turnaround complete · ready"
                    : $"static turnaround until " +
                      $"{f.TurnaroundReadyUtc:HH:mm}Z";
                mem.Clearance = ready ? "ready for departure" :
                    "parked · static turnaround";
            }
            else if (f.State is AircraftManager.AircraftState.TaxiOut
                     or AircraftManager.AircraftState.TaxiIn
                     or AircraftManager.AircraftState.Pushback
                     or AircraftManager.AircraftState.Towing)
            {
                mem.Clearance = "taxi approved";
                reason = "ground blocks reserved current + next";
                speedCap = Scale == AtcAirportScale.InternationalHub
                    ? 18 : 22;
            }
            else if (f.State ==
                     AircraftManager.AircraftState.HoldingShort)
            {
                var first = relDepartures.FirstOrDefault()?.Key == f.Key;
                var departureNeed = PredictedDepartureOccupancySec(f);
                var wake = relArrivals.FirstOrDefault() is { } arr
                    ? WakeSeparationSec(
                        AtcWakeOperation.DepartureArrival,
                        f.WakeCategory, arr.WakeCategory,
                        arr.SpeedKt)
                    : 0;
                var wxDep = RunwayWeatherRestriction(f, false);
                // Emergency arrival behind traffic: no departure
                // is inserted ahead of it even if a gap exists.
                var emergencyInbound = relArrivals.Any(a =>
                    a.Emergency);
                var wakeWait = WakeWaitSec(f, nowUtc);
                lineUp = first && relOccupants.Count == 0 &&
                    wxDep == null && !emergencyInbound &&
                    wakeWait <= 0 &&
                    (!firstArrivalEta.HasValue ||
                     firstArrivalEta.Value >
                     departureNeed + wake + SafetyBufferSec());
                if (lineUp && HumanDelayActive(nowUtc, f, mem,
                        "lineup"))
                {
                    lineUp = false;
                    reason = "controller workload · short delay";
                }
                mem.Clearance = lineUp
                    ?  $"line up runway {runway}"
                    :  $"hold short runway {runway}";
                reason = lineUp
                    ? "departure gap fits before arrival"
                    : !first ? "departure sequence"
                    : wxDep != null ? wxDep
                    : emergencyInbound
                        ? "emergency arrival · departure held"
                    : wakeWait > 0
                        ? $"wake separation · {wakeWait:F0} s"
                    : relOccupants.Count > 0
                        ? $"runway occupied · clear in " +
                          $"{relClearSec:F0} s"
                        : $"arrival in {firstArrivalEta:F0} s · " +
                          $"departure needs {departureNeed:F0} s";
                if (!lineUp)
                    IssueAuthorization(mem, AtcClearanceKind.Hold,
                        runway, mem.Clearance, nowUtc,
                        readbackExpected: false);
                if (lineUp && IssueAuthorization(mem,
                        AtcClearanceKind.LineUp, runway,
                        mem.Clearance, nowUtc))
                    TransmitOnce(nowUtc, f, mem, "lineup",
                        $"{SpokenCallsign(f)}, runway " +
                        $"{SpokenRunway(runway)}, line up " +
                        "and wait.", AtcPosition.Tower, 80,
                        readback: $"Line up and wait runway " +
                            $"{SpokenRunway(runway)}, " +
                            $"{SpokenCallsign(f)}.");
            }
            else if (f.State == AircraftManager.AircraftState.LineUp)
            {
                var departureNeed = PredictedDepartureOccupancySec(f);
                var wakeDep = relArrivals.FirstOrDefault() is { } arrDep
                    ? WakeSeparationSec(
                        AtcWakeOperation.DepartureArrival,
                        f.WakeCategory, arrDep.WakeCategory,
                        arrDep.SpeedKt)
                    : 0;
                var wxTakeoff = RunwayWeatherRestriction(f, false);
                // Test 199: wake clock also gates LineUp ->
                // takeoff. HoldingShort checked WakeWaitSec,
                // this door did not, so an aircraft lined up
                // early (custom request) rolled straight into
                // the previous departure's vortices.
                var wakeWaitTakeoff = WakeWaitSec(f, nowUtc);
                takeoff = wxTakeoff == null &&
                    wakeWaitTakeoff <= 0 &&
                    relOccupants.All(o => o.Key == f.Key) &&
                    (!firstArrivalEta.HasValue ||
                     firstArrivalEta.Value >
                     departureNeed + wakeDep + SafetyBufferSec());
                if (takeoff && HumanDelayActive(nowUtc, f, mem,
                        "takeoff"))
                {
                    takeoff = false;
                    reason = "controller workload · short delay";
                }
                mem.Clearance = takeoff
                    ?  $"cleared for take-off runway {runway}"
                    :  $"line up and wait runway {runway}";
                reason = takeoff ? "runway sequence protected"
                    : wxTakeoff != null
                        ? "take-off clearance cancelled · " + wxTakeoff
                        : wakeWaitTakeoff > 0
                            ? $"wake separation · " +
                              $"{wakeWaitTakeoff:F0} s"
                            : "waiting for protected departure gap";
                if (!takeoff && mem.TakeoffClearanceIssued)
                {
                    mem.TakeoffClearanceIssued = false;
                    CancelAuthorization(mem,
                        AtcClearanceKind.Takeoff);
                    Transmit(nowUtc, f, AtcPosition.Tower,
                        $"{SpokenCallsign(f)}, take-off clearance " +
                        "cancelled, hold position.", false, 90,
                        readback: $"Holding position, " +
                            $"{SpokenCallsign(f)}.");
                }
                if (takeoff && IssueAuthorization(mem,
                        AtcClearanceKind.Takeoff, runway,
                        mem.Clearance, nowUtc))
                {
                    mem.TakeoffClearanceIssued = true;
                    Transmit(nowUtc, f, AtcPosition.Tower,
                        $"{SpokenCallsign(f)}, wind " +
                        $"{SpokenNumber(_airport.WindDirectionDeg, 3)} " +
                        $"degrees {SpokenNumber(_airport.WindKt)} " +
                        $"knots, runway {SpokenRunway(runway)}, " +
                        "cleared for take-off.", false, 95,
                        readback:
                        $"Cleared for take-off runway " +
                        $"{SpokenRunway(runway)}, " +
                        $"{SpokenCallsign(f)}.");
                }
            }
            else if (IsArrival(f))
            {
                var etaKnown = f.EtaThresholdSec is { } ek &&
                               double.IsFinite(ek);
                var eta = etaKnown ? f.EtaThresholdSec!.Value
                    : double.MaxValue;
                var idx = relArrivals.FindIndex(a => a.Key == f.Key);
                var leader = idx > 0 ? relArrivals[idx - 1] : null;
                var wakeOk = leader == null ||
                    (etaKnown &&
                     leader.EtaThresholdSec is { } le &&
                     double.IsFinite(le) &&
                     eta - le >= WakeSeparationSec(
                         AtcWakeOperation.ArrivalArrival,
                         leader.WakeCategory, f.WakeCategory,
                         f.SpeedKt));
                // Estela solo tras ocupante que DESPEGA (reloj
                // desde liftoff); una llegada que libera no
                // impone 45 s extra o la separación anticipada
                // no autorizaba nunca en final típica.
                var wakeAfterOccupant = relOccupants
                    .Where(o => o.State is
                        AircraftManager.AircraftState.LineUp or
                        AircraftManager.AircraftState.Takeoff or
                        AircraftManager.AircraftState.TakingOff)
                    .Select(o => WakeSeparationSec(
                        AtcWakeOperation.DepartureArrival,
                        o.WakeCategory, f.WakeCategory, f.SpeedKt))
                    .DefaultIfEmpty(0).Max();
                var lineUpWillDepart = relOccupants.All(o =>
                    o.State != AircraftManager.AircraftState.LineUp ||
                    eta > PredictedDepartureOccupancySec(o) +
                          SafetyBufferSec());
                // Wake clock of a leader who already vacated
                // (departed, touched down, bounced, balked):
                // follower threshold ETA must outlast it.
                var wakeWaitArrival = WakeWaitSec(f, nowUtc,
                    followerArrival: true);
                // Anticipated-separation margin only exists
                // when something must clear (Test 192): with
                // an empty runway, 0 <= eta-5 failed inside
                // ~5 s to threshold and tower ordered a
                // go-around for a runway nobody occupied
                // (log 130241, EGLL 27L).
                var mustClearSec = Math.Max(
                    relClearSec + wakeAfterOccupant,
                    wakeWaitArrival);
                var clearByThreshold = lineUpWillDepart &&
                    (mustClearSec <= 0 ||
                     mustClearSec <= eta -
                         AnticipatedSeparationMarginSec());
                var wxArr = RunwayWeatherRestriction(f, true);
                landing = wxArr == null && wakeOk &&
                          clearByThreshold &&
                          (etaKnown ||
                           f.HeightAboveThresholdFt.HasValue) &&
                          relArrivals.FirstOrDefault()?.Key == f.Key;
                // Clearance latch on short final (192): once
                // cleared and below 600 ft, only a physical
                // occupant or weather cancels it. Wake/
                // sequence/ETA bookkeeping flipping late
                // must not manufacture a DA go-around over
                // an empty runway.
                var clearanceLatched = !landing &&
                    mem.LandingClearanceIssued && wxArr == null &&
                    relOccupants.Count == 0 &&
                    f.HeightAboveThresholdFt is { } hLatch &&
                    hLatch <= 600;
                if (clearanceLatched) landing = true;
                // Anticipated separation, stated in the reason so
                // Jon can see why a landing clearance exists while
                // another aircraft is still physically on the
                // runway vacating.
                reason = landing
                    ? clearanceLatched
                        ? "runway clear · clearance latched " +
                          $"(occupants 0, wakeOk {wakeOk}, " +
                          $"eta {(etaKnown ? eta.ToString("F0") : "?")} s)"
                        : relOccupants.Count == 0
                        ? "runway clear"
                        : $"anticipated separation · runway clear " +
                          $"in {relClearSec:F0} s, " +
                          $"threshold in {eta:F0} s"
                    : f.Emergency && leader != null
                        ? $"emergency priority planned · physical " +
                          $"sequence behind {leader.Callsign}, " +
                          "leader expedited, no departure inserted"
                    : !wakeOk ? "wake-turbulence spacing"
                    : wxArr != null
                        ? wxArr + " · expect go-around"
                        : $"continue approach · runway clear in " +
                      $"{relClearSec:F0} s, " +
                      $"threshold in {eta:F0} s";
                mem.Clearance = landing
                    ?  $"cleared to land runway {runway}"
                    : "continue approach";
                if (!landing && mem.LandingClearanceIssued &&
                    !goAround)
                {
                    mem.LandingClearanceIssued = false;
                    CancelAuthorization(mem,
                        AtcClearanceKind.Landing);
                    Transmit(nowUtc, f, AtcPosition.Tower,
                        $"{SpokenCallsign(f)}, landing clearance " +
                        "cancelled, continue approach.",
                        false, 90,
                        readback: $"Continue approach, " +
                            $"{SpokenCallsign(f)}.");
                }
                if (landing && IssueAuthorization(mem,
                        AtcClearanceKind.Landing, runway,
                        mem.Clearance, nowUtc))
                {
                    mem.LandingClearanceIssued = true;
                    Transmit(nowUtc, f, AtcPosition.Tower,
                        $"{SpokenCallsign(f)}, wind " +
                        $"{SpokenNumber(_airport.WindDirectionDeg, 3)} " +
                        $"degrees {SpokenNumber(_airport.WindKt)} " +
                        $"knots, runway {SpokenRunway(runway)}, " +
                        "cleared to land.", false, 95,
                        readback:
                        $"Cleared to land runway " +
                        $"{SpokenRunway(runway)}, " +
                        $"{SpokenCallsign(f)}.");
                }
                // Three separate conditions (Test 191):
                // approach minima (SIMULATED_DECISION_HEIGHT +
                // visual reference), ATC clearance, runway
                // safety. MAPt only if published; threshold
                // distance is not a MAPt. Unknown height keeps
                // a conservative ETA floor for external traffic.
                var atSimulatedDecisionHeight =
                    (f.State is AircraftManager.AircraftState.FinalApproach
                        or AircraftManager.AircraftState.Final) &&
                    ((f.HeightAboveThresholdFt.HasValue &&
                     f.HeightAboveThresholdFt.Value <=
                         Math.Max(50, f.SimulatedDecisionHeightFt)) ||
                    (!f.HeightAboveThresholdFt.HasValue &&
                     etaKnown && eta <= 18));
                var atPublishedMapt =
                    f.MissedApproachPointIsPublished &&
                    f.MissedApproachPointDistanceM.HasValue &&
                    f.MissedApproachPointDistanceM.Value <= 0 &&
                    f.State is AircraftManager.AircraftState.FinalApproach
                        or AircraftManager.AircraftState.Final;
                var approachMinimaOk = f.VisualReferenceAcquired;
                var runwaySafetyOk = wxArr == null && wakeOk &&
                    clearByThreshold;
                var impossible = !runwaySafetyOk;
                var earlyGate = etaKnown && eta <= Math.Max(18,
                    12 + SafetyBufferSec());
                var decisionFailure =
                    atSimulatedDecisionHeight && !approachMinimaOk
                        ? $"approach minima not met at " +
                          $"SIMULATED_DECISION_HEIGHT " +
                          $"{f.SimulatedDecisionHeightFt:F0} ft · " +
                          "no visual reference"
                    : atPublishedMapt && !approachMinimaOk
                        ? "approach minima not met at published MAPt"
                    : (atSimulatedDecisionHeight || atPublishedMapt) &&
                      !landing
                        ? $"no landing clearance at " +
                          (atPublishedMapt ? "published MAPt"
                              : $"SIMULATED_DECISION_HEIGHT " +
                                $"{f.SimulatedDecisionHeightFt:F0} ft") +
                          $" · height {f.HeightAboveThresholdFt:F0} ft, " +
                          $"VS {f.VerticalSpeedFpm:F0} fpm"
                    : null;
                if (!mem.GoAroundIssued &&
                    (decisionFailure != null ||
                     (!landing && impossible && earlyGate &&
                      f.State == AircraftManager.AircraftState.FinalApproach)))
                {
                    goAround = true;
                    landing = false;
                    mem.LandingClearanceIssued = false;
                    mem.GoAroundIssued = true;
                    mem.Clearance = "go around";
                    IssueAuthorization(mem,
                        AtcClearanceKind.GoAround, runway,
                        mem.Clearance, nowUtc);
                    reason = wxArr != null
                        ? wxArr + " on final"
                        : decisionFailure ??
                          $"runway safety · clear {relClearSec:F0} s " +
                          $"vs threshold {eta:F0} s";
                    // Phrase names the real blocker (192):
                    // "runway occupied" was spoken for wake,
                    // sequence and ETA failures too, which
                    // sent Jon hunting a ghost occupant.
                    var gaCause = wxArr != null
                        ? "windshear reported on final. "
                        : decisionFailure != null &&
                          !approachMinimaOk
                            ? "approach minima not met. "
                            : relOccupants.Count > 0
                                ? $"runway occupied by " +
                                  $"{relOccupants[0].Callsign}. "
                                : !wakeOk && leader != null
                                    ? $"wake turbulence behind " +
                                      $"{leader.Callsign}. "
                                    : wakeWaitArrival > 0
                                        ? "wake turbulence separation. "
                                        : "traffic separation. ";
                    reason += $" · occupants [" +
                        string.Join(",", relOccupants.Select(o =>
                            $"{o.Callsign}:{o.State}:" +
                            $"{RunwayFor(o)}")) +
                        $"] leader {leader?.Callsign ?? "-"} " +
                        $"wakeOk {wakeOk} wakeWait " +
                        $"{wakeWaitArrival:F0} clear " +
                        $"{relClearSec:F0} eta " +
                        $"{(etaKnown ? eta.ToString("F0") : "?")}";
                    Transmit(nowUtc, f, AtcPosition.Tower,
                        $"{SpokenCallsign(f)}, go around, " +
                        gaCause +
                        MissedApproachPhrase(f) + ", contact " +
                        $"Approach {SpokenFrequency(Frequency(AtcPosition.Approach))}.",
                        false, 100,
                        readback: $"Going around, {SpokenCallsign(f)}.");
                }
                // Emergency behind: expedite the leader, protect
                // the follower; geometry is not rewritten.
                var emergencyBehind = relArrivals.Any(a =>
                    a.Emergency && a.Key != f.Key &&
                    EtaKey(a) > EtaKey(f));
                speedCap = emergencyBehind
                    ? 220
                    : f.Emergency ? 220
                    : eta > 180 ? 220 : eta > 90 ? 180 : 160;
            }
            else if (f.State is AircraftManager.AircraftState.Climb
                     or AircraftManager.AircraftState.Airborne
                     or AircraftManager.AircraftState.Cruise)
            {
                mem.Clearance = f.AltitudeFt < 6000
                    ? "departure · climb as cleared"
                    : "area · en route";
                reason = SectorDescription(f);
            }
            else if (f.State is AircraftManager.AircraftState.Rollout
                     or AircraftManager.AircraftState.RunwayExit)
            {
                mem.Clearance = "vacate when able";
                reason = $"predicted runway clear in " +
                         $"{PredictedRunwayClearSec(f, nowUtc):F0} s";
            }

            mem.Reason = reason;
            decisions.Add(new AtcDecision(f.Key, groundHold, lineUp,
                takeoff, landing, goAround, speedCap, reason,
                mem.Position));
            strips.Add(new AtcStrip(f.Key, f.Callsign, f.TypeIcao,
                f.WakeCategory, mem.Position,
                Frequency(mem.Position), f.State.ToString(),
                mem.Clearance + AuthorizationTag(mem), reason,
                f.Stand, f.Origin,
                f.Destination, f.Squawk, mem.Sequence,
                f.TurnaroundReadyUtc));
        }

        var transmissions = _pending
            .Where(t => t.ExpiresUtc >= nowUtc)
            .OrderByDescending(t => t.Priority)
            .ThenBy(t => t.AtUtc).ToList();
        _pending.Clear();
        var summary =
            $"{Scale} · {_airport.Ident} ARR {ArrivalRunway} " +
            $"DEP {DepartureRunway}" +
            (_airport.ConfigurationState !=
                AtcRunwayConfigState.Active
                ? $" · CONFIG {_airport.ConfigurationState} " +
                  $"→ ARR {_airport.ProposedArrivalRunway} " +
                  $"DEP {_airport.ProposedDepartureRunway}"
                : "") +
            (StormSuspended ? " · WX RESTRICTED" : "") + " · " +
            $"{live.Count} strips · {arrivals.Count} arrivals · " +
            $"{departures.Count} departures · runway clear " +
            $"{predictedRunwayClearSec:F0} s";
        return new AtcTickResult(strips, decisions, transmissions,
            Scale, summary);
    }

    private static string MissedApproachPhrase(
        AtcFlightSnapshot f)
    {
        // Published missed approach when the plan carries it;
        // otherwise the local missed procedure, never a blanket
        // "climb straight ahead" for every airport.
        if (f.MissedApproachLegs is { Length: > 0 } legs)
            return "fly the published missed approach" +
                   (string.IsNullOrWhiteSpace(f.ApproachName)
                       ? "" : $" for {f.ApproachName}") +
                   $" via {string.Join(", ", legs.Take(3))}";
        return "fly the missed approach procedure, " +
               "join downwind when able";
    }

    public AtcCustomDecision HandleCustomRequest(DateTime nowUtc,
        AtcFlightSnapshot? flight, string rawText)
    {
        var text = Normalize(rawText);
        var kind = ParseRequestKind(text);
        if (!Enabled)
            return Unable(kind, "ATC OFF",
                "ATC is off; no clearance issued.");
        if (flight == null)
            return Unable(kind, "no aircraft selected",
                "Say again, no aircraft selected.");
        _flights.TryGetValue(flight.Key, out var mem);
        var call = SpokenCallsign(flight);
        var flightRunway = RunwayFor(flight);
        var ready = !flight.TurnaroundReadyUtc.HasValue ||
                    flight.TurnaroundReadyUtc.Value <= nowUtc;

        AtcCustomDecision Approved(AtcClearanceKind action,
            string response, string readback, double? value = null,
            string? textValue = null, string reason = "approved")
        {
            if (mem != null)
            {
                var fresh = action == AtcClearanceKind.None ||
                    IssueAuthorization(mem, action, flightRunway,
                        response, nowUtc);
                if (fresh)
                    Transmit(nowUtc, flight, mem.Position, response,
                        false, 70, readback);
                else
                    reason += " · already issued, not repeated";
            }
            return new AtcCustomDecision(true, kind, response,
                readback, action, value, textValue, reason);
        }
        AtcCustomDecision Denied(string reason, string response) =>
            Unable(kind, reason, $"{call}, {response}");

        switch (kind)
        {
            case AtcRequestKind.Pushback:
                if (flight.State is not (
                        AircraftManager.AircraftState.Parked or
                        AircraftManager.AircraftState.Complete))
                    return Denied("not parked",
                        "unable pushback, aircraft is not parked.");
                if (!ready)
                    return Denied("static turnaround",
                        $"unable pushback, turnaround in progress, " +
                        $"ready at {flight.TurnaroundReadyUtc:HH:mm} Zulu.");
                return Approved(AtcClearanceKind.Pushback,
                    $"{call}, pushback approved, face " +
                    $"{Cardinal(flight.HeadingDeg)}, start-up approved.",
                    $"Pushback approved, {call}.");
            case AtcRequestKind.Taxi:
                if (flight.State is not (
                        AircraftManager.AircraftState.Parked or
                        AircraftManager.AircraftState.Complete or
                        AircraftManager.AircraftState.HoldingShort))
                    return Denied("taxi not available in state",
                        "unable taxi at this time.");
                if (!ready)
                    return Denied("static turnaround",
                        "unable taxi, turnaround in progress.");
                return Approved(AtcClearanceKind.Taxi,
                    $"{call}, taxi to holding point runway " +
                    $"{SpokenRunway(flightRunway)}, QNH " +
                    $"{SpokenNumber(_airport.QnhHpa)}.",
                    $"Taxi holding point runway " +
                    $"{SpokenRunway(flightRunway)}, {call}.");
            case AtcRequestKind.Takeoff:
                if (flight.State is not (
                        AircraftManager.AircraftState.HoldingShort or
                        AircraftManager.AircraftState.LineUp))
                    return Denied("not at holding point",
                        "unable take-off, taxi to the holding point first.");
                // Custom no salta la secuencia (auditoría 185,
                // completado en 199): MISMAS puertas que el
                // Tick automático de HoldingShort, en el mismo
                // orden. Faltaban secuencia y estela: pedir
                // takeoff desde el segundo holding adelantaba
                // al primero y ambos recibían line-up (doble
                // entrada / deadlock en el eje), y la estela
                // del despegue anterior no se miraba nunca.
                var others = _flights.Values.Select(m2 => m2.Last)
                    .Where(o => o.Key != flight.Key).ToList();
                if (RunwayWeatherRestriction(flight, false)
                        is { } wxCustomDep)
                    return Denied(wxCustomDep,
                        "unable line up, " + wxCustomDep + ".");
                // Departure sequence, same ordering as Tick:
                // lined-up first, then emergency, then
                // ground priority. Only the first may enter.
                var relDepartures = others
                    .Where(o => o.State is
                        AircraftManager.AircraftState.HoldingShort or
                        AircraftManager.AircraftState.LineUp)
                    .Where(o => SameTimeline(flight, o))
                    .Append(flight)
                    .OrderByDescending(o => o.State ==
                        AircraftManager.AircraftState.LineUp)
                    .ThenByDescending(o => o.Emergency)
                    .ThenBy(o => o.GroundPriority).ToList();
                if (relDepartures.FirstOrDefault()?.Key !=
                        flight.Key)
                    return Denied("departure sequence",
                        "unable line up, departure sequence, " +
                        "hold short.");
                if (others.Any(o => IsArrival(o) && o.Emergency &&
                        SameTimeline(flight, o)))
                    return Denied("emergency arrival",
                        "unable line up, emergency arrival, hold short.");
                var wakeWaitCustom = WakeWaitSec(flight, nowUtc);
                if (wakeWaitCustom > 0)
                    return Denied(
                        $"wake separation · {wakeWaitCustom:F0} s",
                        "unable line up, wake separation, " +
                        "hold short.");
                if (others.Any(o => IsRunwayOccupant(o) &&
                        SameTimeline(flight, o)))
                    return Denied("runway occupied",
                        "unable line up, runway occupied, hold short.");
                // Arrival gap like Tick: first arrival by ETA,
                // its own wake pair; unknown ETA does not
                // invent a 0 s arrival.
                var firstArrival = others
                    .Where(o => IsArrival(o) &&
                        SameTimeline(flight, o))
                    .OrderBy(o => o.EtaThresholdSec is { } e3 &&
                                  double.IsFinite(e3)
                        ? e3 : double.MaxValue)
                    .FirstOrDefault();
                var need = PredictedDepartureOccupancySec(flight) +
                           SafetyBufferSec() +
                    (firstArrival != null
                        ? WakeSeparationSec(
                            AtcWakeOperation.DepartureArrival,
                            flight.WakeCategory,
                            firstArrival.WakeCategory,
                            firstArrival.SpeedKt)
                        : 0);
                if (firstArrival?.EtaThresholdSec is { } etaCustom &&
                    double.IsFinite(etaCustom) &&
                    etaCustom <= need)
                    return Denied("arrival gap",
                        "unable line up, arrival traffic, hold short.");
                return Approved(AtcClearanceKind.LineUp,
                    $"{call}, line up and wait runway " +
                    $"{SpokenRunway(flightRunway)}.",
                    $"Line up and wait runway " +
                    $"{SpokenRunway(flightRunway)}, {call}.",
                    reason: "line-up first; tower protects sequence");
            case AtcRequestKind.GoAround:
                if (flight.State is not (AircraftManager.AircraftState.FinalApproach
                        or AircraftManager.AircraftState.Final
                        or AircraftManager.AircraftState.Landing
                        or AircraftManager.AircraftState.Base))
                    return Denied("not on approach",
                        "unable go around, you are not on approach.");
                return Approved(AtcClearanceKind.GoAround,
                    $"{call}, go around, runway {SpokenRunway(flightRunway)}, " +
                    MissedApproachPhrase(flight) +
                    ", contact approach.",
                    $"Going around, {call}.",
                    reason: "pilot-requested go-around / missed approach");
            case AtcRequestKind.Landing:
                if (RunwayWeatherRestriction(flight, true)
                        is { } wxCustomArr)
                    return Denied(wxCustomArr,
                        "unable landing clearance, " + wxCustomArr +
                        ", expect go-around.");
                if (!IsArrival(flight))
                    return Denied("not on approach",
                        "unable landing clearance, you are not on approach.");
                return Approved(AtcClearanceKind.Landing,
                    $"{call}, continue approach runway " +
                    $"{SpokenRunway(flightRunway)}, expect late " +
                    "landing clearance.",
                    $"Continue approach, {call}.",
                    reason: "anticipated separation evaluated by tower");
            case AtcRequestKind.Climb:
            case AtcRequestKind.Descend:
            {
                var fl = ExtractFlightLevel(text);
                var alt = fl.HasValue ? fl.Value * 100 :
                    ExtractNumber(text, "feet", "ft", "altitude");
                if (!alt.HasValue)
                    return Denied("no level",
                        "say requested flight level.");
                if (flight.State is not (
                        AircraftManager.AircraftState.Climb or
                        AircraftManager.AircraftState.Cruise or
                        AircraftManager.AircraftState.Airborne or
                        AircraftManager.AircraftState.GoAround))
                    return Denied("not airborne en route",
                        "unable level change in this phase.");
                if (alt.Value < 1000 || alt.Value > 43000)
                    return Denied("level out of range",
                        "unable, requested level out of range.");
                if (kind == AtcRequestKind.Climb &&
                    alt.Value <= flight.AltitudeFt + 200)
                    return Denied("already above",
                        "unable climb, already at or above that level.");
                if (kind == AtcRequestKind.Descend &&
                    alt.Value >= flight.AltitudeFt - 200)
                    return Denied("already below",
                        "unable descend, already at or below that level.");
                var verb = kind == AtcRequestKind.Climb
                    ? "climb" : "descend";
                return Approved(kind == AtcRequestKind.Climb
                        ? AtcClearanceKind.Climb
                        : AtcClearanceKind.Descend,
                    $"{call}, {verb} flight level " +
                    $"{SpokenNumber(alt.Value / 100, 3)}.",
                    $"{Capitalize(verb)} flight level " +
                    $"{SpokenNumber(alt.Value / 100, 3)}, {call}.",
                    alt.Value);
            }
            case AtcRequestKind.Heading:
            {
                if (!IsAirborneEnRoute(flight))
                    return Denied("not airborne en route",
                        "unable heading in this phase.");
                var hdg = ExtractNumber(text, "heading", "degrees",
                    "degree");
                if (!hdg.HasValue)
                    return Denied("no heading", "say requested heading.");
                hdg = ((hdg.Value % 360) + 360) % 360;
                return Approved(AtcClearanceKind.Heading,
                    $"{call}, fly heading {SpokenNumber(hdg.Value, 3)}.",
                    $"Heading {SpokenNumber(hdg.Value, 3)}, {call}.",
                    hdg.Value);
            }
            case AtcRequestKind.Speed:
            {
                var kt = ExtractNumber(text, "knots", "knot", "kt",
                    "speed");
                if (!kt.HasValue)
                    return Denied("no speed", "say requested speed.");
                if (kt.Value < 90 || kt.Value > 320)
                    return Denied("speed out of range",
                        "unable, speed must be 90 to 320 knots.");
                if (IsArrival(flight) && kt.Value > 220)
                    return Denied("speed on approach",
                        "unable that speed on approach.");
                return Approved(AtcClearanceKind.Speed,
                    $"{call}, speed {SpokenNumber(kt.Value)} knots.",
                    $"Speed {SpokenNumber(kt.Value)} knots, {call}.",
                    kt.Value);
            }
            case AtcRequestKind.Direct:
            {
                var fix = ExtractDirectFix(rawText);
                if (fix == null)
                    return Denied("no fix", "say requested direct point.");
                if (flight.PlanLegs is not { Length: > 0 } ||
                    !flight.PlanLegs.Contains(fix,
                        StringComparer.OrdinalIgnoreCase))
                    return Denied("fix not in flight plan",
                        $"unable direct {fix}, not in your flight plan.");
                return Approved(AtcClearanceKind.Direct,
                    $"{call}, direct {fix}, resume own navigation " +
                    "thereafter.",
                    $"Direct {fix}, {call}.", textValue: fix);
            }
            case AtcRequestKind.Runway:
            {
                var rwy = ExtractRunway(text);
                if (rwy == null)
                    return Denied("no runway", "say requested runway.");
                var active = _airport.ActiveRunways is { Length: > 0 }
                    ? _airport.ActiveRunways
                    : new[] { ArrivalRunway, DepartureRunway };
                if (!active.Contains(rwy,
                        StringComparer.OrdinalIgnoreCase))
                    return Denied("runway not in active configuration",
                        $"unable runway {SpokenRunway(rwy)}, active " +
                        $"configuration arrival {SpokenRunway(ArrivalRunway)}, " +
                        $"departure {SpokenRunway(DepartureRunway)}.");
                return Approved(AtcClearanceKind.Information,
                    $"{call}, runway {SpokenRunway(rwy)} approved.",
                    $"Runway {SpokenRunway(rwy)}, {call}.",
                    textValue: rwy);
            }
            case AtcRequestKind.WeatherDeviation:
            {
                if (!IsAirborneEnRoute(flight))
                    return Denied("not airborne en route",
                        "unable deviation in this phase.");
                var side = text.Contains("right") ? "right" : "left";
                var deg = ExtractNumber(text, "degrees", "degree") ?? 15;
                return Approved(AtcClearanceKind.Heading,
                    $"{call}, deviation {SpokenNumber(deg)} degrees " +
                    $"{side} of track approved due weather, report " +
                    "clear of weather.",
                    $"Deviation {SpokenNumber(deg)} degrees {side}, " +
                    $"{call}.", deg, side);
            }
            case AtcRequestKind.Priority:
                return Approved(AtcClearanceKind.Information,
                    $"{call}, priority acknowledged, expect direct " +
                    "routing and no delay.",
                    $"Priority acknowledged, {call}.",
                    reason: "priority flag for sequencing");
            case AtcRequestKind.Emergency:
                return Approved(AtcClearanceKind.Information,
                    $"{call}, roger Mayday, squawk seven seven zero " +
                    "zero, emergency services alerted, runway " +
                    $"{SpokenRunway(flightRunway)} available, " +
                    "report intentions.",
                    $"Squawk seven seven zero zero, {call}.",
                    7700, reason: "emergency priority");
            case AtcRequestKind.Hold:
                if (flight.State is not (
                        AircraftManager.AircraftState.TaxiOut or
                        AircraftManager.AircraftState.TaxiIn or
                        AircraftManager.AircraftState.HoldingShort or
                        AircraftManager.AircraftState.Parked))
                    return Denied("hold not available airborne",
                        "unable hold, no holding pattern available.");
                return Approved(AtcClearanceKind.Hold,
                    $"{call}, hold present position, expect further " +
                    "clearance shortly.",
                    $"Holding position, {call}.");
            case AtcRequestKind.FrequencyChange:
            {
                var pos = mem?.Position ?? AtcPosition.Tower;
                return Approved(AtcClearanceKind.FrequencyChange,
                    $"{call}, contact {pos} " +
                    $"{SpokenFrequency(Frequency(pos))}.",
                    $"{SpokenFrequency(Frequency(pos))}, {call}.",
                    Frequency(pos));
            }
            case AtcRequestKind.SquawkIdent:
                return Approved(AtcClearanceKind.Information,
                    $"{call}, squawk {SpokenNumber(flight.Squawk, 4)} " +
                    "and ident.",
                    $"Squawk {SpokenNumber(flight.Squawk, 4)}, {call}.",
                    flight.Squawk);
            case AtcRequestKind.Information:
                return Approved(AtcClearanceKind.Information,
                    $"{call}, {_airport.Ident} information: arrival runway " +
                    $"{SpokenRunway(ArrivalRunway)}, departure runway " +
                    $"{SpokenRunway(flightRunway)}, wind " +
                    $"{SpokenNumber(_airport.WindDirectionDeg, 3)} " +
                    $"degrees {SpokenNumber(_airport.WindKt)} knots, " +
                    $"QNH {SpokenNumber(_airport.QnhHpa)}, " +
                    $"visibility {SpokenNumber(_airport.VisibilityMeters)} metres.",
                    $"Information copied, {call}.");
            default:
                return Denied("not understood",
                    "say again request: pushback, taxi, climb, " +
                    "direct, heading, speed, runway or weather deviation.");
        }
    }

    public bool ValidateReadback(string clearance, string readback)
    {
        // Test 191: values, not just keywords. "Runway zero
        // seven" does not read back "runway two seven".
        var c = Normalize(clearance);
        var r = Normalize(readback);
        var critical = new[]
        {
            "cleared", "hold short", "line up", "go around",
            "squawk", "flight level", "heading"
        };
        if (!critical.Where(c.Contains).All(r.Contains))
            return false;
        static string? After(string text, string marker)
        {
            var i = text.IndexOf(marker, StringComparison.Ordinal);
            if (i < 0) return null;
            var rest = text[(i + marker.Length)..]
                .TrimStart(' ', ',', '.');
            var tokens = rest.Split(' ',
                StringSplitOptions.RemoveEmptyEntries);
            var spoken = new HashSet<string>
            {
                "zero","one","two","tree","three","fower","four",
                "fife","five","six","seven","eight","niner","nine",
                "left","right","center","centre"
            };
            var taken = tokens.TakeWhile(t =>
                spoken.Contains(t.Trim(',', '.')) ||
                t.All(char.IsDigit)).Select(t => t.Trim(',', '.'));
            var joined = string.Join(" ", taken);
            return joined.Length == 0 ? null : joined;
        }
        foreach (var marker in new[]
                 { "runway", "squawk", "flight level", "heading" })
        {
            var expected = After(c, marker);
            if (expected != null && After(r, marker) != expected)
                return false;
        }
        return true;
    }

    // Deterministic occasional incorrect readback (human
    // error budget), always caught and corrected on freq.
    private bool InjectReadbackError(DateTime now,
        AtcFlightSnapshot f, string text)
    {
        var rate = double.IsFinite(HumanErrorRate)
            ? Math.Clamp(HumanErrorRate, 0, 1) : 0;
        if (rate <= 0 || !Normalize(text).Contains("runway"))
            return false;
        var seedText = f.Key + "|readback|" + text + "|" +
            now.ToString("yyyyMMddHH", CultureInfo.InvariantCulture);
        var seed = 23;
        foreach (var ch in seedText) seed = seed * 31 + ch;
        return new Random(seed).NextDouble() < rate;
    }

    private static string CorruptRunwayReadback(string readback)
    {
        // Flip left/right or first spoken digit: a classic
        // wrong-runway readback the controller must catch.
        if (readback.Contains(" left"))
            return readback.Replace(" left", " right");
        if (readback.Contains(" right"))
            return readback.Replace(" right", " left");
        foreach (var (a, b) in new[]
                 { ("two", "tree"), ("tree", "two"),
                   ("one", "two"), ("fower", "fife") })
            if (readback.Contains(a))
                return readback.Replace(a, b);
        return readback;
    }

    public string ExportLearningJson() =>
        JsonSerializer.Serialize(_learning);
    public void ImportLearningJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return;
        try
        {
            _learning = JsonSerializer.Deserialize<Learning>(json) ??
                        new Learning();
            _learning.RunwayOccupancySec ??= new();
            _learning.Samples ??= new();
        }
        catch { _learning = new Learning(); }
    }

    private void IssueIfrClearance(DateTime now,
        AtcFlightSnapshot f, FlightMemory mem)
    {
        var initial = Scale == AtcAirportScale.Small ? 4000 : 6000;
        mem.Clearance = $"cleared to {f.Destination}";
        IssueAuthorization(mem, AtcClearanceKind.IfrClearance,
            DepartureRunway, mem.Clearance, now);
        Transmit(now, f, AtcPosition.Delivery,
            $"{SpokenCallsign(f)}, cleared to {f.Destination} " +
            $"via flight planned route, initial climb " +
            $"{SpokenNumber(initial)} feet, squawk " +
            $"{SpokenNumber(f.Squawk, 4)}, departure frequency " +
            $"{SpokenFrequency(Frequency(AtcPosition.Departure))}.",
            false, 60,
            readback: $"Cleared to {f.Destination}, initial climb " +
                $"{SpokenNumber(initial)} feet, squawk " +
                $"{SpokenNumber(f.Squawk, 4)}, {SpokenCallsign(f)}.");
    }

    private Dictionary<string, string> GroundBlockHolds(
        IReadOnlyList<AtcFlightSnapshot> live)
    {
        var holds = new Dictionary<string, string>();
        // Auditoría 184: el que YA ocupa un bloque manda
        // siempre; espera el que quiere entrar, tenga la
        // prioridad que tenga. Antes se paraba al ocupante
        // dentro y el entrante fabricaba el nose-to-nose.
        static string KeyOf(string block)
        {
            var parts = block.Split('>');
            return parts.Length == 2
                ? string.Join(">", parts.OrderBy(x => x,
                    StringComparer.OrdinalIgnoreCase))
                : block;
        }
        var movers = live.Where(f => f.State is
                AircraftManager.AircraftState.TaxiOut or
                AircraftManager.AircraftState.TaxiIn or
                AircraftManager.AircraftState.Pushback or
                AircraftManager.AircraftState.Towing or
                AircraftManager.AircraftState.AwaitingStand or
                AircraftManager.AircraftState.AwaitingFollowMe or
                AircraftManager.AircraftState.MarshallerGuidance)
            .ToList();
        var reserved = new Dictionary<string, AtcFlightSnapshot>(
            StringComparer.OrdinalIgnoreCase);
        // 1) Bloques actuales: intocables.
        foreach (var f in movers)
            if (!string.IsNullOrWhiteSpace(f.GroundBlock))
                reserved.TryAdd(KeyOf(f.GroundBlock), f);
        // 2) Siguiente bloque por prioridad/emergencia: solo
        // si no es el actual ni el reservado de otro.
        foreach (var f in movers
                     .Where(f => f.State is
                         AircraftManager.AircraftState.TaxiOut or
                         AircraftManager.AircraftState.TaxiIn)
                     .OrderByDescending(f => f.Emergency)
                     .ThenBy(f => f.GroundPriority))
        {
            if (string.IsNullOrWhiteSpace(f.NextGroundBlock))
                continue;
            var key = KeyOf(f.NextGroundBlock);
            if (reserved.TryGetValue(key, out var owner) &&
                owner.Key != f.Key)
                holds[f.Key] =
                    $"ground block held for {owner.Callsign}";
            else reserved[key] = f;
        }
        return holds;
    }

    private static bool IsRunwayOccupant(AtcFlightSnapshot f) =>
        f.State is AircraftManager.AircraftState.LineUp or
            AircraftManager.AircraftState.Takeoff or
            AircraftManager.AircraftState.TakingOff or
            AircraftManager.AircraftState.Landing or
            AircraftManager.AircraftState.Rollout or
            AircraftManager.AircraftState.RunwayExit or
            AircraftManager.AircraftState.RejectedTakeoff;

    private static bool IsAirborneEnRoute(AtcFlightSnapshot f) =>
        f.State is AircraftManager.AircraftState.Climb or
            AircraftManager.AircraftState.Cruise or
            AircraftManager.AircraftState.Airborne or
            AircraftManager.AircraftState.GoAround;

    private static bool IsArrival(AtcFlightSnapshot f) =>
        f.State is AircraftManager.AircraftState.FinalApproach or
            AircraftManager.AircraftState.Final or
            AircraftManager.AircraftState.Base or
            AircraftManager.AircraftState.Downwind;

    private double PredictedRunwayClearSec(AtcFlightSnapshot f,
        DateTime now)
    {
        var learned = LearnedOccupancySec(f);
        return f.State switch
        {
            AircraftManager.AircraftState.LineUp => learned,
            AircraftManager.AircraftState.Takeoff or
            AircraftManager.AircraftState.TakingOff =>
                Math.Max(8, learned - ElapsedStateSec(f, now)),
            AircraftManager.AircraftState.Landing =>
                Math.Max(12, learned * 0.75),
            // Parado en pista no libera en 25/45 s por arte de
            // magia: infinito hasta que se mueva/vacíe.
            AircraftManager.AircraftState.Rollout =>
                f.SpeedKt < 3 ? double.PositiveInfinity
                    : Math.Clamp(55 - f.SpeedKt * 0.35, 12, 45),
            AircraftManager.AircraftState.RunwayExit =>
                f.SpeedKt < 3 ? double.PositiveInfinity
                    : Math.Clamp(25 - f.SpeedKt * 0.4, 6, 25),
            AircraftManager.AircraftState.RejectedTakeoff =>
                double.PositiveInfinity,
            _ => 0
        };
    }

    private double PredictedDepartureOccupancySec(
        AtcFlightSnapshot f) => LearnedOccupancySec(f);

    private double LearnedOccupancySec(AtcFlightSnapshot f)
    {
        var key = $"{_airport.Ident}:{_airport.Runway}:{f.WakeCategory}";
        if (_learning.RunwayOccupancySec.TryGetValue(key, out var v))
            return Math.Clamp(v, 35, 110);
        return f.WakeCategory switch
        {
            'J' => 85, 'H' => 70, 'M' => 55, _ => 45
        };
    }

    private void RecordRunwayOccupancy(FlightMemory mem,
        AtcFlightSnapshot next, DateTime now)
    {
        if (!IsRunwayOccupant(mem.Last) || IsRunwayOccupant(next))
            return;
        // Solo ocupaciones de SALIDA alimentan el gap de
        // salida, medidas desde que entró en pista, no desde
        // el último sub-estado.
        if (mem.Last.State is not (
                AircraftManager.AircraftState.TakingOff or
                AircraftManager.AircraftState.Takeoff))
            return;
        var seconds = mem.RunwaySinceUtc.HasValue
            ? (now - mem.RunwaySinceUtc.Value).TotalSeconds
            : (now - mem.StateSinceUtc).TotalSeconds;
        if (seconds is < 5 or > 240) return;
        var key = $"{_airport.Ident}:{_airport.Runway}:" +
                  $"{mem.Last.WakeCategory}";
        var old = _learning.RunwayOccupancySec.GetValueOrDefault(key,
            LearnedOccupancySec(mem.Last));
        _learning.RunwayOccupancySec[key] = old * 0.8 + seconds * 0.2;
        _learning.Samples[key] =
            _learning.Samples.GetValueOrDefault(key) + 1;
    }

    private double ElapsedStateSec(AtcFlightSnapshot f, DateTime now) =>
        _flights.TryGetValue(f.Key, out var mem)
            ? Math.Max(0, (now - mem.StateSinceUtc).TotalSeconds) : 0;

    /// Wake separation by OPERATION (P1), simulation minima in
    /// the ICAO category spirit, not one universal seconds
    /// table: arrival-arrival is a distance (NM) converted at
    /// the follower's ground speed; departure-departure and
    /// departure-before-arrival are times from brake release /
    /// liftoff; arrival-before-departure is mostly runway
    /// occupancy, with wake only for the heavy/super cases.
    /// Runway occupancy is added separately by the caller, so
    /// wake is never double-counted as occupancy.
    private static double WakeSeparationSec(
        AtcWakeOperation op, char leader, char follower,
        double followerSpeedKt = 140)
    {
        static double Pair(char l, char f, double jh, double jm,
            double jl, double hm, double hl, double ml,
            double same) => (l, f) switch
        {
            ('J', 'H') => jh, ('J', 'M') => jm, ('J', _) => jl,
            ('H', 'M') => hm, ('H', 'L') => hl,
            ('M', 'L') => ml,
            _ => same
        };
        return op switch
        {
            AtcWakeOperation.ArrivalArrival =>
                Pair(leader, follower, 6, 7, 8, 5, 6, 5, 3)
                * 1852.0 / Math.Max(60, followerSpeedKt * 0.514444),
            AtcWakeOperation.DepartureDeparture =>
                Pair(leader, follower, 120, 180, 180, 120, 180,
                    120, 60),
            AtcWakeOperation.DepartureArrival =>
                Pair(leader, follower, 90, 120, 150, 90, 120,
                    90, 45),
            _ => Pair(leader, follower, 60, 90, 120, 45, 60,
                    30, 0)
        };
    }

    private static double WakeBufferSec(char leader, char follower) =>
        WakeSeparationSec(AtcWakeOperation.DepartureArrival,
            leader, follower);

    private double SafetyBufferSec() =>
        (_airport.VisibilityMeters < 3000 ? 20 : 10) +
        (Scale == AtcAirportScale.InternationalHub ? 5 : 0);
    private double AnticipatedSeparationMarginSec() =>
        _airport.VisibilityMeters < 3000 ? 12 : 5;

    private bool HumanDelayActive(DateTime now, AtcFlightSnapshot f,
        FlightMemory mem, string action)
    {
        var rate = double.IsFinite(HumanErrorRate)
            ? Math.Clamp(HumanErrorRate, 0, 1) : 0;
        if (rate <= 0) return false;
        // Hash propio determinista: HashCode.Combine tiene
        // semilla aleatoria por proceso.
        var seedText = f.Key + "|" + action + "|" +
            now.ToString("yyyyMMddHH", CultureInfo.InvariantCulture);
        var seed = 17;
        foreach (var c in seedText) seed = seed * 31 + c;
        var roll = new Random(seed).NextDouble();
        if (roll >= rate) return false;
        mem.ClearanceDelayedUntilUtc ??=
            now.AddSeconds(3 + roll * 100);
        if (now < mem.ClearanceDelayedUntilUtc) return true;
        mem.ClearanceDelayedUntilUtc = null;
        return false;
    }

    private AtcPosition PositionFor(AircraftManager.AircraftState s)
    {
        var combinedSmall = Scale == AtcAirportScale.Small;
        return s switch
        {
            AircraftManager.AircraftState.Parked or
            AircraftManager.AircraftState.Complete =>
                combinedSmall ? AtcPosition.Tower : AtcPosition.Delivery,
            AircraftManager.AircraftState.Pushback or
            AircraftManager.AircraftState.TaxiOut or
            AircraftManager.AircraftState.TaxiIn or
            AircraftManager.AircraftState.AwaitingStand or
            AircraftManager.AircraftState.AwaitingFollowMe or
            AircraftManager.AircraftState.MarshallerGuidance or
            AircraftManager.AircraftState.Towing =>
                combinedSmall ? AtcPosition.Tower : AtcPosition.Ground,
            AircraftManager.AircraftState.HoldingShort or
            AircraftManager.AircraftState.LineUp or
            AircraftManager.AircraftState.Takeoff or
            AircraftManager.AircraftState.TakingOff or
            AircraftManager.AircraftState.Landing or
            AircraftManager.AircraftState.Rollout or
            AircraftManager.AircraftState.RunwayExit or
            AircraftManager.AircraftState.RejectedTakeoff =>
                AtcPosition.Tower,
            AircraftManager.AircraftState.Climb =>
                AtcPosition.Departure,
            AircraftManager.AircraftState.Downwind or
            AircraftManager.AircraftState.Base or
            AircraftManager.AircraftState.Final or
            AircraftManager.AircraftState.FinalApproach or
            AircraftManager.AircraftState.GoAround =>
                AtcPosition.Approach,
            _ => Scale == AtcAirportScale.InternationalHub
                ? AtcPosition.International
                : Scale == AtcAirportScale.National
                    ? AtcPosition.National
                    : AtcPosition.Regional
        };
    }

    private string SectorDescription(AtcFlightSnapshot f) => Scale switch
    {
        AtcAirportScale.Small => "regional sector",
        AtcAirportScale.Regional => "regional ACC sector",
        AtcAirportScale.National => "national ACC sector",
        _ => "international ACC / FIR boundary coordination"
    };

    private double Frequency(AtcPosition p) =>
        _frequencies.GetValueOrDefault(p, 118.100);

    private Dictionary<AtcPosition, double> BuildFrequencies(
        string ident)
    {
        var seed = Math.Abs(ident.ToUpperInvariant()
            .Aggregate(17, (a, c) => a * 31 + c));
        double F(int slot) =>
            Math.Round(118.0 + ((seed + slot * 137) % 1800) / 100.0, 3);
        var all = new Dictionary<AtcPosition, double>
        {
            [AtcPosition.Delivery] = F(1),
            [AtcPosition.Apron] = F(2),
            [AtcPosition.Ground] = F(3),
            [AtcPosition.Tower] = F(4),
            [AtcPosition.Departure] = F(5),
            [AtcPosition.Approach] = F(6),
            [AtcPosition.Area] = F(7),
            [AtcPosition.Regional] = F(8),
            [AtcPosition.National] = F(9),
            [AtcPosition.International] = F(10),
        };
        if (Scale == AtcAirportScale.Small)
        {
            var one = all[AtcPosition.Tower];
            foreach (var p in all.Keys.ToList()) all[p] = one;
        }
        else if (Scale == AtcAirportScale.Regional)
        {
            all[AtcPosition.Delivery] = all[AtcPosition.Ground];
            all[AtcPosition.Departure] = all[AtcPosition.Approach];
            all[AtcPosition.Area] = all[AtcPosition.Regional];
            all[AtcPosition.National] = all[AtcPosition.Regional];
            all[AtcPosition.International] = all[AtcPosition.Regional];
        }
        return all;
    }

    private void TransmitOnce(DateTime now, AtcFlightSnapshot f,
        FlightMemory mem, string key, string text,
        AtcPosition position, int priority, string? readback = null)
    {
        var fullKey = key + ":" + f.State;
        if (mem.LastTransmissionKey == fullKey) return;
        mem.LastTransmissionKey = fullKey;
        Transmit(now, f, position, text, false, priority, readback);
    }

    private void Transmit(DateTime now, AtcFlightSnapshot f,
        AtcPosition position, string text, bool pilot, int priority,
        string? readback = null)
    {
        // External/user traffic is an ATC obstacle and strip,
        // never a TrafficBrain pilot we invent readbacks for.
        if (f.UserAircraft || f.External) return;
        _pending.Add(new AtcTransmission(now, position,
            Frequency(position),
            pilot ? f.Callsign : $"{_airport.Ident} {position}",
            text, pilot,
            pilot ? PilotVoice(f) : ControllerVoice(position),
            priority, now.AddSeconds(45)));
        if (readback == null) return;
        // Readback is validated, never assumed (Test 191).
        // Authorization stays Issued until a correct readback;
        // an incorrect one gets "negative" + correction and
        // only the corrected readback moves it to Readback.
        var spoken = InjectReadbackError(now, f, text)
            ? CorruptRunwayReadback(readback) : readback;
        var correct = ValidateReadback(text, spoken);
        _pending.Add(new AtcTransmission(now.AddSeconds(2),
            position, Frequency(position), f.Callsign, spoken,
            true, PilotVoice(f), priority - 1,
            now.AddSeconds(45)));
        if (!correct)
        {
            _pending.Add(new AtcTransmission(now.AddSeconds(4),
                position, Frequency(position),
                $"{_airport.Ident} {position}",
                $"{SpokenCallsign(f)}, negative, readback " +
                $"incorrect. {text}", false,
                ControllerVoice(position), priority,
                now.AddSeconds(45)));
            _pending.Add(new AtcTransmission(now.AddSeconds(6),
                position, Frequency(position), f.Callsign,
                readback, true, PilotVoice(f), priority - 1,
                now.AddSeconds(45)));
        }
        if (_flights.TryGetValue(f.Key, out var mem))
        {
            var spokenText = Normalize(text);
            bool KindMatches(AtcClearanceKind k) => k switch
            {
                AtcClearanceKind.Landing =>
                    spokenText.Contains("cleared to land"),
                AtcClearanceKind.Takeoff =>
                    spokenText.Contains("cleared for take-off") ||
                    spokenText.Contains("cleared for takeoff"),
                AtcClearanceKind.LineUp =>
                    spokenText.Contains("line up"),
                AtcClearanceKind.GoAround =>
                    spokenText.Contains("go around"),
                AtcClearanceKind.Hold =>
                    spokenText.Contains("hold"),
                _ => true
            };
            var auth = mem.Authorizations.Values
                .Where(a => a.State ==
                    AtcAuthorizationState.Issued &&
                    KindMatches(a.Kind))
                .OrderByDescending(a => a.IssuedUtc)
                .FirstOrDefault();
            if (auth != null)
            {
                auth.ReadbackText = readback;
                auth.ReadbackCorrect = true;
                auth.State = AtcAuthorizationState.Readback;
            }
        }
    }

    public AtcVoiceProfile ControllerVoice(AtcPosition position)
    {
        var accent = AccentForAirport(_airport.Ident);
        return new AtcVoiceProfile(accent, "en", PiperHint(accent),
            0.96 + ((int)position % 5) * 0.025,
            Scale == AtcAirportScale.InternationalHub ? 1.04 : 0.98,
            $"ATC-{_airport.Ident}-{position}");
    }

    public static AtcVoiceProfile PilotVoice(AtcFlightSnapshot f)
    {
        var accent = AccentForAirline(f.AirlineIcao);
        var hash = Math.Abs(f.Callsign.Aggregate(7,
            (a, c) => a * 31 + c));
        return new AtcVoiceProfile(accent, "en", PiperHint(accent),
            0.92 + hash % 17 / 100.0, 0.96 + hash % 9 / 100.0,
            $"PILOT-{f.Callsign}");
    }

    private static string PiperHint(string accent) => accent switch
    {
        "es-ES" => "es_ES", "en-GB" => "en_GB", "en-US" => "en_US",
        "de-DE" => "de_DE", "fr-FR" => "fr_FR", "it-IT" => "it_IT",
        "pt-PT" => "pt_PT", "nl-NL" => "nl_NL", "pl-PL" => "pl_PL",
        "tr-TR" => "tr_TR", _ => "en_GB"
    };

    private static string AccentForAirport(string ident)
    {
        if (ident.Length < 2) return "en-GB";
        var p = ident[..2].ToUpperInvariant();
        return p switch
        {
            "LE" or "GC" or "GE" => "es-ES",
            "EG" or "EI" => "en-GB",
            "ED" or "ET" or "LO" or "LS" => "de-DE",
            "LF" => "fr-FR", "LI" => "it-IT", "LP" => "pt-PT",
            "EH" => "nl-NL", "EP" => "pl-PL", "LT" => "tr-TR",
            _ when ident.StartsWith("K", StringComparison.OrdinalIgnoreCase)
                => "en-US",
            _ when ident.StartsWith("C", StringComparison.OrdinalIgnoreCase)
                => "en-US",
            _ => "en-GB"
        };
    }

    private static string AccentForAirline(string icao) =>
        icao.ToUpperInvariant() switch
        {
            "IBE" or "VLG" or "AEA" or "ANE" => "es-ES",
            "BAW" or "EZY" or "RYR" => "en-GB",
            "DLH" or "SWR" or "AUA" => "de-DE",
            "AFR" => "fr-FR", "ITY" => "it-IT", "TAP" => "pt-PT",
            "KLM" => "nl-NL", "LOT" => "pl-PL", "THY" => "tr-TR",
            "AAL" or "DAL" or "UAL" or "UPS" or "FDX" => "en-US",
            _ => "en-GB"
        };

    private static AtcRequestKind ParseRequestKind(string text)
    {
        if (ContainsAny(text, "go around", "go-around", "frustrada",
                "frustrar", "missed approach"))
            return AtcRequestKind.GoAround;
        if (ContainsAny(text, "mayday", "emergency", "pan pan", "emergencia"))
            return AtcRequestKind.Emergency;
        if (ContainsAny(text, "pushback", "push back", "start up",
                "startup", "remolque", "empuje")) return AtcRequestKind.Pushback;
        if (ContainsAny(text, "take off", "takeoff", "departure", "despegar",
                "despegue"))
            return AtcRequestKind.Takeoff;
        if (ContainsAny(text, "landing", "land", "approach", "aterrizar",
                "aterrizaje", "aproximacion"))
            return AtcRequestKind.Landing;
        if (ContainsAny(text, "taxi", "rodaje", "rodar")) return AtcRequestKind.Taxi;
        if (ContainsAny(text, "weather report", "atis",
                "information", "informacion", "qnh"))
            return AtcRequestKind.Information;
        if (ContainsAny(text, "deviation", "deviate",
                "storm", "turbulence", "meteo", "desvio",
                "tormenta", "turbulencia", "weather"))
            return AtcRequestKind.WeatherDeviation;
        if (ContainsAny(text, "direct", "directo")) return AtcRequestKind.Direct;
        // "bajar a nivel 100" es descend aunque lleve "nivel".
        if (ContainsAny(text, "descend", "lower", "bajar", "descender"))
            return AtcRequestKind.Descend;
        if (ContainsAny(text, "climb", "higher", "flight level", "subir",
                "ascender", "nivel"))
            return AtcRequestKind.Climb;
        if (ContainsAny(text, "heading", "turn left", "turn right", "rumbo",
                "girar"))
            return AtcRequestKind.Heading;
        if (ContainsAny(text, "speed", "knots", "slow down",
                "speed up", "velocidad", "nudos")) return AtcRequestKind.Speed;
        if (ContainsAny(text, "runway", "pista")) return AtcRequestKind.Runway;
        if (ContainsAny(text, "priority", "medical", "minimum fuel",
                "prioridad", "medico"))
            return AtcRequestKind.Priority;
        if (ContainsAny(text, "hold", "holding", "espera", "esperar"))
            return AtcRequestKind.Hold;
        if (ContainsAny(text, "frequency", "contact", "frecuencia",
                "contactar"))
            return AtcRequestKind.FrequencyChange;
        if (ContainsAny(text, "squawk", "ident"))
            return AtcRequestKind.SquawkIdent;
        if (ContainsAny(text, "information", "atis", "weather report",
                "qnh", "informacion")) return AtcRequestKind.Information;
        return AtcRequestKind.Unknown;
    }

    private static bool ContainsAny(string text, params string[] words) =>
        words.Any(text.Contains);

    private static AtcCustomDecision Unable(AtcRequestKind kind,
        string reason, string response) =>
        new(false, kind, response, "", AtcClearanceKind.None,
            null, null, reason);

    private static double? ExtractFlightLevel(string text)
    {
        var m = Regex.Match(text,
            @"(?:flight level|nivel(?:\s+de\s+vuelo)?|fl)\s*(\d{2,3})");
        return m.Success ? double.Parse(m.Groups[1].Value,
            CultureInfo.InvariantCulture) : null;
    }

    private static double? ExtractNumber(string text,
        params string[] anchors)
    {
        foreach (var anchor in anchors)
        {
            var m = Regex.Match(text,
                $@"(\d+(?:\.\d+)?)\s*{Regex.Escape(anchor)}");
            if (m.Success) return double.Parse(m.Groups[1].Value,
                CultureInfo.InvariantCulture);
            m = Regex.Match(text,
                $@"{Regex.Escape(anchor)}\s*(\d+(?:\.\d+)?)");
            if (m.Success) return double.Parse(m.Groups[1].Value,
                CultureInfo.InvariantCulture);
        }
        var any = Regex.Match(text, @"\d+(?:\.\d+)?");
        return any.Success ? double.Parse(any.Value,
            CultureInfo.InvariantCulture) : null;
    }

    private static string? ExtractDirectFix(string raw)
    {
        var m = Regex.Match(raw,
            @"(?:direct(?:\s+to)?|directo(?:\s+a)?)\s+([A-Za-z0-9]{3,6})",
            RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value.ToUpperInvariant() : null;
    }

    private static string? ExtractRunway(string text)
    {
        var m = Regex.Match(text,
            @"(?:runway|pista)\s*(\d{1,2})\s*([lrc])?",
            RegexOptions.IgnoreCase);
        return m.Success
            ? m.Groups[1].Value.PadLeft(2, '0') +
              m.Groups[2].Value.ToUpperInvariant()
            : null;
    }

    private static string Normalize(string text)
    {
        var decomposed = text.ToLowerInvariant()
            .Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder();
        foreach (var c in decomposed)
            if (CharUnicodeInfo.GetUnicodeCategory(c) !=
                UnicodeCategory.NonSpacingMark)
                sb.Append(c);
        return sb.ToString();
    }

    private static string SpokenCallsign(AtcFlightSnapshot f)
    {
        var radio = string.IsNullOrWhiteSpace(f.RadioCallsign)
            ? f.Callsign : f.RadioCallsign;
        var digits = new string(radio.Where(char.IsDigit).ToArray());
        var letters = new string(radio.Where(char.IsLetter).ToArray());
        return digits.Length == 0 ? Capitalize(radio.ToLowerInvariant())
            : $"{Capitalize(letters.ToLowerInvariant())} " +
              SpokenDigits(digits);
    }

    public static string SpokenRunway(string runway)
    {
        if (string.IsNullOrWhiteSpace(runway)) return "assigned";
        var digits = new string(runway.Where(char.IsDigit).ToArray());
        var suffix = runway.LastOrDefault(char.IsLetter);
        var side = suffix switch
        {
            'L' or 'l' => " left", 'R' or 'r' => " right",
            'C' or 'c' => " centre", _ => ""
        };
        return SpokenDigits(digits.PadLeft(2, '0')) + side;
    }

    public static string SpokenFrequency(double mhz)
    {
        var whole = (int)Math.Floor(mhz);
        var frac = (int)Math.Round((mhz - whole) * 1000);
        return $"{SpokenDigits(whole.ToString(CultureInfo.InvariantCulture))} " +
               $"decimal {SpokenDigits(frac.ToString("000", CultureInfo.InvariantCulture))}";
    }

    public static string SpokenNumber(double value, int pad = 0)
    {
        var rounded = (long)Math.Round(value);
        var s = rounded.ToString(CultureInfo.InvariantCulture);
        if (pad > 0) s = s.PadLeft(pad, '0');
        return SpokenDigits(s);
    }

    private static string SpokenDigits(string digits) =>
        string.Join(" ", digits.Select(c => c switch
        {
            '0' => "zero", '1' => "one", '2' => "two",
            '3' => "tree", '4' => "fower", '5' => "fife",
            '6' => "six", '7' => "seven", '8' => "eight",
            '9' => "niner", '-' => "minus", _ => c.ToString()
        }));

    private static string Cardinal(double heading) =>
        ((heading % 360 + 360) % 360) switch
        {
            >= 315 or < 45 => "north",
            < 135 => "east", < 225 => "south", _ => "west"
        };

    private static string Capitalize(string s) =>
        s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    private static double WrapAngle(double deg)
    {
        while (deg > 180) deg -= 360;
        while (deg < -180) deg += 360;
        return deg;
    }
}
