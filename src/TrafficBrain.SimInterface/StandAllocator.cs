using TrafficBrain.AirportData;

namespace TrafficBrain.SimInterface;

/// Assigns parking stands the way a real airport does: by role and by
/// size. A passenger airliner only takes passenger gates (never cargo,
/// general aviation, military, fuel or vehicle spots), the stand must
/// physically fit its wingspan, and among the stands that fit it
/// prefers the smallest sufficient one, so heavy-capable gates stay
/// free for the heavies that actually need them. Airline-coded stands
/// are preferred when the code matches.
public static class StandAllocator
{
    public enum StandKind
    {
        GateSmall, GateMedium, GateHeavy, GateExtra,
        RampGaSmall, RampGaMedium, RampGaLarge, RampGaExtra,
        Cargo, MilitaryCargo, MilitaryCombat,
        Fuel, Vehicle, Dock, Helicopter, Unknown
    }

    /// Maps both Little Navmap type codes (GH, GM, GS, RGAL...) and
    /// MSFS scenery/Facility names (GATE_HEAVY, RAMP_GA_LARGE...) to
    /// one kind, so the allocator works whatever data source the
    /// airport came from: default, freeware or payware.
    public static StandKind Classify(string? type)
    {
        var t = (type ?? "").Trim().ToUpperInvariant();
        return t switch
        {
            "GS" or "GATE_SMALL" => StandKind.GateSmall,
            "GM" or "GATE_MEDIUM" or "GATE" => StandKind.GateMedium,
            "GH" or "GATE_HEAVY" => StandKind.GateHeavy,
            "GE" or "GATE_EXTRA" => StandKind.GateExtra,
            "RGAS" or "RAMP_GA_SMALL" => StandKind.RampGaSmall,
            "RGAM" or "RAMP_GA_MEDIUM" or "RGA" or "RAMP_GA" =>
                StandKind.RampGaMedium,
            "RGAL" or "RAMP_GA_LARGE" => StandKind.RampGaLarge,
            "RGAE" or "RAMP_GA_EXTRA" => StandKind.RampGaExtra,
            "RC" or "RAMP_CARGO" or "CARGO" => StandKind.Cargo,
            "RMC" or "RAMP_MIL_CARGO" => StandKind.MilitaryCargo,
            "RM" or "RAMP_MIL_COMBAT" or "MILITARY" =>
                StandKind.MilitaryCombat,
            "F" or "FUEL" => StandKind.Fuel,
            "V" or "VEHICLE" => StandKind.Vehicle,
            "D" or "DOCK_GA" => StandKind.Dock,
            "H" or "HELICOPTER" => StandKind.Helicopter,
            _ => StandKind.Unknown
        };
    }

    /// Largest wingspan a stand kind is designed for, metres.
    public static double MaxWingspanMeters(StandKind kind) => kind switch
    {
        StandKind.GateSmall or StandKind.RampGaSmall => 24.0,
        StandKind.GateMedium or StandKind.RampGaMedium => 36.0,
        StandKind.GateHeavy or StandKind.RampGaLarge => 65.0,
        StandKind.GateExtra or StandKind.RampGaExtra => 80.0,
        StandKind.Cargo or StandKind.MilitaryCargo => 80.0,
        _ => 15.0
    };

    public static bool IsCompatible(
        Parking parking, AircraftInstance aircraft)
    {
        var kind = Classify(parking.Type);
        var roleOk = aircraft.Type.Role switch
        {
            AircraftRole.PassengerAirliner => kind is
                StandKind.GateSmall or StandKind.GateMedium or
                StandKind.GateHeavy or StandKind.GateExtra,
            AircraftRole.CargoAirliner => kind is
                StandKind.Cargo or StandKind.MilitaryCargo,
            AircraftRole.GeneralAviation => kind is
                StandKind.RampGaSmall or StandKind.RampGaMedium or
                StandKind.RampGaLarge or StandKind.RampGaExtra or
                StandKind.Dock,
            AircraftRole.Military => kind is
                StandKind.MilitaryCargo or StandKind.MilitaryCombat,
            _ => false
        };
        if (!roleOk) return false;
        if (aircraft.Type.WingspanMeters > MaxWingspanMeters(kind))
            return false;
        // Physical fit: radius is half the offered space. Some
        // scenery ships no radius; then the kind decides.
        if (parking.Radius is > 0 &&
            parking.Radius.Value < aircraft.Type.RequiredStandRadiusMeters)
            return false;
        return true;
    }

    /// Lower is better. Smallest sufficient stand first (preserving
    /// heavy gates), then airline-code match, then jetway gates.
    public static double Score(Parking parking, AircraftInstance aircraft)
    {
        var radius = parking.Radius is > 0
            ? parking.Radius.Value
            : MaxWingspanMeters(Classify(parking.Type)) / 2.0 + 2.0;
        var score = Math.Max(0.0,
            radius - aircraft.Type.RequiredStandRadiusMeters) * 10.0;
        if (!string.IsNullOrWhiteSpace(parking.AirlineCodes) &&
            parking.AirlineCodes.Contains(
                aircraft.Type.Airline, StringComparison.OrdinalIgnoreCase))
            score -= 50.0;
        if (parking.HasJetway) score -= 5.0;
        return score;
    }

    /// Compatible stands for this aircraft, best first, excluding
    /// stands already taken by other traffic.
    public static List<Parking> RankedStands(
        IEnumerable<Parking> parkings, AircraftInstance aircraft,
        IReadOnlySet<int>? occupiedParkingIds = null) =>
        parkings
            .Where(p => IsCompatible(p, aircraft))
            .Where(p => occupiedParkingIds == null ||
                        !occupiedParkingIds.Contains(p.ParkingId))
            .OrderBy(p => Score(p, aircraft))
            .ToList();

    public static string Describe(Parking parking) =>
        $"{parking.Name ?? "stand"} {parking.Number}{parking.Suffix} " +
        $"[{parking.Type}" +
        (parking.Radius is > 0 ? $", r={parking.Radius:F0} m" : "") +
        (parking.HasJetway ? ", jetway" : "") + "]";
}
