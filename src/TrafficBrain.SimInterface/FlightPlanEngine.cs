namespace TrafficBrain.SimInterface;

/// <summary>
/// Flight-plan engine for TrafficBrain.
///
/// What this is: a generic IFR-style plan built only from the origin and
/// destination airports and runways the caller supplies (in the app those
/// come from the Little Navmap DB, never from hard-coded airport data).
/// A plan is a sequence of legs with an altitude and speed constraint per
/// fix, in the shape of a real filing:
///
///   origin/runway  DEP01  SID01  ENR01..ENRnn  ARR01  DWIND  BASE
///   destination/runway, at a semicircular-rule cruise level, with an
///   estimated en-route time and a missed-approach segment.
///
/// What this is not: real navdata. TrafficBrain has no SID/STAR/airway
/// database yet, so DEP/SID/ENR/ARR fixes are synthetic points generated
/// from runway geometry and the great-circle route, and terrain/obstacle
/// clearance is not checked. The plan says so in its warnings instead of
/// pretending the fixes are published procedures. When a navdata source
/// arrives, only the fix generation changes: legs, guidance and the
/// state machine already speak this language.
///
/// Guidance is leg-based with fly-by sequencing, like ApproachEngine:
/// the aircraft intercepts and follows each leg line and the turn to the
/// next leg starts one turn-anticipation distance before the fix, where
/// the anticipation comes from the actual turn angle and the bank-limited
/// turn radius at the current speed. Chasing fixes with a capture radius
/// is what made aircraft orbit a fix their turn radius could not reach.
/// </summary>
public enum FlightPlanKind
{
    /// Origin and destination are the same airport: departure, circuit,
    /// approach and landing back on the same runway (GATE-&gt;GATE).
    LocalCircuit,

    /// Airport to airport: SID-style departure, en-route fixes along the
    /// great circle, STAR-style arrival into the generic approach.
    AirportToAirport
}

public enum FlightPlanLegType
{
    Departure,
    Enroute,
    Arrival,
    Approach,
    MissedApproach
}

public sealed record FlightPlanAirport(
    string Ident, double Latitude, double Longitude, double ElevationFt);

public sealed record FlightPlanRunway(
    string Name, double ThresholdLatitude, double ThresholdLongitude,
    double HeadingDeg, double LengthMeters = 0);

/// Speeds are true airspeeds, matching how AircraftManager integrates
/// position (wind is applied on top). Defaults are A320-class.
public sealed record AircraftPerformanceProfile(
    string Name = "A320",
    double InitialClimbSpeedKts = 170,
    double ClimbSpeedKts = 250,
    double CruiseSpeedKts = 450,
    double ArrivalSpeedKts = 220,
    double ApproachSpeedKts = 180,
    double FinalApproachSpeedKts = 138,
    double MaxCruiseAltitudeFt = 39000,
    double MinRunwayLengthMeters = 1800)
{
    public static AircraftPerformanceProfile Default => new();
}

public sealed record FlightPlanLeg(
    string Name,
    FlightPlanLegType Type,
    double Latitude,
    double Longitude,
    double TargetAltitudeFt,
    double TargetSpeedKts,
    bool FlyBy = true);

public sealed record FlightPlanRequest(
    FlightPlanAirport Origin,
    FlightPlanAirport Destination,
    FlightPlanRunway DepartureRunway,
    FlightPlanRunway ArrivalRunway,
    AircraftPerformanceProfile? Performance = null,
    double? CruiseAltitudeFt = null,
    int Seed = 0);

public sealed class FlightPlan
{
    internal FlightPlan(
        FlightPlanKind kind,
        FlightPlanAirport origin,
        FlightPlanAirport destination,
        FlightPlanRunway departureRunway,
        FlightPlanRunway arrivalRunway,
        IReadOnlyList<FlightPlanLeg> legs,
        IReadOnlyList<FlightPlanLeg> missedApproachLegs,
        double cruiseAltitudeFt,
        double totalDistanceMeters,
        TimeSpan estimatedEnrouteTime,
        IReadOnlyList<string> warnings)
    {
        Kind = kind;
        Origin = origin;
        Destination = destination;
        DepartureRunway = departureRunway;
        ArrivalRunway = arrivalRunway;
        Legs = legs;
        MissedApproachLegs = missedApproachLegs;
        CruiseAltitudeFt = cruiseAltitudeFt;
        TotalDistanceMeters = totalDistanceMeters;
        EstimatedEnrouteTime = estimatedEnrouteTime;
        Warnings = warnings;
    }

