using TrafficBrain.SimInterface;
using Xunit;

namespace TrafficBrain.Tests;

public class AtcEngineTests
{
    private static AtcEngine Engine(int parkings = 20,
        int runwayEnds = 2)
    {
        var atc = new AtcEngine { HumanErrorRate = 0 };
        atc.ConfigureAirport(new AtcAirportSnapshot(
            "LEBL", "Test", "24R", runwayEnds, parkings, 500,
            240, 8, 1013, 10000, 18));
        return atc;
    }

    private static AtcFlightSnapshot Flight(string key,
        AircraftManager.AircraftState state, double? eta = null,
        char wake = 'M', int priority = 1) =>
        new(key, key, "IBERIA", "IBE", "A20N", wake, state,
            41.3, 2.08, 1000, 140, 240, "LEBL", "LEMD", "204",
            4271, eta.HasValue ? eta.Value * 70 : null, eta,
            null, null, priority, null);

    [Fact]
    public void AnticipatedSeparation_ClearsLandingWhileVacating()
    {
        var atc = Engine();
        var result = atc.Tick(DateTime.UtcNow, new[]
        {
            Flight("IBE1", AircraftManager.AircraftState.RunwayExit)
                with { SpeedKt = 35 },
            Flight("IBE2",
                AircraftManager.AircraftState.FinalApproach, 45)
        });
        var arrival = result.Decisions.Single(d => d.Key == "IBE2");
        Assert.True(arrival.LandingCleared);
        Assert.Contains("anticipated separation", arrival.Reason);
    }

    [Fact]
    public void BlockedRunway_OrdersGoAroundAtDecisionGate()
    {
        var atc = Engine();
        var result = atc.Tick(DateTime.UtcNow, new[]
        {
            Flight("IBE1",
                AircraftManager.AircraftState.RejectedTakeoff),
            Flight("IBE2",
                AircraftManager.AircraftState.FinalApproach, 20)
        });
        Assert.True(result.Decisions
            .Single(d => d.Key == "IBE2").GoAroundOrdered);
    }

    [Fact]
    public void DepartureGap_MustFitBeforeArrival()
    {
        var atc = Engine();
        var tight = atc.Tick(DateTime.UtcNow, new[]
        {
            Flight("IBE1", AircraftManager.AircraftState.HoldingShort),
            Flight("IBE2",
                AircraftManager.AircraftState.FinalApproach, 60)
        });
        Assert.False(tight.Decisions
            .Single(d => d.Key == "IBE1").LineUpCleared);

        var wide = Engine().Tick(DateTime.UtcNow, new[]
        {
            Flight("IBE1", AircraftManager.AircraftState.HoldingShort),
            Flight("IBE2",
                AircraftManager.AircraftState.FinalApproach, 150)
        });
        Assert.True(wide.Decisions
            .Single(d => d.Key == "IBE1").LineUpCleared);
    }

    [Fact]
    public void CustomRequest_SpanishClimbAndDirect()
    {
        var atc = Engine();
        var flight = Flight("IBE123",
            AircraftManager.AircraftState.Cruise);
        atc.Tick(DateTime.UtcNow, new[] { flight });
        var climb = atc.HandleCustomRequest(DateTime.UtcNow,
            flight, "quiero subir a nivel 350");
        Assert.True(climb.Approved);
        Assert.Equal(35000, climb.Value);
        var direct = atc.HandleCustomRequest(DateTime.UtcNow,
            flight, "directo a LAM");
        // Sin flight plan no se aprueba un direct inventado.
        Assert.False(direct.Approved);
        var withPlan = flight with
            { PlanLegs = new[] { "DEP01", "LAM", "DWIND" } };
        var direct2 = atc.HandleCustomRequest(DateTime.UtcNow,
            withPlan, "directo a LAM");
        Assert.True(direct2.Approved);
        Assert.Equal("LAM", direct2.TextValue);
    }

