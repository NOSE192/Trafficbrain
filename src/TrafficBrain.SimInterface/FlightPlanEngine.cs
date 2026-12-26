namespace TrafficBrain.SimInterface;

/// <summary>
/// Flight-plan engine for TrafficBrain.
///
/// What this is: a generic IFR-style plan built only from the origin and
/// destination airports and runways the caller supplies (in the app those
/// come from MSFS Facility Data, never from hard-coded airport data).
/// A plan is a sequence of legs with an altitude and speed constraint per
/// fix, in the shape of a real filing:
///
///   origin/runway  DEP01  SID01  ENR01..ENRnn  ARR01  DWIND  BASE
///   destination/runway, at a semicircular-rule cruise level, with an
///   estimated en-route time and a missed-approach segment.
///
/// Navdata: when the caller supplies an airway route and/or SID/STAR
/// procedure legs (from MSFS Facility Data DEPARTURE/ARRIVAL/
/// APPROACH), those real fixes and constraints are used. Without
/// them DEP/SID/ENR/ARR fixes are synthetic points generated from
/// runway geometry and the great-circle route, and the plan says so in
/// its warnings instead of pretending they are published procedures.
/// Terrain/obstacle clearance (MORA) is not checked yet either way.
///
/// Every plan also carries a dispatch OFP (DispatchPlanner): cost
/// index, cruise levels with step climbs, TOC/TOD, fuel, weights and a
/// navlog, computed locally. Guidance flies the same
/// altitude/speed profile the OFP prints.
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
    double HeadingDeg, double LengthMeters = 0,
    // Test 199: threshold / far-end elevations travel WITH the
    // runway. Without them TransitionToDownwind kept the ORIGIN
    // elevations and an arrival at a high field (LEBL -> LEMD,
    // ~2,000 ft) flew its glidepath underground. NaN = unknown,
    // caller falls back to the destination elevation.
    double ThresholdElevFt = double.NaN,
    double FarEndElevFt = double.NaN);

/// Speeds are true airspeeds, matching how AircraftManager integrates
/// position (wind is applied on top). Defaults are A320neo-class with
/// the standard 250/300/M0.78 climb and M0.78/280/250 descent speed
/// schedule and dispatch weights for the OFP.
public sealed record AircraftPerformanceProfile(
    string Name = "A320",
    double InitialClimbSpeedKts = 170,
    double ClimbSpeedKts = 250,
    double CruiseSpeedKts = 450,
    double ArrivalSpeedKts = 220,
    double ApproachSpeedKts = 180,
    double FinalApproachSpeedKts = 138,
    double MaxCruiseAltitudeFt = 39000,
    double MinRunwayLengthMeters = 1800,
    int CostIndex = 20,
    double CruiseMach = 0.78,
    double ClimbIasKts = 300,
    double DescentIasKts = 280,
    double OperatingEmptyWeightKg = 42600,
    double MaxZeroFuelWeightKg = 62500,
    double MaxTakeoffWeightKg = 79000,
    double MaxLandingWeightKg = 67400,
    double PayloadKg = 14000,
    int Seats = 186,
    double ClimbGradientFtPerMeter = 0.22,
    int Passengers = 158,
    double MaxCrosswindKts = 38,
    double MaxTailwindKts = 10,
    double RequiredTakeoffDistanceMeters = 1800,
    double RequiredLandingDistanceMeters = 1800,
    double FuelKg = 6500)
{
    public static AircraftPerformanceProfile Default => new();

    /// Performance profile for one concrete flight: type data plus
    /// its actual load, so the plan, the OFP and the guidance fly
    /// this aircraft at this weight instead of a generic A320.
    /// Speeds scale with the instance (V-speeds already follow
    /// sqrt(weight)); the downwind/base speeds keep the same
    /// offsets above final-approach speed the generic circuit
    /// used (180/160/138 kt for the default A320).
    public static AircraftPerformanceProfile FromInstance(
        AircraftInstance instance)
    {
        var type = instance.Type;
        var finalSpeed = instance.ApproachSpeedKts;
        // Test 199: ceiling and IAS schedule by CLASS, derived
        // from the type (Mach + MTOW), not the A320 defaults.
        // An ATR (M0.41) was planned at FL330+ with a 300 kt
        // climb IAS it cannot fly; a C172 at 250 IAS below
        // FL100. Jets keep the old 300/280/FL390 schedule.
        var slow = type.CruiseMach < 0.50;
        var lightGa = slow && type.MaxTakeoffWeightKg < 7000;
        var ceilingFt = lightGa ? 10000.0
            : slow ? 25000.0
            : type.CruiseMach < 0.70 ? 35000.0 : 39000.0;
        var climbIas = slow
            ? finalSpeed + (lightGa ? 15.0 : 60.0) : 300.0;
        var descentIas = slow
            ? finalSpeed + (lightGa ? 25.0 : 80.0) : 280.0;
        return new AircraftPerformanceProfile(
            Name: type.IcaoType,
            InitialClimbSpeedKts: instance.RotationSpeedKts + 25,
            ClimbSpeedKts: Math.Min(250, climbIas + 30),
            CruiseSpeedKts: DispatchPlanner.TasFromMach(
                type.CruiseMach, Math.Min(35000, ceilingFt)),
            ArrivalSpeedKts: Math.Min(
                Math.Min(250, finalSpeed + 82), descentIas + 20),
            ApproachSpeedKts: Math.Min(
                finalSpeed + 42, descentIas + 10),
            MaxCruiseAltitudeFt: ceilingFt,
            ClimbIasKts: climbIas,
            DescentIasKts: descentIas,
            FinalApproachSpeedKts: finalSpeed,
            MinRunwayLengthMeters: Math.Max(
                instance.RequiredTakeoffDistanceMeters,
                instance.RequiredLandingDistanceMeters),
            CruiseMach: type.CruiseMach,
            OperatingEmptyWeightKg: type.OperatingEmptyWeightKg,
            MaxZeroFuelWeightKg: type.MaxZeroFuelWeightKg,
            MaxTakeoffWeightKg: type.MaxTakeoffWeightKg,
            MaxLandingWeightKg: type.MaxLandingWeightKg,
            PayloadKg: instance.Load.PayloadKg,
            Seats: type.Seats,
            ClimbGradientFtPerMeter: Math.Clamp(
                0.22 * instance.ClimbFactor, 0.15, 0.28),
            Passengers: instance.Load.Passengers,
            MaxCrosswindKts: type.MaxCrosswindKts,
            MaxTailwindKts: type.MaxTailwindKts,
            RequiredTakeoffDistanceMeters:
                instance.RequiredTakeoffDistanceMeters,
            RequiredLandingDistanceMeters:
                instance.RequiredLandingDistanceMeters,
            FuelKg: instance.Load.FuelKg);
    }
}

