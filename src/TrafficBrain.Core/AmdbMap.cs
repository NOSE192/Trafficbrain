using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using Serilog;
using TrafficBrain.AirportData;
using TrafficBrain.SimInterface;

namespace TrafficBrain.Core;

// Test 135: AMDB-style airport map (the Navigraph look Jon liked),
// drawn only from MSFS Facility Data we already ingest, plus the
// topology layer the other AI proposed: virtual wait points where
// scenery forgot HOLD_SHORT, runway protection zones and apron /
// pushback zones. Satellite stays one tap away; route and marker
// colours are Jon's and do not change.
public partial class ProgramH4
{
    private sealed record AmdbRunway(
        string Primary, string Secondary,
        double CenterLat, double CenterLon,
        double Heading, double Length, double Width);
    private sealed record AmdbWaitPoint(
        string NodeId, double Lat, double Lon,
        double TaxiwayHeading, double Width, bool Virtual, bool Ils);
    private sealed record AmdbApronZone(
        Parking Stand, double CenterLat, double CenterLon,
        double Heading, double Radius);

    private static bool _amdbMode;
    private static bool _amdbBuilt;
    private static Canvas? _amdbLayer;
    private static Canvas? _satelliteRunwayLayer;
    // Audit 137: topology is rebuilt on the SimConnect pump
    // thread while the UI timer reads it. Build into locals and
    // swap the reference (volatile) instead of Clear/Add on a
    // shared list, which could throw "collection modified" in
    // UpdateAmdbZones exactly when a layout arrives.
    private static volatile List<AmdbRunway> _amdbRunways = new();
    private static volatile List<AmdbWaitPoint> _amdbWaitPoints = new();
    private static volatile List<AmdbApronZone> _amdbApronZones = new();
    private static readonly HashSet<string> _virtualWaitPointIds = new();
    private static volatile Dictionary<string, (bool Blocked, string Reason)>
        _runwayZoneState = new();

    private static readonly List<Path> _amdbCentreLines = new();
    private static readonly List<Path> _amdbParkingLines = new();
    private static readonly List<Line> _amdbParkingTeeLines = new();
    private static readonly List<(Polygon Shape, List<Point> Hull)>
        _amdbTerminalVisuals = new();
    private static readonly List<(TextBlock Text, double X, double Y)>
        _amdbTerminalLabels = new();
    private static readonly List<(Line Solid, Line Dashed, AmdbWaitPoint Point)>
        _amdbHoldVisuals = new();
    private static readonly List<(Border Box, TextBlock Text, double X, double Y)>
        _amdbTaxiLabels = new();
    private static readonly List<(TextBlock Text, double X, double Y)>
        _amdbParkingLabels = new();
    private static readonly List<(Polygon Poly, AmdbRunway Runway)>
        _amdbRunwayZones = new();
    private static readonly List<(Polygon Poly, AmdbApronZone Zone)>
        _amdbApronVisuals = new();
    private static readonly List<TextBlock> _amdbRunwayLabels = new();

    // Test 140: light AMDB chart palette (Navigraph look).
    // Only this layer: satellite mode keeps the dark shell.
    private static readonly SolidColorBrush AmdbGroundBg =
        new(Color.FromRgb(213, 217, 223)); // #D5D9DF
    private static readonly SolidColorBrush AmdbApronPavement =
        new(Color.FromRgb(184, 191, 199)); // #B8BFC7
    private static readonly SolidColorBrush AmdbPavementBorder =
        new(Color.FromRgb(123, 130, 140)); // #7B828C
    private static readonly SolidColorBrush AmdbPavement =
        new(Color.FromRgb(159, 166, 176)); // #9FA6B0
    private static readonly SolidColorBrush AmdbRunwayFill =
        new(Color.FromRgb(47, 51, 56));
    private static readonly SolidColorBrush AmdbYellow =
        new(Color.FromRgb(220, 165, 6)); // darker on light ground
    private static readonly SolidColorBrush AmdbHoldRed =
        new(Color.FromRgb(239, 68, 68));
    private static readonly SolidColorBrush AmdbZoneFreeFill =
        new(Color.FromArgb(10, 59, 130, 246));
    private static readonly SolidColorBrush AmdbZoneFreeStroke =
        new(Color.FromArgb(55, 59, 130, 246));
    private static readonly SolidColorBrush AmdbZoneBlockedFill =
        new(Color.FromArgb(46, 239, 68, 68));
    private static readonly SolidColorBrush AmdbZoneBlockedStroke =
        new(Color.FromArgb(150, 239, 68, 68));
    private static readonly SolidColorBrush AmdbApronFreeFill =
        new(Color.FromArgb(0, 0, 0, 0));
    private static readonly SolidColorBrush AmdbApronBusyFill =
        new(Color.FromArgb(42, 245, 158, 11));
    // Inferred terminal blocks, flat (Test 140 dropped the
    // fake 3D: modules behind gate rows read cleaner).
    private static readonly SolidColorBrush AmdbTerminalFill =
        new(Color.FromRgb(108, 114, 122)); // #6C727A
    private static readonly SolidColorBrush AmdbTerminalStroke =
        new(Color.FromRgb(75, 80, 88)); // #4B5058

    // ---- topology: built once per layout, before graph prepare ----

    private static void PrepareAmdbTopology(
        SimConnectClient.FacilityAirportLayout layout)
    {
        _virtualWaitPointIds.Clear();
        _amdbBuilt = false;
        var runways = new List<AmdbRunway>();
        foreach (var rwy in layout.Runways)
        {
            // Audit 137: 800 m hid real short runways in AMDB
            // mode (taxi pavement over a void). 300 m still
            // excludes helipad entries.
            if (rwy.LengthMeters < 300) continue;
            runways.Add(new AmdbRunway(
                rwy.PrimaryName, rwy.SecondaryName,
                rwy.CenterLatitude, rwy.CenterLongitude,
                rwy.Heading, rwy.LengthMeters,
                Math.Clamp(rwy.WidthMeters, 18, 80)));
        }
        _amdbRunways = runways;
        _amdbWaitPoints = new List<AmdbWaitPoint>();
        _amdbApronZones = new List<AmdbApronZone>();
        _runwayZoneState =
            new Dictionary<string, (bool Blocked, string Reason)>();
    }

    private static (double East, double North) LocalMeters(
        double lat, double lon) =>
        ((lon - _originLon) * 111320.0 *
            Math.Cos(_originLat * Math.PI / 180.0),
         (lat - _originLat) * 111320.0);

