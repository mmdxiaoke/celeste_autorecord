using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace CelesteAutoRecord.Core;

public sealed record MarkerObservation(int Id, double GameTime, double? RenderTime = null);
public sealed record MarkerMatch(int Id, double VideoTime);
public sealed class PictureCalibration
{
    public string State { get; set; } = "pending";
    public double RecordingOffset { get; set; }
    public double? MeasuredOffset { get; set; }
    public double? CorrectionSeconds { get; set; }
    public double? UncertaintySeconds { get; set; }
    public int MatchedFrames { get; set; }
    public double HeaderEnd { get; set; }
    public List<MarkerObservation> Observations { get; set; } = [];
    public double? AudioCueStart { get; set; }
    public List<double?> AudioTrackLags { get; set; } = [];
    public string AudioSyncError { get; set; } = "";
    public string Error { get; set; } = "";
}

// Rendering and freezing belong to the game thread. The worker only requests
// a calibration and reads timestamps taken when a marker is actually drawn.
public interface ICaptureCalibrationDisplay
{
    void Begin();
    void RequestAudioCue() { }
    double? AudioCueStart => null;
    IReadOnlyList<MarkerObservation> Snapshot();
    void HideMarker();
    double? CleanFrameTime { get; }
    void End();
}

public static class CalibrationMarker
{
    public const int Columns = 36, Rows = 6;
    public static uint Code(int id)
    {
        if (id is < 1 or > 4095) throw new ArgumentOutOfRangeException(nameof(id));
        uint crc = 0xA5B;
        for (int i = 11; i >= 0; i--) {
            var bit = ((crc >> 11) ^ ((uint)id >> i)) & 1;
            crc = ((crc << 1) ^ (bit == 1 ? 0x80Fu : 0)) & 0xFFF;
        }
        return 0xAC000000u | ((uint)id << 12) | crc;
    }
    public static bool White(int id, int x, int y) => y is 0 or 5 || x is 0 or 35 ||
        y is 2 or 3 && x is >= 2 and <= 33 && ((((Code(id) >> (33 - x)) & 1) != 0) == (y == 2));

    // A bordered, checksummed code is located in the actual OBS picture, so
    // uniform scaling, letterboxing and moving a game source are supported.
    public static int? Decode(ReadOnlySpan<byte> gray, int width, int height)
    {
        if (gray.Length != width * height) throw new ArgumentException("Invalid grayscale image.");
        for (int y = 0; y < height - 24; y++) {
            for (int x = 0; x < width;) {
                if (gray[y * width + x] < 200) { x++; continue; }
                var left = x;
                while (x < width && gray[y * width + x] >= 200) x++;
                var size = x - left;
                if (size < Columns * 4) continue;
                double cell = size / (double)Columns;
                if (y + Rows * cell > height) continue;
                uint code = 0;
                bool valid = true;
                for (int row = 0; row < Rows && valid; row++) {
                    for (int col = 0; col < Columns; col++) {
                        int at = (int)(y + (row + .5) * cell) * width + (int)(left + (col + .5) * cell);
                        byte pixel = gray[at];
                        if (pixel is > 55 and < 200) { valid = false; break; }
                        bool white = pixel >= 200;
                        if (row is 2 or 3 && col is >= 2 and <= 33) {
                            if (row == 2) code = (code << 1) | (white ? 1u : 0u);
                            else if (white == (((code >> (33 - col)) & 1) != 0)) { valid = false; break; }
                        } else if (white != (row is 0 or 5 || col is 0 or 35)) { valid = false; break; }
                    }
                }
                int id = (int)((code >> 12) & 0xFFF);
                if (valid && id > 0 && code == Code(id)) return id;
            }
        }
        return null;
    }
}