/// A real en-route fix from navdata, with the airway used to reach it
/// and that airway segment's published altitude band when known.
/// Published vertical restriction semantics (Facility
/// APPROACH_ALT_DESC). None means the fix carries no vertical
/// restriction: profile altitude flies, never an invented AT.
public enum AltitudeRestrictionKind
{
    None, At, AtOrAbove, AtOrBelow, Between
}

public sealed record NavRouteFix(
    string Name, double Latitude, double Longitude,
    string? ViaAirway = null,
    double? MinimumAltitudeFt = null,
    double? MaximumAltitudeFt = null);

/// One leg of a published SID/STAR from navdata, with its altitude
/// constraints and speed limit when published.
public sealed record ProcedureLeg(
    string Name, double Latitude, double Longitude,
    double? AltitudeConstraintFt = null,
    double? MinimumAltitudeFt = null,
    double? SpeedLimitKts = null,
    bool FlyBy = true,
    double? MaximumAltitudeFt = null,
    AltitudeRestrictionKind Restriction =
        AltitudeRestrictionKind.None)
{
    /// Normalised restriction: explicit kind wins; legacy callers
    /// that only set AltitudeConstraintFt mean AT, only a minimum
    /// means AT OR ABOVE, only a maximum AT OR BELOW.
    public AltitudeRestrictionKind EffectiveRestriction =>
        Restriction != AltitudeRestrictionKind.None ? Restriction :
        AltitudeConstraintFt.HasValue ? AltitudeRestrictionKind.At :
        MinimumAltitudeFt.HasValue && MaximumAltitudeFt.HasValue
            ? AltitudeRestrictionKind.Between :
        MinimumAltitudeFt.HasValue
            ? AltitudeRestrictionKind.AtOrAbove :
        MaximumAltitudeFt.HasValue
            ? AltitudeRestrictionKind.AtOrBelow :
        AltitudeRestrictionKind.None;
}

public sealed record ProcedurePlan(
    string Name, IReadOnlyList<ProcedureLeg> Legs);

public sealed record FlightPlanLeg(
    string Name,
    FlightPlanLegType Type,
    double Latitude,
    double Longitude,
    double TargetAltitudeFt,
    double TargetSpeedKts,
    bool FlyBy = true,
    string? ViaAirway = null,
    double? MinimumAltitudeFt = null,
    double? MaximumAltitudeFt = null,
    double? SpeedLimitKts = null,
    AltitudeRestrictionKind Restriction =
        AltitudeRestrictionKind.None);

