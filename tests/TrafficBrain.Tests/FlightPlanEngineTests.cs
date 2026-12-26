using TrafficBrain.SimInterface;
using Xunit;

namespace TrafficBrain.Tests;

/// Synthetic airports only: the engine must work from whatever airport
/// and runway data the caller supplies, never from hard-coded places.
public class FlightPlanEngineTests
{
    private static readonly FlightPlanAirport Origin =
        new("AAAA", 41.30, 2.08, 14);
    private static readonly FlightPlanAirport Destination =
        new("BBBB", 40.47, -3.57, 2000);
    private static readonly FlightPlanRunway DepartureRunway =
        new("RWY1", 41.29, 2.07, 65, 3352);
    private static readonly FlightPlanRunway ArrivalRunway =
        new("RWY2", 40.48, -3.58, 320, 3500);

    [Fact]
    public void LocalCircuit_HasDepartureCircuitAndApproachLegs()
    {
        var plan = FlightPlanEngine.Create(new FlightPlanRequest(
            Origin, Origin, DepartureRunway, DepartureRunway));

        Assert.Equal(FlightPlanKind.LocalCircuit, plan.Kind);
        Assert.Equal(
            new[] { "DEP01", "XWIND", "DWIND", "BASE", "FINAL" },
            plan.Legs.Select(l => l.Name).ToArray());
        Assert.Equal(Origin.ElevationFt + 2000, plan.CruiseAltitudeFt);
        Assert.Contains("DEP01", plan.Route);
        Assert.True(plan.TotalDistanceMeters > 30000);
        Assert.True(plan.EstimatedEnrouteTime > TimeSpan.FromMinutes(4));
        Assert.Equal("MAP01", plan.MissedApproachLegs[0].Name);
    }

    [Fact]
    public void AirportToAirport_HasSidEnrouteArrivalAndApproachLegs()
    {
        var plan = FlightPlanEngine.Create(new FlightPlanRequest(
            Origin, Destination, DepartureRunway, ArrivalRunway));

        Assert.Equal(FlightPlanKind.AirportToAirport, plan.Kind);
        Assert.Equal("DEP01", plan.Legs[0].Name);
        Assert.Equal("SID01", plan.Legs[1].Name);
        Assert.Contains(plan.Legs, l => l.Type == FlightPlanLegType.Enroute);
        Assert.Contains(plan.Legs, l => l.Name == "ARR01");
        Assert.Equal("FINAL", plan.Legs[plan.Legs.Count - 1].Name);
        Assert.True(plan.TotalDistanceMeters > 450000);
        // Westbound sector: even flight level (FL320/340/360...).
        var flightLevel = (int)(plan.CruiseAltitudeFt / 100);
        Assert.Equal(0, flightLevel / 10 % 2);
        Assert.True(plan.CruiseAltitudeFt >= 30000);
    }

    [Fact]
    public void AirportToAirport_SeedOffsetsEnrouteFixesDeterministically()
    {
        var direct = FlightPlanEngine.Create(new FlightPlanRequest(
            Origin, Destination, DepartureRunway, ArrivalRunway));
        var seeded1 = FlightPlanEngine.Create(new FlightPlanRequest(
            Origin, Destination, DepartureRunway, ArrivalRunway, Seed: 7));
        var seeded2 = FlightPlanEngine.Create(new FlightPlanRequest(
            Origin, Destination, DepartureRunway, ArrivalRunway, Seed: 7));

        var directEnroute = direct.Legs.First(
            l => l.Type == FlightPlanLegType.Enroute);
        var anyOffset = Enumerable.Range(1, 5).Any(seed =>
        {
            var seeded = FlightPlanEngine.Create(new FlightPlanRequest(
                Origin, Destination, DepartureRunway, ArrivalRunway,
                Seed: seed));
            var fix = seeded.Legs.First(
                l => l.Type == FlightPlanLegType.Enroute);
            return FlightPlanGeo.DistanceMeters(
                directEnroute.Latitude, directEnroute.Longitude,
                fix.Latitude, fix.Longitude) > 500;
        });
        Assert.True(anyOffset);
        Assert.Equal(
            seeded1.Legs.Select(l => l.Latitude),
            seeded2.Legs.Select(l => l.Latitude));
    }

