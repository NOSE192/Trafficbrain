using System.Globalization;
using System.Text.Json;

namespace TrafficBrain.SimInterface;

/// Summary of a SimBrief OFP as fetched from the SimBrief API
/// (xml.fetcher.php?username=...&amp;json=v2, the user's latest
/// generated plan). Field names follow the OFP JSON v2 blocks:
/// general, origin, destination, fuel, weights, times, navlog.
public sealed record SimBriefOfpSummary(
    string OriginIdent, string DestinationIdent,
    string? OriginRunway, string? DestinationRunway,
    string Route, string? Sid, string? Star,
    int CostIndex, double InitialAltitudeFt,
    double BlockFuelKg, double TripFuelKg,
    double TakeoffWeightKg, double LandingWeightKg,
    int NavLogFixes)
{
    public override string ToString() =>
        $"{OriginIdent}/{OriginRunway} -> {DestinationIdent}/" +
        $"{DestinationRunway} CI{CostIndex} " +
        $"FL{InitialAltitudeFt / 100:F0} BLOCK {BlockFuelKg:F0}kg " +
        $"TRIP {TripFuelKg:F0}kg TOW {TakeoffWeightKg:F0}kg " +
        $"route: {Route}";
}

/// <summary>
/// Converts a SimBrief OFP (JSON v2) into a TrafficBrain FlightPlan:
/// navlog fixes become legs with their planned altitude, speed and
/// airway, and the generic DWIND/BASE/FINAL approach is appended at
/// the destination runway the caller resolved from navdata. This is
/// the path for flying a plan exactly as SimBrief dispatched it,
/// instead of TrafficBrain's own dispatcher.
/// </summary>
public static class SimBriefOfp
{
    public static SimBriefOfpSummary ParseSummary(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var general = Child(root, "general");
        var origin = Child(root, "origin");
        var destination = Child(root, "destination");
        var fuel = Child(root, "fuel");
        var weights = Child(root, "weights");
        var navLog = Child(root, "navlog");
        return new SimBriefOfpSummary(
            Text(origin, "icao_code") ?? Text(origin, "icao") ?? "?",
            Text(destination, "icao_code") ??
                Text(destination, "icao") ?? "?",
            Text(origin, "plan_rwy"),
            Text(destination, "plan_rwy"),
            Text(general, "route") ?? "",
            Text(general, "sid_ident") ?? Text(general, "sid"),
            Text(general, "star_ident") ?? Text(general, "star"),
            (int)Number(general, "costindex"),
            Number(general, "initial_altitude"),
            Number(fuel, "plan_ramp"),
            Number(fuel, "enroute_burn"),
            Number(weights, "est_tow"),
            Number(weights, "est_ldw"),
            navLog is { ValueKind: JsonValueKind.Array } array
                ? array.GetArrayLength()
                : 0);
    }

    public static FlightPlan ToFlightPlan(
        string json,
        FlightPlanAirport origin, FlightPlanAirport destination,
        FlightPlanRunway departureRunway, FlightPlanRunway arrivalRunway)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var summary = ParseSummary(json);
        var perf = AircraftPerformanceProfile.Default;
        var approach = new ApproachProcedure(
            arrivalRunway.ThresholdLatitude,
            arrivalRunway.ThresholdLongitude, arrivalRunway.HeadingDeg);
        var patternAltitudeFt = destination.ElevationFt +
            ApproachProcedure.PatternAltitudeAglFt;

        var legs = new List<FlightPlanLeg>();
        var navLog = Child(root, "navlog");
        if (navLog is { ValueKind: JsonValueKind.Array } fixes)
        {
            foreach (var fix in fixes.EnumerateArray())
            {
                var ident = Text(fix, "ident") ?? "";
                var type = Text(fix, "type") ?? "";
                // Skip airports and TOC/TOD pseudo-fixes: the profile
                // already carries those, they are not steering legs.
                if (ident.Length == 0 || type is "apt" or "ltlg" ||
                    ident is "TOC" or "TOD")
                    continue;
                var lat = Number(fix, "pos_lat");
                var lon = Number(fix, "pos_long");
                if (Math.Abs(lat) < 0.001 && Math.Abs(lon) < 0.001)
                    continue;
                var stage = Text(fix, "stage") ?? "CRZ";
                var legType = stage switch
                {
                    "CLB" => FlightPlanLegType.Departure,
                    "DSC" => FlightPlanLegType.Arrival,
                    _ => FlightPlanLegType.Enroute
                };
                var altitude = Number(fix, "altitude_feet");
                if (altitude <= 0) altitude = summary.InitialAltitudeFt;
                var tas = Number(fix, "true_airspeed");
                if (tas <= 0)
                    tas = DispatchPlanner.ScheduledTasKts(
                        perf, stage, altitude);
                var airway = Text(fix, "via_airway");
                legs.Add(new FlightPlanLeg(
                    ident, legType, lat, lon, altitude, tas,
                    ViaAirway: string.IsNullOrWhiteSpace(airway) ||
                               airway == "DCT" ? null : airway));
            }
        }
        if (legs.Count == 0)
            throw new InvalidOperationException(
                "SimBrief OFP has no usable navlog fixes.");

