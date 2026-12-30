using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.FlightSimulator.SimConnect;

namespace TrafficBrain.SimInterface;

/// Fase 2 (frente c): RequestJetwayData defensivo.
///
/// Transport order (mode auto, the default):
///   1. Managed wrapper, ONLY if the reflection probe finds
///      a method shape we may invoke without guessing plus
///      a response event. Runs on the main pump thread.
///   2. Native P/Invoke on the SimConnect.dll already in
///      the output, on a SECOND connection with its own
///      thread ("TrafficBrain JetwayData"). This is an
///      architecture decision (one more SimConnect client),
///      not zero impact; the main client's threading, queue
///      and generation model are untouched. Kill switch:
///      TRAFFICBRAIN_JETWAY_DATA=off|managed|native|auto.
///   3. Neither: availability Unavailable/Degraded and every
///      consumer falls back to today's positional verdict.
///      Nothing here ever fabricates a dock state.
///
/// Correlation: the native call has no requestId, so one
/// request in flight per transport, FIFO queue, coalescing
/// of identical requests, 5 s timeout, max 1 send/second,
/// exception attribution by GetLastSentPacketID read
/// immediately after sending on the sending thread (the
/// pattern creates already use). Responses are validated
/// against the request (ICAO echo, requested index set).
///
/// Failure policy: dwIndex=1 (ICAO wrong / airport not
/// spawned) backs off 30 s for that ICAO; dwIndex=99 on an
/// "all" request (ghost jetway, GSX/DevSupport) falls back
/// to a bounded individual sweep over Facility jetway
/// candidates (max 128, 1/s, cost logged) and blacklists
/// bad indices for the session, after which "all" becomes
/// an explicit array of known-good indices; dwIndex=2 on
/// an array splits into individual requests to find the
/// bad index. A missing native DLL/entry point disables
/// the native transport for the process and logs once.
///
/// Default behaviour change is read-only and minimal: one
/// probe log line per session and, unless
/// TRAFFICBRAIN_JETWAY_DATA_AUTODUMP=0, one "all" dump when
/// jetway placeholders are prepared for an airport. The
/// LAB also calls RequestJetwayDataDump manually (LAB
/// DUMP button, repeatable) and schedules one 30 s after
/// each confirmed LAB arm (JetwayHelper, ronda 6), so the
/// session returns ParkingIndex/Status/AttachedObjectId
/// evidence before and after A/B/C. No polling loop is
/// started here; dock/retract consumers may call
/// RequestJetwayData at their own cadence (coalesced and
/// rate-limited inside) and read the last snapshot.
public partial class SimConnectClient
{
    private enum JetwayDataMode { Auto, Managed, Native, Off }

    private sealed record JetwayDataRequest(
        string Icao, int[]? Indices, string Purpose,
        bool AllowUnvalidatedIndices, bool IsDump,
        DateTime QueuedUtc)
    {
        public string Key =>
            Icao + "|" + (Indices == null
                ? "ALL"
                : string.Join(",", Indices));
        public HashSet<JetwayDataTransport> Attempted { get; } =
            new();
    }

    private static readonly JetwayDataMode _jetwayDataMode =
        ParseJetwayDataMode(
            Environment.GetEnvironmentVariable(
                "TRAFFICBRAIN_JETWAY_DATA"));
    private static readonly bool _jetwayDataAutoDump =
        Environment.GetEnvironmentVariable(
            "TRAFFICBRAIN_JETWAY_DATA_AUTODUMP") != "0";
    private static readonly int _jetwayDataConfigIndex =
        int.TryParse(Environment.GetEnvironmentVariable(
            "TRAFFICBRAIN_JETWAY_DATA_CONFIG_INDEX"),
            out var cfgIndex) ? cfgIndex : 0;

    private static JetwayDataMode ParseJetwayDataMode(
        string? raw) => raw?.Trim().ToLowerInvariant() switch
        {
            "off" => JetwayDataMode.Off,
            "managed" => JetwayDataMode.Managed,
            "native" => JetwayDataMode.Native,
            _ => JetwayDataMode.Auto
        };

