namespace TrafficBrain.SimInterface;

/// One navlog row, in the shape a dispatch OFP prints per fix: stage,
/// airway, course, distance, planned altitude, IAS/Mach/TAS/GS, wind
/// component, cumulative time and fuel remaining. AircraftManager logs
/// these when a plan is set, and guidance flies the same profile, so
/// what the OFP says is what the aircraft does.
public sealed record NavLogEntry(
    string Fix,
    string ViaAirway,
    string Stage,
    double CourseDeg,
    double LegDistanceNm,
    double CumulativeDistanceNm,
    double AltitudeFt,
    double? IndicatedAirspeedKts,
    double? Mach,
    double TrueAirspeedKts,
    double GroundSpeedKts,
    double WindComponentKts,
    TimeSpan CumulativeTime,
    double FuelRemainingKg);

public sealed record StepClimb(double AtDistanceNm, double ToAltitudeFt);

/// Dispatch (OFP) data computed for a flight plan: cost index, cruise
/// levels with step climbs, TOC/TOD, fuel breakdown, weights, times
/// and the navlog. TrafficBrain's own local dispatcher: no external
/// service, account or API involved, everything computed on the
/// user's machine from the navdata the sim itself carries.
public sealed record OperationalFlightPlan(
    int CostIndex,
    double InitialCruiseAltitudeFt,
    double FinalCruiseAltitudeFt,
    IReadOnlyList<StepClimb> StepClimbs,
    double TopOfClimbDistanceNm,
    double TopOfDescentDistanceNm,
    double TaxiFuelKg,
    double TripFuelKg,
    double ContingencyFuelKg,
    double AlternateFuelKg,
    double FinalReserveFuelKg,
    double ExtraFuelKg,
    double BlockFuelKg,
    double ZeroFuelWeightKg,
    double TakeoffWeightKg,
    double LandingWeightKg,
    int Passengers,
    double PayloadKg,
    string? AlternateIdent,
    double AverageWindComponentKts,
    double IsaDeviationC,
    TimeSpan BlockTime,
    IReadOnlyList<NavLogEntry> NavLog)
{
    public string Summary() =>
        $"CI{CostIndex} FL{InitialCruiseAltitudeFt / 100:F0}" +
        (FinalCruiseAltitudeFt > InitialCruiseAltitudeFt
            ? $"->{FinalCruiseAltitudeFt / 100:F0}"
            : "") +
        $" TOC {TopOfClimbDistanceNm:F0}NM TOD {TopOfDescentDistanceNm:F0}NM " +
        $"BLOCK {BlockFuelKg:F0}kg TRIP {TripFuelKg:F0}kg " +
        $"TOW {TakeoffWeightKg:F0}kg LDW {LandingWeightKg:F0}kg " +
        $"PAX {Passengers}";
}

/// Performance and vertical-profile maths shared by plan generation,
/// guidance and the OFP, so all three agree on altitude and speed at
/// every point of the route.
public static class DispatchPlanner
{
    // Average climb gradient to cruise and idle-descent gradient.
    // An A320 reaching FL350 about 160 km out and starting down about
    // 240 km out (2.5 deg) matches both.
    public const double ClimbGradientFtPerMeter = 0.22;
    public const double DescentAngleDeg = 2.5;

    /// TAS for an IAS at altitude, ISA density ratio.
    public static double TasFromIas(double iasKts, double altitudeFt)
    {
        var sigma = Math.Pow(
            Math.Max(0.05, 1 - 6.875e-6 * Math.Max(0, altitudeFt)), 4.2561);
        return iasKts / Math.Sqrt(sigma);
    }

    /// TAS for a Mach number at altitude, ISA temperature.
    public static double TasFromMach(double mach, double altitudeFt)
    {
        var theta = altitudeFt >= 36089
            ? 0.7519
            : (288.15 - 0.0019812 * Math.Max(0, altitudeFt)) / 288.15;
        return mach * 661.7 * Math.Sqrt(theta);
    }

    /// Planned TAS on the standard A320 speed schedule: 250 IAS below
    /// FL100, climb IAS (300) to the Mach crossover, cruise Mach above;
    /// descent Mach, then descent IAS (280), then 250 below FL100.
    /// Stage is "CLB", "CRZ" or "DSC".
    public static double ScheduledTasKts(
        AircraftPerformanceProfile perf, string stage, double altitudeFt)
    {
        if (altitudeFt < 10000)
            return TasFromIas(250, altitudeFt);
        var machTas = TasFromMach(perf.CruiseMach, altitudeFt);
        var ias = stage == "DSC" ? perf.DescentIasKts : perf.ClimbIasKts;
        return Math.Min(TasFromIas(ias, altitudeFt), machTas);
    }