        legs.Add(new FlightPlanLeg(
            "DWIND", FlightPlanLegType.Approach,
            approach.DownwindEnd.Lat, approach.DownwindEnd.Lon,
            patternAltitudeFt, perf.ApproachSpeedKts));
        legs.Add(new FlightPlanLeg(
            "BASE", FlightPlanLegType.Approach,
            approach.FinalIntercept.Lat, approach.FinalIntercept.Lon,
            destination.ElevationFt +
                ApproachProcedure.BaseAltitudeAglFt, 160));
        legs.Add(new FlightPlanLeg(
            "FINAL", FlightPlanLegType.Approach,
            arrivalRunway.ThresholdLatitude,
            arrivalRunway.ThresholdLongitude,
            destination.ElevationFt, perf.FinalApproachSpeedKts,
            FlyBy: false));

        var request = new FlightPlanRequest(
            origin, destination, departureRunway, arrivalRunway,
            CostIndex: summary.CostIndex > 0 ? summary.CostIndex : null);
        var approachDistance = legs
            .Where(l => l.Type == FlightPlanLegType.Approach)
            .Sum(_ => 0.0) + 14000;
        var ofp = DispatchPlanner.Build(
            request, legs,
            summary.InitialAltitudeFt > 0
                ? summary.InitialAltitudeFt
                : legs.Max(l => l.TargetAltitudeFt),
            approachDistance, isLocal: false);

        var missed = new List<FlightPlanLeg>();
        var map = approach.Offset(6000, 0);
        missed.Add(new FlightPlanLeg(
            "MAP01", FlightPlanLegType.MissedApproach, map.Lat, map.Lon,
            patternAltitudeFt, perf.ApproachSpeedKts));

        var totalDistance = 0.0;
        var (lat2, lon2) = (departureRunway.ThresholdLatitude,
                            departureRunway.ThresholdLongitude);
        foreach (var leg in legs)
        {
            totalDistance += FlightPlanGeo.DistanceMeters(
                lat2, lon2, leg.Latitude, leg.Longitude);
            (lat2, lon2) = (leg.Latitude, leg.Longitude);
        }

        return new FlightPlan(
            FlightPlanKind.AirportToAirport,
            origin, destination, departureRunway, arrivalRunway,
            legs, missed, ofp.InitialCruiseAltitudeFt, totalDistance,
            ofp.NavLog.Count > 0
                ? ofp.NavLog[ofp.NavLog.Count - 1].CumulativeTime
                : TimeSpan.Zero,
            new List<string>
            {
                "Imported from SimBrief OFP; navlog altitudes/speeds " +
                "as dispatched. Terrain (MORA) not checked."
            },
            ofp, summary.Sid, summary.Star);
    }

    private static JsonElement? Child(JsonElement? parent, string name) =>
        parent is { ValueKind: JsonValueKind.Object } element &&
        element.TryGetProperty(name, out var child)
            ? child
            : null;

    private static string? Text(JsonElement? parent, string name)
    {
        var child = Child(parent, name);
        return child switch
        {
            { ValueKind: JsonValueKind.String } s => s.GetString(),
            { ValueKind: JsonValueKind.Number } n => n.ToString(),
            _ => null
        };
    }

    /// SimBrief sends numbers as zero-padded strings ("0365", ".57").
    private static double Number(JsonElement? parent, string name)
    {
        var child = Child(parent, name);
        return child switch
        {
            { ValueKind: JsonValueKind.Number } n => n.GetDouble(),
            { ValueKind: JsonValueKind.String } s when
                double.TryParse(s.GetString(), NumberStyles.Any,
                                CultureInfo.InvariantCulture, out var value)
                => value,
            _ => 0
        };
    }
}
