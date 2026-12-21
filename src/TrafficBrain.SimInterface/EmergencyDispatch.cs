namespace TrafficBrain.SimInterface;

/// Emergency services dispatch: decides which units respond to an
/// incident, staging point and response order. Pure logic; spawning
/// SimObjects is wired by the caller.
public enum EmergencyKind
{
    AircraftFire, EngineFire, GearCollapse, RunwayExcursion,
    Medical, FuelSpill, BombThreat, FullEmergencyLanding
}

public enum EmergencyUnit
{
    FireTruck, FoamTender, Ambulance, Police, FollowMe,
    TowTruck, CommandVehicle
}

public sealed record EmergencyPlan(
    EmergencyKind Kind, int Severity,
    IReadOnlyList<EmergencyUnit> Units,
    string Staging, string Notes);

public static class EmergencyDispatch
{
    /// Water aim points: both engines, offset from aircraft centre
    /// by wingspan fraction, for fire suppression (not salute).
    public static (double Lat, double Lon)[] EngineAimPoints(
        double lat, double lon, double headingDeg, double wingspanM)
    {
        var offset = wingspanM * 0.28;
        var points = new (double, double)[2];
        for (var i = 0; i < 2; i++)
        {
            var side = i == 0 ? -offset : offset;
            var h = (headingDeg + 90) * Math.PI / 180.0;
            var east = side * Math.Sin(h);
            var north = side * Math.Cos(h);
            points[i] = (
                lat + north / 111320.0,
                lon + east / (111320.0 *
                    Math.Cos(lat * Math.PI / 180.0)));
        }
        return points;
    }

    public static EmergencyPlan Plan(
        EmergencyKind kind, double wingspanMeters)
    {
        // ICAO RFF category roughly by aircraft size.
        var cat = wingspanMeters > 61 ? 10
            : wingspanMeters > 52 ? 9
            : wingspanMeters > 39 ? 8
            : wingspanMeters > 28 ? 7 : 6;
        var trucks = Math.Max(2, cat - 5);
        var units = new List<EmergencyUnit>();
        for (var i = 0; i < trucks; i++) units.Add(EmergencyUnit.FireTruck);
        units.Add(EmergencyUnit.FoamTender);
        units.Add(EmergencyUnit.CommandVehicle);
        var severity = kind switch
        {
            EmergencyKind.AircraftFire => 5,
            EmergencyKind.BombThreat => 5,
            EmergencyKind.FullEmergencyLanding => 4,
            EmergencyKind.GearCollapse => 4,
            EmergencyKind.EngineFire => 4,
            EmergencyKind.RunwayExcursion => 3,
            EmergencyKind.FuelSpill => 2,
            _ => 2
        };
        if (severity >= 3) units.Add(EmergencyUnit.Ambulance);
        if (severity >= 4) units.Add(EmergencyUnit.Police);
        if (kind == EmergencyKind.GearCollapse ||
            kind == EmergencyKind.RunwayExcursion)
            units.Add(EmergencyUnit.TowTruck);
        return new EmergencyPlan(kind, severity, units,
            "Holding point nearest incident, clear of runway",
            $"RFF cat {cat}, {trucks} fire trucks, foam, command" +
            (severity >= 3 ? ", ambulance" : "") +
            (severity >= 4 ? ", police" : ""));
    }
}
