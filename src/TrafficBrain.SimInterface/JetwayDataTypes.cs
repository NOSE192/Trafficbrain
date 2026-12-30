using System.Buffers.Binary;
using System.Text;

namespace TrafficBrain.SimInterface;

/// Fase 2 (frente c): physical jetway state from
/// SimConnect_RequestJetwayData, without betting the build on
/// the managed wrapper surface.
///
/// This file is deliberately pure BCL: wire parsing, status
/// semantics and the ParkingIndex mapping validation can be
/// unit-tested with synthetic bytes and no simulator. The
/// transports (managed reflection / native P/Invoke on a
/// second connection) live in JetwayDataClient.cs.
///
/// Confirmed against the official MSFS 2024 SDK docs
/// (2026-12-27): native signature
/// SimConnect_RequestJetwayData(HANDLE, const char* icao,
/// DWORD dwArrayCount, int* pIndexes), 0/nullptr = every
/// jetway at the airport; SIMCONNECT_JETWAY_DATA fields and
/// Status 0..7; SIMCONNECT_RECV_JETWAY_DATA is a
/// SIMCONNECT_RECV_LIST_TEMPLATE (dwRequestID, dwArraySize =
/// entries in THIS packet, dwEntryNumber 0..dwOutOf-1,
/// dwOutOf = packets). Counting the official
/// SIMCONNECT_RECV_ID enumeration gives JETWAY_DATA = 31
/// (FACILITY_DATA 28, END 29, MINIMAL_LIST 30, JETWAY 31,
/// CONTROLLERS_LIST 32) and SIMCONNECT_EXCEPTION_JETWAY_DATA
/// = 38. NOT confirmed in Jon's sim yet: entry stride
/// (deduced 160 bytes, see JetwayDataWire), ParkingIndex
/// semantics, AttachedObjectId == 0 when free, and whether
/// ObjectIds seen from a second connection match the main
/// connection's. Nothing here assumes those: the parser is
/// strict, the mapping must be validated from a dump, and a
/// FULLY_ATTACHED verdict additionally requires the
/// AttachedObjectId to match a known helper.

/// SIMCONNECT_JETWAY_DATA.Status (official enum), plus
/// Unknown for any raw value outside 0..7 (never guessed).
public enum JetwayPhysicalStatus
{
    Unknown = -1,
    Rest = 0,
    ApproachOutside = 1,
    ApproachDoor = 2,
    HoodConnect = 3,
    HoodDisconnect = 4,
    RetractOutside = 5,
    RetractHome = 6,
    FullyAttached = 7
}

/// Which transport produced (or would produce) the data.
public enum JetwayDataTransport
{
    None = 0,
    /// Wrapper managed method+event found by reflection and
    /// invoked on the main pump thread. No new thread, no
    /// compile-time dependency on the wrapper surface.
    ManagedReflection = 1,
    /// P/Invoke on the native SimConnect.dll already copied
    /// to the output, on a SECOND connection with its own
    /// thread. Architecture decision, not zero impact: it is
    /// one more SimConnect client for the sim. The main
    /// client's threading is untouched.
    NativePInvoke = 2
}

public enum JetwayDataAvailability
{
    /// Disabled by configuration (TRAFFICBRAIN_JETWAY_DATA=off).
    Disabled = 0,
    /// No probe/request yet this session.
    NotProbed = 1,
    /// A transport answered at least once this session.
    Ready = 2,
    /// Transport exists but requests are failing/backing off;
    /// consumers must fall back to the positional verdict.
    Degraded = 3,
    /// No usable transport (no managed surface and native
    /// DLL/entry point missing). Positional verdict only.
    Unavailable = 4
}

/// SIMCONNECT_DATA_XYZ, kept for diagnostics (IK handles).
public readonly record struct JetwayXyz(double X, double Y, double Z);

