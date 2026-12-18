namespace CelesteAutoRecord.Core;

public static class Recovery
{
    // Deliberately bypass published receipts, but never rewrite the original project, job or final video.
    public static async Task<string> ReexportAsync(string manifestPath, RecorderConfig config, string? previousManifest = null,
        string? mapId = null, CancellationToken token = default)
    {
        var directory = Directory.GetParent(Path.GetFullPath(manifestPath))!;
        var root = directory.Parent!;
        if (root.Name != ".autorecord" || !ExportCoverage.Same(manifestPath, Path.Combine(directory.FullName, "session.json")))
            throw new InvalidDataException("Select a managed session.json file.");
        var output = root.Parent!.FullName;
        var gatePath = Path.Combine(root.FullName, "processing.lock");
        MediaExporter.EnsureOwned(root.FullName, gatePath);
        using var gate = new FileStream(gatePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        RunManifest Load(string id) {
            var r = IntervalSources.LoadRun(output, id);
            if (r.Schema != 2 || !r.RecordingStopped || r.PictureCalibration is { State: not "applied" })
                throw new InvalidDataException("Re-export requires closed recordings with valid timing.");
            return r;
        }
        var run = Load(directory.Name);
        var matches = run.Maps.Where(m => m.Completed && !m.Abandoned && (mapId == null || m.Id == mapId)).ToArray();
        if (matches.Length != 1 || !Guid.TryParseExact(matches[0].Id, "N", out _))
            throw new InvalidDataException("Select exactly one completed map with --map-id.");
        var map = matches[0];
        if (!map.HasLocalFootage(run.Id)) throw new InvalidDataException("No confirmed intervals for this visit. Keep the raw files for manual editing.");
        if (previousManifest != null) {
            var oldDirectory = Directory.GetParent(Path.GetFullPath(previousManifest))!;
            if (map.PrefixClips.Count != 0 || map.PreviousRunId != null || oldDirectory.Name == run.Id ||
                !ExportCoverage.Same(previousManifest, Path.Combine(root.FullName, oldDirectory.Name, "session.json")))
                throw new InvalidDataException("Choose a different earlier session from the same output folder, only for a video without history.");
            var old = Load(oldDirectory.Name);
            var earlier = old.Maps.Where(m => m.Sid == map.Sid && m.SaveSlot == map.SaveSlot && m.SaveSlot >= 0 &&
                m.Suspended && !m.Abandoned && !m.Completed && m.PendingContinuationEntry == null).ToArray();
            if (old.Created > run.Created || earlier.Length != 1 || !earlier[0].HasLocalFootage(old.Id))
                throw new InvalidDataException("No unique earlier suspended recording for the same slot, map and difficulty.");
            map.PrefixClips = earlier[0].SuccessfulClips.ToList();
            map.StartedAt = earlier[0].StartedAt ?? old.Created;
            map.PendingContinuationEntry = null;
            map.PreviousRunId = old.Id;
        }
        var media = new MediaExporter(config, persistMetadata: false);
        await media.CheckToolsAsync(token);
        foreach (var group in map.SuccessfulClips.GroupBy(c => c.SourceRunId)) {
            if (group.Key == null) throw new InvalidDataException("Legacy clips cannot be rebound for re-export.");
            var origin = group.Key == run.Id ? run : Load(group.Key);
            await IntervalSources.BindAsync(origin, media, token, group);
        }
        var destination = MediaExporter.CompletedPath(run, map, " [重新剪辑]");
        MediaExporter.EnsureOwned(output, destination);
        return await media.CompleteAsync(run, map, token, destination);
    }

    public static async Task RecoverAsync(string manifestPath, RecorderConfig config, bool confirmStopped, Action<string> report, CancellationToken token = default)
    {
        var fullPath = Path.GetFullPath(manifestPath);
        var run = JsonFiles.ReadManifest(fullPath);
        run.Directory = Path.GetDirectoryName(fullPath)!;
        var parent = Directory.GetParent(run.Directory);
        if (run.Schema == 2 && parent?.Name == ".autorecord") run.OutputDirectory = parent.Parent!.FullName;
        using var recoveryLock = new FileStream(Path.Combine(run.Directory, "recovery.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        if (!run.RecordingStopped && !confirmStopped) throw new InvalidOperationException("Stop OBS first, then use --recording-stopped. A live recording cannot be recovered safely.");
        if (run.Schema == 2 && run.Maps.Any(m => m.PendingContinuationEntry != null || m.Completed && !m.HasLocalFootage(run.Id)))
            throw new InvalidDataException("Unresolved continuation or no footage from this visit. Check the mod settings and raw recordings.");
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
            foreach (var map in run.Maps.Where(m => !m.Completed && !m.Abandoned)) RecoveryJournal.SealInterrupted(run, map);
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
