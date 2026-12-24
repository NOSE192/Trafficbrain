using TrafficBrain.SimInterface;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using Serilog;

namespace TrafficBrain.Core;

// Test 145: XXXX -> XXXX flight-plan panel (Jon's final test).
// Two ICAO fields with an arrow; both airports are asked to MSFS
// itself through the Facility channel 901 (runways + SID/STAR,
// loaded layout untouched), the plan is built by the existing
// FlightPlanEngine + DispatchPlanner OFP, drawn on the map at any
// zoom, shown with every detail for testing, and connected to the
// timetable board as a real generated flight. No external data:
// if the sim does not answer for an ICAO, the panel says so and
// only falls back to coordinates the sim already gave us (nearby
// list / loaded airport) with a synthetic runway, marked as such.
public partial class ProgramH4
{
    private sealed record GeneratedFlight(
        FlightPlan Plan, string Callsign, string OriginName,
        string DestinationName, DateTime Departure,
        DateTime Arrival, bool SyntheticRunway);

    private static readonly Dictionary<string,
        SimConnectClient.FacilityAirportLayout> _fpAirportCache = new();
    private static GeneratedFlight? _generatedFlight;
    private static (string From, string To, DateTime AskedAt)? _fpPending;
    private static string _fpStatus =
        "Escribe origen y destino y pulsa Generar. " +
        "Los datos salen del propio MSFS (Facility Data).";
    private static string _fpDetails = "";
    private static int _fpCounter;
    private static Canvas? _fpRouteLayer;
    private static double _fpRoutePpm = -1;

    private static void OnFlightPlanAirportReceived(
        string ident, SimConnectClient.FacilityAirportLayout layout)
    {
        _fpAirportCache[ident] = layout;
        TryBuildGeneratedFlight();
    }

    private static void GenerateFlightPlan(string fromRaw, string toRaw)
    {
        var from = fromRaw.Trim().ToUpperInvariant();
        var to = toRaw.Trim().ToUpperInvariant();
        bool Valid(string s) => s.Length is >= 3 and <= 4 &&
            s.All(char.IsLetterOrDigit);
        if (!Valid(from) || !Valid(to))
        {
            _fpStatus = "ICAO no válido: 3-4 letras/números, p. ej. LEBL → LEMD.";
            return;
        }
        _fpPending = (from, to, DateTime.UtcNow);
        _fpStatus = $"Pidiendo {from} y {to} a MSFS…";
        foreach (var ident in new[] { from, to }.Distinct())
        {
            if (_fpAirportCache.ContainsKey(ident)) continue;
            if (ident == _airportIdent && _runwayEnds.Count > 0)
            {
                _fpAirportCache[ident] = CurrentAirportLayout();
                continue;
            }
            _simConnect?.RequestFlightPlanAirport(ident);
        }
        TryBuildGeneratedFlight();
    }

    // The loaded airport as a layout, from what Facility Data
    // already gave us, so LEBL -> XXXX works even before the
    // channel-901 answer lands.
    private static SimConnectClient.FacilityAirportLayout
        CurrentAirportLayout()
    {
        var runways = new List<SimConnectClient.FacilityRunway>();
        for (var i = 0; i + 1 < _runwayEnds.Count; i += 2)
        {
            var a = _runwayEnds[i];
            var b = _runwayEnds[i + 1];
            runways.Add(new SimConnectClient.FacilityRunway(
                a.Name, b.Name, (a.Lat + b.Lat) / 2, (a.Lon + b.Lon) / 2,
                a.Heading, a.Length, _runwayWidthM.GetValueOrDefault(a.Name, 45),
                _groundAltitudeFt * 0.3048));
        }
        return new SimConnectClient.FacilityAirportLayout(
            _airportName, _originLat, _originLon,
            _groundAltitudeFt * 0.3048, runways,
            new(), new(), new(), new(), _procedures);
    }