/// One jetway as the sim reports it. RawStatus is preserved
/// verbatim; Status maps it onto the official enum.
public sealed record JetwayPhysicalState(
    string Icao,
    int ParkingIndex,
    int RawStatus,
    int Door,
    uint JetwayObjectId,
    uint AttachedObjectId,
    double Latitude,
    double Longitude,
    double AltitudeMeters,
    float PitchDeg,
    float BankDeg,
    float HeadingDeg,
    DateTime ReceivedUtc)
{
    public JetwayXyz ExitDoorRelativePos { get; init; }
    public JetwayXyz MainHandlePos { get; init; }
    public JetwayXyz SecondaryHandle { get; init; }
    public JetwayXyz WheelGroundLock { get; init; }

    public JetwayPhysicalStatus Status =>
        RawStatus is >= 0 and <= 7
            ? (JetwayPhysicalStatus)RawStatus
            : JetwayPhysicalStatus.Unknown;

    public bool IsRest => Status == JetwayPhysicalStatus.Rest;

    /// The only dock verdict this API is allowed to give:
    /// FULLY_ATTACHED *and* attached to the exact object we
    /// asked about. Status alone is not enough (it could be
    /// attached to native traffic), AttachedObjectId alone
    /// is not enough (it may still be travelling).
    public bool IsFullyAttachedTo(uint objectId) =>
        objectId != 0 &&
        Status == JetwayPhysicalStatus.FullyAttached &&
        AttachedObjectId == objectId;

    public bool IsFresh(TimeSpan maxAge, DateTime? nowUtc = null) =>
        (nowUtc ?? DateTime.UtcNow) - ReceivedUtc <= maxAge;
}

/// One complete answer (all pages) for one airport.
public sealed record JetwayDataSnapshot(
    string Icao,
    IReadOnlyList<JetwayPhysicalState> States,
    DateTime ReceivedUtc,
    JetwayDataTransport Transport,
    string Purpose)
{
    /// Every entry for a ParkingIndex: a list, not a single
    /// value, because a shared stand may legitimately have
    /// two bridges (double jetway) and the sim's exact
    /// representation of that is not verified yet.
    public IReadOnlyList<JetwayPhysicalState> ByParkingIndex(
        int parkingIndex) =>
        States.Where(s => s.ParkingIndex == parkingIndex).ToList();

    public JetwayPhysicalState? AttachedTo(uint objectId) =>
        objectId == 0
            ? null
            : States.FirstOrDefault(
                s => s.AttachedObjectId == objectId);

    /// Fresh FULLY_ATTACHED verdict for one helper/aircraft
    /// ObjectId, or null. Stale snapshots never verdict.
    public JetwayPhysicalState? FullyAttachedTo(
        uint objectId, TimeSpan maxAge, DateTime? nowUtc = null)
    {
        if ((nowUtc ?? DateTime.UtcNow) - ReceivedUtc > maxAge)
            return null;
        return States.FirstOrDefault(
            s => s.IsFullyAttachedTo(objectId) &&
                 s.IsFresh(maxAge, nowUtc));
    }
}

/// One Facility JETWAY record: (PARKING_GATE, PARKING_SUFFIX,
/// PARKING_SPOT). Debugger D-04: in the LEBL log the spots
/// form the gate numbering (258/260, A126), so the join
/// (Gate, Suffix, Spot) == (Parking.Name, Parking.Suffix,
/// Parking.Number) is the working reading, despite the SDK
/// doc calling PARKING_SPOT a taxi-point index. Kept as raw
/// ints so the dump can still prove the doc right elsewhere.
public sealed record FacilityJetwaySpot(
    int ParkingGate, int ParkingSuffix, int ParkingSpot);

/// Strict parser for the native wire format.
///
/// Layout deduced in report 05 and re-checked here:
/// header SIMCONNECT_RECV (dwSize, dwVersion, dwID) +
/// LIST_TEMPLATE (dwRequestID, dwArraySize, dwEntryNumber,
/// dwOutOf) = 28 bytes; entry = char[8] + int + 3xdouble
/// (Lla) + 3xfloat (Pbh, float in MSFS per Asobo) + int
/// Status + int Door + 4x(3xdouble XYZ) + 2xDWORD = 160
/// bytes exactly. The doc says the entry struct "inherits"
/// SIMCONNECT_RECV; if it really carried that 12-byte
/// header the entry would be 172 and this parser rejects
/// the page (logging size+hex) instead of misreading it.
/// Debugger D-07 is applied: dwID must be exactly 31 (32 is
/// CONTROLLERS_LIST) and stride exactly 160 before any
/// state is trusted for a verdict. A rejected page is
/// diagnostic gold for the LAB dump, never a verdict.
public static class JetwayDataWire
{
    public const uint RecvIdNull = 0;
    public const uint RecvIdException = 1;
    public const uint RecvIdOpen = 2;
    public const uint RecvIdQuit = 3;
    public const uint RecvIdJetwayData = 31;
    public const uint ExceptionJetwayData = 38;
    public const int HeaderSize = 28;
    public const int EntrySize = 160;
    public const int MaxEntriesPerPage = 4096;

