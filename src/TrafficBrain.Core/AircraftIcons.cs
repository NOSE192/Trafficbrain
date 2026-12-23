using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Shapes;

namespace TrafficBrain.Core;

/// Own top-down aircraft silhouettes (Test 135), drawn in code.
/// Geometry is built in real metres: width = wingspan, height =
/// length, origin at the datum (wing root, ~48% from the nose), so
/// rotation about the origin keeps the gear on the taxi centreline
/// and a 777 reads bigger than a 737 at the same zoom.
public enum AircraftSilhouette
{
    Heavy4, Heavy2, Medium2, RearEng, Turboprop, Bizjet, Ga
}

public static class AircraftIcons
{
    public static AircraftSilhouette Classify(
        string icaoType, string title, double wingspanM)
    {
        var t = (icaoType + " " + title).ToUpperInvariant();
        bool Has(params string[] keys)
        {
            foreach (var k in keys)
                if (t.Contains(k)) return true;
            return false;
        }
        if (Has("A380", "A388", "747", "B744", "B748", "A340", "A346",
                "A343", "AN124", "C-5", "C5 GALAXY", "C5M", "IL76"))
            return AircraftSilhouette.Heavy4;
        if (Has("CRJ", "ERJ", "E135", "E145", "MD8", "MD9", "B717",
                "DC9", "F70", "F100", "E170", "E175", "E190", "E195")
            && Has("CRJ", "ERJ", "E135", "E145", "MD8", "MD9",
                   "B717", "DC9"))
            return AircraftSilhouette.RearEng;
        if (Has("ATR", "AT4", "AT7", "DH8", "Q400", "DHC", "SF34",
                "JS41", "E120", "BE20", "PC12", "TBM"))
            return AircraftSilhouette.Turboprop;
        if (Has("C172", "C152", "C182", "PA28", "SR22", "DA40",
                "DA42", "BE58", "CESSNA 1", "PIPER"))
            return AircraftSilhouette.Ga;
        if (Has("CITATION", "C25", "C56", "C68", "C700", "LEAR",
                "LJ", "GULFSTREAM", "GLF", "GLEX", "CL30", "CL35",
                "CL60", "E50P", "E55P", "PHENOM", "HAWKER", "H25",
                "FA7X", "F900", "F2TH"))
            return AircraftSilhouette.Bizjet;
        if (Has("777", "B77", "787", "B78", "A330", "A33", "A350",
                "A35", "767", "B76", "MD11", "DC10", "L101"))
            return AircraftSilhouette.Heavy2;
        // Unknown type: fall back to size alone.
        return wingspanM switch
        {
            >= 65 => AircraftSilhouette.Heavy4,
            >= 45 => AircraftSilhouette.Heavy2,
            >= 20 => AircraftSilhouette.Medium2,
            >= 13 => AircraftSilhouette.Bizjet,
            _ => AircraftSilhouette.Ga
        };
    }

    /// Estimated real dimensions per silhouette (Test 139),
    /// for external traffic whose WING SPAN we do not request
    /// yet: a 777/A380 reads clearly bigger than a 737/CRJ.
    public static (double SpanM, double LengthM) Dimensions(
        AircraftSilhouette kind) => kind switch
    {
        AircraftSilhouette.Heavy4 => (65.0, 70.0),
        AircraftSilhouette.Heavy2 => (60.0, 63.0),
        AircraftSilhouette.Medium2 => (35.8, 37.6),
        AircraftSilhouette.RearEng => (28.0, 33.0),
        AircraftSilhouette.Turboprop => (27.0, 27.0),
        AircraftSilhouette.Bizjet => (18.0, 20.0),
        _ => (11.0, 8.5)
    };