    private static (double Lat, double Lon) LatLonFromLocal(
        double east, double north) =>
        (_originLat + north / 111320.0,
         _originLon + east / (111320.0 *
            Math.Cos(_originLat * Math.PI / 180.0)));

    // Segment vs runway protection rectangle (runway + 45 m each
    // side, 60 m past each threshold). Returns the parameter
    // interval [t0,t1] of the segment inside the rectangle.
    private static bool SegmentInRunwayZone(
        double ax, double ay, double bx, double by, AmdbRunway rwy,
        out double t0, out double t1)
    {
        t0 = 0; t1 = 1;
        var (cx, cy) = LocalMeters(rwy.CenterLat, rwy.CenterLon);
        var h = rwy.Heading * Math.PI / 180.0;
        // Along / cross coordinates of both endpoints.
        double Along(double x, double y) =>
            (x - cx) * Math.Sin(h) + (y - cy) * Math.Cos(h);
        double Cross(double x, double y) =>
            (x - cx) * Math.Cos(h) - (y - cy) * Math.Sin(h);
        var halfLen = rwy.Length / 2.0 + 60.0;
        var halfWid = rwy.Width / 2.0 + 45.0;
        foreach (var (a, b, limit) in new[]
                 {
                     (Along(ax, ay), Along(bx, by), halfLen),
                     (Cross(ax, ay), Cross(bx, by), halfWid)
                 })
        {
            var d = b - a;
            if (Math.Abs(d) < 1e-9)
            {
                if (Math.Abs(a) > limit) return false;
                continue;
            }
            var ta = (-limit - a) / d;
            var tb = (limit - a) / d;
            if (ta > tb) (ta, tb) = (tb, ta);
            t0 = Math.Max(t0, ta);
            t1 = Math.Min(t1, tb);
            if (t0 > t1) return false;
        }
        return t1 > t0;
    }

    private static bool PointInRunwayZone(
        double lat, double lon, AmdbRunway rwy,
        double alongMargin = 60, double crossMargin = 45)
    {
        var (x, y) = LocalMeters(lat, lon);
        var (cx, cy) = LocalMeters(rwy.CenterLat, rwy.CenterLon);
        var h = rwy.Heading * Math.PI / 180.0;
        var along = (x - cx) * Math.Sin(h) + (y - cy) * Math.Cos(h);
        var cross = (x - cx) * Math.Cos(h) - (y - cy) * Math.Sin(h);
        return Math.Abs(along) <= rwy.Length / 2.0 + alongMargin &&
               Math.Abs(cross) <= rwy.Width / 2.0 + crossMargin;
    }

    // Payware scenery sometimes forgets HOLD_SHORT on a runway
    // entry/crossing. Where a taxi edge crosses a protection zone
    // with no marked hold nearby, insert a virtual wait point on
    // the zone boundary and split the edge, so departure holding
    // selection and the AMDB drawing both see it. Marked holds
    // always win; nothing is inserted near one.
    private static int InsertVirtualWaitPoints(
        Dictionary<string, TaxiNode> nodes, List<TaxiEdge> edges)
    {
        if (_amdbRunways.Count == 0) return 0;
        var markedHolds = nodes.Values
            .Where(n => n.NodeType is "HSND" or "IHSND")
            .Select(n => LocalMeters(n.Latitude, n.Longitude))
            .ToList();
        var inserted = new List<(double X, double Y)>();
        var result = new List<TaxiEdge>(edges.Count);
        var counter = 0;

        foreach (var edge in edges)
        {
            if (edge.PathType is not ("TAXI" or "PATH") ||
                !nodes.TryGetValue(edge.FromNodeId, out var a) ||
                !nodes.TryGetValue(edge.ToNodeId, out var b) ||
                a.NodeType is "HSND" or "IHSND" ||
                b.NodeType is "HSND" or "IHSND")
            {
                result.Add(edge);
                continue;
            }
            var (ax, ay) = LocalMeters(a.Latitude, a.Longitude);
            var (bx, by) = LocalMeters(b.Latitude, b.Longitude);
            var segLen = Math.Sqrt((bx - ax) * (bx - ax) +
                                   (by - ay) * (by - ay));
            if (segLen < 25)
            {
                result.Add(edge);
                continue;
            }
            var cuts = new SortedSet<double>();
            foreach (var rwy in _amdbRunways)
            {
                if (!SegmentInRunwayZone(ax, ay, bx, by, rwy,
                        out var t0, out var t1))
                    continue;
                foreach (var t in new[] { t0, t1 })
                {
                    if (t < 0.03 || t > 0.97) continue;
                    var px = ax + (bx - ax) * t;
                    var py = ay + (by - ay) * t;
                    // A marked hold on this entry already does
                    // the job; a virtual one would duplicate it.
                    if (markedHolds.Any(m =>
                            (m.East - px) * (m.East - px) +
                            (m.North - py) * (m.North - py) < 80 * 80))
                        continue;
                    if (inserted.Any(m =>
                            (m.X - px) * (m.X - px) +
                            (m.Y - py) * (m.Y - py) < 25 * 25))
                        continue;
                    cuts.Add(t);
                }
            }
            if (cuts.Count == 0)
            {
                result.Add(edge);
                continue;
            }
            var spacedCuts = new List<double>();
            foreach (var t in cuts)
                if (spacedCuts.Count == 0 ||
                    (t - spacedCuts[^1]) * segLen > 20)
                    spacedCuts.Add(t);
            var prevId = edge.FromNodeId;
            var prevT = 0.0;
            foreach (var t in spacedCuts)
            {
                var px = ax + (bx - ax) * t;
                var py = ay + (by - ay) * t;
                var (lat, lon) = LatLonFromLocal(px, py);
                var id = $"VHS{++counter}";
                nodes[id] = new TaxiNode
                {
                    NodeId = id, Latitude = lat, Longitude = lon,
                    NodeType = "HSND"
                };
                _virtualWaitPointIds.Add(id);
                inserted.Add((px, py));
                result.Add(new TaxiEdge
                {
                    FromNodeId = prevId, ToNodeId = id,
                    Distance = segLen * (t - prevT),
                    PathType = edge.PathType, Width = edge.Width,
                    Name = edge.Name
                });
                prevId = id;
                prevT = t;
            }
            result.Add(new TaxiEdge
            {
                FromNodeId = prevId, ToNodeId = edge.ToNodeId,
                Distance = segLen * (1.0 - prevT),
                PathType = edge.PathType, Width = edge.Width,
                Name = edge.Name
            });
        }
        edges.Clear();
        edges.AddRange(result);
        if (counter > 0)
            Log.Information(
                "🗺 AMDB topology: {Count} virtual wait points " +
                "inserted where scenery has no HOLD_SHORT",
                counter);
        return counter;
    }