    public sealed record PageHeader(
        uint DwSize, uint DwVersion, uint DwId,
        uint DwRequestId, uint DwArraySize,
        uint DwEntryNumber, uint DwOutOf);

    public static bool TryPeekRecv(
        ReadOnlySpan<byte> data, out uint dwSize, out uint dwId)
    {
        dwSize = 0;
        dwId = 0;
        if (data.Length < 12) return false;
        dwSize = BinaryPrimitives.ReadUInt32LittleEndian(data);
        dwId = BinaryPrimitives.ReadUInt32LittleEndian(data[8..]);
        return true;
    }

    public static bool TryParsePage(
        ReadOnlySpan<byte> data, DateTime receivedUtc,
        out PageHeader? header,
        out List<JetwayPhysicalState> states,
        out string error)
    {
        header = null;
        states = new List<JetwayPhysicalState>();
        error = "";
        if (data.Length < HeaderSize)
        {
            error = $"page too short: {data.Length} bytes";
            return false;
        }
        header = new PageHeader(
            BinaryPrimitives.ReadUInt32LittleEndian(data),
            BinaryPrimitives.ReadUInt32LittleEndian(data[4..]),
            BinaryPrimitives.ReadUInt32LittleEndian(data[8..]),
            BinaryPrimitives.ReadUInt32LittleEndian(data[12..]),
            BinaryPrimitives.ReadUInt32LittleEndian(data[16..]),
            BinaryPrimitives.ReadUInt32LittleEndian(data[20..]),
            BinaryPrimitives.ReadUInt32LittleEndian(data[24..]));
        if (header.DwId != RecvIdJetwayData)
        {
            error = $"dwID={header.DwId}, expected " +
                    $"{RecvIdJetwayData} (JETWAY_DATA)";
            return false;
        }
        if (header.DwSize != (uint)data.Length)
        {
            error = $"dwSize={header.DwSize} != buffer " +
                    $"{data.Length}";
            return false;
        }
        if (header.DwOutOf == 0 ||
            header.DwEntryNumber >= header.DwOutOf)
        {
            error = $"paging entry={header.DwEntryNumber} " +
                    $"outOf={header.DwOutOf}";
            return false;
        }
        if (header.DwArraySize > MaxEntriesPerPage)
        {
            error = $"dwArraySize={header.DwArraySize} " +
                    $"over cap {MaxEntriesPerPage}";
            return false;
        }
        var expected = HeaderSize +
            (long)header.DwArraySize * EntrySize;
        if (expected != data.Length)
        {
            // Do not derive a stride and parse anyway (D-07):
            // a different stride means our layout is wrong
            // and every offset after it would be fiction.
            error = $"size {data.Length} != {HeaderSize}+" +
                    $"{header.DwArraySize}*{EntrySize}=" +
                    $"{expected} (stride/layout not as deduced)";
            return false;
        }
        for (var i = 0; i < header.DwArraySize; i++)
        {
            var e = data.Slice(
                HeaderSize + i * EntrySize, EntrySize);
            var icao = ReadAnsi(e[..8]);
            var parkingIndex =
                BinaryPrimitives.ReadInt32LittleEndian(e[8..]);
            var lat = ReadF64(e, 12);
            var lon = ReadF64(e, 20);
            var alt = ReadF64(e, 28);
            if (parkingIndex < 0 ||
                !double.IsFinite(lat) || !double.IsFinite(lon) ||
                lat is < -90 or > 90 || lon is < -180 or > 180)
            {
                error = $"entry {i}: parkingIndex=" +
                        $"{parkingIndex} lat={lat} lon={lon}";
                states.Clear();
                return false;
            }
            states.Add(new JetwayPhysicalState(
                icao, parkingIndex,
                BinaryPrimitives.ReadInt32LittleEndian(e[48..]),
                BinaryPrimitives.ReadInt32LittleEndian(e[52..]),
                BinaryPrimitives.ReadUInt32LittleEndian(e[152..]),
                BinaryPrimitives.ReadUInt32LittleEndian(e[156..]),
                lat, lon, alt,
                ReadF32(e, 36), ReadF32(e, 40), ReadF32(e, 44),
                receivedUtc)
            {
                ExitDoorRelativePos = ReadXyz(e, 56),
                MainHandlePos = ReadXyz(e, 80),
                SecondaryHandle = ReadXyz(e, 104),
                WheelGroundLock = ReadXyz(e, 128)
            });
        }
        return true;
    }

