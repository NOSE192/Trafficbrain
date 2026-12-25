using TrafficBrain.AirportData;
using TrafficBrain.SimInterface;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace TrafficBrain.Core;

// Test 143: radar mode + fixed timetables (Jon's screenshots).
// Radar: concentric range rings centred on the airport, green
// aircraft with callsigns, the final-approach arrow into the
// runway in use and the go-around decision point on it. The
// timetable board lives in ShellViews; its data is built here
// from the real fleet/flight plans, or predicted from real
// stands while there is no ATC/scheduler yet.
public partial class ProgramH4
{
    private static bool _radarMode;
    private static Canvas? _radarLayer;

    private static readonly SolidColorBrush RadarGreen =
        new(Color.FromRgb(46, 230, 140));
    private static readonly SolidColorBrush RadarRing =
        new(Color.FromArgb(190, 32, 190, 170));
    private static readonly SolidColorBrush RadarAmber =
        new(Color.FromRgb(255, 183, 40));

    private static void SetRadarMode(bool on)
    {
        _radarMode = on;
        if (!on && _radarLayer != null)
            _radarLayer.Visibility = Visibility.Collapsed;
        if (on) UpdateRadarLayer();
    }

    // Rebuilt on the shell's 500 ms refresh while radar is on:
    // rings/arrow are static geometry, aircraft move, and the
    // stroke widths are screen-constant at the current zoom.
    private static void UpdateRadarLayer()
    {
        if (!_radarMode || _worldLayer == null ||
            (_originLat == 0 && _originLon == 0)) return;
        if (_radarLayer == null || _radarLayer.Parent == null)
        {
            _radarLayer = new Canvas { IsHitTestVisible = false };
            _worldLayer.Children.Add(_radarLayer);
        }
        _radarLayer.Visibility = Visibility.Visible;
        // Keep it above map/AMDB/routes but below nothing else:
        // it is the last child, re-added after a map rebuild.
        if (_worldLayer.Children[^1] != _radarLayer)
        {
            _worldLayer.Children.Remove(_radarLayer);
            _worldLayer.Children.Add(_radarLayer);
        }
        _radarLayer.Children.Clear();

        var ppm = Math.Max(0.0001, _pixelsPerMeter);
        double Px(double px) => px / ppm;
        const double Nm = 1852.0;

        // Range rings every 2 NM out to 10 NM + cross, centred
        // on the airport reference point (world origin).
        foreach (var nm in new[] { 2, 4, 6, 8, 10 })
        {
            var r = nm * Nm;
            var ring = new Ellipse
            {
                Width = r * 2, Height = r * 2,
                Stroke = RadarRing, StrokeThickness = Px(1.4),
                IsHitTestVisible = false
            };
            Canvas.SetLeft(ring, -r);
            Canvas.SetTop(ring, -r);
            _radarLayer.Children.Add(ring);
            RadarLabel($"{nm} NM", r * 0.7071, -r * 0.7071, RadarRing);
        }
        foreach (var (x1, y1, x2, y2) in new[]
                 {
                     (-10 * Nm, 0.0, 10 * Nm, 0.0),
                     (0.0, -10 * Nm, 0.0, 10 * Nm)
                 })
            _radarLayer.Children.Add(new Line
            {
                X1 = x1, Y1 = y1, X2 = x2, Y2 = y2,
                Stroke = RadarRing, StrokeThickness = Px(1),
                IsHitTestVisible = false
            });

        // Final approach arrow into the runway in use, with the
        // go-around decision point marked on it: outside the GA
        // point the arrival can still go around cleanly; inside
        // it the segment is amber (committed / late GA).
        if (_activeRunway is { } rwy)
        {
            var (tx, ty) = ToWorldMeters(rwy.Lat, rwy.Lon);
            var rad = rwy.Heading * Math.PI / 180.0;
            // Direction of travel on final (world Y is negated).
            var dx = Math.Sin(rad);
            var dy = -Math.Cos(rad);
            const double finalM = 8 * Nm;
            const double gaM = 2200;   // ~30 s at approach speed
            var sx = tx - dx * finalM;
            var sy = ty - dy * finalM;
            var gx = tx - dx * gaM;
            var gy = ty - dy * gaM;

            _radarLayer.Children.Add(new Line
            {
                X1 = sx, Y1 = sy, X2 = gx, Y2 = gy,
                Stroke = RadarGreen, StrokeThickness = Px(3),
                StrokeStartLineCap = PenLineCap.Round,
                IsHitTestVisible = false
            });
            _radarLayer.Children.Add(new Line
            {
                X1 = gx, Y1 = gy, X2 = tx, Y2 = ty,
                Stroke = RadarAmber, StrokeThickness = Px(3),
                StrokeDashArray = new DoubleCollection
                    { 8 * ppm, 5 * ppm },
                IsHitTestVisible = false
            });
            // Arrow head at the threshold, pointing along final.
            var head = Px(26);
            var px = -dy;
            var py = dx;
            var arrow = new Polygon
            {
                Fill = RadarAmber, IsHitTestVisible = false,
                Points = new PointCollection
                {
                    new(tx, ty),
                    new(tx - dx * head + px * head * 0.42,
                        ty - dy * head + py * head * 0.42),
                    new(tx - dx * head - px * head * 0.42,
                        ty - dy * head - py * head * 0.42)
                }
            };
            _radarLayer.Children.Add(arrow);
            // GA decision point: ring + label.
            var gaR = Px(11);
            var ga = new Ellipse
            {
                Width = gaR * 2, Height = gaR * 2,
                Stroke = RadarAmber, StrokeThickness = Px(2.4),
                Fill = new SolidColorBrush(
                    Color.FromArgb(70, 255, 183, 40)),
                IsHitTestVisible = false
            };
            Canvas.SetLeft(ga, gx - gaR);
            Canvas.SetTop(ga, gy - gaR);
            _radarLayer.Children.Add(ga);
            RadarLabel($"GA · RWY {RunwayDesignator(rwy)}",
                gx + Px(16), gy - Px(8), RadarAmber);
            RadarLabel("FINAL", sx + Px(10), sy - Px(8), RadarGreen);
        }

        // Aircraft: green silhouettes + callsign, ATC-scope style.
        // Jon's own aircraft stays blue (his colour rule).
        foreach (var m in _fleet.ToArray())
        {
            if (m.GetState().ToString() == "NotSpawned") continue;
            var pos = m.GetPosition();
            if (pos.Lat == 0 && pos.Lon == 0) continue;
            var (x, y) = ToWorldMeters(pos.Lat, pos.Lon);
            RadarBlip(x, y, m.GetHeading(), m.Callsign,
                AircraftIcons.Classify(m.Profile.Type.IcaoType,
                    m.Profile.Type.Model,
                    m.Profile.Type.WingspanMeters),
                m.Profile.Type.WingspanMeters,
                m.Profile.Type.LengthMeters, RadarGreen);
        }
        // Same filter as the map (audit 137): the surveillance
        // snapshot includes our own AI and the user (id 0).
        var ownIds = new HashSet<uint>(
            _fleet.Select(fm => fm.ObjectId)
                  .Where(o => o.HasValue).Select(o => o!.Value));
        List<SimConnectClient.SimTrafficInfo> external;
        lock (_simTraffic)
            external = _simTraffic
                .Where(kv => kv.Key != 0 && !ownIds.Contains(kv.Key)
                    && (DateTime.UtcNow - kv.Value.Seen)
                        .TotalSeconds < 10)
                .Select(kv => kv.Value.Info).ToList();
        foreach (var t in external)
        {
            if (t.Latitude == 0 && t.Longitude == 0) continue;
            var (x, y) = ToWorldMeters(t.Latitude, t.Longitude);
            var kind = AircraftIcons.Classify("", t.Title, 35.8);
            var (span, length) = AircraftIcons.Dimensions(kind);
            RadarBlip(x, y, t.HeadingDeg,
                t.Callsign.Length > 0 ? t.Callsign : "TRÁFICO",
                kind, span, length, RadarGreen);
        }
        if (_userPosition is { } user)
        {
            var (x, y) = ToWorldMeters(user.Lat, user.Lon);
            RadarBlip(x, y, _userHeadingDeg, "TU AVIÓN",
                AircraftSilhouette.Medium2, 35.8, 37.6,
                Brushes.DodgerBlue);
        }
    }