    /// IAS/Mach pair to print in the navlog at an altitude: Mach above
    /// the crossover, IAS below it.
    public static (double? Ias, double? Mach) ScheduledIasMach(
        AircraftPerformanceProfile perf, string stage, double altitudeFt)
    {
        if (altitudeFt < 10000) return (250, null);
        var ias = stage == "DSC" ? perf.DescentIasKts : perf.ClimbIasKts;
        return TasFromIas(ias, altitudeFt) <=
               TasFromMach(perf.CruiseMach, altitudeFt)
            ? (ias, null)
            : (null, perf.CruiseMach);
    }

    /// Cruise level at a distance along the route, applying step
    /// climbs (each step is one semicircular level, 2,000 ft).
    public static double CruiseAltitudeAt(
        double initialCruiseFt, IReadOnlyList<StepClimb> steps,
        double distanceMeters)
    {
        var altitude = initialCruiseFt;
        foreach (var step in steps)
            if (distanceMeters >= step.AtDistanceNm * 1852)
                altitude = step.ToAltitudeFt;
        return altitude;
    }

    /// Planned altitude at a distance along the route: climb profile,
    /// cruise/step level, or descent profile into pattern altitude at
    /// the downwind entry, whichever is lowest.
    public static double ProfileAltitudeFt(
        double distanceMeters, double totalDistanceMeters,
        double approachDistanceMeters,
        double originElevationFt, double patternAltitudeFt,
        double initialCruiseFt, IReadOnlyList<StepClimb> steps,
        double climbGradientFtPerMeter = ClimbGradientFtPerMeter)
    {
        var climb = originElevationFt +
                    distanceMeters * climbGradientFtPerMeter;
        var cruise = CruiseAltitudeAt(
            initialCruiseFt, steps, distanceMeters);
        var descent = patternAltitudeFt +
            Math.Max(0, totalDistanceMeters - approachDistanceMeters -
                        distanceMeters) *
            Math.Tan(DescentAngleDeg * Math.PI / 180) * 3.28084;
        return Math.Min(climb, Math.Min(cruise, descent));
    }

    /// Step climbs for longer sectors: as fuel burns off the optimum
    /// level rises, so dispatch plans one or two 2,000 ft steps.
    public static (double InitialCruiseFt, List<StepClimb> Steps)
        PlanStepClimbs(double finalCruiseFt, double sectorKm)
    {
        var steps = new List<StepClimb>();
        // No step climbs on short sectors, and none when the
        // requested cruise level is too low to step up to it
        // (initial used to drop below FL100 on a low request).
        if (sectorKm < 900 || finalCruiseFt < 16000)
            return (finalCruiseFt, steps);
        var stepCount = sectorKm < 1800 ? 1 : 2;
        var initial = finalCruiseFt - 2000 * stepCount;
        for (var i = 1; i <= stepCount; i++)
            // Steps at 30%/55% of the sector: as fuel burns off
            // the optimum level rises early, and a step at 85%
            // (the old second step) lands after top of descent.
            steps.Add(new StepClimb(
                sectorKm * 1000 / 1852 * (0.30 + 0.25 * (i - 1)),
                initial + 2000 * i));
        return (initial, steps);
    }

    // A320-class burn rates, scaled by aircraft size in Build
    // (MTOW ratio, the same factor FlightLoad.Random uses), so a
    // heavy does not dispatch with narrowbody fuel.
    private static double BurnKgPerHour(
        string stage, double altitudeFt, double sizeFactor) =>
        sizeFactor * (stage switch
        {
            "CLB" => 3200,
            "DSC" => altitudeFt > 10000 ? 1100 : 1600,
            _ => 2500
        });

