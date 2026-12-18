using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Celeste;
using Celeste.Mod;
using CelesteAutoRecord.Core;
using Microsoft.Xna.Framework;
using Monocle;

namespace CelesteAutoRecord.Mod;

public sealed partial class AutoRecordModule : EverestModule
{
    public static AutoRecordModule Instance { get; private set; } = null!;
    public override Type SettingsType => typeof(AutoRecordSettings);
    public override Type SessionType => typeof(AutoRecordSession);
    public AutoRecordSettings Settings => (AutoRecordSettings)_Settings;
    public RecorderService Recorder { get; private set; } = null!;
    private readonly ConcurrentQueue<Notice> notices = new();
    private readonly RecordingChord recordingChord = new();
    private readonly RecordingChord finishChord = new();
    private readonly RecordingChord manualChord = new();
    private readonly RecordingChord cleanupChord = new();
    private bool judgmentGuardActive;
    private readonly FinishConfirmation finishConfirmation = new();
    private bool isLobby;
    private bool? lastExtraCapture;
    private CaptureLocation? lastLocation;
    private Session? session;
    private string mapKey = "";
    private string? mapRouteId;
    private int mapSaveSlot = -2;
    private Vector2? spawnPoint;
    private string? room;
    private bool initialized;
    private bool died;
    private bool completed;
    private sealed record PendingCompletion(MapInfo Map, Session Session, CompletionTail Tail);
    private PendingCompletion? pendingCompletion;
    private readonly CompletionPictureObserver completionPicture = new();
    private bool telescopeActive;
    private readonly TelescopeUsage telescopeUsage = new();
    private bool resuming;
    private bool forceNewAttempt;
    private string? restartingSid;
    private MapInfo? pendingDebugMap;
    private string? debugResumeFrom;
    private double nextAdvance;
    private double lastGameplayTime;
    private double? eventFrameTime;
    private MapInfo? sampleMap;
    private readonly CollectibleTracker collectibles = new();
    private readonly VisibleStartGate visibleStart = new();
    internal readonly CaptureCalibrationDisplay Calibration = new();
    private MapInfo? visibleMap;
    private PlayerPosition? visiblePosition;
    private Vector2? visibleSpawn;
    private string toolsDirectory = "";
    private Task? configurationTask;
    private string ConfigPath => Path.Combine(Everest.PathSettings, "AutoRecord", "config.json");
    internal bool HideRecordingInfo => _Settings is AutoRecordSettings { HideAllWhileRecording: true } && Recorder?.Status.Recording == true;
    public AutoRecordModule() => Instance = this;
    public override void Load()
    {
        toolsDirectory = PrepareTools();
        Recorder = new RecorderService(() => {
            var config = RecorderConfig.Load(ConfigPath, toolsDirectory);
            config.RecordMenusAndLobbies = Settings.RecordMenusAndLobbies;
            config.ContinuousMenus = Settings.ContinuousMenus;
            config.UseRespawnPositionJoin = Settings.UseRespawnPositionJoin;
            config.IgnoreQuickRoomReturns = Settings.IgnoreQuickRoomReturns;
            return config;
        }, calibrationDisplay: Calibration);
        InstallPanels();
        Recorder.Notification += OnNotice;
        Recorder.ResumeProcessing();
        Everest.Events.Level.OnEnter += Enter;
        Everest.Events.Level.OnLoadLevel += LoadLevel;
        Everest.Events.Level.OnAfterUpdate += AfterUpdate;
        Everest.Events.Level.OnComplete += Complete;
        Everest.Events.Level.OnExit += Exit;
        Everest.Events.Player.OnSpawn += Spawn;
        Everest.Events.Player.OnDie += Die;
        Everest.Events.Celeste.OnSceneTransition += SceneTransition;
        Everest.Events.Celeste.OnExiting += Exiting;
    }
    public override void Initialize() { if (Engine.Scene != null) AttachHud(Engine.Scene); }
    public override void Unload()
    {
        Calibration.End(); Calibration.Update(null);
        FinishCompletionEarly();
        completionPicture.Reset();
        Everest.Events.Level.OnEnter -= Enter;
        Everest.Events.Level.OnLoadLevel -= LoadLevel;
        Everest.Events.Level.OnAfterUpdate -= AfterUpdate;
        Everest.Events.Level.OnComplete -= Complete;
        Everest.Events.Level.OnExit -= Exit;
        Everest.Events.Player.OnSpawn -= Spawn;
        Everest.Events.Player.OnDie -= Die;
        Everest.Events.Celeste.OnSceneTransition -= SceneTransition;
        Everest.Events.Celeste.OnExiting -= Exiting;
        RemovePanels();
        Recorder.Notification -= OnNotice;
        foreach (var hud in Engine.Scene?.Entities.OfType<RecorderHud>().ToArray() ?? []) hud.RemoveSelf();
        foreach (var renderer in Engine.Scene?.RendererList.Renderers.OfType<RecorderOverlayRenderer>().ToArray() ?? []) Engine.Scene!.Remove(renderer);
        _ = Recorder.DisposeAsync().AsTask();
    }
    private void Exiting()
    {
        FinishCompletionEarly();
        try { Recorder.StopAndWaitAsync().Wait(TimeSpan.FromSeconds(15)); }
        catch (Exception ex) { Logger.Log(LogLevel.Warn, "AutoRecord", "Exit recording stop: " + ex.GetBaseException().Message); }
    }
    private void OnNotice(Notice notice)
    {
        if (HideRecordingInfo) {
            while (notices.TryDequeue(out _)) { }
        } else {
            notices.Enqueue(notice);
            if (notice.Key == "started") notices.Enqueue(new Notice("manual_hint"));
        }
        if (notice.Error || notice.Detail.Length > 0) Logger.Log(notice.Error ? LogLevel.Warn : LogLevel.Info, "AutoRecord", notice.Key + ": " + notice.Detail);
    }
    internal bool TryTakeNotice(out Notice? notice) => notices.TryDequeue(out notice);
    private string PrepareTools() => PrepareToolsAt(Everest.PathSettings);
    internal string PrepareToolsAt(string settingsDirectory)
    {
        if (!string.IsNullOrEmpty(Metadata.PathDirectory)) return Path.Combine(Metadata.PathDirectory, "tools");
        var destination = Path.Combine(settingsDirectory, "AutoRecord", "tools", Metadata.Version.ToString());
        Directory.CreateDirectory(destination);
        if (!string.IsNullOrEmpty(Metadata.PathArchive)) BundledTools.Extract(Metadata.PathArchive, destination);
        return destination;
    }
    public override void CreateModMenuSection(TextMenu menu, bool inGame, FMOD.Studio.EventInstance snapshot)
    {
        base.CreateModMenuSection(menu, inGame, snapshot);
        menu.Add(CreateRecordingModeOption());
        menu.Add(new TextMenu.Button(RecorderText.Get("AUTORECORD_LIBRARY")).Pressed(() => {
            if (configurationTask is not { IsCompleted: false })
                configurationTask = ConfigurationLauncher.OpenAsync(toolsDirectory, ConfigPath, OnNotice, true);
        }));
        if (Engine.Scene is Level here) {
            var sid = here.Session.Area.SID;
            menu.Add(new TextMenu.Slider(RecorderText.Get("AUTORECORD_CLASSIFY"),
                i => RecorderText.Get(new[] { "AUTORECORD_AUTO", "AUTORECORD_PLAY", "AUTORECORD_LOBBY" }[i]), 0, 2,
                Settings.LobbyOverrides.TryGetValue(sid, out var forced) ? forced ? 2 : 1 : 0).Change(i => {
                    if (i == 0) Settings.LobbyOverrides.Remove(sid);
                    else Settings.LobbyOverrides[sid] = i == 2;
                }));
        }
        menu.Add(CreateRetentionOption());
        var configure = new TextMenu.Button(RecorderText.Get("AUTORECORD_CONFIGURE"));
        configure.Disabled = Recorder.Status.State is "connecting" or "stopping" or "calibrating" || Recorder.Status.Recording;
        menu.Add(configure.Pressed(OpenConfiguration));
        menu.Add(new TextMenu.Button(RecorderText.Get("AUTORECORD_DIAGNOSE")).Pressed(Recorder.Diagnose));
        menu.Add(new TextMenu.Button(RecorderText.Get("AUTORECORD_RETRY_PROCESSING")).Pressed(() => Recorder.ResumeProcessing(true)));
        menu.Add(new TextMenu.Button(RecorderText.Get("AUTORECORD_CLEANUP")).Pressed(() => Recorder.CleanMaterials()));
        menu.Add(new TextMenu.Button(RecorderText.Get("AUTORECORD_TOGGLE_MENU")).Pressed(Toggle));
        AddContinuationChoices(menu);
        menu.Add(new TextMenu.Button(RecorderText.Get("AUTORECORD_OPEN_OUTPUT")).Pressed(() => {
            try {
                var config = RecorderConfig.Load(ConfigPath, toolsDirectory);
                Directory.CreateDirectory(config.OutputDirectory);
                Process.Start(new ProcessStartInfo(config.OutputDirectory) { UseShellExecute = true });
            } catch (Exception ex) { OnNotice(new Notice("error", Detail: ex.Message, Error: true)); }
        }));
    }
    internal void AddContinuationChoices(TextMenu menu)
    {
        foreach (var choice in Recorder.ContinuationChoices) {
            int selected = 0;
            var slider = new TextMenu.Slider(RecorderText.Get("AUTORECORD_RESUME_SELECT") + " · " + choice.MapName,
                index => choice.Candidates.Count == 0 ? RecorderText.Get("AUTORECORD_RESUME_UNAVAILABLE") :
                    (choice.Candidates[index].Rollback ? RecorderText.Get("AUTORECORD_ROLLBACK") + " " :
                     choice.Candidates[index].FullHistory ? RecorderText.Get("AUTORECORD_FULL_HISTORY") + " " : "") + choice.Candidates[index].Label,
                0, Math.Max(0, choice.Candidates.Count - 1), 0);
            slider.Disabled = choice.Candidates.Count == 0;
            slider.Change(value => selected = value);
            menu.Add(slider);
            var use = new TextMenu.Button(RecorderText.Get("AUTORECORD_RESUME_USE"));
            use.Disabled = choice.Candidates.Count == 0;
            menu.Add(use.Pressed(() => {
                use.Disabled = true;
                var candidate = choice.Candidates[selected];
                Recorder.ChooseContinuation(choice.Id, candidate.RunId, candidate.MapId);
            }));
            menu.Add(new TextMenu.Button(RecorderText.Get("AUTORECORD_RESUME_NEW")).Pressed(() => Recorder.ChooseContinuation(choice.Id, null, null)));
        }
    }
    internal TextMenu.Slider CreateRecordingModeOption()
    {
        var option = new TextMenu.Slider(RecorderText.Get("AUTORECORD_RECORDING_MODE"),
            value => RecorderText.Get(value == 0 ? "AUTORECORD_MODE_A" : "AUTORECORD_MODE_B"), 0, 1,
            Settings.Mode == RecordingMode.ModeB ? 1 : 0);
        option.Change(value => Settings.Mode = value == 0 ? RecordingMode.ModeA : RecordingMode.ModeB);
        option.Disabled = Recorder.Status.Recording || Recorder.Status.State is "connecting" or "stopping" or "calibrating";
        return option;
    }
    internal TextMenu.OnOff CreateRetentionOption(string? configPath = null)
    {
        var path = configPath ?? ConfigPath;
        var option = new TextMenu.OnOff(RecorderText.Get("AUTORECORD_KEEP_RAW"), false);
        try { option.Index = RecorderConfig.Load(path, toolsDirectory).CleanRawAfterExport ? 0 : 1; }
        catch (Exception ex) { option.Disabled = true; OnNotice(new Notice("error", Detail: ex.Message, Error: true)); }
        option.Change(value => {
            try {
                var config = RecorderConfig.Load(path, toolsDirectory);
                config.CleanRawAfterExport = !value;
                JsonFiles.Save(path, config);
            } catch (Exception ex) { option.Index = value ? 0 : 1; OnNotice(new Notice("error", Detail: ex.Message, Error: true)); }
        });
        option.Disabled |= Recorder.Status.Recording || Recorder.Status.State is "connecting" or "stopping" or "calibrating";
        return option;
    }
    private void OpenConfiguration()
    {
        if (Recorder.Status.State is "connecting" or "stopping" or "calibrating" || Recorder.Status.Recording) return;
        if (!OperatingSystem.IsWindows()) { OnNotice(new Notice("error", Detail: "Edit " + ConfigPath, Error: true)); return; }
        try {
            if (configurationTask is { IsCompleted: false }) return;
            toolsDirectory = PrepareTools();
            configurationTask = ConfigurationLauncher.OpenAsync(toolsDirectory, ConfigPath, OnNotice);
        } catch (Exception ex) { OnNotice(new Notice("error", Detail: ex.Message, Error: true)); }
    }
    internal void Tick()
    {
        Calibration.Update(Engine.Scene);
        if (Calibration.Active) { SuppressShortcuts(); return; }
        if (Recorder.RouteFor(mapKey) is { } restored && _Session is AutoRecordSession savedRoute && savedRoute.RouteId != restored) {
            savedRoute.RouteId = mapRouteId = restored;
            sampleMap = null;
        }
        AdvanceCompletion(RecordClock.Now);
        ObserveList();
        if (lastExtraCapture != Settings.RecordMenusAndLobbies) RefreshLocation(Engine.Scene);
        var inputAvailable = MInput.Active && !MInput.Disabled && Engine.Instance?.IsActive == true;
        static bool ControllerHeld(ButtonBinding binding) => binding.Buttons.Count > 0 && binding.Buttons.All(button => button != 0) && MInput.GamePads.Any(pad =>
            pad.CurrentState.IsConnected && binding.Buttons.All(button => pad.Check(button, 0.2f)));
        bool Pressed(RecordingChord chord, ButtonBinding binding) =>
            chord.Pressed(binding.Keys, key => MInput.Keyboard.Check(key), ControllerHeld(binding), inputAvailable);
        if (Pressed(recordingChord, Settings.RecordingCombination)) {
            Settings.RecordingCombination.ConsumePress(); Toggle();
        }
        if (Pressed(finishChord, Settings.FinishCombination)) {
            Settings.FinishCombination.ConsumePress(); RequestFinish();
        }
        if (Pressed(manualChord, Settings.ManualCheckpointCombination)) {
            Settings.ManualCheckpointCombination.ConsumePress(); RequestManualCheckpoint(Engine.Scene as Level);
        }
        if (Pressed(cleanupChord, Settings.CleanupCombination)) {
            Settings.CleanupCombination.ConsumePress(); Recorder.CleanMaterials();
        }
    }
    private void SuppressShortcuts()
    {
        foreach (var chord in new[] { recordingChord, finishChord, manualChord, cleanupChord })
            chord.Pressed([], _ => false, inputAvailable: false);
    }
    private void RequestManualCheckpoint(Level? level)
    {
        var player = level?.Tracker.GetEntity<Player>();
        if (level == null || player == null || !initialized || died || completed || !Recorder.Status.Recording ||
            level.FrozenOrPaused || level.Transitioning || telescopeActive || !GameplayVisibility.CanStart(level, player) ||
            isLobby && !Settings.RecordMenusAndLobbies) {
            OnNotice(new Notice("manual_unavailable", Error: true)); return;
        }
        if (UpdateSpeedrunGuard(level)) { OnNotice(new Notice("practice_paused")); return; }
        InspectSpawn(level);
        InspectCollectibles(level);
        Send(GameEventKind.ManualCheckpoint, level);
        nextAdvance = Recorder.UsesRespawnPositionJoin ? 0 : RecordClock.Now + Recorder.PostRollSeconds + 0.025;
    }
    private void RequestFinish()
    {
        if (pendingCompletion is { } pending) {
            if (!finishConfirmation.Press(pending.Map.Key, RecordClock.Now)) OnNotice(new Notice("finish_confirm"));
            else { finishConfirmation.Reset(); FinishCompletionEarly(); }
            return;
        }
        if (Settings.RecordMenusAndLobbies && Recorder.Status.Recording && (isLobby || completed || !initialized || Engine.Scene is not Level)) {
            if (!finishConfirmation.Press("outside-map-capture", RecordClock.Now)) OnNotice(new Notice("finish_confirm"));
            else { finishConfirmation.Reset(); Recorder.FinishUnmappedRecording(); }
            return;
        }
        if (Engine.Scene is not Level level || !initialized || completed || !Recorder.Status.Recording ||
            isLobby && !Settings.RecordMenusAndLobbies) {
            finishConfirmation.Reset();
            OnNotice(new Notice("finish_unavailable", Error: true));
            return;
        }
        if (!finishConfirmation.Press(mapKey, RecordClock.Now)) {
            OnNotice(new Notice("finish_confirm")); return;
        }
        InspectSpawn(level);
        InspectCollectibles(level);
        Recorder.Submit(new GameEvent(GameEventKind.FinishRecording, Info(level), judgmentGuardActive ? RecordClock.Now : Math.Min(RecordClock.Now, lastGameplayTime), Position: Position(level)));
        completed = true;
        nextAdvance = 0;
    }
    private void Toggle()
    {
        if (Recorder.Status.Recording || Recorder.Status.State is "connecting" or "stopping" or "calibrating" || pendingCompletion != null) {
            OnNotice(new Notice("recording_protected")); return;
        }
        FinishCompletionEarly();
        finishConfirmation.Reset();
        // Explicitly stopping while in F6 abandons the automatic hand-off.
        if (Recorder.Status.Armed) pendingDebugMap = null;
        RefreshLocation(Engine.Scene);
        if (!File.Exists(ConfigPath)) {
            try {
                var config = RecorderConfig.Load(ConfigPath, toolsDirectory);
                if (!ObsDiscovery.TryImport(config)) { OpenConfiguration(); OnNotice(new Notice("setup_needed")); return; }
                JsonFiles.Save(ConfigPath, config);
                OnNotice(new Notice("configured"));
            } catch (Exception ex) { OnNotice(new Notice("error", Detail: ex.Message, Error: true)); return; }
        }
        MapInfo? map = null;
        if (Engine.Scene is Level level && !completed) {
            EnsureSession(level.Session);
            if (initialized && !died) map = Info(level);
        }
        Recorder.Toggle(map, RecordClock.Now);
    }
    private void Enter(Session next, bool fromSaveData) => ResetSession(next, fromSaveData);
    private void ResetSession(Session next, bool fromSaveData = false)
    {
        FinishCompletionEarly();
        finishConfirmation.Reset();
        session = next;
        isLobby = Settings.LobbyOverrides.TryGetValue(next.Area.SID, out var forced) ? forced : MapClassifier.Classify(next.MapData) == CaptureLocation.LobbyMap;
        var now = RecordClock.Now;
        introStart = selection.Consume(next.Area.SID + ":" + next.Area.Mode, now, Settings.IntroLimitSeconds);
        listTime = firstDraw = null; lastItem = null; shownSid = null;
        if (Settings.KeepLobbyWalk && lobbySince != null) introStart = lobbySince;
        if (!Settings.RecordMenusAndLobbies || isLobby || !Recorder.Status.Recording) introStart = null;
        lobbySince = isLobby ? now : null;
        mapKey = next.Area.SID + ":" + next.Area.Mode + ":" + Guid.NewGuid().ToString("N");
        mapRouteId = null; mapSaveSlot = -2;
        initialized = died = completed = false;
        judgmentGuardActive = false;
        telescopeActive = false;
        telescopeUsage.Reset();
        resuming = fromSaveData;
        forceNewAttempt = !fromSaveData && restartingSid == next.Area.SID + ":" + next.Area.Mode;
        restartingSid = null;
        debugResumeFrom = null;
        RestoreDebugContinuation(next);
        nextAdvance = 0;
        lastGameplayTime = RecordClock.Now;
        spawnPoint = null;
        room = null;
        sampleMap = null;
        visibleStart.Reset();
        collectibles.Reset(next);
        SetLocation(isLobby ? CaptureLocation.LobbyMap : Settings.LobbyOverrides.ContainsKey(next.Area.SID) ? CaptureLocation.GameplayMap : MapClassifier.Classify(next.MapData), true);
    }
    private void EnsureSession(Session next)
    {
        if (ReferenceEquals(session, next)) return;
        if (initialized && !completed && session != null && Settings.SkipSavedStateRecording && SpeedrunState.HasSave &&
            session.Area.ID == next.Area.ID && session.Area.Mode == next.Area.Mode && mapSaveSlot == (SaveData.Instance?.FileSlot ?? -1)) {
            // Save/load rebuilds Session, but the owned video journal is not a
            // game save. Keep its identity while the practice guard is active.
            session = next;
            if (mapRouteId != null && _Session is AutoRecordSession route) route.RouteId = mapRouteId;
            visibleStart.Reset();
            return;
        }
        ResetSession(next);
    }
    private void RestoreDebugContinuation(Session next)
    {
        if (pendingDebugMap is not { } source) return;
        var sid = next.Area.SID + ":" + next.Area.Mode;
        if (source.Sid != sid || source.SaveSlot != (SaveData.Instance?.FileSlot ?? -1)) {
            pendingDebugMap = null;
            return;
        }
        // F6 can reuse Session or construct a new one without Level.OnEnter,
        // and Everest may reset module sessions. Keep the recording identity.
        if (_Session is not AutoRecordSession route) _Session = route = new AutoRecordSession();
        route.RouteId = source.RouteId!;
        route.Sid = source.Sid;
        resuming = true;
        debugResumeFrom = source.Key;
    }
    private void LoadLevel(Level level, Player.IntroTypes intro, bool fromLoader)
    {
        EnsureSession(level.Session);
        RefreshLocation(level);
        AttachHud(level);
        // Start the 1.5s visit clock when the room is loaded, including its
        // transition, rather than waiting for a stable player/spawn update.
        if (initialized && !died && !completed && Recorder.Status.Recording && level.Session.Level != room)
            Send(GameEventKind.RoomChange, level);
    }
    private void Spawn(Player player)
    {
        if (player.Scene is not Level level) return;
        EnsureSession(level.Session);
        // Never emit from Player.Added: Level.LoadLevel may establish its wipe
        // later in the same call. Only subsequent completed updates can start.
        if (!initialized || died) visibleStart.Reset();
    }
    private void StartVisible(Level level, Player player, double frameTime)
    {
        if (isLobby) return;
        bool visible = GameplayVisibility.CanStart(level, player);
        int delay = died || resuming || debugResumeFrom != null ? Recorder.RespawnDelayMs : 0;
        if (visible && visibleStart.FirstVisibleAt == null) {
            visibleMap = Info(level); visiblePosition = Position(level); visibleSpawn = level.Session.RespawnPoint;
            collectibles.Reset(level.Session);
        }
        if (!visibleStart.Ready(visible, frameTime, delay)) return;
        var entry = visibleMap ?? Info(level);
        var start = visibleStart.StartTime(delay);
        if (!initialized) {
            initialized = true;
            judgmentGuardActive = false;
            spawnPoint = visibleSpawn;
            room = entry.Room;
            Recorder.Submit(new(GameEventKind.MapStart, entry, start, Position: visiblePosition, PanelStart: introStart));
            pendingDebugMap = null;
            debugResumeFrom = null;
        } else if (died) {
            died = false;
            spawnPoint = visibleSpawn;
            room = entry.Room;
            Recorder.Submit(new(GameEventKind.Respawn, entry, start, Position: visiblePosition));
        }
    }
    private void Die(Player player)
    {
        if (player.Scene is not Level level || died || completed || !initialized) return;
        InspectSpawn(level);
        InspectCollectibles(level);
        died = true;
        finishConfirmation.Reset();
        visibleStart.Reset();
        nextAdvance = 0;
        var now = RecordClock.Now;
        Recorder.Submit(new(GameEventKind.Death, Info(level), now, Position: Position(level),
            LastAliveTime: now - lastGameplayTime is >= 0 and <= .1 ? lastGameplayTime : null));
        telescopeActive = false;
        telescopeUsage.Reset();
    }
    private void AfterUpdate(Level level)
    {
        var frameTime = RecordClock.Now;
        Calibration.GameUpdated(frameTime);
        eventFrameTime = frameTime;
        try { AfterGameplayUpdate(level, frameTime); }
        finally { eventFrameTime = null; }
    }
    private void AfterGameplayUpdate(Level level, double frameTime)
    {
        if (Calibration.Active) return;
        if (initialized && !completed && Settings.SkipSavedStateRecording && SpeedrunState.HasSave && !ReferenceEquals(session, level.Session))
            EnsureSession(level.Session);
        if (completed) return;
        if (isLobby) return;
        var player = level.Tracker.GetEntity<Player>();
        if (player == null || player.Dead) { visibleStart.Reset(); return; }
        if (!initialized || died) StartVisible(level, player, frameTime);
        if (!initialized || died) return;
        if (!Recorder.Status.Recording) return;
        var practice = UpdateSpeedrunGuard(level);
        var looking = false;
        if (Recorder.RemovesTelescopeSegments) looking = telescopeUsage.Update(level, player, Recorder.TelescopeCameraTolerancePixels, frameTime);
        else telescopeUsage.Reset();
        if (looking != telescopeActive) {
            telescopeActive = looking;
            Send(looking ? GameEventKind.TelescopeStart : GameEventKind.TelescopeEnd, level);
        }
        if (telescopeActive || practice) return;
        if (!level.FrozenOrPaused && GameplayVisibility.CanStart(level, player)) lastGameplayTime = frameTime;
        if (!level.Transitioning) InspectSpawn(level);
        InspectCollectibles(level);
        if (nextAdvance > 0 && RecordClock.Now >= nextAdvance && !level.FrozenOrPaused) {
            Send(GameEventKind.Advance, level);
            nextAdvance = 0;
        }
        if (GameplayVisibility.CanStart(level, player)) {
            sampleMap ??= Info(level);
            if (sampleMap.Room != level.Session.Level || sampleMap.RespawnPosition?.X != level.Session.RespawnPoint?.X || sampleMap.RespawnPosition?.Y != level.Session.RespawnPoint?.Y)
                sampleMap = Info(level);
            Recorder.Submit(new(GameEventKind.PositionSample, sampleMap, frameTime, Position: new(player.Position.X, player.Position.Y, level.Session.Level)));
        }
    }
    private void InspectCollectibles(Level level)
    {
        if (!initialized || died || completed) return;
        if (UpdateSpeedrunGuard(level)) return;
        foreach (var id in collectibles.TakeNew(level.Session)) MarkCollectible(id);
    }
    // Custom collectibles that do not use Celeste's session collection fields
    // can report their confirmed pickup through this adapter.
    public void MarkCollectible(string identifier)
    {
        if (Engine.Scene is not Level level || !initialized || died || completed || isLobby && !Settings.RecordMenusAndLobbies || string.IsNullOrWhiteSpace(identifier)) return;
        if (UpdateSpeedrunGuard(level)) return;
        Recorder.Submit(new GameEvent(GameEventKind.Collectible, Info(level), eventFrameTime ?? RecordClock.Now, identifier, Position(level)));
        nextAdvance = Recorder.UsesRespawnPositionJoin ? 0 : RecordClock.Now + Recorder.PostRollSeconds + 0.025;
    }
    private void InspectSpawn(Level level)
    {
        if (!initialized || died) return;
        if (UpdateSpeedrunGuard(level)) return;
        var changed = level.Session.RespawnPoint != spawnPoint;
        var movedRoom = level.Session.Level != room;
        spawnPoint = level.Session.RespawnPoint;
        room = level.Session.Level;
        if (changed) Send(GameEventKind.Checkpoint, level);
        else if (movedRoom) Send(GameEventKind.RoomChange, level);
    }
    private void Complete(Level level)
    {
        if (completed || !initialized) return;
        InspectSpawn(level);
        InspectCollectibles(level);
        nextAdvance = 0;
        finishConfirmation.Reset();
        completed = true;
        var now = RecordClock.Now;
        var info = Info(level);
        if (judgmentGuardActive) { Recorder.Submit(new(GameEventKind.Complete, info, now)); return; }
        if (!Recorder.Status.Armed) { Recorder.Submit(new(GameEventKind.Complete, info, now)); return; }
        stats = Settings.KeepStats ? new StatisticsTail() : null;
        pendingCompletion = new(info, level.Session,
            new CompletionTail(now, Recorder.CompletionBufferMs / 1000.0, CompletionPictureObserver.HasPicture(level.Session)));
        telescopeActive = false;
        telescopeUsage.Reset();
        Recorder.Submit(new(GameEventKind.CompletionPending, info, now));
        OnNotice(new Notice("completion_wait"));
        AdvanceCompletion(now);
    }
    private bool UpdateSpeedrunGuard(Level level)
    {
        var paused = Settings.SkipSavedStateRecording && SpeedrunState.HasSave;
        if (paused != judgmentGuardActive) {
            judgmentGuardActive = paused;
            nextAdvance = 0;
            Send(paused ? GameEventKind.JudgmentsPause : GameEventKind.JudgmentsResume, level);
            OnNotice(new Notice(paused ? "practice_paused" : "practice_resumed"));
        }
        if (paused) {
            var roomChanged = room != level.Session.Level;
            spawnPoint = level.Session.RespawnPoint;
            room = level.Session.Level;
            collectibles.Reset(level.Session);
            if (roomChanged) Send(GameEventKind.RoomChange, level);
        }
        return paused;
    }
    internal void AdvanceCompletion(double now)
    {
        if (pendingCompletion is not { } pending) return;
        if (stats is { } tail) {
            tail.CardEnd ??= Settings.KeepCard ? pending.Tail.ReadyAt(now) : pending.Tail.Started;
            if (tail.Ready(now, Settings.StatsHoldSeconds) is { } ready) FinishCompletion(ready);
            else if (tail.Menu == null && now - pending.Tail.Started >= 120) {
                OnNotice(new Notice("completion_timeout", Error: true));
                FinishCompletion(tail.CardEnd ?? pending.Tail.FinishEarly(now));
            }
            return;
        }
        if (!Settings.KeepCard) FinishCompletion(pending.Tail.Started);
        else if (pending.Tail.ReadyAt(now) is { } end) FinishCompletion(end);
        else if (now - pending.Tail.Started >= 120) {
            OnNotice(new Notice("completion_timeout", Error: true));
            FinishCompletion(pending.Tail.FinishEarly(now));
        }
    }
    private void FinishCompletion(double end, bool refreshLocation = true)
    {
        if (pendingCompletion is not { } pending) return;
        pendingCompletion = null;
        completionPicture.Reset();
        Recorder.Submit(new(GameEventKind.Complete, pending.Map, end,
            GapStart: stats?.CardEnd, GapEnd: stats?.Transition));
        stats = null; statsPanel = null;
        // Ordered behind Complete so scope changes cannot abandon this map.
        if (refreshLocation) SetLocation(CaptureLocation.OutsideMap);
    }
    private void FinishCompletionEarly()
    {
        if (pendingCompletion is { } pending) FinishCompletion(stats?.LastFrame ?? stats?.Transition ?? stats?.CardEnd ?? pending.Tail.FinishEarly(RecordClock.Now), false);
    }
    internal void CompletionRendered(AreaComplete scene, double now, bool ready)
    {
        if (pendingCompletion is not { } pending || !ReferenceEquals(scene.Session, pending.Session)) return;
        pending.Tail.PictureRendered(now, ready);
        AdvanceCompletion(now);
    }
    private void Exit(Level level, LevelExit exit, LevelExit.Mode mode, Session exitSession, HiresSnow snow)
    {
        if (!ReferenceEquals(session, exitSession)) return;
        finishConfirmation.Reset();
        if (initialized && !completed && mode is LevelExit.Mode.Completed or LevelExit.Mode.CompletedInterlude) Complete(level);
        if (pendingCompletion is { } pending && mode == LevelExit.Mode.CompletedInterlude) {
            pending.Tail.SkipPicture();
            AdvanceCompletion(RecordClock.Now);
        }
        if (initialized && !completed) {
            var restart = mode is LevelExit.Mode.Restart or LevelExit.Mode.GoldenBerryRestart;
            restartingSid = restart ? exitSession.Area.SID + ":" + exitSession.Area.Mode : null;
            var kind = restart ? GameEventKind.Abandon : mode == LevelExit.Mode.SaveAndQuit ? GameEventKind.Suspend : GameEventKind.MapExit;
            Recorder.Submit(new GameEvent(kind, Info(level), judgmentGuardActive ? RecordClock.Now : lastGameplayTime, GoldenRestart: mode == LevelExit.Mode.GoldenBerryRestart && Settings.ContinuousGolden));
        }
        nextAdvance = 0;
        session = null;
        initialized = false;
    }
    private MapInfo Info(Level level)
    {
        if (pendingDebugMap != null) RestoreDebugContinuation(level.Session);
        var area = AreaData.Get(level.Session.Area);
        var sid = level.Session.Area.SID + ":" + level.Session.Area.Mode;
        if (_Session is not AutoRecordSession recordingSession) _Session = recordingSession = new AutoRecordSession();
        if (Recorder?.RouteFor(mapKey) is { } restoredRoute) recordingSession.RouteId = mapRouteId = restoredRoute;
        if (recordingSession.Sid != "" && recordingSession.Sid != sid) recordingSession.RouteId = Guid.NewGuid().ToString("N");
        recordingSession.Sid = sid;
        if (judgmentGuardActive && mapRouteId != null) recordingSession.RouteId = mapRouteId;
        mapRouteId ??= recordingSession.RouteId;
        mapSaveSlot = SaveData.Instance?.FileSlot ?? -1;
        return new MapInfo(mapKey, sid, Dialog.Clean(area.Name) + " " + level.Session.Area.Mode, SpawnKey(level),
            !level.Session.StartedFromBeginning || resuming, recordingSession.RouteId, SaveData.Instance?.FileSlot ?? -1, resuming, IsLobby: isLobby,
            DebugResumeFrom: debugResumeFrom, RespawnPointId: RespawnPointKey(level), Room: level.Session.Level,
            RespawnPosition: level.Session.RespawnPoint is { } point ? new PlayerPosition(point.X, point.Y, level.Session.Level) : null, NewAttempt: forceNewAttempt);
    }
    private static string SpawnKey(Level level)
        => level.Session.Level + ":" + RespawnPointKey(level);
    private static string RespawnPointKey(Level level)
    {
        var point = level.Session.RespawnPoint;
        return point.HasValue ? point.Value.X.ToString("R", CultureInfo.InvariantCulture) + "," + point.Value.Y.ToString("R", CultureInfo.InvariantCulture) : "none";
    }
    private void Send(GameEventKind kind, Level level)
    {
        sampleMap = Info(level);
        Recorder.Submit(new GameEvent(kind, sampleMap, eventFrameTime ?? RecordClock.Now, Position: Position(level)));
        if (kind == GameEventKind.Checkpoint) nextAdvance = Recorder.UsesRespawnPositionJoin ? 0 : RecordClock.Now + Recorder.PostRollSeconds + 0.025;
    }
    private static PlayerPosition? Position(Level level)
    {
        var player = level.Tracker.GetEntity<Player>();
        return player == null ? null : new PlayerPosition(player.Position.X, player.Position.Y, level.Session.Level);
    }
    private void SetLocation(CaptureLocation value, bool force = false)
    {
        if (!force && lastLocation == value && lastExtraCapture == Settings.RecordMenusAndLobbies) return;
        lastLocation = value;
        lastExtraCapture = Settings.RecordMenusAndLobbies;
        Recorder.SetLocation(value);
    }
    private void RefreshLocation(Scene? scene)
    {
        // Completion artwork is still part of the map's capture, even when
        // menu/lobby recording is off and LevelExit has replaced the level.
        if (pendingCompletion != null) { SetLocation(CaptureLocation.GameplayMap); return; }
        if (restartingSid != null && scene is LevelExit or LevelLoader or LevelEnter) return;
        if (scene is Level level) {
            EnsureSession(level.Session);
            var value = MapClassifier.Classify(level.Session.MapData, level.Entities);
            if (Settings.LobbyOverrides.TryGetValue(level.Session.Area.SID, out var forced)) {
                isLobby = forced;
                value = forced ? CaptureLocation.LobbyMap : CaptureLocation.GameplayMap;
            } else isLobby |= value == CaptureLocation.LobbyMap;
            SetLocation(completed && !Settings.RecordMenusAndLobbies ? CaptureLocation.OutsideMap : isLobby ? CaptureLocation.LobbyMap : value);
        } else if (scene is not (LevelLoader or LevelEnter)) SetLocation(CaptureLocation.OutsideMap);
    }
    internal void SceneTransition(Scene previous, Scene next)
    {
        if (pendingCompletion is { } ending) {
            if (next is AreaComplete card && ReferenceEquals(card.Session, ending.Session))
                completionPicture.Attach(card, ready => CompletionRendered(card, RecordClock.Now, ready));
            else if (stats is { } tail && next is OverworldLoader or Overworld) {
                tail.Transition ??= RecordClock.Now;
                if (next is Overworld) tail.Menu = RecordClock.Now;
            }
            else if (next is not LevelExit && !(next is Level live && ReferenceEquals(live.Session, ending.Session)))
                FinishCompletionEarly();
        }
        if (previous is Overworld && next is not (LevelEnter or LevelLoader or Level)) listTime = null;
        if (previous is Level level && next is Celeste.Editor.MapEditor) {
            if (initialized && !completed && (!isLobby || Settings.RecordMenusAndLobbies)) {
                var source = Info(level);
                pendingDebugMap = Recorder.Status.Armed ? source : null;
                // Must precede the OutsideMap scope change: otherwise it would
                // mark this map abandoned before its suspension was saved.
                Recorder.Submit(new GameEvent(GameEventKind.DebugSuspend, source, judgmentGuardActive ? RecordClock.Now : lastGameplayTime));
            } else if (completed || isLobby && !Settings.RecordMenusAndLobbies) pendingDebugMap = null;
            finishConfirmation.Reset();
            session = null;
            initialized = died = completed = false;
            debugResumeFrom = null;
            nextAdvance = 0;
            visibleStart.Reset();
        } else if (next is not (Level or LevelLoader or LevelEnter or Celeste.Editor.MapEditor)) {
            pendingDebugMap = null;
        }
        AttachHud(next);
        RefreshLocation(next);
    }
    internal void AttachHud(Scene scene)
    {
        if (scene is not (Level or Overworld or AreaComplete or LevelExit)) return;
        if (scene.Entities.Concat(scene.Entities.ToAdd).OfType<RecorderHud>().Any()) return;
        scene.Add(new RecorderHud(this));
        if (scene is AreaComplete or LevelExit && !scene.RendererList.Renderers.OfType<RecorderOverlayRenderer>().Any())
            scene.Add(new RecorderOverlayRenderer());
    }
}