    private static void BuildAmdbZonesAndWaitPoints(
        Dictionary<string, TaxiNode> nodes, List<TaxiEdge> edges,
        List<Parking> parkings)
    {
        var waitPoints = new List<AmdbWaitPoint>();
        foreach (var node in nodes.Values
                     .Where(n => n.NodeType is "HSND" or "IHSND"))
        {
            // Orientation from the longest incident taxi edge.
            TaxiEdge? best = null;
            TaxiNode? other = null;
            foreach (var e in edges)
            {
                string? otherId = e.FromNodeId == node.NodeId
                    ? e.ToNodeId
                    : e.ToNodeId == node.NodeId ? e.FromNodeId : null;
                if (otherId == null ||
                    !nodes.TryGetValue(otherId, out var o)) continue;
                if (best == null || e.Distance > best.Distance)
                {
                    best = e;
                    other = o;
                }
            }
            var heading = other == null ? 0
                : Bearing(node.Latitude, node.Longitude,
                          other.Latitude, other.Longitude);
            waitPoints.Add(new AmdbWaitPoint(
                node.NodeId, node.Latitude, node.Longitude, heading,
                Math.Clamp(best?.Width ?? 23, 12, 38),
                _virtualWaitPointIds.Contains(node.NodeId),
                node.NodeType == "IHSND"));
        }
        var apronZones = new List<AmdbApronZone>();
        foreach (var stand in parkings)
            apronZones.Add(new AmdbApronZone(
                stand, stand.Latitude, stand.Longitude,
                stand.Heading, Math.Clamp(stand.Radius ?? 25, 10, 60)));
        Log.Information(
            "🗺 AMDB topology: {Runways} runway protection zones, " +
            "{Waits} wait points ({Virtual} virtual), {Aprons} " +
            "apron/pushback zones",
            _amdbRunways.Count, waitPoints.Count,
            _virtualWaitPointIds.Count, apronZones.Count);
        _amdbWaitPoints = waitPoints;
        _amdbApronZones = apronZones;
    }

    // ---- zone state (logic, also drives the drawing) ----

    private static bool InApproachCorridor(
        double lat, double lon, AmdbRunway rwy)
    {
        // Within 3 NM of either threshold, roughly on the axis.
        var (x, y) = LocalMeters(lat, lon);
        var (cx, cy) = LocalMeters(rwy.CenterLat, rwy.CenterLon);
        var h = rwy.Heading * Math.PI / 180.0;
        var along = (x - cx) * Math.Sin(h) + (y - cy) * Math.Cos(h);
        var cross = (x - cx) * Math.Cos(h) - (y - cy) * Math.Sin(h);
        return Math.Abs(cross) < 350 &&
               Math.Abs(along) < rwy.Length / 2.0 + 5556 &&
               Math.Abs(along) > rwy.Length / 2.0 - 200;
    }

    private static void UpdateAmdbZones()
    {
        var runways = _amdbRunways;
        var zoneState = _runwayZoneState;
        foreach (var rwy in runways)
        {
            var key = $"{rwy.Primary}/{rwy.Secondary}";
            var blocked = false;
            var reason = "";
            foreach (var m in _fleet)
            {
                var pos = m.GetPosition();
                if (pos.Lat == 0 && pos.Lon == 0) continue;
                var state = m.GetState();
                if ((state is AircraftManager.AircraftState.LineUp or
                        AircraftManager.AircraftState.TakingOff or
                        AircraftManager.AircraftState.Takeoff or
                        AircraftManager.AircraftState.Rollout or
                        AircraftManager.AircraftState.RunwayExit or
                        AircraftManager.AircraftState.Landing or
                        AircraftManager.AircraftState.RejectedTakeoff or
                        AircraftManager.AircraftState.TaxiOut or
                        AircraftManager.AircraftState.TaxiIn) &&
                    PointInRunwayZone(pos.Lat, pos.Lon, rwy))
                {
                    blocked = true;
                    reason = $"{m.Callsign} {state}";
                    break;
                }
                if ((state is AircraftManager.AircraftState.FinalApproach or
                        AircraftManager.AircraftState.Final or
                        AircraftManager.AircraftState.Base) &&
                    InApproachCorridor(pos.Lat, pos.Lon, rwy))
                {
                    blocked = true;
                    reason = $"{m.Callsign} en final <3 NM";
                    break;
                }
            }
            if (!blocked && _userPosition.HasValue &&
                PointInRunwayZone(_userPosition.Value.Lat,
                                  _userPosition.Value.Lon, rwy))
            {
                blocked = true;
                reason = "tu avión en pista";
            }
            if (!blocked)
            {
                List<(SimConnectClient.SimTrafficInfo Info, DateTime Seen)> traffic;
                lock (_simTraffic) traffic = _simTraffic.Values.ToList();
                foreach (var t in traffic)
                {
                    if ((DateTime.UtcNow - t.Seen).TotalSeconds > 10)
                        continue;
                    if (t.Info.OnGround &&
                        PointInRunwayZone(t.Info.Latitude,
                                          t.Info.Longitude, rwy))
                    {
                        blocked = true;
                        reason = "tráfico del sim en pista";
                        break;
                    }
                    if (!t.Info.OnGround &&
                        t.Info.AltitudeFt < _groundAltitudeFt + 3500 &&
                        InApproachCorridor(t.Info.Latitude,
                                           t.Info.Longitude, rwy))
                    {
                        blocked = true;
                        reason = "tráfico del sim en final <3 NM";
                        break;
                    }
                }
            }
            var previous = zoneState.GetValueOrDefault(key);
            if (previous.Blocked != blocked)
                Log.Information(
                    "🗺 Zona pista {Runway}: {State}{Reason}", key,
                    blocked ? "BLOQUEADA" : "libre",
                    blocked ? $" ({reason})" : "");
            zoneState[key] = (blocked, reason);
        }

        // Audit 137: zone logic/log above stays live in satellite
        // mode, but repainting hundreds of invisible AMDB brushes
        // twice a second does not.
        if (!_amdbBuilt || !_amdbMode) return;
        foreach (var (poly, rwy) in _amdbRunwayZones)
        {
            var blocked = zoneState
                .GetValueOrDefault($"{rwy.Primary}/{rwy.Secondary}")
                .Blocked;
            poly.Fill = blocked
                ? AmdbZoneBlockedFill : AmdbZoneFreeFill;
            poly.Stroke = blocked
                ? AmdbZoneBlockedStroke : AmdbZoneFreeStroke;
        }
        foreach (var (solid, dashed, point) in _amdbHoldVisuals)
        {
            var waiting = _fleet.Any(m =>
            {
                if (m.GetState() !=
                    AircraftManager.AircraftState.HoldingShort)
                    return false;
                var pos = m.GetPosition();
                return PreparedTaxiGraph.DistanceMeters(
                    pos.Lat, pos.Lon, point.Lat, point.Lon) < 45;
            });
            var runwayBlocked = runways.Any(r =>
                PointInRunwayZone(point.Lat, point.Lon, r,
                                  alongMargin: 400, crossMargin: 160) &&
                zoneState
                    .GetValueOrDefault($"{r.Primary}/{r.Secondary}")
                    .Blocked);
            var brush = waiting || runwayBlocked
                ? AmdbHoldRed : AmdbYellow;
            solid.Stroke = brush;
            dashed.Stroke = brush;
        }
        foreach (var (poly, zone) in _amdbApronVisuals)
        {
            var occupied =
                _occupiedParkingIds.Contains(zone.Stand.ParkingId) ||
                _fleet.Any(m =>
                {
                    if (m.GetState() is not
                        (AircraftManager.AircraftState.Parked or
                         AircraftManager.AircraftState.TaxiOut or
                         AircraftManager.AircraftState.TaxiIn or
                         AircraftManager.AircraftState.AwaitingStand or
                         AircraftManager.AircraftState.Complete))
                        return false;
                    var pos = m.GetPosition();
                    return PreparedTaxiGraph.DistanceMeters(
                        pos.Lat, pos.Lon,
                        zone.CenterLat, zone.CenterLon) <
                        zone.Radius + 20;
                });
            poly.Fill = occupied
                ? AmdbApronBusyFill : AmdbApronFreeFill;
        }
    }

