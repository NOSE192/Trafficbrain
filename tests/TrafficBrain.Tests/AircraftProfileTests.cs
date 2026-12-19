using TrafficBrain.AirportData;
using TrafficBrain.SimInterface;
using Xunit;

namespace TrafficBrain.Tests;

public class AircraftProfileTests
{
    private static Parking Stand(string type, double radius) => new()
    {
        ParkingId = type.GetHashCode(),
        Type = type,
        Name = "Gate",
        Number = 1,
        Radius = radius
    };

    [Fact]
    public void A320_NeverTakesCargoGaOrSmallStands()
    {
        var a320 = AircraftInstance.DefaultA320;
        Assert.False(StandAllocator.IsCompatible(Stand("RC", 40), a320));
        Assert.False(StandAllocator.IsCompatible(Stand("RGAL", 40), a320));
        Assert.False(StandAllocator.IsCompatible(Stand("GS", 30), a320));
        Assert.False(StandAllocator.IsCompatible(Stand("GM", 15), a320));
        Assert.True(StandAllocator.IsCompatible(Stand("GM", 22), a320));
        Assert.True(StandAllocator.IsCompatible(Stand("GH", 35), a320));
    }

    [Fact]
    public void StandAllocation_PrefersSmallestSufficient()
    {
        var a320 = AircraftInstance.DefaultA320;
        var ranked = StandAllocator.RankedStands(new[]
        {
            Stand("GH", 40), Stand("GM", 21), Stand("GE", 45)
        }, a320);
        Assert.Equal("GM", ranked[0].Type);
        Assert.Equal("GE", ranked[ranked.Count - 1].Type);
    }

    [Fact]
    public void A380_NeedsHeavyStandAndWideTaxiway()
    {
        var a380 = new AircraftInstance(
            AircraftTypeProfile.A380,
            FlightLoad.Typical(AircraftTypeProfile.A380));
        Assert.Equal('F', a380.Type.IcaoCodeLetter);
        Assert.False(StandAllocator.IsCompatible(Stand("GM", 30), a380));
        Assert.True(StandAllocator.IsCompatible(Stand("GE", 45), a380));
        Assert.True(a380.Type.MinimumTaxiwayWidthMeters >
                    AircraftTypeProfile.A320Neo.MinimumTaxiwayWidthMeters);
    }

    [Fact]
    public void HeavierLoad_RaisesSpeedsAndDistances_LowersGustResponse()
    {
        var type = AircraftTypeProfile.A320Neo;
        var light = new AircraftInstance(type,
            new FlightLoad(80, 900, 0, 300, 4000, 2200));
        var heavy = new AircraftInstance(type,
            new FlightLoad(186, 3200, 1500, 800, 9000, 3500));
        Assert.True(heavy.RotationSpeedKts > light.RotationSpeedKts);
        Assert.True(heavy.ApproachSpeedKts > light.ApproachSpeedKts);
        Assert.True(heavy.RequiredTakeoffDistanceMeters >
                    light.RequiredTakeoffDistanceMeters);
        Assert.True(heavy.GustResponseFactor < light.GustResponseFactor);
        Assert.True(heavy.AccelerationFactor < light.AccelerationFactor);
    }
}
