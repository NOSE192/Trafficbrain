using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TrafficBrain.SimInterface;

/// <summary>
/// Test 185: universal, offline ATC brain.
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
    double WindGustKt = 0);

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
    string AssignedRunway = "");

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

    public bool Enabled { get; set; } = true;
    public double HumanErrorRate { get; set; } = 0.03;
    public AtcAirportScale Scale { get; private set; } =
        AtcAirportScale.Small;
    public IReadOnlyDictionary<AtcPosition, double> Frequencies =>
        _frequencies;
    private Dictionary<AtcPosition, double> _frequencies = new();

    public bool StormSuspended =>
        (_airport.PrecipState == 4 && _airport.PrecipRate >= 3) ||
        _airport.WindKt >= 35 || _airport.WindGustKt >= 45 ||
        (_airport.PrecipState != 2 &&
         _airport.VisibilityMeters < 550);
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
            }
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
        static double EtaKey(AtcFlightSnapshot f) =>
            f.EtaThresholdSec is { } e && double.IsFinite(e)
                ? e : -1;
        var arrivals = live.Where(IsArrival)
            .OrderByDescending(f => f.Emergency)
            .ThenBy(f => f.GroundPriority < 0 ? 0 : 1)
            .ThenBy(EtaKey)
            .ToList();
        var departures = live.Where(f => f.State is
                AircraftManager.AircraftState.HoldingShort or
                AircraftManager.AircraftState.LineUp)
            .OrderByDescending(f => f.Emergency)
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
                : EtaKey(relArrivals[0]) < 0
                    ? 0 : EtaKey(relArrivals[0]);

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
                    ? WakeBufferSec(f.WakeCategory, arr.WakeCategory)
                    : 0;
                lineUp = first && relOccupants.Count == 0 && !StormSuspended &&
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
                    : StormSuspended ? "departures suspended · thunderstorm/windshear"
                    : relOccupants.Count > 0
                        ? $"runway occupied · clear in " +
                          $"{relClearSec:F0} s"
                        : $"arrival in {firstArrivalEta:F0} s · " +
                          $"departure needs {departureNeed:F0} s";
                if (lineUp)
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
                    ? WakeBufferSec(f.WakeCategory, arrDep.WakeCategory)
                    : 0;
                takeoff = !StormSuspended && relOccupants.All(o => o.Key == f.Key) &&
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
                    : StormSuspended
                        ? "take-off clearance cancelled · thunderstorm/windshear"
                        : "waiting for protected departure gap";
                if (takeoff && !mem.TakeoffClearanceIssued)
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
                     eta - le >= WakeBufferSec(
                         leader.WakeCategory, f.WakeCategory));
                // Estela solo tras ocupante que DESPEGA (reloj
                // desde liftoff); una llegada que libera no
                // impone 45 s extra o la separación anticipada
                // no autorizaba nunca en final típica.
                var wakeAfterOccupant = relOccupants
                    .Where(o => o.State is
                        AircraftManager.AircraftState.LineUp or
                        AircraftManager.AircraftState.Takeoff or
                        AircraftManager.AircraftState.TakingOff)
                    .Select(o => WakeBufferSec(
                        o.WakeCategory, f.WakeCategory))
                    .DefaultIfEmpty(0).Max();
                var lineUpWillDepart = relOccupants.All(o =>
                    o.State != AircraftManager.AircraftState.LineUp ||
                    eta > PredictedDepartureOccupancySec(o) +
                          SafetyBufferSec());
                var clearByThreshold = lineUpWillDepart &&
                    relClearSec + wakeAfterOccupant <=
                    eta - AnticipatedSeparationMarginSec();
                landing = !StormSuspended && etaKnown && wakeOk && clearByThreshold &&
                          relArrivals.FirstOrDefault()?.Key == f.Key;
                // Anticipated separation, stated in the reason so
                // Jon can see why a landing clearance exists while
                // another aircraft is still physically on the
                // runway vacating.
                reason = landing
                    ? relOccupants.Count == 0
                        ? "runway clear"
                        : $"anticipated separation · runway clear " +
                          $"in {relClearSec:F0} s, " +
                          $"threshold in {eta:F0} s"
                    : !wakeOk ? "wake-turbulence spacing"
                    : StormSuspended
                        ? "thunderstorm/windshear · expect go-around"
                        : $"continue approach · runway clear in " +
                      $"{relClearSec:F0} s, " +
                      $"threshold in {eta:F0} s";
                mem.Clearance = landing
                    ?  $"cleared to land runway {runway}"
                    : "continue approach";
                if (landing && !mem.LandingClearanceIssued)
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
                var decisionGate = Math.Max(18,
                    12 + SafetyBufferSec());
                // Mismo predicado que denegó el aterrizaje: si
                // al gate no está cleared, go-around con altura
                // para volarlo, no a 600 m.
                if (!landing && etaKnown && eta <= decisionGate &&
                    !mem.GoAroundIssued)
                {
                    goAround = true;
                    mem.GoAroundIssued = true;
                    mem.Clearance = "go around";
                    reason = StormSuspended
                        ? "thunderstorm/windshear on final"
                        : $"runway not predicted clear · " +
                             $"clear {relClearSec:F0} s " +
                             $"vs threshold {eta:F0} s";
                    Transmit(nowUtc, f, AtcPosition.Tower,
                        $"{SpokenCallsign(f)}, go around, " +
                        (StormSuspended
                            ? "windshear reported on final. "
                            : "runway occupied. ") +
                        "Climb straight ahead, contact " +
                        $"Approach {SpokenFrequency(Frequency(AtcPosition.Approach))}.",
                        false, 100,
                        readback: $"Going around, {SpokenCallsign(f)}.");
                }
                speedCap = eta > 180 ? 220 : eta > 90 ? 180 : 160;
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
                mem.Clearance, reason, f.Stand, f.Origin,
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
            (StormSuspended ? " · STORM SUSPENDED" : "") + " · " +
            $"{live.Count} strips · {arrivals.Count} arrivals · " +
            $"{departures.Count} departures · runway clear " +
            $"{predictedRunwayClearSec:F0} s";
        return new AtcTickResult(strips, decisions, transmissions,
            Scale, summary);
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
                Transmit(nowUtc, flight, mem.Position, response,
                    false, 70, readback);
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
                // Custom no salta la secuencia (auditoría 185):
                // pista ocupada por otro o llegada sin gap =
                // unable, igual que la puerta automática.
                var others = _flights.Values.Select(m2 => m2.Last)
                    .Where(o => o.Key != flight.Key).ToList();
                if (StormSuspended)
                    return Denied("thunderstorm suspension",
                        "unable line up, departures suspended due thunderstorm.");
                if (others.Any(o => IsRunwayOccupant(o) &&
                        SameTimeline(flight, o)))
                    return Denied("runway occupied",
                        "unable line up, runway occupied, hold short.");
                var need = PredictedDepartureOccupancySec(flight) +
                           SafetyBufferSec();
                var inbound = others.Where(o => IsArrival(o) &&
                        SameTimeline(flight, o))
                    .Select(o => o.EtaThresholdSec is { } e2 &&
                                 double.IsFinite(e2) ? e2 : 0)
                    .DefaultIfEmpty(double.MaxValue).Min();
                if (inbound <= need +
                    (others.FirstOrDefault(o => IsArrival(o) &&
                        SameTimeline(flight, o)) is { } ia
                        ? WakeBufferSec(flight.WakeCategory,
                            ia.WakeCategory) : 0))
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
                    "climb straight ahead, contact approach.",
                    $"Going around, {call}.",
                    reason: "pilot-requested go-around / missed approach");
            case AtcRequestKind.Landing:
                if (StormSuspended)
                    return Denied("thunderstorm suspension",
                        "unable landing clearance, windshear reported, expect go-around.");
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
        var critical = new[]
        {
            "runway", "cleared", "hold short", "line up",
            "squawk", "flight level", "heading"
        };
        var c = Normalize(clearance);
        var r = Normalize(readback);
        return critical.Where(c.Contains).All(r.Contains);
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

    private static double WakeBufferSec(char leader, char follower) =>
        (leader, follower) switch
        {
            ('J', 'H') => 90, ('J', 'M') => 120, ('J', _) => 150,
            ('H', 'M') => 90, ('H', 'L') => 120,
            ('M', 'L') => 90,
            _ => 45
        };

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
        if (readback != null)
            _pending.Add(new AtcTransmission(now.AddSeconds(2),
                position, Frequency(position), f.Callsign, readback,
                true, PilotVoice(f), priority - 1,
                now.AddSeconds(45)));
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
