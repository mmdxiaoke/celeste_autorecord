using System.Globalization;

namespace CelesteAutoRecord.Core;

public sealed record SourceContribution(string RunId, double InputSeconds, double ExcludedSeconds,
    double BlackSeconds, double KeptSeconds, long KeptFrames);

public sealed record SourceAudit(string Intervals, MediaFileStamp File, List<SourceContribution> Visits)
{
    public static string Signature(MapRecording map) => ExportCheckpoints.Key(map.SuccessfulClips.Select(c =>
        new { c.Id, c.SourceRunId, c.MapSessionId, c.Start, c.RequestedEnd, c.IncludeEndFrame, c.Revision, c.Sources }).ToArray());
    public bool Covers(RunManifest run, MapRecording map, MediaFileStamp file) =>
        File == file && Intervals == Signature(map) && map.HasLocalFootage(run.Id) &&
        map.PendingContinuationEntry == null && !map.IncompleteEnding && !map.SeparateRecording &&
        Visits is { Count: > 0 } && Visits.All(v => v.KeptFrames > 0 && v.KeptSeconds > 0) &&
        map.SuccessfulClips.All(c => Visits.Any(v => v.RunId == (c.SourceRunId ?? c.Id)));
}

internal sealed class SourcePlan
{
    private readonly Dictionary<string, double> seconds = [];
    private readonly Dictionary<string, string> owners = new(StringComparer.OrdinalIgnoreCase);
    public void Expect(string id) => seconds.TryAdd(id, 0);
    public void Add(string id, string path, double duration)
    {
        owners[path] = id;
        seconds[id] += duration;
    }
    public Dictionary<string, double> Durations(IEnumerable<(string Path, MediaInfo Info, double Start, double End)> pieces) =>
        pieces.GroupBy(p => owners[p.Path]).ToDictionary(g => g.Key, g => g.Sum(p => p.End - p.Start));

    public async Task<List<SourceContribution>> MeasureAsync(List<(string Path, MediaInfo Info, double Start, double End)> pieces,
        Dictionary<string, double> beforeBlack, string probe, CancellationToken token)
    {
        var kept = Durations(pieces);
        var frames = new Dictionary<string, long>();
        // Multi-visit exports must preserve every source. Match FFmpeg trim's rounding to the stream time base.
        if (seconds.Count > 1) foreach (var group in pieces.GroupBy(p => p.Path)) {
            var data = await MediaExporter.ProcessAsync(probe, ["-v", "error", "-select_streams", "v:0",
                "-show_entries", "packet=pts:stream=time_base", "-of", "default=nw=1", group.Key], token);
            var pts = new List<long>();
            double scale = 0;
            using var lines = new StringReader(data);
            while (lines.ReadLine() is { } line) {
                if (line.StartsWith("pts=") && long.TryParse(line.AsSpan(4), NumberStyles.Integer, CultureInfo.InvariantCulture, out var timestamp))
                    pts.Add(timestamp);
                if (line.StartsWith("time_base=")) {
                    var parts = line[10..].Split('/');
                    scale = double.Parse(parts[1], CultureInfo.InvariantCulture) / double.Parse(parts[0], CultureInfo.InvariantCulture);
                }
            }
            if (!double.IsFinite(scale) || scale <= 0 || pts.Count == 0) throw new InvalidDataException("Missing source frame timestamps.");
            pts.Sort();
            int Index(double time) {
                var tick = (long)Math.Round(Math.Round(time, 6) * scale, MidpointRounding.AwayFromZero);
                int lo = 0, hi = pts.Count;
                while (lo < hi) {
                    int mid = lo + (hi - lo) / 2;
                    if (pts[mid] < tick) lo = mid + 1; else hi = mid;
                }
                return lo;
            }
            var id = owners[group.Key];
            frames[id] = frames.GetValueOrDefault(id) + group.Sum(p => (long)Index(p.End) - Index(p.Start));
        }
        return seconds.Select(s => new SourceContribution(s.Key, s.Value, Math.Max(0, s.Value - beforeBlack.GetValueOrDefault(s.Key)),
            Math.Max(0, beforeBlack.GetValueOrDefault(s.Key) - kept.GetValueOrDefault(s.Key)), kept.GetValueOrDefault(s.Key),
            frames.GetValueOrDefault(s.Key))).ToList();
    }
}