    private readonly object _jetwayDataLock = new();
    private JetwayManagedSurface? _jetwayManagedSurface;
    private bool _jetwayManagedBroken;
    private string _jetwayManagedBrokenReason = "";
    private JetwayNativeClient? _jetwayNative;
    private string? _jetwayNativeUnavailableReason;
    private JetwayDataAvailability _jetwayDataAvailability =
        _jetwayDataMode == JetwayDataMode.Off
            ? JetwayDataAvailability.Disabled
            : JetwayDataAvailability.NotProbed;
    private JetwayDataTransport _jetwayDataLastTransport =
        JetwayDataTransport.None;
    private string _jetwayDataDegradedReason = "";
    private JetwayDataSnapshot? _jetwayDataSnapshot;
    private readonly Queue<JetwayDataRequest> _jetwayDataQueue =
        new();
    private JetwayDataRequest? _jetwayDataInFlight;
    private DateTime _jetwayDataLastSentUtc = DateTime.MinValue;
    private Timer? _jetwayDataRateTimer;
    private readonly HashSet<string> _jetwayDataDumpedIcaos =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime>
        _jetwayDataBackoffUntil = new(
            StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<int>>
        _jetwayDataBlacklist = new(
            StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, JetwayMappingReport>
        _jetwayMappingReports = new(
            StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int>
        _jetwayMappingStableCount = new(
            StringComparer.OrdinalIgnoreCase);

    // Facility context for mapping validation / sweep
    // candidates. Written on the pump thread, read under
    // _jetwayDataLock via snapshots taken at request time.
    private readonly List<FacilityJetwaySpot>
        _jetwayDataFacilitySpots = new();
    private int _jetwayDataFacilityJetwayCount = -1;
    private string _jetwayDataFacilityIcao = "";
    private List<JetwayParkingCandidate>
        _jetwayDataParkingCandidates = new();

    /// Raised on the transport thread (pump for managed,
    /// native thread for P/Invoke) with a complete or
    /// merged snapshot. Subscribers must not block.
    public event Action<JetwayDataSnapshot>? JetwayDataReceived;

    public JetwayDataAvailability JetwayDataStatus
    {
        get { lock (_jetwayDataLock) return _jetwayDataAvailability; }
    }

    public JetwayDataTransport JetwayDataLastTransport
    {
        get { lock (_jetwayDataLock) return _jetwayDataLastTransport; }
    }

    public string JetwayDataDegradedReason
    {
        get { lock (_jetwayDataLock) return _jetwayDataDegradedReason; }
    }

    public JetwayDataSnapshot? LastJetwayDataSnapshot
    {
        get { lock (_jetwayDataLock) return _jetwayDataSnapshot; }
    }

    public JetwayMappingReport? JetwayMappingFor(string icao)
    {
        lock (_jetwayDataLock)
            return _jetwayMappingReports.TryGetValue(
                icao.Trim(), out var report) ? report : null;
    }

    /// True only when individual ParkingIndex requests are
    /// evidence-based at this airport: ordinal hypothesis
    /// validated, or a complete learned map repeated
    /// identically on two snapshots.
    public bool JetwayParkingIndexValidated(string icao)
    {
        lock (_jetwayDataLock)
            return JetwayParkingIndexValidatedLocked(icao.Trim());
    }

    private bool JetwayParkingIndexValidatedLocked(string icao)
    {
        if (!_jetwayMappingReports.TryGetValue(icao, out var r))
            return false;
        return r.OrdinalValidated ||
               (r.LearnedMapComplete &&
                _jetwayMappingStableCount.TryGetValue(
                    icao, out var stable) && stable >= 2);
    }

    /// Translate a Facility parking ordinal to the
    /// ParkingIndex to request, when validated. Under H1
    /// they are the same number; under a learned H3 map
    /// this is the reverse lookup. False = do not guess.
    public bool TryGetJetwayParkingIndex(
        string icao, int facilityParkingIndex,
        out int parkingIndex)
    {
        parkingIndex = -1;
        lock (_jetwayDataLock)
        {
            if (!JetwayParkingIndexValidatedLocked(icao.Trim()) ||
                !_jetwayMappingReports.TryGetValue(
                    icao.Trim(), out var report))
                return false;
            foreach (var (pi, facility) in
                     report.LearnedParkingIndexToFacilityIndex)
            {
                if (facility != facilityParkingIndex) continue;
                parkingIndex = pi;
                return true;
            }
            return false;
        }
    }

    /// Physical state for one Facility parking, fresh only.
    public bool TryGetJetwayStateForFacilityParking(
        string icao, int facilityParkingIndex, TimeSpan maxAge,
        out JetwayPhysicalState? state)
    {
        state = null;
        if (!TryGetJetwayParkingIndex(
                icao, facilityParkingIndex, out var pi))
            return false;
        var snapshot = LastJetwayDataSnapshot;
        if (snapshot == null ||
            !snapshot.Icao.Equals(icao.Trim(),
                StringComparison.OrdinalIgnoreCase))
            return false;
        state = snapshot.ByParkingIndex(pi)
            .FirstOrDefault(s => s.IsFresh(maxAge));
        return state != null;
    }

    /// The FULLY_ATTACHED verdict: fresh snapshot, Status 7,
    /// AttachedObjectId == the helper/aircraft ObjectId.
    /// This also tests, in the LAB dump, whether ObjectIds
    /// match across the second connection: if a visually
    /// docked helper never appears as AttachedObjectId,
    /// this stays false and the positional verdict rules.
    public bool IsJetwayFullyAttachedTo(
        string icao, uint objectId, TimeSpan maxAge,
        out JetwayPhysicalState? state)
    {
        state = null;
        var snapshot = LastJetwayDataSnapshot;
        if (snapshot == null ||
            !snapshot.Icao.Equals(icao.Trim(),
                StringComparison.OrdinalIgnoreCase))
            return false;
        state = snapshot.FullyAttachedTo(objectId, maxAge);
        return state != null;
    }

    public bool IsJetwayRestAtFacilityParking(
        string icao, int facilityParkingIndex, TimeSpan maxAge,
        out JetwayPhysicalState? state)
    {
        var found = TryGetJetwayStateForFacilityParking(
            icao, facilityParkingIndex, maxAge, out state);
        return found && state!.IsRest;
    }

    /// LAB/manual dump: probe (once) + one "all" request.
    /// Returns an honest ack: queued/coalesced/refused and
    /// why, never "done" before the sim answers.
    public string RequestJetwayDataDump(
        string icao, string purpose = "LAB DUMP")
    {
        ProbeJetwayDataSurface();
        return RequestJetwayData(
            icao, null, purpose, isDump: true,
            bypassBackoff: true);
    }

    /// Queue one request. indices == null means every
    /// jetway at the airport. Explicit indices are refused
    /// until the ParkingIndex mapping is validated at that
    /// airport, unless the LAB explicitly passes
    /// allowUnvalidatedIndices (logged as an experiment).
    public string RequestJetwayData(
        string icao, int[]? indices = null,
        string purpose = "poll",
        bool allowUnvalidatedIndices = false,
        bool isDump = false, bool bypassBackoff = false) =>
        RequestJetwayDataCore(icao, indices, purpose,
            allowUnvalidatedIndices, isDump, bypassBackoff,
            bypassQueueCap: false);

    private string RequestJetwayDataCore(
        string icao, int[]? indices, string purpose,
        bool allowUnvalidatedIndices, bool isDump,
        bool bypassBackoff, bool bypassQueueCap)
    {
        if (_jetwayDataMode == JetwayDataMode.Off)
            return "JetwayData desactivado " +
                   "(TRAFFICBRAIN_JETWAY_DATA=off); veredicto " +
                   "posicional";
        icao = (icao ?? "").Trim().ToUpperInvariant();
        if (icao.Length is < 3 or > 8)
            return $"JetwayData: ICAO invalido '{icao}'";
        if (!_connected)
            return "JetwayData: sin conexion SimConnect; " +
                   "no encolado";
        if (indices is { Length: 0 })
            indices = null;
        if (indices != null)
        {
            indices = indices.Distinct().OrderBy(i => i)
                .ToArray();
            if (indices.Any(i => i < 0))
                return "JetwayData: ParkingIndex negativo; " +
                       "no encolado";
            if (!allowUnvalidatedIndices &&
                !JetwayParkingIndexValidated(icao))
                return $"JetwayData: mapeo ParkingIndex sin " +
                       $"validar en {icao}; pide primero un " +
                       "dump completo (LAB) o pasa " +
                       "allowUnvalidatedIndices";
            if (allowUnvalidatedIndices &&
                !JetwayParkingIndexValidated(icao))
                _logger.LogWarning(
                    "🧰 JetwayData LAB: indices sin validar " +
                    "{Indices} en {Icao} ({Purpose})",
                    string.Join(",", indices), icao, purpose);
        }
        var request = new JetwayDataRequest(
            icao, indices, purpose,
            allowUnvalidatedIndices, isDump, DateTime.UtcNow);
        lock (_jetwayDataLock)
        {
            if (!bypassBackoff &&
                _jetwayDataBackoffUntil.TryGetValue(
                    icao, out var until) &&
                DateTime.UtcNow < until)
                return $"JetwayData: {icao} en backoff hasta " +
                       $"{until:HH:mm:ss} UTC (dwIndex=1); " +
                       "no encolado";
            // Ronda 8 (P1-1): el purpose no va en la clave,
            // asi que un coalescido NO genera cabecera con
            // el purpose nuevo: manda el que ya estaba. El
            // ack lo nombra (y desde cuando) para que Jon
            // busque esa cabecera y no concluya que la foto
            // se perdio; la foto es de cuando se envio el
            // que manda, puede ser anterior a esta peticion
            // (p. ej. auto-dump pre-claim).
            var coalesced =
                _jetwayDataInFlight?.Key == request.Key
                    ? _jetwayDataInFlight
                    : _jetwayDataQueue.FirstOrDefault(
                        q => q.Key == request.Key);
            if (coalesced != null)
                return $"JetwayData: ya " +
                       $"{(coalesced == _jetwayDataInFlight ? "en vuelo" : "en cola")} " +
                       $"para {request.Key} con purpose " +
                       $"'{coalesced.Purpose}' (pedido " +
                       $"{coalesced.QueuedUtc:HH:mm:ss} UTC); " +
                       $"coalescido: NO se encolo " +
                       $"'{purpose}' y no vendra cabecera " +
                       $"con ese purpose, busca la de " +
                       $"'{coalesced.Purpose}'. Si necesitas " +
                       $"una foto con tu purpose, espera a " +
                       $"esa cabecera y repulsa";
            if (!bypassQueueCap && _jetwayDataQueue.Count >= 8)
                return "JetwayData: cola llena (8); no encolado";
            _jetwayDataQueue.Enqueue(request);
        }
        PumpJetwayDataQueue();
        return $"JetwayData: encolado {request.Key} " +
               $"({purpose}); el veredicto llega en el log/" +
               "snapshot, no en este ack";
    }

    /// Probe the managed wrapper surface once per session
    /// and log it verbatim. Safe from any thread; invoking
    /// and subscribing happen on the pump.
    public JetwayManagedSurface? ProbeJetwayDataSurface()
    {
        lock (_jetwayDataLock)
        {
            if (_jetwayManagedSurface != null)
                return _jetwayManagedSurface;
        }
        JetwayManagedSurface surface;
        try
        {
            surface = JetwayManagedReflection.Probe(
                typeof(SimConnect));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "🧰 JetwayData probe fallo; se degrada a " +
                "P/Invoke nativo");
            lock (_jetwayDataLock)
            {
                _jetwayManagedBroken = true;
                _jetwayManagedBrokenReason =
                    "probe: " + ex.Message;
            }
            return null;
        }
        lock (_jetwayDataLock)
            _jetwayManagedSurface ??= surface;
        _logger.LogInformation(
            "🧰 JetwayData probe wrapper: {Surface} modo={Mode}",
            surface.Describe(), _jetwayDataMode);
        if (!surface.CanInvoke &&
            _jetwayDataMode != JetwayDataMode.Managed)
            _logger.LogInformation(
                "🧰 JetwayData: wrapper sin superficie " +
                "invocable sin adivinar; transporte = " +
                "P/Invoke nativo segunda conexion");
        return surface;
    }

    private JetwayDataTransport ChooseJetwayTransport(
        JetwayDataRequest request)
    {
        lock (_jetwayDataLock)
        {
            var managedUsable =
                (_jetwayDataMode == JetwayDataMode.Auto ||
                 _jetwayDataMode == JetwayDataMode.Managed) &&
                !_jetwayManagedBroken &&
                _jetwayManagedSurface is { CanInvoke: true } &&
                // IcaoOnly cannot honour an index list.
                !(request.Indices != null &&
                  _jetwayManagedSurface.Shape ==
                      JetwayManagedCallShape.IcaoOnly) &&
                !request.Attempted.Contains(
                    JetwayDataTransport.ManagedReflection);
            if (managedUsable)
                return JetwayDataTransport.ManagedReflection;
            var nativeUsable =
                (_jetwayDataMode == JetwayDataMode.Auto ||
                 _jetwayDataMode == JetwayDataMode.Native) &&
                _jetwayNativeUnavailableReason == null &&
                !request.Attempted.Contains(
                    JetwayDataTransport.NativePInvoke);
            return nativeUsable
                ? JetwayDataTransport.NativePInvoke
                : JetwayDataTransport.None;
        }
    }

    private void PumpJetwayDataQueue()
    {
        JetwayDataRequest request;
        JetwayDataTransport transport;
        lock (_jetwayDataLock)
        {
            if (_jetwayDataInFlight != null ||
                _jetwayDataQueue.Count == 0)
                return;
            request = _jetwayDataQueue.Peek();
            var sinceSent = DateTime.UtcNow -
                _jetwayDataLastSentUtc;
            if (_jetwayDataLastSentUtc != DateTime.MinValue &&
                sinceSent.TotalSeconds < 1)
            {
                // Max 1 send/second sustained, whichever
                // transport; re-pump when the window opens.
                _jetwayDataRateTimer?.Dispose();
                _jetwayDataRateTimer = new Timer(
                    _ => PumpJetwayDataQueue(), null,
                    TimeSpan.FromSeconds(1) - sinceSent,
                    Timeout.InfiniteTimeSpan);
                return;
            }
            transport = ChooseJetwayTransport(request);
            _jetwayDataQueue.Dequeue();
            if (transport == JetwayDataTransport.None)
            {
                _jetwayDataAvailability =
                    _jetwayNativeUnavailableReason != null ||
                    _jetwayDataMode == JetwayDataMode.Managed
                        ? JetwayDataAvailability.Unavailable
                        : JetwayDataAvailability.Degraded;
                _jetwayDataDegradedReason =
                    _jetwayNativeUnavailableReason ??
                    (_jetwayManagedBroken
                        ? _jetwayManagedBrokenReason
                        : "sin transporte JetwayData utilizable");
                _logger.LogWarning(
                    "🧰 JetwayData DEGRADADO: {Reason}; " +
                    "veredicto posicional como hasta ahora",
                    _jetwayDataDegradedReason);
            }
            else
            {
                _jetwayDataInFlight = request;
                request.Attempted.Add(transport);
                _jetwayDataLastSentUtc = DateTime.UtcNow;
            }
        }
        if (transport == JetwayDataTransport.None)
        {
            // Only this request is dropped; the next queued
            // one may still have an untried transport.
            PumpJetwayDataQueue();
            return;
        }
        if (transport == JetwayDataTransport.ManagedReflection)
            SendJetwayDataManaged(request);
        else
            SendJetwayDataNative(request);
    }

    private void CompleteJetwayDataInFlight(
        JetwayDataRequest request)
    {
        lock (_jetwayDataLock)
        {
            if (ReferenceEquals(_jetwayDataInFlight, request))
                _jetwayDataInFlight = null;
        }
    }

    private void OnJetwayDataSnapshot(
        JetwayDataRequest request,
        List<JetwayPhysicalState> states,
        JetwayDataTransport transport)
    {
        // Validate against the request: ICAO echo and, for
        // explicit indices, the returned set must be a
        // subset of what was asked. A mismatch is logged
        // and discarded, never applied.
        var badIcao = states.Where(s =>
            s.Icao.Length > 0 &&
            !s.Icao.Equals(request.Icao,
                StringComparison.OrdinalIgnoreCase)).ToList();
        if (badIcao.Count > 0)
        {
            OnJetwayDataFailure(request, transport, null,
                $"eco ICAO distinto: pedido {request.Icao}, " +
                $"recibido {badIcao[0].Icao}");
            return;
        }
        if (request.Indices != null)
        {
            var asked = request.Indices.ToHashSet();
            var extra = states
                .Where(s => !asked.Contains(s.ParkingIndex))
                .ToList();
            if (extra.Count > 0)
            {
                OnJetwayDataFailure(request, transport, null,
                    "ParkingIndex no pedido: " +
                    string.Join(",", extra.Select(
                        s => s.ParkingIndex)));
                return;
            }
        }
        CompleteJetwayDataInFlight(request);
        var now = DateTime.UtcNow;
        JetwayDataSnapshot snapshot;
        JetwayMappingReport? report = null;
        lock (_jetwayDataLock)
        {
            _jetwayDataAvailability =
                JetwayDataAvailability.Ready;
            _jetwayDataLastTransport = transport;
            _jetwayDataDegradedReason = "";
            if (request.Indices != null &&
                _jetwayDataSnapshot is { } previous &&
                previous.Icao.Equals(request.Icao,
                    StringComparison.OrdinalIgnoreCase))
            {
                // Partial answer: merge by ParkingIndex +
                // JetwayObjectId, keep the rest of the foto.
                var merged = previous.States
                    .Where(old => !states.Any(n =>
                        n.ParkingIndex == old.ParkingIndex &&
                        n.JetwayObjectId == old.JetwayObjectId))
                    .Concat(states)
                    .OrderBy(s => s.ParkingIndex)
                    .ToList();
                snapshot = new JetwayDataSnapshot(
                    request.Icao, merged, now, transport,
                    request.Purpose);
            }
            else
            {
                snapshot = new JetwayDataSnapshot(
                    request.Icao, states, now, transport,
                    request.Purpose);
            }
            _jetwayDataSnapshot = snapshot;
            if (request.Indices == null)
                report = UpdateJetwayMappingLocked(
                    request.Icao, states);
        }
        LogJetwayDataSnapshot(request, snapshot, report);
        try
        {
            JetwayDataReceived?.Invoke(snapshot);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "🧰 JetwayData: suscriptor fallo");
        }
        PumpJetwayDataQueue();
    }

    private JetwayMappingReport? UpdateJetwayMappingLocked(
        string icao, List<JetwayPhysicalState> states)
    {
        if (_jetwayDataParkingCandidates.Count == 0 ||
            !_jetwayDataFacilityIcao.Equals(icao,
                StringComparison.OrdinalIgnoreCase))
            return null;
        var report = JetwayParkingIndexValidator.Validate(
            icao, states, _jetwayDataParkingCandidates);
        var previous = _jetwayMappingReports.TryGetValue(
            icao, out var old) ? old : null;
        var sameMap = previous != null &&
            previous.LearnedMapComplete &&
            report.LearnedMapComplete &&
            previous.LearnedParkingIndexToFacilityIndex.Count ==
                report.LearnedParkingIndexToFacilityIndex.Count &&
            report.LearnedParkingIndexToFacilityIndex.All(kv =>
                previous.LearnedParkingIndexToFacilityIndex
                    .TryGetValue(kv.Key, out var v) &&
                v == kv.Value);
        _jetwayMappingStableCount[icao] = sameMap
            ? (_jetwayMappingStableCount.TryGetValue(
                   icao, out var n) ? n + 1 : 2)
            : 1;
        _jetwayMappingReports[icao] = report;
        return report;
    }

    private void LogJetwayDataSnapshot(
        JetwayDataRequest request, JetwayDataSnapshot snapshot,
        JetwayMappingReport? report)
    {
        var states = snapshot.States;
        var attached = states.Count(s =>
            s.Status == JetwayPhysicalStatus.FullyAttached);
        var rest = states.Count(s => s.IsRest);
        _logger.LogInformation(
            "🧰 JetwayData {Icao} ({Purpose}, {Transport}): " +
            "{Count} jetways, FULLY_ATTACHED={Attached}, " +
            "REST={Rest}, ParkingIndex " +
            "{Min}..{Max} distintos={Distinct}",
            request.Icao, request.Purpose, snapshot.Transport,
            states.Count, attached, rest,
            states.Count == 0 ? -1 :
                states.Min(s => s.ParkingIndex),
            states.Count == 0 ? -1 :
                states.Max(s => s.ParkingIndex),
            states.Select(s => s.ParkingIndex).Distinct()
                .Count());
        if (report != null)
            _logger.LogInformation(
                "🧰 JetwayData mapeo {Icao}: hipotesis=" +
                "{Hypothesis} claros={Clear}/{Total} " +
                "ordinal={Ordinal} numero={Number} " +
                "ambiguos={Ambiguous} duplicados={Dup} " +
                "distMediana={Median:F0} m max={Max:F0} m " +
                "mapaCompleto={Complete} validado={Validated} " +
                "({Reason})",
                report.Icao, report.Hypothesis,
                report.ClearEntries, report.TotalStates,
                report.OrdinalMatches, report.NumberMatches,
                report.AmbiguousEntries,
                report.DuplicateParkingIndices,
                report.MedianDistanceMeters,
                report.MaxDistanceMeters,
                report.LearnedMapComplete,
                JetwayParkingIndexValidated(request.Icao),
                report.Reason);
        foreach (var s in states.Where(s =>
                     s.Status ==
                         JetwayPhysicalStatus.FullyAttached))
            _logger.LogInformation(
                "🧰 JetwayData FULLY_ATTACHED {Icao} " +
                "parkingIndex={ParkingIndex} door={Door} " +
                "jetwayObjectId={JetwayId} " +
                "attachedObjectId={AttachedId}",
                s.Icao, s.ParkingIndex, s.Door,
                s.JetwayObjectId, s.AttachedObjectId);
        if (!request.IsDump) return;
        // LAB dump: one line per jetway with its nearest
        // Facility parking, so H1/H2/H3 and the 258/260
        // question are readable from a single log.
        var byIndex = report?.Entries
            .GroupBy(e => e.ParkingIndex)
            .ToDictionary(g => g.Key, g => g.First());
        foreach (var s in states.Take(256))
        {
            var near = byIndex != null &&
                       byIndex.TryGetValue(
                           s.ParkingIndex, out var e)
                ? $"vecino idx={e.NearestParkingIndex} " +
                  $"name={e.NearestName} suffix=" +
                  $"{e.NearestSuffix} numero=" +
                  $"{e.NearestNumber} dist=" +
                  $"{e.DistanceMeters:F0} m" +
                  (e.Ambiguous ? " AMBIGUO" : "")
                : "vecino sin cruzar (sin layout Facility)";
            _logger.LogInformation(
                "🧰 JetwayData DUMP {Icao} parkingIndex=" +
                "{ParkingIndex} status={Raw}({Status}) " +
                "door={Door} jetwayId={JetwayId} " +
                "attachedId={AttachedId} lat={Lat:F6} " +
                "lon={Lon:F6} {Near}",
                request.Icao, s.ParkingIndex, s.RawStatus,
                s.Status, s.Door, s.JetwayObjectId,
                s.AttachedObjectId, s.Latitude, s.Longitude,
                near);
        }
        if (states.Count > 256)
            _logger.LogInformation(
                "🧰 JetwayData DUMP truncado a 256 de {Count}",
                states.Count);
        // Cross-connection ObjectId check: do the attached
        // ids name helpers the main connection created?
        // Read _jetwayHelpers on the pump, where it lives.
        var attachedIds = states
            .Where(s => s.AttachedObjectId != 0)
            .Select(s => s.AttachedObjectId).ToList();
        if (attachedIds.Count > 0)
            Enqueue(sc =>
            {
                var matches = attachedIds.Count(id =>
                    _jetwayHelpers.ContainsKey(id));
                _logger.LogInformation(
                    "🧰 JetwayData DUMP cruce ObjectId: " +
                    "{Matches}/{Total} attachedObjectId son " +
                    "helpers de la conexion principal " +
                    "(valida IDs globales entre conexiones)",
                    matches, attachedIds.Count);
            });
    }

    /// dwIndex: 1 ICAO/not spawned, 2 bad index, 99
    /// internal (ghost jetway). Null = local failure
    /// (timeout, parse, HRESULT, transport broken).
    private void OnJetwayDataFailure(
        JetwayDataRequest request, JetwayDataTransport transport,
        uint? dwIndex, string reason)
    {
        CompleteJetwayDataInFlight(request);
        _logger.LogWarning(
            "🧰 JetwayData fallo {Key} ({Purpose}, " +
            "{Transport}, dwIndex={DwIndex}): {Reason}",
            request.Key, request.Purpose, transport,
            dwIndex?.ToString() ?? "-", reason);
        lock (_jetwayDataLock)
        {
            if (_jetwayDataAvailability !=
                JetwayDataAvailability.Unavailable)
                _jetwayDataAvailability =
                    JetwayDataAvailability.Degraded;
            _jetwayDataDegradedReason = reason;
            if (dwIndex == 1)
                _jetwayDataBackoffUntil[request.Icao] =
                    DateTime.UtcNow.AddSeconds(30);
        }
        // Transport-level failure in auto mode: one retry on
        // the other transport, never a loop.
        if (dwIndex == null &&
            _jetwayDataMode == JetwayDataMode.Auto &&
            ChooseJetwayTransport(request) !=
                JetwayDataTransport.None)
        {
            lock (_jetwayDataLock)
                _jetwayDataQueue.Enqueue(request);
            PumpJetwayDataQueue();
            return;
        }
        if (dwIndex == 99 && request.Indices == null)
        {
            QueueJetwayIndividualSweep(request);
            return;
        }
        if (dwIndex is 2 or 99 && request.Indices is { } indices)
        {
            if (indices.Length == 1)
            {
                lock (_jetwayDataLock)
                {
                    if (!_jetwayDataBlacklist.TryGetValue(
                            request.Icao, out var bad))
                        _jetwayDataBlacklist[request.Icao] =
                            bad = new HashSet<int>();
                    bad.Add(indices[0]);
                }
                _logger.LogWarning(
                    "🧰 JetwayData blacklist {Icao} " +
                    "parkingIndex={Index} (dwIndex={DwIndex})",
                    request.Icao, indices[0], dwIndex);
            }
            else
            {
                // Find the bad index by asking one by one.
                foreach (var index in indices)
                    RequestJetwayDataCore(request.Icao,
                        new[] { index },
                        request.Purpose + " split",
                        allowUnvalidatedIndices: true,
                        isDump: request.IsDump,
                        bypassBackoff: true,
                        bypassQueueCap: true);
            }
        }
        PumpJetwayDataQueue();
    }

    private void QueueJetwayIndividualSweep(
        JetwayDataRequest failedAll)
    {
        // Ghost-jetway fallback (GSX): ask one by one.
        // Candidates are Facility parkings with a JETWAY
        // record, addressed by ordinal (H1) or by the
        // learned map when there is one. Bounded and
        // costed: at 1 request/s, 82 candidates = ~82 s.
        List<int> candidates;
        lock (_jetwayDataLock)
        {
            if (!_jetwayDataFacilityIcao.Equals(
                    failedAll.Icao,
                    StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning(
                    "🧰 JetwayData barrido imposible en " +
                    "{Icao}: candidatos Facility son de " +
                    "{Loaded}", failedAll.Icao,
                    _jetwayDataFacilityIcao);
                candidates = new List<int>();
            }
            else
            {
            var report = _jetwayMappingReports.TryGetValue(
                failedAll.Icao, out var r) ? r : null;
            if (report is { LearnedMapComplete: true })
            {
                candidates = report
                    .LearnedParkingIndexToFacilityIndex.Keys
                    .OrderBy(i => i).ToList();
            }
            else
            {
                var spots = _jetwayDataFacilitySpots
                    .Select(s => (s.ParkingGate,
                        s.ParkingSuffix, s.ParkingSpot))
                    .ToHashSet();
                candidates = _jetwayDataParkingCandidates
                    .Where(p => spots.Contains(
                        (p.Name, p.Suffix, p.Number)))
                    .Select(p => p.Index)
                    .OrderBy(i => i).ToList();
            }
            if (_jetwayDataBlacklist.TryGetValue(
                    failedAll.Icao, out var bad))
                candidates = candidates
                    .Where(i => !bad.Contains(i)).ToList();
            }
        }
        if (candidates.Count == 0)
        {
            _logger.LogWarning(
                "🧰 JetwayData barrido individual imposible " +
                "en {Icao}: sin candidatos Facility con " +
                "jetway (¿layout sin cargar?)",
                failedAll.Icao);
            PumpJetwayDataQueue();
            return;
        }
        if (candidates.Count > 128)
        {
            _logger.LogWarning(
                "🧰 JetwayData barrido individual recortado: " +
                "{Count} candidatos > 128 en {Icao}; se " +
                "piden los 128 primeros",
                candidates.Count, failedAll.Icao);
            candidates = candidates.Take(128).ToList();
        }
        _logger.LogWarning(
            "🧰 JetwayData barrido individual {Icao}: " +
            "{Count} indices uno a uno (~{Seconds} s a 1/s)",
            failedAll.Icao, candidates.Count, candidates.Count);
        foreach (var index in candidates)
            RequestJetwayDataCore(failedAll.Icao,
                new[] { index },
                failedAll.Purpose + " sweep",
                allowUnvalidatedIndices: true,
                isDump: failedAll.IsDump, bypassBackoff: true,
                bypassQueueCap: true);
    }

    /// Explicit known-good array once a blacklist exists,
    /// so a ghost jetway cannot poison every "all" request.
    private int[]? EffectiveJetwayIndices(
        JetwayDataRequest request)
    {
        if (request.Indices != null) return request.Indices;
        lock (_jetwayDataLock)
        {
            if (!_jetwayDataBlacklist.TryGetValue(
                    request.Icao, out var bad) || bad.Count == 0)
                return null;
            var known = _jetwayDataSnapshot is { } snap &&
                        snap.Icao.Equals(request.Icao,
                            StringComparison.OrdinalIgnoreCase)
                ? snap.States.Select(s => s.ParkingIndex)
                    .Distinct().Where(i => !bad.Contains(i))
                    .OrderBy(i => i).ToArray()
                : Array.Empty<int>();
            return known.Length > 0 ? known : null;
        }
    }

    // ---- Managed transport (pump thread only) ----

    private JetwayDataRequest? _jetwayManagedInFlight;
    private readonly List<JetwayPhysicalState>
        _jetwayManagedPages = new();
    private DateTime _jetwayManagedDeadlineUtc;
    private uint? _jetwayManagedSendId;
    private Delegate? _jetwayManagedHandler;
    private EventInfo? _jetwayManagedEvent;
    private SimConnect? _jetwayManagedSubscribedOn;
    private DateTime _jetwayDataLastTimeoutCheckUtc =
        DateTime.MinValue;

    /// Called from OnRecvOpen (pump): probe + subscribe if
    /// the wrapper really exposes the API.
    private void OnJetwayDataConnected(SimConnect sc)
    {
        if (_jetwayDataMode == JetwayDataMode.Off) return;
        var surface = ProbeJetwayDataSurface();
        if (surface is not { CanInvoke: true }) return;
        if (_jetwayDataMode == JetwayDataMode.Native) return;
        try
        {
            // Handler taking (object, object): parameter
            // contravariance lets it bind to the wrapper's
            // (SimConnect, RECV_JETWAY_DATA) delegate without
            // naming either type at compile time.
            var handlerType = surface.JetwayEvent!
                .EventHandlerType!;
            var method = GetType().GetMethod(
                nameof(OnManagedJetwayData),
                BindingFlags.NonPublic | BindingFlags.Instance);
            _jetwayManagedHandler = Delegate.CreateDelegate(
                handlerType, this, method!);
            surface.JetwayEvent.AddEventHandler(
                sc, _jetwayManagedHandler);
            _jetwayManagedEvent = surface.JetwayEvent;
            _jetwayManagedSubscribedOn = sc;
            _logger.LogInformation(
                "🧰 JetwayData managed suscrito a {Event}",
                surface.JetwayEvent.Name);
        }
        catch (Exception ex)
        {
            MarkJetwayManagedBroken(
                "suscripcion evento: " + ex.Message);
            _logger.LogWarning(ex,
                "🧰 JetwayData managed no suscribible; " +
                "P/Invoke nativo");
        }
    }

    private void MarkJetwayManagedBroken(string reason)
    {
        lock (_jetwayDataLock)
        {
            _jetwayManagedBroken = true;
            _jetwayManagedBrokenReason = reason;
        }
    }

    private void OnManagedJetwayData(object sender, object data)
    {
        var request = _jetwayManagedInFlight;
        if (request == null)
        {
            _logger.LogWarning(
                "🧰 JetwayData managed: respuesta sin " +
                "peticion en vuelo; descartada");
            return;
        }
        if (!JetwayManagedReflection.TryParseResponse(
                data, DateTime.UtcNow, out var states,
                out var entry, out var outOf, out var error))
        {
            _jetwayManagedInFlight = null;
            MarkJetwayManagedBroken("parse respuesta: " + error);
            _logger.LogWarning(
                "🧰 JetwayData managed parse fallo: {Error}; " +
                "degrada a P/Invoke esta sesion", error);
            OnJetwayDataFailure(request,
                JetwayDataTransport.ManagedReflection, null,
                "parse managed: " + error);
            return;
        }
        _jetwayManagedPages.AddRange(states);
        _logger.LogInformation(
            "🧰 JetwayData managed pagina {Entry}/{OutOf}: " +
            "{Count} entradas", entry, outOf, states.Count);
        // dwEntryNumber is 0..dwOutOf-1 (official doc). A
        // wrapper that reports 1-based still completes when
        // entry >= outOf; the timeout closes any other case.
        if (entry + 1 < outOf) return;
        var all = _jetwayManagedPages.ToList();
        _jetwayManagedPages.Clear();
        _jetwayManagedInFlight = null;
        OnJetwayDataSnapshot(request, all,
            JetwayDataTransport.ManagedReflection);
    }

    private void SendJetwayDataManaged(JetwayDataRequest request)
    {
        var queued = Enqueue(sc =>
        {
            var surface = _jetwayManagedSurface;
            if (surface is not { CanInvoke: true } ||
                _jetwayManagedSubscribedOn != sc)
            {
                MarkJetwayManagedBroken(
                    "sin suscripcion managed en esta sesion");
                OnJetwayDataFailure(request,
                    JetwayDataTransport.ManagedReflection,
                    null, "managed sin suscripcion");
                return;
            }
            try
            {
                _jetwayManagedInFlight = request;
                _jetwayManagedPages.Clear();
                _jetwayManagedDeadlineUtc =
                    DateTime.UtcNow.AddSeconds(5);
                var indices = EffectiveJetwayIndices(request);
                surface.InvocableMethod!.Invoke(sc,
                    JetwayManagedReflection.BuildArguments(
                        surface.Shape, request.Icao, indices));
                _jetwayManagedSendId = LastSentPacketId(sc);
                _logger.LogInformation(
                    "🧰 JetwayData managed -> {Key} sendId=" +
                    "{SendId}", request.Key,
                    _jetwayManagedSendId?.ToString() ?? "?");
            }
            catch (Exception ex)
            {
                _jetwayManagedInFlight = null;
                var inner = ex is TargetInvocationException
                    { InnerException: { } e } ? e : ex;
                MarkJetwayManagedBroken(
                    "invocacion: " + inner.Message);
                _logger.LogWarning(inner,
                    "🧰 JetwayData managed invocacion fallo; " +
                    "degrada a P/Invoke esta sesion");
                OnJetwayDataFailure(request,
                    JetwayDataTransport.ManagedReflection,
                    null, "invocacion managed: " +
                          inner.Message);
            }
        }, onDropped: () => OnJetwayDataFailure(request,
            JetwayDataTransport.ManagedReflection, null,
            "comando descartado (cola/generacion)"));
        if (!queued)
            CompleteJetwayDataInFlight(request);
    }

    /// Pump-loop timeout sweep (1 Hz gate inside), next to
    /// CheckPendingCreateTimeouts. No new thread for this.
    private void CheckJetwayDataTimeouts()
    {
        var now = DateTime.UtcNow;
        if ((now - _jetwayDataLastTimeoutCheckUtc)
                .TotalSeconds < 1)
            return;
        _jetwayDataLastTimeoutCheckUtc = now;
        var request = _jetwayManagedInFlight;
        if (request == null || now < _jetwayManagedDeadlineUtc)
            return;
        _jetwayManagedInFlight = null;
        _jetwayManagedPages.Clear();
        MarkJetwayManagedBroken(
            "timeout 5 s sin respuesta managed");
        OnJetwayDataFailure(request,
            JetwayDataTransport.ManagedReflection, null,
            "timeout 5 s sin respuesta managed; managed " +
            "degradado esta sesion");
    }

    /// Top of OnRecvException (pump). Returns true when the
    /// exception was JETWAY_DATA (38) and has been named
    /// here, so the generic log never shows a bare "38".
    private bool TryHandleJetwayDataException(
        SIMCONNECT_RECV_EXCEPTION data)
    {
        if (data.dwException != JetwayDataWire.ExceptionJetwayData)
            return false;
        var request = _jetwayManagedInFlight;
        if (request != null &&
            (_jetwayManagedSendId == null ||
             data.dwSendID == 0 ||
             data.dwSendID == _jetwayManagedSendId.Value))
        {
            _jetwayManagedInFlight = null;
            _jetwayManagedPages.Clear();
            OnJetwayDataFailure(request,
                JetwayDataTransport.ManagedReflection,
                data.dwIndex,
                $"SIMCONNECT_EXCEPTION_JETWAY_DATA " +
                $"dwIndex={data.dwIndex} " +
                $"(1=ICAO/no spawneado, 2=indice malo, " +
                $"99=interno/jetway fantasma)");
            return true;
        }
        _logger.LogWarning(
            "🧰 JetwayData excepcion 38 sin correlacion " +
            "managed (SendID={SendID}, dwIndex={Index}); " +
            "la nativa se atribuye en su conexion",
            data.dwSendID, data.dwIndex);
        return true;
    }

    // ---- Facility context + session lifecycle ----

    /// Pump: main-channel layout requested for this ICAO;
    /// dumps for it may be crossed against its parkings.
    private void NoteJetwayDataFacilityRequest(string icao)
    {
        lock (_jetwayDataLock)
            _jetwayDataFacilityIcao =
                icao.Trim().ToUpperInvariant();
    }

    /// Pump: a new main-channel layout stream starts.
    private void NoteJetwayDataFacilityAirport(int jetwayCount)
    {
        lock (_jetwayDataLock)
        {
            _jetwayDataFacilitySpots.Clear();
            _jetwayDataFacilityJetwayCount = jetwayCount;
            _jetwayDataParkingCandidates = new();
        }
    }

    /// Pump: one Facility JETWAY record (main channel).
    private void NoteJetwayDataFacilitySpot(
        int gate, int suffix, int spot)
    {
        lock (_jetwayDataLock)
            _jetwayDataFacilitySpots.Add(
                new FacilityJetwaySpot(gate, suffix, spot));
    }

    /// Pump: layout complete; snapshot the parkings the
    /// mapping validator will cross dumps against.
    private void NoteJetwayDataLayoutComplete()
    {
        lock (_jetwayDataLock)
        {
            _jetwayDataParkingCandidates = _facilityParkings
                .Select(p => new JetwayParkingCandidate(
                    p.Index, p.Name, p.Suffix, p.Number,
                    p.Latitude, p.Longitude))
                .ToList();
        }
    }

    internal List<FacilityJetwaySpot> JetwayDataFacilitySpotsCopy()
    {
        lock (_jetwayDataLock)
            return _jetwayDataFacilitySpots.ToList();
    }

    internal int JetwayDataFacilityJetwayCount
    {
        get
        {
            lock (_jetwayDataLock)
                return _jetwayDataFacilityJetwayCount;
        }
    }

    /// Ronda 8: unico ack que promete cabecera con el
    /// purpose pedido. Coalescido/rechazado no encola nada
    /// nuevo: quien loguea el ack debe subirlo a warning y
    /// no prometer esa cabecera (P1-1/P1-2).
    private static bool JetwayDataAckQueued(string ack) =>
        ack.StartsWith("JetwayData: encolado ",
            StringComparison.Ordinal);

    /// Dump-once per airport per session, from
    /// PrepareJetwayPlaceholders (layout already loaded).
    /// Read-only; disable with
    /// TRAFFICBRAIN_JETWAY_DATA_AUTODUMP=0.
    private void MaybeAutoDumpJetwayData(string icao)
    {
        if (!_jetwayDataAutoDump ||
            _jetwayDataMode == JetwayDataMode.Off)
            return;
        lock (_jetwayDataLock)
        {
            if (!_jetwayDataDumpedIcaos.Add(icao)) return;
            _jetwayDataFacilityIcao = icao;
        }
        var ack = RequestJetwayDataDump(
            icao, "auto-dump layout");
        if (JetwayDataAckQueued(ack))
            _logger.LogInformation(
                "🧰 JetwayData auto-dump {Icao}: {Ack}",
                icao, ack);
        else
            _logger.LogWarning(
                "🧰 JetwayData auto-dump {Icao} NO encolado: " +
                "{Ack}", icao, ack);
    }

    /// CleanupConnection: a dead session takes the snapshot,
    /// mapping, blacklist and both transports with it.
    /// ObjectIds/AttachedObjectId from it must never verdict
    /// in the next session.
    private void ResetJetwayDataSession()
    {
        try
        {
            if (_jetwayManagedEvent != null &&
                _jetwayManagedHandler != null &&
                _jetwayManagedSubscribedOn != null)
                _jetwayManagedEvent.RemoveEventHandler(
                    _jetwayManagedSubscribedOn,
                    _jetwayManagedHandler);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex,
                "🧰 JetwayData managed desuscripcion fallo");
        }
        _jetwayManagedHandler = null;
        _jetwayManagedEvent = null;
        _jetwayManagedSubscribedOn = null;
        _jetwayManagedInFlight = null;
        _jetwayManagedPages.Clear();
        _jetwayNative?.Dispose();
        _jetwayNative = null;
        lock (_jetwayDataLock)
        {
            _jetwayDataSnapshot = null;
            _jetwayDataQueue.Clear();
            _jetwayDataInFlight = null;
            _jetwayDataDumpedIcaos.Clear();
            _jetwayDataBackoffUntil.Clear();
            _jetwayDataBlacklist.Clear();
            _jetwayMappingReports.Clear();
            _jetwayMappingStableCount.Clear();
            _jetwayDataFacilitySpots.Clear();
            _jetwayDataFacilityJetwayCount = -1;
            _jetwayDataFacilityIcao = "";
            _jetwayDataParkingCandidates = new();
            _jetwayManagedBroken = false;
            _jetwayManagedBrokenReason = "";
            // A missing DLL will not appear mid-process;
            // _jetwayNativeUnavailableReason survives.
            _jetwayDataAvailability =
                _jetwayDataMode == JetwayDataMode.Off
                    ? JetwayDataAvailability.Disabled
                    : JetwayDataAvailability.NotProbed;
            _jetwayDataDegradedReason = "";
            _jetwayDataLastTransport = JetwayDataTransport.None;
        }
    }

    private void DisposeJetwayData()
    {
        _jetwayNative?.Dispose();
        _jetwayNative = null;
    }

    private void SendJetwayDataNative(JetwayDataRequest request)
    {
        JetwayNativeClient native;
        lock (_jetwayDataLock)
        {
            _jetwayNative ??= new JetwayNativeClient(
                _logger, _jetwayDataConfigIndex,
                onSnapshot: (req, states) =>
                    OnJetwayDataSnapshot(req, states,
                        JetwayDataTransport.NativePInvoke),
                onFailure: (req, dwIndex, reason) =>
                    OnJetwayDataFailure(req,
                        JetwayDataTransport.NativePInvoke,
                        dwIndex, reason),
                onUnavailable: reason =>
                {
                    lock (_jetwayDataLock)
                    {
                        _jetwayNativeUnavailableReason = reason;
                        _jetwayDataAvailability =
                            JetwayDataAvailability.Unavailable;
                        _jetwayDataDegradedReason = reason;
                    }
                    _logger.LogWarning(
                        "🧰 JetwayData nativo NO disponible: " +
                        "{Reason}; veredicto posicional",
                        reason);
                });
            native = _jetwayNative;
        }
        native.Enqueue(request, EffectiveJetwayIndices(request));
    }

    /// Native second connection. Own thread, own handle:
    /// SimConnect is not thread-safe per handle, and this
    /// handle is only ever touched here. GetNextDispatch
    /// (no native callback), bytes copied before the next
    /// call because the buffer belongs to the client DLL.
    /// ConfigIndex is int so -1 (SIMCONNECT_OPEN_
    /// CONFIGINDEX_LOCAL) is passable (debugger D-07);
    /// default 0 mirrors the main connection.
    private sealed class JetwayNativeClient : IDisposable
    {
        private static class Native
        {
            [DllImport("SimConnect.dll",
                CallingConvention = CallingConvention.StdCall,
                CharSet = CharSet.Ansi)]
            public static extern int SimConnect_Open(
                out IntPtr phSimConnect, string szName,
                IntPtr hWnd, uint userEventWin32,
                IntPtr hEventHandle, int configIndex);

            [DllImport("SimConnect.dll",
                CallingConvention = CallingConvention.StdCall)]
            public static extern int SimConnect_Close(
                IntPtr hSimConnect);

            [DllImport("SimConnect.dll",
                CallingConvention = CallingConvention.StdCall,
                CharSet = CharSet.Ansi)]
            public static extern int SimConnect_RequestJetwayData(
                IntPtr hSimConnect, string szAirportIcao,
                uint dwArrayCount, int[]? pIndexes);

            [DllImport("SimConnect.dll",
                CallingConvention = CallingConvention.StdCall)]
            public static extern int SimConnect_GetNextDispatch(
                IntPtr hSimConnect, out IntPtr ppData,
                out uint pcbData);

            [DllImport("SimConnect.dll",
                CallingConvention = CallingConvention.StdCall)]
            public static extern int
                SimConnect_GetLastSentPacketID(
                    IntPtr hSimConnect, out uint dwID);
        }

        private readonly ILogger _logger;
        private readonly int _configIndex;
        private readonly Action<JetwayDataRequest,
            List<JetwayPhysicalState>> _onSnapshot;
        private readonly Action<JetwayDataRequest, uint?,
            string> _onFailure;
        private readonly Action<string> _onUnavailable;
        private readonly object _lock = new();
        private readonly Queue<(JetwayDataRequest Request,
            int[]? Indices)> _queue = new();
        private readonly AutoResetEvent _wake = new(false);
        private readonly AutoResetEvent _simEvent = new(false);
        private Thread? _thread;
        private volatile bool _running;
        private bool _unavailable;

        // Native-thread-only state.
        private IntPtr _handle;
        private bool _openConfirmed;
        private DateTime _openDeadlineUtc;
        private DateTime _nextConnectUtc = DateTime.MinValue;
        private (JetwayDataRequest Request, int[]? Indices)?
            _inFlight;
        private readonly List<JetwayPhysicalState> _pages =
            new();
        private DateTime _inFlightDeadlineUtc;
        private uint? _inFlightSendId;
        private DateTime _lastSentUtc = DateTime.MinValue;
        private bool _unknownMessageLogged;

        public JetwayNativeClient(
            ILogger logger, int configIndex,
            Action<JetwayDataRequest,
                List<JetwayPhysicalState>> onSnapshot,
            Action<JetwayDataRequest, uint?, string> onFailure,
            Action<string> onUnavailable)
        {
            _logger = logger;
            _configIndex = configIndex;
            _onSnapshot = onSnapshot;
            _onFailure = onFailure;
            _onUnavailable = onUnavailable;
        }

        public void Enqueue(
            JetwayDataRequest request, int[]? indices)
        {
            lock (_lock)
            {
                if (_unavailable)
                {
                    // Parent already marked Unavailable; fail
                    // fast instead of wedging its in-flight.
                    ThreadPool.QueueUserWorkItem(_ =>
                        _onFailure(request, null,
                            "nativo no disponible"));
                    return;
                }
                _queue.Enqueue((request, indices));
                if (_thread == null)
                {
                    _running = true;
                    _thread = new Thread(ThreadProc)
                    {
                        Name = "JetwayDataNative",
                        IsBackground = true
                    };
                    _thread.Start();
                }
            }
            _wake.Set();
        }

        public void Dispose()
        {
            _running = false;
            _wake.Set();
            _simEvent.Set();
            var joined = _thread?.Join(
                TimeSpan.FromSeconds(2)) ?? true;
            _thread = null;
            if (joined)
            {
                _wake.Dispose();
                _simEvent.Dispose();
            }
        }

        private void ThreadProc()
        {
            try
            {
                while (_running)
                {
                    try
                    {
                        Step();
                    }
                    catch (Exception ex) when (
                        ex is DllNotFoundException or
                              EntryPointNotFoundException or
                              BadImageFormatException)
                    {
                        MarkUnavailable(
                            ex.GetType().Name + ": " +
                            ex.Message);
                        return;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex,
                            "🧰 JetwayData nativo: error en " +
                            "su hilo; reconecta con backoff");
                        CloseHandle("error");
                        _nextConnectUtc =
                            DateTime.UtcNow.AddSeconds(2);
                    }
                    WaitHandle.WaitAny(
                        new WaitHandle[] { _wake, _simEvent },
                        250);
                }
            }
            finally
            {
                CloseHandle("dispose");
            }
        }

        private void Step()
        {
            if (_handle == IntPtr.Zero)
            {
                bool hasWork;
                lock (_lock) hasWork = _queue.Count > 0 ||
                                       _inFlight != null;
                if (!hasWork ||
                    DateTime.UtcNow < _nextConnectUtc)
                    return;
                Open();
                if (_handle == IntPtr.Zero) return;
            }
            DrainDispatch();
            if (_handle == IntPtr.Zero) return;
            if (!_openConfirmed &&
                DateTime.UtcNow > _openDeadlineUtc)
            {
                CloseHandle("sin OPEN en 10 s");
                _nextConnectUtc =
                    DateTime.UtcNow.AddSeconds(2);
                FailInFlight(null,
                    "segunda conexion sin OPEN en 10 s");
                return;
            }
            if (_inFlight != null &&
                DateTime.UtcNow > _inFlightDeadlineUtc)
            {
                _pages.Clear();
                FailInFlight(null,
                    "timeout 5 s sin respuesta nativa");
            }
            MaybeSend();
        }

        private void Open()
        {
            var hr = Native.SimConnect_Open(
                out _handle, "TrafficBrain JetwayData",
                IntPtr.Zero, 0,
                _simEvent.SafeWaitHandle
                    .DangerousGetHandle(),
                _configIndex);
            if (hr != 0 || _handle == IntPtr.Zero)
            {
                _handle = IntPtr.Zero;
                _nextConnectUtc =
                    DateTime.UtcNow.AddSeconds(2);
                _logger.LogInformation(
                    "🧰 JetwayData nativo: Open hr=0x{Hr:X8}; " +
                    "reintenta en 2 s (¿MSFS en menu?)", hr);
                return;
            }
            _openConfirmed = false;
            _openDeadlineUtc = DateTime.UtcNow.AddSeconds(10);
            _logger.LogInformation(
                "🧰 JetwayData nativo: segunda conexion " +
                "abierta (configIndex={Config}), esperando OPEN",
                _configIndex);
        }

        private void CloseHandle(string why)
        {
            if (_handle == IntPtr.Zero) return;
            try
            {
                Native.SimConnect_Close(_handle);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex,
                    "🧰 JetwayData nativo Close fallo");
            }
            _handle = IntPtr.Zero;
            _openConfirmed = false;
            _logger.LogInformation(
                "🧰 JetwayData nativo: conexion cerrada ({Why})",
                why);
        }

