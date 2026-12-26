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
    private static bool _fpBuilding;
    private static Canvas? _fpRouteLayer;
    private static double _fpRoutePpm = -1;

    private static void OnFlightPlanAirportReceived(
        string ident, SimConnectClient.FacilityAirportLayout layout)
    {
        // Test 198: this arrives on the SimConnect thread, but
        // building the flight spawns into _fleetListBox and
        // redraws the route layer (WPF objects). Marshal the
        // whole build to the UI thread; the log crash was
        // ItemCollection.Add from the SimConnect thread.
        var dispatcher =
            System.Windows.Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(() =>
                OnFlightPlanAirportReceived(ident, layout));
            return;
        }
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
            // Test 193: always the full 901 layout (ground graph
            // included), even for the loaded airport: the flight
            // must taxi out/in on real Facility graphs.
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
        var dispatcher =
            System.Windows.Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(() =>
                TryBuildGeneratedFlight(allowSynthetic));
            return;
        }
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
        if (_fpBuilding) return;
        _fpPending = null;
        _fpBuilding = true;
        _ = BuildGeneratedFlightAsync(pending.From, fromLayout,
            pending.To, toLayout);
    }

    private static SimConnectClient.FacilityAirportLayout?
        SyntheticLayout(string ident)
    {
        if (NearbyCoords(ident) is not { } c) return null;
        return new SimConnectClient.FacilityAirportLayout(
            ident, c.Lat, c.Lon, 0,
            new(), new(), new(), new(), new(), new());
    }

    // Test 193: compose one published procedure from its Facility
    // branches: runway transition (number+designator) + common +
    // enroute transition toward the other airport. Before, every
    // transition was concatenated in sequence.
    internal static (string Name,
        List<SimConnectClient.FacilityProcedureLeg> Legs)?
        ComposeProcedure(
            List<SimConnectClient.FacilityProcedure> procedures,
            bool isDeparture, string runwayName,
            double towardLat, double towardLon)
    {
        var rwyNumber = int.TryParse(
            new string(runwayName.TakeWhile(char.IsDigit).ToArray()),
            out var rn) ? rn : 0;
        var rwyDesig = runwayName.EndsWith("L") ? 1
            : runwayName.EndsWith("R") ? 2
            : runwayName.EndsWith("C") ? 3 : 0;
        (string, List<SimConnectClient.FacilityProcedureLeg>)?
            best = null;
        var bestScore = double.MaxValue;
        foreach (var group in procedures
                     .Where(p => p.IsDeparture == isDeparture)
                     .GroupBy(p => p.Name))
        {
            var common = group.FirstOrDefault(
                p => p.Branch == "COMMON");
            var runwayBranch = group
                .Where(p => p.Branch == "RUNWAY" &&
                    p.RunwayNumber == rwyNumber &&
                    (p.RunwayDesignator == 0 || rwyDesig == 0 ||
                     p.RunwayDesignator == rwyDesig))
                .OrderByDescending(p =>
                    p.RunwayDesignator == rwyDesig)
                .FirstOrDefault();
            var enroute = group
                .Where(p => p.Branch == "ENROUTE" &&
                    p.Legs.Count > 0)
                .OrderBy(p => FlightPlanGeo.DistanceMeters(
                    (isDeparture ? p.Legs[^1] : p.Legs[0]).Latitude,
                    (isDeparture ? p.Legs[^1] : p.Legs[0]).Longitude,
                    towardLat, towardLon))
                .FirstOrDefault();
            var legs = new List<SimConnectClient.FacilityProcedureLeg>();
            void AddRange(
                List<SimConnectClient.FacilityProcedureLeg>? part)
            {
                if (part == null) return;
                foreach (var leg in part)
                {
                    if (legs.Count > 0 &&
                        legs[^1].Fix == leg.Fix &&
                        FlightPlanGeo.DistanceMeters(
                            legs[^1].Latitude, legs[^1].Longitude,
                            leg.Latitude, leg.Longitude) < 200)
                        continue;
                    legs.Add(leg);
                }
            }
            if (isDeparture)
            {
                AddRange(runwayBranch?.Legs);
                AddRange(common?.Legs);
                AddRange(enroute?.Legs);
            }
            else
            {
                AddRange(enroute?.Legs);
                AddRange(common?.Legs);
                AddRange(runwayBranch?.Legs);
            }
            if (legs.Count < 2) continue;
            var anchor = isDeparture ? legs[^1] : legs[0];
            var score = FlightPlanGeo.DistanceMeters(
                anchor.Latitude, anchor.Longitude,
                towardLat, towardLon);
            if (score < bestScore)
            {
                bestScore = score;
                best = (group.Key, legs);
            }
        }
        return best;
    }

    internal static ProcedureLeg ToProcedureLeg(
        SimConnectClient.FacilityProcedureLeg leg)
    {
        var (kind, min, max, at) = leg.AltDesc switch
        {
            1 => (AltitudeRestrictionKind.At,
                  (double?)null, (double?)null,
                  (double?)leg.Altitude1Ft),
            2 => (AltitudeRestrictionKind.AtOrAbove,
                  (double?)leg.Altitude1Ft, (double?)null,
                  (double?)null),
            3 => (AltitudeRestrictionKind.AtOrBelow,
                  (double?)null, (double?)leg.Altitude1Ft,
                  (double?)null),
            4 => (AltitudeRestrictionKind.Between,
                  (double?)Math.Min(leg.Altitude1Ft,
                      leg.Altitude2Ft),
                  (double?)Math.Max(leg.Altitude1Ft,
                      leg.Altitude2Ft),
                  (double?)null),
            _ => (AltitudeRestrictionKind.None,
                  (double?)null, (double?)null, (double?)null)
        };
        return new ProcedureLeg(leg.Fix, leg.Latitude, leg.Longitude,
            AltitudeConstraintFt: at,
            MinimumAltitudeFt: min,
            SpeedLimitKts: leg.SpeedLimitKias > 0
                ? leg.SpeedLimitKias : null,
            FlyBy: !leg.FlyOver,
            MaximumAltitudeFt: max,
            Restriction: kind);
    }

    private static ProcedurePlan? PickProcedure(
        SimConnectClient.FacilityAirportLayout layout,
        bool isDeparture, string runwayName,
        double towardLat, double towardLon)
    {
        var composed = ComposeProcedure(layout.Procedures,
            isDeparture, runwayName, towardLat, towardLon);
        return composed == null ? null : new ProcedurePlan(
            composed.Value.Name,
            composed.Value.Legs.Select(ToProcedureLeg).ToList());
    }

    /// RoutePlanner navdata over MSFS Facility Data only:
    /// airports from cached 901 layouts, airway neighbors from
    /// WAYPOINT/ROUTE requests (902), wind = sim local wind
    /// (honest: remote weather is not known, labelled in status).
    private sealed class FacilityNavData :
        RpINavData
    {
        private readonly Dictionary<string,
            SimConnectClient.FacilityAirportLayout> _layouts;
        private readonly Dictionary<string, (double Lat, double Lon)>
            _toward = new();
        private readonly Dictionary<string,
            IReadOnlyList<RpLeg>> _neighborCache = new();

        public FacilityNavData(Dictionary<string,
            SimConnectClient.FacilityAirportLayout> layouts)
        {
            _layouts = layouts;
            foreach (var (icao, layout) in layouts)
            {
                var other = layouts.FirstOrDefault(
                    kv => kv.Key != icao).Value;
                _toward[icao] = other == null
                    ? (layout.Latitude, layout.Longitude)
                    : (other.Latitude, other.Longitude);
            }
        }

        public Task<RpAirport> GetAirportAsync(
            string icao, CancellationToken ct)
        {
            if (!_layouts.TryGetValue(icao, out var layout))
                throw new InvalidOperationException(
                    $"{icao}: sin layout Facility");
            var runways = new List<RpRunway>();
            foreach (var rwy in layout.Runways)
            {
                var (pLat, pLon) = OffsetMeters(
                    rwy.CenterLatitude, rwy.CenterLongitude,
                    rwy.Heading + 180, rwy.LengthMeters / 2);
                var (sLat, sLon) = OffsetMeters(
                    rwy.CenterLatitude, rwy.CenterLongitude,
                    rwy.Heading, rwy.LengthMeters / 2);
                var elevFt = (rwy.AltitudeMeters > 0
                    ? rwy.AltitudeMeters
                    : layout.AltitudeMeters) * 3.28084;
                runways.Add(new RpRunway(rwy.PrimaryName,
                    rwy.Heading, rwy.LengthMeters,
                    new RpGeoPoint(pLat, pLon), elevFt));
                runways.Add(new RpRunway(rwy.SecondaryName,
                    (rwy.Heading + 180) % 360, rwy.LengthMeters,
                    new RpGeoPoint(sLat, sLon), elevFt));
            }
            List<RpProcedure> Procedures(bool departure)
            {
                var list = new List<RpProcedure>();
                foreach (var rwy in runways)
                {
                    var composed = ComposeProcedure(
                        layout.Procedures, departure, rwy.Ident,
                        _toward[icao].Lat, _toward[icao].Lon);
                    if (composed == null) continue;
                    list.Add(new RpProcedure(composed.Value.Name,
                        rwy.Ident,
                        composed.Value.Legs.Select(l =>
                        {
                            var pl = ToProcedureLeg(l);
                            return new RpLeg(l.Fix,
                                departure ? "SID" : "STAR",
                                l.Latitude, l.Longitude,
                                pl.AltitudeConstraintFt is { } a
                                    ? (int)a : null,
                                pl.SpeedLimitKts is { } sp
                                    ? (int)sp : null,
                                pl.FlyBy,
                                pl.EffectiveRestriction.ToString());
                        }).ToList()));
                }
                return list;
            }
            return Task.FromResult(new RpAirport(icao, runways,
                Procedures(true), Procedures(false),
                Array.Empty<RpApproachProc>()));
        }

        public RpWind? GetWind(string icao) => _simEnvReceived
            ? new RpWind(_simWindDirectionDeg, _simWindVelocityKt)
            : null;

        public async Task<IReadOnlyList<RpLeg>>
            GetAirwayNeighborsAsync(RpLeg fix, CancellationToken ct)
        {
            if (_neighborCache.TryGetValue(fix.Name, out var cached))
                return cached;
            IReadOnlyList<RpLeg> result = Array.Empty<RpLeg>();
            if (_simConnect != null &&
                fix.Name.Length >= 2 &&
                fix.Source == RpFixSource.Sim)
            {
                SimConnectClient.FacilityWaypointInfo? info;
                try
                {
                    // No ConfigureAwait(false): the caller
                    // continues into SpawnIcaoFlight + route
                    // layer, which are WPF/UI-thread only.
                    info = await _simConnect
                        .RequestWaypointRoutesAsync(fix.Name)
                        .WaitAsync(TimeSpan.FromSeconds(9), ct);
                }
                catch (TimeoutException)
                {
                    info = null;
                }
                // Same ident exists in several regions: only
                // trust routes if the waypoint MSFS returned is
                // the fix we asked about (within 2 NM).
                if (info != null &&
                    FlightPlanGeo.DistanceMeters(
                        info.Latitude, info.Longitude,
                        fix.Lat, fix.Lon) < 3700)
                {
                    var legs = new List<RpLeg>();
                    foreach (var route in info.Routes)
                    {
                        if (route.NextFix.Length > 0 &&
                            !string.Equals(route.NextFix, fix.Name,
                                StringComparison.OrdinalIgnoreCase))
                            legs.Add(new RpLeg(route.NextFix,
                                "ENROUTE", route.NextLatitude,
                                route.NextLongitude,
                                route.NextMinAltitudeFt > 0
                                    ? (int)route.NextMinAltitudeFt
                                    : null,
                                Airway: route.Airway));
                        if (route.PrevFix.Length > 0 &&
                            !string.Equals(route.PrevFix, fix.Name,
                                StringComparison.OrdinalIgnoreCase))
                            legs.Add(new RpLeg(route.PrevFix,
                                "ENROUTE", route.PrevLatitude,
                                route.PrevLongitude,
                                route.PrevMinAltitudeFt > 0
                                    ? (int)route.PrevMinAltitudeFt
                                    : null,
                                Airway: route.Airway));
                    }
                    result = legs;
                }
            }
            _neighborCache[fix.Name] = result;
            return result;
        }
    }

    private static async Task BuildGeneratedFlightAsync(
        string from, SimConnectClient.FacilityAirportLayout fromLayout,
        string to, SimConnectClient.FacilityAirportLayout toLayout)
    {
        try
        {
            var bearing = Bearing(fromLayout.Latitude,
                fromLayout.Longitude,
                toLayout.Latitude, toLayout.Longitude);
            var sectorKm = FlightPlanGeo.DistanceMeters(
                fromLayout.Latitude, fromLayout.Longitude,
                toLayout.Latitude, toLayout.Longitude) / 1000.0;
            // Aircraft first (country/size/FSLTL real titles),
            // fitted against BOTH airports' runways and wind.
            bool Fits(AircraftInstance inst)
            {
                bool AnyEnd(
                    SimConnectClient.FacilityAirportLayout layout,
                    double required)
                {
                    foreach (var rwy in layout.Runways)
                    {
                        if (rwy.LengthMeters < required) continue;
                        if (!_simEnvReceived) return true;
                        foreach (var heading in new[]
                                 { rwy.Heading,
                                   (rwy.Heading + 180) % 360 })
                        {
                            var rel = (_simWindDirectionDeg -
                                       heading) * Math.PI / 180;
                            var head = _simWindVelocityKt *
                                Math.Cos(rel);
                            var cross = Math.Abs(
                                _simWindVelocityKt * Math.Sin(rel));
                            if (-head <= inst.Type.MaxTailwindKts &&
                                cross <= inst.Type.MaxCrosswindKts)
                                return true;
                        }
                    }
                    return layout.Runways.Count == 0;
                }
                return AnyEnd(fromLayout,
                           inst.RequiredTakeoffDistanceMeters * 1.15) &&
                       AnyEnd(toLayout,
                           inst.RequiredLandingDistanceMeters * 1.15);
            }
            var choice = FsltlCatalog.ChooseOperational(
                new Random(), sectorKm, Fits,
                airportIcao: from,
                parkingCount: fromLayout.Parkings.Count,
                longestRunwayM: fromLayout.Runways.Count == 0 ? 0
                    : fromLayout.Runways.Max(r => r.LengthMeters));
            AircraftInstance aircraft;
            string[]? exactTitles;
            if (choice != null)
            {
                aircraft = choice.Instance;
                exactTitles = choice.Titles;
            }
            else if (_aircraftManager != null)
            {
                aircraft = new AircraftInstance(
                    _aircraftManager.Profile.Type,
                    _aircraftManager.Profile.Load);
                exactTitles = _aircraftManager.ExactSpawnTitles;
            }
            else
            {
                aircraft = new AircraftInstance(
                    AircraftTypeProfile.A320Neo,
                    FlightLoad.Typical(
                        AircraftTypeProfile.A320Neo));
                exactTitles = null;
            }
            var perf = AircraftPerformanceProfile.FromInstance(
                aircraft);
            var synthetic = false;
            var depRunway = PickRunway(fromLayout, bearing, perf,
                takeoff: true, ref synthetic, out var depError);
            var arrRunway = PickRunway(toLayout, bearing, perf,
                takeoff: false, ref synthetic, out var arrError);
            if (depRunway == null || arrRunway == null)
            {
                _fpStatus = "Dispatch inválido: " +
                    (depError ?? arrError) +
                    ". No se genera un plan aparentemente normal.";
                Log.Warning("🧭 {Status}", _fpStatus);
                return;
            }
            var origin = new FlightPlanAirport(from,
                fromLayout.Latitude, fromLayout.Longitude,
                fromLayout.AltitudeMeters * 3.28084);
            var destination = new FlightPlanAirport(to,
                toLayout.Latitude, toLayout.Longitude,
                toLayout.AltitudeMeters * 3.28084);
            var sid = PickProcedure(fromLayout, isDeparture: true,
                depRunway.Name, toLayout.Latitude,
                toLayout.Longitude);
            var star = PickProcedure(toLayout, isDeparture: false,
                arrRunway.Name, fromLayout.Latitude,
                fromLayout.Longitude);
            // Tailwind-positive component (DispatchPlanner
            // convention Test 193: GS = TAS + component).
            var windComponent = _simEnvReceived
                ? _simWindVelocityKt * Math.Cos(
                    (_simWindDirectionDeg + 180 - bearing) *
                    Math.PI / 180)
                : 0;
            // ISA deviation from sim surface temperature vs ISA
            // at origin elevation (labelled estimate, not cruise
            // OAT measurement).
            var isaDeviation = _simEnvReceived
                ? Math.Clamp(_simTemperatureC -
                    (15.0 - 1.98 * origin.ElevationFt / 1000.0),
                    -30, 30)
                : 0;
            var alternate = _nearbyAirports?
                .Where(a => a.Ident != to && a.Ident != from)
                .Select(a => (a.Ident, a.Lat, a.Lon,
                    D: FlightPlanGeo.DistanceMeters(
                        toLayout.Latitude, toLayout.Longitude,
                        a.Lat, a.Lon)))
                .Where(a => a.D is > 20000 and < 250000)
                .OrderBy(a => a.D)
                .Select(a => ((string Ident, double Lat,
                    double Lon, double D)?)a)
                .FirstOrDefault();
            // RoutePlanner over Facility airways.
            _fpStatus = $"{from} → {to}: buscando aerovías en " +
                "MSFS (Facility WAYPOINT/ROUTE)…";
            List<NavRouteFix>? navRoute = null;
            var routeNote = "enruta sintética (sin conexión de " +
                "aerovías Facility)";
            try
            {
                var planner = new RoutePlanner(new FacilityNavData(
                    new Dictionary<string,
                        SimConnectClient.FacilityAirportLayout>
                    {
                        [from] = fromLayout,
                        [to] = toLayout
                    }));
                var rp = await planner.PlanAsync(
                    new RpPlanRequest(
                        $"TBR{101 + _fpCounter}", from, to,
                        alternate?.Ident ?? "",
                        new RpAircraftProfile(
                            aircraft.Type.IcaoType,
                            aircraft.Type.MaxTakeoffWeightKg,
                            aircraft.Type.MaxLandingWeightKg,
                            aircraft.RequiredTakeoffDistanceMeters,
                            aircraft.RequiredLandingDistanceMeters,
                            aircraft.ApproachSpeedKts,
                            aircraft.Type.MaxCrosswindKts,
                            aircraft.Type.MaxTailwindKts),
                        aircraft.TakeoffWeightKg,
                        aircraft.LandingWeightKg,
                        DateTime.UtcNow.AddMinutes(15)));
                var airwayLegs = rp.Legs
                    .Where(l => l.Airway != null &&
                        l.Source == RpFixSource.Sim)
                    .ToList();
                if (airwayLegs.Count > 0)
                {
                    navRoute = airwayLegs.Select(l =>
                        new NavRouteFix(l.Name, l.Lat, l.Lon,
                            l.Airway,
                            l.AltitudeFt is { } a ? a : null))
                        .ToList();
                    routeNote = $"aerovías Facility: {rp.Route}";
                }
                if (rp.Warnings.Count > 0)
                    routeNote += " [" +
                        string.Join(",", rp.Warnings) + "]";
                Log.Information("🧭 RoutePlanner {Route} ({Note})",
                    rp.Route, routeNote);
            }
            catch (Exception ex)
            {
                routeNote = "enruta sintética (RoutePlanner: " +
                    ex.Message + ")";
                Log.Warning(ex, "🧭 RoutePlanner sin aerovías");
            }
            var plan = FlightPlanEngine.Create(
                new FlightPlanRequest(
                    origin, destination, depRunway, arrRunway,
                    Performance: perf,
                    NavRoute: navRoute,
                    DepartureProcedure: sid,
                    ArrivalProcedure: star,
                    Alternate: alternate == null ? null
                        : new FlightPlanAirport(
                            alternate.Value.Ident,
                            alternate.Value.Lat,
                            alternate.Value.Lon, 0),
                    AverageWindComponentKts: windComponent,
                    IsaDeviationC: isaDeviation,
                    PayloadKg: aircraft.Load.PayloadKg,
                    Passengers: aircraft.Load.Passengers,
                    CostIndex: perf.CostIndex));
            _fpCounter++;
            var departure = DateTime.Now.AddMinutes(15);
            var arrival = departure + plan.EstimatedEnrouteTime
                + TimeSpan.FromMinutes(15);
            // Actually fly it (Test 193).
            string flyNote;
            string callsign;
            if (synthetic)
            {
                flyNote = "pista sintética: plan dibujado, no vuela";
                callsign = $"TBR{100 + _fpCounter}";
            }
            else
            {
                var (manager, detail) = SpawnIcaoFlight(
                    plan, fromLayout, toLayout, aircraft,
                    exactTitles);
                flyNote = manager != null
                    ? "VOLANDO: " + detail
                    : "plan generado pero NO vuela: " + detail;
                callsign = manager?.Callsign ??
                    $"TBR{100 + _fpCounter}";
            }
            _generatedFlight = new GeneratedFlight(plan, callsign,
                fromLayout.Name, toLayout.Name, departure, arrival,
                synthetic);
            _fpDetails = FlightPlanDetails(_generatedFlight) +
                $"\nRuta: {routeNote}\n{flyNote}\n" +
                $"Viento local del sim aplicado a la ruta " +
                $"(cola +): {windComponent:+0;-0;0} kt · " +
                $"ISA{isaDeviation:+0;-0;0} estimado de superficie";
            _fpStatus = $"{callsign} {from} → {to}: " +
                $"{plan.Summary()} · {routeNote} · {flyNote}";
            Log.Information("🧭 Flight plan {Callsign} {Summary} {Fly}",
                callsign, plan.Summary(), flyNote);
            _fpRoutePpm = -1;
            UpdateFpRouteLayer();
            FrameFlightPlan(plan);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Flight plan generation failed");
            _fpStatus = $"No se pudo generar: {ex.Message}";
        }
        finally
        {
            _fpBuilding = false;
        }
    }

    // Hard runway filter by role (Test 193): length >= required
    // distance at this load (x1.15 planning margin) and wind
    // components inside type limits when sim wind is known.
    // No valid end = dispatch invalid, never a normal-looking
    // plan. Synthetic only when the sim gave no runways at all.
    private static FlightPlanRunway? PickRunway(
        SimConnectClient.FacilityAirportLayout layout,
        double routeBearing, AircraftPerformanceProfile perf,
        bool takeoff, ref bool synthetic, out string? error)
    {
        error = null;
        var required = (takeoff
            ? perf.RequiredTakeoffDistanceMeters
            : perf.RequiredLandingDistanceMeters) * 1.15;
        var ends = new List<(string Name, double Lat, double Lon,
            double Heading, double Length, double ThrElevFt,
            double FarElevFt)>();
        foreach (var rwy in layout.Runways)
        {
            var (pLat, pLon) = OffsetMeters(rwy.CenterLatitude,
                rwy.CenterLongitude, rwy.Heading + 180,
                rwy.LengthMeters / 2);
            var (sLat, sLon) = OffsetMeters(rwy.CenterLatitude,
                rwy.CenterLongitude, rwy.Heading,
                rwy.LengthMeters / 2);
            // Test 199: threshold/far-end elevations from the
            // Facility centre altitude + slope, same maths as
            // BuildAirportGround, so the arrival axis carries
            // the destination elevations into the plan.
            var centreFt = (rwy.AltitudeMeters > 0
                ? rwy.AltitudeMeters : layout.AltitudeMeters) *
                3.28084;
            var gradient = Math.Clamp(
                Math.Tan(rwy.SlopeDeg * Math.PI / 180.0),
                -0.015, 0.015);
            var halfRiseFt = gradient * rwy.LengthMeters / 2.0 *
                3.28084;
            ends.Add((rwy.PrimaryName, pLat, pLon, rwy.Heading,
                rwy.LengthMeters, centreFt - halfRiseFt,
                centreFt + halfRiseFt));
            ends.Add((rwy.SecondaryName, sLat, sLon,
                (rwy.Heading + 180) % 360, rwy.LengthMeters,
                centreFt + halfRiseFt, centreFt - halfRiseFt));
        }
        if (ends.Count == 0)
        {
            synthetic = true;
            var (tLat, tLon) = OffsetMeters(layout.Latitude,
                layout.Longitude, routeBearing + 180, 1500);
            var elevFt = layout.AltitudeMeters * 3.28084;
            return new FlightPlanRunway("XX", tLat, tLon,
                routeBearing, 3000, elevFt, elevFt);
        }
        var valid = ends.Where(e =>
        {
            if (e.Length < required) return false;
            if (!_simEnvReceived) return true;
            var rel = (_simWindDirectionDeg - e.Heading) *
                Math.PI / 180;
            var head = _simWindVelocityKt * Math.Cos(rel);
            var cross = Math.Abs(_simWindVelocityKt *
                Math.Sin(rel));
            return -head <= perf.MaxTailwindKts &&
                   cross <= perf.MaxCrosswindKts;
        }).ToList();
        if (valid.Count == 0)
        {
            error = $"{(takeoff ? "salida" : "llegada")}: ninguna " +
                $"pista cumple {required:F0} m requeridos" +
                (_simEnvReceived
                    ? $" y viento dentro de límites " +
                      $"(cross ≤{perf.MaxCrosswindKts:F0}, " +
                      $"cola ≤{perf.MaxTailwindKts:F0} kt)"
                    : "") +
                $" para {perf.Name}";
            return null;
        }
        double Score((string Name, double Lat, double Lon,
            double Heading, double Length, double ThrElevFt,
            double FarElevFt) e)
        {
            var align = _simEnvReceived && _simWindVelocityKt >= 3
                ? Math.Cos((e.Heading - _simWindDirectionDeg)
                    * Math.PI / 180)
                : Math.Cos((e.Heading - routeBearing) *
                    Math.PI / 180);
            return align * 2 + Math.Min(e.Length, 4000) / 4000.0;
        }
        var best = valid.OrderByDescending(Score).First();
        return new FlightPlanRunway(best.Name, best.Lat, best.Lon,
            best.Heading, best.Length, best.ThrElevFt,
            best.FarElevFt);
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
                $"TOD {ofp.TopOfDescentDistanceNm:F0} NM · viento ruta (cola +) " +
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
                FontSize = MapFontSize(endpoint ? 14 : 11),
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