    /// Build the OFP for a finished leg list. Distances and times are
    /// integrated segment by segment at the scheduled speed for the
    /// profile altitude, with the average wind component applied to
    /// ground speed (positive = headwind).
    public static OperationalFlightPlan Build(
        FlightPlanRequest request,
        IReadOnlyList<FlightPlanLeg> legs,
        double finalCruiseAltitudeFt,
        double approachDistanceMeters,
        bool isLocal)
    {
        var perf = request.Performance ?? AircraftPerformanceProfile.Default;
        var origin = request.Origin;
        var destination = request.Destination;
        var patternAltitudeFt = destination.ElevationFt +
            ApproachProcedure.PatternAltitudeAglFt;
        var wind = request.AverageWindComponentKts;
        // 1.0 for the default A320 (MTOW 79 t): every figure
        // below is unchanged for the current fleet and scales
        // with the type from there.
        var sizeFactor = Math.Clamp(
            perf.MaxTakeoffWeightKg / 79000.0, 0.25, 8.0);

        // Route geometry first: cumulative distance to every fix.
        var cumulative = new List<double>();
        var total = 0.0;
        var (lat, lon) = (request.DepartureRunway.ThresholdLatitude,
                          request.DepartureRunway.ThresholdLongitude);
        foreach (var leg in legs)
        {
            total += FlightPlanGeo.DistanceMeters(
                lat, lon, leg.Latitude, leg.Longitude);
            cumulative.Add(total);
            (lat, lon) = (leg.Latitude, leg.Longitude);
        }

        var (initialCruise, steps) = isLocal
            ? (finalCruiseAltitudeFt, new List<StepClimb>())
            : PlanStepClimbs(finalCruiseAltitudeFt, total / 1000);

        double ProfileAt(double distance) => isLocal
            ? Math.Min(finalCruiseAltitudeFt,
                       origin.ElevationFt +
                       distance * ClimbGradientFtPerMeter)
            : ProfileAltitudeFt(
                distance, total, approachDistanceMeters,
                origin.ElevationFt, patternAltitudeFt,
                initialCruise, steps,
                perf.ClimbGradientFtPerMeter);

        var tocMeters = isLocal
            ? Math.Min(total, (finalCruiseAltitudeFt - origin.ElevationFt) /
                              perf.ClimbGradientFtPerMeter)
            : Math.Min(total, (initialCruise - origin.ElevationFt) /
                              perf.ClimbGradientFtPerMeter);
        var todMeters = isLocal
            ? total
            : Math.Max(tocMeters, total - approachDistanceMeters -
                (finalCruiseAltitudeFt - patternAltitudeFt) /
                (Math.Tan(DescentAngleDeg * Math.PI / 180) * 3.28084));

        string StageAt(double distance) =>
            distance < tocMeters ? "CLB" :
            distance > todMeters ? "DSC" : "CRZ";

        // Integrate time and burn over the segments, then the navlog
        // rows (legs plus TOC/TOD) can report cumulative values.
        var segmentSeconds = new List<double>();
        var segmentBurnKg = new List<double>();
        var previousDistance = 0.0;
        foreach (var distance in cumulative)
        {
            var mid = (previousDistance + distance) / 2;
            var stage = StageAt(mid);
            var altitude = ProfileAt(mid);
            var tas = Math.Max(120, ScheduledTasKts(perf, stage, altitude));
            // The circuit and approach fly their constraint speeds,
            // not the en-route schedule.
            if (isLocal || altitude < patternAltitudeFt + 1500)
                tas = Math.Min(tas, 220);
            var groundSpeed = Math.Max(80, tas - wind);
            var seconds = (distance - previousDistance) /
                          (groundSpeed * 0.514444);
            segmentSeconds.Add(seconds);
            segmentBurnKg.Add(
                BurnKgPerHour(stage, altitude, sizeFactor) *
                seconds / 3600);
            previousDistance = distance;
        }

        var tripFuel = segmentBurnKg.Sum() +
                       (isLocal ? 150 : 400) * sizeFactor;
        var taxiFuel = 200.0 * sizeFactor;
        var contingency = Math.Max(150 * sizeFactor, tripFuel * 0.05);
        var alternateFuel = sizeFactor * (request.Alternate == null
            ? 1200
            : 600 + FlightPlanGeo.DistanceMeters(
                        destination.Latitude, destination.Longitude,
                        request.Alternate.Latitude,
                        request.Alternate.Longitude) / 1000 * 3.5);
        var finalReserve = 1250.0 * sizeFactor; // 30 min holding
        var extra = 300.0 * sizeFactor;
        var blockFuel = taxiFuel + tripFuel + contingency +
                        alternateFuel + finalReserve + extra;

        var payload = request.PayloadKg ?? perf.PayloadKg;
        var passengers = Math.Clamp(
            (int)Math.Round(payload / 95.0), 0, perf.Seats);
        var zfw = perf.OperatingEmptyWeightKg + payload;
        var tow = zfw + blockFuel - taxiFuel;
        var ldw = tow - tripFuel;

        var navLog = new List<NavLogEntry>();
        var elapsed = TimeSpan.Zero;
        var burned = 0.0;
        var (prevLat, prevLon) = (request.DepartureRunway.ThresholdLatitude,
                                  request.DepartureRunway.ThresholdLongitude);
        var prevCumulative = 0.0;
        for (var i = 0; i < legs.Count; i++)
        {
            var leg = legs[i];
            elapsed += TimeSpan.FromSeconds(segmentSeconds[i]);
            burned += segmentBurnKg[i];
            var stage = leg.Type switch
            {
                FlightPlanLegType.Departure => "CLB",
                FlightPlanLegType.Arrival => "DSC",
                FlightPlanLegType.Approach => "DSC",
                _ => StageAt(cumulative[i])
            };
            var (ias, mach) = ScheduledIasMach(
                perf, stage, leg.TargetAltitudeFt);
            var tas = leg.TargetSpeedKts;
            navLog.Add(new NavLogEntry(
                leg.Name,
                leg.ViaAirway ?? "DCT",
                stage,
                FlightPlanGeo.InitialBearingDeg(
                    prevLat, prevLon, leg.Latitude, leg.Longitude),
                (cumulative[i] - prevCumulative) / 1852,
                cumulative[i] / 1852,
                leg.TargetAltitudeFt,
                ias, mach, tas,
                Math.Max(60, tas - wind),
                wind,
                elapsed,
                blockFuel - taxiFuel - burned));
            (prevLat, prevLon) = (leg.Latitude, leg.Longitude);
            prevCumulative = cumulative[i];
        }

        // TOC/TOD rows in distance order, like a real navlog.
        if (!isLocal)
        {
            InsertProfileRow(navLog, "TOC", "CLB", tocMeters,
                initialCruise, perf, wind, blockFuel - taxiFuel,
                segmentSeconds, segmentBurnKg, cumulative);
            // Altitude actually cruised at TOD (a late step climb
            // may not have happened yet), not always the final level.
            InsertProfileRow(navLog, "TOD", "DSC", todMeters,
                CruiseAltitudeAt(initialCruise, steps, todMeters),
                perf, wind, blockFuel - taxiFuel,
                segmentSeconds, segmentBurnKg, cumulative);
        }

        var blockTime = elapsed + TimeSpan.FromMinutes(isLocal ? 15 : 25);
        return new OperationalFlightPlan(
            request.CostIndex ?? perf.CostIndex,
            initialCruise, finalCruiseAltitudeFt, steps,
            tocMeters / 1852, todMeters / 1852,
            taxiFuel, tripFuel, contingency, alternateFuel,
            finalReserve, extra, blockFuel,
            zfw, tow, ldw, passengers, payload,
            request.Alternate?.Ident, wind, request.IsaDeviationC,
            blockTime, navLog);
    }