    private static void RadarBlip(double x, double y, double heading,
        string callsign, AircraftSilhouette kind, double span,
        double length, Brush fill)
    {
        var icon = AircraftIcons.Build(kind, span, length, fill);
        icon.IsHitTestVisible = false;
        AircraftIcons.Place(icon, x, y, heading, span,
            _pixelsPerMeter, minPixels: 20);
        _radarLayer!.Children.Add(icon);
        RadarLabel(callsign, x + 14 / Math.Max(0.0001, _pixelsPerMeter),
            y + 6 / Math.Max(0.0001, _pixelsPerMeter), fill);
    }

    private static void RadarLabel(string text, double x, double y,
        Brush colour)
    {
        var label = new TextBlock
        {
            Text = text, Foreground = colour,
            FontWeight = FontWeights.Bold,
            FontSize = 12 / Math.Max(0.0001, _pixelsPerMeter),
            Background = new SolidColorBrush(
                Color.FromArgb(150, 8, 14, 12)),
            IsHitTestVisible = false
        };
        Canvas.SetLeft(label, x);
        Canvas.SetTop(label, y);
        _radarLayer!.Children.Add(label);
    }

    // ------------------------------------------------------ timetable

    private static string StandLabel(Parking p) =>
        $"{p.Name} {p.Number}{p.Suffix}".Trim();

