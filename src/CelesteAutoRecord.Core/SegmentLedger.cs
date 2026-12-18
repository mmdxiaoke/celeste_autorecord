namespace CelesteAutoRecord.Core;

// This class is driven by ordered, timestamped game events; OBS latency cannot
// move the start of an attempt or change which earlier attempt owns a clip.
public sealed class SegmentLedger(RunManifest run, double postRollSeconds = 0, double deathGuardSeconds = 1.0 / 60, bool useRespawnPositionJoin = false, bool suspendAsDeath = true)
{
    public MapRecording? Current { get; private set; }
    public RunManifest Run => run;
    private double? telescopeStart;
    private double? practiceStart;
    public bool JudgmentsPaused => practiceStart.HasValue;
    public bool TelescopeActive => telescopeStart.HasValue;
    internal double? TelescopeStarted => telescopeStart;
    internal double? PracticeStarted => practiceStart;
    internal void Restore(MapRecording map, double? telescope, double? practice)
    {
        Current = map; telescopeStart = telescope; practiceStart = practice;
    }
    public void CloseExclusion(double time)
    {
        if (telescopeStart is { } start && time > start) run.ExcludedIntervals.Add(new(start, time));
        telescopeStart = null;
    }
    public void CloseAllExclusions(double time)
    {
        CloseExclusion(time);
        if (practiceStart is { } start && time > start) run.ExcludedIntervals.Add(new(start, time, "speedrun-state"));
        practiceStart = null;
    }
    public ClipRequest? Apply(GameEvent evt, double time)
    {
        if (evt.Kind == GameEventKind.MapStart) {
            if (Current?.Key == evt.Map.Key && !Current.Exited) return null;
            CloseAllExclusions(time);
            if (Current != null) Current.Exited = true;
            Current = new MapRecording { Key = evt.Map.Key, Sid = evt.Map.Sid, Name = evt.Map.Name, IsLobby = evt.Map.IsLobby, Partial = evt.Map.Partial,
                RouteId = evt.Map.RouteId, SaveSlot = evt.Map.SaveSlot, Room = evt.Map.Room, UsesRespawnPositionJoin = useRespawnPositionJoin };
            run.Maps.Add(Current);
            StartAttempt(time, evt.Map);
            Current.ResumePoints.Add(new(evt.Map.Spawn, null, time, [], run.Id));
            return null;
        }
        var map = Current;
        if (map == null || map.Key != evt.Map.Key || map.Completed || map.Exited) return null;
        map.Room = evt.Map.Room ?? map.Room;
        var attempt = map.Attempts.LastOrDefault();
        if (JudgmentsPaused && evt.Kind is GameEventKind.Checkpoint or GameEventKind.Collectible or GameEventKind.ManualCheckpoint or GameEventKind.PositionSample or GameEventKind.Advance)
            return null;
        switch (evt.Kind) {
            case GameEventKind.JudgmentsPause:
                if (JudgmentsPaused) return null;
                var beforePractice = FlushPending(time);
                practiceStart = time;
                return beforePractice;
            case GameEventKind.JudgmentsResume:
                if (practiceStart is { } start && time > start) run.ExcludedIntervals.Add(new(start, time, "speedrun-state"));
                practiceStart = null;
                return null;
            case GameEventKind.TelescopeStart:
                telescopeStart ??= time;
                return null;
            case GameEventKind.TelescopeEnd:
                CloseExclusion(time);
                return null;
            case GameEventKind.Death:
                // Event ordering uses the death time; visual trimming uses the
                // last confirmed live update when the adapter supplied one.
                if (evt.LastAliveTime is { } aliveTime && aliveTime <= time && time - aliveTime <= .1)
                    time = Math.Max(attempt?.ConfirmedEnd ?? attempt?.Start ?? 0, aliveTime);
                CloseExclusion(time);
                if (attempt?.Clip is { } dying) dying.DeathLimit = time;
                if (useRespawnPositionJoin) {
                    if (attempt?.Clip?.PositionJoin is { } join) {
                        join.DeathTime = time;
                        join.SearchEnd = Math.Max(join.JudgmentTime, time - deathGuardSeconds);
                        join.Pending = true; join.Outcome = "awaiting_respawn";
                        attempt.PendingPositions.RemoveAll(p => p.Time < join.JudgmentTime || p.Time > join.SearchEnd);
                        join.Samples = attempt.PendingPositions;
                        attempt.PendingPositions = [];
                        join.SampleCount = join.Samples.Count;
                    }
                    if (attempt != null) { attempt.Alive = false; attempt.PendingPositions.Clear(); }
                    return null;
                }
                var beforeDeath = FlushPending(time - deathGuardSeconds);
                if (attempt != null) attempt.Alive = false;
                return beforeDeath;
            case GameEventKind.Respawn:
                // Player.Added also occurs on non-death room loads. Ignore those.
                if (attempt == null || !attempt.Alive) {
                    if (attempt?.Clip is { } pendingClip) PositionJoinResolver.Resolve(pendingClip, PositionJoinResolver.RespawnTarget(evt.Map, evt.Position));
                    if (!JudgmentsPaused && attempt != null && (attempt.CheckpointIdentity ?? attempt.LastCheckpoint) != CheckpointIdentity(evt.Map)) map.Partial = true;
                    StartAttempt(time, evt.Map);
                }
                break;
            case GameEventKind.Abandon:
                CloseAllExclusions(time); FlushPending(time);
                map.Abandoned = map.Exited = true;
                map.Interruption = "restart";
                if (attempt != null) attempt.Alive = false;
                return null;
            case GameEventKind.MapExit:
            case GameEventKind.Suspend:
            case GameEventKind.DebugSuspend:
                var practiceSuspended = JudgmentsPaused;
                // Persist the same bounded tail/candidates as a real death.
                // An already dead life keeps its original death/search window.
                var suspended = suspendAsDeath && attempt is { Alive: true }
                    ? Apply(evt with { Kind = GameEventKind.Death }, time) : null;
                CloseAllExclusions(time);
                map.Suspended = map.Exited = true;
                map.DebugSuspended = evt.Kind == GameEventKind.DebugSuspend;
                map.ResumeSpawn = attempt?.LastCheckpoint ?? evt.Map.Spawn;
                map.Interruption = evt.Kind == GameEventKind.DebugSuspend ? "debug" : evt.Kind == GameEventKind.Suspend ? "save" : "return";
                if (suspendAsDeath) return suspended;
                if (attempt != null && attempt.Alive && !practiceSuspended) {
                    attempt.PendingEnd = null;
                    attempt.Alive = false;
                    attempt.PendingPositions.Clear();
                    PositionJoinResolver.Seal(attempt.Clip, "suspended");
                    return Snapshot(map, attempt, time, false);
                }
                if (practiceSuspended && attempt != null) {
                    attempt.Alive = false; attempt.PendingEnd = null; attempt.PendingPositions.Clear();
                    PositionJoinResolver.Seal(attempt.Clip, "practice_suspended");
                }
                break;
            case GameEventKind.Checkpoint:
                if (attempt == null || !attempt.Alive || (attempt.CheckpointIdentity ?? attempt.LastCheckpoint) == CheckpointIdentity(evt.Map)) break;
                attempt.LastCheckpoint = evt.Map.Spawn;
                attempt.CheckpointIdentity = CheckpointIdentity(evt.Map);
                var checkpoint = Judgment(map, attempt, time, evt.Position);
                map.ResumePoints.Add(new(evt.Map.Spawn, attempt.Clip?.Id, attempt.Clip?.RequestedEnd ?? time, map.Collected.ToList(), run.Id));
                if (!useRespawnPositionJoin && (evt.Map.RespawnPosition != null || evt.Map.RespawnPointId != null)) {
                    attempt.Approach = new() { UpdatedAt = time, Target = PositionJoinResolver.RespawnTarget(evt.Map, null) };
                    attempt.PendingEnd = null;
                    ObserveApproach(attempt, time, evt.Position);
                }
                return checkpoint;
            case GameEventKind.Collectible:
                if (attempt == null || !attempt.Alive || string.IsNullOrEmpty(evt.CollectibleId) || !map.Collected.Add(evt.CollectibleId)) break;
                return Judgment(map, attempt, time, evt.Position);
            case GameEventKind.ManualCheckpoint:
                // A manual progress point has checkpoint timing semantics but
                // does not change the game's actual respawn destination.
                if (attempt == null || !attempt.Alive) break;
                return Judgment(map, attempt, time, evt.Position);
            case GameEventKind.PositionSample:
                if (!TelescopeActive && !useRespawnPositionJoin && attempt is { Alive: true }) {
                    ObserveApproach(attempt, time, evt.Position);
                    if (attempt.PendingEnd is { } due && time >= due) return FlushPending(due);
                }
                if (!TelescopeActive && useRespawnPositionJoin && attempt is { Alive: true, Clip.PositionJoin: { } plan } &&
                    time >= plan.JudgmentTime && PositionJoinResolver.Valid(evt.Position)) {
                    if (attempt.PendingPositions.Count == 0 || attempt.PendingPositions[^1].Position != evt.Position)
                        attempt.PendingPositions.Add(new(time, evt.Position!));
                }
                break;
            case GameEventKind.Advance:
                if (attempt?.PendingEnd is { } end && time >= end) return FlushPending(end);
                break;
            case GameEventKind.Complete:
            case GameEventKind.FinishRecording:
                var practiceFinished = JudgmentsPaused;
                CloseAllExclusions(time);
                map.Completed = true;
                map.UserFinished = evt.Kind == GameEventKind.FinishRecording;
                if (practiceFinished || attempt is not { Alive: true }) {
                    map.IncompleteEnding = true;
                    map.Partial = true;
                }
                if (practiceFinished) {
                    map.Partial = true;
                    if (attempt != null) attempt.Alive = false;
                    PositionJoinResolver.Seal(attempt?.Clip, "practice_ended");
                    return null;
                }
                if (attempt != null && attempt.Alive) {
                    attempt.PendingEnd = null;
                    attempt.PendingPositions.Clear();
                    PositionJoinResolver.Seal(attempt.Clip, "completed");
                    var result = Snapshot(map, attempt, time, false);
                    attempt.Alive = false;
                    return result;
                }
                if (attempt?.Clip is { } unresolved) PositionJoinResolver.Seal(unresolved, "ended_before_respawn");
                break;
            case GameEventKind.CompletionPending:
                if (JudgmentsPaused) return null;
                map.GameplayEnd = time;
                // Persist the actual completion point now; the later Complete
                // event will extend this same life to the visible ending.
                CloseExclusion(time);
                if (attempt is { Alive: true }) {
                    attempt.PendingEnd = null;
                    attempt.PendingPositions.Clear();
                    PositionJoinResolver.Seal(attempt.Clip, "completing");
                    return Snapshot(map, attempt, time, false);
                }
                break;
        }
        return null;
    }
    private ClipRequest? Judgment(MapRecording map, Attempt attempt, double time, PlayerPosition? position)
    {
        var request = Snapshot(map, attempt, time, false);
        attempt.ConfirmedEnd = time;
        attempt.Approach = null;
        if (request != null) request.Clip.IncludeEndFrame = run.IncludeJudgmentFrames;
        if (useRespawnPositionJoin) {
            attempt.PendingEnd = null;
            if (request != null) {
                request.Clip.PositionJoin = new PositionJoin { JudgmentTime = time };
                attempt.PendingPositions.Clear();
                if (PositionJoinResolver.Valid(position)) attempt.PendingPositions.Add(new(time, position!));
            }
            return request;
        }
        if (postRollSeconds <= 0) return request;
        // Persist the confirmed point immediately for recovery, but let ordered
        // game events bound the extra footage before submitting an export.
        attempt.PendingEnd = time + postRollSeconds;
        return null;
    }
    public ClipRequest? FlushPending(double limit)
    {
        var map = Current;
        var attempt = map?.Attempts.LastOrDefault();
        if (map == null || attempt?.Clip == null) return null;
        var pending = attempt.PendingEnd ?? (attempt.Approach is { ReachedAt: null } approach ? approach.UpdatedAt + 2 : (double?)null);
        if (pending == null) return null;
        attempt.PendingEnd = null;
        attempt.Approach = null;
        var request = Snapshot(map, attempt, Math.Max(attempt.ConfirmedEnd ?? attempt.Clip.RequestedEnd, Math.Min(pending.Value, limit)), false);
        if (request != null) request.Clip.IncludeEndFrame = run.IncludeJudgmentFrames;
        return request;
    }
    private static void ObserveApproach(Attempt attempt, double time, PlayerPosition? position)
    {
        if (attempt.Approach is not { ReachedAt: null, Target: { } target } approach || !PositionJoinResolver.Valid(position) ||
            !PositionJoinResolver.Valid(target) || position!.Room != target.Room) return;
        var dx = position.X - target.X; var dy = position.Y - target.Y;
        if (dx * dx + dy * dy > 2500) return;
        approach.ReachedAt = time; attempt.PendingEnd = time + 1;
    }
    private static string CheckpointIdentity(MapInfo map) => map.RespawnPointId ?? map.Spawn;
    private void StartAttempt(double time, MapInfo map)
    {
        if (Current!.Attempts.LastOrDefault() is { Alive: false, Clip: null }) {
            Current.Attempts.RemoveAt(Current.Attempts.Count - 1); Current.FailedAttempts++;
        }
        Current.Attempts.Add(new Attempt { Start = time, Spawn = map.Spawn, LastCheckpoint = map.Spawn, CheckpointIdentity = CheckpointIdentity(map) });
    }
    private ClipRequest? Snapshot(MapRecording map, Attempt attempt, double end, bool manual)
    {
        if (end <= attempt.Start + (useRespawnPositionJoin ? 0.000001 : 0.015)) return null;
        var clip = attempt.Clip ??= new SavedClip { Start = attempt.Start, SourceRunId = run.Id, MapSessionId = map.Id };
        clip.IncludeEndFrame = false;
        clip.RequestedEnd = Math.Max(clip.RequestedEnd, end);
        clip.Revision++;
        return new ClipRequest(map, clip, clip.Start, clip.RequestedEnd, clip.Revision);
    }
}