    [Fact]
    public void Guidance_SequencesDepartureLegByFlyByAnticipation()
    {
        var plan = FlightPlanEngine.Create(new FlightPlanRequest(
            Origin, Origin, DepartureRunway, DepartureRunway));
        var guidance = new FlightPlanGuidance(plan);
        var dep = plan.Legs[0];

        // On the runway axis, 1 km before DEP01 at pattern speed: the
        // turn to crosswind must already have started (fly-by), instead
        // of waiting to hit a capture circle around the fix.
        var beforeDep = FlightPlanGeo.DestinationPoint(
            dep.Latitude, dep.Longitude,
            DepartureRunway.HeadingDeg + 180, 1000);
        var snapshot = guidance.Update(
            beforeDep.Lat, beforeDep.Lon,
            Origin.ElevationFt + 1200, 170);

        Assert.Equal("DEP01", snapshot.SequencedLeg?.Name);
        Assert.Equal("XWIND", snapshot.ActiveLeg.Name);
    }

    [Fact]
    public void Guidance_DescentProfileCapsAltitudeBeforeArrival()
    {
        var plan = FlightPlanEngine.Create(new FlightPlanRequest(
            Origin, Destination, DepartureRunway, ArrivalRunway));
        var guidance = new FlightPlanGuidance(plan);
        Assert.True(guidance.SetActiveLegByName("ARR01"));
        var arr = plan.Legs.First(l => l.Name == "ARR01");

        // 80 km before the arrival gate at cruise level, the profile
        // must already want the aircraft well below cruise and sinking.
        var enrouteLeg = plan.Legs[
            plan.Legs.ToList().FindIndex(l => l.Name == "ARR01") - 1];
        var course = FlightPlanGeo.InitialBearingDeg(
            enrouteLeg.Latitude, enrouteLeg.Longitude,
            arr.Latitude, arr.Longitude);
        var position = FlightPlanGeo.DestinationPoint(
            arr.Latitude, arr.Longitude, course + 180, 80000);
        var snapshot = guidance.Update(
            position.Lat, position.Lon, plan.CruiseAltitudeFt, 450);

        Assert.True(snapshot.TargetAltitudeFt < plan.CruiseAltitudeFt);
        Assert.True(snapshot.TargetVerticalSpeedFpm < 0);
    }

    [Fact]
    public void Create_RejectsInvalidCoordinates()
    {
        var invalid = new FlightPlanAirport("XXXX", 123, 0, 0);
        Assert.Throws<ArgumentException>(() =>
            FlightPlanEngine.Create(new FlightPlanRequest(
                invalid, Destination, DepartureRunway, ArrivalRunway)));
    }

    [Fact]
    public void Geo_CrossTrackSignIsRightOfLeg()
    {
        // Leg heading north; a point east of it is right of track.
        var cross = FlightPlanGeo.CrossTrackMeters(
            41.0, 2.0, 42.0, 2.0, 41.5, 2.1);
        Assert.True(cross > 0);
        var along = FlightPlanGeo.AlongTrackMeters(
            41.0, 2.0, 42.0, 2.0, 41.5, 2.1);
        Assert.True(along > 50000 && along < 65000);
    }

