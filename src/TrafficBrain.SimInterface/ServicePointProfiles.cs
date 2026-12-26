namespace TrafficBrain.SimInterface;

/// Test 159: per-type service/door stations in the aircraft
/// frame (Fwd = metres ahead of datum, Right = metres to
/// starboard), adapted from the RampFlow profile data Jon
/// supplied for the FSLTL models. Own table/code; only the
/// measured door/service coordinates are carried over, so a
/// catering truck docks at the real rear door of each type
/// instead of a length fraction that misses on many types.
public static class ServicePointProfiles
{
    public readonly record struct Point(double Fwd, double Right);

    private static readonly Dictionary<string,
        Dictionary<string, Point>> Table = new()
    {
        ["A318"] = new() { ["doorL1"] = new(10.38, -2.60), ["doorL2"] = new(-6.92, -2.60), ["doorR1"] = new(10.38, 2.60), ["gpu"] = new(10.11, 5.96), ["stairs"] = new(11.22, -6.01), ["rearStairs"] = new(-9.13, -5.71), ["cateringRear"] = new(-10.16, 1.78), ["cargoForward"] = new(5.14, 4.51), ["cargoAft"] = new(-9.43, 3.50), ["fuel"] = new(-2.49, 9.31), ["bus"] = new(7.29, -15.31), ["pushback"] = new(10.06, 0.00) },
        ["A319"] = new() { ["doorL1"] = new(9.13, -2.49), ["doorL2"] = new(-7.44, -2.60), ["doorR1"] = new(11.17, 2.60), ["gpu"] = new(9.97, 5.85), ["stairs"] = new(9.97, -5.90), ["rearStairs"] = new(-9.83, -5.60), ["cateringRear"] = new(-10.94, 1.70), ["cargoForward"] = new(5.43, 4.51), ["cargoAft"] = new(-14.12, 3.43), ["fuel"] = new(-2.69, 9.45), ["bus"] = new(7.17, -16.00), ["pushback"] = new(9.92, -0.03) },
        // alias A19N -> A319 resolved below
        ["A320"] = new() { ["doorL1"] = new(12.40, -2.60), ["doorL2"] = new(-8.27, -2.60), ["doorR1"] = new(12.40, 2.60), ["gpu"] = new(14.86, 5.43), ["stairs"] = new(11.40, -5.70), ["rearStairs"] = new(-12.37, -5.60), ["cateringRear"] = new(-13.17, 1.70), ["cargoForward"] = new(7.01, 4.50), ["cargoAft"] = new(-11.27, 3.50), ["fuel"] = new(-2.92, 10.88), ["bus"] = new(6.40, -15.00), ["pushback"] = new(11.40, -0.00) },
        // alias A20N -> A320 resolved below
        // alias A32 -> A320 resolved below
        ["A321"] = new() { ["doorL1"] = new(14.69, -2.60), ["doorL2"] = new(-9.79, -2.60), ["doorR1"] = new(14.69, 2.60), ["gpu"] = new(16.42, 5.71), ["stairs"] = new(14.69, -3.20), ["rearStairs"] = new(-15.89, -5.80), ["cateringRear"] = new(-16.79, 1.80), ["cargoForward"] = new(10.34, 4.80), ["cargoAft"] = new(-13.35, 3.50), ["fuel"] = new(-2.23, 8.95), ["bus"] = new(2.69, -22.34), ["pushback"] = new(15.42, -0.01) },
        // alias A21N -> A321 resolved below
        ["A332"] = new() { ["doorL1"] = new(19.41, -3.60), ["doorL2"] = new(-12.94, -3.60), ["doorR1"] = new(19.41, 3.60), ["gpu"] = new(11.85, -4.99), ["stairs"] = new(21.41, -6.20), ["rearStairs"] = new(-16.08, -6.41), ["cateringRear"] = new(-16.63, 5.20), ["cargoForward"] = new(20.59, 5.45), ["cargoAft"] = new(-17.64, 4.50), ["fuel"] = new(-0.51, 23.11), ["bus"] = new(9.41, -26.26), ["pushback"] = new(21.98, -0.04) },
        ["A333"] = new() { ["doorL1"] = new(21.01, -3.60), ["doorL2"] = new(-14.01, -3.60), ["doorR1"] = new(21.01, 3.60), ["gpu"] = new(16.26, -4.99), ["stairs"] = new(23.01, -6.20), ["rearStairs"] = new(-17.41, -6.41), ["cateringRear"] = new(-18.01, 5.20), ["cargoForward"] = new(21.17, 5.45), ["cargoAft"] = new(-19.10, 4.50), ["fuel"] = new(-0.24, 23.11), ["bus"] = new(13.01, -26.26), ["pushback"] = new(25.22, -0.04) },
        // alias A33 -> A333 resolved below
        // alias A330 -> A333 resolved below
        ["A339"] = new() { ["doorL1"] = new(21.01, -3.60), ["doorL2"] = new(-14.01, -3.60), ["doorR1"] = new(21.01, 3.60), ["gpu"] = new(12.73, -5.00), ["stairs"] = new(21.01, -4.20), ["rearStairs"] = new(-23.61, -5.00), ["cateringRear"] = new(-23.61, 2.10), ["cargoForward"] = new(16.94, 5.20), ["cargoAft"] = new(-19.10, 4.50), ["fuel"] = new(-5.18, 15.00), ["bus"] = new(17.01, -17.00), ["pushback"] = new(19.87, -0.10) },
        // alias A338 -> A339 resolved below
        ["A343"] = new() { ["doorL1"] = new(21.02, -3.60), ["doorL2"] = new(-14.01, -3.60), ["doorR1"] = new(21.02, 3.60), ["gpu"] = new(16.26, -4.61), ["stairs"] = new(21.02, -4.20), ["rearStairs"] = new(-17.22, -8.25), ["cateringRear"] = new(-14.01, 5.20), ["cargoForward"] = new(21.50, 5.18), ["cargoAft"] = new(-19.11, 4.50), ["fuel"] = new(0.14, 14.37), ["bus"] = new(14.02, -15.00), ["pushback"] = new(25.22, -0.04) },
        // alias A342 -> A343 resolved below
        // alias A340 -> A343 resolved below
        ["A346"] = new() { ["doorL1"] = new(24.87, -3.60), ["doorL2"] = new(-16.58, -3.60), ["doorR1"] = new(24.87, 3.60), ["gpu"] = new(23.07, -5.00), ["stairs"] = new(24.87, -4.20), ["rearStairs"] = new(-19.58, -7.60), ["cateringRear"] = new(-16.58, 5.20), ["cargoForward"] = new(26.41, 7.97), ["cargoAft"] = new(-22.61, 4.50), ["fuel"] = new(-3.77, 15.86), ["bus"] = new(24.87, -35.00), ["pushback"] = new(30.06, -0.04) },
        // alias A345 -> A346 resolved below
        ["A359"] = new() { ["doorL1"] = new(22.04, -3.60), ["doorL2"] = new(-14.70, -3.60), ["doorR1"] = new(22.04, 3.60), ["gpu"] = new(16.36, -5.00), ["stairs"] = new(22.04, -4.20), ["rearStairs"] = new(-18.24, -6.70), ["cateringRear"] = new(-21.25, 2.43), ["cargoForward"] = new(20.69, 5.82), ["cargoAft"] = new(-20.04, 4.50), ["fuel"] = new(-2.34, 16.19), ["bus"] = new(-3.96, -38.00), ["pushback"] = new(26.91, 0.02) },
        // alias A350 -> A359 resolved below
        ["A35K"] = new() { ["doorL1"] = new(24.35, -3.60), ["doorL2"] = new(-16.23, -3.60), ["doorR1"] = new(24.35, 3.60), ["gpu"] = new(14.76, -5.00), ["stairs"] = new(24.20, -6.91), ["rearStairs"] = new(-26.25, -6.41), ["cateringRear"] = new(-27.43, 2.50), ["cargoForward"] = new(16.86, 5.44), ["cargoAft"] = new(-22.14, 4.50), ["fuel"] = new(-6.35, 17.64), ["bus"] = new(15.35, -16.00), ["pushback"] = new(24.60, 0.06) },
        ["A388"] = new() { ["doorL1"] = new(24.00, -4.20), ["doorL2"] = new(-16.00, -4.20), ["doorR1"] = new(24.00, 4.20), ["gpu"] = new(14.48, -4.01), ["stairs"] = new(24.00, -4.80), ["rearStairs"] = new(-16.44, -7.15), ["cateringRear"] = new(-17.60, 3.20), ["cargoForward"] = new(23.73, 5.70), ["cargoAft"] = new(-21.82, 5.10), ["fuel"] = new(1.06, 20.53), ["bus"] = new(6.00, -35.60), ["pushback"] = new(31.44, 0.13) },
        // alias A380 -> A388 resolved below
        ["AT45"] = new() { ["doorL1"] = new(7.48, -2.00), ["doorL2"] = new(-4.99, -2.00), ["doorR1"] = new(7.48, 2.00), ["gpu"] = new(8.30, 4.64), ["stairs"] = new(7.48, -2.60), ["rearStairs"] = new(-8.99, -5.00), ["cateringRear"] = new(-9.67, 1.19), ["cargoForward"] = new(7.48, -4.00), ["cargoAft"] = new(-6.80, 2.90), ["fuel"] = new(-1.34, 8.50), ["bus"] = new(-7.85, -16.45), ["pushback"] = new(8.84, -0.00) },
        // alias AT43 -> AT45 resolved below
        // alias AT46 -> AT45 resolved below
        ["AT76"] = new() { ["doorL1"] = new(8.97, -2.00), ["doorL2"] = new(-5.98, -2.00), ["doorR1"] = new(8.97, 2.00), ["gpu"] = new(9.74, 4.64), ["stairs"] = new(8.97, -2.60), ["rearStairs"] = new(-10.79, -5.00), ["cateringRear"] = new(-11.60, 1.19), ["cargoForward"] = new(8.97, -4.00), ["cargoAft"] = new(-8.15, 2.90), ["fuel"] = new(-1.61, 8.99), ["bus"] = new(-9.41, -17.70), ["pushback"] = new(10.72, -0.00) },
        // alias AT72 -> AT76 resolved below
        // alias AT75 -> AT76 resolved below
        ["B733"] = new() { ["doorL1"] = new(11.02, -2.60), ["doorL2"] = new(-7.35, -2.60), ["doorR1"] = new(11.02, 2.60), ["gpu"] = new(13.24, 5.24), ["stairs"] = new(11.02, -3.20), ["rearStairs"] = new(-13.25, -5.60), ["cateringRear"] = new(-14.25, 1.55), ["cargoForward"] = new(7.71, 4.60), ["cargoAft"] = new(-10.02, 3.50), ["fuel"] = new(-1.97, 9.72), ["bus"] = new(12.89, -19.33), ["pushback"] = new(9.88, 0.03) },
        // alias B734 -> B733 resolved below
        // alias B735 -> B733 resolved below
        ["B737"] = new() { ["doorL1"] = new(11.10, -2.60), ["doorL2"] = new(-7.40, -2.60), ["doorR1"] = new(11.10, 2.60), ["gpu"] = new(10.81, 5.96), ["stairs"] = new(11.94, -6.01), ["rearStairs"] = new(-9.77, -5.71), ["cateringRear"] = new(-10.87, 1.78), ["cargoForward"] = new(5.41, 4.51), ["cargoAft"] = new(-10.09, 3.50), ["fuel"] = new(-2.67, 9.34), ["bus"] = new(12.80, -15.40), ["pushback"] = new(9.98, 0.03) },
        // alias B736 -> B737 resolved below
        ["B738"] = new() { ["doorL1"] = new(13.03, -2.60), ["doorL2"] = new(-8.68, -2.60), ["doorR1"] = new(13.03, 2.60), ["gpu"] = new(14.45, 5.26), ["stairs"] = new(12.35, -6.11), ["rearStairs"] = new(-13.48, -5.30), ["cateringRear"] = new(-14.38, 1.60), ["cargoForward"] = new(7.74, 4.50), ["cargoAft"] = new(-11.84, 3.50), ["fuel"] = new(-4.16, 11.69), ["bus"] = new(15.03, -19.00), ["pushback"] = new(13.02, 0.00) },
        // alias B38M -> B738 resolved below
        // alias 737 -> B738 resolved below
        // alias B737NG -> B738 resolved below
        ["B739"] = new() { ["doorL1"] = new(13.90, -2.60), ["doorL2"] = new(-9.26, -2.60), ["doorR1"] = new(13.90, 2.60), ["gpu"] = new(12.61, 5.26), ["stairs"] = new(13.22, -6.11), ["rearStairs"] = new(-14.38, -5.30), ["cateringRear"] = new(-15.34, 1.60), ["cargoForward"] = new(8.05, 4.50), ["cargoAft"] = new(-12.63, 3.50), ["fuel"] = new(-1.24, 11.69), ["bus"] = new(17.23, -19.00), ["pushback"] = new(14.43, 0.03) },
        // alias B39M -> B739 resolved below
        ["B744"] = new() { ["doorL1"] = new(23.32, -4.20), ["doorL2"] = new(-15.55, -4.20), ["doorR1"] = new(23.32, 4.20), ["gpu"] = new(14.13, -5.60), ["stairs"] = new(23.32, -4.80), ["rearStairs"] = new(-20.05, -6.20), ["cateringRear"] = new(-21.15, 2.80), ["cargoForward"] = new(19.08, 5.80), ["cargoAft"] = new(-21.20, 5.10), ["fuel"] = new(-3.53, 16.11), ["bus"] = new(17.32, -27.60), ["pushback"] = new(24.16, 0.09) },
        // alias B743 -> B744 resolved below
        // alias 747 -> B744 resolved below
        // alias B747 -> B744 resolved below
        ["B748"] = new() { ["doorL1"] = new(25.16, -4.20), ["doorL2"] = new(-16.77, -4.20), ["doorR1"] = new(25.16, 4.20), ["gpu"] = new(15.04, -5.60), ["stairs"] = new(25.16, -4.80), ["rearStairs"] = new(-21.64, -6.20), ["cateringRear"] = new(-22.83, 2.80), ["cargoForward"] = new(19.75, 5.80), ["cargoAft"] = new(-22.88, 5.10), ["fuel"] = new(-3.81, 16.77), ["bus"] = new(18.44, -29.22), ["pushback"] = new(28.27, 0.09) },
        ["B74F"] = new() { ["doorL1"] = new(23.32, -3.60), ["doorL2"] = new(-15.55, -3.60), ["doorR1"] = new(23.32, 3.60), ["gpu"] = new(13.94, -5.00), ["stairs"] = new(23.32, -4.20), ["cateringRear"] = new(-21.15, 2.40), ["cargoForward"] = new(19.08, 5.20), ["cargoAft"] = new(-21.20, 4.50), ["fuel"] = new(-3.53, 15.71), ["bus"] = new(23.32, -14.00), ["pushback"] = new(22.61, 0.00) },
        // alias B748F -> B74F resolved below
        ["B752"] = new() { ["doorL1"] = new(15.62, -2.60), ["doorL2"] = new(-10.41, -2.60), ["doorR1"] = new(15.62, 2.60), ["gpu"] = new(16.22, 5.71), ["stairs"] = new(15.62, -3.20), ["rearStairs"] = new(-16.89, -5.80), ["cateringRear"] = new(-17.85, 1.80), ["cargoForward"] = new(10.68, 4.80), ["cargoAft"] = new(-14.20, 3.50), ["fuel"] = new(-2.37, 9.18), ["bus"] = new(2.58, -23.46), ["pushback"] = new(15.14, 0.00) },
        // alias B753 -> B752 resolved below
        // alias 757 -> B752 resolved below
        // alias B757 -> B752 resolved below
        ["B763"] = new() { ["doorL1"] = new(18.13, -3.60), ["doorL2"] = new(-12.09, -3.60), ["doorR1"] = new(18.13, 3.60), ["gpu"] = new(10.98, -5.00), ["stairs"] = new(18.13, -4.20), ["rearStairs"] = new(-19.84, -5.60), ["cateringRear"] = new(-12.09, 5.20), ["cargoForward"] = new(6.59, 4.50), ["cargoAft"] = new(-16.49, 4.50), ["fuel"] = new(0.31, 20.59), ["bus"] = new(18.15, -12.21), ["pushback"] = new(17.92, 0.05) },
        // alias B762 -> B763 resolved below
        // alias B764 -> B763 resolved below
        // alias 767 -> B763 resolved below
        // alias B767 -> B763 resolved below
        ["B772"] = new() { ["doorL1"] = new(21.03, -3.60), ["doorL2"] = new(-14.02, -3.60), ["doorR1"] = new(21.03, 3.60), ["gpu"] = new(12.75, -5.00), ["stairs"] = new(21.03, -4.20), ["rearStairs"] = new(-27.32, -7.30), ["cateringRear"] = new(-14.02, 5.20), ["cargoForward"] = new(17.93, 5.81), ["cargoAft"] = new(-19.12, 4.50), ["fuel"] = new(-4.19, 15.23), ["bus"] = new(21.03, -14.00), ["pushback"] = new(25.88, -0.01) },
        // alias B77L -> B772 resolved below
        ["B77F"] = new() { ["doorL1"] = new(21.03, -3.60), ["doorL2"] = new(-14.02, -3.60), ["doorR1"] = new(21.03, 3.60), ["gpu"] = new(11.06, -5.00), ["stairs"] = new(21.03, -4.20), ["cateringRear"] = new(-14.02, 5.20), ["cargoForward"] = new(17.93, 5.81), ["cargoAft"] = new(-19.12, 4.50), ["fuel"] = new(-4.19, 15.88), ["bus"] = new(21.03, -14.00), ["pushback"] = new(20.39, 0.00) },
        // alias B77LF -> B77F resolved below
        ["B77W"] = new() { ["doorL1"] = new(24.37, -3.60), ["doorL2"] = new(-16.25, -3.60), ["doorR1"] = new(24.37, 3.60), ["gpu"] = new(14.77, -5.00), ["stairs"] = new(24.37, -4.20), ["rearStairs"] = new(-16.83, -6.84), ["cateringRear"] = new(-17.85, 2.80), ["cargoForward"] = new(22.66, 5.30), ["cargoAft"] = new(-22.16, 4.50), ["fuel"] = new(-1.58, 14.52), ["bus"] = new(7.37, -30.00), ["pushback"] = new(30.98, -0.01) },
        // alias B773 -> B77W resolved below
        // alias B778 -> B77W resolved below
        // alias B779 -> B77W resolved below
        // alias 777 -> B77W resolved below
        // alias B777 -> B77W resolved below
        ["B788"] = new() { ["doorL1"] = new(18.72, -3.60), ["doorL2"] = new(-12.48, -3.60), ["doorR1"] = new(18.72, 3.60), ["gpu"] = new(11.34, -5.00), ["stairs"] = new(18.72, -4.20), ["rearStairs"] = new(-20.48, -5.60), ["cateringRear"] = new(-12.48, 5.20), ["cargoForward"] = new(6.81, 4.50), ["cargoAft"] = new(-17.02, 4.50), ["fuel"] = new(0.32, 25.63), ["bus"] = new(18.72, -14.00), ["pushback"] = new(19.81, -0.05) },
        ["B789"] = new() { ["doorL1"] = new(20.73, -3.60), ["doorL2"] = new(-13.82, -3.60), ["doorR1"] = new(20.73, 3.60), ["gpu"] = new(12.56, -5.00), ["stairs"] = new(20.73, -4.20), ["rearStairs"] = new(-20.82, -5.60), ["cateringRear"] = new(-13.82, 5.20), ["cargoForward"] = new(11.60, 4.99), ["cargoAft"] = new(-18.84, 4.50), ["fuel"] = new(-5.45, 16.60), ["bus"] = new(20.73, -14.00), ["pushback"] = new(22.86, 0.05) },
        // alias B78X -> B789 resolved below
        // alias 787 -> B789 resolved below
        // alias B787 -> B789 resolved below
        ["BCS1"] = new() { ["doorL1"] = new(11.55, -2.60), ["doorL2"] = new(-7.70, -2.60), ["doorR1"] = new(11.55, 2.60), ["gpu"] = new(7.00, -4.00), ["stairs"] = new(11.55, -3.20), ["cateringRear"] = new(-7.70, 4.20), ["cargoForward"] = new(4.20, 3.50), ["cargoAft"] = new(-10.50, 3.50), ["fuel"] = new(-1.75, -8.78), ["bus"] = new(11.55, -13.00), ["pushback"] = new(11.84, 0.00) },
        // alias A221 -> BCS1 resolved below
        // alias A220 -> BCS1 resolved below
        // alias BD500 -> BCS1 resolved below
        ["BCS3"] = new() { ["doorL1"] = new(12.77, -2.60), ["doorL2"] = new(-8.52, -2.60), ["doorR1"] = new(12.77, 2.60), ["gpu"] = new(14.36, 5.34), ["stairs"] = new(11.77, -5.20), ["rearStairs"] = new(-11.92, -5.60), ["cateringRear"] = new(-8.52, 4.20), ["cargoForward"] = new(8.65, 3.70), ["cargoAft"] = new(-11.61, 3.50), ["fuel"] = new(-1.94, 9.28), ["bus"] = new(0.76, -12.97), ["pushback"] = new(13.62, 0.03) },
        // alias A223 -> BCS3 resolved below
        ["C172"] = new() { ["doorL1"] = new(2.73, -1.40), ["doorL2"] = new(-1.82, -1.40), ["doorR1"] = new(2.73, 1.40), ["gpu"] = new(1.66, -2.80), ["stairs"] = new(2.73, -2.00), ["cateringRear"] = new(-1.82, 3.00), ["cargoForward"] = new(0.99, 2.30), ["cargoAft"] = new(-2.48, 2.30), ["fuel"] = new(-0.41, -2.75), ["bus"] = new(2.73, -11.80), ["pushback"] = new(2.65, 0.00) },
        // alias C152 -> C172 resolved below
        // alias C182 -> C172 resolved below
        ["C208"] = new() { ["doorL1"] = new(4.18, -2.00), ["doorL2"] = new(-2.79, -2.00), ["doorR1"] = new(4.18, 2.00), ["gpu"] = new(2.53, -3.40), ["stairs"] = new(4.18, -2.60), ["cateringRear"] = new(-2.79, 3.60), ["cargoForward"] = new(1.52, 2.90), ["cargoAft"] = new(-3.80, 2.90), ["fuel"] = new(-0.63, -3.97), ["bus"] = new(4.18, -12.40), ["pushback"] = new(4.05, 0.00) },
        // alias C20T -> C208 resolved below
        ["C25C"] = new() { ["doorL1"] = new(5.37, -1.40), ["doorL2"] = new(-3.58, -1.40), ["doorR1"] = new(5.37, 1.40), ["gpu"] = new(3.25, -2.80), ["stairs"] = new(5.37, -2.00), ["cateringRear"] = new(-3.58, 3.00), ["cargoForward"] = new(1.95, 2.30), ["cargoAft"] = new(-4.88, 2.30), ["fuel"] = new(-0.81, -3.87), ["bus"] = new(5.37, -11.80), ["pushback"] = new(5.20, 0.00) },
        // alias C25A -> C25C resolved below
        // alias C25B -> C25C resolved below
        // alias C510 -> C25C resolved below
        ["CL60"] = new() { ["doorL1"] = new(6.88, -1.40), ["doorL2"] = new(-4.59, -1.40), ["doorR1"] = new(6.88, 1.40), ["gpu"] = new(4.17, -2.80), ["stairs"] = new(6.88, -2.00), ["cateringRear"] = new(-4.59, 3.00), ["cargoForward"] = new(2.50, 2.30), ["cargoAft"] = new(-6.25, 2.30), ["fuel"] = new(-1.04, -4.90), ["bus"] = new(6.88, -11.80), ["pushback"] = new(6.67, 0.00) },
        // alias CL30 -> CL60 resolved below
        // alias CL35 -> CL60 resolved below
        ["CRJ2"] = new() { ["doorL1"] = new(8.83, -2.10), ["doorL2"] = new(-5.89, -2.10), ["doorR1"] = new(8.83, 2.10), ["gpu"] = new(9.62, 4.74), ["stairs"] = new(8.83, -2.70), ["rearStairs"] = new(-10.62, -5.10), ["cateringRear"] = new(-11.42, 1.25), ["cargoForward"] = new(-6.69, -3.20), ["cargoAft"] = new(-8.03, 3.00), ["fuel"] = new(-1.58, 7.89), ["bus"] = new(-9.26, -14.78), ["pushback"] = new(8.57, 0.00) },
        // alias CRJ1 -> CRJ2 resolved below
        ["CRJ7"] = new() { ["doorL1"] = new(10.73, -2.10), ["doorL2"] = new(-7.15, -2.10), ["doorR1"] = new(10.73, 2.10), ["gpu"] = new(11.45, 4.74), ["stairs"] = new(10.73, -2.70), ["rearStairs"] = new(-12.90, -5.10), ["cateringRear"] = new(-13.88, 1.25), ["cargoForward"] = new(-8.13, -3.20), ["cargoAft"] = new(-9.75, 3.00), ["fuel"] = new(-1.92, 8.30), ["bus"] = new(-11.26, -15.79), ["pushback"] = new(10.40, 0.00) },
        // alias CRJ700 -> CRJ7 resolved below
        ["CRJ9"] = new() { ["doorL1"] = new(12.01, -2.10), ["doorL2"] = new(-8.01, -2.10), ["doorR1"] = new(12.01, 2.10), ["gpu"] = new(12.70, 4.74), ["stairs"] = new(12.01, -2.70), ["rearStairs"] = new(-14.44, -5.10), ["cateringRear"] = new(-15.53, 1.25), ["cargoForward"] = new(-9.10, -3.20), ["cargoAft"] = new(-10.92, 3.00), ["fuel"] = new(-2.15, 8.62), ["bus"] = new(-12.60, -16.59), ["pushback"] = new(11.65, 0.00) },
        // alias CRJX -> CRJ9 resolved below
        // alias CRJ900 -> CRJ9 resolved below
        ["DA62"] = new() { ["doorL1"] = new(3.03, -1.40), ["doorL2"] = new(-2.02, -1.40), ["doorR1"] = new(3.03, 1.40), ["gpu"] = new(1.84, -2.80), ["stairs"] = new(3.03, -2.00), ["cateringRear"] = new(-2.02, 3.00), ["cargoForward"] = new(1.10, 2.30), ["cargoAft"] = new(-2.76, 2.30), ["fuel"] = new(-0.46, -3.64), ["bus"] = new(3.03, -11.80), ["pushback"] = new(2.94, 0.00) },
        // alias DA40 -> DA62 resolved below
        // alias DA42 -> DA62 resolved below
        ["DH8D"] = new() { ["doorL1"] = new(10.84, -2.00), ["doorL2"] = new(-7.22, -2.00), ["doorR1"] = new(10.84, 2.00), ["gpu"] = new(11.56, 4.64), ["stairs"] = new(10.84, -2.60), ["rearStairs"] = new(-13.03, -5.00), ["cateringRear"] = new(-14.02, 1.19), ["cargoForward"] = new(7.64, 4.00), ["cargoAft"] = new(-9.85, 2.90), ["fuel"] = new(-1.94, 9.27), ["bus"] = new(-11.37, -18.38), ["pushback"] = new(11.12, 0.00) },
        // alias DH8C -> DH8D resolved below
        // alias DH8B -> DH8D resolved below
        // alias DHC8 -> DH8D resolved below
        // alias Q400 -> DH8D resolved below
        ["E170"] = new() { ["doorL1"] = new(9.87, -2.10), ["doorL2"] = new(-6.58, -2.10), ["doorR1"] = new(9.87, 2.10), ["gpu"] = new(10.62, 4.74), ["stairs"] = new(9.87, -2.70), ["rearStairs"] = new(-11.87, -5.10), ["cateringRear"] = new(-12.76, 1.25), ["cargoForward"] = new(7.29, 4.10), ["cargoAft"] = new(-8.97, 3.00), ["fuel"] = new(-1.77, 8.85), ["bus"] = new(-10.35, -17.17), ["pushback"] = new(9.01, -0.00) },
        // alias E75 -> E170 resolved below
        // alias E75L -> E170 resolved below
        // alias E75S -> E170 resolved below
        ["E190"] = new() { ["doorL1"] = new(11.96, -2.10), ["doorL2"] = new(-7.97, -2.10), ["doorR1"] = new(11.96, 2.10), ["gpu"] = new(12.65, 4.74), ["stairs"] = new(11.96, -2.70), ["rearStairs"] = new(-14.38, -5.10), ["cateringRear"] = new(-15.47, 1.25), ["cargoForward"] = new(8.05, 4.10), ["cargoAft"] = new(-10.87, 3.00), ["fuel"] = new(-2.14, 9.39), ["bus"] = new(-12.55, -18.53), ["pushback"] = new(11.85, 0.07) },
        // alias E290 -> E190 resolved below
        // alias E90 -> E190 resolved below
        // alias EMB190 -> E190 resolved below
        ["E195"] = new() { ["doorL1"] = new(12.75, -2.10), ["doorL2"] = new(-8.50, -2.10), ["doorR1"] = new(12.75, 2.10), ["gpu"] = new(13.42, 4.74), ["stairs"] = new(12.75, -2.70), ["rearStairs"] = new(-15.34, -5.10), ["cateringRear"] = new(-16.49, 1.25), ["cargoForward"] = new(8.34, 4.10), ["cargoAft"] = new(-11.59, 3.00), ["fuel"] = new(-2.28, 9.39), ["bus"] = new(-13.38, -18.53), ["pushback"] = new(12.37, 0.00) },
        // alias E295 -> E195 resolved below
        ["F100"] = new() { ["doorL1"] = new(11.72, -2.10), ["doorL2"] = new(-7.82, -2.10), ["doorR1"] = new(11.72, 2.10), ["gpu"] = new(12.42, 4.74), ["stairs"] = new(11.72, -2.70), ["rearStairs"] = new(-14.10, -5.10), ["cateringRear"] = new(-15.16, 1.25), ["cargoForward"] = new(7.96, 4.10), ["cargoAft"] = new(-10.66, 3.00), ["fuel"] = new(-2.10, 9.26), ["bus"] = new(-12.30, -18.21), ["pushback"] = new(11.37, 0.00) },
        // alias F70 -> F100 resolved below
        ["GLF6"] = new() { ["doorL1"] = new(10.04, -1.40), ["doorL2"] = new(-6.69, -1.40), ["doorR1"] = new(10.04, 1.40), ["gpu"] = new(6.08, -2.80), ["stairs"] = new(10.04, -2.00), ["cateringRear"] = new(-6.69, 3.00), ["cargoForward"] = new(3.65, 2.30), ["cargoAft"] = new(-9.12, 2.30), ["fuel"] = new(-1.52, -7.59), ["bus"] = new(10.04, -11.80), ["pushback"] = new(9.73, 0.00) },
        // alias GLF5 -> GLF6 resolved below
        // alias GLF4 -> GLF6 resolved below
        ["PC12"] = new() { ["doorL1"] = new(4.75, -2.00), ["doorL2"] = new(-3.17, -2.00), ["doorR1"] = new(4.75, 2.00), ["gpu"] = new(2.88, -3.40), ["stairs"] = new(4.75, -2.60), ["cateringRear"] = new(-3.17, 3.60), ["cargoForward"] = new(1.73, 2.90), ["cargoAft"] = new(-4.32, 2.90), ["fuel"] = new(-0.72, -4.07), ["bus"] = new(4.75, -12.40), ["pushback"] = new(4.61, 0.00) },
        ["SF34"] = new() { ["doorL1"] = new(6.51, -2.00), ["doorL2"] = new(-4.34, -2.00), ["doorR1"] = new(6.51, 2.00), ["gpu"] = new(7.36, 4.64), ["stairs"] = new(6.51, -2.60), ["rearStairs"] = new(-7.83, -5.00), ["cateringRear"] = new(-8.42, 1.19), ["cargoForward"] = new(-4.93, -3.10), ["cargoAft"] = new(-5.92, 2.90), ["fuel"] = new(-1.16, 7.88), ["bus"] = new(-6.83, -14.89), ["pushback"] = new(6.58, -0.01) },
        ["SR22"] = new() { ["doorL1"] = new(2.61, -1.40), ["doorL2"] = new(-1.74, -1.40), ["doorR1"] = new(2.61, 1.40), ["gpu"] = new(1.58, -2.80), ["stairs"] = new(2.61, -2.00), ["cateringRear"] = new(-1.74, 3.00), ["cargoForward"] = new(0.95, 2.30), ["cargoAft"] = new(-2.38, 2.30), ["fuel"] = new(-0.40, -2.92), ["bus"] = new(2.61, -11.80), ["pushback"] = new(2.53, 0.00) },
        // alias SR20 -> SR22 resolved below
    };

