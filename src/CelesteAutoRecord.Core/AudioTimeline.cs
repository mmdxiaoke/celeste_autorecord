namespace CelesteAutoRecord.Core;

// Map a shifted audio interval back to its file(s) within one OBS recording.
// A cue belongs only to the run and track that actually captured it.
internal sealed class AudioTimeline
{
    private sealed record Part(string Path, double Offset, MediaInfo Info);
    private sealed record Recording(double?[] Lags, List<Part> Parts);
    internal record Slice(string Path, double Start, double End);
    private readonly Dictionary<string, (Recording Run, Part File)> files = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    public void Add(RunManifest run, IEnumerable<(string Path, MediaInfo Info)> inputs)
    {
        if (run.PictureCalibration is not { State: "applied", AudioTrackLags.Count: > 0 } calibration) return;
        var recording = new Recording(calibration.AudioTrackLags.ToArray(), []);
        double cursor = 0;
        foreach (var (path, info) in inputs) {
            var part = new Part(path, cursor, info);
            recording.Parts.Add(part);
            files[Path.GetFullPath(path)] = (recording, part);
            cursor += info.VideoDuration;
        }
    }

    public object? Identity(string path, double start, double end, int tracks) =>
        files.Count == 0 ? null : Enumerable.Range(0, tracks).Select(track =>
            Resolve(path, start, end, track).Select(s => new { s.Start, s.End,
                Adjacent = ExportCoverage.Same(s.Path, path) ? null : ExportCheckpoints.Source(s.Path) }));

    public Slice[] Resolve(string path, double start, double end, int track)
    {
        if (files.Count == 0 || !files.TryGetValue(Path.GetFullPath(path), out var source) ||
            source.Run.Lags.ElementAtOrDefault(track) is not double lag ||
            lag == 0 || !AudioSyncCalibration.Supported(lag)) return [new(path, start, end)];
        var file = source.File;
        start += lag;
        end += lag;
        if (source.Run.Parts.Count == 1 || start >= file.Info.FirstPts && end <= file.Info.FirstPts + file.Info.VideoDuration)
            return [new(path, start, end)];

        // Only split at internal boundaries. At the outer edges, preserve any
        // leading/trailing OBS audio that falls outside the video timestamps.
        double from = start - file.Info.FirstPts + file.Offset;
        double to = end - file.Info.FirstPts + file.Offset;
        var slices = new List<Slice>();
        foreach (var part in source.Run.Parts) {
            double left = part == source.Run.Parts[0] ? from : Math.Max(from, part.Offset);
            double right = part == source.Run.Parts[^1] ? to : Math.Min(to, part.Offset + part.Info.VideoDuration);
            if (right - left <= .00001) continue;
            double origin = part.Info.FirstPts - part.Offset;
            slices.Add(new(part.Path, origin + left, origin + right));
        }
        return slices.ToArray();
    }
}
