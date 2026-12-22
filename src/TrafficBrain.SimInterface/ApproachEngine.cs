namespace TrafficBrain.SimInterface;

/// <summary>
/// Generic visual/ILS-style approach procedure built only from a runway
/// threshold and heading (both from MSFS Facility Data), so it works at
/// any airport without airport-specific charts. Known limits, by
/// design until a published approach is flown instead: the circuit is
/// always left-hand with fixed 3.2 km offset / 8.5 km final intercept /
/// 2,000 ft pattern for every type and airport, so terrain, parallel
/// runways and heavy turn radii are not accounted for here.
///
/// Geometry (metres in the runway frame, along = past the threshold in
/// the landing direction, cross = right of the centreline):
///   downwind entry  (+2500, -3200)  abeam the departure end, offset
///   downwind end    (-8500, -3200)  parallel, opposite direction
///   final intercept (-8500,     0)  base leg is perpendicular
///   threshold       (    0,     0)
///
/// Guidance is leg-based, not point-chasing: the aircraft steers to
/// intercept and follow each leg line with a cross-track correction,
/// and a leg is sequenced by fly-by anticipation (abeam the fix minus
/// turn anticipation), never by having to hit a small radius around
/// the fix. Point-chasing with a 300-400 m capture radius is what made
/// the aircraft orbit the base fix forever: at 160 kt and standard
/// rate the turn radius is about 1.6 km, so it could never get inside
/// the capture circle. The base-to-final turn starts one turn radius
/// before the centreline, so the arc rolls out on the localizer
/// instead of overshooting it.
/// </summary>
public sealed class ApproachProcedure
{
    public const double DownwindOffsetMeters = 3200.0;
    public const double FinalInterceptMeters = 8500.0;
    public const double DownwindEntryAlongMeters = 2500.0;
    public const double PatternAltitudeAglFt = 2000.0;
    public const double BaseAltitudeAglFt = 1700.0;

    // Fly-by anticipation: start the turn this far before the fix.
    public const double DownwindTurnAnticipationMeters = 1200.0;
    public const double BaseTurnAnticipationMeters = 1600.0;

    public double ThresholdLat { get; }
    public double ThresholdLon { get; }
    public double RunwayHeadingDeg { get; }

    public (double Lat, double Lon) DownwindEntry { get; }
    public (double Lat, double Lon) DownwindEnd { get; }
    public (double Lat, double Lon) FinalIntercept { get; }

    public ApproachProcedure(double thresholdLat, double thresholdLon,
                             double runwayHeadingDeg)
    {
        ThresholdLat = thresholdLat;
        ThresholdLon = thresholdLon;
        RunwayHeadingDeg = NormalizeHeading(runwayHeadingDeg);
        DownwindEntry = Offset(DownwindEntryAlongMeters, -DownwindOffsetMeters);
        DownwindEnd = Offset(-FinalInterceptMeters, -DownwindOffsetMeters);
        FinalIntercept = Offset(-FinalInterceptMeters, 0.0);
    }

    /// Point at (along, cross) metres in the runway frame.
    public (double Lat, double Lon) Offset(double alongMeters, double crossMeters)
    {
        var h = RunwayHeadingDeg * Math.PI / 180.0;
        var east = alongMeters * Math.Sin(h) + crossMeters * Math.Cos(h);
        var north = alongMeters * Math.Cos(h) - crossMeters * Math.Sin(h);
        return (ThresholdLat + north / 111320.0,
                ThresholdLon + east / (111320.0 *
                    Math.Cos(ThresholdLat * Math.PI / 180.0)));
    }

    /// Signed metres past the threshold along the runway axis
    /// (negative on final, before the threshold).
    public double AlongTrackMeters(double lat, double lon)
    {
        var (east, north) = ToLocalMeters(lat, lon);
        var h = RunwayHeadingDeg * Math.PI / 180.0;
        return east * Math.Sin(h) + north * Math.Cos(h);
    }

    /// Signed metres right of the extended centreline.
    public double CrossTrackMeters(double lat, double lon)
    {
        var (east, north) = ToLocalMeters(lat, lon);
        var h = RunwayHeadingDeg * Math.PI / 180.0;
        return east * Math.Cos(h) - north * Math.Sin(h);
    }

    /// Heading that intercepts and follows the leg from -> to, with the
    /// intercept angle capped so the aircraft converges smoothly
    /// instead of pointing straight at the fix.
    public double DesiredHeadingForLeg(
        double lat, double lon,
        (double Lat, double Lon) from, (double Lat, double Lon) to,
        double lookaheadMeters = 2000.0, double maxInterceptDeg = 35.0)
    {
        var (px, py) = ToLocalMeters(lat, lon);
        var (fx, fy) = ToLocalMeters(from.Lat, from.Lon);
        var (tx, ty) = ToLocalMeters(to.Lat, to.Lon);
        var legEast = tx - fx;
        var legNorth = ty - fy;
        var legLength = Math.Sqrt(legEast * legEast + legNorth * legNorth);
        if (legLength < 1.0) return RunwayHeadingDeg;
        var dirEast = legEast / legLength;
        var dirNorth = legNorth / legLength;

        // Right of the leg direction in east/north coordinates.
        var rightEast = dirNorth;
        var rightNorth = -dirEast;
        var crossRight = (px - fx) * rightEast + (py - fy) * rightNorth;

        var legHeading = Math.Atan2(dirEast, dirNorth) * 180.0 / Math.PI;
        var correction = Math.Clamp(
            Math.Atan2(crossRight, Math.Max(lookaheadMeters, 100.0)) *
            180.0 / Math.PI,
            -maxInterceptDeg, maxInterceptDeg);
        return NormalizeHeading(legHeading - correction);
    }

    /// Fly-by sequencing: true once the aircraft is abeam the fix
    /// minus turn anticipation, or already within capture distance.
    /// This is what stops the endless orbit around a fix the turn
    /// radius cannot reach.
    public bool ShouldSequenceLeg(
        double lat, double lon,
        (double Lat, double Lon) from, (double Lat, double Lon) to,
        double anticipationMeters)
    {
        var (px, py) = ToLocalMeters(lat, lon);
        var (fx, fy) = ToLocalMeters(from.Lat, from.Lon);
        var (tx, ty) = ToLocalMeters(to.Lat, to.Lon);
        var legEast = tx - fx;
        var legNorth = ty - fy;
        var legLength = Math.Sqrt(legEast * legEast + legNorth * legNorth);
        if (legLength < 1.0) return true;
        var alongLeg = ((px - fx) * legEast + (py - fy) * legNorth) / legLength;
        var distToFix = Math.Sqrt((px - tx) * (px - tx) + (py - ty) * (py - ty));
        return alongLeg >= legLength - anticipationMeters || distToFix < 1200.0;
    }

    private (double East, double North) ToLocalMeters(double lat, double lon)
    {
        var east = (lon - ThresholdLon) * 111320.0 *
                   Math.Cos(ThresholdLat * Math.PI / 180.0);
        var north = (lat - ThresholdLat) * 111320.0;
        return (east, north);
    }

    private static double NormalizeHeading(double heading)
    {
        heading %= 360.0;
        return heading < 0 ? heading + 360.0 : heading;
    }
}
