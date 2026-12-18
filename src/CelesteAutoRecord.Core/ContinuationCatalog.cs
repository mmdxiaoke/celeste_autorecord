using System.Text.Json;

namespace CelesteAutoRecord.Core;

public sealed record ContinuationCandidate(string RunId, string MapId, string Label, double Seconds, bool RequiresChoice,
    bool Rollback, int ResumePointIndex, bool UseRespawnPositionJoin, bool FullHistory = false);

public sealed class ContinuationCatalog
{
    private readonly Dictionary<string, (long Length, DateTime Write, RunManifest Run)> cache = new(StringComparer.OrdinalIgnoreCase);
    public static RunManifest ReadRun(string output, string id)
    {
        var directory = IntervalSources.RunDirectory(output, id);
        var path = Path.Combine(directory, "session.json");
        MediaExporter.EnsureOwned(Path.Combine(output, ".autorecord"), path);
        RunManifest run;
        try { run = JsonFiles.ReadManifest(path); }
        catch (Exception ex) when (ex is IOException or JsonException) { run = JsonFiles.ReadManifest(path + ".bak"); }
        if (run.Id != id) throw new InvalidDataException("Recording identity mismatch.");
        run.Directory = directory; run.OutputDirectory = Path.GetFullPath(output);
        return run;
    }
    public IReadOnlyList<ContinuationCandidate> Find(string output, string excludeRunId, MapInfo entry, bool modeA)
    {
        if (entry.NewAttempt || entry.IsLobby || entry.SaveSlot < 0) return [];
        var root = Path.Combine(output, ".autorecord");
        if (!Directory.Exists(root)) return [];
        var runs = new List<RunManifest>();
        foreach (var folder in Directory.EnumerateDirectories(root, "*", new EnumerationOptions {
            AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true })) {
            var id = Path.GetFileName(folder);
            if (id == excludeRunId || !Guid.TryParseExact(id, "N", out _)) continue;
            try {
                var path = Path.Combine(folder, "session.json");
                MediaExporter.EnsureOwned(root, path);
                var stamp = new FileInfo(File.Exists(path) ? path : path + ".bak");
                if (!cache.TryGetValue(path, out var old) || old.Length != stamp.Length || old.Write != stamp.LastWriteTimeUtc) {
                    var run = ReadRun(output, id);
                    old = (stamp.Length, stamp.LastWriteTimeUtc, run); cache[path] = old;
                }
                runs.Add(old.Run);
            } catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or UnauthorizedAccessException) { }
        }
        // Ancestors are one route, not independent candidates. Also suppress
        // ancestors of completed/abandoned descendants, even before cleanup.
        var referenced = new HashSet<(string, string)>();
        foreach (var run in runs) foreach (var map in run.Maps) {
            if (map.Completed && !map.HasLocalFootage(run.Id)) continue;
            if (map.PreviousRunId != null && map.PreviousMapId != null) referenced.Add((map.PreviousRunId, map.PreviousMapId));
            foreach (var clip in map.PrefixClips) if (clip.SourceRunId != null && clip.MapSessionId != null)
                referenced.Add((clip.SourceRunId, clip.MapSessionId));
        }
        var candidates = new List<(ContinuationCandidate Candidate, string? Route)>();
        foreach (var run in runs) foreach (var map in run.Maps) {
            if (map.IsLobby || map.Completed || map.Abandoned || map.PendingContinuationEntry != null || map.ExportedTo != null || map.Sid != entry.Sid || map.SaveSlot != entry.SaveSlot ||
                referenced.Contains((run.Id, map.Id)) ||
                !run.RecordingStopped && RecoveryJournal.Active(run)) continue;
            bool sameRoute = entry.RouteId != null && entry.RouteId == map.RouteId;
            if (map.UsesRespawnPositionJoin != modeA && !entry.Resuming) continue;
            var snapshot = !map.Suspended && !run.RecordingStopped ? RecoveryJournal.Read(run, map) : null;
            var bufferedPoint = snapshot?.PendingEvents.LastOrDefault(evt => evt.Kind == GameEventKind.Checkpoint && evt.Timestamp <= snapshot.LastGameTime);
            if (!map.SuccessfulClips.Any(c => c.RequestedEnd > c.Start) && bufferedPoint == null) continue;
            var spawn = map.ResumeSpawn.Length > 0 ? map.ResumeSpawn : map.Attempts.LastOrDefault()?.LastCheckpoint;
            if (bufferedPoint != null) spawn = bufferedPoint.Map.Spawn;
            var debug = map.DebugSuspended && entry.DebugResumeFrom == map.Key && sameRoute;
            if (entry.DebugResumeFrom != null && !debug) continue;
            int point = map.ResumePoints.FindLastIndex(p => p.Spawn == entry.Spawn);
            var rollback = !debug && spawn != entry.Spawn;
            if (rollback && point < 0 && !entry.Resuming) continue;
            var fullHistory = rollback && (point < 0 || map.ResumePoints[point].ClipId == null);
            var requiresChoice = map.Exited && !map.Suspended || rollback || !sameRoute || map.UsesRespawnPositionJoin != modeA;
            var duration = map.SuccessfulClips.Sum(c => Math.Max(0, c.RequestedEnd - c.Start));
            candidates.Add((new(run.Id, map.Id, run.Created.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") + " · " +
                TimeSpan.FromSeconds(duration).ToString(@"hh\:mm\:ss") + " · " + run.Id[..6],
                duration, requiresChoice, rollback && !fullHistory, point, map.UsesRespawnPositionJoin, fullHistory), map.RouteId));
        }
        var exact = candidates.Where(c => entry.RouteId != null && c.Route == entry.RouteId).ToArray();
        return (exact.Length > 0 ? exact : candidates.ToArray()).Select(c => c.Candidate).ToArray();
    }
    public static async Task PrepareAsync(RunManifest run, MapRecording map, RecorderConfig config, CancellationToken token, bool allowCompleted = false)
    {
        if (map.Abandoned || map.Completed && !allowCompleted) throw new InvalidDataException("This recording cannot be continued.");
        if (run.RecordingStopped && (map.Suspended || map.Completed) && run.PictureCalibration is not { State: not "applied" }) return;
        if (!run.RecordingStopped && RecoveryJournal.Active(run)) throw new IOException("Earlier recording is still owned by a running game.");
        using var recordingLock = RecoveryJournal.TryLock(run) ?? throw new IOException("Earlier recording is still active.");
        using var recoveryLock = new FileStream(Path.Combine(run.Directory, "recovery.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        run.RawFiles = IntervalSources.FindRawFiles(run);
        var media = new MediaExporter(config);
        if (run.Schema == 2) {
            var paths = IntervalSources.RawPaths(run);
            if (paths.Count == 0) throw new InvalidDataException("Earlier raw recording is missing.");
            foreach (var path in paths) {
                // Never declare a still-open OBS file finalized just because its
                // metadata can already be read (e.g. an unfinished MKV).
                using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None)) { }
            }
            run.RecordingStopped = true;
            foreach (var path in paths) await media.ProbeClosedAsync(run, path, token);
        }
        RecoveryJournal.SealInterrupted(run, map);
        run.RecordingStopped = true;
        await PictureClockCalibration.ApplyAsync(run, config, token);
        if (run.Schema == 2) await IntervalSources.BindAsync(run, media, token);
        run.ManifestRevision++;
        JsonFiles.SaveDurable(Path.Combine(run.Directory, "session.json"), run);
        ContinuationStore.Publish(run, map);
    }
}