    /// Path in world metres, nose up (-Y), datum at origin.
    /// Caller scales by max(1, minPixels/(span*pixelsPerMeter)) so
    /// the icon is true-scale when close and stays visible far out.
    public static Path Build(AircraftSilhouette kind,
        double wingspanM, double lengthM, Brush fill)
    {
        var s = Math.Max(6.0, wingspanM);
        var l = Math.Max(6.0, lengthM);
        // Fuselage half-width, wing root/tip chord positions as
        // fractions of length from the datum (nose -0.48, tail +0.52).
        var (fw, wingY, wingTipY, tailSpan, engines) = kind switch
        {
            AircraftSilhouette.Heavy4 => (0.085, -0.02, 0.16, 0.34, 4),
            AircraftSilhouette.Heavy2 => (0.075, -0.02, 0.15, 0.32, 2),
            AircraftSilhouette.Medium2 => (0.055, -0.01, 0.13, 0.30, 2),
            AircraftSilhouette.RearEng => (0.050, 0.02, 0.13, 0.28, 0),
            AircraftSilhouette.Turboprop => (0.055, -0.10, -0.04, 0.32, 2),
            AircraftSilhouette.Bizjet => (0.045, 0.08, 0.20, 0.30, 0),
            _ => (0.060, -0.12, -0.08, 0.34, 0)
        };
        double X(double f) => f * s;
        double Y(double f) => f * l;
        var pts = new[]
        {
            (0.0, -0.48), (fw * 0.8, -0.40), (fw, -0.18),
            (fw, wingY - 0.05),
            (0.50, wingTipY), (0.50, wingTipY + 0.045),
            (fw, wingY + 0.16), (fw * 0.85, 0.34),
            (tailSpan / 2, 0.46), (tailSpan / 2, 0.505),
            (fw * 0.55, 0.44), (fw * 0.45, 0.52),
            (-fw * 0.45, 0.52), (-fw * 0.55, 0.44),
            (-tailSpan / 2, 0.505), (-tailSpan / 2, 0.46),
            (-fw * 0.85, 0.34), (-fw, wingY + 0.16),
            (-0.50, wingTipY + 0.045), (-0.50, wingTipY),
            (-fw, wingY - 0.05), (-fw, -0.18),
            (-fw * 0.8, -0.40)
        };
        var fig = new PathFigure { IsClosed = true };
        fig.StartPoint = new Point(X(pts[0].Item1), Y(pts[0].Item2));
        for (var i = 1; i < pts.Length; i++)
            fig.Segments.Add(new LineSegment(
                new Point(X(pts[i].Item1), Y(pts[i].Item2)), true));
        var group = new GeometryGroup();
        group.Children.Add(new PathGeometry(new[] { fig }));
        // Engine nacelles under the wing (rear-eng/bizjet/GA: none
        // here; their tail-mounted look comes from the outline).
        var engineXs = engines switch
        {
            4 => new[] { -0.36, -0.17, 0.17, 0.36 },
            2 => new[] { -0.24, 0.24 },
            _ => Array.Empty<double>()
        };
        foreach (var ex in engineXs)
            group.Children.Add(new EllipseGeometry(
                new Point(X(ex), Y(wingY + 0.045 + Math.Abs(ex) * 0.28)),
                Math.Max(0.5, s * 0.028), Math.Max(0.8, l * 0.045)));
        if (kind is AircraftSilhouette.RearEng or
            AircraftSilhouette.Bizjet)
            foreach (var ex in new[] { -1.0, 1.0 })
                group.Children.Add(new EllipseGeometry(
                    new Point(X(ex * (fw + 0.025)), Y(0.36)),
                    Math.Max(0.4, s * 0.022), Math.Max(0.7, l * 0.05)));
        return new Path
        {
            Data = group,
            Fill = fill,
            Stroke = Brushes.Black,
            StrokeLineJoin = PenLineJoin.Round
        };
    }

    /// Place + rotate a silhouette at world (x,y); true scale in
    /// metres with a minimum on-screen size when zoomed out.
    public static void Place(Path icon, double x, double y,
        double headingDeg, double wingspanM, double pixelsPerMeter,
        double minPixels = 16.0)
    {
        // Audit 137: the old denominator clamp Max(1.0, span*ppm)
        // capped the scale at minPixels, so zoomed right out an
        // A320 drew ~3 px instead of the promised minimum.
        var ppm = Math.Max(0.0001, pixelsPerMeter);
        var scale = Math.Max(1.0,
            minPixels / (Math.Max(1.0, wingspanM) * ppm));
        var tg = new TransformGroup();
        tg.Children.Add(new ScaleTransform(scale, scale));
        tg.Children.Add(new RotateTransform(headingDeg));
        tg.Children.Add(new TranslateTransform(x, y));
        icon.RenderTransform = tg;
        icon.StrokeThickness = 1.2 / ppm / scale;
    }
}