    public FlightPlanKind Kind { get; }
    public FlightPlanAirport Origin { get; }
    public FlightPlanAirport Destination { get; }
    public FlightPlanRunway DepartureRunway { get; }
    public FlightPlanRunway ArrivalRunway { get; }
    public IReadOnlyList<FlightPlanLeg> Legs { get; }
    public IReadOnlyList<FlightPlanLeg> MissedApproachLegs { get; }
    public double CruiseAltitudeFt { get; }
    public double TotalDistanceMeters { get; }
    public TimeSpan EstimatedEnrouteTime { get; }
    public IReadOnlyList<string> Warnings { get; }

    /// ICAO-style route string, e.g.
    /// "LEBL/RWY3 DEP01 XWIND DWIND BASE LEBL/RWY3".
    public string Route =>
        $"{Origin.Ident}/{DepartureRunway.Name} " +
        string.Join(" ", Legs
            .Where(l => l.Type != FlightPlanLegType.Approach ||
                        l.Name is "DWIND" or "BASE")
            .Select(l => l.Name)) +
        $" {Destination.Ident}/{ArrivalRunway.Name}";

    public string Summary() =>
        $"{Route}  FL{CruiseAltitudeFt / 100:F0}  " +
        $"{TotalDistanceMeters / 1000:F0} km  " +
        $"EET {EstimatedEnrouteTime:hh\\:mm}";
}

public static class FlightPlanEngine
{
    // Circuit geometry shared with ApproachEngine: downwind is offset
    // 3.2 km left of the centreline, final intercept 8.5 km out.
    private const double DepartureFixAlongMeters = 6000;
    private const double ArrivalGateAlongMeters = 12500;
    private const double EnrouteFixSpacingMeters = 150000;

