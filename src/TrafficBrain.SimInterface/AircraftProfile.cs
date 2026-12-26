namespace TrafficBrain.SimInterface;

/// What the aircraft is used for; drives stand allocation. A passenger
/// airliner never parks on cargo or general-aviation stands, a freighter
/// never takes a passenger gate, and so on.
public enum AircraftRole
{
    PassengerAirliner,
    CargoAirliner,
    GeneralAviation,
    Military
}

/// Static data for one aircraft type, the way the FSLTL fleet will
/// supply it per model: dimensions, weights, reference speeds and
/// limits. Every engine (stand allocation, taxi routing, takeoff,
/// approach, wind response) reads these numbers instead of assuming
/// an A320, so an A380 and a C172 behave differently by construction.
public sealed record AircraftTypeProfile(
    string IcaoType,
    string Model,
    string Airline,
    string CountryOfOrigin,
    AircraftRole Role,
    double WingspanMeters,
    double LengthMeters,
    int Seats,
    double OperatingEmptyWeightKg,
    double MaxZeroFuelWeightKg,
    double MaxTakeoffWeightKg,
    double MaxLandingWeightKg,
    double ReferenceTakeoffWeightKg,
    double ReferenceLandingWeightKg,
    double RotationSpeedAtReferenceKts,
    double ApproachSpeedAtReferenceKts,
    double CruiseMach,
    double MaxCrosswindKts,
    double MaxTailwindKts,
    // Real wing area when known (FSLTL profiles will supply it);
    // 0 = estimate from span. Wing loading drives gust response,
    // so this must not cancel out the way span^2 did before.
    double WingAreaSquareMeters = 0,
    // Ground-service selection requires actual aircraft geometry.
    // Null means unknown: never guess a high/low door or ULD variant.
    double? ServiceDoorSillHeightMeters = null,
    double? CargoDoorSillHeightMeters = null,
    double? CargoDoorWidthMeters = null,
    string? UldCode = null,
    // Actual usable aircraft tank capacity (not MTOW-MZFW).
    double? MaxFuelCapacityKg = null)
{
    /// ICAO aerodrome code letter from wingspan: A <15 m, B <24,
    /// C <36, D <52, E <65, F <80. A320 is C, A380 is F.
    public char IcaoCodeLetter => WingspanMeters switch
    {
        < 15 => 'A',
        < 24 => 'B',
        < 36 => 'C',
        < 52 => 'D',
        < 65 => 'E',
        _ => 'F'
    };

    /// Minimum taxiway pavement width for the code letter (ICAO):
    /// C 15 m, D 18 m, E 23 m, F 25 m.
    public double MinimumTaxiwayWidthMeters => IcaoCodeLetter switch
    {
        'A' => 7.5,
        'B' => 10.5,
        'C' => 15.0,
        'D' => 18.0,
        'E' => 23.0,
        _ => 25.0
    };

    /// Nose-gear distance ahead of the reference datum, for
    /// the pushback tug cradle (Test 148). Datum sits ~48% of
    /// length from the nose (map icon convention), nose gear
    /// ~12% (A320: 4.5 m of 37.6 m), so the gear is ~36% of
    /// length ahead of datum: A320 13.5 m, B738 14.2 m,
    /// A388 26.2 m, ATR 9.8 m. Estimate per type until real
    /// gear stations are supplied with the FSLTL profiles;
    /// Jon verifies the cradle sits on the wheel in the sim.
    public double NoseGearOffsetMeters =>
        // Per-type pushback station (GSX.cfg nosegear when
        // scanned, else profile table) beats the 36% rule.
        ServicePointProfiles.TryGet(IcaoType, "pushback",
            out var pb)
            ? Math.Clamp(pb.Fwd, 2.5, 34.0)
            : Math.Clamp(0.36 * LengthMeters, 2.5, 28.0);

    /// Stand radius the aircraft needs: half the wingspan plus a
    /// wingtip clearance margin. Parking radius in the sim data is
    /// half the space the spot offers.
    public double RequiredStandRadiusMeters => WingspanMeters / 2.0 + 2.0;

    /// Comfortable taxi speed and turn behaviour scale with size:
    /// a heavy taxis slower and turns wider than a narrowbody.
    public double TaxiSpeedKts => IcaoCodeLetter switch
    {
        'A' or 'B' => 12.0,
        'C' => 10.0,
        'D' => 9.0,
        _ => 8.0
    };

    public double TaxiTurnSpeedKts => TaxiSpeedKts * 0.45;

    // ---- Approach systems, per type (Test 132) ----
    // One approach engine, parameters from the type: an ATR and an
    // A380 do not cross the threshold, flare or sink alike, and a
    // short regional runway does not take a 300 m aim point.
    // VREF at reference landing weight (VAPP carries +5 kt).
    public double ReferenceVrefKts => ApproachSpeedAtReferenceKts - 5.0;

    /// ICAO approach category by VREF: A <91, B 91-120, C 121-140,
    /// D 141-165, E >=166 kt. Fixed per type, not per flight.
    public char ApproachCategory => ReferenceVrefKts switch
    {
        < 91 => 'A',
        < 121 => 'B',
        < 141 => 'C',
        < 166 => 'D',
        _ => 'E'
    };

    /// Eye-to-wheel height on approach, estimated from fuselage
    /// length anchored on published values: A320 7.25 m (37.6 m),
    /// B747 12.28 m (70.6 m), power-law between/around them.
    /// Estimate, to refine per type against manuals.
    public double EyeToWheelHeightMeters => Math.Clamp(
        7.25 * Math.Pow(Math.Max(8.0, LengthMeters) / 37.6, 0.84),
        2.5, 14.0);

    /// Wheel height over the threshold on the 3 deg path. Bigger
    /// types (higher cockpit, longer gear) cross higher so the
    /// wheels still clear; A320-class keeps the classic ~50 ft.
    public double WheelThresholdCrossingHeightFt => Math.Max(
        ApproachCategory switch
        {
            'A' => 25.0,
            'B' => 35.0,
            'C' => 50.0,
            'D' => 55.0,
            _ => 60.0
        },
        // High cockpit (EWH >= 8 m, heavies): cross higher still
        // or the wheels clip the threshold on the eye path.
        EyeToWheelHeightMeters >= 11.0 ? 60.0 :
        EyeToWheelHeightMeters >= 8.0 ? 55.0 : 0.0);

    /// Eye height over the threshold (MEHT-style): wheel TCH plus
    /// eye-to-wheel. A320: 50 ft + 23.8 ft = ~74 ft.
    public double EyeThresholdCrossingHeightFt =>
        WheelThresholdCrossingHeightFt +
        EyeToWheelHeightMeters * 3.28084;

    /// Aim point past the threshold for this type on a runway of
    /// the given length: where the 3 deg path through wheel TCH
    /// meets the pavement, pulled in on short runways so the
    /// touchdown zone stays usable, never beyond 350 m.
    public double AimPointMeters(double runwayLengthMeters)
    {
        var geometric = WheelThresholdCrossingHeightFt / 3.28084 /
                        Math.Tan(3.0 * Math.PI / 180.0);
        var cap = Math.Min(350.0,
            Math.Max(120.0, runwayLengthMeters * 0.18));
        return Math.Clamp(geometric, 120.0, cap);
    }

    /// Radio-altitude height where the flare starts: faster and
    /// heavier types begin higher (more energy to kill, longer
    /// gear). A320-class ~50 ft RA.
    public double FlareHeightFt => Math.Max(
        ApproachCategory switch
        {
            'A' => 25.0,
            'B' => 35.0,
            'C' => 50.0,
            'D' => 55.0,
            _ => 60.0
        },
        EyeToWheelHeightMeters >= 11.0 ? 60.0 :
        EyeToWheelHeightMeters >= 8.0 ? 55.0 : 0.0);

    /// Touchdown sink the flare schedules to, fpm.
    public double TouchdownSinkFpm => ApproachCategory switch
    {
        'A' => 100.0,
        'B' => 120.0,
        'C' => 140.0,
        'D' => 170.0,
        _ => 190.0
    };

    /// Stabilized-approach sink limit: the 3 deg glide sink at
    /// VREF (VREF x ~5.3 fpm/kt) with 35% margin, floored/capped.
    /// A320 VREF 133 -> ~935 fpm; a heavy at 150 -> ~1055.
    public double StabilizedSinkLimitFpm => Math.Clamp(
        ReferenceVrefKts * 5.31 * 1.35, 650.0, 1200.0);

    public static AircraftTypeProfile A320Neo => new(
        "A20N", "Airbus A320neo", "Generic", "EU",
        AircraftRole.PassengerAirliner,
        WingspanMeters: 35.8, LengthMeters: 37.6, Seats: 186,
        OperatingEmptyWeightKg: 42600, MaxZeroFuelWeightKg: 62500,
        MaxTakeoffWeightKg: 79000, MaxLandingWeightKg: 67400,
        ReferenceTakeoffWeightKg: 68000,
        ReferenceLandingWeightKg: 60000,
        RotationSpeedAtReferenceKts: 145,
        ApproachSpeedAtReferenceKts: 138,
        CruiseMach: 0.78, MaxCrosswindKts: 38, MaxTailwindKts: 10,
        WingAreaSquareMeters: 122.6);

    public static AircraftTypeProfile A380 => new(
        "A388", "Airbus A380-800", "Generic", "EU",
        AircraftRole.PassengerAirliner,
        WingspanMeters: 79.8, LengthMeters: 72.7, Seats: 525,
        OperatingEmptyWeightKg: 277000, MaxZeroFuelWeightKg: 361000,
        MaxTakeoffWeightKg: 575000, MaxLandingWeightKg: 394000,
        ReferenceTakeoffWeightKg: 490000,
        ReferenceLandingWeightKg: 360000,
        RotationSpeedAtReferenceKts: 155,
        ApproachSpeedAtReferenceKts: 145,
        CruiseMach: 0.85, MaxCrosswindKts: 40, MaxTailwindKts: 10,
        WingAreaSquareMeters: 845.0);

    public static AircraftTypeProfile B737800 => new(
        "B738", "Boeing 737-800", "Generic", "US",
        AircraftRole.PassengerAirliner,
        WingspanMeters: 35.8, LengthMeters: 39.5, Seats: 189,
        OperatingEmptyWeightKg: 41400, MaxZeroFuelWeightKg: 61688,
        MaxTakeoffWeightKg: 79016, MaxLandingWeightKg: 65317,
        ReferenceTakeoffWeightKg: 68000,
        ReferenceLandingWeightKg: 58000,
        RotationSpeedAtReferenceKts: 147,
        ApproachSpeedAtReferenceKts: 140,
        CruiseMach: 0.785, MaxCrosswindKts: 36, MaxTailwindKts: 10,
        WingAreaSquareMeters: 125.0);

    public static AircraftTypeProfile E190 => new(
        "E190", "Embraer E190", "Generic", "BR",
        AircraftRole.PassengerAirliner,
        WingspanMeters: 28.7, LengthMeters: 36.2, Seats: 114,
        OperatingEmptyWeightKg: 27800, MaxZeroFuelWeightKg: 40800,
        MaxTakeoffWeightKg: 51800, MaxLandingWeightKg: 44000,
        ReferenceTakeoffWeightKg: 46000,
        ReferenceLandingWeightKg: 40000,
        RotationSpeedAtReferenceKts: 138,
        ApproachSpeedAtReferenceKts: 130,
        CruiseMach: 0.78, MaxCrosswindKts: 32, MaxTailwindKts: 10,
        WingAreaSquareMeters: 92.5);
}