        private void MaybeSend()
        {
            if (!_openConfirmed || _inFlight != null) return;
            if ((DateTime.UtcNow - _lastSentUtc)
                    .TotalSeconds < 1)
                return; // max 1 request/second sustained
            (JetwayDataRequest Request, int[]? Indices) next;
            lock (_lock)
            {
                if (_queue.Count == 0) return;
                next = _queue.Dequeue();
            }
            _inFlight = next;
            _pages.Clear();
            _inFlightDeadlineUtc =
                DateTime.UtcNow.AddSeconds(5);
            _lastSentUtc = DateTime.UtcNow;
            var hr = Native.SimConnect_RequestJetwayData(
                _handle, next.Request.Icao,
                (uint)(next.Indices?.Length ?? 0),
                next.Indices);
            if (hr != 0)
            {
                FailInFlight(null,
                    $"RequestJetwayData hr=0x{hr:X8}");
                return;
            }
            _inFlightSendId =
                Native.SimConnect_GetLastSentPacketID(
                    _handle, out var sendId) == 0 && sendId != 0
                    ? sendId
                    : null;
            _logger.LogInformation(
                "🧰 JetwayData nativo -> {Key} sendId={SendId}",
                next.Request.Key,
                _inFlightSendId?.ToString() ?? "?");
        }

