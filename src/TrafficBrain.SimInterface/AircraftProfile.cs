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
    double MaxTailwindKts)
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
        CruiseMach: 0.78, MaxCrosswindKts: 38, MaxTailwindKts: 10);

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
        CruiseMach: 0.85, MaxCrosswindKts: 40, MaxTailwindKts: 10);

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
        CruiseMach: 0.785, MaxCrosswindKts: 36, MaxTailwindKts: 10);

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
        CruiseMach: 0.78, MaxCrosswindKts: 32, MaxTailwindKts: 10);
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

    /// Gust response follows wing loading: the same gust moves a
    /// light, lightly loaded aircraft more than a heavy one, and the
    /// same aircraft less when it carries more passengers and fuel.
    public double GustResponseFactor
    {
        get
        {
            var wingLoading = LandingWeightKg /
                Math.Max(20.0, Type.WingspanMeters * Type.WingspanMeters * 0.09);
            var reference = Type.ReferenceLandingWeightKg /
                Math.Max(20.0, Type.WingspanMeters * Type.WingspanMeters * 0.09);
            return Math.Clamp(reference / wingLoading, 0.6, 1.6);
        }
    }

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
        $"LDG dist {RequiredLandingDistanceMeters:F0} m";

    public static AircraftInstance DefaultA320 => new(
        AircraftTypeProfile.A320Neo,
        FlightLoad.Typical(AircraftTypeProfile.A320Neo));
}