/// One flight's load: passengers, bags, cargo, catering and fuel.
/// This is what makes the same aircraft take off, land and ride gusts
/// differently on every flight.
public sealed record FlightLoad(
    int Passengers,
    double BaggageKg,
    double CargoKg,
    double CateringKg,
    double FuelKg,
    double LandingFuelKg)
{
    public double PayloadKg =>
        Passengers * 84.0 + BaggageKg + CargoKg + CateringKg;

    public static FlightLoad Typical(AircraftTypeProfile type) => new(
        Passengers: (int)(type.Seats * 0.85),
        BaggageKg: type.Seats * 0.85 * 16.0,
        CargoKg: 800,
        CateringKg: 450,
        FuelKg: 6500,
        LandingFuelKg: 2800);

    /// A plausible random load for a sector: load factor, bags per
    /// passenger, catering and fuel all vary, so no two flights of
    /// the same aircraft weigh the same.
    public static FlightLoad Random(
        AircraftTypeProfile type, Random random, double sectorKm)
    {
        var loadFactor = 0.55 + random.NextDouble() * 0.45;
        var passengers = (int)Math.Round(type.Seats * loadFactor);
        var baggage = passengers * (10.0 + random.NextDouble() * 14.0);
        var cargo = random.NextDouble() * 1800.0;
        var catering = 250.0 + passengers * (1.5 + random.NextDouble() * 2.0);
        // Rough sector fuel: taxi + trip + reserves, scaled by size.
        var sizeFactor = type.MaxTakeoffWeightKg / 79000.0;
        var fuel = (2200.0 + sectorKm * 3.2) * sizeFactor *
                   (0.9 + random.NextDouble() * 0.25);
        var landingFuel = fuel * (0.35 + random.NextDouble() * 0.2);
        return new FlightLoad(passengers, baggage, cargo, catering,
                              fuel, landingFuel);
    }
}