    // ---- drawing ----

    private static Point CanvasPoint(double east, double north) =>
        new(east, -north);

    private static Polygon ZonePolygon(
        double centerLat, double centerLon, double heading,
        double length, double width, Brush fill, Brush stroke)
    {
        var (cx, cy) = LocalMeters(centerLat, centerLon);
        var h = heading * Math.PI / 180.0;
        var along = (X: Math.Sin(h), Y: Math.Cos(h));
        var cross = (X: Math.Cos(h), Y: -Math.Sin(h));
        var points = new PointCollection();
        foreach (var (sa, sc) in new[]
                 { (-1, -1), (1, -1), (1, 1), (-1, 1) })
            points.Add(CanvasPoint(
                cx + along.X * sa * length / 2 + cross.X * sc * width / 2,
                cy + along.Y * sa * length / 2 + cross.Y * sc * width / 2));
        return new Polygon
        {
            Points = points, Fill = fill, Stroke = stroke,
            StrokeThickness = 1, IsHitTestVisible = false
        };
    }

    private static void SetAmdbMode(bool on)
    {
        _amdbMode = on;
        if (_tileLayer != null)
            _tileLayer.Visibility = on
                ? Visibility.Collapsed : Visibility.Visible;
        if (_satelliteRunwayLayer != null)
            _satelliteRunwayLayer.Visibility = on
                ? Visibility.Collapsed : Visibility.Visible;
        if (_amdbLayer != null)
        {
            if (on && !_amdbBuilt) BuildAmdbLayer();
            _amdbLayer.Visibility = on
                ? Visibility.Visible : Visibility.Collapsed;
        }
        if (on) UpdateAmdbZones();
        RefreshStrokeThicknesses();
        Log.Information("🗺 Mapa {Mode}", on ? "AMDB" : "satélite");
    }


    // Test 139: chain connected edges into continuous
    // PolyLineSegment ribbons. The old one-figure-per-edge plus
    // an EllipseGeometry disc at every node stacked round caps
    // and discs every few metres on curves ("orugas"). Round
    // joins on a continuous polyline smooth junctions without
    // discs; nodeDiscs kept in the signature for call sites.
    private static void AddSmoothEdges(
        IEnumerable<TaxiEdge> edges, Func<TaxiEdge, Brush> brushOf,
        Func<TaxiEdge, double> widthOf, bool nodeDiscs,
        List<Path>? collect = null)
    {
        if (_amdbLayer == null || _taxiNodes == null) return;
        _ = nodeDiscs;
        var groups = new Dictionary<(Brush, double), List<TaxiEdge>>();
        foreach (var edge in edges)
        {
            if (!_taxiNodes.ContainsKey(edge.FromNodeId) ||
                !_taxiNodes.ContainsKey(edge.ToNodeId))
                continue;
            var brush = brushOf(edge);
            var width = Math.Round(widthOf(edge) * 2) / 2.0;
            var key = (brush, width);
            if (!groups.TryGetValue(key, out var list))
                groups[key] = list = new List<TaxiEdge>();
            list.Add(edge);
        }
        foreach (var ((brush, width), edgeList) in groups)
        {
            var adj = new Dictionary<string, List<int>>();
            for (var i = 0; i < edgeList.Count; i++)
            {
                foreach (var id in new[] { edgeList[i].FromNodeId,
                                           edgeList[i].ToNodeId })
                {
                    if (!adj.TryGetValue(id, out var inc))
                        adj[id] = inc = new List<int>();
                    inc.Add(i);
                }
            }
            var used = new bool[edgeList.Count];
            var geo = new PathGeometry();
            for (var i = 0; i < edgeList.Count; i++)
            {
                if (used[i]) continue;
                used[i] = true;
                var chain = new List<string>
                    { edgeList[i].FromNodeId, edgeList[i].ToNodeId };
                // Extend at both ends over unused edges. At a
                // junction the chain may turn onto any branch;
                // every segment is still a real edge, and the
                // remaining branches start their own figures.
                while (adj.TryGetValue(chain[^1], out var inc))
                {
                    var next = inc.FirstOrDefault(idx => !used[idx], -1);
                    if (next < 0) break;
                    used[next] = true;
                    var e = edgeList[next];
                    chain.Add(e.FromNodeId == chain[^1]
                        ? e.ToNodeId : e.FromNodeId);
                }
                while (adj.TryGetValue(chain[0], out var inc))
                {
                    var prev = inc.FirstOrDefault(idx => !used[idx], -1);
                    if (prev < 0) break;
                    used[prev] = true;
                    var e = edgeList[prev];
                    chain.Insert(0, e.FromNodeId == chain[0]
                        ? e.ToNodeId : e.FromNodeId);
                }
                var pts = chain.Select(id =>
                {
                    var n = _taxiNodes[id];
                    var (x, y) = ToWorldMeters(n.Latitude, n.Longitude);
                    return new Point(x, y);
                }).ToList();
                if (pts.Count < 2) continue;
                var fig = new PathFigure
                    { StartPoint = pts[0], IsClosed = false };
                fig.Segments.Add(new PolyLineSegment(pts.Skip(1), true));
                geo.Figures.Add(fig);
            }
            geo.Freeze();
            var path = new Path
            {
                Data = geo, Stroke = brush, StrokeThickness = width,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
                IsHitTestVisible = false
            };
            collect?.Add(path);
            _amdbLayer.Children.Add(path);
        }
    }