    [Fact]
    public void AirportToAirport_OfpHasTocTodFuelWeightsAndNavLog()
    {
        var plan = FlightPlanEngine.Create(new FlightPlanRequest(
            Origin, Destination, DepartureRunway, ArrivalRunway));

        Assert.NotNull(plan.Ofp);
        var ofp = plan.Ofp!;
        Assert.True(ofp.TopOfClimbDistanceNm > 10);
        Assert.True(ofp.TopOfDescentDistanceNm >
                    ofp.TopOfClimbDistanceNm);
        Assert.Contains(ofp.NavLog, n => n.Fix == "TOC");
        Assert.Contains(ofp.NavLog, n => n.Fix == "TOD");
        Assert.True(ofp.BlockFuelKg > ofp.TripFuelKg);
        Assert.True(ofp.TripFuelKg > 1000);
        Assert.True(ofp.TakeoffWeightKg > ofp.LandingWeightKg);
        Assert.True(ofp.Passengers > 100);
        // En-route fix altitudes follow the profile instead of all
        // sitting at cruise level from the first fix.
        var sid = plan.Legs.First(l => l.Name == "SID01");
        Assert.True(sid.TargetAltitudeFt < plan.CruiseAltitudeFt);
        var arr = plan.Legs.First(l => l.Name == "ARR01");
        Assert.True(arr.TargetAltitudeFt <
                    Destination.ElevationFt + 6000);
    }

    [Fact]
    public void AirportToAirport_NavRouteFixesAndAirwaysAreUsed()
    {
        var navRoute = new[]
        {
            new NavRouteFix("FIXAA", 41.0, 1.0, "UL110", 24000, 46000),
            new NavRouteFix("FIXBB", 40.8, -1.0, "UL110", 24000, 46000),
            new NavRouteFix("FIXCC", 40.6, -2.5, "UN733", 24000, 46000)
        };
        var plan = FlightPlanEngine.Create(new FlightPlanRequest(
            Origin, Destination, DepartureRunway, ArrivalRunway,
            NavRoute: navRoute));

        Assert.Contains(plan.Legs, l => l.Name == "FIXAA" &&
                                        l.ViaAirway == "UL110");
        Assert.Contains("UL110 FIXAA", plan.Route);
        Assert.Contains("UN733 FIXCC", plan.Route);
        Assert.DoesNotContain(plan.Warnings,
            w => w.Contains("Synthetic en-route"));
        // Airway altitude band is respected.
        Assert.All(plan.Legs.Where(l => l.ViaAirway != null),
            l => Assert.True(l.TargetAltitudeFt >= 24000));
    }

    [Fact]
    public void AirportToAirport_ProcedureLegsAndConstraintsAreUsed()
    {
        var sid = new ProcedurePlan("TEST1A", new[]
        {
            new ProcedureLeg("SIDAA", 41.35, 2.15, 5000, 3000, 220),
            new ProcedureLeg("SIDBB", 41.45, 2.35, 9000, 6000, 250)
        });
        var plan = FlightPlanEngine.Create(new FlightPlanRequest(
            Origin, Destination, DepartureRunway, ArrivalRunway,
            DepartureProcedure: sid));

        Assert.Equal("SIDAA", plan.Legs[0].Name);
        Assert.Equal(5000, plan.Legs[0].TargetAltitudeFt);
        Assert.Contains("TEST1A", plan.Route);
    }

    [Fact]
    public void Dispatch_SpeedScheduleMatchesA320Profile()
    {
        var perf = AircraftPerformanceProfile.Default;
        // 250 IAS below FL100, Mach 0.78 TAS at FL350.
        var low = DispatchPlanner.ScheduledTasKts(perf, "CLB", 5000);
        Assert.InRange(low, 260, 285);
        var cruise = DispatchPlanner.ScheduledTasKts(perf, "CRZ", 35000);
        Assert.InRange(cruise, 440, 470);
        var (ias, mach) = DispatchPlanner.ScheduledIasMach(
            perf, "CRZ", 35000);
        Assert.Null(ias);
        Assert.Equal(0.78, mach!.Value, 2);
    }

