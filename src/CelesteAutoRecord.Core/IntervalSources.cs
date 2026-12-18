namespace CelesteAutoRecord.Core;

public static class IntervalSources
{
    public static string RunDirectory(string output, string id)
    {
        if (!Guid.TryParseExact(id, "N", out _)) throw new InvalidDataException("Invalid raw recording ID.");
        return Path.Combine(Path.GetFullPath(output), ".autorecord", id);
    }
    public static RunManifest LoadRun(string output, string id)
    {
        var directory = RunDirectory(output, id);
        MediaExporter.EnsureOwned(Path.Combine(output, ".autorecord"), Path.Combine(directory, "session.json"));
        var run = JsonFiles.ReadManifest(Path.Combine(directory, "session.json"));
        if (run.Id != id) throw new InvalidDataException("Raw recording identity mismatch.");
        run.Directory = directory;
        run.OutputDirectory = Path.GetFullPath(output);
        return run;
    }
    public static List<string> RawPaths(RunManifest run)
    {
        var root = Path.Combine(run.Directory, "raw");
        return run.RawFiles.Select(p => {
            var path = Path.IsPathFullyQualified(p) ? p : Path.Combine(root, p);
            MediaExporter.EnsureOwned(root, path);
            return path;
        }).ToList();
    }
    private static List<string> AllRawPaths(RunManifest run) => Directory.EnumerateFiles(Path.Combine(run.Directory, "raw"), "*",
            new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false })
        .Where(p => Path.GetExtension(p).ToLowerInvariant() is ".mkv" or ".mp4" or ".mov" or ".flv" or ".ts" or ".avi")
        .OrderBy(File.GetCreationTimeUtc).ThenBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
    public static List<string> FindRawFiles(RunManifest run)
    {
        var paths = AllRawPaths(run);
        // OBS auto-remux can leave both MKV and MP4 for the same recording.
        // Only the original container participates in the recording time axis.
        if (run.RawExtension == null && paths.Count > 0) run.RawExtension = Path.GetExtension(paths[0]).ToLowerInvariant();
        return paths.Where(p => Path.GetExtension(p).Equals(run.RawExtension, StringComparison.OrdinalIgnoreCase))
            .Select(p => Path.GetRelativePath(Path.Combine(run.Directory, "raw"), p)).ToList();
    }

    public static async Task BindAsync(RunManifest run, MediaExporter media, CancellationToken token, IEnumerable<SavedClip>? selectedClips = null)
    {
        if (run.PictureCalibration is { State: not "applied" }) throw new InvalidDataException("Picture calibration has not succeeded. Raw sources retained.");
        if (!run.RecordingStopped) throw new InvalidOperationException("Cannot bind a live recording.");
        var indexed = new List<(string File, double Start, double End, double Frame)>();
        double cursor = 0;
        foreach (var path in RawPaths(run)) {
            var info = await media.ProbeClosedAsync(run, path, token);
            indexed.Add((Path.GetRelativePath(Path.Combine(run.Directory, "raw"), path), cursor, cursor + info.VideoDuration, info.FrameDuration));
            cursor += info.VideoDuration;
        }
        foreach (var clip in selectedClips ?? run.Maps.SelectMany(m => m.SuccessfulClips)) {
            if (clip.SourceRunId != run.Id) continue;
            if (indexed.Count == 0) throw new InvalidDataException("Raw recording is missing. Sources retained.");
            if (clip.RequestedEnd > cursor + 0.075) throw new InvalidDataException("Raw recording does not cover the saved interval. Sources retained.");
            var containing = indexed.FirstOrDefault(f => f.End > clip.RequestedEnd + 0.000001);
            if (containing.Frame <= 0) containing = indexed[^1];
            // Matroska rounds frame PTS to milliseconds. Include the frame at
            // the judgment but stop before the following rounded timestamp.
            var boundary = containing.Start + (Math.Floor((clip.RequestedEnd - containing.Start + 0.00051) / containing.Frame) + 1) * containing.Frame - 0.00051;
            var end = clip.IncludeEndFrame ? Math.Min(cursor, Math.Max(clip.RequestedEnd, boundary)) : clip.RequestedEnd;
            if (clip.DeathLimit is { } death && death > clip.RequestedEnd + 0.000001) end = Math.Min(end, death);
            clip.Sources = indexed.Where(f => f.End > clip.Start && f.Start < end)
                .Select(f => new SourceRange(run.Id, f.File, Math.Max(0, clip.Start - f.Start), Math.Min(f.End, end) - f.Start))
                .Where(s => s.End > s.Start + 0.001).ToList();
        }
    }

    public static void CleanupVerified(RunManifest finalRun, MapRecording finalMap, bool enabled, MediaFileStamp? finalFile = null)
    {
        if (finalMap.FinalPath == null || !File.Exists(finalMap.FinalPath)) return;
        var coverage = ExportCoverage.Load(finalRun.OutputDirectory, finalRun, strict: false);
        coverage.Trust(finalRun, finalMap, finalFile);
        if (coverage.Proof(finalRun, finalMap) == null) return;
        foreach (var run in coverage.Runs.Where(r => r.RecordingStopped)) foreach (var map in run.Maps) {
            if (run.Id == finalRun.Id && map.Id == finalMap.Id || !map.Completed || map.FinalPath == null) continue;
            if (ExportCoverage.PublishedProof(run, map)) coverage.Trust(run, map, map.ExportedTo!.File);
            else {
                var status = BackgroundProcessing.ReadStatus(Path.Combine(run.Directory, "jobs", map.Id, "job.json"));
                if (status is { State: "completed", FinalPath: not null, FinalFile: not null } &&
                    ExportCoverage.Same(status.FinalPath, map.FinalPath) && status.FinalFile.Matches(map.FinalPath)) coverage.Trust(run, map, status.FinalFile);
            }
        }
        coverage.Register();
        coverage.Save(); // Also record continuation completion when originals are retained.
        if (!enabled) return;
        foreach (var source in coverage.Runs.Where(r => r.Schema == 2 && r.Maps.Any(m =>
            r.Id == finalRun.Id && m.Id == finalMap.Id || ExportCoverage.Covers(m, finalMap)))) {
            if (!coverage.CanClean(source, manual: false) || !Directory.Exists(Path.Combine(source.Directory, "raw"))) continue;
            if (!finalMap.ExportedTo!.File.Matches(finalMap.FinalPath)) throw new IOException("Published video changed before source deletion.");
            foreach (var path in AllRawPaths(source)) { MediaExporter.EnsureOwned(Path.Combine(source.Directory, "raw"), path); File.Delete(path); }
        }
    }
}