    [Fact]
    public void CustomRequest_DescendLevelIsNotClimb()
    {
        var atc = Engine();
        var flight = Flight("IBE9",
            AircraftManager.AircraftState.Cruise) with
            { AltitudeFt = 35000 };
        atc.Tick(DateTime.UtcNow, new[] { flight });
        var r = atc.HandleCustomRequest(DateTime.UtcNow,
            flight, "bajar a nivel 100");
        Assert.True(r.Approved);
        Assert.Equal(AtcClearanceKind.Descend, r.Action);
        Assert.Equal(10000, r.Value);
    }

    [Fact]
    public void CustomRequest_AtcOffApprovesNothing()
    {
        var atc = Engine();
        atc.Enabled = false;
        var flight = Flight("IBE9",
            AircraftManager.AircraftState.Cruise);
        var r = atc.HandleCustomRequest(DateTime.UtcNow,
            flight, "quiero subir a nivel 350");
        Assert.False(r.Approved);
    }

    [Fact]
    public void CustomTakeoff_BlockedByArrivalGap()
    {
        var atc = Engine();
        var dep = Flight("IBE1",
            AircraftManager.AircraftState.HoldingShort);
        var arr = Flight("IBE2",
            AircraftManager.AircraftState.FinalApproach, 40);
        atc.Tick(DateTime.UtcNow, new[] { dep, arr });
        var r = atc.HandleCustomRequest(DateTime.UtcNow,
            dep, "request takeoff");
        Assert.False(r.Approved);
    }

    [Fact]
    public void StationaryOccupant_NeverClearsLanding()
    {
        var atc = Engine();
        var result = atc.Tick(DateTime.UtcNow, new[]
        {
            Flight("EXT1", AircraftManager.AircraftState.Rollout)
                with { SpeedKt = 0, External = true },
            Flight("IBE2",
                AircraftManager.AircraftState.FinalApproach, 100)
        });
        var arrival = result.Decisions
            .Single(d => d.Key == "IBE2");
        Assert.False(arrival.LandingCleared);
    }

    [Fact]
    public void EmergencyArrival_KeepsPhysicalSequence()
    {
        var atc = Engine();
        var result = atc.Tick(DateTime.UtcNow, new[]
        {
            Flight("IBE1",
                AircraftManager.AircraftState.FinalApproach, 60),
            Flight("IBE2",
                AircraftManager.AircraftState.FinalApproach, 90)
                with { Emergency = true, Squawk = 7700 }
        });
        // P1: emergency behind cannot overtake geometry; the
        // leader keeps sequence, emergency is protected next.
        Assert.True(result.Decisions
            .Single(d => d.Key == "IBE1").LandingCleared);
        Assert.False(result.Decisions
            .Single(d => d.Key == "IBE2").LandingCleared);
        Assert.Contains("physical sequence",
            result.Decisions.Single(d => d.Key == "IBE2").Reason);
    }

    [Fact]
    public void ExternalTraffic_IsObstacleWithoutInventedReadback()
    {
        var atc = Engine();
        var external = Flight("EXT1",
                AircraftManager.AircraftState.RejectedTakeoff)
            with { UserAircraft = true, Callsign = "EXT1" };
        var result = atc.Tick(DateTime.UtcNow, new[]
        {
            external,
            Flight("IBE2",
                AircraftManager.AircraftState.FinalApproach, 20)
        });
        Assert.True(result.Decisions
            .Single(d => d.Key == "IBE2").GoAroundOrdered);
        Assert.DoesNotContain(result.Transmissions,
            t => t.Speaker == "EXT1");
        Assert.Contains(result.Strips, s => s.Key == "EXT1");
    }