    public static FlightPlan Create(FlightPlanRequest request)
    {
        Validate(request);
        var perf = request.Performance ?? AircraftPerformanceProfile.Default;
        var origin = request.Origin;
        var destination = request.Destination;
        var warnings = new List<string>
        {
            "Synthetic DEP/SID/ENR/ARR fixes: no SID/STAR/airway navdata loaded yet.",
            "Terrain and obstacle clearance not checked."
        };
        WarnRunway(request.DepartureRunway, perf, "departure", warnings);
        WarnRunway(request.ArrivalRunway, perf, "arrival", warnings);

        var airportDistance = FlightPlanGeo.DistanceMeters(
            origin.Latitude, origin.Longitude,
            destination.Latitude, destination.Longitude);
        var isLocal =
            string.Equals(origin.Ident, destination.Ident,
                          StringComparison.OrdinalIgnoreCase) &&
            airportDistance < 5000;

        var approach = new ApproachProcedure(
            request.ArrivalRunway.ThresholdLatitude,
            request.ArrivalRunway.ThresholdLongitude,
            request.ArrivalRunway.HeadingDeg);
        var patternAltitudeFt =
            destination.ElevationFt + ApproachProcedure.PatternAltitudeAglFt;
        var baseAltitudeFt =
            destination.ElevationFt + ApproachProcedure.BaseAltitudeAglFt;

        var legs = new List<FlightPlanLeg>();
        double cruiseAltitudeFt;

        if (isLocal)
        {
            cruiseAltitudeFt = patternAltitudeFt;
            var departureFrame = new ApproachProcedure(
                request.DepartureRunway.ThresholdLatitude,
                request.DepartureRunway.ThresholdLongitude,
                request.DepartureRunway.HeadingDeg);

            // Rectangular jet circuit: straight climb on runway heading,
            // crosswind, downwind, base, final. The departure fix is
            // 6 km past the threshold so the fly-by turn to crosswind
            // starts around 1,000 ft AGL instead of cutting the corner
            // at 300 ft (checked by simulation of the guidance).
            var dep = departureFrame.Offset(DepartureFixAlongMeters, 0);
            legs.Add(new FlightPlanLeg(
                "DEP01", FlightPlanLegType.Departure, dep.Lat, dep.Lon,
                origin.ElevationFt + 1500, perf.InitialClimbSpeedKts));
            var xwind = departureFrame.Offset(
                DepartureFixAlongMeters,
                -ApproachProcedure.DownwindOffsetMeters);
            legs.Add(new FlightPlanLeg(
                "XWIND", FlightPlanLegType.Enroute, xwind.Lat, xwind.Lon,
                patternAltitudeFt, perf.InitialClimbSpeedKts));
        }
        else
        {
            cruiseAltitudeFt = request.CruiseAltitudeFt ??
                SelectCruiseAltitudeFt(request, airportDistance, perf);
            var departureFrame = new ApproachProcedure(
                request.DepartureRunway.ThresholdLatitude,
                request.DepartureRunway.ThresholdLongitude,
                request.DepartureRunway.HeadingDeg);

            // Noise-abatement style straight climb, then a SID exit fix
            // on the great circle towards the destination.
            var dep = departureFrame.Offset(DepartureFixAlongMeters, 0);
            legs.Add(new FlightPlanLeg(
                "DEP01", FlightPlanLegType.Departure, dep.Lat, dep.Lon,
                origin.ElevationFt + 3000, perf.InitialClimbSpeedKts));

            var course = FlightPlanGeo.InitialBearingDeg(
                origin.Latitude, origin.Longitude,
                destination.Latitude, destination.Longitude);
            var sidDistance = Math.Min(30000, airportDistance * 0.15);
            var sid = FlightPlanGeo.DestinationPoint(
                origin.Latitude, origin.Longitude, course, sidDistance);
            legs.Add(new FlightPlanLeg(
                "SID01", FlightPlanLegType.Departure, sid.Lat, sid.Lon,
                Math.Min(cruiseAltitudeFt, origin.ElevationFt + 10000),
                perf.ClimbSpeedKts));

            // Arrival gate on the extended downwind line, 10 km before
            // the downwind entry, so the arrival joins the circuit in
            // the downwind direction instead of pointing at the runway.
            var arr = approach.Offset(
                ArrivalGateAlongMeters,
                -ApproachProcedure.DownwindOffsetMeters);

            var enrouteDistance = FlightPlanGeo.DistanceMeters(
                sid.Lat, sid.Lon, arr.Lat, arr.Lon);
            var fixCount = (int)Math.Floor(
                enrouteDistance / EnrouteFixSpacingMeters);
            var random = request.Seed == 0 ? null : new Random(request.Seed);
            for (var i = 1; i <= fixCount; i++)
            {
                var fraction = (double)i / (fixCount + 1);
                var point = FlightPlanGeo.IntermediatePoint(
                    sid.Lat, sid.Lon, arr.Lat, arr.Lon, fraction);
                if (random != null)
                {
                    // Deterministic lateral offset per seed, so a fleet
                    // of simulated flights does not all fly the same
                    // line. Seed 0 is the direct great circle.
                    var legCourse = FlightPlanGeo.InitialBearingDeg(
                        sid.Lat, sid.Lon, arr.Lat, arr.Lon);
                    var offset = (random.NextDouble() * 2 - 1) *
                                 Math.Min(8000, enrouteDistance * 0.02);
                    point = FlightPlanGeo.DestinationPoint(
                        point.Lat, point.Lon, legCourse + 90, offset);
                }
                legs.Add(new FlightPlanLeg(
                    $"ENR{i:D2}", FlightPlanLegType.Enroute,
                    point.Lat, point.Lon,
                    cruiseAltitudeFt, perf.CruiseSpeedKts));
            }

            legs.Add(new FlightPlanLeg(
                "ARR01", FlightPlanLegType.Arrival, arr.Lat, arr.Lon,
                destination.ElevationFt + 3500, perf.ArrivalSpeedKts));
        }

        // Generic approach, identical at every airport: downwind, base,
        // threshold. The state machine flies DWIND/BASE with
        // ApproachEngine and FINAL with the glidepath/flare profile.
        legs.Add(new FlightPlanLeg(
            "DWIND", FlightPlanLegType.Approach,
            approach.DownwindEnd.Lat, approach.DownwindEnd.Lon,
            patternAltitudeFt, perf.ApproachSpeedKts));
        legs.Add(new FlightPlanLeg(
            "BASE", FlightPlanLegType.Approach,
            approach.FinalIntercept.Lat, approach.FinalIntercept.Lon,
            baseAltitudeFt, 160));
        legs.Add(new FlightPlanLeg(
            "FINAL", FlightPlanLegType.Approach,
            request.ArrivalRunway.ThresholdLatitude,
            request.ArrivalRunway.ThresholdLongitude,
            destination.ElevationFt, perf.FinalApproachSpeedKts,
            FlyBy: false));

        // Missed approach: climb straight ahead on runway heading to
        // pattern altitude, then rejoin the circuit at crosswind.
        var missed = new List<FlightPlanLeg>();
        var map = approach.Offset(DepartureFixAlongMeters, 0);
        missed.Add(new FlightPlanLeg(
            "MAP01", FlightPlanLegType.MissedApproach, map.Lat, map.Lon,
            patternAltitudeFt, perf.ApproachSpeedKts));
        var mapXwind = approach.Offset(
            DepartureFixAlongMeters,
            -ApproachProcedure.DownwindOffsetMeters);
        missed.Add(new FlightPlanLeg(
            "XWIND", FlightPlanLegType.MissedApproach,
            mapXwind.Lat, mapXwind.Lon,
            patternAltitudeFt, perf.ApproachSpeedKts));
        missed.Add(new FlightPlanLeg(
            "DWIND", FlightPlanLegType.MissedApproach,
            approach.DownwindEnd.Lat, approach.DownwindEnd.Lon,
            patternAltitudeFt, perf.ApproachSpeedKts));

        var (totalDistance, eet) = MeasureRoute(request, legs);

        return new FlightPlan(
            isLocal ? FlightPlanKind.LocalCircuit
                    : FlightPlanKind.AirportToAirport,
            origin, destination,
            request.DepartureRunway, request.ArrivalRunway,
            legs, missed, cruiseAltitudeFt, totalDistance, eet, warnings);
    }

