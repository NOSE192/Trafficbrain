using System.IO;
using System.Diagnostics;
using System.Globalization;
using System.Media;
using TrafficBrain.SimInterface;

namespace TrafficBrain.Core;

/// <summary>
/// Test 185 local ATC voice. No APIs and no mandatory dependency:
/// 1) optional Piper sidecar + voice model beside the app, with our
///    own VHF band-pass/compression/noise/squelch DSP;
/// 2) otherwise Windows SAPI voices already installed, selected by
///    accent/language when available;
/// 3) otherwise transmissions remain visible as strips/text.
/// One half-duplex queue per frequency prevents controllers and
/// pilots speaking over each other on the same channel.
/// </summary>
internal sealed class AtcVoice : IDisposable
{
    private readonly object _sync = new();
    private readonly Dictionary<double, Queue<AtcTransmission>>
        _queues = new();
    private readonly HashSet<double> _busy = new();
    private readonly Random _random = new();
    private bool _disposed;

    private bool _enabled = true;
    public bool Enabled
    {
        get => _enabled;
        set
        {
            _enabled = value;
            if (!value) lock (_sync) _queues.Clear();
        }
    }
    public string LastStatus { get; private set; } =
        "voz ATC: texto (Piper/SAPI se detecta al hablar)";

    public void Enqueue(IEnumerable<AtcTransmission> transmissions)
    {
        if (!Enabled || _disposed) return;
        foreach (var t in transmissions
                     .OrderByDescending(x => x.Priority)
                     .ThenBy(x => x.AtUtc))
        {
            lock (_sync)
            {
                if (!_queues.TryGetValue(t.FrequencyMhz, out var q))
                    _queues[t.FrequencyMhz] = q = new();
                if (q.Count < 24) q.Enqueue(t);
            }
            Pump(t.FrequencyMhz);
        }
    }

    private void Pump(double frequency)
    {
        AtcTransmission? next;
        lock (_sync)
        {
            if (_busy.Contains(frequency) ||
                !_queues.TryGetValue(frequency, out var q) ||
                q.Count == 0) return;
            next = q.Dequeue();
            _busy.Add(frequency);
        }
        _ = Task.Run(async () =>
        {
            try { await SpeakAsync(next); }
            catch (Exception ex)
            {
                LastStatus = "voz ATC no disponible: " + ex.Message;
            }
            finally
            {
                lock (_sync) _busy.Remove(frequency);
                Pump(frequency);
            }
        });
    }

    private async Task SpeakAsync(AtcTransmission t)
    {
        var piper = FindPiper();
        var model = piper == null ? null : FindPiperModel(t.Voice);
        if (piper != null && model != null)
        {
            var wav = await SynthesizePiperAsync(piper, model, t);
            if (wav != null)
            {
                try
                {
                    ApplyVhfDsp(wav);
                    await PlayWavAsync(wav);
                    LastStatus =
                        $"voz ATC Piper {t.Voice.Accent} + VHF " +
                        $"{t.FrequencyMhz:F3}";
                }
                finally
                {
                    try { File.Delete(wav); } catch { }
                }
                return;
            }
        }
        if (SpeakWithSapi(t))
        {
            LastStatus =
                $"voz ATC SAPI local {t.Voice.Accent} " +
                $"{t.FrequencyMhz:F3}";
            return;
        }
        LastStatus =
            "voz ATC: sin Piper ni SAPI; transmisión en texto";
        await Task.Delay(Math.Clamp(t.Text.Length * 45, 700, 4500));
    }