    /// SIMCONNECT_RECV_EXCEPTION: dwSize, dwVersion, dwID,
    /// dwException, dwSendID, dwIndex (24 bytes).
    public static bool TryParseException(
        ReadOnlySpan<byte> data,
        out uint exception, out uint sendId, out uint index,
        out string error)
    {
        exception = 0;
        sendId = 0;
        index = 0;
        error = "";
        if (data.Length < 24)
        {
            error = $"exception too short: {data.Length}";
            return false;
        }
        var dwId = BinaryPrimitives.ReadUInt32LittleEndian(data[8..]);
        if (dwId != RecvIdException)
        {
            error = $"dwID={dwId}, expected {RecvIdException}";
            return false;
        }
        exception = BinaryPrimitives.ReadUInt32LittleEndian(data[12..]);
        sendId = BinaryPrimitives.ReadUInt32LittleEndian(data[16..]);
        index = BinaryPrimitives.ReadUInt32LittleEndian(data[20..]);
        return true;
    }

    public static string HexDump(
        ReadOnlySpan<byte> data, int maxBytes = 64)
    {
        var n = Math.Min(data.Length, maxBytes);
        var sb = new StringBuilder(n * 3);
        for (var i = 0; i < n; i++)
        {
            if (i > 0) sb.Append(' ');
            sb.Append(data[i].ToString("X2"));
        }
        if (data.Length > n) sb.Append(" ...");
        return sb.ToString();
    }

    private static string ReadAnsi(ReadOnlySpan<byte> bytes)
    {
        var end = bytes.IndexOf((byte)0);
        if (end < 0) end = bytes.Length;
        return Encoding.ASCII.GetString(bytes[..end]).Trim();
    }

    private static double ReadF64(ReadOnlySpan<byte> e, int offset) =>
        BitConverter.Int64BitsToDouble(
            BinaryPrimitives.ReadInt64LittleEndian(e[offset..]));

    private static float ReadF32(ReadOnlySpan<byte> e, int offset) =>
        BitConverter.Int32BitsToSingle(
            BinaryPrimitives.ReadInt32LittleEndian(e[offset..]));

    private static JetwayXyz ReadXyz(ReadOnlySpan<byte> e, int offset) =>
        new(ReadF64(e, offset), ReadF64(e, offset + 8),
            ReadF64(e, offset + 16));
}

/// A Facility parking reduced to what mapping validation
/// needs. Index is the TAXI_PARKING arrival ordinal (the
/// same ordinal taxi paths use), Number is the gate number.
public sealed record JetwayParkingCandidate(
    int Index, int Name, int Suffix, int Number,
    double Latitude, double Longitude);

public enum JetwayParkingIndexHypothesis
{
    Inconclusive = 0,
    /// H1: ParkingIndex == FacilityParking.Index (ordinal).
    OrdinalFacilityIndex = 1,
    /// H2: ParkingIndex == gate Number (258). Ambiguous
    /// across name/suffix, so never enough on its own to
    /// address individual requests.
    GateNumber = 2,
    /// H3: dense 0..N-1 over jetway parkings only. Usable
    /// only through the learned map, after stability.
    DenseJetwayOrdinal = 3
}

