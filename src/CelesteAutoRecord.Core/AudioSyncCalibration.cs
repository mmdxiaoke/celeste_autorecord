using System.Diagnostics;
using System.Globalization;

namespace CelesteAutoRecord.Core;

internal static class AudioSyncCalibration
{
    internal const int Rate = 16000;
    private const int Frequency = 2400, ToneMs = 70;
    private static readonly int[] StartsMs = [200, 430, 740, 1100];
    private const int MinLagMs = -250, MaxLagMs = 600;
    internal static bool Supported(double lag) => lag * 1000 is >= MinLagMs and <= MaxLagMs;

    // One sample with uneven spacing avoids thread scheduling jitter and
    // prevents a missing pulse from matching the next one a period later.
    internal static byte[] CuePcm()
    {
        var pcm = new short[(StartsMs[^1] + ToneMs) * Rate / 1000];
        const int length = ToneMs * Rate / 1000, fade = 5 * Rate / 1000;
        foreach (int start in StartsMs) {
            for (int n = 0; n < length; n++) {
                var gain = Math.Min(1, Math.Min(n, length - 1 - n) / (double)fade);
                pcm[start * Rate / 1000 + n] = (short)(4000 * gain * Math.Sin(2 * Math.PI * Frequency * n / Rate));
            }
        }
        return System.Runtime.InteropServices.MemoryMarshal.AsBytes(pcm.AsSpan()).ToArray();
    }

    internal static async Task MeasureAsync(PictureCalibration calibration, string source, MediaInfo info, RecorderConfig config, CancellationToken token)
    {
        if (calibration.AudioCueStart is not { } start || calibration.MeasuredOffset is not { } offset) return;
        calibration.AudioTrackLags.Clear();
        var errors = new List<string>();
        if (info.AudioTracks == 0) errors.Add("No recorded audio.");
        for (int track = 0; track < info.AudioTracks; track++) {
            double? lag = null;
            try {
                var data = await DecodeAsync(config.FfmpegPath, source, track, info.FirstPts, token);
                lag = Detect(data, start + offset);
                if (!lag.HasValue) errors.Add($"Track {track}: missing or ambiguous audio cue.");
            } catch (Exception e) when (e is IOException or InvalidDataException or System.ComponentModel.Win32Exception or InvalidOperationException) {
                errors.Add($"Track {track}: {e.Message}");
            }
            calibration.AudioTrackLags.Add(lag);
        }
        calibration.AudioSyncError = string.Join(" ", errors);
    }

    private static async Task<byte[]> DecodeAsync(string ffmpeg, string path, int track, double firstPts, CancellationToken token)
    {
        // Match ReadAsync's video-relative clock even when OBS audio starts
        // before or after the first picture. Raw PCM alone loses that offset.
        var origin = firstPts.ToString("F6", CultureInfo.InvariantCulture);
        var filter = $"asetpts=PTS-({origin})/TB,aresample={Rate}:async=1:first_pts=0";
        var start = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[] { "-v", "error", "-nostdin", "-copyts", "-i", path, "-map", $"0:a:{track}",
            "-af", filter, "-t", "8", "-ac", "1", "-f", "s16le", "pipe:1" }) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("Cannot start audio calibration decoder.");
        using var registration = token.Register(() => { try { process.Kill(true); } catch (InvalidOperationException) { } });
        using var output = new MemoryStream();
        var error = process.StandardError.ReadToEndAsync(token);
        try {
            await process.StandardOutput.BaseStream.CopyToAsync(output, token);
            await process.WaitForExitAsync(token);
        } finally {
            if (!process.HasExited) process.Kill(true);
        }
        var detail = await error;
        token.ThrowIfCancellationRequested();
        if (process.ExitCode != 0) throw new InvalidDataException("Audio calibration decode failed. " + detail);
        return output.ToArray();
    }

    internal static double? Detect(byte[] pcm, double expectedStart)
    {
        if (!double.IsFinite(expectedStart) || expectedStart is < -1 or > 8) return null;
        var samples = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(pcm);
        const int hopMs = 5, hop = Rate * hopMs / 1000, window = 2 * hop;
        if (samples.Length < window) return null;
        var levels = new double[1 + (samples.Length - window) / hop];
        // Goertzel magnitude at the cue frequency in 10 ms windows.
        double coefficient = 2 * Math.Cos(2 * Math.PI * Frequency / Rate);
        for (int i = 0; i < levels.Length; i++) {
            double s1 = 0, s2 = 0;
            foreach (short sample in samples.Slice(i * hop, window)) {
                var s = sample + coefficient * s1 - s2;
                s2 = s1;
                s1 = s;
            }
            levels[i] = Math.Sqrt(Math.Max(0, s1 * s1 + s2 * s2 - coefficient * s1 * s2)) * 2 / window;
        }

        // Require all four bursts, with a quiet flank on each side. Reject
        // sustained tones, weak matches and competing copies (echo/monitoring).
        var matches = new List<(int Lag, double Score)>();
        for (int lag = MinLagMs; lag <= MaxLagMs; lag += hopMs) {
            double score = 0, weakest = double.PositiveInfinity, strongest = 0;
            foreach (int cue in StartsMs) {
                int at = (int)Math.Round((expectedStart * 1000 + lag + cue) / hopMs);
                int end = at + ToneMs / hopMs;
                if (at < 7 || end + 5 >= levels.Length) { score = 0; break; }
                double inside = 0, outside = 0;
                for (int j = 0; j < 6; j++) {
                    inside += levels[at + 2 * j];
                    outside += levels[at - 7 + j] + levels[end + j];
                }
                if (inside < 6 * 80 || inside < outside * 2) { score = 0; break; }
                weakest = Math.Min(weakest, inside);
                strongest = Math.Max(strongest, inside);
                score += inside - outside;
            }
            if (score > 0 && weakest >= strongest * .35) matches.Add((lag, score));
        }
        if (matches.Count == 0) return null;
        var best = matches.MaxBy(m => m.Score);
        if (matches.Any(m => Math.Abs(m.Lag - best.Lag) > 25 && m.Score >= best.Score * .65)) return null;
        return best.Lag / 1000d;
    }
}
