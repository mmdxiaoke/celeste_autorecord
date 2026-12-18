using System.Text.Json;

namespace CelesteAutoRecord.Core;

// Gameplay completion and coverage by a published video are separate facts.
// Suspended visits keep their gameplay state but acquire a durable export link.
internal sealed class ExportCoverage
{
    public List<RunManifest> Runs { get; } = [];
    private readonly List<(RunManifest Run, MapRecording Map, VerifiedExport Export)> finals = [];
    private readonly Dictionary<(string Run, string Map), VerifiedExport> covered = [];
    private readonly HashSet<RunManifest> changed = [];
    public static bool Same(string a, string b) => Path.GetFullPath(a).Equals(Path.GetFullPath(b),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    public static ExportCoverage Load(string output, RunManifest? current = null, bool strict = true)
    {
        var result = new ExportCoverage();
        var root = Path.Combine(Path.GetFullPath(output), ".autorecord");
        if (Directory.Exists(root)) foreach (var folder in Directory.EnumerateDirectories(root)) {
            var id = Path.GetFileName(folder);
            if (!Guid.TryParseExact(id, "N", out _) || current?.Id == id) continue;
            var path = Path.Combine(folder, "session.json");
            if (!File.Exists(path)) continue; // Never clean a project with no manifest.
            try { result.Runs.Add(IntervalSources.LoadRun(output, id)); }
            catch (Exception ex) when (!strict && ex is IOException or JsonException or InvalidDataException) { }
        }
        if (current != null) result.Runs.Add(current);
        return result;
    }

    public void Trust(RunManifest run, MapRecording map, MediaFileStamp? expected = null)
    {
        if (!run.RecordingStopped || !map.Completed || map.FinalPath == null) throw new InvalidDataException("Export is not finalized.");
        MediaExporter.EnsureOwned(Path.Combine(run.OutputDirectory, "Completed"), map.FinalPath);
        var file = expected ?? MediaFileStamp.Read(map.FinalPath);
        if (!file.Matches(map.FinalPath)) throw new IOException("Published video changed before coverage was recorded.");
        if (run.Schema == 2 && map.SourceAudit?.Covers(run, map, file) != true) return;
        var proof = new VerifiedExport(run.Id, map.Id, map.FinalPath, file);
        finals.Add((run, map, proof));
        covered[(run.Id, map.Id)] = proof;
        if (map.ExportedTo != proof) { map.ExportedTo = proof; changed.Add(run); }
    }

    public static bool PublishedProof(RunManifest run, MapRecording map) => map.ExportedTo is { } proof &&
        proof.RunId == run.Id && proof.MapId == map.Id && map.Completed && map.FinalPath != null &&
        Same(proof.FinalPath, map.FinalPath) && proof.File.Matches(map.FinalPath);

    public static bool Covers(MapRecording source, MapRecording final)
    {
        if (source.Sid != final.Sid || source.RouteId != final.RouteId || source.SaveSlot != final.SaveSlot) return false;
        var clips = source.SuccessfulClips.ToArray();
        if (clips.Length == 0 || source.PendingContinuationEntry != null || source.IncompleteEnding || source.SeparateRecording) return false;
        var finished = final.SuccessfulClips.ToArray();
        return source.ManualClips.Count == 0 && clips.All(c => c.PositionJoin?.Pending != true && finished.Any(f =>
            f.Id == c.Id && f.SourceRunId == c.SourceRunId && f.MapSessionId == c.MapSessionId &&
            f.Start <= c.Start && f.RequestedEnd >= c.RequestedEnd));
    }

    public void Register()
    {
        foreach (var run in Runs.Where(r => r.RecordingStopped)) foreach (var map in run.Maps) {
            if (covered.ContainsKey((run.Id, map.Id))) continue;
            var final = finals.FirstOrDefault(f => Covers(map, f.Map));
            if (final.Export == null) continue;
            covered[(run.Id, map.Id)] = final.Export;
            if (map.ExportedTo != final.Export) { map.ExportedTo = final.Export; changed.Add(run); }
        }
    }
    public VerifiedExport? Proof(RunManifest run, MapRecording map) => covered.GetValueOrDefault((run.Id, map.Id));
    public bool CanClean(RunManifest source, bool manual)
    {
        if (!source.RecordingStopped || !source.Maps.Any(m => !m.IsLobby && m.Interruption != "golden")) return false;
        foreach (var path in IntervalSources.RawPaths(source)) {
            var key = Path.GetRelativePath(Path.Combine(source.Directory, "raw"), path);
            if (File.Exists(path) && source.RawMedia.TryGetValue(key, out var cached) && !cached.File.Matches(path)) return false;
        }
        foreach (var map in source.Maps) {
            if (map.Interruption == "golden" && map.Abandoned && !map.SuccessfulClips.Any()) continue;
            if (source.Schema == 2 && !map.HasLocalFootage(source.Id)) return false;
            if (!manual && map.ManualClips.Count > 0) return false;
            if (covered.ContainsKey((source.Id, map.Id))) continue;
            return false;
        }
        // A different unfinished route may still need these originals, even
        // when the source visit itself already has a verified final video.
        return !Runs.SelectMany(r => r.Maps.Select(m => (Run: r, Map: m))).Any(item =>
            !covered.ContainsKey((item.Run.Id, item.Map.Id)) &&
            (item.Map.PendingContinuationEntry is { } waiting && source.Maps.Any(m => m.Sid == waiting.Sid && m.SaveSlot == waiting.SaveSlot) ||
            item.Map.SuccessfulClips.Concat(item.Map.ManualClips).Any(c =>
                c.SourceRunId == source.Id || c.Sources.Any(s => s.RunId == source.Id) ||
                c.Path != null && Path.GetFullPath(c.Path).StartsWith(source.Directory + Path.DirectorySeparatorChar,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))));
    }
    public void Save()
    {
        EnsureUnchanged();
        foreach (var run in changed) JsonFiles.Save(Path.Combine(run.Directory, "session.json"), run);
        changed.Clear();
    }
    public void EnsureUnchanged()
    {
        if (finals.Any(f => !f.Export.File.Matches(f.Export.FinalPath))) throw new IOException("Published video changed during material checks.");
    }

    public static VerifiedExport? Resolve(RunManifest run, MapRecording map)
    {
        if (map.ExportedTo is not { } proof) return null;
        MediaExporter.EnsureOwned(Path.Combine(run.OutputDirectory, "Completed"), proof.FinalPath);
        var origin = proof.RunId == run.Id ? run : IntervalSources.LoadRun(run.OutputDirectory, proof.RunId);
        var final = origin.Maps.SingleOrDefault(m => m.Id == proof.MapId);
        if (final == null || !PublishedProof(origin, final) || final.ExportedTo != proof ||
            !(run.Id == origin.Id && map.Id == final.Id || Covers(map, final))) return null;
        return proof;
    }
}