public sealed record JetwayMappingEntry(
    int ParkingIndex,
    int NearestParkingIndex,
    int NearestName,
    int NearestSuffix,
    int NearestNumber,
    double DistanceMeters,
    double SecondDistanceMeters,
    bool Ambiguous,
    bool MatchesOrdinal,
    bool MatchesNumber);

public sealed record JetwayMappingReport(
    string Icao,
    int TotalStates,
    int DistinctParkingIndices,
    int ClearEntries,
    int OrdinalMatches,
    int NumberMatches,
    int DuplicateParkingIndices,
    int AmbiguousEntries,
    double MedianDistanceMeters,
    double MaxDistanceMeters,
    JetwayParkingIndexHypothesis Hypothesis,
    IReadOnlyList<JetwayMappingEntry> Entries,
    IReadOnlyDictionary<int, int> LearnedParkingIndexToFacilityIndex,
    bool LearnedMapComplete,
    string Reason)
{
    /// Strong enough to address individual ParkingIndex
    /// requests without a second confirming snapshot: the
    /// ordinal hypothesis matched (nearly) every clear
    /// entry. A merely learned (H3) map must first repeat
    /// identically on a later snapshot; the client enforces
    /// that, this report only states the evidence.
    public bool OrdinalValidated =>
        Hypothesis == JetwayParkingIndexHypothesis
            .OrdinalFacilityIndex && LearnedMapComplete;
}

/// Validates what ParkingIndex means at one airport by
/// crossing a full dump against the Facility parkings.
/// Nothing is assumed: the nearest parking by position is
/// the ground truth candidate, shared-stand ambiguity
/// (second neighbour almost as close) is excluded from the
/// match rates instead of being silently counted, and the
/// learned map is only complete when every distinct
/// ParkingIndex resolves clearly and without conflicts.
public static class JetwayParkingIndexValidator
{
    /// A jetway sits tens of metres from its stand centre;
    /// beyond this the "nearest" parking is not evidence.
    public const double MaxClearDistanceMeters = 200;
    /// Second neighbour this close to the first means a
    /// shared L/C/R stand or adjacent gates: ambiguous.
    public const double AmbiguityMarginMeters = 15;
    public const double RequiredMatchRate = 0.95;

