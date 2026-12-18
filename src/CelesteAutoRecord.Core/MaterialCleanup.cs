using System.Text.Json;

namespace CelesteAutoRecord.Core;

public sealed class CleanupBlockedException(string reason) : Exception(reason)
{
    public string Reason { get; } = reason;
}
public sealed record CleanupResult(int Files, long Bytes, int RetainedRuns = 0);

public static class MaterialCleanup
{
    public static async Task<CleanupResult> ClearAsync(RecorderConfig config, IReadOnlySet<string>? selected = null, bool cacheOnly = false)
    {
        var root = Path.Combine(Path.GetFullPath(config.OutputDirectory), ".autorecord");
        if (!Directory.Exists(root)) return new(0, 0);
        var locks = new List<FileStream>();
        void Hold(string path)
        {
            MediaExporter.EnsureOwned(root, path);
            try { locks.Add(new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)); }
            catch (IOException) { throw new CleanupBlockedException("busy"); }
        }
        try {
            Hold(Path.Combine(root, "processing.lock"));
            var jobs = new Dictionary<(string Run, string Map), (string Path, ProcessingStatus? Status)>();
            foreach (var path in BackgroundProcessing.FindJobs(config.OutputDirectory)) {
                Hold(Path.Combine(Path.GetDirectoryName(path)!, "worker.lock"));
                var job = JsonSerializer.Deserialize<ProcessingJob>(File.ReadAllText(path), JsonFiles.Options)
                    ?? throw new CleanupBlockedException("unsafe");
                var expected = Path.Combine(IntervalSources.RunDirectory(config.OutputDirectory, job.RunId), "jobs", job.MapId, "job.json");
                if (job.Schema != 1 || !Guid.TryParseExact(job.MapId, "N", out _) || !ExportCoverage.Same(path, expected) || !ExportCoverage.Same(job.OutputDirectory, config.OutputDirectory))
                    throw new CleanupBlockedException("unsafe");
                jobs.Add((job.RunId, job.MapId), (path, BackgroundProcessing.ReadStatus(path)));
            }
            var coverage = ExportCoverage.Load(config.OutputDirectory);
            foreach (var run in coverage.Runs) _ = IntervalSources.RawPaths(run);
            var media = new MediaExporter(config);
            foreach (var run in coverage.Runs.Where(r => r.RecordingStopped)) foreach (var map in run.Maps.Where(m => m.Completed && m.FinalPath != null)) {
                var path = map.FinalPath!;
                MediaExporter.EnsureOwned(Path.Combine(config.OutputDirectory, "Completed"), path);
                if (!File.Exists(path)) continue;
                var stamp = MediaFileStamp.Read(path);
                if (ExportCoverage.PublishedProof(run, map)) coverage.Trust(run, map, map.ExportedTo!.File);
                else if (jobs.TryGetValue((run.Id, map.Id), out var job)) {
                    if (job.Status is not { State: "completed", FinalPath: not null, FinalFile: not null } status ||
                        !ExportCoverage.Same(status.FinalPath, path) || !status.FinalFile.Matches(path)) continue;
                    coverage.Trust(run, map, status.FinalFile);
                } else {
                    // Invalid legacy finals protect that project, not all projects.
                    try {
                        var info = await media.ProbeAsync(path, default);
                        await media.ValidateAsync(path, info.VideoDuration, default);
                        coverage.Trust(run, map, stamp);
                    } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { }
                }
            }
            coverage.Register();
            var files = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            void AddTree(string directory, bool onlyIntermediate, HashSet<string> target)
            {
                if (!Directory.Exists(directory)) return;
                MediaExporter.EnsureOwned(root, Path.Combine(directory, ".ownership-check"));
                foreach (var path in Directory.EnumerateFileSystemEntries(directory)) {
                    MediaExporter.EnsureOwned(root, Path.Combine(path, ".ownership-check"));
                    if (Directory.Exists(path)) { AddTree(path, onlyIntermediate, target); continue; }
                    MediaExporter.EnsureOwned(root, path);
                    var extension = Path.GetExtension(path).ToLowerInvariant();
                    if (!onlyIntermediate || extension is ".mkv" or ".mp4" or ".mov" or ".avi" or ".wav" or ".aac" or ".ts" or ".flv" ||
                        extension == ".txt" && (Path.GetFileName(path).StartsWith("graph_", StringComparison.Ordinal) || Path.GetFileName(path).StartsWith("concat_", StringComparison.Ordinal))) target.Add(path);
                }
            }
            int retained = 0;
            foreach (var run in coverage.Runs) {
                if (selected != null && !selected.Contains(run.Id)) continue;
                var candidates = new HashSet<string>(files.Comparer);
                if (cacheOnly) {
                    if (!run.RecordingStopped) { retained++; continue; }
                    foreach (var map in run.Maps.Where(m => Guid.TryParseExact(m.Id, "N", out _))) {
                        var folder = Path.Combine(run.Directory, "merge", map.Id, "checkpoints");
                        MediaExporter.EnsureOwned(root, Path.Combine(folder, ".probe"));
                        if (Directory.Exists(folder)) foreach (var file in Directory.EnumerateFiles(folder, "encoded_*.mkv"))
                            files.Add(file);
                    }
                    continue;
                }
                AddTree(Path.Combine(run.Directory, "raw"), false, candidates);
                AddTree(Path.Combine(run.Directory, "clips"), false, candidates);
                AddTree(Path.Combine(run.Directory, "jobs"), true, candidates);
                AddTree(Path.Combine(run.Directory, "merge"), true, candidates);
                AddTree(Path.Combine(run.Directory, "recovery"), false, candidates);
                if (candidates.Count == 0) continue;
                if (coverage.CanClean(run, manual: true)) files.UnionWith(candidates);
                else retained++;
            }
            // Save coverage links before deleting anything. HadError remains history.
            coverage.Save();
            foreach (var run in coverage.Runs) foreach (var map in run.Maps) {
                var proof = coverage.Proof(run, map);
                if (proof == null || !jobs.TryGetValue((run.Id, map.Id), out var job)) continue;
                var status = job.Status ?? new ProcessingStatus();
                if (status.State == "completed" && status.FinalFile == proof.File && status.FinalPath == proof.FinalPath) continue;
                status.State = "completed"; status.Stage = "cleanup"; status.Fraction = 1; status.Error = "";
                status.FinalPath = proof.FinalPath; status.FinalFile = proof.File;
                status.FinalSeconds = (await media.ProbeAsync(proof.FinalPath, default)).VideoDuration;
                status.Updated = DateTimeOffset.UtcNow; status.EstimatedRemainingSeconds = 0;
                JsonFiles.Save(BackgroundProcessing.StatusPath(job.Path), status);
            }
            coverage.EnsureUnchanged(); // Status reconciliation may probe a final; check its fingerprint again before deletion.
            foreach (var path in files) MediaExporter.EnsureOwned(root, path);
            long bytes = 0; int count = 0;
            foreach (var path in files) { var info = new FileInfo(path); if (!info.Exists) continue; bytes += info.Length; File.Delete(path); count++; }
            return new(count, bytes, retained);
        } finally { foreach (var held in locks) held.Dispose(); }
    }
}
