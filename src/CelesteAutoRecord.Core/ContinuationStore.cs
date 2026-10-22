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
    public static async Task<bool> ImportAsync(RunManifest targetRun, MapRecording target, MapInfo entry, CancellationToken token, RecorderConfig? recoveryConfig = null, PlayerPosition? position = null)
    {
        token.ThrowIfCancellationRequested();
        if (!entry.Resuming || entry.RouteId == null) return false;
        var pointerPath = PointerPath(targetRun.OutputDirectory, entry.RouteId);
        if (!File.Exists(pointerPath)) return false;
        var pointer = JsonSerializer.Deserialize<Pointer>(File.ReadAllText(pointerPath), JsonFiles.Options)
            ?? throw new InvalidDataException("Empty saved recording route.");
        var manifest = pointer.RunId != null
            ? Path.Combine(IntervalSources.RunDirectory(targetRun.OutputDirectory, pointer.RunId), "session.json")
            : pointer.Manifest ?? throw new InvalidDataException("Missing saved recording source.");
        MediaExporter.EnsureOwned(Path.Combine(targetRun.OutputDirectory, ".autorecord"), manifest);
        var sourceRun = JsonFiles.ReadManifest(manifest);
        sourceRun.Directory = Path.GetDirectoryName(manifest)!;
        var source = sourceRun.Maps.Single(m => m.Id == pointer.MapId);
        // Only the exact F6 suspension may resume at a changed spawn. Ordinary
        // save/quit still checks its spawn; an old route pointer is insufficient.
        var debugResume = entry.DebugResumeFrom != null;
        if (source.RouteId != entry.RouteId || source.SaveSlot != entry.SaveSlot || source.Sid != entry.Sid ||
            !source.Suspended || source.Completed ||
            (debugResume ? !source.DebugSuspended || source.Key != entry.DebugResumeFrom : source.ResumeSpawn != entry.Spawn))
            throw new InvalidDataException("Saved recording does not match this save slot, map or respawn location.");
        if (!sourceRun.RecordingStopped) throw new InvalidDataException("Earlier OBS recording was not finalized. Stop OBS and recover that session first.");
        if (sourceRun.PictureCalibration is { State: not "applied" }) {
            if (recoveryConfig == null) throw new InvalidDataException("Earlier recording needs picture calibration recovery before continuing.");
            await PictureClockCalibration.ApplyAsync(sourceRun, recoveryConfig, token);
        }
        var clips = source.SuccessfulClips.ToArray();
        foreach (var clip in clips) {
            if (clip.SourceRunId != null) {
                var origin = IntervalSources.LoadRun(targetRun.OutputDirectory, clip.SourceRunId);
                if (!origin.RecordingStopped || IntervalSources.RawPaths(origin).Count == 0 ||
                    IntervalSources.RawPaths(origin).Any(p => !File.Exists(p)))
                    throw new InvalidDataException("Earlier raw recording is missing or unfinished.");
            } else if (clip.Path == null || clip.SavedRevision != clip.Revision || !File.Exists(clip.Path))
                throw new InvalidDataException("Earlier 0.1.x clips need recovery before continuing.");
            if (clip.Path != null) MediaExporter.EnsureOwned(Path.Combine(targetRun.OutputDirectory, ".autorecord"), clip.Path);
        }
        // Save/quit while dead can leave a join awaiting visible respawn. Keep
        // its original source time axis and update that closed source before
        // cloning the interval, so later binding covers the extended endpoint.
        foreach (var clip in clips.Where(c => c.PositionJoin?.Pending == true)) {
            if (clip.SourceRunId == null) continue;
            var origin = clip.SourceRunId == sourceRun.Id ? sourceRun : IntervalSources.LoadRun(targetRun.OutputDirectory, clip.SourceRunId);
            var original = origin.Maps.SelectMany(m => m.SuccessfulClips).Single(c => c.Id == clip.Id);
            PositionJoinResolver.Resolve(original, position);
            PositionJoinResolver.Resolve(clip, position);
            JsonFiles.Save(Path.Combine(origin.Directory, "session.json"), origin);
        }
        target.PrefixClips = JsonSerializer.Deserialize<List<SavedClip>>(JsonSerializer.Serialize(clips, JsonFiles.Options), JsonFiles.Options)!;
        target.Collected = new HashSet<string>(source.Collected);
        target.Partial = source.Partial || entry.RecordingStartedMidMap || debugResume && source.ResumeSpawn != entry.Spawn;
        return true;
    }
}