    private static void InsertProfileRow(
        List<NavLogEntry> navLog, string fix, string stage,
        double distanceMeters, double altitudeFt,
        AircraftPerformanceProfile perf, double wind,
        double fuelAtTakeoffKg,
        List<double> segmentSeconds, List<double> segmentBurnKg,
        List<double> cumulativeMeters)
    {
        // Interpolate time/burn at the profile point from the segments.
        var seconds = 0.0;
        var burned = 0.0;
        var previous = 0.0;
        for (var i = 0; i < cumulativeMeters.Count; i++)
        {
            if (distanceMeters >= cumulativeMeters[i])
            {
                seconds += segmentSeconds[i];
                burned += segmentBurnKg[i];
                previous = cumulativeMeters[i];
                continue;
            }
            var fraction = cumulativeMeters[i] > previous
                ? (distanceMeters - previous) /
                  (cumulativeMeters[i] - previous)
                : 0;
            seconds += segmentSeconds[i] * fraction;
            burned += segmentBurnKg[i] * fraction;
            break;
        }
        var (ias, mach) = ScheduledIasMach(perf, stage, altitudeFt);
        var tas = ScheduledTasKts(perf, stage, altitudeFt);
        var row = new NavLogEntry(
            fix, "DCT", stage, 0, 0, distanceMeters / 1852,
            altitudeFt, ias, mach, tas, Math.Max(60, tas - wind), wind,
            TimeSpan.FromSeconds(seconds), fuelAtTakeoffKg - burned);
        var index = navLog.FindIndex(
            e => e.CumulativeDistanceNm * 1852 > distanceMeters);
        navLog.Insert(index < 0 ? navLog.Count : index, row);
    }
}