    private static List<Point> ConvexHull(List<Point> points)
    {
        var pts = points.Distinct()
            .OrderBy(p => p.X).ThenBy(p => p.Y).ToList();
        if (pts.Count < 3) return pts;
        double Cross(Point o, Point a, Point b) =>
            (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);
        var hull = new List<Point>();
        foreach (var pt in pts.Concat(pts.AsEnumerable().Reverse()))
        {
            while (hull.Count >= 2 &&
                   Cross(hull[^2], hull[^1], pt) <= 0)
                hull.RemoveAt(hull.Count - 1);
            hull.Add(pt);
        }
        hull.RemoveAt(hull.Count - 1);
        return hull;
    }

    // Clusters of points within linkMeters of each other
    // (single-linkage), keeping only clusters of minCount+.
    private static List<List<Point>> ClusterPoints(
        List<Point> points, double linkMeters, int minCount)
    {
        var parent = Enumerable.Range(0, points.Count).ToArray();
        int Find(int i) => parent[i] == i ? i : parent[i] = Find(parent[i]);
        for (var i = 0; i < points.Count; i++)
            for (var j = i + 1; j < points.Count; j++)
            {
                var dx = points[i].X - points[j].X;
                var dy = points[i].Y - points[j].Y;
                if (dx * dx + dy * dy <= linkMeters * linkMeters)
                    parent[Find(i)] = Find(j);
            }
        return points.Select((pt, i) => (pt, Root: Find(i)))
            .GroupBy(t => t.Root)
            .Select(g => g.Select(t => t.pt).ToList())
            .Where(c => c.Count >= minCount).ToList();
    }

    // Rounded blob over a point cluster: hull polygon stroked
    // thick with round joins in its own fill colour, which
    // expands and softens the outline in one step.
    private static Polygon? ClusterBlob(
        List<Point> cluster, double expandMeters,
        Brush fill, Brush? stroke = null)
    {
        var hull = ConvexHull(cluster);
        if (hull.Count < 3) return null;
        return new Polygon
        {
            Points = new PointCollection(hull),
            Fill = fill, Stroke = stroke ?? fill,
            StrokeThickness = expandMeters * 2,
            StrokeLineJoin = PenLineJoin.Round,
            IsHitTestVisible = false
        };
    }

    // Apron areas + terminal blocks, inferred: Facility Data
    // gives parkings, not buildings. Apron = blue-grey blob over
    // each parking cluster. Terminal = dark block behind the
    // nose of clustered gates (jetway/gate types), where the
    // building stands in the photo; open ramp clusters get
    // apron only. Inference, labelled as such in the log.
    private static void BuildInferredApronsAndTerminals()
    {
        if (_amdbLayer == null || _parkings == null) return;
        var all = _parkings.Select(st =>
        {
            var (x, y) = ToWorldMeters(st.Latitude, st.Longitude);
            return new Point(x, y);
        }).ToList();
        var aprons = 0;
        foreach (var cluster in ClusterPoints(all, 160, 3))
        {
            // Two blobs: border-grey at 33 m under apron at
            // 32 m. A single stroked hull would paint the rim
            // colour 32 m inside too (WPF strokes are centred).
            var rim = ClusterBlob(cluster, 33, AmdbPavementBorder);
            var blob = ClusterBlob(cluster, 32, AmdbApronPavement);
            if (rim == null || blob == null) continue;
            _amdbLayer.Children.Add(rim);
            _amdbLayer.Children.Add(blob);
            aprons++;
        }
        // Four footprint points behind each gate nose so the
        // hull has building depth, clustered at 75 m so each
        // pier/satellite keeps its own module instead of one
        // giant hull over every gate (Test 140).
        var gateFootprints = new List<Point>();
        foreach (var st in _parkings.Where(st => st.HasJetway ||
                         (st.Type?.StartsWith("G") ?? false)))
        {
            var (x, y) = ToWorldMeters(st.Latitude, st.Longitude);
            var h = st.Heading * Math.PI / 180.0;
            var reach = Math.Clamp(st.Radius ?? 25, 15, 40) + 14;
            const double depth = 26.0;
            const double side = 14.0;
            // Canvas Y is -north: nose (sin h, cos h) east/north
            // becomes (sin h, -cos h); right vector (cos h, sin h).
            var fx = Math.Sin(h);
            var fy = -Math.Cos(h);
            var rx = Math.Cos(h);
            var ry = Math.Sin(h);
            foreach (var (alongM, sideM) in new[]
                     { (reach, -side), (reach, side),
                       (reach + depth, -side), (reach + depth, side) })
                gateFootprints.Add(new Point(
                    x + fx * alongM + rx * sideM,
                    y + fy * alongM + ry * sideM));
        }
        var terminals = 0;
        foreach (var cluster in ClusterPoints(gateFootprints, 75, 8))
        {
            var hull = ConvexHull(cluster);
            if (hull.Count < 3) continue;
            var shape = new Polygon
            {
                Points = new PointCollection(hull),
                Fill = AmdbTerminalFill, Stroke = AmdbTerminalStroke,
                StrokeThickness = 1.5,
                StrokeLineJoin = PenLineJoin.Miter,
                IsHitTestVisible = false
            };
            _amdbLayer.Children.Add(shape);
            _amdbTerminalVisuals.Add((shape, hull));
            terminals++;
            if (cluster.Count >= 24)
            {
                var cx = cluster.Average(pt => pt.X);
                var cy = cluster.Average(pt => pt.Y);
                var label = new TextBlock
                {
                    Text = "Terminal",
                    Foreground = new SolidColorBrush(
                        Color.FromRgb(235, 238, 242)),
                    FontWeight = FontWeights.SemiBold,
                    IsHitTestVisible = false
                };
                _amdbTerminalLabels.Add((label, cx, cy));
                _amdbLayer.Children.Add(label);
            }
        }
        Log.Information(
            "🗺 AMDB: {Aprons} apron areas, {Terminals} terminal " +
            "blocks inferred from gate clusters (Facility Data " +
            "has no buildings)", aprons, terminals);
    }