    /// Semicircular rule: eastbound odd flight levels (FL330/350/370),
    /// westbound even (FL320/340/360), higher for longer sectors.
    private static double SelectCruiseAltitudeFt(
        FlightPlanRequest request, double airportDistanceMeters,
        AircraftPerformanceProfile perf)
    {
        var km = airportDistanceMeters / 1000;
        var altitude = km switch
        {
            < 150 => 12000,
            < 300 => 22000,
            < 700 => 32000,
            < 1500 => 35000,
            _ => 37000
        };
        var course = FlightPlanGeo.InitialBearingDeg(
            request.Origin.Latitude, request.Origin.Longitude,
            request.Destination.Latitude, request.Destination.Longitude);
        var eastbound = course is >= 0 and < 180;
        var flightLevel = (int)Math.Round(altitude / 100.0);
        var oddLevel = flightLevel / 10 % 2 == 1;
        if (eastbound != oddLevel)
            flightLevel += eastbound ? 10 : -10;
        altitude = flightLevel * 100.0;
        var floor = Math.Max(request.Origin.ElevationFt,
                             request.Destination.ElevationFt) + 6000;
        return Math.Clamp(altitude, floor, perf.MaxCruiseAltitudeFt);
    }

    private static (double DistanceMeters, TimeSpan Eet) MeasureRoute(
        FlightPlanRequest request, IReadOnlyList<FlightPlanLeg> legs)
    {
        var distance = 0.0;
        var seconds = 0.0;
        var (lat, lon) = (request.DepartureRunway.ThresholdLatitude,
                          request.DepartureRunway.ThresholdLongitude);
        foreach (var leg in legs)
        {
            var legDistance = FlightPlanGeo.DistanceMeters(
                lat, lon, leg.Latitude, leg.Longitude);
            distance += legDistance;
            // Average of the speed constraints at both ends would need
            // the previous leg; the fix constraint alone is close enough
            // for an EET, with a climb/descent allowance on top.
            seconds += legDistance /
                       Math.Max(60, leg.TargetSpeedKts) / 0.514444;
            (lat, lon) = (leg.Latitude, leg.Longitude);
        }
        if (legs.Any(l => l.TargetAltitudeFt > 20000))
            seconds += 10 * 60;
        return (distance, TimeSpan.FromSeconds(seconds));
    }