    // Called from the shell refresh: completes a pending request
    // or times it out into the honest fallback.
    private static void PollGeneratedFlight()
    {
        if (_fpPending is not { } pending) return;
        if ((DateTime.UtcNow - pending.AskedAt).TotalSeconds < 15)
        {
            TryBuildGeneratedFlight();
            return;
        }
        // Timeout: build with whatever the sim already told us
        // (nearby list coordinates), synthetic runway marked, or
        // say plainly which ICAO never answered.
        var missing = new[] { pending.From, pending.To }
            .Where(i => !_fpAirportCache.ContainsKey(i) &&
                        NearbyCoords(i) == null)
            .Distinct().ToList();
        if (missing.Count > 0)
        {
            _fpStatus = $"MSFS no ha respondido para " +
                $"{string.Join(", ", missing)}: ¿ICAO correcto y sim " +
                "conectado? No invento coordenadas.";
            _fpPending = null;
            return;
        }
        TryBuildGeneratedFlight(allowSynthetic: true);
    }

    private static (double Lat, double Lon)? NearbyCoords(string ident)
    {
        if (ident == _airportIdent && (_originLat != 0 || _originLon != 0))
            return (_originLat, _originLon);
        var hit = _nearbyAirports?.FirstOrDefault(a => a.Ident == ident);
        return hit is { } h && (h.Lat != 0 || h.Lon != 0)
            ? (h.Lat, h.Lon) : null;
    }

    private static void TryBuildGeneratedFlight(
        bool allowSynthetic = false)
    {
        if (_fpPending is not { } pending) return;
        var fromLayout = _fpAirportCache.GetValueOrDefault(pending.From);
        var toLayout = _fpAirportCache.GetValueOrDefault(pending.To);
        if (fromLayout == null || toLayout == null)
        {
            if (!allowSynthetic) return;
            fromLayout ??= SyntheticLayout(pending.From);
            toLayout ??= SyntheticLayout(pending.To);
            if (fromLayout == null || toLayout == null) return;
        }
        _fpPending = null;
        try
        {
            BuildGeneratedFlight(pending.From, fromLayout,
                pending.To, toLayout);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Flight plan generation failed");
            _fpStatus = $"No se pudo generar: {ex.Message}";
        }
    }

    private static SimConnectClient.FacilityAirportLayout?
        SyntheticLayout(string ident)
    {
        if (NearbyCoords(ident) is not { } c) return null;
        return new SimConnectClient.FacilityAirportLayout(
            ident, c.Lat, c.Lon, 0,
            new(), new(), new(), new(), new(), new());
    }

    private static void BuildGeneratedFlight(
        string from, SimConnectClient.FacilityAirportLayout fromLayout,
        string to, SimConnectClient.FacilityAirportLayout toLayout)
    {
        var bearing = Bearing(fromLayout.Latitude, fromLayout.Longitude,
            toLayout.Latitude, toLayout.Longitude);
        var synthetic = false;
        var depRunway = PickRunway(fromLayout, bearing, ref synthetic);
        var arrRunway = PickRunway(toLayout, bearing, ref synthetic);
        var origin = new FlightPlanAirport(from, fromLayout.Latitude,
            fromLayout.Longitude, fromLayout.AltitudeMeters * 3.28084);
        var destination = new FlightPlanAirport(to, toLayout.Latitude,
            toLayout.Longitude, toLayout.AltitudeMeters * 3.28084);

        var sid = PickProcedure(fromLayout, isDeparture: true,
            depRunway.Name, toLayout.Latitude, toLayout.Longitude);
        var star = PickProcedure(toLayout, isDeparture: false,
            arrRunway.Name, fromLayout.Latitude, fromLayout.Longitude);

        // Average wind component along the route from the sim's
        // own wind (tailwind positive), 0 when not synced yet.
        var windComponent = _simEnvReceived
            ? _simWindVelocityKt * Math.Cos(
                (_simWindDirectionDeg + 180 - bearing) * Math.PI / 180)
            : 0;

        var alternate = _nearbyAirports?
            .Where(a => a.Ident != to && a.Ident != from)
            .Select(a => (a.Ident, a.Lat, a.Lon,
                D: FlightPlanGeo.DistanceMeters(
                    toLayout.Latitude, toLayout.Longitude, a.Lat, a.Lon)))
            .Where(a => a.D is > 20000 and < 250000)
            .OrderBy(a => a.D)
            .Select(a => ((string Ident, double Lat, double Lon, double D)?)a)
            .FirstOrDefault();

        var perf = _aircraftManager != null
            ? AircraftPerformanceProfile.FromInstance(
                _aircraftManager.Profile)
            : AircraftPerformanceProfile.Default;
        var plan = FlightPlanEngine.Create(new FlightPlanRequest(
            origin, destination, depRunway, arrRunway,
            Performance: perf,
            DepartureProcedure: sid,
            ArrivalProcedure: star,
            Alternate: alternate == null ? null
                : new FlightPlanAirport(alternate.Value.Ident,
                    alternate.Value.Lat, alternate.Value.Lon, 0),
            AverageWindComponentKts: windComponent,
            PayloadKg: _aircraftManager?.Profile.Load.PayloadKg));

        _fpCounter++;
        var callsign = _aircraftManager?.Identity?.Callsign
            ?? _aircraftManager?.Callsign
            ?? $"TBR{100 + _fpCounter}";
        var departure = DateTime.Now.AddMinutes(15);
        var arrival = departure + plan.EstimatedEnrouteTime
            + TimeSpan.FromMinutes(15);
        _generatedFlight = new GeneratedFlight(plan, callsign,
            fromLayout.Name, toLayout.Name, departure, arrival,
            synthetic);
        _fpDetails = FlightPlanDetails(_generatedFlight);
        _fpStatus = $"{callsign} {from} → {to}: {plan.Summary()}" +
            (synthetic ? " (pista sintética: el sim no dio runway)" : "");
        Log.Information("🧭 Flight plan {Callsign} {Summary}",
            callsign, plan.Summary());
        _fpRoutePpm = -1;
        UpdateFpRouteLayer();
        FrameFlightPlan(plan);
    }

