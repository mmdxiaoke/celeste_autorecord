using System.Text.Json;

namespace CelesteAutoRecord.Core;

public static class ContinuationStore
{
    private sealed record Pointer(string? RunId, string MapId, string? Manifest = null);
    private static string PointerPath(string output, string routeId)
    {
        if (!Guid.TryParseExact(routeId, "N", out _)) throw new InvalidDataException("Invalid recording route ID.");
        return Path.Combine(output, ".autorecord", "routes", routeId + ".json");
    }
    public static void Publish(RunManifest run, MapRecording map)
    {
        if (map.RouteId != null)
            JsonFiles.Save(PointerPath(run.OutputDirectory, map.RouteId), new Pointer(run.Id, map.Id));
    }
    public static async Task<bool> ImportAsync(RunManifest targetRun, MapRecording target, MapInfo entry, CancellationToken token, RecorderConfig? recoveryConfig = null, PlayerPosition? position = null,
        ContinuationCandidate? candidate = null)
    {
        token.ThrowIfCancellationRequested();
        if (candidate == null && (!entry.Resuming || entry.RouteId == null)) return false;
        Pointer pointer;
        if (candidate != null) pointer = new(candidate.RunId, candidate.MapId);
        else {
            var pointerPath = PointerPath(targetRun.OutputDirectory, entry.RouteId!);
            if (!File.Exists(pointerPath)) return false;
            pointer = JsonSerializer.Deserialize<Pointer>(File.ReadAllText(pointerPath), JsonFiles.Options)
                ?? throw new InvalidDataException("Empty saved recording route.");
        }
        var manifest = pointer.RunId != null
            ? Path.Combine(IntervalSources.RunDirectory(targetRun.OutputDirectory, pointer.RunId), "session.json")
            : pointer.Manifest ?? throw new InvalidDataException("Missing saved recording source.");
        MediaExporter.EnsureOwned(Path.Combine(targetRun.OutputDirectory, ".autorecord"), manifest);
        var sourceRun = pointer.RunId != null ? ContinuationCatalog.ReadRun(targetRun.OutputDirectory, pointer.RunId) : JsonFiles.ReadManifest(manifest);
        sourceRun.Directory = Path.GetDirectoryName(manifest)!;
        var source = sourceRun.Maps.Single(m => m.Id == pointer.MapId);
        if (sourceRun.Id == targetRun.Id || source.PrefixClips.Any(c => c.SourceRunId == targetRun.Id))
            throw new InvalidDataException("Circular recording history.");
        if (candidate != null) {
            if (recoveryConfig == null) throw new InvalidOperationException("Recovery configuration is required.");
            await ContinuationCatalog.PrepareAsync(sourceRun, source, recoveryConfig, token);
        }
        // Changed spawns require an exact F6 hand-off or a user-selected recovery option.
        var debugResume = entry.DebugResumeFrom != null;
        if (candidate == null && source.RouteId != entry.RouteId || source.SaveSlot != entry.SaveSlot || source.Sid != entry.Sid ||
            !source.Suspended || source.Completed || source.Abandoned || source.PendingContinuationEntry != null || source.ExportedTo != null ||
            source.UsesRespawnPositionJoin != target.UsesRespawnPositionJoin && candidate?.RequiresChoice != true ||
            (debugResume ? !source.DebugSuspended || source.Key != entry.DebugResumeFrom || source.RouteId != entry.RouteId :
                candidate?.Rollback != true && candidate is not { FullHistory: true, RequiresChoice: true } && source.ResumeSpawn != entry.Spawn))
            throw new InvalidDataException("Saved recording does not match this save slot, map or respawn location.");
        if (!sourceRun.RecordingStopped) throw new InvalidDataException("Earlier OBS recording was not finalized. Stop OBS and recover that session first.");
        if (sourceRun.PictureCalibration is { State: not "applied" }) {
            if (recoveryConfig == null) throw new InvalidDataException("Earlier recording needs picture calibration recovery before continuing.");
            await PictureClockCalibration.ApplyAsync(sourceRun, recoveryConfig, token);
        }
        var clips = source.SuccessfulClips.ToArray();
        var checkedOrigins = new HashSet<string>();
        foreach (var clip in clips) {
            if (clip.SourceRunId != null) {
                if (checkedOrigins.Add(clip.SourceRunId)) {
                    var origin = clip.SourceRunId == sourceRun.Id ? sourceRun : IntervalSources.LoadRun(targetRun.OutputDirectory, clip.SourceRunId);
                    var files = IntervalSources.RawPaths(origin);
                    if (!origin.RecordingStopped || files.Count == 0 || files.Any(p => !File.Exists(p)))
                        throw new InvalidDataException("Earlier raw recording is missing or unfinished.");
                }
            } else if (clip.Path == null || clip.SavedRevision != clip.Revision || !File.Exists(clip.Path))
                throw new InvalidDataException("Earlier 0.1.x clips need recovery before continuing.");
            if (clip.Path != null) MediaExporter.EnsureOwned(Path.Combine(targetRun.OutputDirectory, ".autorecord"), clip.Path);
        }
        // Save/quit while dead can leave a join awaiting visible respawn. Keep
        // its original source time axis and update that closed source before
        // cloning the interval, so later binding covers the extended endpoint.
        foreach (var clip in clips.Where(c => candidate?.Rollback != true && c.PositionJoin?.Pending == true)) {
            if (clip.SourceRunId == null) continue;
            var origin = clip.SourceRunId == sourceRun.Id ? sourceRun : IntervalSources.LoadRun(targetRun.OutputDirectory, clip.SourceRunId);
            var original = origin.Maps.SelectMany(m => m.SuccessfulClips).Single(c => c.Id == clip.Id);
            PositionJoinResolver.Resolve(original, position);
            PositionJoinResolver.Resolve(clip, position);
            JsonFiles.Save(Path.Combine(origin.Directory, "session.json"), origin);
        }
        var restored = JsonSerializer.Deserialize<List<SavedClip>>(JsonSerializer.Serialize(clips, JsonFiles.Options), JsonFiles.Options)!;
        var collected = source.Collected;
        if (candidate?.Rollback == true) {
            if (candidate.ResumePointIndex < 0 || candidate.ResumePointIndex >= source.ResumePoints.Count)
                throw new InvalidDataException("Missing recovery checkpoint.");
            var point = source.ResumePoints[candidate.ResumePointIndex];
            if (point.Spawn != entry.Spawn) throw new InvalidDataException("Recovery checkpoint changed.");
            if (point.ClipId == null) throw new InvalidDataException("Rollback would discard the entire earlier recording. Choose a separate recording instead.");
            var index = restored.FindIndex(c => c.Id == point.ClipId);
            if (index < 0) throw new InvalidDataException("Recovery interval is missing.");
            restored = restored.Take(index + 1).ToList();
            var clip = restored[^1];
            clip.RequestedEnd = point.End; clip.DeathLimit = null; clip.Revision++; clip.IncludeEndFrame = true;
            PositionJoinResolver.Seal(clip, "rollback"); clip.Sources.Clear();
            var origin = clip.SourceRunId == sourceRun.Id ? sourceRun : IntervalSources.LoadRun(targetRun.OutputDirectory, clip.SourceRunId!);
            await IntervalSources.BindAsync(origin, new MediaExporter(recoveryConfig!), token, [clip]);
            collected = new HashSet<string>(point.Collected);
        }
        if (restored.Count == 0 || !restored.Any(c => c.RequestedEnd > c.Start + .001))
            throw new InvalidDataException("Earlier recording contains no usable interval.");
        target.PrefixClips = restored;
        target.StartedAt = source.StartedAt ?? sourceRun.Created;
        target.Collected.UnionWith(collected);
        target.RouteId = source.RouteId ?? target.RouteId;
        target.PreviousRunId = sourceRun.Id; target.PreviousMapId = source.Id;
        if (target.ResumePoints.Count > 0) {
            var last = restored.LastOrDefault();
            target.ResumePoints[0] = target.ResumePoints[0] with { ClipId = last?.Id, End = last?.RequestedEnd ?? target.ResumePoints[0].End,
                SourceRunId = last?.SourceRunId ?? targetRun.Id, Collected = collected.ToList() };
        }
        var history = candidate?.Rollback == true ? source.ResumePoints.Take(candidate.ResumePointIndex + 1) : source.ResumePoints;
        target.ResumePoints.InsertRange(0, history.Select(point => point with { Collected = point.Collected.ToList() }));
        target.Partial = target.IncompleteEnding || source.Partial || entry.RecordingStartedMidMap || candidate?.FullHistory == true ||
            debugResume && source.ResumeSpawn != entry.Spawn;
        return true;
    }
}