    [Fact]
    public void Wake_ArrivalArrivalDistanceBeatsOldSeconds()
    {
        // H leader, M follower 70 s behind at 140 kt: old 90 s
        // table also blocked; 100 s behind is ~3.9 NM, below
        // the 5 NM arrival-arrival distance, still blocked.
        var atc = Engine();
        var result = atc.Tick(DateTime.UtcNow, new[]
        {
            Flight("H1", AircraftManager.AircraftState.FinalApproach,
                60, 'H'),
            Flight("M1", AircraftManager.AircraftState.FinalApproach,
                160, 'M')
        });
        Assert.False(result.Decisions
            .Single(d => d.Key == "M1").LandingCleared);
        Assert.Contains("wake", result.Decisions
            .Single(d => d.Key == "M1").Reason);
    }

    [Fact]
    public void DecisionHeight_NoClearanceGoesAroundPublished()
    {
        var atc = Engine();
        var blocked = Flight("IBE1",
            AircraftManager.AircraftState.RejectedTakeoff);
        var arr = Flight("IBE2",
            AircraftManager.AircraftState.FinalApproach, 30) with
        {
            HeightAboveThresholdFt = 190, DecisionHeightFt = 200,
            MissedApproachPointDistanceM = 900,
            ApproachName = "ILS 24R",
            MissedApproachLegs = new[] { "MAP01", "XWIND" }
        };
        var result = atc.Tick(DateTime.UtcNow,
            new[] { blocked, arr });
        Assert.True(result.Decisions
            .Single(d => d.Key == "IBE2").GoAroundOrdered);
        Assert.Contains(result.Transmissions,
            t => t.Text.Contains("published missed approach"));
        Assert.DoesNotContain(result.Transmissions,
            t => t.Text.Contains("Climb straight ahead"));
    }

    [Fact]
    public void Authorization_DuplicateCustomNotRetransmitted()
    {
        var atc = Engine();
        var flight = Flight("IBE123",
            AircraftManager.AircraftState.Cruise);
        atc.Tick(DateTime.UtcNow, new[] { flight });
        var first = atc.HandleCustomRequest(DateTime.UtcNow,
            flight, "quiero subir a nivel 350");
        var second = atc.HandleCustomRequest(DateTime.UtcNow,
            flight, "quiero subir a nivel 350");
        Assert.True(first.Approved);
        Assert.True(second.Approved);
        Assert.Contains("already issued", second.Reason);
    }

    [Fact]
    public void Weather_StrongHeadwindAloneDoesNotCloseRunway()
    {
        var atc = new AtcEngine { HumanErrorRate = 0 };
        atc.ConfigureAirport(new AtcAirportSnapshot(
            "LEBL", "Test", "24R", 2, 20, 500, 240, 38, 1013,
            10000, 18, RunwayWeather: new[]
            {
                new AtcRunwayWeather("24R", 240, 38, 0, 0, 40,
                    2, 0, 10000)
            }));
        var result = atc.Tick(DateTime.UtcNow, new[]
        {
            Flight("IBE1", AircraftManager.AircraftState.HoldingShort)
        });
        Assert.True(result.Decisions[0].LineUpCleared);
    }

    [Fact]
    public void Weather_CrosswindAboveTypeLimitBlocksThatRunway()
    {
        var atc = new AtcEngine { HumanErrorRate = 0 };
        atc.ConfigureAirport(new AtcAirportSnapshot(
            "LEBL", "Test", "24R", 2, 20, 500, 330, 30, 1013,
            10000, 18, RunwayWeather: new[]
            {
                new AtcRunwayWeather("24R", 240, 0, 30, 0, 34,
                    2, 0, 10000)
            }));
        var dep = Flight("IBE1",
            AircraftManager.AircraftState.HoldingShort) with
            { MaxCrosswindKt = 25 };
        var result = atc.Tick(DateTime.UtcNow, new[] { dep });
        Assert.False(result.Decisions[0].LineUpCleared);
        Assert.Contains("crosswind", result.Decisions[0].Reason);
    }

    [Fact]
    public void Scale_CombinesSmallAndSplitsHub()
    {
        Assert.Equal(AtcAirportScale.Small, Engine(12, 2).Scale);
        Assert.Equal(AtcAirportScale.InternationalHub,
            Engine(240, 6).Scale);
    }
}