    // Runway end into the wind when the sim wind is known, else
    // the end pointing most toward the other airport; longest
    // paved runway preferred. No runway from the sim: synthetic
    // 3,000 m aligned with the route, and the panel says so.
    private static FlightPlanRunway PickRunway(
        SimConnectClient.FacilityAirportLayout layout,
        double routeBearing, ref bool synthetic)
    {
        var ends = new List<(string Name, double Lat, double Lon,
            double Heading, double Length)>();
        foreach (var rwy in layout.Runways.Where(r => r.LengthMeters >= 900))
        {
            var (pLat, pLon) = OffsetMeters(rwy.CenterLatitude,
                rwy.CenterLongitude, rwy.Heading + 180,
                rwy.LengthMeters / 2);
            var (sLat, sLon) = OffsetMeters(rwy.CenterLatitude,
                rwy.CenterLongitude, rwy.Heading,
                rwy.LengthMeters / 2);
            ends.Add((rwy.PrimaryName, pLat, pLon, rwy.Heading,
                rwy.LengthMeters));
            ends.Add((rwy.SecondaryName, sLat, sLon,
                (rwy.Heading + 180) % 360, rwy.LengthMeters));
        }
        if (ends.Count == 0)
        {
            synthetic = true;
            var (tLat, tLon) = OffsetMeters(layout.Latitude,
                layout.Longitude, routeBearing + 180, 1500);
            return new FlightPlanRunway("XX", tLat, tLon,
                routeBearing, 3000);
        }
        double Score((string Name, double Lat, double Lon,
            double Heading, double Length) e)
        {
            var align = _simEnvReceived && _simWindVelocityKt >= 3
                ? Math.Cos((e.Heading - _simWindDirectionDeg)
                    * Math.PI / 180)
                : Math.Cos((e.Heading - routeBearing) * Math.PI / 180);
            return align * 2 + Math.Min(e.Length, 4000) / 4000.0;
        }
        var best = ends.OrderByDescending(Score).First();
        return new FlightPlanRunway(best.Name, best.Lat, best.Lon,
            best.Heading, best.Length);
    }

    private static ProcedurePlan? PickProcedure(
        SimConnectClient.FacilityAirportLayout layout,
        bool isDeparture, string runwayName,
        double towardLat, double towardLon)
    {
        var rwyNumber = int.TryParse(
            new string(runwayName.TakeWhile(char.IsDigit).ToArray()),
            out var rn) ? rn : 0;
        var proc = layout.Procedures
            .Where(p => p.IsDeparture == isDeparture &&
                        p.Legs.Count >= 2 &&
                        (p.RunwayNumber == 0 || p.RunwayNumber == rwyNumber))
            .OrderBy(p => FlightPlanGeo.DistanceMeters(
                (isDeparture ? p.Legs[^1] : p.Legs[0]).Latitude,
                (isDeparture ? p.Legs[^1] : p.Legs[0]).Longitude,
                towardLat, towardLon))
            .FirstOrDefault();
        return proc == null ? null : new ProcedurePlan(proc.Name,
            proc.Legs.Select(l => new ProcedureLeg(
                l.Fix, l.Latitude, l.Longitude)).ToList());
    }