    private static string? FindPiper()
    {
        var roots = new[]
        {
            AppContext.BaseDirectory,
            Path.Combine(AppContext.BaseDirectory, "piper"),
            Path.Combine(Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData),
                "TrafficBrain", "piper")
        };
        foreach (var root in roots)
        {
            var exe = Path.Combine(root, "piper.exe");
            if (File.Exists(exe)) return exe;
            exe = Path.Combine(root, "piper");
            if (File.Exists(exe)) return exe;
        }
        return null;
    }

    private static string? FindPiperModel(AtcVoiceProfile voice)
    {
        var roots = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "piper-voices"),
            Path.Combine(AppContext.BaseDirectory, "piper", "voices"),
            Path.Combine(Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData),
                "TrafficBrain", "piper-voices")
        };
        foreach (var root in roots.Where(Directory.Exists))
        {
            var models = Directory.EnumerateFiles(root, "*.onnx",
                    SearchOption.AllDirectories).ToList();
            var match = models.FirstOrDefault(m =>
                Path.GetFileName(m).Contains(voice.PiperModelHint,
                    StringComparison.OrdinalIgnoreCase));
            if (match != null) return match;
            if (models.Count > 0) return models[0];
        }
        return null;
    }

    private async Task<string?> SynthesizePiperAsync(string piper,
        string model, AtcTransmission t)
    {
        var wav = Path.Combine(Path.GetTempPath(),
            $"trafficbrain-atc-{Guid.NewGuid():N}.wav");
        var psi = new ProcessStartInfo
        {
            FileName = piper,
            // Cultura invariante: en es-ES F2 da "1,00" y
            // Piper lo rechaza.
            Arguments =
                $"--model \"{model}\" --output_file \"{wav}\" " +
                "--length_scale " +
                (1.0 / Math.Max(0.7, t.Voice.Rate)).ToString(
                    "F2", CultureInfo.InvariantCulture),
            RedirectStandardInput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var process = Process.Start(psi);
        if (process == null) return null;
        // Drenar stderr: sin leerlo, Piper se bloquea en el
        // pipe y la frecuencia queda muda para siempre.
        var drain = process.StandardError.ReadToEndAsync();
        await process.StandardInput.WriteLineAsync(t.Text);
        process.StandardInput.Close();
        using var timeout = new CancellationTokenSource(
            TimeSpan.FromSeconds(15));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); }
            catch { }
            return null;
        }
        _ = drain;
        return process.ExitCode == 0 && File.Exists(wav) ? wav : null;
    }

    private bool SpeakWithSapi(AtcTransmission t)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            var type = Type.GetTypeFromProgID("SAPI.SpVoice");
            if (type == null) return false;
            dynamic voice = Activator.CreateInstance(type)!;
            try
            {
                var voices = voice.GetVoices();
                for (var i = 0; i < voices.Count; i++)
                {
                    var candidate = voices.Item(i);
                    var desc = (string)candidate.GetDescription();
                    if (desc.Contains(t.Voice.Accent,
                            StringComparison.OrdinalIgnoreCase) ||
                        desc.Contains(t.Voice.Language,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        voice.Voice = candidate;
                        break;
                    }
                }
            }
            catch { /* default installed voice */ }
            voice.Rate = (int)Math.Round((t.Voice.Rate - 1) * 8);
            voice.Volume = 92;
            // SVSFlagsAsync = 1; SAPI owns playback, queue above
            // still serializes our transmissions per frequency.
            voice.Speak(t.Text, 1);
            Thread.Sleep(Math.Clamp(t.Text.Length * 52, 800, 6000));
            return true;
        }
        catch { return false; }
    }

    private async Task PlayWavAsync(string wav)
    {
        // Player local: frecuencias en paralelo no se disponen
        // el reproductor unas a otras.
        using var stream = new FileStream(wav, FileMode.Open,
            FileAccess.Read, FileShare.Read);
        using var player = new SoundPlayer(stream);
        player.Load();
        var ms = WavDurationMs(wav);
        player.Play();
        await Task.Delay(Math.Clamp(ms, 500, 20000));
        player.Stop();
    }

    private static int WavDurationMs(string path)
    {
        try
        {
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length < 44) return 1500;
            var byteRate = BitConverter.ToInt32(bytes, 28);
            return byteRate <= 0 ? 1500
                : (int)((bytes.Length - 44) * 1000L / byteRate);
        }
        catch { return 1500; }
    }

    /// <summary>
    /// Small VHF chain for 16-bit PCM WAV: 300 Hz high-pass,
    /// 3.4 kHz low-pass, soft compression, low noise floor and
    /// squelch clicks. It intentionally sounds like radio, not
    /// like a studio TTS voice.
    /// </summary>
    private void ApplyVhfDsp(string wavPath)
    {
        try
        {
            var bytes = File.ReadAllBytes(wavPath);
            if (bytes.Length < 44 ||
                BitConverter.ToInt16(bytes, 34) != 16) return;
            var sampleRate = BitConverter.ToInt32(bytes, 24);
            var channels = Math.Max(1, (int)BitConverter.ToInt16(bytes, 22));
            var hpAlpha = Math.Exp(-2 * Math.PI * 300 / sampleRate);
            var lpAlpha = 1 - Math.Exp(-2 * Math.PI * 3400 / sampleRate);
            var hp = new double[channels];
            var lp = new double[channels];
            for (var i = 44; i + 1 < bytes.Length; i += 2)
            {
                var frame = (i - 44) / 2;
                var ch = frame % channels;
                var sample = BitConverter.ToInt16(bytes, i) / 32768.0;
                hp[ch] = hpAlpha * (hp[ch] + sample -
                    (frame >= channels
                        ? BitConverter.ToInt16(bytes,
                            i - channels * 2) / 32768.0
                        : 0));
                lp[ch] += lpAlpha * (hp[ch] - lp[ch]);
                var compressed = Math.Tanh(lp[ch] * 2.4) * 0.82;
                var noise = (_random.NextDouble() - 0.5) * 0.012;
                var click = frame < sampleRate / 80 ||
                            frame > (bytes.Length - 44) / 2 -
                            sampleRate / 80 ? 0.05 : 0;
                var value = (short)Math.Clamp(
                    (compressed + noise + click) * 32767,
                    short.MinValue, short.MaxValue);
                bytes[i] = (byte)(value & 0xff);
                bytes[i + 1] = (byte)((value >> 8) & 0xff);
            }
            File.WriteAllBytes(wavPath, bytes);
        }
        catch { /* voice still plays without DSP */ }
    }

    public void Dispose()
    {
        _disposed = true;
        lock (_sync) _queues.Clear();
    }
}
