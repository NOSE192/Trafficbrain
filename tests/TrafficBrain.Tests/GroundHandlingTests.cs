using TrafficBrain.SimInterface;
using Xunit;

namespace TrafficBrain.Tests;

/// Test 195: ground handling had no tests at all (review
/// 2026-12-26) while tug/jetway/definition faults lived there.
/// These cover the pure decisions in GroundLogic; the sim-side
/// effects still need Jon's MSFS to confirm.
public class GroundHandlingTests
{
    [Fact]
    public void DefinitionGate_ClaimsOncePerGeneration()
    {
        var gate = new GroundLogic.DefinitionGate();
        Assert.True(gate.TryClaim());
        Assert.False(gate.TryClaim());
        gate.Reset();
        Assert.True(gate.TryClaim());
        Assert.Equal(2, gate.Generation);
    }

    [Fact]
    public void DefinitionGate_ConcurrentClaims_ExactlyOneWins()
    {
        // Regression: static bool under a per-instance lock let
        // pump + UI threads both register definitions, appending
        // duplicate fields -> INVALID_DATA_SIZE on every write.
        var gate = new GroundLogic.DefinitionGate();
        var wins = 0;
        Parallel.For(0, 64, _ =>
        {
            if (gate.TryClaim()) Interlocked.Increment(ref wins);
        });
        Assert.Equal(1, wins);
    }

    [Theory]
    [InlineData(0.2, 0.0, true)]
    [InlineData(0.4, 1.1, true)]
    [InlineData(-0.6, -1.1, true)]
    [InlineData(-2.0, 0.0, false)]  // reversed through gear
    [InlineData(0.2, 1.5, false)]   // lateral miss
    [InlineData(3.0, 0.0, false)]   // not there yet
    public void TugCoupled_CaptureBox(
        double fwd, double right, bool expected) =>
        Assert.Equal(expected,
            GroundLogic.TugCoupled(fwd, right));

    [Theory]
    [InlineData(-1.0, 0.0, -0.5, 5, true)]   // overshoot
    [InlineData(0.5, 2.0, 0.0, 5, true)]     // lateral miss
    [InlineData(5.0, 0.0, 0.0, 30, true)]    // stalled
    [InlineData(5.0, 0.0, -0.8, 30, false)]  // still reversing
    [InlineData(5.0, 0.0, -0.8, 5, false)]
    public void TugCouplingRetry(
        double fwd, double right, double speed, double elapsed,
        bool expected) =>
        Assert.Equal(expected,
            GroundLogic.TugCouplingNeedsRetry(
                fwd, right, speed, elapsed));

    [Fact]
    public void Pushback_NeverStartsWithoutCoupledTug()
    {
        Assert.True(GroundLogic.PushbackMayStart(
            false, true, true, false));
        Assert.False(GroundLogic.PushbackMayStart(
            false, true, false, false));
        Assert.False(GroundLogic.PushbackMayStart(
            false, true, true, true));   // failed tug
        Assert.False(GroundLogic.PushbackMayStart(
            false, false, false, false)); // no tug at all
        Assert.True(GroundLogic.PushbackMayStart(
            true, false, false, false));  // bridge mode
    }

    [Fact]
    public void JetwayHelper_TitleAndCfgAgree()
    {
        var title = GroundLogic.JetwayHelperTitle("a388");
        Assert.Equal("TrafficBrain Jetway Helper A388", title);
        var cfg = GroundLogic.JetwayHelperAircraftCfg("A388", 79.8);
        Assert.Contains("title=\"" + title + "\"", cfg);
        Assert.Contains("isUserSelectable=0", cfg);
        Assert.Contains("wing_span=261.8", cfg);
    }

    [Fact]
    public void JetwayHelper_DerivedCfgKeepsHeadOneEntry()
    {
        var src = "[GENERAL]\r\nicao_type_designator=\"A20N\"\r\n" +
            "[SERVICES]\r\nJETWAY=1\r\n" +
            "[FLTSIM.0]\r\ntitle=\"FSLTL_A20N_ZZZZ\"\r\n" +
            "[FLTSIM.1]\r\ntitle=\"OTRO\"\r\n";
        var cfg = GroundLogic.JetwayHelperDerivedAircraftCfg(
            src, "A20N");
        Assert.Contains("JETWAY=1", cfg);
        Assert.Contains(
            "title=\"TrafficBrain Jetway Helper A20N\"", cfg);
        Assert.DoesNotContain("FSLTL_A20N_ZZZZ", cfg);
        Assert.DoesNotContain("[FLTSIM.1]", cfg);
        Assert.Contains("atc_parking_types=\"GATE,RAMP\"", cfg);
    }

