namespace TrafficBrain.SimInterface;

/// Test 174: Rush Hour mission planner. Pure planning only: given the
/// usable passenger stands of whatever airport Facility Data loaded,
/// build a staggered wave that fills ~70% of them with a realistic mix
/// (parked at stand / departing GATE->GATE / arriving LANDING->GATE),
/// varied FSLTL types and distinct airlines. Two modes: without ATC
/// (dense, existing plane-awareness only) and with ATC (basic slot
/// coordination: departures and arrivals interleaved with separation,
/// so the runway queue forms instead of a pile-up). No airport data is
/// hardcoded; runway length and stand count come from the caller.
public enum RushKind { Parked, Departure, Arrival }

/// Where each Rush Hour aircraft sits in its own timetable when the
/// mission starts (Jon, Test 174 ajuste): nobody shares the same
/// clock -- some are minutes from pushback, others mid-turnaround,
/// delayed, just arrived or on a long layover.
public enum RushPhase
{
    JustArrived, TurnaroundEarly, TurnaroundMid, Boarding,
    PushbackSoon, Delayed, LongLayover, Departing, Arriving
}

public sealed record RushSlot(RushKind Kind, AircraftInstance Aircraft,
    double DelaySeconds, RushPhase Phase,
    double ScheduleOffsetMinutes, int DelayMinutes,
    double TurnaroundProgress, double TurnaroundStartSeconds)
{
    /// Visible timetable/board label for this aircraft's own clock.
    public string Label => Phase switch
    {
        RushPhase.PushbackSoon =>
            $"PUSHBACK EN {Math.Max(1, (int)Math.Round(ScheduleOffsetMinutes))} MIN",
        RushPhase.Boarding => DelayMinutes > 0
            ? $"EMBARQUE · RETRASO {DelayMinutes} MIN" : "EMBARQUE",
        RushPhase.TurnaroundMid =>
            $"TURNAROUND {TurnaroundProgress * 100:F0}%",
        RushPhase.TurnaroundEarly =>
            $"TURNAROUND {TurnaroundProgress * 100:F0}%",
        RushPhase.JustArrived => "RECIÉN LLEGADO · DESEMBARQUE",
        RushPhase.Delayed => $"RETRASADO +{DelayMinutes} MIN",
        RushPhase.LongLayover => "ESCALA LARGA",
        RushPhase.Departing => DelayMinutes > 0
            ? $"SALIDA RETRASADA +{DelayMinutes} MIN" : "SALIDA",
        _ => DelayMinutes > 0
            ? $"LLEGADA RETRASADA +{DelayMinutes} MIN" : "LLEGADA"
    };
}

public static class RushHourEngine
{
    /// Hard cap so a mega-hub does not spawn hundreds of SimObjects:
    /// 70% is the target, this is the safety ceiling (logged in UI).
    public const int MaxAircraft = 48;

    private static readonly string[] Airlines =
    {
        "IBE","VLG","AEA","RYR","EZY","BAW","DLH","AFR","KLM","SWR",
        "AUA","BEL","TAP","ITY","SAS","FIN","LOT","THY","UAE","QTR",
        "AAL","DAL","UAL","ACA"
    };

    // Weighted common types; heavies appear but do not dominate.
    private static readonly (string Type, int Weight)[] Types =
    {
        ("A20N",18),("A320",14),("A21N",12),("B738",16),("B38M",12),
        ("A319",6),("A321",6),("E190",5),("E195",4),("CRJX",3),
        ("AT76",3),("BCS3",3),("A359",3),("B789",3),("A333",2),
        ("B77W",2),("A388",1)
    };

