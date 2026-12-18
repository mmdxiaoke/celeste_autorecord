using System.Diagnostics;
using System.Text.Json;

namespace CelesteAutoRecord.Core;

public sealed class RecoverySnapshot
{
    public int Schema { get; set; } = 1;
    public long ManifestRevision { get; set; }
    public string MapId { get; set; } = "";
    public string AttemptId { get; set; } = "";
    public MapInfo? Map { get; set; }
    public double LastGameTime { get; set; }
    public double? TelescopeStart { get; set; }
    public double? PracticeStart { get; set; }
    public List<GameEvent> PendingEvents { get; set; } = [];
    public string? PositionsFile { get; set; }
    public int PositionCount { get; set; }
    public DateTimeOffset Updated { get; set; } = DateTimeOffset.UtcNow;
}

// Small snapshots and append-only position chunks are written by the service
// queue. Position telemetry never rewrites a large manifest on the game thread.
public sealed class RecoveryJournal
{
    private sealed record PositionChunk(int First, List<PositionSample> Samples);
    private static readonly JsonSerializerOptions Compact = new(JsonFiles.Options) { WriteIndented = false };
    private string? positionFile;
    private int written;
    private double lastWrite = double.NegativeInfinity;
    public void Write(RunManifest run, SegmentLedger ledger, MapInfo? map, double time, IReadOnlyList<GameEvent> pending,
        double offset, bool force = false)
    {
        if (map == null || ledger.Current is not { Completed: false, Exited: false } current || !double.IsFinite(time)) return;
        if (!force && RecordClock.Now - lastWrite < 2) return;
        var attempt = current.Attempts.LastOrDefault();
        var folder = Path.Combine(run.Directory, "recovery");
        Directory.CreateDirectory(folder);
        string? file = attempt?.Clip?.PositionJoin != null ? attempt.Id + "-" + attempt.Clip.Revision + ".jsonl" : null;
        var positions = attempt?.PendingPositions;
        if (file != positionFile) { positionFile = file; written = 0; }
        if (file != null && positions != null && positions.Count > written) {
            var path = Path.Combine(folder, file);
            MediaExporter.EnsureOwned(run.Directory, path);
            using var stream = new FileStream(path, written == 0 ? FileMode.Create : FileMode.Append, FileAccess.Write, FileShare.Read);
            using (var writer = new StreamWriter(stream, leaveOpen: true)) {
                writer.WriteLine(JsonSerializer.Serialize(new PositionChunk(written, positions.Skip(written).ToList()), Compact));
                writer.Flush();
            }
            stream.Flush(true);
            written = positions.Count;
        }
        var snapshot = new RecoverySnapshot { ManifestRevision = run.ManifestRevision, MapId = current.Id, AttemptId = attempt?.Id ?? "",
            Map = map with { RouteId = current.RouteId }, LastGameTime = time, TelescopeStart = ledger.TelescopeStarted,
            PracticeStart = ledger.PracticeStarted, PositionsFile = file, PositionCount = file == null ? 0 : written,
            PendingEvents = pending.Select(evt => evt with { Timestamp = Math.Max(0, evt.Timestamp + offset),
                LastAliveTime = evt.LastAliveTime is { } alive ? Math.Max(0, alive + offset) : null }).ToList() };
        JsonFiles.SaveDurable(Path.Combine(folder, "snapshot.json"), snapshot);
        lastWrite = RecordClock.Now;
    }
    public static bool OwnerRunning(RunManifest run)
    {
        if (run.RecordingProcessId <= 0) return false;
        try {
            using var process = Process.GetProcessById(run.RecordingProcessId);
            return !process.HasExited && Math.Abs((process.StartTime.ToUniversalTime() - run.RecordingProcessStarted.UtcDateTime).TotalSeconds) < 1;
        } catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }
    public static FileStream? TryLock(RunManifest run)
    {
        try { return new FileStream(Path.Combine(run.Directory, "recording.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { return null; }
    }
    public static bool Active(RunManifest run)
    {
        if (!OwnerRunning(run)) return false;
        using var gate = TryLock(run);
        return gate == null;
    }
    public static RecoverySnapshot? Read(RunManifest run, MapRecording map)
    {
        foreach (var suffix in new[] { "", ".bak" }) {
            var path = Path.Combine(run.Directory, "recovery", "snapshot.json" + suffix);
            try {
                MediaExporter.EnsureOwned(run.Directory, path);
                var state = JsonSerializer.Deserialize<RecoverySnapshot>(File.ReadAllText(path), JsonFiles.Options);
                if (state is { Schema: 1, Map: not null } && state.MapId == map.Id && state.ManifestRevision == run.ManifestRevision &&
                    double.IsFinite(state.LastGameTime) && state.LastGameTime >= 0) return state;
            } catch (Exception ex) when (ex is IOException or JsonException) { }
        }
        return null;
    }
    private static List<PositionSample> ReadPositions(RunManifest run, RecoverySnapshot state)
    {
        var result = new List<PositionSample>();
        if (state.PositionsFile == null || state.PositionCount <= 0) return result;
        var path = Path.Combine(run.Directory, "recovery", state.PositionsFile);
        MediaExporter.EnsureOwned(Path.Combine(run.Directory, "recovery"), path);
        if (Path.GetFileName(state.PositionsFile) != state.PositionsFile) throw new InvalidDataException("Invalid recovery position file.");
        try {
            foreach (var line in File.ReadLines(path)) {
                PositionChunk? chunk;
                try { chunk = JsonSerializer.Deserialize<PositionChunk>(line, Compact); } catch (JsonException) { break; }
                if (chunk == null || chunk.First != result.Count) break;
                foreach (var sample in chunk.Samples) {
                    if (!double.IsFinite(sample.Time) || sample.Time < 0 || !PositionJoinResolver.Valid(sample.Position)) return [];
                    if (result.Count == state.PositionCount) return result;
                    result.Add(sample);
                }
                if (result.Count == state.PositionCount) break;
            }
        } catch (IOException) { return []; }
        return result.Count == state.PositionCount ? result : [];
    }
    public static void SealInterrupted(RunManifest run, MapRecording map)
    {
        if (map.Completed || map.Abandoned || map.Suspended) return;
        var state = Read(run, map);
        var attempt = map.Attempts.LastOrDefault();
        var time = state?.LastGameTime ?? attempt?.ConfirmedEnd ?? attempt?.Clip?.RequestedEnd ?? attempt?.Start ?? 0;
        var location = state?.Map ?? new MapInfo(map.Key, map.Sid, map.Name,
            map.ResumeSpawn.Length > 0 ? map.ResumeSpawn : attempt?.LastCheckpoint ?? "", RouteId: map.RouteId, SaveSlot: map.SaveSlot, Room: map.Room);
        var ledger = new SegmentLedger(run, run.RecordingPostRollSeconds, run.RecordingDeathGuardSeconds, map.UsesRespawnPositionJoin);
        // Old MapExit records had Exited=true but no suspension metadata.
        map.Exited = false;
        ledger.Restore(map, state?.TelescopeStart, state?.PracticeStart);
        if (attempt != null && state?.AttemptId == attempt.Id) attempt.PendingPositions = ReadPositions(run, state);
        if (state != null) foreach (var evt in state.PendingEvents) {
            if (evt.Map.Key != map.Key || !double.IsFinite(evt.Timestamp) || evt.Timestamp > time) continue;
            ledger.Apply(evt, evt.Timestamp);
        }
        ledger.Apply(new(GameEventKind.Suspend, location, time), time);
        map.Interruption = "crash";
    }
}
