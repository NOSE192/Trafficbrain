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

    /// TAS for an IAS at altitude and ISA deviation: hotter
    /// air is less dense, so same IAS = higher TAS.
    public static double TasFromIas(double iasKts, double altitudeFt,
        double isaDeviationC = 0)
    {
        var sigma = Math.Pow(
            Math.Max(0.05, 1 - 6.875e-6 * Math.Max(0, altitudeFt)), 4.2561);
        var isaTempK = Math.Max(180,
            288.15 - 0.0019812 * Math.Max(0, altitudeFt));
        var densityFactor = isaTempK /
            Math.Max(150, isaTempK + isaDeviationC);
        return iasKts / Math.Sqrt(Math.Max(0.02, sigma * densityFactor));
    }

    /// TAS for a Mach number at altitude and ISA deviation:
    /// speed of sound follows actual temperature.
    public static double TasFromMach(double mach, double altitudeFt,
        double isaDeviationC = 0)
    {
        var theta = altitudeFt >= 36089
            ? 0.7519
            : (288.15 - 0.0019812 * Math.Max(0, altitudeFt)) / 288.15;
        var actualTheta = Math.Max(0.4,
            theta + isaDeviationC / 288.15);
        return mach * 661.7 * Math.Sqrt(actualTheta);
    }

    /// Cost index trades time for fuel: CI 0 flies ~0.01 Mach
    /// and 10 kt IAS slower than the CI20 schedule, CI 100
    /// ~0.04 Mach / 25 kt faster (capped by type Mach +0.04).
    public static double EffectiveMach(
        AircraftPerformanceProfile perf, int costIndex)
    {
        // Test 199: ordered limits. The old floor
        // Max(0.55, Mach-0.03) sat ABOVE the ceiling Mach+0.04
        // for every type slower than M0.51 (AT76 0.41, DH8D
        // 0.45, C172 0.43) and Math.Clamp threw
        // ArgumentException building their plan. The 0.55
        // floor only applies to jets that cruise above it.
        var lo = perf.CruiseMach >= 0.58
            ? Math.Max(0.55, perf.CruiseMach - 0.03)
            : Math.Max(0.15, perf.CruiseMach - 0.03);
        var hi = perf.CruiseMach + 0.04;
        return Math.Clamp(
            perf.CruiseMach + (costIndex - 20) * 0.0005,
            lo, Math.Max(lo, hi));
    }

    /// IAS schedule for a stage: type climb/descent IAS plus
    /// the CI adjustment, capped proportionally so a slow
    /// type cannot be scheduled 25 kt past its own schedule
    /// (jets: cap never binds, 300/280 as before).
    private static double ScheduledIas(
        AircraftPerformanceProfile perf, string stage, int ci)
    {
        var baseIas = stage == "DSC" ? perf.DescentIasKts
                                     : perf.ClimbIasKts;
        return Math.Min(
            baseIas + Math.Clamp((ci - 20) * 0.3, -12, 25),
            baseIas * 1.15 + 10);
    }

    /// Below FL100: 250 kt limit, but never past what the
    /// type flies (ATR ~200, C172 ~92; jets 250 as before).
    private static double LowAltitudeIas(
        AircraftPerformanceProfile perf, string stage, int ci) =>
        Math.Min(250, ScheduledIas(perf, stage, ci) + 30);

    /// Planned TAS on the standard A320 speed schedule: 250 IAS below
    /// FL100, climb IAS (300) to the Mach crossover, cruise Mach above;
    /// descent Mach, then descent IAS (280), then 250 below FL100.
    /// Stage is "CLB", "CRZ" or "DSC".
    public static double ScheduledTasKts(
        AircraftPerformanceProfile perf, string stage, double altitudeFt,
        int? costIndex = null, double isaDeviationC = 0)
    {
        var ci = costIndex ?? perf.CostIndex;
        if (altitudeFt < 10000)
            return TasFromIas(LowAltitudeIas(perf, stage, ci),
                altitudeFt, isaDeviationC);
        var machTas = TasFromMach(
            EffectiveMach(perf, ci), altitudeFt, isaDeviationC);
        var ias = ScheduledIas(perf, stage, ci);
        return Math.Min(
            TasFromIas(ias, altitudeFt, isaDeviationC), machTas);
    }

    /// IAS/Mach pair to print in the navlog at an altitude: Mach above
    /// the crossover, IAS below it.
    public static (double? Ias, double? Mach) ScheduledIasMach(
        AircraftPerformanceProfile perf, string stage, double altitudeFt,
        int? costIndex = null, double isaDeviationC = 0)
    {
        var ci = costIndex ?? perf.CostIndex;
        if (altitudeFt < 10000)
            return (LowAltitudeIas(perf, stage, ci), null);
        var ias = ScheduledIas(perf, stage, ci);
        var mach = EffectiveMach(perf, ci);
        return TasFromIas(ias, altitudeFt, isaDeviationC) <=
               TasFromMach(mach, altitudeFt, isaDeviationC)
            ? (ias, null)
            : (null, mach);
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
        string stage, double altitudeFt, double sizeFactor,
        int costIndex = 20, double isaDeviationC = 0) =>
        // Higher CI burns more per hour to save time; hot day
        // burns more for same thrust. Both bounded.
        sizeFactor *
        Math.Clamp(1 + (costIndex - 20) * 0.0015, 0.94, 1.15) *
        Math.Clamp(1 + isaDeviationC * 0.008, 0.85, 1.25) *
        (stage switch
        {
            "CLB" => 3200,
            "DSC" => altitudeFt > 10000 ? 1100 : 1600,
            _ => 2500
        });

    /// Build the OFP for a finished leg list. Distances and times are
    /// integrated segment by segment at the scheduled speed for the
    /// profile altitude, with the average wind component applied to
    /// ground speed. Convention everywhere (Test 193):
    /// AverageWindComponentKts positive = TAILWIND, so
    /// GS = TAS + component. Panel already computed tailwind
    /// positive; dispatch used to subtract it (inverted OFP).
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
        var segmentTas = new List<double>();
        var segmentGs = new List<double>();
        var segmentStage = new List<string>();
        var previousDistance = 0.0;
        foreach (var distance in cumulative)
        {
            var mid = (previousDistance + distance) / 2;
            var stage = StageAt(mid);
            var altitude = ProfileAt(mid);
            var tas = Math.Max(120, ScheduledTasKts(
                perf, stage, altitude,
                request.CostIndex ?? perf.CostIndex,
                request.IsaDeviationC));
            // The circuit and approach fly their constraint speeds,
            // not the en-route schedule.
            if (isLocal || altitude < patternAltitudeFt + 1500)
                tas = Math.Min(tas, 220);
            var groundSpeed = Math.Max(80, tas + wind);
            var seconds = (distance - previousDistance) /
                          (groundSpeed * 0.514444);
            segmentSeconds.Add(seconds);
            segmentBurnKg.Add(
                BurnKgPerHour(stage, altitude, sizeFactor,
                    request.CostIndex ?? perf.CostIndex,
                    request.IsaDeviationC) *
                seconds / 3600);
            segmentTas.Add(tas);
            segmentGs.Add(groundSpeed);
            segmentStage.Add(stage);
            previousDistance = distance;
        }

        // Fixed climb/approach allowance belongs to the burn
        // itself, or the last NAVLOG row overstates landing fuel
        // by exactly that fixed amount.
        if (segmentBurnKg.Count > 0)
            segmentBurnKg[^1] += (isLocal ? 150 : 400) * sizeFactor;
        var tripFuel = segmentBurnKg.Sum();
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
        // Passengers are load data, not payload/95: payload also
        // carries bags/cargo/catering (A320 typical read 180 pax
        // for a 158-pax load). Request > profile > estimate only
        // when neither knows (84 kg pax + 16 kg bags each).
        var passengers = Math.Clamp(
            request.Passengers ?? perf.Passengers, 0, perf.Seats);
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
            // Same stage/TAS/GS the time integration used for
            // this segment: NAVLOG must not print a different
            // speed from the one EET was computed with.
            var stage = segmentStage[i];
            var (ias, mach) = ScheduledIasMach(
                perf, stage, leg.TargetAltitudeFt,
                request.CostIndex ?? perf.CostIndex,
                request.IsaDeviationC);
            var tas = segmentTas[i];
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
                segmentGs[i],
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
                segmentSeconds, segmentBurnKg, cumulative,
                request.CostIndex ?? perf.CostIndex,
                request.IsaDeviationC);
            // Altitude actually cruised at TOD (a late step climb
            // may not have happened yet), not always the final level.
            InsertProfileRow(navLog, "TOD", "DSC", todMeters,
                CruiseAltitudeAt(initialCruise, steps, todMeters),
                perf, wind, blockFuel - taxiFuel,
                segmentSeconds, segmentBurnKg, cumulative,
                request.CostIndex ?? perf.CostIndex,
                request.IsaDeviationC);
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
        List<double> cumulativeMeters,
        int costIndex = 20, double isaDeviationC = 0)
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
        var (ias, mach) = ScheduledIasMach(
            perf, stage, altitudeFt, costIndex, isaDeviationC);
        var tas = ScheduledTasKts(
            perf, stage, altitudeFt, costIndex, isaDeviationC);
        var row = new NavLogEntry(
            fix, "DCT", stage, 0, 0, distanceMeters / 1852,
            altitudeFt, ias, mach, tas, Math.Max(60, tas + wind), wind,
            TimeSpan.FromSeconds(seconds), fuelAtTakeoffKg - burned);
        var index = navLog.FindIndex(
            e => e.CumulativeDistanceNm * 1852 > distanceMeters);
        navLog.Insert(index < 0 ? navLog.Count : index, row);
    }
}