    private static readonly Dictionary<string, string>
        Aliases = new()
    {
        ["A19N"] = "A319",
        ["A20N"] = "A320",
        ["A32"] = "A320",
        ["A21N"] = "A321",
        ["A33"] = "A333",
        ["A330"] = "A333",
        ["A338"] = "A339",
        ["A342"] = "A343",
        ["A340"] = "A343",
        ["A345"] = "A346",
        ["A350"] = "A359",
        ["A380"] = "A388",
        ["AT43"] = "AT45",
        ["AT46"] = "AT45",
        ["AT72"] = "AT76",
        ["AT75"] = "AT76",
        ["B734"] = "B733",
        ["B735"] = "B733",
        ["B736"] = "B737",
        ["B38M"] = "B738",
        ["737"] = "B738",
        ["B737NG"] = "B738",
        ["B39M"] = "B739",
        ["B743"] = "B744",
        ["747"] = "B744",
        ["B747"] = "B744",
        ["B748F"] = "B74F",
        ["B753"] = "B752",
        ["757"] = "B752",
        ["B757"] = "B752",
        ["B762"] = "B763",
        ["B764"] = "B763",
        ["767"] = "B763",
        ["B767"] = "B763",
        ["B77L"] = "B772",
        ["B77LF"] = "B77F",
        ["B773"] = "B77W",
        ["B778"] = "B77W",
        ["B779"] = "B77W",
        ["777"] = "B77W",
        ["B777"] = "B77W",
        ["B78X"] = "B789",
        ["787"] = "B789",
        ["B787"] = "B789",
        ["A221"] = "BCS1",
        ["A220"] = "BCS1",
        ["BD500"] = "BCS1",
        ["A223"] = "BCS3",
        ["C152"] = "C172",
        ["C182"] = "C172",
        ["C20T"] = "C208",
        ["C25A"] = "C25C",
        ["C25B"] = "C25C",
        ["C510"] = "C25C",
        ["CL30"] = "CL60",
        ["CL35"] = "CL60",
        ["CRJ1"] = "CRJ2",
        ["CRJ700"] = "CRJ7",
        ["CRJX"] = "CRJ9",
        ["CRJ900"] = "CRJ9",
        ["DA40"] = "DA62",
        ["DA42"] = "DA62",
        ["DH8C"] = "DH8D",
        ["DH8B"] = "DH8D",
        ["DHC8"] = "DH8D",
        ["Q400"] = "DH8D",
        ["E75"] = "E170",
        ["E75L"] = "E170",
        ["E75S"] = "E170",
        ["E290"] = "E190",
        ["E90"] = "E190",
        ["EMB190"] = "E190",
        ["E295"] = "E195",
        ["F70"] = "F100",
        ["GLF5"] = "GLF6",
        ["GLF4"] = "GLF6",
        ["SR20"] = "SR22",
    };