    [Fact]
    public void Wind_TailwindPositiveShortensEetAndRaisesGs()
    {
        var tail = FlightPlanEngine.Create(new FlightPlanRequest(
            Origin, Destination, DepartureRunway, ArrivalRunway,
            AverageWindComponentKts: 20));
        var head = FlightPlanEngine.Create(new FlightPlanRequest(
            Origin, Destination, DepartureRunway, ArrivalRunway,
            AverageWindComponentKts: -20));
        Assert.True(tail.EstimatedEnrouteTime <
                    head.EstimatedEnrouteTime);
        Assert.All(tail.Ofp!.NavLog, n => Assert.True(
            Math.Abs(n.GroundSpeedKts -
                Math.Max(60, n.TrueAirspeedKts + 20)) < 1.5,
            $"{n.Fix} GS {n.GroundSpeedKts} TAS {n.TrueAirspeedKts}"));
    }

    [Fact]
    public void Restrictions_KindsClampProfileNotInventExact()
    {
        var sid = new ProcedurePlan("TEST2A", new[]
        {
            new ProcedureLeg("SIDAA", 41.35, 2.15,
                MinimumAltitudeFt: 3000,
                Restriction: AltitudeRestrictionKind.AtOrAbove),
            new ProcedureLeg("SIDBB", 41.45, 2.35,
                MaximumAltitudeFt: 6000,
                Restriction: AltitudeRestrictionKind.AtOrBelow),
            new ProcedureLeg("SIDCC", 41.55, 2.55,
                MinimumAltitudeFt: 7000,
                MaximumAltitudeFt: 9000,
                Restriction: AltitudeRestrictionKind.Between),
            new ProcedureLeg("SIDDD", 41.65, 2.75)
        });
        var plan = FlightPlanEngine.Create(new FlightPlanRequest(
            Origin, Destination, DepartureRunway, ArrivalRunway,
            DepartureProcedure: sid));
        var byName = plan.Legs.ToDictionary(l => l.Name);
        Assert.True(byName["SIDAA"].TargetAltitudeFt >= 3000);
        Assert.True(byName["SIDBB"].TargetAltitudeFt <= 6000);
        Assert.InRange(byName["SIDCC"].TargetAltitudeFt, 7000, 9000);
        // No restriction: profile altitude, not origin+3000 flat.
        Assert.NotEqual(Origin.ElevationFt + 3000,
            byName["SIDDD"].TargetAltitudeFt);
    }

    [Fact]
    public void CostIndexAndIsa_ChangeSpeedAndBurn()
    {
        var perf = AircraftPerformanceProfile.Default;
        var slow = DispatchPlanner.ScheduledTasKts(
            perf, "CRZ", 35000, costIndex: 0);
        var fast = DispatchPlanner.ScheduledTasKts(
            perf, "CRZ", 35000, costIndex: 100);
        Assert.True(fast > slow + 10);
        var cold = DispatchPlanner.TasFromMach(0.78, 35000, -20);
        var hot = DispatchPlanner.TasFromMach(0.78, 35000, 20);
        Assert.True(hot > cold + 10);
        var planSlow = FlightPlanEngine.Create(
            new FlightPlanRequest(Origin, Destination,
                DepartureRunway, ArrivalRunway, CostIndex: 0));
        var planFast = FlightPlanEngine.Create(
            new FlightPlanRequest(Origin, Destination,
                DepartureRunway, ArrivalRunway, CostIndex: 100));
        Assert.True(planFast.EstimatedEnrouteTime <
                    planSlow.EstimatedEnrouteTime);
        Assert.True(planFast.Ofp!.TripFuelKg >
                    planSlow.Ofp!.TripFuelKg);
    }

    [Fact]
    public void Passengers_ComeFromLoadNotPayload()
    {
        var plan = FlightPlanEngine.Create(new FlightPlanRequest(
            Origin, Destination, DepartureRunway, ArrivalRunway,
            PayloadKg: 17052, Passengers: 158));
        Assert.Equal(158, plan.Ofp!.Passengers);
    }
}