    // ------------------------------------------------------------ details

    private static string FlightPlanDetails(GeneratedFlight flight)
    {
        var plan = flight.Plan;
        var ofp = plan.Ofp;
        var sb = new StringBuilder();
        sb.AppendLine($"{flight.Callsign}  {plan.Origin.Ident} → " +
            $"{plan.Destination.Ident}  ({flight.OriginName} → " +
            $"{flight.DestinationName})");
        sb.AppendLine($"Ruta: {plan.Route}");
        sb.AppendLine($"Resumen: {plan.Summary()}");
        sb.AppendLine($"Salida {flight.Departure:HH:mm} · " +
            $"Llegada {flight.Arrival:HH:mm} · EET " +
            $"{plan.EstimatedEnrouteTime:hh\\:mm}" +
            (ofp == null ? "" : $" · Block {ofp.BlockTime:hh\\:mm}"));
        sb.AppendLine($"Distancia {plan.TotalDistanceMeters / 1852:F0} NM " +
            $"({plan.TotalDistanceMeters / 1000:F0} km) · Crucero " +
            $"FL{plan.CruiseAltitudeFt / 100:F0} · Avión " +
            $"{plan.Performance.Name} CI{plan.Performance.CostIndex} " +
            $"M{plan.Performance.CruiseMach:F2}");
        sb.AppendLine($"Origen {plan.Origin.Latitude:F4}, " +
            $"{plan.Origin.Longitude:F4}, {plan.Origin.ElevationFt:F0} ft, " +
            $"RWY {plan.DepartureRunway.Name} hdg " +
            $"{plan.DepartureRunway.HeadingDeg:F0} " +
            $"{plan.DepartureRunway.LengthMeters:F0} m" +
            (plan.DepartureProcedureName == null
                ? ", SID sintética" : $", SID {plan.DepartureProcedureName}"));
        sb.AppendLine($"Destino {plan.Destination.Latitude:F4}, " +
            $"{plan.Destination.Longitude:F4}, " +
            $"{plan.Destination.ElevationFt:F0} ft, RWY " +
            $"{plan.ArrivalRunway.Name} hdg " +
            $"{plan.ArrivalRunway.HeadingDeg:F0} " +
            $"{plan.ArrivalRunway.LengthMeters:F0} m" +
            (plan.ArrivalProcedureName == null
                ? ", STAR sintética" : $", STAR {plan.ArrivalProcedureName}"));
        if (flight.SyntheticRunway)
            sb.AppendLine("AVISO: pista sintética (el sim no devolvió " +
                "runways de ese aeropuerto).");
        if (ofp != null)
        {
            sb.AppendLine();
            sb.AppendLine("OFP (dispatch local):");
            sb.AppendLine($"  Crucero inicial FL{ofp.InitialCruiseAltitudeFt / 100:F0}" +
                (ofp.StepClimbs.Count == 0 ? "" :
                    " · step climbs " + string.Join(", ",
                        ofp.StepClimbs.Select(s =>
                            $"{s.AtDistanceNm:F0}NM→FL{s.ToAltitudeFt / 100:F0}"))));
            sb.AppendLine($"  TOC {ofp.TopOfClimbDistanceNm:F0} NM · " +
                $"TOD {ofp.TopOfDescentDistanceNm:F0} NM · viento medio " +
                $"{ofp.AverageWindComponentKts:+0;-0;0} kt · ISA" +
                $"{ofp.IsaDeviationC:+0;-0;0}");
            sb.AppendLine($"  Fuel kg: taxi {ofp.TaxiFuelKg:F0} · trip " +
                $"{ofp.TripFuelKg:F0} · contingencia " +
                $"{ofp.ContingencyFuelKg:F0} · alterno " +
                $"{ofp.AlternateFuelKg:F0}" +
                (ofp.AlternateIdent == null ? "" : $" ({ofp.AlternateIdent})") +
                $" · reserva final {ofp.FinalReserveFuelKg:F0} · extra " +
                $"{ofp.ExtraFuelKg:F0} · BLOCK {ofp.BlockFuelKg:F0}");
            sb.AppendLine($"  Pesos kg: ZFW {ofp.ZeroFuelWeightKg:F0} · " +
                $"TOW {ofp.TakeoffWeightKg:F0} · LDW " +
                $"{ofp.LandingWeightKg:F0} · payload {ofp.PayloadKg:F0} · " +
                $"pax {ofp.Passengers}");
        }
        sb.AppendLine();
        sb.AppendLine("Fixes (nombre tipo lat lon altitud velocidad):");
        foreach (var leg in plan.Legs)
            sb.AppendLine($"  {leg.Name,-8} {leg.Type,-14} " +
                $"{leg.Latitude,9:F4} {leg.Longitude,10:F4} " +
                $"{leg.TargetAltitudeFt,6:F0} ft {leg.TargetSpeedKts,4:F0} kt" +
                (leg.ViaAirway == null ? "" : $" via {leg.ViaAirway}") +
                (leg.MinimumAltitudeFt == null ? ""
                    : $" min {leg.MinimumAltitudeFt:F0}") +
                (leg.SpeedLimitKts == null ? ""
                    : $" max {leg.SpeedLimitKts:F0} kt"));
        if (plan.MissedApproachLegs.Count > 0)
        {
            sb.AppendLine("Motor y al aire:");
            foreach (var leg in plan.MissedApproachLegs)
                sb.AppendLine($"  {leg.Name,-8} {leg.Latitude,9:F4} " +
                    $"{leg.Longitude,10:F4} {leg.TargetAltitudeFt,6:F0} ft " +
                    $"{leg.TargetSpeedKts,4:F0} kt");
        }
        if (ofp is { NavLog.Count: > 0 })
        {
            sb.AppendLine();
            sb.AppendLine("Navlog (fix etapa curso dist acum alt IAS/Mach " +
                "TAS GS viento tiempo fuel):");
            foreach (var n in ofp.NavLog)
                sb.AppendLine($"  {n.Fix,-8} {n.Stage,-4} " +
                    $"{n.CourseDeg,5:F0}° {n.LegDistanceNm,6:F1} " +
                    $"{n.CumulativeDistanceNm,7:F1} NM " +
                    $"{n.AltitudeFt,6:F0} ft " +
                    (n.Mach != null ? $"M{n.Mach:F2}   "
                        : $"{n.IndicatedAirspeedKts ?? 0,4:F0} kt") +
                    $" TAS {n.TrueAirspeedKts:F0} GS {n.GroundSpeedKts:F0} " +
                    $"viento {n.WindComponentKts:+0;-0;0} " +
                    $"{n.CumulativeTime:hh\\:mm} fuel {n.FuelRemainingKg:F0} kg");
        }
        if (plan.Warnings.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Avisos:");
            foreach (var warning in plan.Warnings)
                sb.AppendLine($"  · {warning}");
        }
        return sb.ToString();
    }

