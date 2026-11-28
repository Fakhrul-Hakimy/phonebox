using System.Diagnostics;
using System.Globalization;
#if WINDOWS
using NAudio.CoreAudioApi;
using NAudio.Wave;
#endif

namespace PhoneBox.Agent;

/// <summary>
/// Plays the full prayer sound (custom audio file or built-in offline synthesized Hijaz-inspired prayer call)
/// and awaits full completion before returning so the PC lock activates only after the full sound finishes.
/// </summary>
public sealed class PrayerAudio(string dataDir, ILogger? log = null)
{
    private const int SampleRate = 44100;
    private readonly Lock _gate = new();
    private CancellationTokenSource? _activeTestCts;

    /// <summary>Test hook: replaces actual audio playback during automated tests.</summary>
    internal Func<string?, int, CancellationToken, Task>? TestPlayAsync { get; set; }

    /// <summary>
    /// Ensures the built-in offline WAV prayer call exists on disk and returns its path.
    /// </summary>
    public string EnsureBuiltInWav()
    {
        var path = Path.Combine(dataDir, "prayer-call-builtin.wav");
        if (File.Exists(path) && new FileInfo(path).Length > 1000) return path;
        Directory.CreateDirectory(dataDir);
        var bytes = SynthesizeBuiltInWav();
        File.WriteAllBytes(path, bytes);
        return path;
    }