        private void DrainDispatch()
        {
            while (_running && _handle != IntPtr.Zero)
            {
                var hr = Native.SimConnect_GetNextDispatch(
                    _handle, out var pData, out var cbData);
                if (hr != 0 || pData == IntPtr.Zero ||
                    cbData == 0)
                    return;
                if (cbData > 1024 * 1024)
                {
                    _logger.LogWarning(
                        "🧰 JetwayData nativo: mensaje de " +
                        "{Bytes} bytes descartado", cbData);
                    return;
                }
                var bytes = new byte[cbData];
                Marshal.Copy(pData, bytes, 0, (int)cbData);
                if (!HandleMessage(bytes)) return;
            }
        }

        /// False = stop draining (connection closed).
        private bool HandleMessage(byte[] bytes)
        {
            if (!JetwayDataWire.TryPeekRecv(
                    bytes, out var dwSize, out var dwId))
            {
                _logger.LogWarning(
                    "🧰 JetwayData nativo: mensaje corto " +
                    "{Bytes} bytes hex={Hex}",
                    bytes.Length, JetwayDataWire.HexDump(bytes));
                return true;
            }
            switch (dwId)
            {
                case JetwayDataWire.RecvIdNull:
                    return false;
                case JetwayDataWire.RecvIdOpen:
                    _openConfirmed = true;
                    _logger.LogInformation(
                        "🧰 JetwayData nativo: OPEN confirmado");
                    return true;
                case JetwayDataWire.RecvIdQuit:
                    CloseHandle("QUIT del sim");
                    _nextConnectUtc =
                        DateTime.UtcNow.AddSeconds(2);
                    FailInFlight(null, "QUIT del sim");
                    return false;
                case JetwayDataWire.RecvIdException:
                    HandleException(bytes);
                    return true;
                case JetwayDataWire.RecvIdJetwayData:
                    HandleJetwayPage(bytes);
                    return true;
                default:
                    if (!_unknownMessageLogged)
                    {
                        _unknownMessageLogged = true;
                        _logger.LogInformation(
                            "🧰 JetwayData nativo: dwID=" +
                            "{DwId} dwSize={DwSize} no " +
                            "esperado en esta conexion; " +
                            "hex={Hex}",
                            dwId, dwSize,
                            JetwayDataWire.HexDump(bytes));
                    }
                    return true;
            }
        }