    [Fact]
    public void JetwayHelper_ManifestAndLayoutAreJson()
    {
        using var manifest = System.Text.Json.JsonDocument.Parse(
            GroundLogic.JetwayHelperManifestJson());
        Assert.Equal("AIRCRAFT",
            manifest.RootElement
                .GetProperty("content_type").GetString());
        using var layout = System.Text.Json.JsonDocument.Parse(
            GroundLogic.JetwayHelperLayoutJson(new[]
            {
                ("SimObjects\\Airplanes\\X\\aircraft.cfg",
                    123L, 134373301053697098L)
            }));
        var entry = layout.RootElement
            .GetProperty("content")[0];
        Assert.Equal("SimObjects/Airplanes/X/aircraft.cfg",
            entry.GetProperty("path").GetString());
        Assert.Equal(123, entry.GetProperty("size").GetInt64());
        Assert.Equal(134373301053697098L,
            entry.GetProperty("date").GetInt64());
        Assert.Equal("0.3.0", manifest.RootElement
            .GetProperty("package_version").GetString());
    }

    [Fact]
    public void JetwayHelper_ModelCfgNamesXmlNotGltf()
    {
        // Test 201: model.cfg [models] normal must be the
        // model XML; naming the glTF directly got the
        // container rejected (OBJECT_CONTAINER).
        var cfg = GroundLogic.JetwayHelperModelCfg();
        Assert.Contains("normal=empty.xml", cfg);
        Assert.DoesNotContain("normal=empty.gltf", cfg);
        var xml = GroundLogic.JetwayHelperModelXml();
        Assert.Contains("<ModelInfo>", xml);
        Assert.Contains("ModelFile=\"empty.gltf\"", xml);
        using var gltf = System.Text.Json.JsonDocument.Parse(
            GroundLogic.JetwayHelperEmptyGltf());
        Assert.Equal(1, gltf.RootElement
            .GetProperty("nodes").GetArrayLength());
    }

    [Fact]
    public void JetwayClaim_WaitsForPackageThenStarts()
    {
        // Log 203827 race: layout before package ready.
        Assert.False(GroundLogic.JetwayClaimCanStart(
            packagePresent: false, claimPending: true,
            alreadyPreparing: false));
        Assert.True(GroundLogic.JetwayClaimCanStart(
            packagePresent: true, claimPending: true,
            alreadyPreparing: false));
        Assert.False(GroundLogic.JetwayClaimCanStart(
            packagePresent: true, claimPending: true,
            alreadyPreparing: true));
        Assert.False(GroundLogic.JetwayClaimCanStart(
            packagePresent: true, claimPending: false,
            alreadyPreparing: false));
    }

    [Fact]
    public void JetwayDockDecision_WaitsForPositionsBounded()
    {
        // Log 204622: 40 claimed, 0 positions, direct lottery.
        Assert.False(GroundLogic.JetwayDockDecisionReady(
            helpersAtAirport: 40, helpersWithPosition: 0,
            waitedSeconds: 2));
        Assert.False(GroundLogic.JetwayDockDecisionReady(
            helpersAtAirport: 40, helpersWithPosition: 39,
            waitedSeconds: 2));
        Assert.True(GroundLogic.JetwayDockDecisionReady(
            helpersAtAirport: 40, helpersWithPosition: 40,
            waitedSeconds: 2));
        Assert.True(GroundLogic.JetwayDockDecisionReady(
            helpersAtAirport: 40, helpersWithPosition: 0,
            waitedSeconds: 15));
        Assert.True(GroundLogic.JetwayDockDecisionReady(
            helpersAtAirport: 0, helpersWithPosition: 0,
            waitedSeconds: 0));
        Assert.True(GroundLogic.JetwayPlaceholderCap > 40);
    }

    [Theory]
    [InlineData(20, 30, false)]   // in gate tolerance
    [InlineData(43, 5, false)]    // allocator may settle
    // Log 235939: 43 m is the adjacent gate, not this one.
    [InlineData(43, 10, true)]
    [InlineData(300, 10, true)]   // stable on another gate
    public void JetwayAllocatorMiss_StableFarHelper(
        double dist, double stable, bool expected) =>
        Assert.Equal(expected,
            GroundLogic.JetwayHelperAllocatorMiss(dist, stable));

    [Fact]
    public void JetwayGateTolerance_ExcludesAdjacentGate()
    {
        Assert.True(GroundLogic.JetwayHelperAtGate(3));
        Assert.True(GroundLogic.JetwayHelperAtGate(25));
        Assert.False(GroundLogic.JetwayHelperAtGate(43));
        // Log 235939: 109 of 200 assigned never parked.
        Assert.False(GroundLogic.JetwayHelperNotParked(
            positionKnown: false, ageSeconds: 3));
        Assert.True(GroundLogic.JetwayHelperNotParked(
            positionKnown: false, ageSeconds: 8));
        Assert.False(GroundLogic.JetwayHelperNotParked(
            positionKnown: true, ageSeconds: 60));
    }