    /// <summary>
    /// Generates a warm, solemn, Hijaz-maqam inspired melodic call (~16 seconds) as a valid 16-bit PCM WAV file.
    /// </summary>
    internal static byte[] SynthesizeBuiltInWav()
    {
        // Hijaz scale rooted around D4 (293.66 Hz): D4, Eb4, F#4, G4, A4, Bb4, C5, D5
        // Three meditative phrases with gentle pauses between them.
        (double Freq, double DurationSec, double PauseSec)[] notes =
        [
            // Phrase 1
            (293.66, 0.90, 0.08), // D4
            (369.99, 0.85, 0.08), // F#4
            (392.00, 1.05, 0.10), // G4
            (440.00, 1.45, 0.25), // A4 (sustained)
            (392.00, 0.70, 0.06), // G4
            (369.99, 0.95, 0.12), // F#4
            (311.13, 0.75, 0.08), // Eb4
            (293.66, 1.40, 0.55), // D4 (resolve)

            // Phrase 2 (ascending)
            (440.00, 0.85, 0.08), // A4
            (466.16, 0.85, 0.08), // Bb4
            (587.33, 1.50, 0.22), // D5 (peak)
            (466.16, 0.75, 0.08), // Bb4
            (440.00, 1.15, 0.15), // A4
            (392.00, 0.80, 0.08), // G4
            (369.99, 1.05, 0.12), // F#4
            (293.66, 1.75, 0.35), // D4 (final resolve)
        ];

        var totalSamples = 0;
        foreach (var n in notes)
            totalSamples += (int)((n.DurationSec + n.PauseSec) * SampleRate);

        var pcm = new short[totalSamples];
        var cursor = 0;

        foreach (var (freq, durSec, pauseSec) in notes)
        {
            var noteSamples = (int)(durSec * SampleRate);
            var pauseSamples = (int)(pauseSec * SampleRate);
            var attack = Math.Max(1, (int)(0.07 * SampleRate));
            var release = Math.Max(1, (int)(0.28 * SampleRate));

            for (var i = 0; i < noteSamples && cursor + i < pcm.Length; i++)
            {
                var t = (double)i / SampleRate;
                var env = 1.0;
                if (i < attack) env = (double)i / attack;
                else if (i > noteSamples - release) env = Math.Max(0.0, (double)(noteSamples - i) / release);

                // Subtle vibrato after attack for warm vocal/bell-like timbre
                var vib = 1.0 + 0.0035 * Math.Sin(2.0 * Math.PI * 5.2 * t) * Math.Min(1.0, t * 2.5);
                var f = freq * vib;

                var s =
                    0.56 * Math.Sin(2.0 * Math.PI * f * t) +
                    0.24 * Math.Sin(2.0 * Math.PI * f * 2.0 * t) * Math.Exp(-t * 1.1) +
                    0.12 * Math.Sin(2.0 * Math.PI * f * 3.0 * t) * Math.Exp(-t * 2.2) +
                    0.06 * Math.Sin(2.0 * Math.PI * f * 0.5 * t);

                // Soft decay tail
                var decay = 0.65 + 0.35 * Math.Exp(-t * 0.9);
                var sample = Math.Clamp(s * env * decay * 0.72, -0.98, 0.98);
                pcm[cursor + i] = (short)(sample * short.MaxValue);
            }

            cursor += noteSamples + pauseSamples;
        }

        // Write standard 44-byte WAV header + PCM payload
        var dataBytes = pcm.Length * 2;
        using var ms = new MemoryStream(44 + dataBytes);
        using var bw = new BinaryWriter(ms);
        bw.Write("RIFF"u8);
        bw.Write(36 + dataBytes);
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16);              // PCM chunk size
        bw.Write((short)1);        // AudioFormat = PCM
        bw.Write((short)1);        // Mono
        bw.Write(SampleRate);      // SampleRate
        bw.Write(SampleRate * 2);  // ByteRate
        bw.Write((short)2);        // BlockAlign
        bw.Write((short)16);       // BitsPerSample
        bw.Write("data"u8);
        bw.Write(dataBytes);
        foreach (var v in pcm) bw.Write(v);
        return ms.ToArray();
    }

    /// <summary>Resolves the custom audio file if it exists, otherwise falls back to the built-in prayer call WAV.</summary>
    public string ResolveAudioPath(string? customFile)
    {
        if (!string.IsNullOrWhiteSpace(customFile))
        {
            var trimmed = customFile.Trim().Trim('"');
            try
            {
                if (File.Exists(trimmed)) return Path.GetFullPath(trimmed);
                log?.LogWarning("Custom prayer sound file not found ({Path}); falling back to built-in sound", trimmed);
            }
            catch (Exception ex)
            {
                log?.LogWarning(ex, "Invalid custom prayer sound path ({Path}); falling back to built-in sound", trimmed);
            }
        }
        return EnsureBuiltInWav();
    }

    /// <summary>
    /// Plays the full prayer sound (custom file or built-in fallback) and completes only after the entire sound finishes.
    /// </summary>
    public async Task PlayFullAsync(string? customFile, int volume, CancellationToken ct)
    {
        var clampedVolume = Math.Clamp(volume, 10, 100);
        if (TestPlayAsync is { } hook)
        {
            await hook(customFile, clampedVolume, ct);
            return;
        }

        var path = ResolveAudioPath(customFile);
        try
        {
            await PlayFileToCompletionAsync(path, clampedVolume, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var fallback = EnsureBuiltInWav();
            if (!string.Equals(path, fallback, StringComparison.OrdinalIgnoreCase))
            {
                log?.LogWarning(ex, "Custom prayer sound failed to play ({Path}); falling back to built-in sound", path);
                await PlayFileToCompletionAsync(fallback, clampedVolume, ct);
            }
            else
            {
                log?.LogWarning(ex, "Prayer sound playback failed");
            }
        }
    }

    /// <summary>Starts a cancellable preview playback for the Settings page (does NOT trigger PC lock).</summary>
    public Task PlayTestAsync(string? customFile, int volume, CancellationToken ct)
    {
        StopTest();
        var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (_gate) _activeTestCts = linked;
        return PlayTestCoreAsync(customFile, volume, linked);
    }

    private async Task PlayTestCoreAsync(string? customFile, int volume, CancellationTokenSource cts)
    {
        try
        {
            await PlayFullAsync(customFile, volume, cts.Token);
        }
        catch (OperationCanceledException) { }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_activeTestCts, cts)) _activeTestCts = null;
            }
            cts.Dispose();
        }
    }

    public void StopTest()
    {
        CancellationTokenSource? prev;
        lock (_gate)
        {
            prev = _activeTestCts;
            _activeTestCts = null;
        }
        try { prev?.Cancel(); } catch { }
    }

    private static async Task PlayFileToCompletionAsync(string path, int volume, CancellationToken ct)
    {
#if WINDOWS
        using var en = new MMDeviceEnumerator();
        using var output = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        using var reader = new AudioFileReader(path) { Volume = volume / 100f };
        using var player = new WasapiPlayerBuilder().WithDevice(output).WithSharedMode().WithLatency(100).Build();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        player.PlaybackStopped += (_, args) =>
        {
            if (args.Exception is not null) done.TrySetException(args.Exception);
            else done.TrySetResult();
        };
        player.Init(reader);
        using var reg = ct.Register(() =>
        {
            try { player.Stop(); } catch { }
            done.TrySetCanceled(ct);
        });
        player.Play();
        await done.Task;
#else
        var player = FindUnixPlayer() ?? throw new NotSupportedException("Install ffplay, mpv, vlc, afplay, or aplay for prayer audio playback");
        var normalizedVolume = (volume / 100.0).ToString("0.##", CultureInfo.InvariantCulture);
        var start = new ProcessStartInfo(player.Path)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = AppPaths.NeutralCwd,
        };
        string[] args = player.Kind switch
        {
            "ffplay" => ["-nodisp", "-autoexit", "-vn", "-sn", "-loglevel", "error", "-volume", volume.ToString(CultureInfo.InvariantCulture), "-i", path],
            "mpv" => ["--no-config", "--no-terminal", "--no-video", "--really-quiet", $"--volume={volume.ToString(CultureInfo.InvariantCulture)}", "--", path],
            "afplay" => ["-v", normalizedVolume, path],
            "aplay" => ["-q", path],
            "paplay" => [path],
            _ => ["--intf", "dummy", "--no-one-instance", "--play-and-exit", "--no-video", "--quiet", $"--gain={normalizedVolume}", "--", path],
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);

        using var proc = new Process { StartInfo = start };
        if (!proc.Start()) throw new IOException("Could not start audio player");
        using var reg = ct.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        });
        await proc.WaitForExitAsync(ct);
#endif
    }

#if !WINDOWS
    private static (string Kind, string Path)? FindUnixPlayer()
    {
        foreach (var tool in new[] { "ffplay", "mpv", "cvlc", "vlc" })
            if (ToolProcess.Find(tool) is { } found) return (tool, found);
        if (OperatingSystem.IsMacOS() && ToolProcess.Find("afplay") is { } afplay)
            return ("afplay", afplay);
        foreach (var tool in new[] { "paplay", "aplay" })
            if (ToolProcess.Find(tool) is { } found) return (tool, found);
        return null;
    }
#endif
}