    private static void WarnRunway(
        FlightPlanRunway runway, AircraftPerformanceProfile perf,
        string role, List<string> warnings)
    {
        if (runway.LengthMeters > 0 &&
            runway.LengthMeters < perf.MinRunwayLengthMeters)
            warnings.Add(
                $"{role} runway {runway.Name} is {runway.LengthMeters:F0} m, " +
                $"below the {perf.Name} planning minimum " +
                $"{perf.MinRunwayLengthMeters:F0} m.");
    }

    private static void Validate(FlightPlanRequest request)
    {
        ValidateAirport(request.Origin, nameof(request.Origin));
        ValidateAirport(request.Destination, nameof(request.Destination));
        ValidateRunway(request.DepartureRunway, nameof(request.DepartureRunway));
        ValidateRunway(request.ArrivalRunway, nameof(request.ArrivalRunway));
    }

    private static void ValidateAirport(FlightPlanAirport airport, string name)
    {
        if (string.IsNullOrWhiteSpace(airport.Ident))
            throw new ArgumentException("Airport ident is empty.", name);
        if (airport.Latitude is < -90 or > 90 ||
            airport.Longitude is < -180 or > 180 ||
            double.IsNaN(airport.Latitude) ||
            double.IsNaN(airport.Longitude))
            throw new ArgumentException(
                $"Airport {airport.Ident} has invalid coordinates.", name);
    }

    private static void ValidateRunway(FlightPlanRunway runway, string name)
    {
        if (runway.ThresholdLatitude is < -90 or > 90 ||
            runway.ThresholdLongitude is < -180 or > 180 ||
            double.IsNaN(runway.HeadingDeg))
            throw new ArgumentException(
                $"Runway {runway.Name} has invalid threshold/heading.", name);
    }
}

public sealed record FlightPlanGuidanceSnapshot(
    FlightPlanLeg ActiveLeg,
    int ActiveLegIndex,
    double DesiredHeadingDeg,
    double TargetAltitudeFt,
    double TargetSpeedKts,
    double TargetVerticalSpeedFpm,
    double DistanceToFixMeters,
    double CrossTrackMeters,
    double RemainingDistanceMeters,
    FlightPlanLeg? SequencedLeg);

/// <summary>
/// Flies a FlightPlan leg by leg. The caller (AircraftManager) owns the
/// state machine and the kinematics; this only answers, each frame:
/// which leg is active, what heading intercepts and follows it, and what
/// altitude/speed/vertical speed the profile wants now.
/// </summary>
public sealed class FlightPlanGuidance
{
    // Descent profile angle for the top-of-descent calculation. 2.5 deg
    // is a normal airliner idle descent; the final approach keeps its
    // own 3 deg glidepath in AircraftManager.
    private const double DescentAngleDeg = 2.5;
    private const double MaxBankDeg = 25;

    private readonly double[] _legLengthsMeters;
    private readonly double _approachDistanceMeters;
    private (double Lat, double Lon) _legStart;

    public FlightPlanGuidance(FlightPlan plan)
    {
        Plan = plan;
        _legStart = (plan.DepartureRunway.ThresholdLatitude,
                     plan.DepartureRunway.ThresholdLongitude);
        _legLengthsMeters = new double[plan.Legs.Count];
        var (lat, lon) = _legStart;
        for (var i = 0; i < plan.Legs.Count; i++)
        {
            _legLengthsMeters[i] = FlightPlanGeo.DistanceMeters(
                lat, lon, plan.Legs[i].Latitude, plan.Legs[i].Longitude);
            (lat, lon) = (plan.Legs[i].Latitude, plan.Legs[i].Longitude);
        }
        // Distance from the DWIND leg to the threshold. The descent
        // profile is anchored at pattern altitude over the downwind
        // entry, not at the threshold, or it would deliver the
        // aircraft thousands of feet high at the circuit.
        _approachDistanceMeters = plan.Legs
            .Select((leg, i) => (leg, i))
            .Where(x => x.leg.Type == FlightPlanLegType.Approach)
            .Sum(x => _legLengthsMeters[x.i]);
    }

    public FlightPlan Plan { get; }
    public int ActiveLegIndex { get; private set; }
    public FlightPlanLeg ActiveLeg => Plan.Legs[ActiveLegIndex];
    public bool IsComplete => ActiveLegIndex >= Plan.Legs.Count - 1 &&
                              ActiveLeg.Name == "FINAL";

