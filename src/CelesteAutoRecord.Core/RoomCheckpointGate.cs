namespace CelesteAutoRecord.Core;

// Confirm short visits using the original event timestamps, never the time at
// which the observation window expires. Preserve event order for both modes.
public sealed class RoomCheckpointGate(bool enabled = true)
{
    private readonly List<GameEvent> pending = [];
    private string? key, room, origin;
    private MapInfo? lastMap;
    private string? originPoint, restoreRoom, restorePoint;
    private double restoreUntil;
    private double entered;
    public int Suppressed { get; private set; }
    public bool HasPending => pending.Count > 0;
    internal IReadOnlyList<GameEvent> PendingEvents => pending;
    public IReadOnlyList<GameEvent> Push(GameEvent evt)
    {
        try { return Observe(evt); }
        finally { lastMap = evt.Map; }
    }
    private static string Point(MapInfo map) => map.RespawnPointId ?? map.Spawn;
    private IReadOnlyList<GameEvent> Observe(GameEvent evt)
    {
        if (!enabled) return [evt];
        var ready = new List<GameEvent>();
        if (key != evt.Map.Key || evt.Kind == GameEventKind.MapStart) {
            restoreRoom = null;
            ready.AddRange(Flush()); key = evt.Map.Key; room = evt.Map.Room;
            ready.Add(evt); return ready;
        }
        if (evt.Kind is GameEventKind.Death or GameEventKind.Respawn or GameEventKind.Collectible or GameEventKind.ManualCheckpoint or
            GameEventKind.Complete or GameEventKind.CompletionPending or GameEventKind.FinishRecording or GameEventKind.Suspend or
            GameEventKind.DebugSuspend or GameEventKind.MapExit or GameEventKind.Abandon or GameEventKind.JudgmentsPause or GameEventKind.JudgmentsResume) {
            restoreRoom = null;
            ready.AddRange(Flush()); room = evt.Map.Room ?? room;
            ready.Add(evt); return ready;
        }
        // Room identity can change during the transition before InspectSpawn
        // runs. Suppress the later restoration event too, but never a new point.
        if (evt.Kind == GameEventKind.Checkpoint && evt.Map.Room == restoreRoom && evt.Timestamp <= restoreUntil && Point(evt.Map) == restorePoint) {
            restoreRoom = null; Suppressed++; ready.Add(evt with { Kind = GameEventKind.RoomChange }); return ready;
        }
        if (HasPending && evt.Timestamp - entered > 1.5) ready.AddRange(Flush());
        if (evt.Map.Room is { } next && room != null && next != room) {
            if (HasPending && next == origin && evt.Timestamp - entered <= 1.5) {
                restoreRoom = next; restorePoint = originPoint; restoreUntil = evt.Timestamp + 2;
                pending.Add(evt);
                foreach (var item in pending) {
                    if (item.Kind == GameEventKind.Checkpoint) { Suppressed++; ready.Add(item with { Kind = GameEventKind.RoomChange }); }
                    else ready.Add(item);
                }
                pending.Clear(); origin = null; room = next; return ready;
            }
            ready.AddRange(Flush()); origin = room; originPoint = lastMap == null ? null : Point(lastMap); entered = evt.Timestamp;
            restoreRoom = null;
            room = next; pending.Add(evt); return ready;
        }
        room = evt.Map.Room ?? room;
        if (HasPending) pending.Add(evt); else ready.Add(evt);
        return ready;
    }
    public IReadOnlyList<GameEvent> Expire(double now) => HasPending && now - entered > 1.5 ? Flush() : [];
    public IReadOnlyList<GameEvent> Flush()
    {
        if (!HasPending) return [];
        var result = pending.ToArray(); pending.Clear(); origin = null; return result;
    }
}
