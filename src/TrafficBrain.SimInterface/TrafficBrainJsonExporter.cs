using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace TrafficBrain.SimInterface;

/// <summary>
/// One aircraft snapshot in the JSON bridge format consumed by the
/// LiveTraffic fork (LiveTraffic-MSFS-Fork/src/sources/trafficbrain.js).
/// Field names are camelCase on the wire via JsonPropertyName so the
/// Node side needs no mapping layer.
///
/// Altitude semantics: altFt is geometric altitude of the aircraft,
/// i.e. airport elevation while on the ground. AircraftManager's
/// internal altitude is the SimConnect reference point (gear height
/// above the pavement), so the manager subtracts GearHeightFt before
/// building a snapshot. LiveTraffic does its own ground snapping;
/// feeding it reference-point altitude would float every parked
/// aircraft by the gear height.
/// </summary>
public sealed record TrafficBrainAircraftSnapshot(
    [property: JsonPropertyName("hex")] string Hex,
    [property: JsonPropertyName("callsign")] string Callsign,
    [property: JsonPropertyName("registration")] string Registration,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("lat")] double Lat,
    [property: JsonPropertyName("lon")] double Lon,
    [property: JsonPropertyName("altFt")] double AltFt,
    [property: JsonPropertyName("speedKts")] double SpeedKts,
    [property: JsonPropertyName("heading")] double Heading,
    [property: JsonPropertyName("verticalSpeedFpm")] double VerticalSpeedFpm,
    [property: JsonPropertyName("onGround")] bool OnGround,
    [property: JsonPropertyName("phase")] string Phase,
    // Unix epoch milliseconds when the snapshot was taken. The Node
    // source uses it to drop stale data instead of extrapolating a
    // dead TrafficBrain.Core forever.
    [property: JsonPropertyName("t")] long TimestampMs);

/// <summary>
/// Writes aircraft snapshots to trafficbrain-output.json for the
/// LiveTraffic fork to read once per second.
///
/// Design choices:
///  - System.Text.Json: in-framework, no extra package, and the
///    payload is tiny (~250 bytes per aircraft).
///  - Atomic publish: serialize to a temp file in the same folder,
///    then File.Move(overwrite). The reader therefore only ever sees
///    a complete old file or a complete new file, never a torn write,
///    so the Node side needs no retry/parse-error recovery path.
///  - Throttled to 10 Hz by default. UpdateKinematics runs per visual
///    frame; writing at frame rate would be pure disk churn for a
///    reader polling at 1 Hz. 100 ms keeps the file fresh enough that
///    the reader's 1 s poll never sees data older than ~1.1 s.
///  - Failures are non-fatal: a locked/full disk logs once per
///    backoff window and the next tick retries. TrafficBrain must
///    never crash because its output file could not be written.
///  - Thread-safe: all state is under one lock; Export may be called
///    from the SimConnect pump thread while Despawn clears from UI.
/// </summary>
public sealed class TrafficBrainJsonExporter
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
    };

    private readonly ILogger _logger;
    private readonly string _outputPath;
    private readonly string _tempPath;
    private readonly TimeSpan _minInterval;
    private readonly object _sync = new();

    private DateTime _lastWriteUtc = DateTime.MinValue;
    private DateTime _nextErrorLogUtc = DateTime.MinValue;
    private int _consecutiveFailures;

    public TrafficBrainJsonExporter(
        ILogger logger,
        string outputPath,
        int minIntervalMs = 100)
    {
        _logger = logger;
        _outputPath = outputPath;
        _tempPath = outputPath + ".tmp";
        _minInterval = TimeSpan.FromMilliseconds(Math.Max(10, minIntervalMs));
    }

    public string OutputPath => _outputPath;

    /// <summary>
    /// Publish a snapshot list if the throttle interval has elapsed.
    /// Pass force: true for spawn/despawn so LiveTraffic sees the
    /// change immediately instead of up to 100 ms later.
    /// Returns true when the file was written.
    /// </summary>
    public bool Export(IReadOnlyList<TrafficBrainAircraftSnapshot> aircraft, bool force = false)
    {
        lock (_sync)
        {
            var now = DateTime.UtcNow;
            if (!force && now - _lastWriteUtc < _minInterval)
                return false;

            try
            {
                var json = JsonSerializer.Serialize(aircraft, JsonOptions);
                var directory = Path.GetDirectoryName(_outputPath);
                if (!string.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);

                File.WriteAllText(_tempPath, json);
                File.Move(_tempPath, _outputPath, overwrite: true);

                _lastWriteUtc = now;
                if (_consecutiveFailures > 0)
                {
                    _logger.LogInformation(
                        "TrafficBrain JSON bridge recovered after {Failures} failed writes",
                        _consecutiveFailures);
                    _consecutiveFailures = 0;
                }
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _consecutiveFailures++;
                if (now >= _nextErrorLogUtc)
                {
                    _logger.LogWarning(
                        "TrafficBrain JSON bridge write failed ({Failures} in a row): {Message}",
                        _consecutiveFailures, ex.Message);
                    // Log at most once per 10 s; retry every tick.
                    _nextErrorLogUtc = now.AddSeconds(10);
                }
                return false;
            }
        }
    }

    /// <summary>Publish an empty list so LiveTraffic despawns everything.</summary>
    public void Clear() => Export(Array.Empty<TrafficBrainAircraftSnapshot>(), force: true);
}