    private static void BuildAmdbLayer()
    {
        if (_amdbLayer == null || _amdbBuilt) return;
        _amdbBuilt = true;
        _amdbLayer.Children.Clear();
        _amdbCentreLines.Clear();
        _amdbParkingLines.Clear();
        _amdbParkingTeeLines.Clear();
        _amdbTerminalVisuals.Clear();
        _amdbHoldVisuals.Clear();
        _amdbTaxiLabels.Clear();
        _amdbParkingLabels.Clear();
        _amdbRunwayZones.Clear();
        _amdbApronVisuals.Clear();
        _amdbRunwayLabels.Clear();
        _amdbTerminalLabels.Clear();

        // Antialiasing on, no pixel snapping: the smoothed
        // Navigraph look Jon asked for, not aliased sticks.
        RenderOptions.SetEdgeMode(_amdbLayer, EdgeMode.Unspecified);
        _amdbLayer.SnapsToDevicePixels = false;
        _amdbLayer.UseLayoutRounding = false;
        TextOptions.SetTextFormattingMode(
            _amdbLayer, TextFormattingMode.Ideal);

        // Light chart ground, AMDB layer only: islands between
        // taxiways read as relief instead of black holes.
        var ground = new Rectangle
        {
            Width = 60000, Height = 60000, Fill = AmdbGroundBg,
            IsHitTestVisible = false
        };
        Canvas.SetLeft(ground, -30000);
        Canvas.SetTop(ground, -30000);
        _amdbLayer.Children.Add(ground);

        // Apron areas + inferred terminal blocks first, then
        // apron/pushback zones over them.
        BuildInferredApronsAndTerminals();
        foreach (var zone in _amdbApronZones.ToList())
        {
            var (bx, by) = LocalMeters(zone.CenterLat, zone.CenterLon);
            var h = zone.Heading * Math.PI / 180.0;
            var backLatLon = LatLonFromLocal(
                bx - Math.Sin(h) * zone.Radius * 0.8,
                by - Math.Cos(h) * zone.Radius * 0.8);
            var poly = ZonePolygon(
                backLatLon.Lat, backLatLon.Lon, zone.Heading,
                zone.Radius * 2.4, Math.Min(zone.Radius * 2, 75),
                AmdbApronFreeFill,
                new SolidColorBrush(Color.FromArgb(70, 123, 130, 140)));
            poly.StrokeLineJoin = PenLineJoin.Round;
            _amdbApronVisuals.Add((poly, zone));
            _amdbLayer.Children.Add(poly);
        }

        // Layer order Jon asked for (Test 141): grey taxiway
        // pavement/border first, runway slab + markings over it,
        // then the yellow centrelines continuous over the runway.
        // Taxiway ribbons at real width, capped at 18 m (139);
        // PARKING edges get no pavement, only yellow lead-in.
        if (_taxiEdges != null)
        {
            // Darker rim under the asphalt: island relief.
            AddSmoothEdges(
                _taxiEdges.Where(e => e.PathType is "TAXI" or "PATH"),
                _ => AmdbPavementBorder,
                e => Math.Clamp(e.Width, 7.5, 18.0) + 2.5,
                nodeDiscs: false);
            AddSmoothEdges(
                _taxiEdges.Where(e => e.PathType is "TAXI" or "PATH"),
                _ => AmdbPavement,
                e => Math.Clamp(e.Width, 7.5, 18.0),
                nodeDiscs: false);
        }

        // Runway pavement + markings over the grey taxiways.
        foreach (var rwy in _amdbRunways)
        {
            var slab = ZonePolygon(
                rwy.CenterLat, rwy.CenterLon, rwy.Heading,
                rwy.Length, rwy.Width, AmdbRunwayFill, AmdbRunwayFill);
            slab.StrokeThickness = 3;
            slab.StrokeLineJoin = PenLineJoin.Round;
            _amdbLayer.Children.Add(slab);
            var (cx, cy) = LocalMeters(rwy.CenterLat, rwy.CenterLon);
            var h = rwy.Heading * Math.PI / 180.0;
            var along = (X: Math.Sin(h), Y: Math.Cos(h));
            var cross = (X: Math.Cos(h), Y: -Math.Sin(h));
            var centre = new Line
            {
                X1 = cx - along.X * rwy.Length / 2,
                Y1 = -(cy - along.Y * rwy.Length / 2),
                X2 = cx + along.X * rwy.Length / 2,
                Y2 = -(cy + along.Y * rwy.Length / 2),
                Stroke = Brushes.White, StrokeThickness = 0.9,
                StrokeDashArray = new DoubleCollection { 33, 22 },
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                IsHitTestVisible = false
            };
            _amdbLayer.Children.Add(centre);
            // White edge stripes (Test 140).
            foreach (var side in new[] { -1.0, 1.0 })
            {
                var edgeOff = side * (rwy.Width / 2.0 - 1.5);
                _amdbLayer.Children.Add(new Line
                {
                    X1 = cx - along.X * rwy.Length / 2 + cross.X * edgeOff,
                    Y1 = -(cy - along.Y * rwy.Length / 2 + cross.Y * edgeOff),
                    X2 = cx + along.X * rwy.Length / 2 + cross.X * edgeOff,
                    Y2 = -(cy + along.Y * rwy.Length / 2 + cross.Y * edgeOff),
                    Stroke = Brushes.White, StrokeThickness = 0.9,
                    IsHitTestVisible = false
                });
            }
            foreach (var (sign, name) in new[]
                     { (-1, rwy.Primary), (1, rwy.Secondary) })
            {
                var tx = cx + along.X * sign * (rwy.Length / 2 - 30);
                var ty = cy + along.Y * sign * (rwy.Length / 2 - 30);
                for (var i = 0; i < 8; i++)
                {
                    var off = (i - 3.5) * rwy.Width / 9.0;
                    _amdbLayer.Children.Add(new Line
                    {
                        X1 = tx + cross.X * off -
                             along.X * sign * 18,
                        Y1 = -(ty + cross.Y * off -
                               along.Y * sign * 18),
                        X2 = tx + cross.X * off +
                             along.X * sign * 18,
                        Y2 = -(ty + cross.Y * off +
                               along.Y * sign * 18),
                        Stroke = Brushes.White, StrokeThickness = 1.8,
                        StrokeStartLineCap = PenLineCap.Round,
                        StrokeEndLineCap = PenLineCap.Round,
                        IsHitTestVisible = false
                    });
                }
                // Aiming point blocks at 300 m, TDZ bars at
                // 150/450 m from this threshold (Test 140).
                if (rwy.Length > 1400)
                {
                    void Marking(double fromThreshold, double halfLen,
                                 double off, double thickness)
                    {
                        var mx = cx + along.X * sign *
                            (rwy.Length / 2.0 - fromThreshold);
                        var my = cy + along.Y * sign *
                            (rwy.Length / 2.0 - fromThreshold);
                        _amdbLayer!.Children.Add(new Line
                        {
                            X1 = mx + cross.X * off - along.X * halfLen,
                            Y1 = -(my + cross.Y * off - along.Y * halfLen),
                            X2 = mx + cross.X * off + along.X * halfLen,
                            Y2 = -(my + cross.Y * off + along.Y * halfLen),
                            Stroke = Brushes.White,
                            StrokeThickness = thickness,
                            IsHitTestVisible = false
                        });
                    }
                    foreach (var side in new[] { -1.0, 1.0 })
                    {
                        Marking(300, 22, side * rwy.Width * 0.22, 5.5);
                        foreach (var tdzM in new[] { 150.0, 450.0 })
                            for (var b = 0; b < 2; b++)
                                Marking(tdzM, 11,
                                    side * (rwy.Width * 0.18 + b * 2.5),
                                    1.6);
                    }
                }
                var lx = cx + along.X * sign * (rwy.Length / 2 - 95);
                var ly = cy + along.Y * sign * (rwy.Length / 2 - 95);
                var label = new TextBlock
                {
                    Text = name, Foreground = Brushes.White,
                    FontWeight = FontWeights.Bold,
                    Tag = (lx, -ly), IsHitTestVisible = false
                };
                _amdbRunwayLabels.Add(label);
                _amdbLayer.Children.Add(label);
            }
        }
        foreach (var rwy in _amdbRunways)
        {
            var zone = ZonePolygon(
                rwy.CenterLat, rwy.CenterLon, rwy.Heading,
                rwy.Length + 120, rwy.Width + 90,
                AmdbZoneFreeFill, AmdbZoneFreeStroke);
            zone.StrokeLineJoin = PenLineJoin.Round;
            _amdbRunwayZones.Add((zone, rwy));
            _amdbLayer.Children.Add(zone);
        }

        // Yellow lines last over the runway slab: parking lead-ins
        // and the continuous taxiway centreline, crossings included.
        if (_taxiEdges != null)
        {
            AddSmoothEdges(
                _taxiEdges.Where(e => e.PathType == "PARKING"),
                _ => AmdbYellow, _ => 0.3,
                nodeDiscs: false, collect: _amdbParkingLines);
            // One continuous yellow centreline over everything,
            // runway crossings included.
            AddSmoothEdges(
                _taxiEdges.Where(e =>
                    e.PathType is "TAXI" or "PATH"),
                _ => AmdbYellow, _ => 0.45,
                nodeDiscs: true, collect: _amdbCentreLines);
        }

        // Hold-short double lines across the taxiway.
        foreach (var point in _amdbWaitPoints.ToList())
        {
            var (x, y) = LocalMeters(point.Lat, point.Lon);
            var h = point.TaxiwayHeading * Math.PI / 180.0;
            var along = (X: Math.Sin(h), Y: Math.Cos(h));
            var cross = (X: Math.Cos(h), Y: -Math.Sin(h));
            var half = point.Width / 2.0;
            Line Bar(double offset, bool dashed)
            {
                var bx = x + along.X * offset;
                var by = y + along.Y * offset;
                var line = new Line
                {
                    X1 = bx - cross.X * half, Y1 = -(by - cross.Y * half),
                    X2 = bx + cross.X * half, Y2 = -(by + cross.Y * half),
                    // No ToolTip: IsHitTestVisible=false meant it
                    // could never open (audit 137).
                    Stroke = AmdbYellow, IsHitTestVisible = false
                };
                if (dashed)
                    line.StrokeDashArray =
                        new DoubleCollection { 3, 2 };
                return line;
            }
            var solid = Bar(-1.6, false);
            var dashedLine = Bar(1.6, true);
            _amdbHoldVisuals.Add((solid, dashedLine, point));
            _amdbLayer.Children.Add(solid);
            _amdbLayer.Children.Add(dashedLine);
        }

        // Taxiway name labels: black box, yellow text, spaced so
        // a big airport does not turn into confetti.
        if (_taxiEdges != null && _taxiNodes != null)
        {
            var placed = new List<(string Name, double X, double Y)>();
            foreach (var edge in _taxiEdges
                         .Where(e => !string.IsNullOrWhiteSpace(e.Name) &&
                                     e.PathType is "TAXI" or "PATH")
                         .OrderByDescending(e => e.Distance))
            {
                if (placed.Count >= 220) break;
                if (!_taxiNodes.TryGetValue(edge.FromNodeId, out var a) ||
                    !_taxiNodes.TryGetValue(edge.ToNodeId, out var b))
                    continue;
                var name = edge.Name!.Trim();
                var (x, y) = ToWorldMeters(
                    (a.Latitude + b.Latitude) / 2,
                    (a.Longitude + b.Longitude) / 2);
                if (placed.Any(p =>
                        (p.Name == name &&
                         (p.X - x) * (p.X - x) +
                         (p.Y - y) * (p.Y - y) < 300 * 300) ||
                        (p.X - x) * (p.X - x) +
                        (p.Y - y) * (p.Y - y) < 90 * 90))
                    continue;
                placed.Add((name, x, y));
                var text = new TextBlock
                {
                    Text = name, Foreground = AmdbYellow,
                    FontWeight = FontWeights.Bold
                };
                var box = new Border
                {
                    Background = Brushes.Black,
                    BorderBrush = AmdbYellow, BorderThickness = new Thickness(1),
                    Child = text, IsHitTestVisible = false
                };
                _amdbTaxiLabels.Add((box, text, x, y));
                _amdbLayer.Children.Add(box);
            }
        }

        // Parking T + number.
        if (_parkings != null)
        {
            foreach (var stand in _parkings)
            {
                var (x, y) = LocalMeters(stand.Latitude, stand.Longitude);
                var h = stand.Heading * Math.PI / 180.0;
                var along = (X: Math.Sin(h), Y: Math.Cos(h));
                var cross = (X: Math.Cos(h), Y: -Math.Sin(h));
                var len = Math.Clamp(stand.Radius ?? 25, 12, 35);
                var teeA = new Line
                {
                    X1 = x - along.X * len, Y1 = -(y - along.Y * len),
                    X2 = x + along.X * len * 0.4,
                    Y2 = -(y + along.Y * len * 0.4),
                    Stroke = AmdbYellow, StrokeThickness = 0.5,
                    IsHitTestVisible = false
                };
                _amdbParkingTeeLines.Add(teeA);
                _amdbLayer.Children.Add(teeA);
                var teeB = new Line
                {
                    X1 = x + along.X * len * 0.4 - cross.X * 6,
                    Y1 = -(y + along.Y * len * 0.4 - cross.Y * 6),
                    X2 = x + along.X * len * 0.4 + cross.X * 6,
                    Y2 = -(y + along.Y * len * 0.4 + cross.Y * 6),
                    Stroke = AmdbYellow, StrokeThickness = 0.5,
                    IsHitTestVisible = false
                };
                _amdbParkingTeeLines.Add(teeB);
                _amdbLayer.Children.Add(teeB);
                // Abbreviated like Navigraph: number only.
                var text = stand.Number > 0
                    ? $"{stand.Number}{stand.Suffix}" : "";
                if (text.Length == 0) continue;
                var label = new TextBlock
                {
                    Text = text, Foreground = Brushes.White,
                    FontWeight = FontWeights.SemiBold,
                    Background = new SolidColorBrush(
                        Color.FromArgb(150, 10, 14, 22)),
                    IsHitTestVisible = false
                };
                var (lx, ly) = ToWorldMeters(
                    stand.Latitude, stand.Longitude);
                _amdbParkingLabels.Add((label, lx, ly));
                _amdbLayer.Children.Add(label);
            }
        }
        // Labels back on top of the pavement ribbons.
        foreach (var label in _amdbRunwayLabels)
        {
            _amdbLayer.Children.Remove(label);
            _amdbLayer.Children.Add(label);
        }
        foreach (var (label, _, _) in _amdbTerminalLabels)
        {
            _amdbLayer.Children.Remove(label);
            _amdbLayer.Children.Add(label);
        }
        RefreshAmdbStrokes();
    }