    /// Jump to a leg by name (go-around rejoin, approach handover).
    /// The leg start becomes the previous fix, so cross-track guidance
    /// still refers to the planned line.
    public bool SetActiveLegByName(string name)
    {
        for (var i = 0; i < Plan.Legs.Count; i++)
        {
            if (!string.Equals(Plan.Legs[i].Name, name,
                               StringComparison.OrdinalIgnoreCase))
                continue;
            ActiveLegIndex = i;
            _legStart = i == 0
                ? (Plan.DepartureRunway.ThresholdLatitude,
                   Plan.DepartureRunway.ThresholdLongitude)
                : (Plan.Legs[i - 1].Latitude, Plan.Legs[i - 1].Longitude);
            return true;
        }
        return false;
    }

    public FlightPlanGuidanceSnapshot Update(
        double latitude, double longitude,
        double altitudeFt, double speedKts)
    {
        FlightPlanLeg? sequenced = null;

        // Fly-by sequencing. Approach legs (DWIND/BASE/FINAL) are flown
        // by the approach state machine, so guidance never sequences
        // past DWIND on its own: reaching DWIND is the handover signal.
        while (ActiveLeg.Type != FlightPlanLegType.Approach)
        {
            var leg = ActiveLeg;
            var along = FlightPlanGeo.AlongTrackMeters(
                _legStart.Lat, _legStart.Lon,
                leg.Latitude, leg.Longitude, latitude, longitude);
            var distanceToFix = FlightPlanGeo.DistanceMeters(
                latitude, longitude, leg.Latitude, leg.Longitude);
            var anticipation = TurnAnticipationMeters(speedKts);
            var capture = Math.Clamp(
                TurnRadiusMeters(speedKts) * 0.6, 400, 2500);
            if (along < _legLengthsMeters[ActiveLegIndex] - anticipation &&
                distanceToFix >= capture)
                break;

            sequenced = leg;
            _legStart = (leg.Latitude, leg.Longitude);
            ActiveLegIndex++;
            if (ActiveLegIndex >= Plan.Legs.Count)
            {
                ActiveLegIndex = Plan.Legs.Count - 1;
                break;
            }
        }

        var active = ActiveLeg;
        var legBearing = FlightPlanGeo.InitialBearingDeg(
            _legStart.Lat, _legStart.Lon, active.Latitude, active.Longitude);
        var alongTrack = FlightPlanGeo.AlongTrackMeters(
            _legStart.Lat, _legStart.Lon,
            active.Latitude, active.Longitude, latitude, longitude);
        var crossTrack = FlightPlanGeo.CrossTrackMeters(
            _legStart.Lat, _legStart.Lon,
            active.Latitude, active.Longitude, latitude, longitude);
        var distanceToActiveFix = FlightPlanGeo.DistanceMeters(
            latitude, longitude, active.Latitude, active.Longitude);

        // Steer at a lookahead point on the leg line: converges to the
        // line with a capped intercept instead of pointing at the fix.
        var lookahead = Math.Clamp(speedKts * 0.514444 * 20, 1500, 8000);
        var aimAlong = Math.Clamp(
            alongTrack + lookahead, 0,
            _legLengthsMeters[ActiveLegIndex] + lookahead);
        var aim = FlightPlanGeo.DestinationPoint(
            _legStart.Lat, _legStart.Lon, legBearing, aimAlong);
        var desiredHeading = FlightPlanGeo.InitialBearingDeg(
            latitude, longitude, aim.Lat, aim.Lon);
        var intercept = FlightPlanGeo.WrapAngle(desiredHeading - legBearing);
        desiredHeading = FlightPlanGeo.NormalizeHeading(
            legBearing + Math.Clamp(intercept, -40, 40));

        var remaining = Math.Max(
            0, _legLengthsMeters[ActiveLegIndex] - alongTrack);
        for (var i = ActiveLegIndex + 1; i < Plan.Legs.Count; i++)
            remaining += _legLengthsMeters[i];

        var targetAltitude = TargetAltitudeFt(active, remaining);
        var targetSpeed = active.TargetSpeedKts;
        if (altitudeFt < 10000)
            targetSpeed = Math.Min(targetSpeed, 250);
        var targetVs = TargetVerticalSpeedFpm(
            active, altitudeFt, targetAltitude, speedKts);

        return new FlightPlanGuidanceSnapshot(
            active, ActiveLegIndex, desiredHeading,
            targetAltitude, targetSpeed, targetVs,
            distanceToActiveFix, crossTrack, remaining, sequenced);
    }