    public static JetwayMappingReport Validate(
        string icao,
        IReadOnlyList<JetwayPhysicalState> states,
        IReadOnlyList<JetwayParkingCandidate> parkings)
    {
        var entries = new List<JetwayMappingEntry>();
        foreach (var s in states)
        {
            JetwayParkingCandidate? best = null;
            var bestDist = double.MaxValue;
            var secondDist = double.MaxValue;
            foreach (var p in parkings)
            {
                var d = HaversineMeters(
                    s.Latitude, s.Longitude,
                    p.Latitude, p.Longitude);
                if (d < bestDist)
                {
                    secondDist = bestDist;
                    bestDist = d;
                    best = p;
                }
                else if (d < secondDist)
                {
                    secondDist = d;
                }
            }
            if (best == null)
            {
                entries.Add(new JetwayMappingEntry(
                    s.ParkingIndex, -1, 0, 0, 0,
                    double.NaN, double.NaN, true, false, false));
                continue;
            }
            var ambiguous =
                bestDist > MaxClearDistanceMeters ||
                secondDist < bestDist + AmbiguityMarginMeters;
            entries.Add(new JetwayMappingEntry(
                s.ParkingIndex, best.Index, best.Name,
                best.Suffix, best.Number, bestDist, secondDist,
                ambiguous,
                s.ParkingIndex == best.Index,
                s.ParkingIndex == best.Number));
        }

        var clear = entries.Where(e => !e.Ambiguous).ToList();
        var ordinalMatches = clear.Count(e => e.MatchesOrdinal);
        var numberMatches = clear.Count(e => e.MatchesNumber);
        var distinct = states.Select(s => s.ParkingIndex)
            .Distinct().ToList();
        var duplicates = states.Count - distinct.Count;
        var distances = entries
            .Where(e => double.IsFinite(e.DistanceMeters))
            .Select(e => e.DistanceMeters).OrderBy(d => d)
            .ToList();
        var median = distances.Count == 0
            ? double.NaN
            : distances[distances.Count / 2];
        var max = distances.Count == 0
            ? double.NaN
            : distances[^1];

        // Learned map: one clear, consistent nearest parking
        // per distinct ParkingIndex. Two entries sharing a
        // ParkingIndex and the same nearest parking are a
        // double-jetway candidate, not a conflict; the same
        // ParkingIndex pointing at two parkings, or two
        // ParkingIndices claiming one parking, is a conflict
        // and leaves the map incomplete.
        var learned = new Dictionary<int, int>();
        var conflict = false;
        foreach (var group in entries.GroupBy(e => e.ParkingIndex))
        {
            var clearInGroup = group.Where(e => !e.Ambiguous)
                .ToList();
            if (clearInGroup.Count != group.Count())
                continue;
            var targets = clearInGroup
                .Select(e => e.NearestParkingIndex).Distinct()
                .ToList();
            if (targets.Count != 1)
            {
                conflict = true;
                continue;
            }
            learned[group.Key] = targets[0];
        }
        if (learned.Values.Distinct().Count() != learned.Count)
            conflict = true;
        var learnedComplete = !conflict &&
            distinct.Count > 0 &&
            learned.Count == distinct.Count;

        var hypothesis = JetwayParkingIndexHypothesis.Inconclusive;
        string reason;
        if (states.Count == 0)
        {
            reason = "sin estados: nada que validar";
        }
        else if (parkings.Count == 0)
        {
            reason = "sin parkings Facility: no se puede cruzar";
        }
        else if (clear.Count == 0)
        {
            reason = "ningun vecino claro (distancia/ambiguedad)";
        }
        else if ((double)ordinalMatches / clear.Count >=
                 RequiredMatchRate)
        {
            hypothesis = JetwayParkingIndexHypothesis
                .OrdinalFacilityIndex;
            reason = $"H1 ordinal: {ordinalMatches}/{clear.Count}" +
                     " claros coinciden con FacilityParking.Index";
        }
        else if ((double)numberMatches / clear.Count >=
                 RequiredMatchRate)
        {
            hypothesis = JetwayParkingIndexHypothesis.GateNumber;
            reason = $"H2 numero de gate: {numberMatches}/" +
                     $"{clear.Count} claros (ambiguo entre " +
                     "nombre/sufijo: no basta para pedir indices)";
        }
        else if (distinct.Min() == 0 &&
                 distinct.Max() == distinct.Count - 1)
        {
            hypothesis = JetwayParkingIndexHypothesis
                .DenseJetwayOrdinal;
            reason = $"H3 denso 0..{distinct.Count - 1}: solo " +
                     "usable con mapa aprendido estable";
        }
        else
        {
            reason = $"sin hipotesis: ordinal {ordinalMatches}/" +
                     $"{clear.Count}, numero {numberMatches}/" +
                     $"{clear.Count}, rango " +
                     $"{distinct.Min()}..{distinct.Max()}";
        }
        if (conflict)
            reason += "; mapa aprendido con conflictos";
        else if (!learnedComplete && states.Count > 0)
            reason += $"; mapa aprendido incompleto " +
                      $"({learned.Count}/{distinct.Count})";

        return new JetwayMappingReport(
            icao, states.Count, distinct.Count, clear.Count,
            ordinalMatches, numberMatches, duplicates,
            entries.Count(e => e.Ambiguous), median, max,
            hypothesis, entries, learned, learnedComplete,
            reason);
    }

    public static double HaversineMeters(
        double lat1, double lon1, double lat2, double lon2)
    {
        const double earthRadius = 6371000;
        var dLat = (lat2 - lat1) * Math.PI / 180;
        var dLon = (lon2 - lon1) * Math.PI / 180;
        var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                Math.Cos(lat1 * Math.PI / 180) *
                Math.Cos(lat2 * Math.PI / 180) *
                Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        return 2 * earthRadius * Math.Asin(Math.Sqrt(a));
    }
}
