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
    double WingAreaSquareMeters = 0)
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

    /// Rough required runway lengths at the actual weight; used to
    /// judge whether a runway suits this flight, not just its type.
    public double RequiredTakeoffDistanceMeters =>
        2100.0 * Math.Pow(TakeoffWeightKg / Type.ReferenceTakeoffWeightKg, 2)
        * (Type.WingspanMeters / 35.8);

    public double RequiredLandingDistanceMeters =>
        1550.0 * Math.Pow(LandingWeightKg / Type.ReferenceLandingWeightKg, 2)
        * (Type.WingspanMeters / 35.8);

    public string LoadSheet() =>
        $"{Type.IcaoType} {Type.Model} ({Type.Airline}/{Type.CountryOfOrigin}) " +
        $"code {Type.IcaoCodeLetter}, span {Type.WingspanMeters:F1} m, " +
        $"PAX {Load.Passengers}, bags {Load.BaggageKg:F0} kg, " +
        $"cargo {Load.CargoKg:F0} kg, catering {Load.CateringKg:F0} kg, " +
        $"fuel {Load.FuelKg:F0} kg, ZFW {ZeroFuelWeightKg:F0}, " +
        $"TOW {TakeoffWeightKg:F0}, LW {LandingWeightKg:F0} kg, " +
        $"VR {RotationSpeedKts:F0} kt, VAPP {ApproachSpeedKts:F0} kt, " +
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