/// A type plus a load: the numbers every engine actually flies with.
public sealed record AircraftInstance(
    AircraftTypeProfile Type, FlightLoad Load)
{
    public double ZeroFuelWeightKg =>
        Math.Min(Type.OperatingEmptyWeightKg + Load.PayloadKg,
                 Type.MaxZeroFuelWeightKg);

    public double TakeoffWeightKg =>
        Math.Min(ZeroFuelWeightKg + Load.FuelKg, Type.MaxTakeoffWeightKg);

    public double LandingWeightKg =>
        Math.Min(ZeroFuelWeightKg + Load.LandingFuelKg,
                 Type.MaxLandingWeightKg);

    /// Speeds scale with the square root of weight, like real V-speeds.
    public double RotationSpeedKts => Type.RotationSpeedAtReferenceKts *
        Math.Sqrt(TakeoffWeightKg / Type.ReferenceTakeoffWeightKg);

    public double LiftoffSpeedKts => RotationSpeedKts + 7.0;

    /// V2, takeoff safety speed: VR + 10 kt (typical narrowbody
    /// spread; heavies similar). Climbed at after liftoff.
    public double V2SpeedKts => RotationSpeedKts + 10.0;

    /// VMCG approximation: minimum control speed on ground, floor
    /// for V1. ~0.82 VR for typical twins; estimate per type class.
    public double VmcgKts => RotationSpeedKts * 0.82;

    // ---- Takeoff performance / V1 (Test 133) ----
    // One engine, parameters from type + load: acceleration model
    // matches UpdateTakeoff, RTO braking is autobrake MAX plus
    // spoilers/reverse. V1 is the balanced-field speed for the
    // runway actually available: accelerate to V1 and stop, or
    // continue past V1 and lift off, both inside the pavement.
    public sealed record TakeoffPerformance(
        double V1Kts, double VrKts, double V2Kts,
        double AvailableMeters, double AccelStopMeters,
        double AccelGoMeters, bool Sufficient, string Note);

    private double AccelMs2(double iasKt, double gradient) =>
        Math.Max(1.0, 4.5 * AccelerationFactor *
            (1.0 - iasKt / 240.0) - 9.81 * gradient);

    /// Ground distance to accelerate from rest to a ground speed,
    /// integrating the same accel model the roll uses. Headwind
    /// means the wing reaches IAS at lower ground speed.
    private double AccelDistanceMeters(double groundKt,
        double headwindKt, double gradient)
    {
        double dist = 0, v = 0;
        var target = Math.Max(0, groundKt) * 0.514444;
        while (v < target)
        {
            var ias = v / 0.514444 + headwindKt;
            var a = AccelMs2(Math.Max(0, ias), gradient);
            var dv = Math.Min(0.5, target - v);
            dist += v * dv / a + dv * dv / (2 * a);
            v += dv;
        }
        return dist;
    }

    /// RTO stopping distance from a ground speed: 2 s recognition/
    /// transition at speed, then autobrake MAX ~3.2 m/s2 plus
    /// spoiler/reverse drag, slope helps uphill, hurts downhill.
    public double RtoStopDistanceMeters(double groundKt,
        double gradient)
    {
        var v = Math.Max(0, groundKt) * 0.514444;
        var decel = Math.Max(1.5, 3.2 + 9.81 * gradient);
        return v * 2.0 + v * v / (2 * decel);
    }

    public TakeoffPerformance ComputeTakeoffPerformance(
        double availableMeters, double headwindKt, double gradient)
    {
        var vr = RotationSpeedKts;
        var vrGround = Math.Max(0, vr - headwindKt);
        // Accel-go: to VR plus rotation/liftoff segment (~3 s).
        var accelGo = AccelDistanceMeters(vrGround, headwindKt,
                          gradient) + vrGround * 0.514444 * 3.0;
        double AccelStop(double v1Ias)
        {
            var g = Math.Max(0, v1Ias - headwindKt);
            return AccelDistanceMeters(g, headwindKt, gradient) +
                   RtoStopDistanceMeters(g, gradient);
        }
        // Balanced V1: highest speed whose accel-stop fits.
        double v1 = vr;
        if (AccelStop(vr) > availableMeters)
        {
            double lo = 0, hi = vr;
            for (int i = 0; i < 40; i++)
            {
                var mid = (lo + hi) / 2;
                if (AccelStop(mid) <= availableMeters) lo = mid;
                else hi = mid;
            }
            v1 = lo;
        }
        var sufficient = accelGo <= availableMeters &&
                         v1 >= VmcgKts;
        var note = !sufficient
            ? (accelGo > availableMeters
                ? "accel-go exceeds runway"
                : "balanced V1 below VMCG")
            : (v1 >= vr - 0.5 ? "V1 = VR, field not limiting"
                               : "balanced field");
        // V1 never below VMCG in operation; if balanced is lower
        // the field is insufficient, flagged above.
        v1 = Math.Clamp(Math.Max(v1, Math.Min(VmcgKts, vr)), 0, vr);
        return new TakeoffPerformance(v1, vr, V2SpeedKts,
            availableMeters, AccelStop(v1), accelGo, sufficient,
            note);
    }

    public double ApproachSpeedKts => Type.ApproachSpeedAtReferenceKts *
        Math.Sqrt(LandingWeightKg / Type.ReferenceLandingWeightKg);

    /// Heavier than reference accelerates slower and climbs shallower.
    public double AccelerationFactor => Math.Clamp(
        Type.ReferenceTakeoffWeightKg / TakeoffWeightKg, 0.7, 1.3);

    public double ClimbFactor => Math.Clamp(
        Type.ReferenceTakeoffWeightKg / TakeoffWeightKg, 0.75, 1.25);

    /// Wing area: real value when the profile supplies it, else a
    /// span/aspect-ratio estimate (AR ~9.8 for a typical airliner).
    public double WingAreaSquareMeters => Type.WingAreaSquareMeters > 0
        ? Type.WingAreaSquareMeters
        : Type.WingspanMeters * Type.WingspanMeters / 9.8;

    /// Real wing loading at landing weight, kg/m2. A320 ~490,
    /// B738 ~465, E190 ~430, A380 ~425, a C172 ~65: this spread is
    /// what makes types ride gusts differently. (The old factor
    /// divided by span^2 in numerator and denominator, which
    /// cancelled: every type responded identically at equal load
    /// fraction. Found in the 2026-12-22 night audit.)
    public double WingLoadingKgPerSquareMeter =>
        LandingWeightKg / Math.Max(8.0, WingAreaSquareMeters);

    /// Vertical gust response: delta-n from a gust is inversely
    /// proportional to wing loading. Normalised so a typical A320
    /// at typical landing weight is ~1.0; the same aircraft light
    /// responds more, heavy less, a light GA type much more.
    public double VerticalGustFactor => Math.Clamp(
        Math.Sqrt(490.0 / Math.Max(40.0, WingLoadingKgPerSquareMeter)),
        0.55, 2.4);

    /// Roll response: span averages the lateral gust gradient out
    /// and roll inertia grows with size, so a widebody rolls less
    /// and slower than a regional jet in the same gust.
    public double RollResponseFactor => Math.Clamp(
        36.0 / Math.Max(10.0, Type.WingspanMeters), 0.45, 1.7);

    /// Pitch response follows fuselage length the same way.
    public double PitchResponseFactor => Math.Clamp(
        38.0 / Math.Max(8.0, Type.LengthMeters), 0.5, 1.8);

    /// Back-compat alias: existing callers meant vertical response.
    public double GustResponseFactor => VerticalGustFactor;

    /// Required runway lengths at the actual weight; used to judge
    /// whether a runway suits this flight, not just its type.
    /// Test 194: per-type reference distance from the catalog
    /// scaled by weight^2. The old span formula asked ~4,700 m of
    /// an A380 and ~3,800 m of a 777 (span is not performance),
    /// which made every heavy "not fit" a 3,900 m runway.
    // Test 199: ForType(Type), not GetOrDefault(code): cargo
    // variants (B77LF) resolve to their freighter entry and
    // unknown/ExtraTypes (C172) get MTOW-interpolated
    // distances, never the silent A320 fallback.
    public double RequiredTakeoffDistanceMeters =>
        AircraftProfileCatalog.ForType(Type)
            .RequiredTakeoffDistanceAtReferenceMeters *
        Math.Pow(TakeoffWeightKg / Type.ReferenceTakeoffWeightKg, 2);

    public double RequiredLandingDistanceMeters =>
        AircraftProfileCatalog.ForType(Type)
            .RequiredLandingDistanceAtReferenceMeters *
        Math.Pow(LandingWeightKg / Type.ReferenceLandingWeightKg, 2);

    /// Test 194 (Jon, EGLL screenshot): the departure entry point
    /// is not the same for every aircraft. A heavy at weight uses
    /// the full length (holding at the runway end, backtrack if
    /// the only entry joins past the threshold); a medium may
    /// accept an intersection departure only when the runway
    /// remaining from that entry still covers its required
    /// distance at this weight plus planning margin and buffer.
    public enum DepartureEntryKind { FullLength, Intersection }

    public sealed record DepartureEntryRequirement(
        DepartureEntryKind Kind,
        double PlanningRequiredMeters,
        double IntersectionBufferMeters,
        double MaxJoinAlongMeters,
        string Reason)
    {
        public bool FullLength =>
            Kind == DepartureEntryKind.FullLength;
    }

    public DepartureEntryRequirement PlanDepartureEntry(
        double runwayLengthMeters)
    {
        var planning = RequiredTakeoffDistanceMeters * 1.15;
        // ICAO Heavy wake threshold is 136 t MTOW; code E/F span
        // and a heavy actual TOW say the same operationally.
        var heavy = Type.MaxTakeoffWeightKg >= 136000.0 ||
                    TakeoffWeightKg >= 136000.0 ||
                    Type.WingspanMeters >= 52.0;
        var needsMostOfRunway = runwayLengthMeters > 0 &&
            planning > 0.72 * runwayLengthMeters;
        if (heavy || needsMostOfRunway)
            return new DepartureEntryRequirement(
                DepartureEntryKind.FullLength, planning, 0.0,
                // Join at the threshold end: a few metres of
                // line-up loss, never an intersection start.
                150.0,
                heavy
                    ? $"heavy {TakeoffWeightKg / 1000.0:F0} t: " +
                      "pista completa"
                    : $"requiere {planning:F0} de " +
                      $"{runwayLengthMeters:F0} m: pista completa");
        var buffer = Math.Max(120.0, 0.07 * planning);
        return new DepartureEntryRequirement(
            DepartureEntryKind.Intersection, planning, buffer,
            Math.Max(150.0,
                runwayLengthMeters - planning - buffer),
            $"intersección si quedan >= {planning + buffer:F0} m");
    }

    public string LoadSheet() =>
        $"{Type.IcaoType} {Type.Model} ({Type.Airline}/{Type.CountryOfOrigin}) " +
        $"code {Type.IcaoCodeLetter}, span {Type.WingspanMeters:F1} m, " +
        $"PAX {Load.Passengers}, bags {Load.BaggageKg:F0} kg, " +
        $"cargo {Load.CargoKg:F0} kg, catering {Load.CateringKg:F0} kg, " +
        $"fuel {Load.FuelKg:F0} kg, ZFW {ZeroFuelWeightKg:F0}, " +
        $"TOW {TakeoffWeightKg:F0}, LW {LandingWeightKg:F0} kg, " +
        $"VR {RotationSpeedKts:F0} kt, V2 {V2SpeedKts:F0} kt, VAPP {ApproachSpeedKts:F0} kt, " +
        $"TO dist {RequiredTakeoffDistanceMeters:F0} m, " +
        $"LDG dist {RequiredLandingDistanceMeters:F0} m, " +
        $"app cat {Type.ApproachCategory}, " +
        $"EWH {Type.EyeToWheelHeightMeters:F1} m, " +
        $"wheel TCH {Type.WheelThresholdCrossingHeightFt:F0} ft, " +
        $"flare {Type.FlareHeightFt:F0} ft RA";

    public static AircraftInstance DefaultA320 => new(
        AircraftTypeProfile.A320Neo,
        FlightLoad.Typical(AircraftTypeProfile.A320Neo));
}