    public static bool TryGet(string icaoType, string key,
        out Point point)
    {
        point = default;
        var id = Aliases.TryGetValue(icaoType, out var a)
            ? a : icaoType;
        // Real GSX.cfg profile beats everything; then the
        // FSLTL model's own interactive points (Test 181,
        // scanned from Jon's fsltl-traffic-base: no gsx.cfg
        // and no [EXITS] there, doors/cargo live in
        // [INTERACTIVE POINTS] of flight_model.cfg); the
        // adapted table is only the last fallback.
        if (GsxAircraftProfiles.TryGet(id, key, out point) ||
            GsxAircraftProfiles.TryGet(icaoType, key,
                out point))
            return true;
        if (FsltlServiceProfiles.TryGet(id, key, out point) ||
            FsltlServiceProfiles.TryGet(icaoType, key,
                out point))
            return true;
        if (Table.TryGetValue(id, out var pts) &&
            pts.TryGetValue(key, out point))
            return true;
        // GSX.cfg exit2 is the second door, mapped to
        // "stairs" pre-182; never lose a door to the rename.
        if (key == "doorL1" &&
            (GsxAircraftProfiles.TryGet(id, "stairs",
                 out point) ||
             FsltlServiceProfiles.TryGet(id, "stairs",
                 out point)))
            return true;
        if (key == "doorL2" &&
            FsltlServiceProfiles.TryGet(id, "rearStairs",
                out point))
            return true;
        return false;
    }

