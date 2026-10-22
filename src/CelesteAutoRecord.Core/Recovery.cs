namespace CelesteAutoRecord.Core;

public static class Recovery
{
    public static async Task RecoverAsync(string manifestPath, RecorderConfig config, bool confirmStopped, Action<string> report, CancellationToken token = default)
    {
        var fullPath = Path.GetFullPath(manifestPath);
        var run = JsonFiles.ReadManifest(fullPath);
        run.Directory = Path.GetDirectoryName(fullPath)!;
        var parent = Directory.GetParent(run.Directory);
        if (run.Schema == 2 && parent?.Name == ".autorecord") run.OutputDirectory = parent.Parent!.FullName;
        using var recoveryLock = new FileStream(Path.Combine(run.Directory, "recovery.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        if (!run.RecordingStopped && !confirmStopped) throw new InvalidOperationException("Stop OBS first, then use --recording-stopped. A live recording cannot be recovered safely.");
        if (run.Schema == 2 && run.Maps.Count > 0 && run.Maps.All(m => ExportCoverage.Resolve(run, m) != null)) {
            foreach (var map in run.Maps) report("Verified completed video: " + map.ExportedTo!.FinalPath);
            report("Recovery finished. Existing verified videos were reused.");
            return;
        }
        var rawDirectory = Path.Combine(run.Directory, "raw");
        run.RawFiles = IntervalSources.FindRawFiles(run);
        run.RecordingStopped = true;
        var media = new MediaExporter(config);
        await media.CheckToolsAsync(token);
        if (run.Schema == 2) {
            await PictureClockCalibration.ApplyAsync(run, config, token);
            await IntervalSources.BindAsync(run, media, token);
            foreach (var map in run.Maps) {
                if (map.Completed) {
                    if (map.FinalPath == null || !File.Exists(map.FinalPath)) map.FinalPath = await media.CompleteAsync(run, map, token);
                    report("Completed video: " + map.FinalPath);
                } else if (map.Suspended) ContinuationStore.Publish(run, map);
                JsonFiles.Save(fullPath, run);
            }
            report("Recovery finished. Raw sources retained.");
            return;
        }
        foreach (var map in run.Maps) {
            foreach (var clip in map.Attempts.Where(a => a.Clip != null).Select(a => a.Clip!).Concat(map.ManualClips)) {
                if (clip.SavedRevision == clip.Revision && clip.Path != null && File.Exists(clip.Path)) continue;
                var request = new ClipRequest(map, clip, clip.Start, clip.RequestedEnd, clip.Revision);
                var output = await media.ExportAsync(run, request, IntervalSources.RawPaths(run), token);
                clip.Path = output;
                clip.SavedEnd = clip.RequestedEnd;
                clip.SavedRevision = clip.Revision;
                JsonFiles.Save(fullPath, run);
                report($"Recovered {(clip.Manual ? "manual backup" : "successful clip")}: {clip.SavedEnd - clip.Start:F2}s");
            }
            if (map.Completed) {
                if (map.FinalPath == null || !File.Exists(map.FinalPath)) map.FinalPath = await media.MergeAsync(run, map, token);
                JsonFiles.Save(fullPath, run);
                report("Completed video: " + map.FinalPath);
            } else report("Incomplete map retained for review: " + map.Name);
        }
        JsonFiles.Save(fullPath, run);
        report("Recovery finished. Source files and earlier exports have not been deleted.");
    }
}