    [Theory]
    [InlineData("A20N", "A20N", 3.0, true)]
    [InlineData("A20N", "a20n", 20.0, true)]
    [InlineData("A20N", "B738", 3.0, false)]
    [InlineData("A20N", "A20N", 45.0, false)]
    public void AdoptPlaceholder_OnlySameTypeUnderAircraft(
        string ph, string ac, double dist, bool expected) =>
        Assert.Equal(expected,
            GroundLogic.AdoptPlaceholderAsDocked(ph, ac, dist));

    [Fact]
    public void JetwayHelperWingSpan_CappedForSmallGates()
    {
        // Log 000858: GATE 260 never claimed by an
        // A20N-span helper; 112 placeholders stacked.
        var cfg = GroundLogic.JetwayHelperFlightModelCfg(
            "[aircraft_geometry]\r\nwing_span=117.5\r\n" +
            "[INTERACTIVE POINTS]\r\n");
        Assert.Contains("wing_span=80.1", cfg);
        Assert.Contains("[INTERACTIVE POINTS]", cfg);
        Assert.True(GroundLogic.JetwayPositionDuplicate(0));
        Assert.True(GroundLogic.JetwayPositionDuplicate(5));
        Assert.False(GroundLogic.JetwayPositionDuplicate(43));
        // Shared stands: heavy clears L/C/R group, medium
        // keeps neighbours.
        Assert.Equal(0,
            GroundLogic.JetwaySharedStandClearRadiusM(35.8));
        Assert.True(
            GroundLogic.JetwaySharedStandClearRadiusM(64.8)
                > 35);
        Assert.True(
            GroundLogic.JetwaySharedStandClearRadiusM(79.8)
                > 44);
    }

    [Fact]
    public void NearestPlaceholder_WithinToleranceOnly()
    {
        var stands = new[]
        {
            (41.297, 2.083),   // ~0 m from target below
            (41.307, 2.083),   // ~1.1 km north
        };
        Assert.Equal(0, GroundLogic.NearestPlaceholderIndex(
            stands, 41.2971, 2.083, 60));
        Assert.Equal(-1, GroundLogic.NearestPlaceholderIndex(
            stands, 41.35, 2.083, 60));
    }
}

public class Test196P0Tests
{
    [Fact]
    public void DefinitionGate_RollbackOnlyBeforeCommit()
    {
        var gate = new GroundLogic.DefinitionGate();
        Assert.True(gate.TryClaim(out var gen));
        Assert.True(gate.Rollback(gen));       // dropped queue
        Assert.True(gate.TryClaim(out gen));   // retry allowed
        Assert.True(gate.Commit(gen));
        Assert.False(gate.Rollback(gen));      // append-only now
        Assert.False(gate.TryClaim());
        gate.Reset();
        Assert.True(gate.TryClaim(out var gen2));
        Assert.False(gate.Rollback(gen));      // stale generation
        Assert.True(gate.Rollback(gen2));
    }

    [Fact]
    public void JetwayTimeout_HelperGets100Direct20()
    {
        Assert.Equal(100, GroundLogic.JetwayTimeoutSec(true));
        Assert.Equal(20, GroundLogic.JetwayTimeoutSec(false));
    }

    [Fact]
    public void RunwayChangeInCruise_RebuildsArrivalLegs()
    {
        var origin = new FlightPlanAirport(
            "LEBL", 41.297, 2.083, 12);
        var dest = new FlightPlanAirport(
            "LEMD", 40.472, -3.561, 2000);
        var plan = FlightPlanEngine.Create(
            new FlightPlanRequest(origin, dest,
                new FlightPlanRunway("06R", 41.29, 2.07, 60, 3352),
                new FlightPlanRunway("32L", 40.48, -3.58, 320, 3500)));
        var changed = plan.WithArrivalRunway(
            new FlightPlanRunway("14R", 40.50, -3.54, 140, 3500));
        Assert.Equal("14R", changed.ArrivalRunway.Name);
        Assert.Contains("LEMD/14R", changed.Route);
        var final = changed.Legs[^1];
        Assert.Equal("FINAL", final.Name);
        Assert.Equal(40.50, final.Latitude, 6);
        Assert.Equal(-3.54, final.Longitude, 6);
        Assert.All(changed.MissedApproachLegs,
            l => Assert.NotEqual(
                plan.MissedApproachLegs[0].Latitude,
                l.Latitude));
        // En-route legs preserved, guidance resumes there.
        var guidance = new FlightPlanGuidance(changed);
        guidance.RestoreActiveLeg(2, 41.0, 0.0);
        Assert.Equal(2, guidance.ActiveLegIndex);
    }
}