    internal static bool TryGetTableOnly(string icaoType,
        string key, out Point point)
    {
        var id = Aliases.TryGetValue(icaoType, out var a)
            ? a : icaoType;
        point = default;
        return Table.TryGetValue(id, out var pts) &&
            pts.TryGetValue(key, out point);
    }

    public static string SourceFor(string icaoType)
    {
        var id = Aliases.TryGetValue(icaoType, out var a)
            ? a : icaoType;
        if (GsxAircraftProfiles.TryGet(id, "doorL1", out _) ||
            GsxAircraftProfiles.TryGet(icaoType, "doorL1",
                out _))
            return "GSX.cfg";
        if (FsltlServiceProfiles.TryGet(id, "doorL1", out _) ||
            FsltlServiceProfiles.TryGet(icaoType, "doorL1",
                out _))
            return "FSLTL interactive points";
        return Table.ContainsKey(id) ? "tabla adaptada"
            : "fórmula por tamaño";
    }
}

/// Test 181: service points from the installed FSLTL models
/// themselves. Verified on Jon's PC 2026-12-26:
/// fsltl-traffic-base has 2,905 aircraft.cfg, 75
/// flight_model.cfg, ZERO gsx.cfg and (except CRJ7) no
/// [EXITS]; the real door/cargo stations are
/// [INTERACTIVE POINTS] in the 46 base-type folders
/// (FSLTL_A20N, FSLTL_B738...), in feet lon/lat/vert from
/// the model datum, type 0 = door, 1 = cargo (A30B writes
/// 99 for one door). Contact point.0 is the nose gear, but
/// some types carry a shifted datum there (B748 nose at
/// 2.8 m while its front door is at 26.5 m), so the nose
/// gear only overrides the table when it agrees with it;
/// doors/cargo always win because they are the stations
/// the vehicles must dock at. Types/keys the model does
/// not declare keep the adapted table.
public static class FsltlServiceProfiles
{
    private static readonly Dictionary<string,
        Dictionary<string, ServicePointProfiles.Point>>
        Profiles = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object Sync = new();
    public static int Count
    { get { lock (Sync) return Profiles.Count; } }