    /// Altitude the profile wants now: the active fix constraint, but
    /// never above the descent profile to the destination. That cap is
    /// what starts the descent at top of descent instead of arriving
    /// over the arrival gate at cruise level.
    private double TargetAltitudeFt(FlightPlanLeg active, double remainingMeters)
    {
        var target = active.TargetAltitudeFt;
        if (Plan.Kind == FlightPlanKind.AirportToAirport &&
            active.Type is FlightPlanLegType.Enroute or
                           FlightPlanLegType.Arrival)
        {
            var profileCap = Plan.Destination.ElevationFt +
                ApproachProcedure.PatternAltitudeAglFt +
                Math.Max(0, remainingMeters - _approachDistanceMeters) *
                Math.Tan(DescentAngleDeg * Math.PI / 180) * 3.28084;
            target = Math.Min(target, profileCap);
        }
        return target;
    }

    private double TargetVerticalSpeedFpm(
        FlightPlanLeg active, double altitudeFt,
        double targetAltitudeFt, double speedKts)
    {
        var error = targetAltitudeFt - altitudeFt;
        var onDescentProfile =
            Plan.Kind == FlightPlanKind.AirportToAirport &&
            active.Type is FlightPlanLegType.Enroute or
                           FlightPlanLegType.Arrival &&
            targetAltitudeFt < active.TargetAltitudeFt - 100;

        if (onDescentProfile && error <= 100)
        {
            // Ride the profile down: feed-forward sink for the profile
            // angle at the current speed, plus a correction if above it.
            var profileVs = -Math.Max(60, speedKts) * 0.514444 *
                            Math.Tan(DescentAngleDeg * Math.PI / 180) *
                            196.85;
            var correction = error < -100
                ? -Math.Clamp(-error, 0, 800)
                : 0;
            return Math.Clamp(profileVs + correction, -2200, 0);
        }

        var climbLimit = altitudeFt switch
        {
            < 10000 => 1800,
            < 25000 => 1500,
            _ => 1000
        };
        return Math.Clamp(error * 2, -1800, climbLimit);
    }

    /// Distance before the fix where the turn to the next leg starts:
    /// turn radius times tan(half the turn angle), capped at 45% of the
    /// leg so a short leg is not sequenced the moment it becomes active.
    private double TurnAnticipationMeters(double speedKts)
    {
        if (ActiveLegIndex + 1 >= Plan.Legs.Count) return 300;
        var leg = ActiveLeg;
        var next = Plan.Legs[ActiveLegIndex + 1];
        var inbound = FlightPlanGeo.InitialBearingDeg(
            _legStart.Lat, _legStart.Lon, leg.Latitude, leg.Longitude);
        var outbound = FlightPlanGeo.InitialBearingDeg(
            leg.Latitude, leg.Longitude, next.Latitude, next.Longitude);
        var turnDeg = Math.Abs(FlightPlanGeo.WrapAngle(outbound - inbound));
        if (turnDeg < 5) return 300;
        var anticipation = TurnRadiusMeters(speedKts) *
            Math.Tan(Math.Min(turnDeg, 120) / 2 * Math.PI / 180);
        return Math.Min(
            anticipation, _legLengthsMeters[ActiveLegIndex] * 0.45);
    }

    /// Bank-limited turn radius: standard rate at low speed, 25 deg of
    /// bank at high speed (a 450 kt turn is ~12 km across, not 1.6 km).
    public static double TurnRadiusMeters(double speedKts)
    {
        var speedMs = Math.Max(30, speedKts) * 0.514444;
        var omegaRad = Math.Min(
            3 * Math.PI / 180,
            9.81 * Math.Tan(MaxBankDeg * Math.PI / 180) / speedMs);
        return speedMs / omegaRad;
    }
}

/// Spherical-earth helpers for the flight-plan engine. The rest of the
/// project uses flat-earth offsets around one airport, which is fine
/// inside a circuit and wrong over a 500 km en-route leg.
public static class FlightPlanGeo
{
    private const double EarthRadiusMeters = 6371000;