public sealed record FlightPlanRequest(
    FlightPlanAirport Origin,
    FlightPlanAirport Destination,
    FlightPlanRunway DepartureRunway,
    FlightPlanRunway ArrivalRunway,
    AircraftPerformanceProfile? Performance = null,
    double? CruiseAltitudeFt = null,
    int Seed = 0,
    IReadOnlyList<NavRouteFix>? NavRoute = null,
    ProcedurePlan? DepartureProcedure = null,
    ProcedurePlan? ArrivalProcedure = null,
    FlightPlanAirport? Alternate = null,
    double AverageWindComponentKts = 0,
    double IsaDeviationC = 0,
    double? PayloadKg = null,
    int? CostIndex = null,
    int? Passengers = null);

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
        IReadOnlyList<string> warnings,
        OperationalFlightPlan? ofp = null,
        string? departureProcedureName = null,
        string? arrivalProcedureName = null,
        AircraftPerformanceProfile? performance = null)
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
        Ofp = ofp;
        DepartureProcedureName = departureProcedureName;
        ArrivalProcedureName = arrivalProcedureName;
        Performance = performance ?? AircraftPerformanceProfile.Default;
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
    public OperationalFlightPlan? Ofp { get; }
    public string? DepartureProcedureName { get; }
    public string? ArrivalProcedureName { get; }

    /// Performance profile this plan was built for; guidance reads
    /// its speed schedule from here, not from a generic default.
    public AircraftPerformanceProfile Performance { get; }

    /// Runway-configuration change while airborne (Cruise
    /// included): the old plan kept DWIND/BASE/FINAL/missed
    /// and TransitionToDownwind restored the OLD arrival
    /// runway, silently undoing ApplyRunwayChange. Rebuild
    /// every arrival-side leg for the new runway; departure
    /// and en-route legs (already flown / still valid) and
    /// the OFP stay. A STAR for the old runway is dropped
    /// honestly (synthetic ARR01 gate) rather than flown
    /// to the wrong threshold.
    /// Test 199: same plan, arrival elevations filled in from
    /// the destination Facility layout. Legs/STAR/OFP untouched
    /// (WithArrivalRunway would rebuild the arrival side and
    /// drop a published STAR just to carry two elevations).
    public FlightPlan WithArrivalElevations(
        double thresholdElevFt, double farEndElevFt) =>
        new(Kind, Origin, Destination, DepartureRunway,
            ArrivalRunway with
            {
                ThresholdElevFt = thresholdElevFt,
                FarEndElevFt = farEndElevFt
            },
            Legs, MissedApproachLegs, CruiseAltitudeFt,
            TotalDistanceMeters, EstimatedEnrouteTime, Warnings,
            Ofp, DepartureProcedureName, ArrivalProcedureName,
            Performance);

    public FlightPlan WithArrivalRunway(
        FlightPlanRunway runway)
    {
        var approach = new ApproachProcedure(
            runway.ThresholdLatitude,
            runway.ThresholdLongitude, runway.HeadingDeg);
        var patternFt = Destination.ElevationFt +
            ApproachProcedure.PatternAltitudeAglFt;
        var baseFt = Destination.ElevationFt +
            ApproachProcedure.BaseAltitudeAglFt;
        var legs = Legs.Where(l => l.Type is
            FlightPlanLegType.Departure or
            FlightPlanLegType.Enroute).ToList();
        if (Kind == FlightPlanKind.AirportToAirport)
        {
            var arr = approach.Offset(-12500, 0);
            legs.Add(new FlightPlanLeg(
                "ARR01", FlightPlanLegType.Arrival,
                arr.Lat, arr.Lon,
                Destination.ElevationFt + 3500,
                Performance.ArrivalSpeedKts));
        }
        legs.Add(new FlightPlanLeg(
            "DWIND", FlightPlanLegType.Approach,
            approach.DownwindEnd.Lat,
            approach.DownwindEnd.Lon, patternFt,
            Performance.ApproachSpeedKts));
        var baseSpeed = Math.Clamp(
            Performance.FinalApproachSpeedKts + 22,
            Performance.FinalApproachSpeedKts + 10,
            Math.Max(Performance.FinalApproachSpeedKts + 10,
                     Performance.ApproachSpeedKts));
        legs.Add(new FlightPlanLeg(
            "BASE", FlightPlanLegType.Approach,
            approach.FinalIntercept.Lat,
            approach.FinalIntercept.Lon, baseFt, baseSpeed));
        legs.Add(new FlightPlanLeg(
            "FINAL", FlightPlanLegType.Approach,
            runway.ThresholdLatitude,
            runway.ThresholdLongitude,
            Destination.ElevationFt,
            Performance.FinalApproachSpeedKts, FlyBy: false));
        var map = approach.Offset(6000, 0);
        var mapX = approach.Offset(6000,
            -ApproachProcedure.DownwindOffsetMeters);
        var missed = new[]
        {
            new FlightPlanLeg("MAP01",
                FlightPlanLegType.MissedApproach,
                map.Lat, map.Lon, patternFt,
                Performance.ApproachSpeedKts),
            new FlightPlanLeg("XWIND",
                FlightPlanLegType.MissedApproach,
                mapX.Lat, mapX.Lon, patternFt,
                Performance.ApproachSpeedKts),
            new FlightPlanLeg("DWIND",
                FlightPlanLegType.MissedApproach,
                approach.DownwindEnd.Lat,
                approach.DownwindEnd.Lon, patternFt,
                Performance.ApproachSpeedKts),
        };
        var warnings = Warnings.Concat(new[]
        {
            $"Arrival runway changed to {runway.Name}: " +
            "STAR/approach rebuilt synthetic, OFP unchanged."
        }).ToArray();
        return new FlightPlan(Kind, Origin, Destination,
            DepartureRunway, runway, legs, missed,
            CruiseAltitudeFt, TotalDistanceMeters,
            EstimatedEnrouteTime, warnings, Ofp,
            DepartureProcedureName, null, Performance);
    }

    /// ICAO-style route string, e.g.
    /// "LEBL/06R SIDNAME FIX1 UL110 FIX2 STARNAME LEMD/32L", with the
    /// airway named once when the route joins it.
    public string Route
    {
        get
        {
            var tokens = new List<string>
            {
                $"{Origin.Ident}/{DepartureRunway.Name}"
            };
            if (DepartureProcedureName != null)
                tokens.Add(DepartureProcedureName);
            string? currentAirway = null;
            foreach (var leg in Legs.Where(
                         l => l.Type != FlightPlanLegType.Approach ||
                              l.Name is "DWIND" or "BASE"))
            {
                if (leg.ViaAirway != null &&
                    leg.ViaAirway != currentAirway)
                {
                    tokens.Add(leg.ViaAirway);
                    currentAirway = leg.ViaAirway;
                }
                else if (leg.ViaAirway == null)
                {
                    currentAirway = null;
                }
                tokens.Add(leg.Name);
            }
            if (ArrivalProcedureName != null)
                tokens.Add(ArrivalProcedureName);
            tokens.Add($"{Destination.Ident}/{ArrivalRunway.Name}");
            return string.Join(" ", tokens);
        }
    }

    public string Summary() =>
        $"{Route}  " +
        (Kind == FlightPlanKind.LocalCircuit
            ? $"Circuito {CruiseAltitudeFt:F0} ft  "
            : $"FL{CruiseAltitudeFt / 100:F0}  ") +
        $"{TotalDistanceMeters / 1000:F0} km  " +
        $"EET {EstimatedEnrouteTime:hh\\:mm}" +
        (Ofp == null ? "" : $"  OFP {Ofp.Summary()}");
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
        var airportDistance = FlightPlanGeo.DistanceMeters(
            origin.Latitude, origin.Longitude,
            destination.Latitude, destination.Longitude);
        var isLocal =
            string.Equals(origin.Ident, destination.Ident,
                          StringComparison.OrdinalIgnoreCase) &&
            airportDistance < 5000;

        var warnings = new List<string>
        {
            "Terrain and obstacle clearance (MORA) not checked."
        };
        // A local circuit has no en-route segment and no STAR by
        // design; warning about them only trained the reader to
        // ignore the warnings that matter.
        if (!isLocal && request.NavRoute is not { Count: > 0 })
            warnings.Add(
                "Synthetic en-route fixes: no airway navdata route supplied.");
        if (request.DepartureProcedure == null)
            warnings.Add("Synthetic departure: no SID from navdata.");
        if (!isLocal && request.ArrivalProcedure == null)
            warnings.Add("Synthetic arrival: no STAR from navdata.");
        WarnRunway(request.DepartureRunway, perf, "departure", warnings);
        WarnRunway(request.ArrivalRunway, perf, "arrival", warnings);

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
            if (request.DepartureProcedure is { Legs.Count: > 0 } localSid)
            {
                // Real SID of this airport/runway, then circuit.
                foreach (var leg in localSid.Legs)
                    legs.Add(new FlightPlanLeg(
                        leg.Name, FlightPlanLegType.Departure,
                        leg.Latitude, leg.Longitude,
                        // Local circuit: never above pattern alt
                        // (SEQM SID put legs at field+3000 while
                        // pattern was field+2000: weird shape).
                        Math.Min(patternAltitudeFt,
                            leg.AltitudeConstraintFt ??
                            patternAltitudeFt),
                        perf.InitialClimbSpeedKts,
                        FlyBy: leg.FlyBy,
                        MinimumAltitudeFt: leg.MinimumAltitudeFt,
                        MaximumAltitudeFt: leg.MaximumAltitudeFt,
                        SpeedLimitKts: leg.SpeedLimitKts,
                        Restriction: leg.EffectiveRestriction));
            }
            else
            {
                var dep = departureFrame.Offset(DepartureFixAlongMeters, 0);
                legs.Add(new FlightPlanLeg(
                    "DEP01", FlightPlanLegType.Departure, dep.Lat, dep.Lon,
                    origin.ElevationFt + 1500, perf.InitialClimbSpeedKts));
            }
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

            if (request.DepartureProcedure is { Legs.Count: > 0 } sid)
            {
                // Real SID legs and constraints from navdata.
                foreach (var leg in sid.Legs)
                    legs.Add(new FlightPlanLeg(
                        leg.Name, FlightPlanLegType.Departure,
                        leg.Latitude, leg.Longitude,
                        // Placeholder only: ApplyDispatchProfile
                        // replaces it with profile altitude and
                        // then applies the published restriction
                        // kind. No restriction != AT +3000 ft.
                        leg.AltitudeConstraintFt ??
                            origin.ElevationFt + 3000,
                        perf.InitialClimbSpeedKts,
                        FlyBy: leg.FlyBy,
                        MinimumAltitudeFt: leg.MinimumAltitudeFt,
                        MaximumAltitudeFt: leg.MaximumAltitudeFt,
                        SpeedLimitKts: leg.SpeedLimitKts,
                        Restriction: leg.EffectiveRestriction));
            }
            else
            {
                var departureFrame = new ApproachProcedure(
                    request.DepartureRunway.ThresholdLatitude,
                    request.DepartureRunway.ThresholdLongitude,
                    request.DepartureRunway.HeadingDeg);

                // Noise-abatement style straight climb, then a SID
                // exit fix on the great circle towards destination.
                var dep = departureFrame.Offset(DepartureFixAlongMeters, 0);
                legs.Add(new FlightPlanLeg(
                    "DEP01", FlightPlanLegType.Departure, dep.Lat, dep.Lon,
                    origin.ElevationFt + 3000, perf.InitialClimbSpeedKts));

                var course = FlightPlanGeo.InitialBearingDeg(
                    origin.Latitude, origin.Longitude,
                    destination.Latitude, destination.Longitude);
                var sidDistance = Math.Min(30000, airportDistance * 0.15);
                var sidPoint = FlightPlanGeo.DestinationPoint(
                    origin.Latitude, origin.Longitude, course, sidDistance);
                legs.Add(new FlightPlanLeg(
                    "SID01", FlightPlanLegType.Departure,
                    sidPoint.Lat, sidPoint.Lon,
                    Math.Min(cruiseAltitudeFt, origin.ElevationFt + 10000),
                    perf.ClimbSpeedKts));
            }

            // Arrival gate on the extended downwind line, so the
            // arrival joins the circuit in the downwind direction
            // instead of pointing at the runway.
            var arr = approach.Offset(
                ArrivalGateAlongMeters,
                -ApproachProcedure.DownwindOffsetMeters);

            if (request.NavRoute is { Count: > 0 } navRoute)
            {
                // Real airway fixes from navdata. Altitude/speed are
                // filled from the dispatch profile below, clamped to
                // each airway segment's published altitude band.
                foreach (var fix in navRoute)
                    legs.Add(new FlightPlanLeg(
                        fix.Name, FlightPlanLegType.Enroute,
                        fix.Latitude, fix.Longitude,
                        cruiseAltitudeFt, perf.CruiseSpeedKts,
                        ViaAirway: fix.ViaAirway,
                        MinimumAltitudeFt: fix.MinimumAltitudeFt,
                        MaximumAltitudeFt: fix.MaximumAltitudeFt,
                        Restriction:
                            fix.MinimumAltitudeFt.HasValue &&
                            fix.MaximumAltitudeFt.HasValue
                                ? AltitudeRestrictionKind.Between :
                            fix.MinimumAltitudeFt.HasValue
                                ? AltitudeRestrictionKind.AtOrAbove :
                            fix.MaximumAltitudeFt.HasValue
                                ? AltitudeRestrictionKind.AtOrBelow :
                            AltitudeRestrictionKind.None));
            }
            else
            {
                var start = legs[legs.Count - 1];
                var enrouteDistance = FlightPlanGeo.DistanceMeters(
                    start.Latitude, start.Longitude, arr.Lat, arr.Lon);
                var fixCount = (int)Math.Floor(
                    enrouteDistance / EnrouteFixSpacingMeters);
                var random = request.Seed == 0
                    ? null : new Random(request.Seed);
                for (var i = 1; i <= fixCount; i++)
                {
                    var fraction = (double)i / (fixCount + 1);
                    var point = FlightPlanGeo.IntermediatePoint(
                        start.Latitude, start.Longitude,
                        arr.Lat, arr.Lon, fraction);
                    if (random != null)
                    {
                        // Deterministic lateral offset per seed, so a
                        // fleet does not all fly the same line.
                        var legCourse = FlightPlanGeo.InitialBearingDeg(
                            start.Latitude, start.Longitude,
                            arr.Lat, arr.Lon);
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
            }

            if (request.ArrivalProcedure is { Legs.Count: > 0 } star)
            {
                foreach (var leg in star.Legs)
                    legs.Add(new FlightPlanLeg(
                        leg.Name, FlightPlanLegType.Arrival,
                        leg.Latitude, leg.Longitude,
                        leg.AltitudeConstraintFt ??
                            destination.ElevationFt + 3500,
                        perf.ArrivalSpeedKts,
                        FlyBy: leg.FlyBy,
                        MinimumAltitudeFt: leg.MinimumAltitudeFt,
                        MaximumAltitudeFt: leg.MaximumAltitudeFt,
                        SpeedLimitKts: leg.SpeedLimitKts,
                        Restriction: leg.EffectiveRestriction));
            }
            else
            {
                legs.Add(new FlightPlanLeg(
                    "ARR01", FlightPlanLegType.Arrival, arr.Lat, arr.Lon,
                    destination.ElevationFt + 3500, perf.ArrivalSpeedKts));
            }
        }

        // Generic approach, identical at every airport: downwind, base,
        // threshold. The state machine flies DWIND/BASE with
        // ApproachEngine and FINAL with the glidepath/flare profile.
        legs.Add(new FlightPlanLeg(
            "DWIND", FlightPlanLegType.Approach,
            approach.DownwindEnd.Lat, approach.DownwindEnd.Lon,
            patternAltitudeFt, perf.ApproachSpeedKts));
        // Base speed follows the type/load like the other circuit
        // speeds (160 kt for the default A320: final + 22).
        var baseSpeedKts = Math.Clamp(
            perf.FinalApproachSpeedKts + 22,
            perf.FinalApproachSpeedKts + 10,
            Math.Max(perf.FinalApproachSpeedKts + 10,
                     perf.ApproachSpeedKts));
        legs.Add(new FlightPlanLeg(
            "BASE", FlightPlanLegType.Approach,
            approach.FinalIntercept.Lat, approach.FinalIntercept.Lon,
            baseAltitudeFt, baseSpeedKts));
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

        // Dispatch profile: altitude and speed constraint at every
        // fix from the climb/cruise/step/descent profile, then the OFP
        // (fuel, weights, navlog) integrated over the same profile.
        var approachDistance = ApproachDistanceMeters(request, legs);
        if (!isLocal)
            legs = ApplyDispatchProfile(
                request, legs, cruiseAltitudeFt, approachDistance);
        var ofp = DispatchPlanner.Build(
            request, legs, cruiseAltitudeFt, approachDistance, isLocal);
        if (ofp.ZeroFuelWeightKg > perf.MaxZeroFuelWeightKg)
            warnings.Add(
                $"Planned ZFW {ofp.ZeroFuelWeightKg:F0} kg exceeds " +
                $"{perf.Name} MZFW {perf.MaxZeroFuelWeightKg:F0} kg.");
        if (ofp.TakeoffWeightKg > perf.MaxTakeoffWeightKg)
            warnings.Add(
                $"Planned TOW {ofp.TakeoffWeightKg:F0} kg exceeds " +
                $"{perf.Name} MTOW {perf.MaxTakeoffWeightKg:F0} kg.");
        if (perf.FuelKg > 0 && perf.FuelKg < ofp.BlockFuelKg)
            warnings.Add(
                $"Loaded fuel {perf.FuelKg:F0} kg is below OFP " +
                $"block fuel {ofp.BlockFuelKg:F0} kg: dispatch " +
                "requires uplift before departure.");
        if (ofp.LandingWeightKg > perf.MaxLandingWeightKg)
            warnings.Add(
                $"Planned LDW {ofp.LandingWeightKg:F0} kg exceeds " +
                $"{perf.Name} MLW {perf.MaxLandingWeightKg:F0} kg.");
        var totalDistance = RouteDistanceMeters(request, legs);
        var eet = ofp.NavLog.Count > 0
            ? ofp.NavLog[ofp.NavLog.Count - 1].CumulativeTime
            : TimeSpan.Zero;

        return new FlightPlan(
            isLocal ? FlightPlanKind.LocalCircuit
                    : FlightPlanKind.AirportToAirport,
            origin, destination,
            request.DepartureRunway, request.ArrivalRunway,
            legs, missed, ofp.InitialCruiseAltitudeFt,
            totalDistance, eet, warnings, ofp,
            request.DepartureProcedure?.Name,
            request.ArrivalProcedure?.Name,
            perf);
    }

    /// Semicircular rule: eastbound odd flight levels (FL330/350/370),
    /// westbound even (FL320/340/360), higher for longer sectors.
    private static double SelectCruiseAltitudeFt(
        FlightPlanRequest request, double airportDistanceMeters,
        AircraftPerformanceProfile perf)
    {
        var km = airportDistanceMeters / 1000;
        double altitude = km switch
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
        // Clamp without breaking the semicircular rule or landing
        // on a non-flight-level altitude (a high-elevation floor
        // used to produce e.g. 12,345 ft as the cruise level):
        // round the floor up and the ceiling down to the nearest
        // level of the correct parity.
        double RoundToParity(double value, bool roundUp)
        {
            var level = (int)Math.Round(value / 100.0);
            if (roundUp && level * 100.0 < value) level++;
            if (!roundUp && level * 100.0 > value) level--;
            level = (int)(Math.Round(level / 10.0) * 10);
            if ((level / 10 % 2 == 1) != eastbound)
                level += roundUp ? 10 : -10;
            return level * 100.0;
        }
        var lowest = RoundToParity(floor, roundUp: true);
        var highest = RoundToParity(
            perf.MaxCruiseAltitudeFt, roundUp: false);
        return lowest > highest
            ? Math.Clamp(altitude, floor, perf.MaxCruiseAltitudeFt)
            : Math.Clamp(altitude, lowest, highest);
    }

    private static double RouteDistanceMeters(
        FlightPlanRequest request, IReadOnlyList<FlightPlanLeg> legs)
    {
        var distance = 0.0;
        var (lat, lon) = (request.DepartureRunway.ThresholdLatitude,
                          request.DepartureRunway.ThresholdLongitude);
        foreach (var leg in legs)
        {
            distance += FlightPlanGeo.DistanceMeters(
                lat, lon, leg.Latitude, leg.Longitude);
            (lat, lon) = (leg.Latitude, leg.Longitude);
        }
        return distance;
    }

    private static double ApproachDistanceMeters(
        FlightPlanRequest request, IReadOnlyList<FlightPlanLeg> legs)
    {
        var distance = 0.0;
        var (lat, lon) = (request.DepartureRunway.ThresholdLatitude,
                          request.DepartureRunway.ThresholdLongitude);
        foreach (var leg in legs)
        {
            var segment = FlightPlanGeo.DistanceMeters(
                lat, lon, leg.Latitude, leg.Longitude);
            if (leg.Type == FlightPlanLegType.Approach)
                distance += segment;
            (lat, lon) = (leg.Latitude, leg.Longitude);
        }
        return distance;
    }

    /// Apply a published vertical restriction to a profile
    /// altitude. AT is exact, AT OR ABOVE is a floor, AT OR
    /// BELOW a ceiling, BETWEEN a window, None leaves profile.
    internal static double ApplyRestriction(
        double profileAltitudeFt, FlightPlanLeg leg)
    {
        var lo = leg.MinimumAltitudeFt;
        var hi = leg.MaximumAltitudeFt;
        return leg.Restriction switch
        {
            AltitudeRestrictionKind.At => leg.TargetAltitudeFt,
            AltitudeRestrictionKind.AtOrAbove =>
                lo.HasValue ? Math.Max(profileAltitudeFt, lo.Value)
                            : profileAltitudeFt,
            AltitudeRestrictionKind.AtOrBelow =>
                hi.HasValue ? Math.Min(profileAltitudeFt, hi.Value)
                            : profileAltitudeFt,
            AltitudeRestrictionKind.Between =>
                Math.Clamp(profileAltitudeFt,
                    lo ?? double.MinValue, hi ?? double.MaxValue),
            _ => profileAltitudeFt
        };
    }

    /// Fill altitude/speed constraints from the dispatch profile.
    /// Published procedure constraints and the generic approach keep
    /// theirs; en-route fixes get the profile altitude at their
    /// distance (climbing, cruising with step climbs, or descending),
    /// clamped to the airway altitude band, and the scheduled TAS for
    /// that altitude. This is what makes the aircraft respect real
    /// altitudes instead of jumping straight to cruise level.
    private static List<FlightPlanLeg> ApplyDispatchProfile(
        FlightPlanRequest request, List<FlightPlanLeg> legs,
        double finalCruiseAltitudeFt, double approachDistanceMeters)
    {
        var perf = request.Performance ?? AircraftPerformanceProfile.Default;
        var total = RouteDistanceMeters(request, legs);
        var (initialCruise, steps) = DispatchPlanner.PlanStepClimbs(
            finalCruiseAltitudeFt, total / 1000);
        var patternAltitudeFt = request.Destination.ElevationFt +
            ApproachProcedure.PatternAltitudeAglFt;

        var tocMeters = Math.Min(total,
            (initialCruise - request.Origin.ElevationFt) /
            Math.Max(0.05, perf.ClimbGradientFtPerMeter));
        var todMeters = Math.Max(tocMeters, total -
            approachDistanceMeters -
            (finalCruiseAltitudeFt - patternAltitudeFt) /
            (Math.Tan(DispatchPlanner.DescentAngleDeg *
                      Math.PI / 180) * 3.28084));
        var result = new List<FlightPlanLeg>();
        var cumulative = 0.0;
        var (lat, lon) = (request.DepartureRunway.ThresholdLatitude,
                          request.DepartureRunway.ThresholdLongitude);
        foreach (var leg in legs)
        {
            cumulative += FlightPlanGeo.DistanceMeters(
                lat, lon, leg.Latitude, leg.Longitude);
            (lat, lon) = (leg.Latitude, leg.Longitude);

            if (leg.Type == FlightPlanLegType.Approach)
            {
                result.Add(leg);
                continue;
            }

            var profileAltitude = DispatchPlanner.ProfileAltitudeFt(
                cumulative, total, approachDistanceMeters,
                request.Origin.ElevationFt, patternAltitudeFt,
                initialCruise, steps,
                perf.ClimbGradientFtPerMeter);
            // Test 193: restriction KIND decides, not leg type
            // or name. A SID/STAR fix with no published
            // restriction rides the profile (the old code froze
            // every real procedure fix at field+3000/+3500).
            var altitude = ApplyRestriction(profileAltitude, leg);
            // Safety floor must not violate a published ceiling.
            var floor = Math.Min(request.Origin.ElevationFt,
                request.Destination.ElevationFt) + 1500;
            if (leg.MaximumAltitudeFt is { } ceiling)
                floor = Math.Min(floor, ceiling);
            altitude = Math.Max(altitude, floor);

            // Stage from TOC/TOD position, not half distance.
            var stage = leg.Type == FlightPlanLegType.Departure ||
                        cumulative < tocMeters ? "CLB"
                : leg.Type == FlightPlanLegType.Arrival ||
                  cumulative > todMeters ? "DSC" : "CRZ";
            var speed = DispatchPlanner.ScheduledTasKts(
                perf, stage, altitude,
                request.CostIndex ?? perf.CostIndex,
                request.IsaDeviationC);
            if (leg.Name == "DEP01")
                speed = perf.InitialClimbSpeedKts;
            if (leg.Type == FlightPlanLegType.Arrival)
                speed = Math.Min(speed, perf.ArrivalSpeedKts + 30);
            // Published speed limit is KIAS; target speed is TAS.
            if (leg.SpeedLimitKts is { } limit && limit > 80)
                speed = Math.Min(speed,
                    DispatchPlanner.TasFromIas(limit, altitude,
                        request.IsaDeviationC));

            result.Add(leg with
            {
                TargetAltitudeFt = altitude,
                TargetSpeedKts = speed
            });
        }
        return result;
    }

    private static void WarnRunway(
        FlightPlanRunway runway, AircraftPerformanceProfile perf,
        string role, List<string> warnings)
    {
        var required = (role == "departure"
            ? perf.RequiredTakeoffDistanceMeters
            : perf.RequiredLandingDistanceMeters) * 1.15;
        if (runway.LengthMeters > 0 &&
            runway.LengthMeters < required)
            warnings.Add(
                $"{role} runway {runway.Name} is {runway.LengthMeters:F0} m, " +
                $"below the {perf.Name} {role} requirement " +
                $"{required:F0} m at this load.");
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

    /// Resume at the same leg after a plan rebuild (runway
    /// change in Cruise must not restart at departure).
    /// Index is clamped; leg start = current position so
    /// cross-track refers to the new line from here.
    public void RestoreActiveLeg(
        int index, double lat, double lon)
    {
        ActiveLegIndex = Math.Clamp(
            index, 0, Plan.Legs.Count - 1);
        _legStart = (lat, lon);
    }
    public FlightPlanLeg ActiveLeg => Plan.Legs[ActiveLegIndex];
    public bool IsComplete => ActiveLegIndex >= Plan.Legs.Count - 1 &&
                              ActiveLeg.Name == "FINAL";

    /// Jump to a leg by name (go-around rejoin, approach handover).
    /// The leg start becomes the previous fix, so cross-track guidance
    /// still refers to the planned line.
    public bool SetActiveLegByName(string name)
    {
        // Missed-approach rejoin asks for DEP01 (the synthetic
        // straight-ahead point). With a real SID there is no DEP01
        // leg, and falling through to DWIND cut diagonally across
        // the circuit; rejoin at XWIND instead, which is the same
        // point the missed-approach segment rejoins at.
        if (string.Equals(name, "DEP01",
                          StringComparison.OrdinalIgnoreCase) &&
            !Plan.Legs.Any(l => string.Equals(
                l.Name, "DEP01", StringComparison.OrdinalIgnoreCase)))
            name = "XWIND";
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
            // Fly-over fixes (published FlyBy = false) must be
            // overflown: no turn anticipation and only a small
            // capture radius, or the turn starts before the fix
            // the procedure says to cross.
            var anticipation = leg.FlyBy
                ? TurnAnticipationMeters(speedKts) : 0;
            var capture = leg.FlyBy
                ? Math.Clamp(TurnRadiusMeters(speedKts) * 0.6, 400, 2500)
                : 300;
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
        var targetSpeed = TargetSpeedKts(active, altitudeFt);
        var targetVs = TargetVerticalSpeedFpm(
            active, altitudeFt, targetAltitude, speedKts);

        return new FlightPlanGuidanceSnapshot(
            active, ActiveLegIndex, desiredHeading,
            targetAltitude, targetSpeed, targetVs,
            distanceToActiveFix, crossTrack, remaining, sequenced);
    }

    /// Speed the dispatch schedule wants at the current altitude:
    /// 250 IAS below FL100, climb/descent IAS, then cruise Mach. The
    /// fix constraint and any published speed limit still cap it, and
    /// the circuit/approach keep their constraint speeds.
    private double TargetSpeedKts(FlightPlanLeg active, double altitudeFt)
    {
        var target = active.TargetSpeedKts;
        if (Plan.Kind == FlightPlanKind.AirportToAirport &&
            active.Type is FlightPlanLegType.Departure or
                           FlightPlanLegType.Enroute or
                           FlightPlanLegType.Arrival)
        {
            var stage = active.Type == FlightPlanLegType.Arrival
                ? "DSC" : "CLB";
            var scheduled = DispatchPlanner.ScheduledTasKts(
                Plan.Performance, stage, altitudeFt,
                Plan.Ofp?.CostIndex ?? Plan.Performance.CostIndex,
                Plan.Ofp?.IsaDeviationC ?? 0);
            target = active.Type == FlightPlanLegType.Arrival
                ? Math.Min(scheduled, target + 30)
                : Math.Max(target, Math.Min(scheduled, 470));
            if (active.Name == "DEP01")
                target = Math.Min(target, 185);
        }
        // Published limit is KIAS, target is TAS.
        if (active.SpeedLimitKts is { } limit && limit > 80)
            target = Math.Min(target,
                DispatchPlanner.TasFromIas(limit, altitudeFt,
                    Plan.Ofp?.IsaDeviationC ?? 0));
        if (altitudeFt < 10000)
            target = Math.Min(target,
                DispatchPlanner.TasFromIas(250, altitudeFt,
                    Plan.Ofp?.IsaDeviationC ?? 0));
        return target;
    }

    /// Altitude the profile wants now: the active fix constraint,
    /// capped by the dispatch profile at the distance flown. The cap
    /// is what keeps the climb on profile, holds the cruise/step
    /// level, and starts the descent at top of descent instead of
    /// arriving over the arrival gate at cruise level.
    private double TargetAltitudeFt(FlightPlanLeg active, double remainingMeters)
    {
        var target = active.TargetAltitudeFt;
        if (Plan.Kind == FlightPlanKind.AirportToAirport &&
            active.Type is FlightPlanLegType.Departure or
                           FlightPlanLegType.Enroute or
                           FlightPlanLegType.Arrival)
        {
            var total = _legLengthsMeters.Sum();
            var flown = Math.Max(0, total - remainingMeters);
            var ofp = Plan.Ofp;
            var profileCap = DispatchPlanner.ProfileAltitudeFt(
                flown, total, _approachDistanceMeters,
                Plan.Origin.ElevationFt,
                Plan.Destination.ElevationFt +
                    ApproachProcedure.PatternAltitudeAglFt,
                ofp?.InitialCruiseAltitudeFt ?? Plan.CruiseAltitudeFt,
                ofp?.StepClimbs ?? Array.Empty<StepClimb>(),
                Plan.Performance.ClimbGradientFtPerMeter);
            // Ride profile, then published restriction kind:
            // AT exact, floor/ceiling/window clamp, none = profile.
            target = FlightPlanEngine.ApplyRestriction(
                Math.Min(target, profileCap + 1200), active);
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
            targetAltitudeFt < Plan.CruiseAltitudeFt - 100;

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