    public static bool TryGet(string icao, string key,
        out ServicePointProfiles.Point point)
    {
        lock (Sync)
        {
            point = default;
            return Profiles.TryGetValue(icao, out var pts) &&
                pts.TryGetValue(key, out point);
        }
    }

    public static void Load(IEnumerable<string> roots)
    {
        var found = new Dictionary<string,
            Dictionary<string, ServicePointProfiles.Point>>(
            StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots.Distinct(
                     StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(root) ||
                !Directory.Exists(root)) continue;
            string[] pkgs;
            try
            {
                pkgs = Directory.GetDirectories(root, "fsltl*");
            }
            catch { continue; }
            foreach (var pkg in pkgs)
            {
                var dir = Path.Combine(pkg, "SimObjects",
                    "Airplanes");
                if (!Directory.Exists(dir)) continue;
                string[] folders;
                try
                {
                    folders = Directory.GetDirectories(dir,
                        "FSLTL_*");
                }
                catch { continue; }
                foreach (var folder in folders)
                {
                    var name = Path.GetFileName(folder);
                    var type = name.Length > 6
                        ? name[6..] : "";
                    // Base types only: FSLTL_A20N, not the
                    // 2,859 livery folders FSLTL_A20N_BAW...
                    if (type.Length is < 3 or > 4 ||
                        type.Any(c => !char.IsLetterOrDigit(c)))
                        continue;
                    var cfg = Path.Combine(folder,
                        "flight_model.cfg");
                    if (!File.Exists(cfg)) continue;
                    try { Parse(type, cfg, found); }
                    catch { /* one bad cfg never blocks */ }
                }
            }
        }
        lock (Sync)
        {
            Profiles.Clear();
            foreach (var kv in found) Profiles[kv.Key] = kv.Value;
        }
    }