    private static string SimClock(double addMinutes)
    {
        var seconds = _simEnvReceived
            ? _simLocalTimeSeconds + addMinutes * 60
            : DateTime.Now.TimeOfDay.TotalSeconds + addMinutes * 60;
        seconds = ((seconds % 86400) + 86400) % 86400;
        return $"{(int)(seconds / 3600):00}:{(int)(seconds % 3600 / 60):00}";
    }

    // Board data: real fleet first. With no flights yet, a
    // predicted board from real gate stands + nearby airports,
    // every row marked PREVISTO (no ATC/scheduler exists yet).
    private static (List<ShellBoardRow> Arrivals,
        List<ShellBoardRow> Departures,
        List<ShellStandRow> Stands, bool Predicted) BoardSnapshot()
    {
        var arrivals = new List<ShellBoardRow>();
        var departures = new List<ShellBoardRow>();
        var byStand = new Dictionary<string, List<string>>();

        void NoteStand(string stand, string chip)
        {
            if (stand.Length == 0 || stand == "-") return;
            if (!byStand.TryGetValue(stand, out var list))
                byStand[stand] = list = new List<string>();
            list.Add(chip);
        }

        foreach (var m in _fleet.ToArray())
        {
            var state = m.GetState().ToString();
            if (state == "NotSpawned") continue;
            var arrival = state is "Downwind" or "Base" or "Final"
                or "FinalApproach" or "Landing" or "Rollout"
                or "RunwayExit" or "AwaitingStand" or "TaxiIn"
                or "GoAround" or "Complete"
                || (state is "Airborne" or "Cruise" or "Climb"
                    && m.RouteTo == _airportIdent
                    && m.RouteFrom != _airportIdent);
            var stand = m.OriginStand;
            if (m.ArrivalParkingId >= 0 && _parkings != null)
            {
                var pk = _parkings.FirstOrDefault(
                    p => p.ParkingId == m.ArrivalParkingId);
                if (pk != null) stand = StandLabel(pk);
            }
            var status = state switch
            {
                // Rush Hour aircraft show their own timetable
                // state (pushback soon / boarding / delayed...).
                "Parked" or "Complete" when
                    !string.IsNullOrEmpty(m.ScheduleNote) =>
                    m.ScheduleNote!,
                "Parked" => $"PARQUEO {stand}",
                "TaxiOut" => "RODANDO",
                "HoldingShort" => "EN ESPERA",
                "LineUp" => "ENTRANDO EN PISTA",
                "Takeoff" or "TakingOff" => "DESPEGANDO",
                "Climb" => "ASCENDIENDO",
                "Downwind" => "VIENTO EN COLA",
                "Base" => "EN BASE",
                "Final" or "FinalApproach" => "EN FINAL",
                "Landing" => "ATERRIZANDO",
                "Rollout" => "EN PISTA",
                "RunwayExit" => "ABANDONANDO PISTA",
                "AwaitingStand" => "ESPERANDO STAND",
                "AwaitingFollowMe" => "ESPERANDO FOLLOW-ME",
                "TaxiIn" => "RODANDO AL STAND",
                "GoAround" => "MOTOR Y AL AIRE",
                "Complete" => $"PARQUEO {stand}",
                _ => "PREVISTO"
            };
            var when = arrival ? m.ArrivalTime : m.DepartureTime;
            var time = when?.ToString("HH:mm") ?? SimClock(0);
            var place = arrival ? m.RouteFrom : m.RouteTo;
            if (place == _airportIdent || place.Length == 0)
                place = "CIRCUITO LOCAL";
            var row = new ShellBoardRow(time, status,
                m.Profile.Type.IcaoType, m.Callsign, place,
                stand, Predicted: false);
            (arrival ? arrivals : departures).Add(row);
            NoteStand(stand,
                $"{m.Profile.Type.IcaoType} · {m.Callsign} · {place}");
        }

        // Test 145: the generated XXXX -> XXXX flight is a real
        // row on the board (not PREVISTO): departure at its
        // origin, arrival at its destination; when neither end
        // is the loaded airport both rows show as PLAN so the
        // connection is visible while testing.
        if (_generatedFlight is { } gen)
        {
            var touches = gen.Plan.Origin.Ident == _airportIdent ||
                          gen.Plan.Destination.Ident == _airportIdent;
            if (!touches || gen.Plan.Destination.Ident == _airportIdent)
                arrivals.Add(new ShellBoardRow(
                    gen.Arrival.ToString("HH:mm"),
                    touches ? "EN VUELO" : "PLAN DE VUELO",
                    gen.Plan.Performance.Name, gen.Callsign,
                    gen.Plan.Origin.Ident, "-", Predicted: false));
            if (!touches || gen.Plan.Origin.Ident == _airportIdent)
            {
                var stand = _aircraftManager?.OriginStand ?? "-";
                departures.Add(new ShellBoardRow(
                    gen.Departure.ToString("HH:mm"),
                    touches ? $"PARQUEO {stand}" : "PLAN DE VUELO",
                    gen.Plan.Performance.Name, gen.Callsign,
                    gen.Plan.Destination.Ident, stand,
                    Predicted: false));
                NoteStand(stand,
                    $"{gen.Plan.Performance.Name} · {gen.Callsign} · " +
                    gen.Plan.Destination.Ident);
            }
        }

        var predicted = arrivals.Count == 0 && departures.Count == 0;
        if (predicted && _parkings != null)
        {
            var gates = _parkings
                .Where(p => p.Type != null && p.Type.StartsWith("G"))
                .OrderBy(p => p.Number).Take(8).ToList();
            var places = (_nearbyAirports ?? new())
                .Select(a => a.Ident)
                .Where(i => i != _airportIdent).Take(8).ToList();
            var types = new[] { "A320", "B737", "A20N", "B738" };
            // Predicted board only: varied airline prefixes so the
            // brand tiles show; rows stay marked PREVISTO.
            var prefixes = new[]
                { "QTR", "IBE", "RYR", "VLG", "DLH", "AFR", "BAW", "KLM" };
            for (var i = 0; i < gates.Count; i++)
            {
                var stand = StandLabel(gates[i]);
                var place = places.Count > 0
                    ? places[i % places.Count] : "CIRCUITO LOCAL";
                var type = types[i % types.Length];
                var callsign = $"{prefixes[i % prefixes.Length]}{100 + i * 7}";
                var row = new ShellBoardRow(SimClock(6 + i * 11),
                    "PREVISTO", type, callsign, place, stand,
                    Predicted: true);
                (i % 2 == 0 ? arrivals : departures).Add(row);
                NoteStand(stand, $"{type} · {callsign} · {place}");
            }
        }

        var stands = new List<ShellStandRow>();
        if (_parkings != null)
            foreach (var p in _parkings
                         .Where(p => p.Type != null &&
                                     p.Type.StartsWith("G"))
                         .OrderBy(p => p.Number).Take(80))
            {
                var label = StandLabel(p);
                stands.Add(new ShellStandRow(label,
                    byStand.TryGetValue(label, out var chips)
                        ? chips : new List<string>()));
            }
        return (arrivals.OrderBy(r => r.Time).ToList(),
            departures.OrderBy(r => r.Time).ToList(),
            stands, predicted);
    }
}