        private void HandleException(byte[] bytes)
        {
            if (!JetwayDataWire.TryParseException(
                    bytes, out var exception, out var sendId,
                    out var index, out var error))
            {
                _logger.LogWarning(
                    "🧰 JetwayData nativo excepcion " +
                    "ilegible: {Error} hex={Hex}",
                    error, JetwayDataWire.HexDump(bytes));
                return;
            }
            if (exception != JetwayDataWire.ExceptionJetwayData)
            {
                _logger.LogWarning(
                    "🧰 JetwayData nativo excepcion {Exception} " +
                    "sendId={SendId} index={Index}",
                    exception, sendId, index);
                return;
            }
            if (_inFlight == null)
            {
                _logger.LogWarning(
                    "🧰 JetwayData nativo excepcion 38 sin " +
                    "peticion en vuelo dwIndex={Index}", index);
                return;
            }
            if (_inFlightSendId != null && sendId != 0 &&
                sendId != _inFlightSendId.Value)
            {
                // Only we send on this connection; a mismatch
                // means sendId reading is unreliable. Do not
                // misattribute: the 5 s timeout will close
                // the request with that fact in the log.
                _logger.LogWarning(
                    "🧰 JetwayData nativo excepcion 38 con " +
                    "sendId={SendId} != esperado {Expected} " +
                    "dwIndex={Index}; no atribuida",
                    sendId, _inFlightSendId.Value, index);
                return;
            }
            _pages.Clear();
            FailInFlight(index,
                $"SIMCONNECT_EXCEPTION_JETWAY_DATA " +
                $"dwIndex={index} (1=ICAO/no spawneado, " +
                $"2=indice malo, 99=interno/fantasma)");
        }