    private static void RefreshAmdbStrokes()
    {
        // Audit 137: in satellite mode this looped every AMDB
        // label/zone on each zoom notch for a collapsed layer;
        // SetAmdbMode refreshes on the way back in.
        if (!_amdbBuilt || !_amdbMode) return;
        foreach (var line in _amdbCentreLines)
            line.StrokeThickness = 1.0 / _pixelsPerMeter;
        foreach (var (poly, _) in _amdbRunwayZones)
            poly.StrokeThickness = 1.2 / _pixelsPerMeter;
        foreach (var (poly, _) in _amdbApronVisuals)
            poly.StrokeThickness = 1.0 / _pixelsPerMeter;
        foreach (var (solid, dashed, _) in _amdbHoldVisuals)
        {
            solid.StrokeThickness = 2.2 / _pixelsPerMeter;
            dashed.StrokeThickness = 2.2 / _pixelsPerMeter;
            dashed.StrokeDashArray = new DoubleCollection
                { 3.0 * _pixelsPerMeter, 2.0 * _pixelsPerMeter };
        }
        foreach (var line in _amdbParkingLines)
            line.StrokeThickness = 1.0 / _pixelsPerMeter;
        foreach (var line in _amdbParkingTeeLines)
            line.StrokeThickness = 1.0 / _pixelsPerMeter;
        foreach (var (shape, _) in _amdbTerminalVisuals)
            shape.StrokeThickness = 1.2 / _pixelsPerMeter;
        foreach (var (box, text, x, y) in _amdbTaxiLabels)
        {
            box.Visibility = _pixelsPerMeter < 0.04
                ? Visibility.Collapsed : Visibility.Visible;
            text.FontSize = MapFontSize(9.5);
            box.Padding = new Thickness(
                4.0 / _pixelsPerMeter, 1.5 / _pixelsPerMeter,
                4.0 / _pixelsPerMeter, 1.5 / _pixelsPerMeter);
            box.BorderThickness = new Thickness(1.0 / _pixelsPerMeter);
            box.CornerRadius = new CornerRadius(3.0 / _pixelsPerMeter);
            Canvas.SetLeft(box,
                x - (text.Text.Length * 4.0 + 6.0) / _pixelsPerMeter);
            Canvas.SetTop(box, y - 8.0 / _pixelsPerMeter);
        }
        var placedLabels = new List<(double X, double Y, double W)>();
        foreach (var (text, x, y) in _amdbParkingLabels)
        {
            // LOD: hidden far, anti-collision mid, all close.
            var show = _pixelsPerMeter >= 0.22;
            if (show && _pixelsPerMeter < 0.6)
            {
                var w = text.Text.Length * 6.5 + 8;
                var px = x * _pixelsPerMeter;
                var py = y * _pixelsPerMeter;
                if (placedLabels.Any(q =>
                        Math.Abs(q.X - px) < (q.W + w) / 2 &&
                        Math.Abs(q.Y - py) < 15))
                    show = false;
                else placedLabels.Add((px, py, w));
            }
            text.Visibility = show
                ? Visibility.Visible : Visibility.Collapsed;
            text.FontSize = MapFontSize(10.0);
            text.Padding = new Thickness(
                3.0 / _pixelsPerMeter, 1.0 / _pixelsPerMeter,
                3.0 / _pixelsPerMeter, 1.0 / _pixelsPerMeter);
            Canvas.SetLeft(text, x + 8.0 / _pixelsPerMeter);
            Canvas.SetTop(text, y - 6.0 / _pixelsPerMeter);
        }
        foreach (var (text, x, y) in _amdbTerminalLabels)
        {
            text.Visibility = _pixelsPerMeter < 0.03
                ? Visibility.Collapsed : Visibility.Visible;
            text.FontSize = MapFontSize(12.0);
            Canvas.SetLeft(text, x - 30.0 / _pixelsPerMeter);
            Canvas.SetTop(text, y - 8.0 / _pixelsPerMeter);
        }
        foreach (var label in _amdbRunwayLabels)
        {
            if (label.Tag is not (double lx, double ly)) continue;
            label.Visibility = _pixelsPerMeter < 0.0015
                ? Visibility.Collapsed : Visibility.Visible;
            label.FontSize = MapFontSize(15.0);
            Canvas.SetLeft(label, lx - 14.0 / _pixelsPerMeter);
            Canvas.SetTop(label, ly - 8.0 / _pixelsPerMeter);
        }
    }
}