    private static void Parse(string type, string path,
        Dictionary<string,
            Dictionary<string, ServicePointProfiles.Point>> into)
    {
        const double Ft = 0.3048;
        var doors = new List<ServicePointProfiles.Point>();
        var cargo = new List<ServicePointProfiles.Point>();
        double? noseGearFwd = null;
        foreach (var raw in File.ReadLines(path))
        {
            var line = raw.Trim();
            if (line.StartsWith(";") ||
                line.StartsWith("[")) continue;
            var eq = line.IndexOf('=');
            if (eq < 0) continue;
            var key = line[..eq].Trim().ToLowerInvariant();
            var nums = line[(eq + 1)..].Split(';')[0]
                .Split(',')
                .Select(x => double.TryParse(x.Trim(),
                    System.Globalization.NumberStyles.Any,
                    System.Globalization.CultureInfo
                        .InvariantCulture, out var d)
                    ? d : double.NaN).ToArray();
            if (key == "point.0" && nums.Length >= 3 &&
                !double.IsNaN(nums[1]))
                noseGearFwd = nums[1] * Ft;
            else if (key.StartsWith("interactive_point.") &&
                     nums.Length >= 5 &&
                     !double.IsNaN(nums[1]) &&
                     !double.IsNaN(nums[2]))
            {
                var pt = new ServicePointProfiles.Point(
                    nums[1] * Ft, nums[2] * Ft);
                if (nums[4] == 1) cargo.Add(pt);
                else if (nums[4] is 0 or 99) doors.Add(pt);
            }
        }
        if (doors.Count == 0 && cargo.Count == 0) return;
        var pts = new Dictionary<string,
            ServicePointProfiles.Point>();
        var left = doors.Where(d => d.Right < 0)
            .OrderByDescending(d => d.Fwd).ToList();
        var right = doors.Where(d => d.Right > 0)
            .OrderByDescending(d => d.Fwd).ToList();
        if (left.Count > 0)
        {
            // A388 declares ONE left point at 19.8 m labelled
            // "front main": that is L2 beside the wing root
            // (nose gear 31.3 m, L1 ~28 m). When the single
            // left door sits far behind the nose gear, it is
            // L2 and L1 is synthesised 3 m behind the gear,
            // clear of the wing; the declared point stays L2.
            var front = left[0];
            if (left.Count == 1 &&
                ServicePointProfiles.TryGetTableOnly(type,
                    "pushback", out var gear) &&
                gear.Fwd - front.Fwd > 8)
            {
                pts["doorL2"] = front;
                front = new ServicePointProfiles.Point(
                    gear.Fwd - 3, front.Right);
            }
            pts["doorL1"] = front;
            // "stairs" is the door now; the vehicle stop
            // point is computed from platform geometry.
            pts["stairs"] = front;
            // Rear-left door: declared, or mirrored from
            // the rear-right catering door (the common
            // 3-point FSLTL layout: L1, R-rear, cargo fwd).
            var rearLeft = left.Count > 1 ? left[^1]
                : right.Count > 0
                    ? right[^1] with
                        { Right = -Math.Abs(right[^1].Right) }
                    : left[0];
            if (!pts.ContainsKey("doorL2"))
                pts["doorL2"] = rearLeft;
            pts["rearStairs"] = pts["doorL2"];
            pts["bus"] = new(left[0].Fwd - 2,
                left[0].Right - 13);
        }
        if (right.Count > 0)
        {
            pts["doorR1"] = right[0];
            pts["cateringRear"] = right[^1];
            pts["water"] = new(right[^1].Fwd - 2.5,
                Math.Abs(right[^1].Right) + 3.0);
            pts["lavatory"] = new(right[^1].Fwd - 5.0,
                Math.Abs(right[^1].Right) + 3.0);
        }
        if (cargo.Count > 0)
        {
            var sorted = cargo
                .OrderByDescending(c => c.Fwd).ToList();
            pts["cargoForward"] = sorted[0];
            pts["cargoAft"] = sorted[^1];
        }
        // Nose gear only when it agrees with the table:
        // B748/B772 carry a shifted contact datum and
        // trusting it would park the tug metres off.
        if (noseGearFwd is { } ng &&
            ServicePointProfiles.TryGetTableOnly(type,
                "pushback", out var tablePb) &&
            Math.Abs(ng - tablePb.Fwd) <= 3.0)
            pts["pushback"] = new(ng, 0);
        if (pts.Count > 0) into[type] = pts;
    }
}

