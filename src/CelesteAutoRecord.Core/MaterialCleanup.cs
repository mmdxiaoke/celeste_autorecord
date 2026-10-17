using System.Text.Json;

namespace CelesteAutoRecord.Core;

public sealed class CleanupBlockedException(string reason) : Exception(reason)
{
    public string Reason { get; } = reason;
}
public sealed record CleanupResult(int Files, long Bytes);

public static class MaterialCleanup
{
    public static async Task<CleanupResult> ClearAsync(RecorderConfig config)
    {
        var root = Path.Combine(Path.GetFullPath(config.OutputDirectory), ".autorecord");
        if (!Directory.Exists(root)) return new(0, 0);
        var locks = new List<FileStream>();
        FileStream Hold(string path)
        {
            MediaExporter.EnsureOwned(root, path);
            try {
                var held = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                locks.Add(held); return held;
            } catch (IOException) { throw new CleanupBlockedException("busy"); }
        }
        try {
            Hold(Path.Combine(root, "processing.lock"));
            var jobs = BackgroundProcessing.FindJobs(config.OutputDirectory).ToArray();
            var receipts = new Dictionary<(string, string), ProcessingStatus>();
            foreach (var path in jobs) {
                Hold(Path.Combine(Path.GetDirectoryName(path)!, "worker.lock"));
                var job = JsonSerializer.Deserialize<ProcessingJob>(File.ReadAllText(path), JsonFiles.Options)!;
                var expected = Path.Combine(IntervalSources.RunDirectory(config.OutputDirectory, job.RunId), "jobs", job.MapId, "job.json");
                if (job.Schema != 1 || !Guid.TryParseExact(job.MapId, "N", out _) || !Same(path, expected) || !Same(job.OutputDirectory, config.OutputDirectory))
                    throw new CleanupBlockedException("unsafe");
                var status = BackgroundProcessing.ReadStatus(path);
                if (status?.State == "failed") throw new CleanupBlockedException("failed");
                if (status?.State != "completed") throw new CleanupBlockedException("unfinished");
                receipts[(job.RunId, job.MapId)] = status;
            }
            var runs = new List<RunManifest>();
            foreach (var directory in Directory.EnumerateDirectories(root)) {
                var id = Path.GetFileName(directory);
                if (!Guid.TryParseExact(id, "N", out _)) continue;
                MediaExporter.EnsureOwned(root, Path.Combine(directory, "session.json"));
                if (!File.Exists(Path.Combine(directory, "session.json"))) throw new CleanupBlockedException("unsafe");
                runs.Add(IntervalSources.LoadRun(config.OutputDirectory, id));
            }
            var verified = new List<MapRecording>();
            var finalStamps = new List<(string Path, MediaFileStamp Stamp)>();
            var media = new MediaExporter(config);
            foreach (var run in runs) foreach (var map in run.Maps.Where(m => m.Completed && m.FinalPath != null)) {
                var path = map.FinalPath!;
                MediaExporter.EnsureOwned(Path.Combine(config.OutputDirectory, "Completed"), path);
                if (!File.Exists(path)) throw new CleanupBlockedException("unfinished");
                var stamp = MediaFileStamp.Read(path);
                if (receipts.TryGetValue((run.Id, map.Id), out var status)) {
                    if (status.FinalPath == null || !Same(status.FinalPath, path) || status.FinalFile == null || !status.FinalFile.Matches(path))
                        throw new CleanupBlockedException("unsafe");
                } else {
                    // Older completed recordings have no receipt. Validate them
                    // once before trusting them to cover retained source clips.
                    var info = await media.ProbeAsync(path, default);
                    await media.ValidateAsync(path, info.VideoDuration, default);
                }
                verified.Add(map); finalStamps.Add((path, stamp));
            }
            var files = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            void AddTree(string directory, bool onlyIntermediate)
            {
                if (!Directory.Exists(directory)) return;
                MediaExporter.EnsureOwned(root, Path.Combine(directory, ".ownership-check"));
                foreach (var path in Directory.EnumerateFileSystemEntries(directory)) {
                    MediaExporter.EnsureOwned(root, Path.Combine(path, ".ownership-check"));
                    if (Directory.Exists(path)) { AddTree(path, onlyIntermediate); continue; }
                    MediaExporter.EnsureOwned(root, path);
                    var extension = Path.GetExtension(path).ToLowerInvariant();
                    if (!onlyIntermediate || extension is ".mkv" or ".mp4" or ".mov" or ".avi" or ".wav" or ".aac" or ".ts" or ".flv" ||
                        extension == ".txt" && (Path.GetFileName(path).StartsWith("graph_", StringComparison.Ordinal) || Path.GetFileName(path).StartsWith("concat_", StringComparison.Ordinal)))
                        files.Add(path);
                }
            }
            foreach (var run in runs) {
                _ = IntervalSources.RawPaths(run); // validate legacy/relative references before any deletion
                var before = files.Count;
                AddTree(Path.Combine(run.Directory, "raw"), false);
                AddTree(Path.Combine(run.Directory, "clips"), false);
                AddTree(Path.Combine(run.Directory, "jobs"), true);
                AddTree(Path.Combine(run.Directory, "merge"), true);
                if (files.Count == before) continue;
                if (!run.RecordingStopped) throw new CleanupBlockedException("unfinished");
                foreach (var map in run.Maps) {
                    if (!map.Completed && !map.SuccessfulClips.Any()) throw new CleanupBlockedException("unfinished");
                    if (verified.Contains(map)) continue;
                    if (map.Completed && !map.SuccessfulClips.Any() && map.ManualClips.Count == 0) continue;
                    var covered = verified.Any(final => final.Sid == map.Sid && final.RouteId == map.RouteId && final.SaveSlot == map.SaveSlot &&
                        map.ManualClips.Count == 0 && map.SuccessfulClips.All(c => final.SuccessfulClips.Any(f =>
                            f.Id == c.Id && f.SourceRunId == c.SourceRunId && f.Start <= c.Start && f.RequestedEnd >= c.RequestedEnd)));
                    if (!covered) throw new CleanupBlockedException("unfinished");
                }
            }
            // Complete every check before the first deletion, then recheck the
            // verified outputs and containment while all worker locks are held.
            if (finalStamps.Any(f => !f.Stamp.Matches(f.Path))) throw new CleanupBlockedException("unsafe");
            foreach (var path in files) MediaExporter.EnsureOwned(root, path);
            long bytes = 0; int count = 0;
            foreach (var path in files) { var info = new FileInfo(path); if (!info.Exists) continue; bytes += info.Length; File.Delete(path); count++; }
            return new(count, bytes);
        } finally { foreach (var held in locks) held.Dispose(); }
    }
    private static bool Same(string a, string b) => Path.GetFullPath(a).Equals(Path.GetFullPath(b),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
