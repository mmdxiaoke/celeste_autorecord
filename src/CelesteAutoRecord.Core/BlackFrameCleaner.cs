using System.Globalization;
using System.Text.RegularExpressions;

namespace CelesteAutoRecord.Core;

public sealed record VideoRange(double Start, double End);
public sealed record BlackCleanupResult(double OriginalSeconds, double FinalSeconds, double RemovedSeconds, int RemovedIntervals);

public sealed class BlackFrameCleaner(RecorderConfig config, bool encodingSafety = false)
{
    public async Task<List<VideoRange>> DetectAsync(string input, CancellationToken token, ProgressScope? progress = null)
    {
        var info = await new MediaExporter(config).ProbeAsync(input, token);
        return await DetectRangeAsync(input, info, new(info.FirstPts, info.FirstPts + info.VideoDuration), token, progress);
    }
    internal static string Filter(RecorderConfig config, bool encodingSafety = false)
    {
        // Lossy encoding can push a marginally visible transition across the
        // final threshold. Reserve one limited-range luma code and 0.1% area
        // during source analysis; verification uses the user's exact settings.
        var guard = encodingSafety && config.Crf > 0;
        var pixel = guard ? Math.Min(0.2, config.BlackPixelThreshold + 1.0 / 219) : config.BlackPixelThreshold;
        var picture = guard ? Math.Max(0.9, config.BlackPictureThreshold - 0.001) : config.BlackPictureThreshold;
        return FormattableString.Invariant($"settb=expr=1/1000000,blackdetect=d=0:pix_th={pixel}:pic_th={picture},metadata=mode=print:file=-:direct=1");
    }
    public async Task<List<VideoRange>> DetectRangeAsync(string input, MediaInfo info, VideoRange range, CancellationToken token, ProgressScope? progress = null)
    {
        if (range.Start < info.FirstPts - 0.001 || range.End > info.FirstPts + info.VideoDuration + 0.001 || range.End <= range.Start)
            throw new InvalidDataException("Invalid black-detection interval.");
        static string N(double value) => value.ToString("0.000000", CultureInfo.InvariantCulture);
        var metadata = await MediaExporter.FfmpegAsync(config.FfmpegPath,
            ["-hide_banner", "-loglevel", "error", "-xerror", "-nostdin", "-copyts", "-seek_timestamp", "1", "-ss", N(Math.Max(0, range.Start - 1)), "-t", N(range.End - Math.Max(0, range.Start - 1) + info.FrameDuration), "-threads:v", MediaExporter.VideoDecoderThreads(), "-threads:a", "1", "-i", input,
             "-map", "0:v:0", "-an", "-vf", $"trim=start={N(range.Start)}:end={N(range.End)}," + Filter(config, encodingSafety),
             "-fps_mode", "passthrough", "-enc_time_base:v", "1:1000000", "-f", "null", "-"], token, range.End - range.Start, progress, "scanning_black", range.Start);
        return Parse(metadata, range.End);
    }
    internal static List<VideoRange> Parse(string metadata, double end)
    {
        var black = new List<VideoRange>();
        double? start = null;
        double? frameTime = null;
        // Printed seconds depend on the FFmpeg version and time base. Prefer
        // the exact integer frame PTS in our explicit microsecond time base,
        // including when a tool prints coarsely rounded black_start/end values.
        foreach (Match match in Regex.Matches(metadata, @"frame:\d+\s+pts:\s*(-?\d+)\s+pts_time:[^\r\n]+|lavfi\.black_(start|end)=([-+0-9.eE]+)")) {
            if (match.Groups[1].Success) { frameTime = long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) / 1_000_000.0; continue; }
            var time = frameTime ?? double.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture);
            if (!double.IsFinite(time)) throw new InvalidDataException("Invalid black-frame timestamp.");
            if (match.Groups[2].Value == "start") start = time;
            else if (start is { } from) { black.Add(new(from, time)); start = null; }
        }
        // blackdetect has no following frame on which to attach black_end at EOF.
        if (start is { } trailing) black.Add(new(trailing, end));
        return black;
    }
    public static List<VideoRange> Union(IEnumerable<VideoRange> ranges)
    {
        var result = new List<VideoRange>();
        foreach (var range in ranges.OrderBy(r => r.Start)) {
            if (result.Count > 0 && range.Start <= result[^1].End + 0.000001)
                result[^1] = new(result[^1].Start, Math.Max(result[^1].End, range.End));
            else result.Add(range);
        }
        return result;
    }
    public static List<VideoRange> Subtract(VideoRange range, IEnumerable<VideoRange> black)
    {
        var result = new List<VideoRange>();
        var cursor = range.Start;
        foreach (var cut in Union(black)) {
            if (cut.End <= cursor || cut.Start >= range.End) continue;
            var from = Math.Max(cursor, cut.Start);
            if (from > cursor + 0.001) result.Add(new(cursor, from));
            cursor = Math.Min(range.End, cut.End);
        }
        if (range.End > cursor + 0.001) result.Add(new(cursor, range.End));
        return result;
    }
    public async Task<BlackCleanupResult> CleanAsync(string input, string output, string scratch, CancellationToken token, ProgressScope? progress = null)
    {
        if (Path.GetFullPath(input).Equals(Path.GetFullPath(output), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new ArgumentException("Black cleanup needs a separate output file.");
        var media = new MediaExporter(config);
        var info = await media.ProbeAsync(input, token);
        var black = await new BlackFrameCleaner(config, true).DetectRangeAsync(input, info, new(info.FirstPts, info.FirstPts + info.VideoDuration), token, progress?.Slice(0, 0.2));
        var ranges = Subtract(new(info.FirstPts, info.FirstPts + info.VideoDuration), black);
        if (ranges.Count == 0) throw new InvalidDataException("All frames were black. Original videos retained; check the OBS capture source.");
        var expected = ranges.Sum(r => r.End - r.Start);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        if (black.Count == 0) {
            if (!File.Exists(output)) File.Copy(input, output);
            await media.ValidateAsync(output, info.VideoDuration, token, progress: progress?.Slice(0.2, 0.8), rejectBlackFrames: true);
        } else {
            await media.RenderRangesAsync(input, ranges, output, scratch, token, progress?.Slice(0.2, 0.8), rejectBlackFrames: true);
        }
        var final = await media.ProbeAsync(output, token);
        if (Math.Abs(final.VideoDuration - expected) > 0.05 + ranges.Count / 60.0) throw new InvalidDataException("Black cleanup duration mismatch.");
        return new(info.VideoDuration, final.VideoDuration, Math.Max(0, info.VideoDuration - final.VideoDuration), black.Count);
    }
}
