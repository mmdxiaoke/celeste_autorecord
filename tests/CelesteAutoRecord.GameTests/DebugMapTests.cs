using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Celeste;
using Celeste.Mod;
using CelesteAutoRecord.Core;
using CelesteAutoRecord.Mod;
using Microsoft.Xna.Framework;
using Monocle;

internal static partial class Program
{
    private static void TestDebugMapAdapter(string evidence, string package)
    {
        var previousAreas = AreaData.Areas;
        var previousSave = SaveData.Instance;
        try { ExerciseDebugMapAdapter(evidence, package).GetAwaiter().GetResult(); }
        finally { AreaData.Areas = previousAreas; SaveData.Instance = previousSave; }
    }
    private static async Task ExerciseDebugMapAdapter(string evidence, string package)
    {
        Scene NativeScene(Type type)
        {
            var baseline = new Scene();
            var scene = (Scene)RuntimeHelpers.GetUninitializedObject(type);
            foreach (var field in typeof(Scene).GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                field.SetValue(scene, field.GetValue(baseline));
            return scene;
        }
        var map = (MapData)RuntimeHelpers.GetUninitializedObject(typeof(MapData));
        var room = (LevelData)RuntimeHelpers.GetUninitializedObject(typeof(LevelData));
        room.Entities = []; room.Triggers = []; map.Levels = [room];
        AreaData.Areas = [new AreaData { ID = 0, SID = "fixture/f6", Name = "fixture/f6", Mode = [new ModeProperties { MapData = map }] },
            new AreaData { ID = 1, SID = "fixture/other", Name = "fixture/other", Mode = [new ModeProperties { MapData = map }] }];
        SaveData.Instance = (SaveData)RuntimeHelpers.GetUninitializedObject(typeof(SaveData));
        SaveData.Instance.FileSlot = 7;
        static Session NativeSession(int area, string name)
        {
            var state = (Session)RuntimeHelpers.GetUninitializedObject(typeof(Session));
            state.Area = new AreaKey(area, AreaMode.Normal);
            state.Level = name; state.RespawnPoint = new Vector2(10, 20); state.StartedFromBeginning = true;
            state.Strawberries = []; state.Keys = []; state.SummitGems = new bool[6];
            return state;
        }
        Level NativeLevel(Session state)
        {
            var level = (Level)NativeScene(typeof(Level)); level.Session = state;
            var player = (Player)RuntimeHelpers.GetUninitializedObject(typeof(Player)); player.Visible = true;
            player.StateMachine = new StateMachine(32);
            typeof(Player).GetField("level", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.SetValue(player, level);
            typeof(Entity).GetProperty(nameof(Entity.Scene))!.SetValue(player, level);
            typeof(Entity).GetFields(BindingFlags.Instance | BindingFlags.NonPublic).Single(f => f.FieldType == typeof(ComponentList))
                .SetValue(player, new Entity().Components);
            level.Camera = new Camera(320, 180);
            level.Tracker.Entities[typeof(Player)] = [player];
            level.Tracker.Entities[typeof(Killbox)] = [];
            return level;
        }
        var module = new AutoRecordModule {
            _Settings = new AutoRecordSettings(), _Session = new AutoRecordSession(),
            Metadata = new EverestModuleMetadata { Name = "CelesteAutoRecord", Version = new Version(1, 3, 1), PathArchive = package }
        };
        var tools = module.PrepareToolsAt(Path.Combine(evidence, "f6 settings"));
        var config = new RecorderConfig { TimingMode = "Manual", OutputDirectory = Path.Combine(evidence, "f6 output"),
            FfmpegPath = Path.Combine(tools, "ffmpeg.exe"), FfprobePath = Path.Combine(tools, "ffprobe.exe"), UseRespawnPositionJoin = true,
            RemoveTelescopeSegments = true };
        var obs = new NativeFixtureObs();
        await using var recorder = new RecorderService(() => config, () => obs);
        typeof(AutoRecordModule).GetProperty(nameof(AutoRecordModule.Recorder))!.SetValue(module, recorder);
        void Invoke(string name, params object[] arguments) => typeof(AutoRecordModule).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(module, arguments);
        MapInfo Info(Level level) => (MapInfo)typeof(AutoRecordModule).GetMethod("Info", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(module, [level])!;
        async Task Ready(Func<bool> predicate)
        {
            for (int i = 0; i < 200; i++) {
                try { if (predicate()) return; }
                catch (FileNotFoundException) { /* The recording can start before its first manifest is published. */ }
                await Task.Delay(25);
            }
            throw new TimeoutException("Native F6 adapter fixture timed out.");
        }
        var notifications = new List<string>();
        recorder.Notification += n => { lock (notifications) notifications.Add(n.Key); };
        int Count(string key) { lock (notifications) return notifications.Count(k => k == key); }
        var firstSession = NativeSession(0, "A"); var first = NativeLevel(firstSession);
        recorder.Toggle(); await Ready(() => recorder.Status.Armed);
        module.SceneTransition(new Scene(), first);
        await Ready(() => recorder.Status.Recording);
        Invoke("AfterUpdate", first); await Task.Delay(30); Invoke("AfterUpdate", first);
        await Task.Delay(100); Invoke("AfterUpdate", first);
        var original = Info(first);
        Check(!original.Resuming && original.DebugResumeFrom == null, "An ordinary entry was treated as F6.");
        var firstManifest = Path.Combine(Path.GetDirectoryName(obs.Files[0])!, "..", "session.json");
        firstSession.Level = "B"; Invoke("AfterUpdate", first);
        await Ready(() => JsonFiles.ReadManifest(firstManifest).Maps.SingleOrDefault()?.Room == "B");
        Check(Count("saved") == 0 && !JsonFiles.ReadManifest(firstManifest).Maps.Single().SuccessfulClips.Any(),
            "Native room change with unchanged RespawnPoint triggered a save.");
        firstSession.Level = "A"; Invoke("AfterUpdate", first);
        await Ready(() => JsonFiles.ReadManifest(firstManifest).Maps.Single().Room == "A");
        Check(Count("saved") == 0, "Returning to the original room triggered a checkpoint.");
        Invoke("RequestManualCheckpoint", first);
        await Ready(() => Count("manual_saved") == 1);
        Check(JsonFiles.ReadManifest(firstManifest).Maps.Single().SuccessfulClips.Count() == 1 && Info(first).RespawnPointId == original.RespawnPointId,
            "Native manual point did not save or changed the actual respawn location.");
        Invoke("RequestManualCheckpoint", new object[] { null! });
        Check(module.TryTakeNotice(out var outsideWarning) && outsideWarning!.Key == "manual_unavailable", "Outside-map manual point produced no HUD warning.");
        var visiblePlayer = first.Tracker.GetEntity<Player>(); visiblePlayer.Visible = false;
        Invoke("RequestManualCheckpoint", first); visiblePlayer.Visible = true;
        Check(module.TryTakeNotice(out var invisibleWarning) && invisibleWarning!.Key == "manual_unavailable", "Invisible-player manual point produced no HUD warning.");
        Check(Count("manual_saved") == 1, "Native manual point saved during invisible gameplay or outside a level.");
        firstSession.RespawnPoint = new Vector2(30, 40); Invoke("AfterUpdate", first);
        await Ready(() => Count("saved") == 1);
        Check(JsonFiles.ReadManifest(firstManifest).Maps.Single().SuccessfulClips.Count() == 1,
            "A real native RespawnPoint change did not save the successful life.");
        firstSession.RespawnPoint = new Vector2(10, 20); Invoke("AfterUpdate", first);
        await Ready(() => Count("saved") == 2);

        async Task CheckTelescope(Type type)
        {
            var lookout = (Lookout)RuntimeHelpers.GetUninitializedObject(type);
            var baseline = new Entity();
            foreach (var field in typeof(Entity).GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                field.SetValue(lookout, field.GetValue(baseline));
            first.Add(lookout); first.Entities.UpdateLists();
            var active = typeof(Lookout).GetField("interacting", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var before = JsonFiles.ReadManifest(firstManifest).ExcludedIntervals.Count;
            var cameraPlayer = first.Tracker.GetEntity<Player>();
            // Use the actual game's camera-target property, including offsets
            // and an anchor that differs from simple player-centred framing.
            first.CameraOffset = new Vector2(25, 15);
            cameraPlayer.CameraAnchor = new Vector2(250, 150);
            cameraPlayer.CameraAnchorLerp = Vector2.One;
            Check(cameraPlayer.CameraTarget == new Vector2(250, 150), "Native camera anchor was not included in the normal target.");
            bool Excluding() => (bool)typeof(AutoRecordModule).GetField("telescopeActive", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(module)!;
            first.Camera.Position = cameraPlayer.CameraTarget + new Vector2(70, 40);
            active.SetValue(lookout, true);
            Check(TelescopeUsage.Active(first), "Active telescope was not detected: " + type.FullName);
            Invoke("AfterUpdate", first);
            Invoke("RequestManualCheckpoint", first);
            Check(module.TryTakeNotice(out var warning) && warning!.Key == "manual_unavailable", "Manual save accepted telescope camera footage.");
            active.SetValue(lookout, false);
            Invoke("AfterUpdate", first);
            Check(!TelescopeUsage.Active(first), "Idle telescope incorrectly excluded gameplay.");
            Check(Excluding(), "Telescope exclusion ended before the camera returned.");
            Invoke("RequestManualCheckpoint", first);
            Check(module.TryTakeNotice(out var returningWarning) && returningWarning!.Key == "manual_unavailable", "Manual save accepted returning-camera footage.");
            first.Camera.Position = cameraPlayer.CameraTarget + new Vector2(2, 2);
            Invoke("AfterUpdate", first);
            Check(Excluding(), "Camera tolerance used independent axes instead of radial distance.");
            first.Camera.Position = cameraPlayer.CameraTarget + new Vector2(1.5f, 0);
            Invoke("AfterUpdate", first);
            Check(Excluding(), "A single close camera frame ended the exclusion.");
            first.Camera.Position = cameraPlayer.CameraTarget + new Vector2(20, 0);
            Invoke("AfterUpdate", first);
            first.Camera.Position = cameraPlayer.CameraTarget + new Vector2(1.5f, 0);
            Invoke("AfterUpdate", first);
            Check(Excluding(), "An interrupted camera-return confirmation did not reset.");
            Invoke("AfterUpdate", first);
            Check(!Excluding(), "Camera within tolerance for two frames did not end the exclusion.");
            await Ready(() => JsonFiles.ReadManifest(firstManifest).ExcludedIntervals.Count == before + 1);
            first.Camera.Position += new Vector2(100, 0);
            Invoke("AfterUpdate", first);
            Check(!Excluding(), "Normal camera motion started a telescope exclusion.");

            var guard = new TelescopeUsage();
            bool Observe(double time) => guard.Update(first, cameraPlayer, 2, time);
            cameraPlayer.StateMachine.State = Player.StDummy;
            active.SetValue(lookout, true);
            Check(Observe(0) && Observe(120), "Long intentional viewing was capped.");
            active.SetValue(lookout, false);
            Check(Observe(121) && Observe(122), "Return wait ended early with a far camera.");
            Check(!Observe(121 + TelescopeUsage.ReturnLimitSeconds), "A mismatched camera held the exclusion past the return limit.");

            active.SetValue(lookout, true);
            Check(Observe(130), "Second view did not open an exclusion.");
            active.SetValue(lookout, false);
            Check(Observe(130.1), "Returning cuts ended before motion or restored camera.");
            cameraPlayer.StateMachine.State = Player.StDash;
            cameraPlayer.Position += new Vector2(3, 0);
            Check(!Observe(130.2), "First resumed dash was still excluded behind a distant camera.");

            active.SetValue(lookout, true);
            cameraPlayer.StateMachine.State = Player.StDummy;
            Check(Observe(140), "Third view did not open an exclusion.");
            firstSession.Level = "hidden-return";
            Check(!Observe(140.1) && !Observe(140.2), "Room return failed to close a stale telescope interaction.");
            firstSession.Level = "A";
            active.SetValue(lookout, false);
            cameraPlayer.StateMachine.State = Player.StNormal;
            Check(!Observe(140.3), "Releasing a stale telescope interaction opened another exclusion.");

            if (type == typeof(Lookout)) {
                static System.Collections.IEnumerable CameraTail() { yield return null; }
                var routine = new Coroutine(CameraTail().GetEnumerator());
                lookout.Add(routine);
                active.SetValue(lookout, true);
                Check(Observe(145), "Native lookout did not start an exclusion.");
                active.SetValue(lookout, false);
                first.Camera.Position = cameraPlayer.CameraTarget;
                Check(Observe(145.1) && Observe(145.2), "A close camera ended the exclusion while the native routine still owned it.");
                routine.Update(); routine.Update();
                Check(routine.Finished && Observe(145.3) && !Observe(145.4), "Native camera return did not settle after its routine completed.");
                lookout.Remove(routine);
            }

            if (type.DeclaringType?.GetMethod("RestoreCamera", BindingFlags.Static | BindingFlags.NonPublic) is { } restore) {
                var savedCamera = new Vector2(20, 25);
                active.SetValue(lookout, true);
                Check(Observe(150), "Portable view did not start.");
                var routine = new Coroutine((System.Collections.IEnumerator)restore.Invoke(null, [first, cameraPlayer, first.CameraLockMode, savedCamera])!);
                cameraPlayer.Add(routine);
                active.SetValue(lookout, false);
                first.Camera.Position = cameraPlayer.CameraTarget;
                Check(Observe(150.1) && Observe(150.2), "Camera distance overrode the active SpeedrunTool restore routine.");
                first.Camera.Position = savedCamera;
                routine.Update();
                Check(routine.Finished && !Observe(150.3), "Finishing the actual SpeedrunTool restore ignored its saved camera position.");
                cameraPlayer.Remove(routine);
            }

            active.SetValue(lookout, true);
            Invoke("AfterUpdate", first);
            var savedBefore = Count("saved");
            active.SetValue(lookout, false);
            firstSession.RespawnPoint = new Vector2(11, 20);
            cameraPlayer.Position += new Vector2(3, 0);
            Invoke("AfterUpdate", first);
            await Ready(() => Count("saved") == savedBefore + 1);
            var restored = JsonFiles.ReadManifest(firstManifest);
            var newExclusion = restored.ExcludedIntervals.Last();
            Check(!Excluding() && newExclusion.Reason == "telescope" && newExclusion.End == restored.Maps.Single().Attempts.Last().ConfirmedEnd,
                "The first resumed gameplay update failed to end the exclusion and accept the new respawn point.");
            firstSession.RespawnPoint = new Vector2(10, 20);
            Invoke("AfterUpdate", first);
            await Ready(() => Count("saved") == savedBefore + 2);
            cameraPlayer.CameraAnchorLerp = Vector2.Zero;
            first.CameraOffset = Vector2.Zero;
        }
        await CheckTelescope(typeof(Lookout));
        var speedrunZip = Path.Combine(Path.GetDirectoryName(typeof(Level).Assembly.Location)!, "Mods", "SpeedrunTool.zip");
        if (File.Exists(speedrunZip)) {
            var dll = Path.Combine(evidence, "SpeedrunTool-fixture.dll");
            using (var zip = System.IO.Compression.ZipFile.OpenRead(speedrunZip))
                System.IO.Compression.ZipFileExtensions.ExtractToFile(zip.GetEntry("SpeedrunTool.dll")!, dll, true);
            var assembly = System.Runtime.Loader.AssemblyLoadContext.Default.LoadFromAssemblyPath(dll);
            await CheckTelescope(assembly.GetType("Celeste.Mod.SpeedrunTool.Other.LookoutBuilder+PortableLookout", true)!);
            await CheckSpeedrunGuard(assembly);
        }
        async Task CheckSpeedrunGuard(Assembly assembly)
        {
            var slotsType = assembly.GetType("Celeste.Mod.SpeedrunTool.SaveLoad.SaveSlotsManager", true)!;
            var slotType = assembly.GetType("Celeste.Mod.SpeedrunTool.SaveLoad.SaveSlot", true)!;
            var managerType = assembly.GetType("Celeste.Mod.SpeedrunTool.SaveLoad.StateManager", true)!;
            var dictionary = (System.Collections.IDictionary)slotsType.GetField("Dictionary", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(null)!;
            var savedEntries = new List<(object Key, object Value)>();
            var enumerator = dictionary.GetEnumerator(); while (enumerator.MoveNext()) savedEntries.Add((enumerator.Key, enumerator.Value!));
            var state = RuntimeHelpers.GetUninitializedObject(managerType);
            var savedLevel = managerType.GetField("savedLevel", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var slot = RuntimeHelpers.GetUninitializedObject(slotType);
            slotType.GetField("StateManager")!.SetValue(slot, state);
            var oldSpawn = firstSession.RespawnPoint;
            try {
                dictionary.Clear(); dictionary.Add("fixture-saved-slot", slot);
                Check(!SpeedrunState.HasSave, "An empty SpeedrunTool slot paused recording.");
                savedLevel.SetValue(state, first);
                Check(SpeedrunState.HasSave, "The installed SpeedrunTool saved slot was not detected.");
                var saved = Count("saved");
                firstSession.RespawnPoint = new Vector2(90, 90); Invoke("AfterUpdate", first);
                await Ready(() => Count("saved") == saved + 1);
                Check(!module.Settings.SkipSavedStateRecording, "Saved-state protection was not opt-in.");
                module.Settings.SkipSavedStateRecording = true;
                Invoke("AfterUpdate", first);
                saved = Count("saved"); var manual = Count("manual_saved");
                firstSession.RespawnPoint = new Vector2(120, 120);
                firstSession.Strawberries.Add(new EntityID("A", 999));
                Invoke("AfterUpdate", first); Invoke("RequestManualCheckpoint", first);
                var healthy = Count("healthy") + 1; recorder.Diagnose(); await Ready(() => Count("healthy") >= healthy);
                Check(Count("saved") == saved && Count("manual_saved") == manual &&
                    !JsonFiles.ReadManifest(firstManifest).Maps.Single().Collected.Any(c => c.Contains("999", StringComparison.Ordinal)),
                    "Saved-state practice changed a native checkpoint, collectible or manual point.");
                var beforeLoad = Info(first);
                var copied = NativeSession(0, "A"); copied.RespawnPoint = firstSession.RespawnPoint;
                copied.Strawberries.UnionWith(firstSession.Strawberries);
                first.Session = copied; module._Session = new AutoRecordSession();
                Invoke("AfterUpdate", first);
                Check(Info(first).Key == beforeLoad.Key && Info(first).RouteId == beforeLoad.RouteId && obs.Files.Count == 1,
                    "A same-map SpeedrunTool session clone reset the recording route or created another project.");
                first.Session = firstSession; Invoke("AfterUpdate", first);
                savedLevel.SetValue(state, null);
                Check(!SpeedrunState.HasSave, "Clearing the SpeedrunTool state did not resume recording.");
                Invoke("AfterUpdate", first);
                healthy = Count("healthy") + 1; recorder.Diagnose(); await Ready(() => Count("healthy") >= healthy);
                Check(Count("saved") == saved, "Clearing a state retroactively saved a practice checkpoint or collectible.");
                firstSession.RespawnPoint = oldSpawn; firstSession.Strawberries.Remove(new EntityID("A", 999));
                Invoke("AfterUpdate", first); await Ready(() => Count("saved") == saved + 1);
                Check(JsonFiles.ReadManifest(firstManifest).ExcludedIntervals.Any(i => i.Reason == "speedrun-state"), "Practice exclusion did not persist.");
                Invoke("Toggle");
                var protectedNotice = false;
                while (module.TryTakeNotice(out var notice)) protectedNotice |= notice!.Key == "recording_protected";
                Check(protectedNotice && recorder.Status.Recording, "The native recording shortcut stopped the live capture or hid its warning.");
            } finally {
                module.Settings.SkipSavedStateRecording = false; firstSession.RespawnPoint = oldSpawn;
                firstSession.Strawberries.Remove(new EntityID("A", 999));
                dictionary.Clear(); foreach (var entry in savedEntries) dictionary.Add(entry.Key, entry.Value);
            }
            Console.WriteLine("PASS actual SpeedrunTool saved-state detection, opt-in guard, session-clone route preservation, no catch-up and Ctrl+O protection");
        }
        await Ready(() => JsonFiles.ReadManifest(firstManifest).ExcludedIntervals.Count >= 1);
        Check(!TelescopeUsage.Near(new(float.NaN, 0), Vector2.Zero, 2) &&
            !TelescopeUsage.Near(Vector2.Zero, new(0, float.PositiveInfinity), 2) &&
            !TelescopeUsage.Near(Vector2.Zero, Vector2.Zero, double.NaN) &&
            TelescopeUsage.Near(new(2, 0), Vector2.Zero, 2), "Invalid camera coordinates or tolerance boundary were accepted incorrectly.");
        Console.WriteLine("PASS original/SpeedrunTool telescope return: restore routine, radial tolerance, timeout, stale room return and same-frame gameplay checkpoint");

        // Feed real Player.Position through the beta adapter; the respawn must
        // not resolve until its existing visible-gameplay buffer has elapsed.
        typeof(Entity).GetProperty(nameof(Entity.Scene))!.SetValue(visiblePlayer, first);
        visiblePlayer.Position = new Vector2(10, 20); Invoke("AfterUpdate", first);
        await Task.Delay(30); visiblePlayer.Position = new Vector2(30, 40); Invoke("AfterUpdate", first);
        await Task.Delay(80); visiblePlayer.Position = new Vector2(80, 90); Invoke("AfterUpdate", first);
        Invoke("Die", visiblePlayer);
        await Ready(() => JsonFiles.ReadManifest(firstManifest).Maps.Single().Attempts[0].Clip!.PositionJoin?.Pending == true);
        visiblePlayer.Position = new Vector2(30, 40); Invoke("AfterUpdate", first);
        await Task.Delay(30); Invoke("AfterUpdate", first);
        Check(Count("join_matched") == 0, "Beta endpoint resolved before visible respawn stabilized.");
        await Task.Delay(130); Invoke("AfterUpdate", first);
        await Ready(() => Count("join_matched") == 1);
        var nativeJoin = JsonFiles.ReadManifest(firstManifest).Maps.Single().Attempts[0].Clip!.PositionJoin!;
        Check(nativeJoin is { Outcome: "matched", Distance: 0, Target.X: 10, Target.Y: 20, Selected.Position.X: 10, Selected.Position.Y: 20 } &&
            nativeJoin.Selected!.Time >= nativeJoin.JudgmentTime && nativeJoin.Selected.Time <= nativeJoin.SearchEnd,
            "Native beta join used the wrong coordinate system, room or search window.");
        await Task.Delay(50); Invoke("AfterUpdate", first);

        var editor = NativeScene(typeof(Celeste.Editor.MapEditor));
        module.SceneTransition(first, editor);
        await Ready(() => Count("debug_suspended") == 1);
        var suspended = JsonFiles.ReadManifest(Path.Combine(Path.GetDirectoryName(obs.Files[0])!, "..", "session.json"));
        Check(suspended.Maps.Single().DebugSuspended && suspended.Maps[0].SuccessfulClips.Any() && !recorder.Status.Recording,
            "The native Level -> MapEditor bridge did not seal a resumable live tail.");
        var loader = NativeScene(typeof(LevelLoader));
        module._Session = new AutoRecordSession(); // Everest can replace module session data.
        module.SceneTransition(editor, loader);
        var cancelled = NativeLevel(firstSession); // Esc uses the original Celeste Session object.
        module.SceneTransition(loader, cancelled);
        await Ready(() => recorder.Status.Recording);
        var cancelInfo = Info(cancelled);
        Check(cancelInfo.Key != original.Key && cancelInfo.DebugResumeFrom == original.Key && cancelInfo.RouteId == original.RouteId,
            "F6 cancel reused the closed map key or lost route identity on the same Session reference.");
        // Reopen F6 before the returned player becomes visible. There is no new
        // successful map visit yet, so retain the first suspension's identity.
        module.SceneTransition(cancelled, editor);
        await Ready(() => !recorder.Status.Recording);
        Check(Count("debug_suspended") == 1, "An invisible return replaced the original F6 suspension.");
        module._Session = new AutoRecordSession();
        module.SceneTransition(editor, loader); cancelled = NativeLevel(firstSession); module.SceneTransition(loader, cancelled);
        await Ready(() => recorder.Status.Recording);
        Check(Info(cancelled).DebugResumeFrom == original.Key, "A rapid second F6 discarded earlier footage.");
        Invoke("AfterUpdate", cancelled); await Task.Delay(30); Invoke("AfterUpdate", cancelled);
        Check(Count("debug_resumed") == 0, "F6 resumed before its visible-gameplay buffer elapsed.");
        await Task.Delay(130); Invoke("AfterUpdate", cancelled);
        await Ready(() => Count("debug_resumed") == 1);
        await Task.Delay(80); Invoke("AfterUpdate", cancelled);
        var cancelRun = JsonFiles.ReadManifest(Path.Combine(Path.GetDirectoryName(obs.Files.Last())!, "..", "session.json"));
        Check(cancelRun.Maps.Single().PrefixClips.Count == 1 && !cancelRun.Maps[0].Partial, "F6 cancel kept the failed live tail or marked an unchanged route partial.");

        module.SceneTransition(cancelled, editor);
        await Ready(() => Count("debug_suspended") == 2);
        var second = Info(cancelled);
        module._Session = new AutoRecordSession();
        var teleported = NativeLevel(NativeSession(0, "C"));
        module.SceneTransition(editor, loader);
        Invoke("Enter", teleported.Session, false); // A fresh-session entry is another supported Everest path.
        module.SceneTransition(loader, teleported);
        await Ready(() => recorder.Status.Recording);
        var teleportedInfo = Info(teleported);
        Check(teleportedInfo.Key != second.Key && teleportedInfo.DebugResumeFrom == second.Key && teleportedInfo.RouteId == original.RouteId,
            "F6 teleport/fresh-session entry did not restore the exact previous visit.");
        Invoke("AfterUpdate", teleported); await Task.Delay(140); Invoke("AfterUpdate", teleported);
        await Ready(() => Count("debug_resumed") == 2);
        await Task.Delay(80); Invoke("AfterUpdate", teleported);
        var teleportedRun = JsonFiles.ReadManifest(Path.Combine(Path.GetDirectoryName(obs.Files.Last())!, "..", "session.json"));
        Check(teleportedRun.Maps.Single().PrefixClips.Count == 1 && teleportedRun.Maps[0].Partial,
            "Native F6 teleport lost earlier visits or failed to label the skipped route.");
        var serialized = module.SerializeSession(7); module.DeserializeSession(7, serialized);
        Check(((AutoRecordSession)module._Session).RouteId == original.RouteId, "F6 continuation would not survive a subsequent Save and Quit.");

        module.SceneTransition(teleported, editor); await Ready(() => Count("debug_suspended") == 3);
        var other = NativeLevel(NativeSession(1, "other"));
        module._Session = new AutoRecordSession(); module.SceneTransition(editor, loader); module.SceneTransition(loader, other);
        var otherInfo = Info(other);
        Check(!otherInfo.Resuming && otherInfo.DebugResumeFrom == null && otherInfo.RouteId != original.RouteId,
            "F6 source leaked into another map.");
        // A save-slot change must reject the cached route before any MapStart.
        typeof(AutoRecordModule).GetField("pendingDebugMap", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(module, original);
        SaveData.Instance.FileSlot = 8;
        module._Session = new AutoRecordSession(); Invoke("Enter", firstSession, false);
        var slotInfo = Info(first);
        Check(!slotInfo.Resuming && slotInfo.DebugResumeFrom == null && slotInfo.RouteId != original.RouteId,
            "F6 source leaked into another save slot.");
        await recorder.StopAndWaitAsync();
        Check(obs.Directory == "original", "Native F6 bridge did not restore OBS's directory.");
        // Exercise the real GiveUp exit callback, then a new Everest Session
        // with no module route data, rather than only testing core MapExit.
        SaveData.Instance.FileSlot = 9;
        module._Session = new AutoRecordSession();
        var returnSession = NativeSession(0, "return-room");
        var returnLevel = NativeLevel(returnSession);
        Invoke("Enter", returnSession, false);
        recorder.Toggle(); await Ready(() => recorder.Status.Recording);
        Invoke("AfterUpdate", returnLevel); await Task.Delay(30); Invoke("AfterUpdate", returnLevel);
        var returnInfo = Info(returnLevel);
        var returnManifest = Path.Combine(Path.GetDirectoryName(obs.Files.Last())!, "..", "session.json");
        await Ready(() => JsonFiles.ReadManifest(returnManifest).Maps.Count == 1);
        recorder.Submit(new(GameEventKind.ManualCheckpoint, returnInfo, RecordClock.Now));
        await Ready(() => JsonFiles.ReadManifest(returnManifest).Maps.Single().SuccessfulClips.Any());
        typeof(AutoRecordModule).GetMethod("Exit", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(module,
            [returnLevel, null, LevelExit.Mode.GiveUp, returnSession, null]);
        await Ready(() => !recorder.Status.Recording);
        Check(JsonFiles.ReadManifest(returnManifest).Maps.Single() is { Suspended: true, Interruption: "return", Abandoned: false },
            "Native Return to Map discarded the successful route.");
        module._Session = new AutoRecordSession();
        var reentrySession = NativeSession(0, "return-room"); var reentryLevel = NativeLevel(reentrySession);
        Invoke("Enter", reentrySession, false); await Ready(() => recorder.Status.Recording);
        Invoke("AfterUpdate", reentryLevel); await Task.Delay(30); Invoke("AfterUpdate", reentryLevel);
        var reentryManifest = Path.Combine(Path.GetDirectoryName(obs.Files.Last())!, "..", "session.json");
        await Ready(() => recorder.ContinuationChoices.Count == 1);
        var returnChoice = recorder.ContinuationChoices.Single();
        var chosen = returnChoice.Candidates.Single();
        Check(chosen.RequiresChoice, "A new route without Everest session data silently reused older footage.");
        recorder.ChooseContinuation(returnChoice.Id, chosen.RunId, chosen.MapId);
        await Ready(() => JsonFiles.ReadManifest(reentryManifest).Maps.Any(m => m.PrefixClips.Count == 1));
        Check(Info(reentryLevel).RouteId == returnInfo.RouteId, "Restored native route was not written back into the module session.");
        typeof(AutoRecordModule).GetMethod("Exit", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(module,
            [reentryLevel, null, LevelExit.Mode.Restart, reentrySession, null]);
        await Ready(() => !recorder.Status.Recording);
        Check(JsonFiles.ReadManifest(reentryManifest).Maps.Single().Abandoned, "Native chapter restart was treated as Return to Map.");
        module._Session = new AutoRecordSession();
        var restartSession = NativeSession(0, "return-room"); var restartLevel = NativeLevel(restartSession);
        Invoke("Enter", restartSession, false); await Ready(() => recorder.Status.Recording);
        Invoke("AfterUpdate", restartLevel); await Task.Delay(30); Invoke("AfterUpdate", restartLevel);
        var restartManifest = Path.Combine(Path.GetDirectoryName(obs.Files.Last())!, "..", "session.json");
        await Ready(() => JsonFiles.ReadManifest(restartManifest).Maps.Count == 1);
        Check(Info(restartLevel).NewAttempt && JsonFiles.ReadManifest(restartManifest).Maps.Single().PrefixClips.Count == 0,
            "Explicit native restart rejoined its abandoned route.");
        var beforeGolden = obs.Files.Count;
        var goldenExit = (LevelExit)NativeScene(typeof(LevelExit));
        typeof(AutoRecordModule).GetMethod("Exit", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(module,
            [restartLevel, goldenExit, LevelExit.Mode.GoldenBerryRestart, restartSession, null]);
        module.SceneTransition(restartLevel, goldenExit);
        var nextLoader = NativeScene(typeof(LevelLoader));
        module.SceneTransition(goldenExit, nextLoader);
        var fresh = NativeSession(0, "return-room"); var freshLevel = NativeLevel(fresh);
        module._Session = new AutoRecordSession();
        Invoke("Enter", fresh, false); module.SceneTransition(nextLoader, freshLevel);
        Invoke("AfterUpdate", freshLevel); await Task.Delay(30); Invoke("AfterUpdate", freshLevel);
        await Ready(() => JsonFiles.ReadManifest(restartManifest).Maps.Any(m => m.GoldenRestarts == 1));
        Check(obs.Files.Count == beforeGolden && recorder.Status.Recording && Info(freshLevel).NewAttempt &&
            JsonFiles.ReadManifest(restartManifest).Maps.Single().PrefixClips.Count == 0, "Native golden restart reopened capture or retained a previous route.");
        await recorder.StopAndWaitAsync();
        Console.WriteLine("PASS native GoldenBerryRestart across LevelExit, loader and re-entry without OBS restart");
        Console.WriteLine("PASS native Return to Map resumes through a fresh session; explicit chapter restart remains a new attempt");
        Console.WriteLine("PASS native beta position joins after stable respawn, room/respawn judgments and F6 scene transitions, save persistence and isolation");
    }
    private sealed class NativeFixtureObs : IObsClient
    {
        public event Action<Exception>? Disconnected { add { } remove { } }
        public List<string> Files { get; } = [];
        public string Directory = "original";
        private bool active;
        public Task ConnectAsync(RecorderConfig config, CancellationToken token) => Task.CompletedTask;
        public Task<JsonElement> RequestAsync(string type, object? data = null, CancellationToken token = default)
        {
            object response = new { };
            switch (type) {
                case "GetVersion": response = new { availableRequests = new[] { "GetRecordStatus", "GetRecordDirectory", "SetRecordDirectory", "StartRecord", "StopRecord" } }; break;
                case "GetRecordStatus": response = new { outputActive = active, outputPaused = false, outputDuration = active ? 100 : 0 }; break;
                case "GetRecordDirectory": response = new { recordDirectory = Directory }; break;
                case "SetRecordDirectory": Directory = JsonSerializer.SerializeToElement(data).GetProperty("recordDirectory").GetString()!; break;
                case "StartRecord":
                    active = true; var raw = Path.Combine(Directory, "0.mkv"); File.WriteAllBytes(raw, [1, 2, 3]); Files.Add(raw); break;
                case "StopRecord": active = false; response = new { outputPath = Files.Last() }; break;
            }
            return Task.FromResult(JsonSerializer.SerializeToElement(response));
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