public static class PictureClockCalibration
{
    public static void Apply(RunManifest run, IEnumerable<MarkerMatch> frames, double frameDuration)
    {
        var calibration = run.PictureCalibration ?? throw new InvalidDataException("Missing picture calibration.");
        if (calibration.State == "applied") return;
        if (!double.IsFinite(calibration.RecordingOffset) || !double.IsFinite(calibration.HeaderEnd) ||
            calibration.Observations.Any(o => o.Id is < 1 or > 4095 || !double.IsFinite(o.GameTime)))
            throw new InvalidDataException("Invalid calibration clock observations.");
        var decoded = frames.ToArray();
        if (decoded.Any(f => !double.IsFinite(f.VideoTime))) throw new InvalidDataException("Invalid calibration video timestamps.");
        var observations = calibration.Observations.ToDictionary(o => o.Id, o => o.GameTime);
        var matches = decoded.Where(f => observations.ContainsKey(f.Id)).GroupBy(f => f.Id).Select(g => g.OrderBy(f => f.VideoTime).First()).OrderBy(f => f.VideoTime).ToArray();
        if (matches.Length < 12 || matches[^1].VideoTime - matches[0].VideoTime < .8)
            throw new InvalidDataException("Calibration marker missing or too few frames. Check that OBS captures the entire Celeste window, including its HUD.");
        var offsets = matches.Select(f => f.VideoTime - observations[f.Id]).Order().ToArray();
        double measured = offsets[offsets.Length / 2];
        var errors = offsets.Select(o => Math.Abs(o - measured)).Order().ToArray();
        double uncertainty = errors[(int)((errors.Length - 1) * .95)];
        // Reject variable capture latency instead of hiding it in an average.
        if (!double.IsFinite(measured) || !double.IsFinite(frameDuration) || frameDuration <= 0 || frameDuration > .1 ||
            uncertainty > Math.Max(.012, frameDuration * 1.5) ||
            Math.Abs(offsets.Take(offsets.Length / 2).Average() - offsets.Skip(offsets.Length / 2).Average()) > Math.Max(.018, frameDuration * 2))
            throw new InvalidDataException("Calibration timing is unstable. Check OBS rendering/encoding overload, capture filters and frame rate.");
        var shift = measured - calibration.RecordingOffset;
        if (!double.IsFinite(shift) || Math.Abs(shift) > 2)
            throw new InvalidDataException("Calibration exceeds the supported 2 second timing range.");
        ClockTailCalibration.Rebase(run, shift);
        calibration.HeaderEnd = Math.Max(calibration.HeaderEnd + shift, decoded.Max(f => f.VideoTime) + frameDuration);
        run.ExcludedIntervals.Add(new(0, calibration.HeaderEnd, "calibration"));
        calibration.MeasuredOffset = measured;
        calibration.CorrectionSeconds = shift;
        calibration.UncertaintySeconds = Math.Max(frameDuration, uncertainty);
        calibration.MatchedFrames = matches.Length;
        calibration.State = "applied";
        run.ClockTailStatus = "picture_calibrated";
    }

    public static async Task ApplyAsync(RunManifest run, RecorderConfig config, CancellationToken token)
    {
        if (run.PictureCalibration is not { } calibration || calibration.State == "applied") return;
        try {
            var source = IntervalSources.RawPaths(run).FirstOrDefault() ?? throw new InvalidDataException("Missing calibration recording.");
            var info = await new MediaExporter(config).ProbeClosedAsync(run, source, token);
            var frames = await ReadAsync(source, info, config, token);
            Apply(run, frames, info.FrameDuration);
            await AudioSyncCalibration.MeasureAsync(calibration, source, info, config, token);
        } catch (Exception ex) when (ex is not OperationCanceledException) {
            calibration.State = "failed"; calibration.Error = ex.Message;
            throw new InvalidDataException("Automatic picture calibration failed; raw footage retained. " + ex.Message, ex);
        } finally { JsonFiles.Save(Path.Combine(run.Directory, "session.json"), run); }
    }

    public static async Task<List<MarkerMatch>> ReadAsync(string path, MediaInfo info, RecorderConfig config, CancellationToken token)
    {
        var text = await MediaExporter.ProcessAsync(config.FfprobePath,
            ["-v", "error", "-read_intervals", "%+8", "-select_streams", "v:0", "-show_frames", "-show_entries", "frame=best_effort_timestamp_time", "-of", "json", path], token);
        using var json = JsonDocument.Parse(text);
        var pts = json.RootElement.GetProperty("frames").EnumerateArray().Select(f =>
            double.Parse(f.GetProperty("best_effort_timestamp_time").GetString()!, CultureInfo.InvariantCulture) - info.FirstPts).Where(t => t < 8 - .00001).ToArray();
        const int width = 640;
        int height = (int)Math.Round(info.Height * width / (double)info.Width / 2) * 2;
        if (height is < 24 or > 2160) throw new InvalidDataException("Unsupported calibration image dimensions.");
        var start = new ProcessStartInfo(config.FfmpegPath) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
        // Limit by the probed frame count, not container start time: OBS audio
        // can start before the first video PTS, including in ordinary MKV files.
        foreach (var argument in new[] { "-v", "error", "-i", path, "-frames:v", pts.Length.ToString(CultureInfo.InvariantCulture), "-an", "-sn", "-vf", $"scale={width}:{height},format=gray", "-fps_mode", "passthrough", "-f", "rawvideo", "pipe:1" }) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException("Cannot start calibration decoder.");
        using var registration = token.Register(() => { try { process.Kill(true); } catch (InvalidOperationException) { } });
        var errorTask = process.StandardError.ReadToEndAsync(token);
        var buffer = new byte[width * height];
        var result = new List<MarkerMatch>();
        int count = 0;
        try {
            while (true) {
                int read = 0;
                while (read < buffer.Length) {
                    int got = await process.StandardOutput.BaseStream.ReadAsync(buffer.AsMemory(read), token);
                    if (got == 0) break;
                    read += got;
                }
                if (read == 0) break;
                if (read != buffer.Length || count >= pts.Length) throw new InvalidDataException("Calibration frame timestamps do not match the decoded frames.");
                if (CalibrationMarker.Decode(buffer, width, height) is { } id) result.Add(new(id, pts[count]));
                count++;
            }
            await process.WaitForExitAsync(token);
            var error = await errorTask;
            if (process.ExitCode != 0 || count != pts.Length) throw new InvalidDataException("Calibration decode failed. " + error);
            return result;
        } finally { if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(CancellationToken.None); } }
    }
}
