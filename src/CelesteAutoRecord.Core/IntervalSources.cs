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

    public static async Task BindAsync(RunManifest run, MediaExporter media, CancellationToken token)
    {
        if (!run.RecordingStopped) throw new InvalidOperationException("Cannot bind a live recording.");
        var indexed = new List<(string File, double Start, double End)>();
        double cursor = 0;
        foreach (var path in RawPaths(run)) {
            var info = await media.ProbeClosedAsync(run, path, token);
            indexed.Add((Path.GetRelativePath(Path.Combine(run.Directory, "raw"), path), cursor, cursor + info.VideoDuration));
            cursor += info.VideoDuration;
        }
        foreach (var clip in run.Maps.SelectMany(m => m.Attempts).Where(a => a.Clip != null).Select(a => a.Clip!)) {
            if (clip.SourceRunId != run.Id) continue;
            if (clip.RequestedEnd > cursor + 0.075) throw new InvalidDataException("Raw recording does not cover the saved interval. Sources retained.");
            clip.Sources = indexed.Where(f => f.End > clip.Start && f.Start < clip.RequestedEnd)
                .Select(f => new SourceRange(run.Id, f.File, Math.Max(0, clip.Start - f.Start), Math.Min(f.End, clip.RequestedEnd) - f.Start))
                .Where(s => s.End > s.Start + 0.001).ToList();
        }
    }

    public static void CleanupVerified(RunManifest finalRun, MapRecording finalMap, bool enabled)
    {
        if (!enabled || finalRun.HadError || finalMap.FinalPath == null || !File.Exists(finalMap.FinalPath)) return;
        var finalIntervals = finalMap.SuccessfulClips.ToArray();
        foreach (var id in finalIntervals.Select(c => c.SourceRunId).Where(id => id != null).Cast<string>().Distinct()) {
            var source = id == finalRun.Id ? finalRun : LoadRun(finalRun.OutputDirectory, id);
            if (!source.RecordingStopped || source.HadError || source.Schema != 2) continue;
            bool covered = source.Maps.All(map => map.ManualClips.Count == 0 &&
                (map.FinalPath != null && File.Exists(map.FinalPath) ||
                 map.Sid == finalMap.Sid && map.RouteId == finalMap.RouteId && map.SaveSlot == finalMap.SaveSlot &&
                 map.SuccessfulClips.All(c => finalIntervals.Any(f => f.Id == c.Id && f.Start <= c.Start && f.RequestedEnd >= c.RequestedEnd))));
            if (!covered) continue;
            foreach (var path in AllRawPaths(source)) { MediaExporter.EnsureOwned(Path.Combine(source.Directory, "raw"), path); File.Delete(path); }
        }
    }
}
