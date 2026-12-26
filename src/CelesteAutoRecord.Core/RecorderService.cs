using System.Threading.Channels;
using System.Diagnostics;

namespace CelesteAutoRecord.Core;

public sealed class RecorderService : IAsyncDisposable
{
    private sealed class Context(RecorderConfig config, RunManifest run, IObsClient obs)
    {
        public readonly object Gate = new();
        public readonly RecorderConfig Config = config;
        public readonly RunManifest Run = run;
        public readonly IObsClient Obs = obs;
        public readonly SegmentLedger Ledger = new(run, config.PostRollSeconds, config.DeathGuardMs / 1000.0, config.UseRespawnPositionJoin, config.SuspendAsDeath);
        public readonly RoomCheckpointGate RoomCheckpoints = new(config.IgnoreQuickRoomReturns);
        public readonly MediaExporter Media = new(config);
        public double TimeOffset;
        public bool OwnsRecording;
        public bool Stopped;
        public double LastClockSample;
        public readonly RecoveryJournal Journal = new();
        public FileStream? RecordingLock;
        public readonly List<MapRecording> WaitingForSeal = [];
        public (string Sid, int Slot, int Count, SavedClip? Intro)? Golden;
        public MapInfo? LastMap;
        public double LastGameTime;
    }
    private sealed record ContinuationDecision(string Id, Context Context, MapRecording Map, MapInfo Entry, IReadOnlyList<ContinuationCandidate> Candidates);
    public sealed record ContinuationChoice(string Id, string MapName, IReadOnlyList<ContinuationCandidate> Candidates);
    private readonly ContinuationCatalog continuations = new();
    private readonly List<ContinuationDecision> decisions = [];
    private IReadOnlyList<ContinuationChoice> choices = Array.Empty<ContinuationChoice>();
    public IReadOnlyList<ContinuationChoice> ContinuationChoices => Volatile.Read(ref choices);
    public string? RouteFor(string key) => current?.Ledger.Current is { } map && map.Key == key ? map.RouteId : null;
    private void PublishChoices() => Volatile.Write(ref choices, decisions.Select(d => new ContinuationChoice(d.Id, d.Map.Name, d.Candidates)).ToArray());
    private void AddChoice(Context ctx, MapRecording map, MapInfo entry, IReadOnlyList<ContinuationCandidate> candidates)
    {
        var existing = decisions.FindIndex(d => d.Context.Run.Id == ctx.Run.Id && d.Map.Id == map.Id);
        if (existing >= 0) {
            decisions[existing] = decisions[existing] with { Candidates = candidates };
            PublishChoices();
            return;
        }
        map.PendingContinuationEntry = entry; map.Partial = true;
        decisions.Add(new(Guid.NewGuid().ToString("N"), ctx, map, entry, candidates));
        PublishChoices(); Notify("resume_choice", error: true);
    }
    public void ChooseContinuation(string decisionId, string? runId, string? mapId) => Post(async () => {
        var decision = decisions.SingleOrDefault(d => d.Id == decisionId);
        if (decision == null) return;
        if (decision.Context != current && !decision.Context.Run.RecordingStopped)
            await ContinuationCatalog.PrepareAsync(decision.Context.Run, decision.Map, decision.Context.Config, shutdown.Token, true);
        // A sibling map in this same recording may already have been exported by a worker.
        using var guard = decision.Context.Run.RecordingStopped
            ? new FileStream(Path.Combine(decision.Context.Run.OutputDirectory, ".autorecord", "processing.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None) : null;
        if (guard != null) {
            var updated = IntervalSources.LoadRun(decision.Context.Run.OutputDirectory, decision.Context.Run.Id);
            var selected = updated.Maps.Single(m => m.Id == decision.Map.Id && m.PendingContinuationEntry != null);
            decision = decision with { Context = new Context(decision.Context.Config, updated, new DormantObs()), Map = selected };
        }
        if (runId != null) {
            var candidate = decision.Candidates.Single(c => c.RunId == runId && c.MapId == mapId);
            await ImportContinuationAsync(decision.Context, decision.Map, decision.Entry, candidate);
        } else {
            decision.Map.SeparateRecording = true;
            decision.Map.RouteId = Guid.NewGuid().ToString("N");
        }
        decision.Map.PendingContinuationEntry = null;
        Save(decision.Context);
        decisions.RemoveAll(d => d.Id == decision.Id); PublishChoices();
        guard?.Dispose();
        if (decision.Map.Completed && decision.Context.Run.RecordingStopped) QueueComplete(decision.Context, decision.Map);
    });
    private async Task ImportContinuationAsync(Context ctx, MapRecording map, MapInfo entry, ContinuationCandidate candidate)
    {
        await ContinuationStore.ImportAsync(ctx.Run, map, entry, shutdown.Token, ctx.Config,
            PositionJoinResolver.RespawnTarget(entry, null), candidate);
        Notify(entry.DebugResumeFrom != null ? "debug_resumed" : candidate.Rollback ? "resume_rollback" : "resumed", map.PrefixClips.Sum(c => c.RequestedEnd - c.Start));
    }
    private readonly Func<RecorderConfig> getConfig;
    private readonly Func<IObsClient> createObs;
    private readonly ICaptureCalibrationDisplay? calibrationDisplay;
    private readonly Channel<Func<Task>> commands = Channel.CreateUnbounded<Func<Task>>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Action<string, RecorderConfig> launchProcessing;
    private readonly Dictionary<string, double> processingJobs = new();
    private readonly Dictionary<string, ProcessingStatus> lastProcessingStatus = new();
    private ProcessingView? processing;
    private readonly CancellationTokenSource shutdown = new();
    private readonly Task commandTask, monitorTask;
    private Context? current;
    private CaptureLocation location = CaptureLocation.OutsideMap;
    private readonly HashSet<string> closedMaps = [];
    private RecorderStatus status = new(false, false, "idle");
    private bool armed, disposed;
    private volatile bool stopRequested;
    private int pendingJobs, monitorQueued;
    private int respawnDelayMs;
    private int completionBufferMs = 5000;
    private double telescopeCameraTolerancePixels = 2;
    private bool removeTelescopeSegments;
    public RecorderStatus Status => Volatile.Read(ref status) with { PendingJobs = Volatile.Read(ref pendingJobs), Processing = Volatile.Read(ref processing) };
    public double PostRollSeconds => current?.Config.PostRollSeconds ?? 1;
    public bool UsesRespawnPositionJoin => current?.Config.UseRespawnPositionJoin == true;
    public int RespawnDelayMs => Volatile.Read(ref respawnDelayMs);
    public int CompletionBufferMs => Volatile.Read(ref completionBufferMs);
    public double TelescopeCameraTolerancePixels => Volatile.Read(ref telescopeCameraTolerancePixels);
    public bool RemovesTelescopeSegments => Volatile.Read(ref removeTelescopeSegments);
    public event Action<Notice>? Notification;
    public RecorderService(Func<RecorderConfig> getConfig, Func<IObsClient>? createObs = null, Action<string, RecorderConfig>? launchProcessing = null,
        ICaptureCalibrationDisplay? calibrationDisplay = null)
    {
        this.getConfig = getConfig;
        this.createObs = createObs ?? (() => new ObsClient());
        this.calibrationDisplay = calibrationDisplay;
        this.launchProcessing = launchProcessing ?? ((path, config) => BackgroundProcessing.Launch(path,
            config.BackgroundToolsDirectory ?? throw new InvalidOperationException("Background tools directory is not configured.")));
        commandTask = Task.Run(CommandLoopAsync);
        monitorTask = Task.Run(MonitorAsync);
    }
    public void Toggle(MapInfo? map = null, double? timestamp = null) => Post(async () => {
        if (current != null) { Notify("recording_protected"); return; }
        if (armed) { armed = false; if (current != null) await CloseAsync(current); SetState(false, "idle"); Notify("stopped"); }
        else {
            stopRequested = false; armed = true;
            if (map != null) location = map.IsLobby ? CaptureLocation.LobbyMap : CaptureLocation.GameplayMap;
            if (CanCapture(getConfig())) await StartAsync(map, timestamp ?? RecordClock.Now, true);
            else { SetState(false, "waiting"); Notify("armed"); }
        }
    });
    private bool CanCapture(RecorderConfig config) => location == CaptureLocation.GameplayMap || config.RecordMenusAndLobbies;
    public void SetLocation(CaptureLocation next) => Post(async () => {
        location = next;
        var config = getConfig();
        if (current != null && !CanCapture(config)) {
            // OnExit normally seals the map first. This protects scene changes
            // from mods that bypass the regular exit event as well.
            if (current.Ledger.Current is { Completed: false, Exited: false } interrupted && current.LastMap is { } last) {
                closedMaps.Add(interrupted.Key);
                current.Ledger.Apply(new(GameEventKind.Suspend, last, current.LastGameTime), current.LastGameTime);
                interrupted.Interruption = "return";
            }
            await CloseAsync(current);
        }
        if (armed && !stopRequested && current == null && CanCapture(config)) await StartAsync(null, RecordClock.Now, true);
        else if (current == null) SetState(false, armed ? "waiting" : "idle");
    });
    public void Submit(GameEvent evt) => Post(async () => {
        if (current is not { } ctx) { await HandleGameAsync(evt); return; }
        if (ctx.Ledger.Current == null || ctx.Ledger.Current.Key == evt.Map.Key) {
            ctx.LastMap = evt.Map;
            if (evt.Kind is GameEventKind.MapStart or GameEventKind.Checkpoint or GameEventKind.Collectible or
                GameEventKind.ManualCheckpoint or GameEventKind.PositionSample or GameEventKind.Respawn or GameEventKind.Death or
                GameEventKind.JudgmentsPause or GameEventKind.TelescopeStart)
                ctx.LastGameTime = Math.Max(ctx.LastGameTime, Math.Max(0, (evt.LastAliveTime ?? evt.Timestamp) + ctx.TimeOffset + ctx.Config.EffectiveCaptureOffsetMs / 1000.0));
        }
        var acceptedEvents = ctx.RoomCheckpoints.Push(evt);
        ctx.Run.SuppressedRoomCheckpoints = ctx.RoomCheckpoints.Suppressed;
        foreach (var accepted in acceptedEvents) await HandleGameAsync(accepted);
        ctx.Journal.Write(ctx.Run, ctx.Ledger, ctx.LastMap, ctx.LastGameTime, ctx.RoomCheckpoints.PendingEvents,
            ctx.TimeOffset + ctx.Config.EffectiveCaptureOffsetMs / 1000.0, ctx.RoomCheckpoints.HasPending && evt.Kind == GameEventKind.Checkpoint);
    });
    public void FinishUnmappedRecording() => Post(async () => {
        if (current == null || current.Ledger.Current is { Completed: false, Exited: false, IsLobby: false }) { Notify("finish_unavailable", error: true); return; }
        armed = false; stopRequested = true;
        await CloseAsync(current); Notify("stopped");
    });
    public void CleanMaterials() => Post(async () => {
        if (current != null) { Notify("cleanup_busy", error: true); return; }
        try {
            var result = await MaterialCleanup.ClearAsync(getConfig());
            Notify(result.RetainedRuns > 0 ? "cleanup_partial" : "cleanup_done", detail:
                $"{result.Files} / {result.Bytes / 1048576.0:F1} MB" + (result.RetainedRuns > 0 ? $" / {result.RetainedRuns}" : ""));
        } catch (CleanupBlockedException ex) { Notify("cleanup_" + ex.Reason, error: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException) {
            Notify("cleanup_unsafe", detail: ex.Message, error: true);
        }
    });
    public void Stop() {
        stopRequested = true;
        Post(async () => { armed = false; if (current != null) await CloseAsync(current); SetState(false, "idle"); });
    }
    public Task StopAndWaitAsync()
    {
        if (disposed) return Task.CompletedTask;
        stopRequested = true;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(async () => {
            try { armed = false; if (current != null) await CloseAsync(current); SetState(false, "idle"); completion.TrySetResult(); }
            catch (Exception ex) { completion.TrySetException(ex); throw; }
        });
        return completion.Task;
    }
    public void Diagnose() => Post(async () => {
        if (current != null) { Notify("healthy"); return; }
        var config = getConfig();
        await new MediaExporter(config).CheckToolsAsync(shutdown.Token);
        await using var obs = createObs();
        await obs.ConnectAsync(config, shutdown.Token);
        await CheckVersionAsync(obs);
        Notify("healthy");
    });
    private void Post(Func<Task> action) { if (!disposed) commands.Writer.TryWrite(action); }
    private void Notify(string key, double seconds = 0, string detail = "", bool error = false) => Notification?.Invoke(new Notice(key, seconds, detail, error));
    private void SetState(bool recording, string state) => Volatile.Write(ref status, new RecorderStatus(armed, recording, state));
    private static void Save(Context ctx)
    {
        ctx.Run.ManifestRevision++;
        JsonFiles.SaveDurable(Path.Combine(ctx.Run.Directory, "session.json"), ctx.Run);
        ctx.Journal.Write(ctx.Run, ctx.Ledger, ctx.LastMap, ctx.LastGameTime, ctx.RoomCheckpoints.PendingEvents,
            ctx.TimeOffset + ctx.Config.EffectiveCaptureOffsetMs / 1000.0, true);
    }
    private async Task CommandLoopAsync()
    {
        await foreach (var command in commands.Reader.ReadAllAsync()) {
            try { await command(); }
            catch (Exception ex) {
                if (current == null) { armed = false; SetState(false, "error"); }
                Notify("error", detail: ex.Message, error: true);
            }
        }
    }
    public void ResumeProcessing(bool retryFailed = false) => Post(() => {
        var config = getConfig();
        if (retryFailed && current is { } live) {
            foreach (var pending in decisions.Where(d => d.Context == live).ToArray())
                AddChoice(live, pending.Map, pending.Entry, continuations.Find(live.Run.OutputDirectory, live.Run.Id,
                    pending.Entry, pending.Map.UsesRespawnPositionJoin));
        }
        RestorePendingWork(config);
        foreach (var path in BackgroundProcessing.FindJobs(config.OutputDirectory)) {
            var state = BackgroundProcessing.ReadStatus(path);
            if (state?.State == "completed" || state?.State == "failed" && !retryFailed || processingJobs.ContainsKey(path)) continue;
            try { if (!BackgroundProcessing.IsRunning(state)) launchProcessing(path, config); }
            catch (Exception ex) { Notify("export_failed", detail: ex.Message, error: true); continue; }
            processingJobs[path] = RecordClock.Now;
        }
        PollProcessing();
        return Task.CompletedTask;
    });
    private sealed class DormantObs : IObsClient
    {
        public event Action<Exception>? Disconnected { add { } remove { } }
        public Task ConnectAsync(RecorderConfig config, CancellationToken token) => throw new InvalidOperationException("Closed project has no OBS connection.");
        public Task<System.Text.Json.JsonElement> RequestAsync(string type, object? data = null, CancellationToken token = default) => throw new InvalidOperationException("Closed project has no OBS connection.");
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
    private void RestorePendingWork(RecorderConfig config)
    {
        var root = Path.Combine(config.OutputDirectory, ".autorecord");
        if (!Directory.Exists(root)) return;
        foreach (var folder in Directory.EnumerateDirectories(root, "*", new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true })) {
            var id = Path.GetFileName(folder);
            if (!Guid.TryParseExact(id, "N", out _)) continue;
            try {
                var run = ContinuationCatalog.ReadRun(config.OutputDirectory, id);
                if (run.Id == current?.Run.Id || RecoveryJournal.Active(run)) continue;
                foreach (var map in run.Maps.Where(m => m.PendingContinuationEntry != null && !m.Abandoned)) {
                    var candidates = continuations.Find(config.OutputDirectory, run.Id, map.PendingContinuationEntry!, map.UsesRespawnPositionJoin);
                    AddChoice(new Context(config, run, new DormantObs()), map, map.PendingContinuationEntry!, candidates);
                }
                if (!run.RecordingStopped || run.Schema != 2 ||
                    !File.Exists(Path.Combine(run.Directory, "session.json"))) continue;
                foreach (var map in run.Maps.Where(m => m.Completed && !m.Abandoned && m.PendingContinuationEntry == null &&
                    m.FinalPath == null && m.ExportedTo == null && m.HasLocalFootage(run.Id) && Guid.TryParseExact(m.Id, "N", out _))) {
                    var path = Path.Combine(run.Directory, "jobs", map.Id, "job.json");
                    if (File.Exists(path) || File.Exists(BackgroundProcessing.StatusPath(path)) ||
                        run.RawFiles.Count == 0) continue;
                    // A crash after closing OBS can leave no job. Recover without inheriting a later deletion preference.
                    var primary = IntervalSources.LoadRun(config.OutputDirectory, run.Id);
                    if (primary.ManifestRevision == run.ManifestRevision)
                        BackgroundProcessing.Prepare(run, map, config, keepSources: true);
                }
            } catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException or UnauthorizedAccessException) {
                Notify("error", detail: ex.Message, error: true);
            }
        }
    }
    private void PollProcessing()
    {
        foreach (var pair in processingJobs.ToArray()) {
            var state = BackgroundProcessing.ReadStatus(pair.Key);
            if (state != null) lastProcessingStatus[pair.Key] = state;
            else state = lastProcessingStatus.GetValueOrDefault(pair.Key);
            if (state?.State == "completed") {
                Notify(state.Partial ? "completed_partial" : state.UserFinished ? "completed_user" : "completed", state.FinalSeconds, state.FinalPath ?? "");
                if (state.CleanupWarning.Length > 0) Notify("cleanup_deferred", detail: state.CleanupWarning);
                processingJobs.Remove(pair.Key);
            } else if (state?.State == "failed") {
                Notify(state.Error.StartsWith("No frames left from recording ", StringComparison.Ordinal) ? "source_filtered" : "export_failed",
                    detail: state.Error, error: true); processingJobs.Remove(pair.Key);
            } else if (RecordClock.Now - pair.Value > 15 && !BackgroundProcessing.IsRunning(state)) {
                Notify("export_failed", detail: "Background processor exited. Use Retry video processing in mod settings. Raw videos retained.", error: true);
                processingJobs.Remove(pair.Key);
            }
        }
        foreach (var path in lastProcessingStatus.Keys.Where(p => !processingJobs.ContainsKey(p)).ToArray()) lastProcessingStatus.Remove(path);
        Volatile.Write(ref processing, ProcessingViews.Create(lastProcessingStatus.Values, processingJobs.Count, DateTimeOffset.UtcNow));
        Volatile.Write(ref pendingJobs, processingJobs.Count);
    }
    private void QueueComplete(Context ctx, MapRecording map)
    {
        if (map.PendingContinuationEntry != null) { Notify("resume_choice", error: true); return; }
        if (!map.HasLocalFootage(ctx.Run.Id)) {
            Notify(map.PrefixClips.Count > 0 ? "no_current_footage" : "no_footage", error: true);
            return;
        }
        Notify("merging");
        var path = BackgroundProcessing.Prepare(ctx.Run, map, ctx.Config);
        launchProcessing(path, ctx.Config);
        processingJobs[path] = RecordClock.Now;
        PollProcessing();
    }
    private async Task CheckVersionAsync(IObsClient obs)
    {
        var version = await obs.RequestAsync("GetVersion", token: shutdown.Token);
        var requests = version.GetProperty("availableRequests").EnumerateArray().Select(v => v.GetString()).ToHashSet();
        foreach (var required in new[] { "GetRecordStatus", "GetRecordDirectory", "SetRecordDirectory", "StartRecord", "StopRecord" })
            if (!requests.Contains(required)) throw new InvalidOperationException("OBS WebSocket 5 is missing " + required + ". Update OBS Studio.");
    }
    private async Task StartAsync(MapInfo? map, double timestamp, bool announce)
    {
        SetState(false, "connecting");
        if (announce) Notify("connecting");
        var config = getConfig();
        config.Validate();
        Volatile.Write(ref respawnDelayMs, config.RespawnDelayMs);
        Volatile.Write(ref completionBufferMs, config.CompletionBufferMs);
        Volatile.Write(ref telescopeCameraTolerancePixels, config.TelescopeCameraTolerancePixels);
        Volatile.Write(ref removeTelescopeSegments, config.RemoveTelescopeSegments);
        var obs = createObs();
        Context? ctx = null;
        try {
            if (announce) await new MediaExporter(config).CheckToolsAsync(shutdown.Token);
            await obs.ConnectAsync(config, shutdown.Token);
            await CheckVersionAsync(obs);
            var before = await obs.RequestAsync("GetRecordStatus", token: shutdown.Token);
            if (before.GetProperty("outputActive").GetBoolean()) throw new InvalidOperationException("OBS is already recording. Finish that recording first.");
            if (config.TimingMode == "Automatic" && calibrationDisplay == null)
                throw new InvalidOperationException("Automatic timing requires the in-game calibration display. Select Manual timing for captures without the game adapter.");
            var run = new RunManifest { OutputDirectory = Path.GetFullPath(config.OutputDirectory), CaptureOffsetMs = config.EffectiveCaptureOffsetMs,
                IncludeJudgmentFrames = true, ClockTailStatus = config.TimingMode == "Automatic" ? "picture_pending" : config.SyncObsClock ? "pending" : "disabled" };
            run.Directory = IntervalSources.RunDirectory(run.OutputDirectory, run.Id);
            var raw = Path.Combine(run.Directory, "raw");
            Directory.CreateDirectory(raw);
            MediaExporter.EnsureOwned(run.Directory, Path.Combine(raw, "probe"));
            ctx = new Context(config, run, obs);
            run.RecordingProcessId = Environment.ProcessId;
            run.RecordingProcessStarted = Process.GetCurrentProcess().StartTime.ToUniversalTime();
            run.RecordingPostRollSeconds = config.PostRollSeconds;
            run.RecordingDeathGuardSeconds = config.DeathGuardMs / 1000.0;
            ctx.RecordingLock = RecoveryJournal.TryLock(run) ?? throw new IOException("Recording project is already active.");
            run.OriginalObsDirectory = (await obs.RequestAsync("GetRecordDirectory", token: shutdown.Token)).GetProperty("recordDirectory").GetString()!;
            Save(ctx);
            if (config.TimingMode == "Automatic") {
                SetState(false, "calibrating"); Notify("calibrating");
                calibrationDisplay!.Begin();
                for (int i = 0; calibrationDisplay.Snapshot().Count < 2; i++) {
                    if (i >= 100 || stopRequested) throw new IOException("Calibration overlay could not render. Return to a normal map or overworld and try again.");
                    await Task.Delay(50, shutdown.Token);
                }
            }
            await obs.RequestAsync("SetRecordDirectory", new { recordDirectory = raw }, shutdown.Token);
            await obs.RequestAsync("StartRecord", token: shutdown.Token);
            ctx.OwnsRecording = true;
            for (int i = 0; ; i++) {
                var start = RecordClock.Now;
                var state = await obs.RequestAsync("GetRecordStatus", token: shutdown.Token);
                var end = RecordClock.Now;
                if (state.GetProperty("outputActive").GetBoolean() && state.GetProperty("outputDuration").GetDouble() > 0) {
                    ctx.TimeOffset = state.GetProperty("outputDuration").GetDouble() / 1000 - (start + end) / 2;
                    ctx.Run.ClockSamples.Add(new((start + end) / 2, state.GetProperty("outputDuration").GetDouble() / 1000, end - start));
                    break;
                }
                if (i >= 50) throw new IOException("OBS failed to start recording.");
                await Task.Delay(100, shutdown.Token);
            }
            if (config.SyncObsClock) {
                for (int sample = 0; sample < 4; sample++) {
                    var sampleStarted = RecordClock.Now;
                    var clock = await obs.RequestAsync("GetRecordStatus", token: shutdown.Token);
                    var after = RecordClock.Now;
                    ctx.Run.ClockSamples.Add(new((sampleStarted + after) / 2, clock.GetProperty("outputDuration").GetDouble() / 1000, after - sampleStarted));
                }
                ctx.TimeOffset = ObsClock.EstimateOrDefault(ctx.Run.ClockSamples, ctx.TimeOffset);
            }
            if (config.TimingMode == "Automatic") {
                if (config.CalibrateAudio) calibrationDisplay!.RequestAudioCue();
                await Task.Delay(2000, shutdown.Token);
                if (stopRequested) throw new OperationCanceledException("Calibration cancelled.");
                run.PictureCalibration = new() { RecordingOffset = ctx.TimeOffset, Observations = calibrationDisplay!.Snapshot().ToList(),
                    AudioCueStart = config.CalibrateAudio ? calibrationDisplay.AudioCueStart : null,
                    AudioSyncError = config.CalibrateAudio && calibrationDisplay.AudioCueStart == null ? "Audio cue unavailable." : "",
                    HeaderEnd = RecordClock.Now + ctx.TimeOffset };
                if (run.PictureCalibration.Observations.Count < 12) throw new IOException("Calibration overlay produced too few frames.");
                calibrationDisplay.HideMarker();
                for (int i = 0; calibrationDisplay.CleanFrameTime == null; i++) {
                    if (i >= 100 || stopRequested) throw new IOException("Calibration could not observe a clean game frame.");
                    await Task.Delay(50, shutdown.Token);
                }
                run.PictureCalibration.HeaderEnd = calibrationDisplay.CleanFrameTime!.Value + ctx.TimeOffset;
            }
            ctx.LastClockSample = RecordClock.Now;
            run.RawFiles = IntervalSources.FindRawFiles(run);
            Save(ctx);
            current = ctx;
            var captured = ctx;
            obs.Disconnected += ex => Post(() => FaultAsync(captured, ex.Message));
            SetState(true, "recording");
            calibrationDisplay?.End();
            if (map != null) {
                await HandleGameAsync(new GameEvent(GameEventKind.MapStart, map with { Partial = true, RecordingStartedMidMap = true }, Math.Max(timestamp, RecordClock.Now)));
                Notify("partial");
            }
            if (announce) Notify("started");
        } catch {
            calibrationDisplay?.End();
            armed = false;
            if (ctx != null) {
                ctx.Run.HadError = true;
                if (ctx.OwnsRecording) {
                    try { await obs.RequestAsync("StopRecord"); await WaitStoppedAsync(obs); ctx.Run.RecordingStopped = true; } catch { }
                }
                ctx.Run.RawFiles = IntervalSources.FindRawFiles(ctx.Run);
                try { await obs.RequestAsync("SetRecordDirectory", new { recordDirectory = ctx.Run.OriginalObsDirectory }); } catch { }
                Save(ctx);
            }
            await obs.DisposeAsync();
            ctx?.RecordingLock?.Dispose();
            current = null;
            SetState(false, "error");
            throw;
        }
    }
    private async Task HandleGameAsync(GameEvent evt)
    {
        if (closedMaps.Contains(evt.Map.Key)) return;
        if (evt.Map.IsLobby && !getConfig().RecordMenusAndLobbies) return;
        var ctx = current;
        if (ctx == null && armed && !stopRequested && evt.Kind is GameEventKind.MapStart or GameEventKind.Respawn) {
            location = evt.Map.IsLobby ? CaptureLocation.LobbyMap : CaptureLocation.GameplayMap;
            await StartAsync(null, RecordClock.Now, true);
            ctx = current;
            evt = evt with { Timestamp = Math.Max(evt.Timestamp, RecordClock.Now) };
        }
        if (ctx == null) {
            if (evt.Kind == GameEventKind.MapStart) Notify("not_recording");
            return;
        }
        if (!ctx.Config.RemoveTelescopeSegments && evt.Kind is GameEventKind.TelescopeStart or GameEventKind.TelescopeEnd) return;
        if (ctx.Ledger.Current == null && evt.Kind == GameEventKind.Respawn) {
            evt = evt with { Kind = GameEventKind.MapStart, Map = evt.Map with { Partial = true, RecordingStartedMidMap = true } };
        }
        var rawTime = evt.Timestamp + ctx.TimeOffset + ctx.Config.EffectiveCaptureOffsetMs / 1000.0;
        if (evt.LastAliveTime is { } alive)
            evt = evt with { LastAliveTime = Math.Max(0, alive + ctx.TimeOffset + ctx.Config.EffectiveCaptureOffsetMs / 1000.0) };
        if (ctx.Run.PictureCalibration is { } calibration && rawTime < calibration.HeaderEnd) {
            if (evt.Kind is not (GameEventKind.MapStart or GameEventKind.Respawn)) return;
            rawTime = calibration.HeaderEnd;
            evt = evt with { Map = evt.Map with { Partial = true, RecordingStartedMidMap = true } };
        }
        var time = Math.Max(0, rawTime);
        ctx.LastMap = evt.Map;
        if (evt.Kind == GameEventKind.MapStart) ctx.LastGameTime = time;
        if (evt.Kind == GameEventKind.MapStart) ctx.RoomCheckpoints.Push(evt);
        if (evt.Kind != GameEventKind.MapStart && ctx.Ledger.Current is { } existing && (existing.Completed || existing.Exited)) return;
        if (evt.Kind == GameEventKind.MapStart && ctx.Ledger.Current?.Key == evt.Map.Key && !ctx.Ledger.Current.Exited) return;
        if (evt.Kind == GameEventKind.MapStart && rawTime < 0) evt = evt with { Map = evt.Map with { Partial = true, RecordingStartedMidMap = true } };
        if (evt.Kind == GameEventKind.PositionSample) {
            // Position telemetry is kept in memory, not a manifest rewrite per
            // frame. Death persists the candidates until stable respawn resolves.
            lock (ctx.Gate) {
                if (ctx.Ledger.Apply(evt, time) != null) Save(ctx);
            }
            return;
        }
        ClipRequest? update;
        MapRecording? map;
        bool manualApplied;
        SavedClip? resolvedJoin = null;
        lock (ctx.Gate) {
            var wasPartial = ctx.Ledger.Current?.Partial ?? false;
            var beforeRevision = ctx.Ledger.Current?.Attempts.LastOrDefault()?.Clip?.Revision ?? 0;
            var previousClip = ctx.Ledger.Current?.Attempts.LastOrDefault()?.Clip;
            var pendingJoin = previousClip?.PositionJoin?.Pending == true;
            update = ctx.Ledger.Apply(evt, time);
            map = ctx.Ledger.Current;
            if (map?.Key != evt.Map.Key) return;
            manualApplied = evt.Kind == GameEventKind.ManualCheckpoint && (map.Attempts.LastOrDefault()?.Clip?.Revision ?? 0) > beforeRevision;
            if (evt.Kind == GameEventKind.Respawn && pendingJoin && previousClip?.PositionJoin?.Pending == false) resolvedJoin = previousClip;
            if (!wasPartial && map.Partial && evt.Kind == GameEventKind.Respawn) Notify("respawn_changed", error: true);
            if (evt.Kind == GameEventKind.Advance && update == null) return;
            if (evt.Kind == GameEventKind.MapStart) {
                var panel = evt.PanelStart + ctx.TimeOffset + ctx.Config.EffectiveCaptureOffsetMs / 1000.0;
                var floor = ctx.Run.PictureCalibration?.HeaderEnd ?? 0;
                if (!map.IsLobby && panel is { } begin && begin >= floor && time > begin + .001)
                    map.Intro = new SavedClip { IsIntro = true, Start = begin, RequestedEnd = time, SourceRunId = ctx.Run.Id, MapSessionId = map.Id, Revision = 1 };
                if (ctx.Golden is { } gold && evt.Map.NewAttempt && gold.Sid == map.Sid && gold.Slot == map.SaveSlot) {
                    map.GoldenRestarts = gold.Count;
                    if (gold.Intro != null) { map.Intro = gold.Intro; map.Intro.MapSessionId = map.Id; }
                }
                ctx.Golden = null;
                map.StartedAt = DateTimeOffset.Now.AddSeconds(evt.Timestamp - RecordClock.Now + (map.Intro?.Start ?? time) - time);
                if (map.GoldenRestarts > 0) ctx.Run.Maps.RemoveAll(m => m.Interruption == "golden" && m.Sid == map.Sid && m.SaveSlot == map.SaveSlot);
            }
            if (evt.Kind == GameEventKind.Complete && evt.GapStart is double gapStart && evt.GapEnd is double gapEnd &&
                gapEnd > gapStart && gapEnd <= evt.Timestamp) {
                double offset = time - evt.Timestamp;
                if (gapStart + offset >= 0) ctx.Run.ExcludedIntervals.Add(new(gapStart + offset, gapEnd + offset, "card-idle"));
            }
            if (evt.Kind == GameEventKind.MapStart && !map.IsLobby && evt.Map.Resuming && !evt.Map.NewAttempt)
                map.PendingContinuationEntry = evt.Map;
            if (map.Completed && !map.HasLocalFootage(ctx.Run.Id)) map.Partial = true;
            Save(ctx);
        }
        if (evt.Kind == GameEventKind.MapStart && !map.IsLobby && !evt.Map.NewAttempt) {
            IReadOnlyList<ContinuationCandidate> candidates = [];
            try {
                candidates = continuations.Find(ctx.Run.OutputDirectory, ctx.Run.Id, evt.Map, ctx.Config.UseRespawnPositionJoin);
                if (candidates.Count == 1 && !candidates[0].RequiresChoice) {
                    await ImportContinuationAsync(ctx, map, evt.Map, candidates[0]);
                    map.PendingContinuationEntry = null;
                }
                else if (candidates.Count > 0) AddChoice(ctx, map, evt.Map, candidates);
                else if (evt.Map.Resuming) {
                    if (await ContinuationStore.ImportAsync(ctx.Run, map, evt.Map, shutdown.Token, recoveryConfig: ctx.Config, position: PositionJoinResolver.RespawnTarget(evt.Map, evt.Position))) {
                        map.PendingContinuationEntry = null;
                        Notify(evt.Map.DebugResumeFrom != null ? "debug_resumed" : "resumed", map.PrefixClips.Sum(c => c.RequestedEnd - c.Start));
                    } else { AddChoice(ctx, map, evt.Map, candidates); Notify("resume_missing", error: true); }
                }
            } catch (Exception ex) {
                AddChoice(ctx, map, evt.Map, candidates);
                ctx.Run.HadError = true;
                Notify("resume_failed", detail: ex.Message, error: true);
            }
            lock (ctx.Gate) Save(ctx);
        }
        if (resolvedJoin != null) Notify(resolvedJoin.PositionJoin!.Outcome == "matched" ? "join_matched" : "join_fallback",
            resolvedJoin.RequestedEnd - resolvedJoin.Start, error: resolvedJoin.PositionJoin.Outcome != "matched");
        if (update != null && evt.Kind != GameEventKind.CompletionPending || manualApplied || evt.Kind is GameEventKind.Checkpoint or GameEventKind.Collectible) {
            var interval = update?.Clip ?? map.Attempts.LastOrDefault()?.Clip;
            if (interval != null) Notify(evt.Kind == GameEventKind.ManualCheckpoint ? "manual_saved" : "saved", interval.RequestedEnd - interval.Start);
        }
        if (evt.Kind is GameEventKind.Complete or GameEventKind.FinishRecording or GameEventKind.Suspend or GameEventKind.DebugSuspend or GameEventKind.MapExit or GameEventKind.Abandon) {
            closedMaps.Add(evt.Map.Key);
            if (evt.GoldenRestart && map.Abandoned && !map.IsLobby) {
                // Only the intro may survive a golden death. Keep the failed time range out of the journal.
                decisions.RemoveAll(d => d.Map == map); PublishChoices();
                ctx.Golden = (map.Sid, map.SaveSlot, map.GoldenRestarts + 1, map.Intro);
                map.Interruption = "golden"; map.PendingContinuationEntry = null;
                map.Attempts.Clear(); map.PrefixClips.Clear(); map.ResumePoints.Clear(); map.Intro = null;
                map.PreviousRunId = map.PreviousMapId = null; map.Collected.Clear();
                ctx.Run.Maps.RemoveAll(m => m != map && m.Interruption == "golden" && m.Sid == map.Sid && m.SaveSlot == map.SaveSlot);
                Save(ctx);
                return;
            }
            if (map.IsLobby) {
                map.Suspended = false; map.Abandoned = true; map.Completed = false; map.Interruption = "lobby";
                Save(ctx);
                return;
            }
            if (map.Completed) Notify("ended");
            if (evt.Kind == GameEventKind.Complete && ctx.Config.RecordMenusAndLobbies && ctx.Config.ContinuousMenus &&
                getConfig().RecordMenusAndLobbies) {
                ctx.WaitingForSeal.Add(map);
                Notify("waiting_seal");
                return;
            }
            await CloseAsync(ctx);
            if (map.Abandoned) { decisions.RemoveAll(d => d.Map == map); PublishChoices(); }
            if (map.Completed && map.PendingContinuationEntry == null && map.HasLocalFootage(ctx.Run.Id)) {
                try { ContinuationStore.Publish(ctx.Run, map); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { Notify("error", detail: ex.Message, error: true); }
            }
            if (evt.Kind == GameEventKind.DebugSuspend) Notify("debug_suspended", map.SuccessfulClips.Sum(c => c.RequestedEnd - c.Start));
            if (map.Completed) QueueComplete(ctx, map);
            // Only map boundaries close a raw file. Checkpoints never split it.
            if (armed && !stopRequested && getConfig().RecordMenusAndLobbies) await StartAsync(null, RecordClock.Now, false);
        }
    }
    private static async Task WaitStoppedAsync(IObsClient obs)
    {
        for (int i = 0; i < 100; i++) {
            var state = await obs.RequestAsync("GetRecordStatus");
            if (!state.GetProperty("outputActive").GetBoolean()) return;
            await Task.Delay(100);
        }
        throw new IOException("OBS did not finish stopping. Raw files retained.");
    }
    private async Task CloseAsync(Context ctx)
    {
        SetState(false, "stopping");
        try {
            foreach (var pending in ctx.RoomCheckpoints.Flush()) await HandleGameAsync(pending);
            lock (ctx.Gate) {
                if (ctx.Ledger.Current is { Completed: false, Exited: false } open && ctx.LastMap is { } last) {
                    ctx.Ledger.Apply(new(GameEventKind.Suspend, last, ctx.LastGameTime), ctx.LastGameTime);
                    open.Interruption = "interrupted";
                }
                var time = Math.Max(0, RecordClock.Now + ctx.TimeOffset + ctx.Config.EffectiveCaptureOffsetMs / 1000.0);
                ctx.Ledger.CloseAllExclusions(time);
                ctx.Ledger.FlushPending(time);
            }
            // Positive capture compensation needs corresponding video frames
            // to arrive before OBS is closed; those extra frames are not kept.
            // Picture calibration is not available until the file closes. Leave
            // a bounded tail so delayed frames cannot be lost at a manual end.
            int tailWait = ctx.Run.PictureCalibration != null ? 2000 : Math.Max(0, ctx.Config.EffectiveCaptureOffsetMs);
            if (tailWait > 0) await Task.Delay(tailWait);
            var state = await ctx.Obs.RequestAsync("GetRecordStatus");
            double? stoppedAt = null;
            double stopRoundTrip = 0;
            if (ctx.OwnsRecording && state.GetProperty("outputActive").GetBoolean()) {
                var stopStarted = RecordClock.Now;
                var stopped = await ctx.Obs.RequestAsync("StopRecord");
                var stopReturned = RecordClock.Now;
                stopRoundTrip = stopReturned - stopStarted;
                await WaitStoppedAsync(ctx.Obs);
                // OBS can queue its frontend stop after the request returns.
                // Use the STOPPING event observed by the socket reader instead.
                if ((ctx.Obs as IObsStopClock)?.StoppingObservedAt is { } observed && observed >= stopStarted && observed - stopStarted <= .1)
                    stoppedAt = observed;
                if (stopped.TryGetProperty("outputPath", out var path) && path.GetString() is { Length: > 0 } output)
                    MediaExporter.EnsureOwned(Path.Combine(ctx.Run.Directory, "raw"), output);
            }
            lock (ctx.Gate) {
                ctx.Run.RecordingStopped = true;
                ctx.Run.RawFiles = IntervalSources.FindRawFiles(ctx.Run);
                Save(ctx);
            }
            if (ctx.Run.PictureCalibration != null) {
                Notify("calibration_check");
                try {
                    await PictureClockCalibration.ApplyAsync(ctx.Run, ctx.Config, shutdown.Token);
                    Notify("calibrated", detail: $"{ctx.Run.PictureCalibration.CorrectionSeconds * 1000:F1} ms; uncertainty {ctx.Run.PictureCalibration.UncertaintySeconds * 1000:F1} ms");
                } catch (InvalidDataException ex) {
                    ctx.Run.HadError = true;
                    Notify("error", detail: ex.Message, error: true);
                    // Persist a failed job so Retry remains available. Binding
                    // and continuations refuse uncalibrated source intervals.
                }
                Save(ctx);
            }
            // A very short output has no reliable tail. External stop/pause,
            // missing sources and slow requests must never trigger rebasing.
            if (ctx.Run.ClockTailStatus == "pending" && stoppedAt is { } anchor && !ctx.Run.HadError &&
                state.GetProperty("outputDuration").GetDouble() >= 1000 && !state.GetProperty("outputPaused").GetBoolean()) {
                try {
                    double duration = 0;
                    MediaInfo? last = null;
                    foreach (var raw in IntervalSources.RawPaths(ctx.Run)) {
                        last = await ctx.Media.ProbeClosedAsync(ctx.Run, raw, shutdown.Token); duration += last.VideoDuration;
                    }
                    // OBS's normal muxer stops on system DTS, not presentation
                    // PTS. Remove the final encoder reorder tail (B-frames).
                    if (last?.DecodeDuration is { } decode)
                        ClockTailCalibration.Apply(ctx.Run, duration - last.VideoDuration + decode, anchor, ctx.TimeOffset, stopRoundTrip);
                    else ctx.Run.ClockTailStatus = "no_decode_clock";
                } catch (Exception ex) when (ex is not OperationCanceledException) {
                    ctx.Run.ClockTailStatus = "tail_unavailable";
                }
                Save(ctx);
            }
            if (ctx.Run.ClockTailStatus == "pending") {
                ctx.Run.ClockTailStatus = !state.GetProperty("outputActive").GetBoolean() ? "external_stop" : stoppedAt == null ? "no_stop_event" : ctx.Run.HadError ? "abnormal_stop" : "short_output";
                Save(ctx);
            }
            if (ctx.Ledger.Current is { Suspended: true, Completed: false, PendingContinuationEntry: null } suspended) ContinuationStore.Publish(ctx.Run, suspended);
        } catch {
            armed = false;
            lock (ctx.Gate) { ctx.Run.HadError = true; ctx.Run.RawFiles = IntervalSources.FindRawFiles(ctx.Run); Save(ctx); }
            throw;
        } finally {
            try { await ctx.Obs.RequestAsync("SetRecordDirectory", new { recordDirectory = ctx.Run.OriginalObsDirectory }); }
            catch (Exception ex) { Notify("restore_directory_failed", detail: ex.Message, error: true); }
            finally {
                ctx.Stopped = true;
                if (current == ctx) current = null;
                await ctx.Obs.DisposeAsync();
                ctx.RecordingLock?.Dispose();
                SetState(false, armed ? "waiting" : "idle");
            }
        }
        foreach (var done in ctx.WaitingForSeal) {
            try {
                if (done.PendingContinuationEntry == null && done.HasLocalFootage(ctx.Run.Id))
                    ContinuationStore.Publish(ctx.Run, done);
            } catch (Exception ex) { Notify("error", detail: ex.Message, error: true); }
            try { QueueComplete(ctx, done); }
            catch (Exception ex) { Notify("error", detail: ex.Message, error: true); }
        }
    }
    private async Task FaultAsync(Context ctx, string detail)
    {
        if (current != ctx || ctx.Stopped) return;
        lock (ctx.Gate) { ctx.Run.HadError = true; ctx.Run.RawFiles = IntervalSources.FindRawFiles(ctx.Run); Save(ctx); }
        current = null;
        armed = false;
        ctx.Stopped = true;
        await ctx.Obs.DisposeAsync();
        ctx.RecordingLock?.Dispose();
        SetState(false, "error");
        Notify("connection_lost", detail: detail, error: true);
    }
    private async Task MonitorAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try {
            while (await timer.WaitForNextTickAsync(shutdown.Token)) {
                if (Interlocked.Exchange(ref monitorQueued, 1) != 0) continue;
                var pollQueuedAt = RecordClock.Now;
                Post(async () => {
                    try {
                        PollProcessing();
                        var ctx = current;
                        if (ctx == null) return;
                        try {
                            foreach (var pending in ctx.RoomCheckpoints.Expire(pollQueuedAt)) await HandleGameAsync(pending);
                            var before = RecordClock.Now;
                            var state = await ctx.Obs.RequestAsync("GetRecordStatus", token: shutdown.Token);
                            var after = RecordClock.Now;
                            if (!state.GetProperty("outputActive").GetBoolean() || state.GetProperty("outputPaused").GetBoolean()) {
                                ctx.Run.HadError = true;
                                Notify("external_stop", error: true);
                                armed = false;
                                await CloseAsync(ctx);
                            } else {
                                if (ctx.Config.SyncObsClock && after - ctx.LastClockSample >= 10) {
                                    ctx.Run.ClockSamples.Add(new((before + after) / 2, state.GetProperty("outputDuration").GetDouble() / 1000, after - before));
                                    if (ctx.Run.ClockSamples.Count > 120) ctx.Run.ClockSamples.RemoveAt(0);
                                    // One picture anchor must use one game clock.
                                    // Keep status samples for diagnostics, without
                                    // accumulating corrections into its mapping.
                                    if (ctx.Run.PictureCalibration == null)
                                        ctx.TimeOffset = ObsClock.Adjust(ctx.TimeOffset, ObsClock.EstimateOrDefault(ctx.Run.ClockSamples.TakeLast(8), ctx.TimeOffset));
                                    ctx.LastClockSample = after;
                                }
                                var files = IntervalSources.FindRawFiles(ctx.Run);
                                lock (ctx.Gate) if (!files.SequenceEqual(ctx.Run.RawFiles)) { ctx.Run.RawFiles = files; Save(ctx); }
                            }
                            ctx.Journal.Write(ctx.Run, ctx.Ledger, ctx.LastMap, ctx.LastGameTime, ctx.RoomCheckpoints.PendingEvents,
                                ctx.TimeOffset + ctx.Config.EffectiveCaptureOffsetMs / 1000.0);
                        } catch (Exception ex) { await FaultAsync(ctx, ex.Message); }
                    } finally { Interlocked.Exchange(ref monitorQueued, 0); }
                });
            }
        } catch (OperationCanceledException) { }
    }
    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        await StopAndWaitAsync();
        disposed = true;
        commands.Writer.TryComplete();
        await commandTask;
        shutdown.Cancel();
        await monitorTask;
        shutdown.Dispose();
    }
}