    public static (int Target, List<RushSlot> Slots) Plan(
        int usableStands, int alreadyOccupied, double runwayLengthM,
        bool withAtc, Random? random = null)
    {
        var rng = random ?? new Random();
        var target = Math.Min(MaxAircraft,
            (int)Math.Ceiling(usableStands * 0.70));
        var need = Math.Max(0, target - alreadyOccupied);
        var slots = new List<RushSlot>();
        if (need == 0) return (target, slots);

        var airlines = Airlines.OrderBy(_ => rng.Next()).ToList();
        var depIndex = 0; var arrIndex = 0; var parkedIndex = 0;
        // Parked phases cycle shuffled so every state is present
        // even in a small wave, then repeat with new clocks.
        var parkedPhases = new[]
        {
            RushPhase.PushbackSoon, RushPhase.Boarding,
            RushPhase.TurnaroundMid, RushPhase.JustArrived,
            RushPhase.Delayed, RushPhase.TurnaroundEarly,
            RushPhase.LongLayover, RushPhase.TurnaroundMid,
            RushPhase.Boarding, RushPhase.Delayed
        }.OrderBy(_ => rng.Next()).ToList();
        var turnaroundStarts = 0;
        for (var i = 0; i < need; i++)
        {
            // Mix: ~45% parked (the airport looks alive), ~30%
            // departures, ~25% arrivals. First slots are parked so
            // stands visibly fill before movements start.
            var kind = i < need * 0.45 ? RushKind.Parked
                : (i % 11) < 6 ? RushKind.Departure : RushKind.Arrival;
            var aircraft = PickAircraft(runwayLengthM, rng,
                airlines[i % airlines.Count]);
            double delay;
            if (withAtc)
            {
                // ATC slots: parked fill first, then one movement
                // roughly every 45-60 s, arrivals offset from
                // departures so they interleave on the runway.
                delay = kind switch
                {
                    RushKind.Parked => 2 + i * 2.0,
                    RushKind.Departure => 20 + depIndex++ * 55.0,
                    _ => 45 + arrIndex++ * 65.0
                };
            }
            else
            {
                // No ATC: dense wave, plane awareness is the only
                // protection -- exactly what Jon wants to test.
                delay = 2 + i * 4.0;
            }
            // Each aircraft gets its OWN timetable clock, spread
            // around now and jittered so no two rows share a time.
            RushPhase phase; double offsetMin; var delayMin = 0;
            double progress = 0; double turnaroundStart = -1;
            if (kind == RushKind.Parked)
            {
                phase = parkedPhases[parkedIndex++ % parkedPhases.Count];
                (offsetMin, progress) = phase switch
                {
                    // Minutes to pushback.
                    RushPhase.PushbackSoon => (2 + rng.NextDouble() * 6, 0.92),
                    RushPhase.Boarding => (9 + rng.NextDouble() * 14, 0.78),
                    RushPhase.TurnaroundMid => (24 + rng.NextDouble() * 22, 0.45 + rng.NextDouble() * 0.25),
                    RushPhase.TurnaroundEarly => (48 + rng.NextDouble() * 30, 0.08 + rng.NextDouble() * 0.2),
                    RushPhase.JustArrived => (55 + rng.NextDouble() * 35, 0.02),
                    RushPhase.Delayed => (14 + rng.NextDouble() * 30, 0.55),
                    _ => (95 + rng.NextDouble() * 85, 0.0) // long layover
                };
                if (phase == RushPhase.Delayed)
                    delayMin = 12 + rng.Next(38);
                else if (phase == RushPhase.Boarding && rng.Next(3) == 0)
                    delayMin = 5 + rng.Next(16);
                // Active phases really start their turnaround,
                // staggered; long layovers wait. Cap concurrent
                // full turnarounds so vehicles do not flood.
                if (phase != RushPhase.LongLayover &&
                    turnaroundStarts < 8)
                {
                    turnaroundStart = phase switch
                    {
                        RushPhase.PushbackSoon => 4 + rng.NextDouble() * 6,
                        RushPhase.Boarding => 8 + rng.NextDouble() * 14,
                        RushPhase.TurnaroundMid => 16 + rng.NextDouble() * 26,
                        RushPhase.JustArrived => 22 + rng.NextDouble() * 34,
                        RushPhase.Delayed => 30 + rng.NextDouble() * 42,
                        _ => 48 + rng.NextDouble() * 48
                    };
                    turnaroundStarts++;
                }
            }
            else if (kind == RushKind.Departure)
            {
                phase = RushPhase.Departing;
                delayMin = rng.Next(3) == 0 ? 6 + rng.Next(30) : 0;
                // Scheduled departure already past for delayed
                // ones, a few minutes ahead for the rest.
                offsetMin = delayMin > 0
                    ? -delayMin + rng.NextDouble() * 4
                    : rng.NextDouble() * 18;
                progress = 1;
            }
            else
            {
                phase = RushPhase.Arriving;
                delayMin = rng.Next(3) == 0 ? 8 + rng.Next(42) : 0;
                offsetMin = 3 + rng.NextDouble() * 34;
            }
            slots.Add(new RushSlot(kind, aircraft, delay, phase,
                offsetMin, delayMin, progress, turnaroundStart));
        }
        return (target, slots.OrderBy(s => s.DelaySeconds).ToList());
    }

    private static AircraftInstance PickAircraft(
        double runwayLengthM, Random rng, string airline)
    {
        for (var attempt = 0; attempt < 12; attempt++)
        {
            var total = Types.Sum(t => t.Weight);
            var roll = rng.Next(total);
            var code = Types[^1].Type;
            foreach (var (type, weight) in Types)
            {
                if (roll < weight) { code = type; break; }
                roll -= weight;
            }
            var profile = AircraftProfileCatalog.GetOrDefault(code).Type
                with { Airline = airline };
            var instance = new AircraftInstance(profile,
                FlightLoad.Random(profile, rng,
                    sectorKm: 400 + rng.Next(2600)));
            // Never plan a type that cannot use this runway.
            if (runwayLengthM <= 0 ||
                instance.RequiredTakeoffDistanceMeters <= runwayLengthM)
                return instance;
        }
        var fallback = AircraftTypeProfile.A320Neo with { Airline = airline };
        return new AircraftInstance(fallback,
            FlightLoad.Random(fallback, rng, sectorKm: 800));
    }
}