/// Test 179: real GSX aircraft profiles (GSX.cfg shipped
/// with some aircraft, verified on Jon's PC: FlyByWire
/// A380). Coordinates are x=lateral, y=longitudinal metres
/// from datum. Scanned once from Community aircraft
/// packages; types without a GSX.cfg keep the table above.
/// Airport .ini profiles are NOT read: stand geometry
/// stays Facility Data (Jon rule, no hardcoding).
public static class GsxAircraftProfiles
{
    private static readonly Dictionary<string,
        Dictionary<string, ServicePointProfiles.Point>>
        Profiles = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object Sync = new();
    public static int Count
    { get { lock (Sync) return Profiles.Count; } }

    public static bool TryGet(string icao, string key,
        out ServicePointProfiles.Point point)
    {
        lock (Sync)
        {
            point = default;
            return Profiles.TryGetValue(icao, out var pts) &&
                pts.TryGetValue(key, out point);
        }
    }

    public static void Load(IEnumerable<string> roots)
    {
        var found = new Dictionary<string,
            Dictionary<string, ServicePointProfiles.Point>>(
            StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots.Distinct(
                     StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(root) ||
                !Directory.Exists(root)) continue;
            IEnumerable<string> cfgs;
            try
            {
                cfgs = Directory.EnumerateFiles(root,
                    "GSX.cfg", SearchOption.AllDirectories)
                    .Take(400).ToList();
            }
            catch { continue; }
            foreach (var cfg in cfgs)
            {
                try { Parse(cfg, found); }
                catch { /* one bad profile never blocks */ }
            }
        }
        lock (Sync)
        {
            Profiles.Clear();
            foreach (var kv in found) Profiles[kv.Key] = kv.Value;
        }
    }