    // ------------------------------------------------------------ map route

    private static void FrameFlightPlan(FlightPlan plan)
    {
        if (_mapCanvas is not { ActualWidth: > 10 }) return;
        var lats = plan.Legs.Select(l => l.Latitude)
            .Append(plan.Origin.Latitude)
            .Append(plan.Destination.Latitude).ToList();
        var lons = plan.Legs.Select(l => l.Longitude)
            .Append(plan.Origin.Longitude)
            .Append(plan.Destination.Longitude).ToList();
        var (x1, y1) = ToWorldMeters(lats.Max(), lons.Min());
        var (x2, y2) = ToWorldMeters(lats.Min(), lons.Max());
        var scale = Math.Min(
            _mapCanvas.ActualWidth / (Math.Max(Math.Abs(x2 - x1), 2000) * 1.25),
            _mapCanvas.ActualHeight / (Math.Max(Math.Abs(y2 - y1), 2000) * 1.25));
        _followUser = false;
        _followAircraft = false;
        CentreMapOn((lats.Min() + lats.Max()) / 2,
            (lons.Min() + lons.Max()) / 2,
            Math.Clamp(scale, 0.000025, 0.08));
    }

    // Route with great-circle intermediates (a straight chord
    // LEBL->KJFK would cut across the Atlantic wrong at world
    // zoom), endpoint ICAO labels always, fix labels only when
    // zoomed in enough not to clutter (LOD).
    private static void UpdateFpRouteLayer()
    {
        if (_generatedFlight == null || _worldLayer == null ||
            (_originLat == 0 && _originLon == 0)) return;
        if (_fpRouteLayer == null || _fpRouteLayer.Parent == null)
        {
            _fpRouteLayer = new Canvas { IsHitTestVisible = false };
            _worldLayer.Children.Add(_fpRouteLayer);
            _fpRoutePpm = -1;
        }
        if (Math.Abs(_fpRoutePpm - _pixelsPerMeter) /
                Math.Max(0.000001, _pixelsPerMeter) < 0.02 &&
            _fpRouteLayer.Children.Count > 0) return;
        _fpRoutePpm = _pixelsPerMeter;
        if (_worldLayer.Children[^1] != _fpRouteLayer)
        {
            _worldLayer.Children.Remove(_fpRouteLayer);
            _worldLayer.Children.Add(_fpRouteLayer);
        }
        _fpRouteLayer.Children.Clear();

        var plan = _generatedFlight.Plan;
        var ppm = Math.Max(0.000001, _pixelsPerMeter);
        var fixes = new List<(string Name, double Lat, double Lon)>
        {
            (plan.Origin.Ident, plan.Origin.Latitude,
                plan.Origin.Longitude)
        };
        fixes.AddRange(plan.Legs.Select(
            l => (l.Name, l.Latitude, l.Longitude)));
        fixes.Add((plan.Destination.Ident, plan.Destination.Latitude,
            plan.Destination.Longitude));

        var points = new List<Point>();
        for (var i = 0; i + 1 < fixes.Count; i++)
        {
            var a = fixes[i];
            var b = fixes[i + 1];
            var dist = FlightPlanGeo.DistanceMeters(
                a.Lat, a.Lon, b.Lat, b.Lon);
            var steps = Math.Clamp((int)(dist / 100000), 1, 40);
            for (var s = i == 0 ? 0 : 1; s <= steps; s++)
            {
                var (lat, lon) = FlightPlanGeo.IntermediatePoint(
                    a.Lat, a.Lon, b.Lat, b.Lon, (double)s / steps);
                var (x, y) = ToWorldMeters(lat, lon);
                points.Add(new Point(x, y));
            }
        }
        foreach (var (brush, width) in new[]
                 {
                     (RouteCasingBrush, 5.0),
                     ((Brush)Brushes.DeepSkyBlue, 2.6)
                 })
            _fpRouteLayer.Children.Add(new Polyline
            {
                Points = new PointCollection(points),
                Stroke = brush, StrokeThickness = width / ppm,
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                IsHitTestVisible = false
            });

        var showFixes = ppm > 0.0008;
        foreach (var (index, fix) in fixes.Select((f, i) => (i, f)))
        {
            var endpoint = index == 0 || index == fixes.Count - 1;
            if (!endpoint && !showFixes) continue;
            var (x, y) = ToWorldMeters(fix.Lat, fix.Lon);
            var r = (endpoint ? 6 : 3.5) / ppm;
            var dot = new Ellipse
            {
                Width = r * 2, Height = r * 2,
                Fill = endpoint ? Brushes.DeepSkyBlue : Brushes.White,
                Stroke = Brushes.Black, StrokeThickness = 1.2 / ppm,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(dot, x - r);
            Canvas.SetTop(dot, y - r);
            _fpRouteLayer.Children.Add(dot);
            var label = new TextBlock
            {
                Text = fix.Name, Foreground = Brushes.White,
                FontWeight = FontWeights.Bold,
                FontSize = (endpoint ? 14 : 11) / ppm,
                Background = new SolidColorBrush(
                    Color.FromArgb(160, 8, 18, 28)),
                IsHitTestVisible = false
            };
            Canvas.SetLeft(label, x + 9 / ppm);
            Canvas.SetTop(label, y - 8 / ppm);
            _fpRouteLayer.Children.Add(label);
        }
    }
}