    public static double DistanceMeters(
        double lat1, double lon1, double lat2, double lon2)
    {
        var dLat = ToRad(lat2 - lat1);
        var dLon = ToRad(lon2 - lon1);
        var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                Math.Cos(ToRad(lat1)) * Math.Cos(ToRad(lat2)) *
                Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        return EarthRadiusMeters * 2 *
               Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
    }

    public static double InitialBearingDeg(
        double lat1, double lon1, double lat2, double lon2)
    {
        var dLon = ToRad(lon2 - lon1);
        var y = Math.Sin(dLon) * Math.Cos(ToRad(lat2));
        var x = Math.Cos(ToRad(lat1)) * Math.Sin(ToRad(lat2)) -
                Math.Sin(ToRad(lat1)) * Math.Cos(ToRad(lat2)) *
                Math.Cos(dLon);
        return NormalizeHeading(ToDeg(Math.Atan2(y, x)));
    }

    public static (double Lat, double Lon) DestinationPoint(
        double lat, double lon, double bearingDeg, double distanceMeters)
    {
        var angular = distanceMeters / EarthRadiusMeters;
        var bearing = ToRad(bearingDeg);
        var lat1 = ToRad(lat);
        var lon1 = ToRad(lon);
        var lat2 = Math.Asin(
            Math.Sin(lat1) * Math.Cos(angular) +
            Math.Cos(lat1) * Math.Sin(angular) * Math.Cos(bearing));
        var lon2 = lon1 + Math.Atan2(
            Math.Sin(bearing) * Math.Sin(angular) * Math.Cos(lat1),
            Math.Cos(angular) - Math.Sin(lat1) * Math.Sin(lat2));
        return (ToDeg(lat2), NormalizeLongitude(ToDeg(lon2)));
    }

    public static (double Lat, double Lon) IntermediatePoint(
        double lat1, double lon1, double lat2, double lon2, double fraction)
    {
        var distance = DistanceMeters(lat1, lon1, lat2, lon2);
        var bearing = InitialBearingDeg(lat1, lon1, lat2, lon2);
        return DestinationPoint(lat1, lon1, bearing, distance * fraction);
    }

    /// Signed metres right of the leg line from -> to.
    public static double CrossTrackMeters(
        double fromLat, double fromLon, double toLat, double toLon,
        double lat, double lon)
    {
        var distanceFromStart = DistanceMeters(fromLat, fromLon, lat, lon);
        var bearingToPoint = InitialBearingDeg(fromLat, fromLon, lat, lon);
        var legBearing = InitialBearingDeg(fromLat, fromLon, toLat, toLon);
        return Math.Asin(Math.Clamp(
            Math.Sin(distanceFromStart / EarthRadiusMeters) *
            Math.Sin(ToRad(bearingToPoint - legBearing)), -1, 1)) *
            EarthRadiusMeters;
    }

    /// Metres along the leg line from -> to (negative before the start,
    /// beyond the leg length past the fix).
    public static double AlongTrackMeters(
        double fromLat, double fromLon, double toLat, double toLon,
        double lat, double lon)
    {
        var distanceFromStart = DistanceMeters(fromLat, fromLon, lat, lon);
        var cross = CrossTrackMeters(fromLat, fromLon, toLat, toLon, lat, lon);
        var along = Math.Acos(Math.Clamp(
            Math.Cos(distanceFromStart / EarthRadiusMeters) /
            Math.Cos(cross / EarthRadiusMeters), -1, 1)) *
            EarthRadiusMeters;
        var bearingToPoint = InitialBearingDeg(fromLat, fromLon, lat, lon);
        var legBearing = InitialBearingDeg(fromLat, fromLon, toLat, toLon);
        return Math.Abs(WrapAngle(bearingToPoint - legBearing)) > 90
            ? -along
            : along;
    }

    public static double WrapAngle(double angle)
    {
        while (angle > 180) angle -= 360;
        while (angle < -180) angle += 360;
        return angle;
    }

    public static double NormalizeHeading(double heading)
    {
        heading %= 360;
        return heading < 0 ? heading + 360 : heading;
    }

    private static double NormalizeLongitude(double longitude)
    {
        while (longitude > 180) longitude -= 360;
        while (longitude < -180) longitude += 360;
        return longitude;
    }

    private static double ToRad(double degrees) => degrees * Math.PI / 180;
    private static double ToDeg(double radians) => radians * 180 / Math.PI;
}