    private static void Parse(string path,
        Dictionary<string,
            Dictionary<string, ServicePointProfiles.Point>> into)
    {
        string? icao = null;
        var pts = new Dictionary<string,
            ServicePointProfiles.Point>();
        var section = "";
        foreach (var raw in File.ReadLines(path))
        {
            var line = raw.Trim();
            if (line.StartsWith("["))
            {
                section = line.Trim('[', ']')
                    .ToLowerInvariant();
                continue;
            }
            var eq = line.IndexOf('=');
            if (eq < 0) continue;
            var key = line[..eq].Trim().ToLowerInvariant();
            var value = line[(eq + 1)..].Trim();
            if (section == "aircraft" && key == "icaotype")
                icao = value.Trim().ToUpperInvariant();
            ServicePointProfiles.Point? P()
            {
                var n = value.Split(new[] { ' ', '\t' },
                        StringSplitOptions.RemoveEmptyEntries)
                    .Select(x => double.TryParse(x,
                        System.Globalization.NumberStyles.Any,
                        System.Globalization.CultureInfo
                            .InvariantCulture, out var d)
                        ? d : double.NaN).ToArray();
                return n.Length >= 2 &&
                    !double.IsNaN(n[0]) && !double.IsNaN(n[1])
                    ? new ServicePointProfiles.Point(n[1], n[0])
                    : null;
            }
            string? map = (section, key) switch
            {
                ("aircraft", "gpupos") => "gpu",
                ("aircraft", "fuelpos") => "fuel",
                ("aircraft", "waterpos") => "water",
                ("aircraft", "lavatorypos") => "lavatory",
                ("aircraft", "nosegear") => "pushback",
                ("exit1", "pos") => "doorL1",
                ("exit2", "pos") => "doorL2",
                ("service1", "pos") => "cateringRear",
                ("cargo1", "pos") => "cargoForward",
                ("cargo2", "pos") => "cargoAft",
                _ => null
            };
            if (map == null) continue;
            if (key == "nosegear")
            {
                if (double.TryParse(value,
                        System.Globalization.NumberStyles.Any,
                        System.Globalization.CultureInfo
                            .InvariantCulture, out var ng))
                    pts[map] = new(ng, 0);
            }
            else if (P() is { } pt) pts[map] = pt;
        }
        if (!string.IsNullOrWhiteSpace(icao) && pts.Count > 0)
            into[icao] = pts;
    }
}