        private void HandleJetwayPage(byte[] bytes)
        {
            if (_inFlight == null)
            {
                _logger.LogWarning(
                    "🧰 JetwayData nativo: pagina sin " +
                    "peticion en vuelo; descartada");
                return;
            }
            if (!JetwayDataWire.TryParsePage(
                    bytes, DateTime.UtcNow, out var header,
                    out var states, out var error))
            {
                _logger.LogWarning(
                    "🧰 JetwayData nativo pagina rechazada: " +
                    "{Error}; hex={Hex}",
                    error, JetwayDataWire.HexDump(bytes));
                _pages.Clear();
                FailInFlight(null, "pagina invalida: " + error);
                return;
            }
            _pages.AddRange(states);
            _logger.LogInformation(
                "🧰 JetwayData nativo pagina {Entry}/{OutOf} " +
                "reqId={ReqId}: {Count} entradas",
                header!.DwEntryNumber, header.DwOutOf,
                header.DwRequestId, states.Count);
            if (header.DwEntryNumber + 1 < header.DwOutOf)
                return;
            var request = _inFlight.Value.Request;
            var all = _pages.ToList();
            _pages.Clear();
            _inFlight = null;
            _inFlightSendId = null;
            _onSnapshot(request, all);
        }

        private void FailInFlight(uint? dwIndex, string reason)
        {
            if (_inFlight == null) return;
            var request = _inFlight.Value.Request;
            _inFlight = null;
            _inFlightSendId = null;
            _onFailure(request, dwIndex, reason);
        }

        private void MarkUnavailable(string reason)
        {
            List<JetwayDataRequest> pending = new();
            lock (_lock)
            {
                _unavailable = true;
                while (_queue.Count > 0)
                    pending.Add(_queue.Dequeue().Request);
            }
            if (_inFlight != null)
            {
                pending.Insert(0, _inFlight.Value.Request);
                _inFlight = null;
            }
            _onUnavailable(reason);
            foreach (var request in pending)
                _onFailure(request, null,
                    "nativo no disponible: " + reason);
        }
    }
}
