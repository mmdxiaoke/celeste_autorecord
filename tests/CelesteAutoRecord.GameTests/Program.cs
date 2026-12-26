using System.Reflection;
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json;
using Celeste;
using Celeste.Mod;
using CelesteAutoRecord.Mod;
using CelesteAutoRecord.Core;

internal static partial class Program
{
    public static int Main(string[] args)
    {
        var game = Path.GetFullPath(args[0]);
        AssemblyLoadContext.Default.Resolving += (_, name) => {
            foreach (var folder in new[] { game, Path.Combine(game, "everest-lib") }) {
                var path = Path.Combine(folder, name.Name + ".dll");
                if (File.Exists(path)) return AssemblyLoadContext.Default.LoadFromAssemblyPath(path);
            }
            return null;
        };
        try { Run(Path.GetFullPath(args[1]), args.Length > 2 ? Path.GetFullPath(args[2]) : null); return 0; }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Run(string projectRoot, string? package)
    {
        var evidence = Path.Combine(projectRoot, "artifacts", "game-dialog", Guid.NewGuid().ToString("N"));
        var content = Path.Combine(evidence, "Content");
        var dialog = Path.Combine(content, "Dialog");
        Directory.CreateDirectory(dialog);
        typeof(Everest.Content).GetField("<PathContentOrig>k__BackingField", BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, content);
        var fallbackField = typeof(Dialog).GetField("FallbackLanguage", BindingFlags.Static | BindingFlags.NonPublic)!;

        // Run the installed Everest parser, not a copy of its regular expression.
        Language Parse(string name, string text)
        {
            var path = Path.Combine(dialog, name + ".txt");
            File.WriteAllText(path, "LANGUAGE=" + name + "\n" + text);
            SetLanguageField("LoadingLanguage", null);
            SetLanguageField("LoadOrigLanguage", true);
            SetLanguageField("LoadModLanguage", false);
            return Language.FromTxt(path);
        }

        var englishText = File.ReadAllText(Path.Combine(projectRoot, "mod", "Dialog", "English.txt"));
        var chineseText = File.ReadAllText(Path.Combine(projectRoot, "mod", "Dialog", "Simplified Chinese.txt"));
        var english = Parse("english", englishText);
        var chinese = Parse("simplified chinese", chineseText);
        fallbackField.SetValue(null, english);

        var legacy = Parse("legacy", "AUTORECORD_NOTICE_NOT_RECORDING = Recording is off.\n");
        Check(legacy.Dialog.Count == 0, "Legacy spaces before '=' did not reproduce the missing translation.");
        var oldToken = Parse("legacy-token", "AUTORECORD_NOTICE_SAVED= Saved: {0}\n");
        Check(oldToken.Cleaned["AUTORECORD_NOTICE_SAVED"] == "Saved: ", "Legacy brace token did not reproduce duration removal.");
        Console.WriteLine("PASS original localization failures reproduced with installed Everest");

        var panelHooks = new AutoRecordModule { _Settings = new AutoRecordSettings() };
        foreach (var method in new[] { "InstallPanels", "RemovePanels" })
            typeof(AutoRecordModule).GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(panelHooks, null);
        Console.WriteLine("PASS native MMHOOK chapter panel attach and detach");
        var timeline = new SelectionTimeline();
        timeline.View(1); timeline.Leave(); timeline.View(3); timeline.Start("second", 4);
        Check(timeline.Consume("second", 5, 0) == 3 && timeline.Consume("second", 6, 0) == null, "Selection reused or lost");
        timeline.View(1); timeline.Start("first", 4);
        Check(timeline.Consume("second", 5, 0) == null, "Mismatched area reused");
        timeline.View(1); timeline.Start("first", 40);
        Check(timeline.Consume("first", 41, 5) == 35, "Intro time limit");
        var stats = new StatisticsTail { Running = true, Menu = 0 };
        var sequence = AutoRecordModule.Observe(new[] {1,2}.GetEnumerator(), stats);
        Check(sequence.MoveNext() && stats.Ready(5, 1) == null && sequence.MoveNext() && !sequence.MoveNext(), "Stats sequence");
        stats.Draw(6);
        Check(stats.Ready(10, 1) == null, "Wall clock counted without rendered frames");
        stats.Draw(7);
        Check(stats.Ready(7, 1) == 7, "Rendered hold");
        Console.WriteLine("PASS cancelled, mismatched and limited selections, stats coroutine and final render hold");
        var keys = englishText.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line[..line.IndexOf('=')]).ToArray();
        Check(keys.Length == 114 && keys.Distinct().Count() == keys.Length, "Expected unique menu/status/progress/notification keys.");
        foreach (var language in new[] { english, chinese }) {
            Dialog.Language = language;
            foreach (var key in keys) {
                Check(language.Dialog.ContainsKey(key) && language.Cleaned.ContainsKey(key), "Parser missed " + language.Id + "/" + key);
                Check(RecorderText.Get(key) == Dialog.Clean(key), "Translation lookup failed: " + key);
                var formatted = RecorderText.Format(key, "00:01:23.4");
                Check(!formatted.Contains("%VALUE%", StringComparison.Ordinal), "Duration/pending token was not replaced: " + key);
                if (language.Cleaned[key].Contains("%VALUE%", StringComparison.Ordinal))
                    Check(formatted.Contains("00:01:23.4", StringComparison.Ordinal), "Cleaned duration lost: " + key);
            }
        }
        Dialog.Language = chinese;
        Check(RecorderText.Get("AUTORECORD_NOTICE_NOT_RECORDING").Contains("未开启录制", StringComparison.Ordinal), "Entering a map did not produce the Chinese recording warning.");
        Check(RecorderText.Format("AUTORECORD_PENDING", "3") == "待导出：3", "Pending export count was not displayed.");
        Check(RecorderText.Format("AUTORECORD_NOTICE_SAVED", "00:01:23.4") == "区间保存成功，本次时长：00:01:23.4", "Save duration was not displayed.");
        Check(RecorderText.Format("AUTORECORD_NOTICE_MANUAL_HINT", "Ctrl+P") == "对于特殊的房间，如果通过后没有重生点变化也没有实质的收集品（如：彩蛋面），请按Ctrl+P手动保存这段录像",
            "The special-room manual-save reminder was omitted or malformed.");
        Check(RecorderText.Format("AUTORECORD_NOTICE_MANUAL_HINT", "Alt+K").Contains("Alt+K", StringComparison.Ordinal), "Rebound manual shortcut was not reflected in the reminder.");
        var detail = "Path {source} has an unexpected {0} character";
        Check(RecorderText.Format("AUTORECORD_NOTICE_ERROR", detail).EndsWith(detail, StringComparison.Ordinal), "Error details were reinterpreted as a format string.");
        Console.WriteLine("PASS all Chinese/English menu, status and notice strings; durations and literal error details");

        Dialog.Language = new Language();
        Check(RecorderText.Get("AUTORECORD_NOTICE_NOT_RECORDING").StartsWith("This map", StringComparison.Ordinal), "An untranslated language did not use English.");
        fallbackField.SetValue(null, Dialog.Language);
        var missing = "AUTORECORD_NOTICE_NOT_RECORDING";
        Dialog.MissingDialogIds.Add(missing);
        var missingText = Dialog.Clean(missing);
        Check(missingText == "{" + missing + "}", "The crash's missing-ID placeholder was not reproduced.");
        var reproduced = false;
        try { _ = string.Format(missingText, ""); } catch (FormatException) { reproduced = true; }
        Check(reproduced, "The original HUD crash did not reproduce.");
        Check(RecorderText.Format(missing, "").StartsWith("This map", StringComparison.Ordinal), "Missing translations did not use the embedded fallback.");
        Check(RecorderText.Format("AUTORECORD_NOTICE_SAVED", "00:01:23.4").EndsWith("00:01:23.4", StringComparison.Ordinal), "Fallback duration lost.");
        Check(RecorderText.Get("AUTORECORD_NOTICE_UNKNOWN") == "AutoRecord", "Unknown notices do not have a safe fallback.");
        Dialog.Language.Dialog[missing] = "Malformed {translation}";
        Dialog.Language.Cleaned[missing] = "Malformed {translation}";
        Check(RecorderText.Format(missing, "") == "Malformed {translation}", "A malformed translation could still crash formatting.");
        Dialog.Language = null;
        Check(RecorderText.Get("AUTORECORD_IDLE") == "AutoRecord: OFF", "Early HUD text without a language should be safe.");
        Console.WriteLine("PASS exact reported FormatException reproduced; missing/malformed/early translations now safe");
        TestInputContext();
        TestGameplayAdapter();
        // Earlier fallback tests deliberately leave Dialog.Language unset.
        // Native OnOff controls also use the game's ordinary on/off strings.
        Dialog.Language = chinese;
        fallbackField.SetValue(null, english);
        foreach (var (key, value) in new[] { ("OPTIONS_OFF", "Off"), ("OPTIONS_ON", "On") }) {
            english.Dialog[key] = value; english.Cleaned[key] = value;
        }
        TestScopeAndDisplay(evidence);
        TestConfigurationTools(evidence, projectRoot, package);
        Dialog.Language = chinese;
        if (package != null) { TestDebugMapAdapter(evidence, package); TestCompletionEnding(evidence, package); }

        File.WriteAllText(Path.Combine(evidence, "report.json"), JsonSerializer.Serialize(new {
            GameAssembly = typeof(Dialog).Assembly.Location,
            ParsedKeysPerLanguage = keys.Length,
            Languages = new[] { "english", "simplified chinese" },
            ReportedCrashReproduced = true,
            FixedFormattingPassed = true,
            VisibleRespawnAndCollectionAdapterPassed = true,
            ModuleSessionPersistencePassed = true,
            LobbyClassificationAndConfirmationPassed = true,
            MinimalDisplayPassed = true,
            ProgressAndEtaInMinimalDisplayPassed = true,
            CompletionAndExitSceneOverlayAttachmentPassed = true,
            F6SceneTransitionAndRouteRestorationPassed = package != null,
            CompletionArtworkAndEndBufferPassed = package != null,
            ArchiveExtractionAndConfigurationLaunchPassed = true,
            ConfigurationFormConstructionAndSavePassed = true,
            ChildFailureNoticeAndPasswordRedactionPassed = true,
            Package = package,
            InteractiveGameplayTested = false
        }, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine("Evidence: " + evidence);
    }

    private static void TestConfigurationTools(string evidence, string projectRoot, string? package)
    {
        if (!OperatingSystem.IsWindows()) return;
        var settingsRoot=Path.Combine(evidence,"configuration with spaces"); Directory.CreateDirectory(settingsRoot);
        var realPackage = package != null;
        if(package==null) {
            package=Path.Combine(settingsRoot,"legacy-backslash.zip");
            using var zip=ZipFile.Open(package,ZipArchiveMode.Create);
            foreach(var name in new[]{"Configure.ps1","Setup.ps1"}) {
                using var target=zip.CreateEntry(@"tools\"+name).Open();
                using var source=File.OpenRead(Path.Combine(projectRoot,"mod","tools",name)); source.CopyTo(target);
            }
        }
        var module=new AutoRecordModule { Metadata=new EverestModuleMetadata { Name="CelesteAutoRecord", Version=new Version(1,3,1), PathArchive=package } };
        var tools=module.PrepareToolsAt(settingsRoot);
        foreach(var name in new[]{"Configure.ps1","Setup.ps1"}) Check(File.Exists(Path.Combine(tools,name)),"Production archive extraction lost "+name);
        foreach(var name in new[]{"ffmpeg.exe","ffprobe.exe"}) {
            var tool=Path.Combine(tools,name);
            if(!File.Exists(tool)) File.WriteAllText(tool,"fixture tool placeholder");
            else MediaExporter.ProcessAsync(tool,["-version"],default).GetAwaiter().GetResult();
        }
        if(realPackage) {
            foreach(var name in new[]{"ProcessVideo.ps1","RemoveBlackFrames.ps1", "runtime/dotnet.exe", "worker/CelesteAutoRecord.Cli.dll"})
                Check(File.Exists(Path.Combine(tools,name)),"Packaged background processor lost "+name);
            var runtimes = MediaExporter.ProcessAsync(Path.Combine(tools,"runtime","dotnet.exe"),["--list-runtimes"],default).GetAwaiter().GetResult();
            Check(runtimes.Contains("Microsoft.NETCore.App 8.",StringComparison.Ordinal),"Private runtime could not launch.");
            MediaExporter.ProcessAsync(Path.Combine(tools,"runtime","dotnet.exe"),[Path.Combine(tools,"worker","CelesteAutoRecord.Cli.dll"),"--help"],default).GetAwaiter().GetResult();
        }
        var configPath=Path.Combine(settingsRoot,"config with spaces.json");
        var expected=new RecorderConfig { TimingMode = "Manual", CalibrateAudio = false, OutputDirectory=Path.Combine(settingsRoot,"export folder"), ObsPort=4477, ObsPassword="fixture-private-password",
            FfmpegPath=Path.Combine(tools,"ffmpeg.exe"), FfprobePath=Path.Combine(tools,"ffprobe.exe"), BlackPixelThreshold=0.03, BlackPictureThreshold=0.96, CaptureOffsetMs=650, SyncObsClock=false, TelescopeCameraTolerancePixels=3.5, RemoveTelescopeSegments=true, CleanRawAfterExport=true, CompletionBufferMs=1250, SuspendAsDeath=false };
        JsonFiles.Save(configPath,expected);
        var obsPath=Path.Combine(settingsRoot,"obs-fixture.json"); File.WriteAllText(obsPath,"{\"server_enabled\":false}");
        void RunForm(string path, string mode) {
            var start=ConfigurationLauncher.CreateStartInfo(tools,path);
            foreach(var argument in new[]{"-TestMode",mode,"-ObsConfigPath",obsPath}) start.ArgumentList.Add(argument);
            using var process=Process.Start(start)!;
            var error=process.StandardError.ReadToEndAsync(); var output=process.StandardOutput.ReadToEndAsync();
            try { process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20)).GetAwaiter().GetResult(); }
            catch { if(!process.HasExited) process.Kill(true); throw; }
            Check(process.ExitCode==0,"Packaged configuration "+mode+" failed: "+error.GetAwaiter().GetResult());
            Check(output.GetAwaiter().GetResult().Contains("PASS configuration",StringComparison.Ordinal),"Configuration smoke test did not execute.");
        }
        var defaultsPath=Path.Combine(settingsRoot,"fresh defaults.json");
        RunForm(defaultsPath,"Save");
        var defaults=RecorderConfig.Load(defaultsPath);
        Check(defaults.CalibrateAudio, "New recordings should calibrate audio by default.");
        Check(defaults.BlackPictureThreshold==0.975 && defaults.CompletionBufferMs==5000 && defaults.SuspendAsDeath && !defaults.CleanRawAfterExport && !defaults.RemoveTelescopeSegments && defaults.RespawnDelayMs==0 && defaults.DeathGuardMs==0 && defaults.TimingMode=="Automatic" && defaults.IgnoreQuickRoomReturns,"Fresh configuration form disagrees with the new recording defaults.");
        foreach(var mode in new[]{"Construct","Save"}) RunForm(configPath,mode);
        var saved=RecorderConfig.Load(configPath);
        Check(!saved.CalibrateAudio, "Form save lost the audio calibration opt-out.");
        Check(saved.OutputDirectory==expected.OutputDirectory && saved.ObsPort==4477 && saved.ObsPassword==expected.ObsPassword &&
            saved.RemoveBlackFrames && saved.BlackPixelThreshold==0.03 && saved.BlackPictureThreshold==0.96 && saved.CaptureOffsetMs==650 && !saved.SyncObsClock && saved.TelescopeCameraTolerancePixels==3.5 && saved.RemoveTelescopeSegments && saved.CleanRawAfterExport && saved.CompletionBufferMs==1250 && !saved.SuspendAsDeath,"Form save lost OBS, output or advanced timing/black/sync/camera/telescope/suspension settings.");
        // Force a child startup failure in the extracted fixture, without ever
        // opening a window or touching the user's configuration/OBS settings.
        File.WriteAllText(Path.Combine(tools,"Configure.ps1"),"Write-Error 'fixture failure fixture-private-password'; exit 7",new System.Text.UTF8Encoding(true));
        var notices=new List<Notice>(); ConfigurationLauncher.OpenAsync(tools,configPath,notices.Add).WaitAsync(TimeSpan.FromSeconds(20)).GetAwaiter().GetResult();
        Check(notices is [{ Error:true }] && notices[0].Detail.Contains("fixture failure",StringComparison.Ordinal) &&
            !notices[0].Detail.Contains(expected.ObsPassword,StringComparison.Ordinal),"Child failure was silent or leaked the OBS password.");
        Console.WriteLine("PASS production ZIP extraction, configuration launch/form/save, visible failure notice and secret redaction");
    }

    private static void TestGameplayAdapter()
    {
        // These objects exercise the installed game's public state fields and
        // predicates without constructing a graphics device or loading a map.
        var level = (Level)RuntimeHelpers.GetUninitializedObject(typeof(Level));
        var player = (Player)RuntimeHelpers.GetUninitializedObject(typeof(Player));
        player.Visible = true;
        Check(GameplayVisibility.CanStart(level, player), "Visible player was rejected.");
        var wipe = (FadeWipe)RuntimeHelpers.GetUninitializedObject(typeof(FadeWipe));
        level.Wipe = wipe;
        wipe.WipeIn = true;
        foreach (var percent in new[] { 0f, 0.5f, 0.99f }) {
            wipe.Percent = percent;
            Check(!GameplayVisibility.CanStart(level, player), "Recording began before the respawn mask cleared.");
        }
        wipe.Percent = 1;
        Check(GameplayVisibility.CanStart(level, player), "Recording did not begin after the respawn mask cleared.");
        wipe.WipeIn = false;
        wipe.Completed = true;
        Check(!GameplayVisibility.CanStart(level, player), "Outgoing black screen was considered visible.");
        level.Wipe = null;
        player.Visible = false;
        Check(!GameplayVisibility.CanStart(level, player), "Invisible respawn player was considered visible.");
        player.Visible = true;
        level.Paused = true;
        Check(!GameplayVisibility.CanStart(level, player), "Pause menu was considered a respawn start.");
        Check(!GameplayVisibility.CanStart(level, null), "Missing player was considered visible.");
        var gate = new VisibleStartGate();
        Check(!gate.Ready(true, 0, 120), "Player.Added could start recording immediately.");
        Check(!gate.Ready(false, 0.02, 120), "A wipe created after Added was ignored.");
        Check(!gate.Ready(true, 1, 120) && !gate.Ready(true, 1.1, 120) && gate.Ready(true, 1.13, 120), "Respawn visibility buffer failed.");
        gate.Reset();
        Check(!gate.Ready(true, 2, 0) && gate.Ready(true, 2.02, 0), "Initial start was not deferred until stable updates.");
        Check(gate.StartTime(0) == 2, "Stable confirmation discarded the first visible frame.");
        gate.Reset(); gate.Ready(true, 3, 0); gate.Ready(false, 3.01, 0); gate.Ready(true, 4, 0); gate.Ready(true, 4.02, 0);
        Check(gate.StartTime(0) == 4 && gate.StartTime(100) == 4.1, "Interrupted visibility or explicit buffer was backfilled incorrectly.");
        var cue = AudioSyncCalibration.CuePcm();
        var pcm = new byte[AudioSyncCalibration.Rate * 4];
        cue.CopyTo(pcm, 0);
        Check(AudioSyncCalibration.Detect(pcm, 0) is >= -.005 and <= .005, "Generated calibration sound not recognized at zero lag.");
        Array.Clear(pcm);
        Check(AudioSyncCalibration.Detect(pcm, 0) == null, "Silence changed audio timing.");
        cue.CopyTo(pcm, 0);
        Array.Clear(pcm, AudioSyncCalibration.Rate * 2, cue.Length - AudioSyncCalibration.Rate * 2);
        Check(AudioSyncCalibration.Detect(pcm, 0) == null, "Truncated cue changed audio timing.");
        var calibration = new CaptureCalibrationDisplay();
        level.Paused = false; level.Frozen = false; calibration.Begin(); calibration.Update(level);
        calibration.GameUpdated(10); calibration.MarkerRendered(10.025);
        Check(calibration.Snapshot().Single() is { GameTime: 10, RenderTime: 10.025 }, "Calibration used a different timestamp phase from gameplay telemetry.");
        Check(level.Frozen && !level.Paused && calibration.Active, "Calibration did not independently freeze the actual native level.");
        calibration.End(); calibration.Update(level);
        Check(!level.Frozen && !level.Paused, "Calibration left its native level frozen or paused.");
        level.Paused = true; calibration.Begin(); calibration.Update(level); calibration.End(); calibration.Update(null);
        Check(level.Paused, "Calibration unpaused the player's existing pause menu.");
        calibration.Begin(); calibration.Update(level); level.Paused = false; calibration.Update(level); calibration.End(); calibration.Update(null);
        Check(!level.Frozen && !level.Paused, "Closing the pause menu during calibration left an orphaned pause.");
        level.Frozen = true; calibration.Begin(); calibration.Update(level); calibration.End(); calibration.Update(null);
        Check(level.Frozen, "Calibration removed a pre-existing game freeze.");
        Check(typeof(AutoRecordSettings).GetProperty("ManualSave") == null && typeof(AutoRecordSettings).GetProperty("ToggleRecording") == null, "Old hotkeys still exposed.");
        var binding = typeof(AutoRecordSettings).GetProperty("RecordingCombination")!.CustomAttributes.Single(a => a.AttributeType.Name == "DefaultButtonBindingAttribute");
        var defaults = binding.ConstructorArguments.SelectMany(a => a.Value is IEnumerable<CustomAttributeTypedArgument> values ? values : []).Where(a => a.ArgumentType == typeof(Microsoft.Xna.Framework.Input.Keys)).Select(a => (Microsoft.Xna.Framework.Input.Keys)(int)a.Value!).ToArray();
        var ctrl = Microsoft.Xna.Framework.Input.Keys.LeftControl;
        var o = Microsoft.Xna.Framework.Input.Keys.O;
        Check(defaults.SequenceEqual(new[] { ctrl, o }), "Default recording chord is not Ctrl+O.");
        var chord = new RecordingChord();
        var down = new HashSet<Microsoft.Xna.Framework.Input.Keys>();
        Check(!chord.Pressed(defaults, down.Contains), "Idle chord triggered.");
        down.Add(o); Check(!chord.Pressed(defaults, down.Contains), "O alone triggered recording.");
        down.Add(Microsoft.Xna.Framework.Input.Keys.RightControl);
        Check(chord.Pressed(defaults, down.Contains) && !chord.Pressed(defaults, down.Contains), "Right Ctrl / reverse order / held suppression failed.");
        down.Clear(); Check(!chord.Pressed(defaults, down.Contains), "Release triggered recording.");
        down.Add(ctrl); down.Add(o); Check(chord.Pressed(defaults, down.Contains), "Left Ctrl+O did not trigger again.");
        down.Clear(); chord.Pressed(defaults, down.Contains);
        var custom = new[] { Microsoft.Xna.Framework.Input.Keys.LeftAlt, Microsoft.Xna.Framework.Input.Keys.LeftShift, Microsoft.Xna.Framework.Input.Keys.P };
        down.UnionWith(custom); Check(chord.Pressed(custom, down.Contains), "Three-key custom chord failed.");
        var deserializer = typeof(Everest).Assembly.GetType("Celeste.Mod.YamlHelper")!.GetField("Deserializer")!.GetValue(null)!;
        var deserialize = deserializer.GetType().GetMethods().Single(m => m.Name == "Deserialize" && !m.IsGenericMethod &&
            m.GetParameters() is { Length: 2 } p && p[0].ParameterType == typeof(TextReader) && p[1].ParameterType == typeof(Type));
        var migratedSettings = (AutoRecordSettings)deserialize.Invoke(deserializer,
            [new StringReader("ToggleRecording:\n  Keys: [F8]\nManualSave:\n  Keys: [F9]\nRecordingKey:\n  Keys: [F10]\nShowStatus: false\n"), typeof(AutoRecordSettings)])!;
        Check(!migratedSettings.ShowStatus, "Old key settings prevented loading the remaining preferences.");
        Check(migratedSettings.RecordingCombination.Keys.SequenceEqual(new[] { ctrl, o }), "Old F10 binding overrode the new Ctrl+O default.");
        Check(migratedSettings.ManualCheckpointCombination.Keys.SequenceEqual(new[] { ctrl, Microsoft.Xna.Framework.Input.Keys.P }), "Legacy settings did not gain the Ctrl+P default.");

        var session = (Session)RuntimeHelpers.GetUninitializedObject(typeof(Session));
        session.Strawberries = [new EntityID("before", 1)];
        session.Keys = [];
        session.SummitGems = new bool[6];
        var tracker = new CollectibleTracker();
        tracker.Reset(session);
        Check(!tracker.TakeNew(session).Any(), "Previously collected items triggered new saves on resume.");
        session.Strawberries.Add(new EntityID("room", 2));
        session.Keys.Add(new EntityID("room", 3));
        session.Cassette = session.HeartGem = session.SummitGems[2] = true;
        var items = tracker.TakeNew(session).ToArray();
        Check(items.Length == 5 && items.Contains("strawberry:room:2") && items.Contains("key:room:3") &&
            items.Contains("cassette") && items.Contains("heart") && items.Contains("summit:2"), "Confirmed collection fields were not detected.");
        Check(!tracker.TakeNew(session).Any(), "A collection was saved repeatedly.");

        var module = new AutoRecordModule {
            Metadata = new EverestModuleMetadata { Name = "CelesteAutoRecord", Version = new Version(0, 2, 0) },
            _Session = new AutoRecordSession { Sid = "test/map:Normal" }
        };
        var routeId = ((AutoRecordSession)module._Session).RouteId;
        var serialized = module.SerializeSession(3);
        Check(serialized is { Length: > 0 }, "Everest did not serialize the recording route ID.");
        module.DeserializeSession(3, serialized);
        Check(((AutoRecordSession)module._Session).RouteId == routeId, "Save and Quit did not preserve the recording route ID.");
        module.DeserializeSession(3, null);
        Check(((AutoRecordSession)module._Session).RouteId != routeId, "Fresh map/restart reused another recording route.");
        Console.WriteLine("PASS installed game visibility/collection APIs and Everest session persistence/reset");
    }

    private static void SetLanguageField(string name, object? value) => typeof(Language).GetField(name, BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, value);
    private static void TestScopeAndDisplay(string evidence)
    {
        var settings = new AutoRecordSettings();
        Check(!settings.SkipSavedStateRecording && settings.CleanupCombination.Keys.Count == 0 && settings.CleanupCombination.Buttons.Count == 0,
            "Practice filtering should be opt-in and material cleanup should be unbound by default.");
        Check(settings.Mode == RecordingMode.ModeA && settings.UseRespawnPositionJoin, "Mode A was not enabled by default.");
        var modeRecorder = new RecorderService(() => new RecorderConfig());
        try {
            var modeModule = new AutoRecordModule { _Settings = settings };
            typeof(AutoRecordModule).GetProperty(nameof(AutoRecordModule.Recorder))!.SetValue(modeModule, modeRecorder);
            var candidate = new ContinuationCandidate("run", "map", "2026-10-26 10:00 · 00:02:00", 120, false, false, 0, true);
            typeof(RecorderService).GetField("choices", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(modeRecorder,
                new[] { new RecorderService.ContinuationChoice("choice", "Test map", new[] { candidate }) });
            foreach (var name in new[] { "PauseUpdate", "HUD" }) {
                var tag = typeof(Celeste.Tags).GetField(name)!;
                if (tag.GetValue(null) == null) tag.SetValue(null, new Monocle.BitTag("fixture-resume-" + name));
            }
            var recoveryMenu = new TextMenu { BatchMode = true };
            modeModule.AddContinuationChoices(recoveryMenu);
            Check(recoveryMenu.Items.Count == 3 && recoveryMenu.Items[0] is TextMenu.Slider recoveryOption &&
                recoveryOption.Values.Single().Item1 == candidate.Label && !recoveryMenu.Items[1].Disabled,
                "Native continuation selection did not expose its choices and explicit actions.");
            foreach (var key in new[] { "resumed", "resume_choice", "resume_rollback" })
                Check(NoticeVisibility.ShouldShow(new Notice(key), true), "Minimal display hid the continuation result or choice.");
            typeof(RecorderService).GetField("choices", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(modeRecorder,
                new[] { new RecorderService.ContinuationChoice("missing", "Test map", Array.Empty<ContinuationCandidate>()) });
            var missingMenu = new TextMenu { BatchMode = true };
            modeModule.AddContinuationChoices(missingMenu);
            Check(missingMenu.Items.Count == 3 && missingMenu.Items[0].Disabled && missingMenu.Items[1].Disabled && !missingMenu.Items[2].Disabled,
                "Missing history broke the continuation menu or disabled the separate export option.");
            var option = modeModule.CreateRecordingModeOption();
            Check(option.Values.Count == 2 && option.Index == 0 && !option.Disabled &&
                option.Values[0].Item1 == RecorderText.Get("AUTORECORD_MODE_A") && option.Values[1].Item1 == RecorderText.Get("AUTORECORD_MODE_B"),
                "Native mode menu is missing the two localized choices or default.");
            option.OnValueChange(1);
            Check(settings.Mode == RecordingMode.ModeB && !settings.UseRespawnPositionJoin && modeModule.CreateRecordingModeOption().Index == 1,
                "Native mode selector did not activate mode B.");
            settings.UseRespawnPositionJoin = true;
            Check(settings.Mode == RecordingMode.ModeA, "Legacy settings did not migrate the old mode choice.");
            settings.UseRespawnPositionJoin = false;
            Check(settings.Mode == RecordingMode.ModeB, "Legacy fallback mode was not preserved.");
            option.OnValueChange(0);
            Check(settings.UseRespawnPositionJoin, "Native mode selector did not restore mode A.");
            var retentionPath = Path.Combine(evidence, "retention", "config.json");
            Check(modeModule.CreateRetentionOption(retentionPath).Index == 1, "Keep originals did not default on.");
            JsonFiles.Save(retentionPath, new RecorderConfig { TimingMode = "Manual", CleanRawAfterExport = true, SuspendAsDeath = false, ObsPassword = "fixture-retention-secret", CompletionBufferMs = 1500 });
            var retention = modeModule.CreateRetentionOption(retentionPath);
            retention.OnValueChange(true);
            var retained = RecorderConfig.Load(retentionPath);
            Check(!retained.CleanRawAfterExport && !retained.SuspendAsDeath && retained.ObsPassword == "fixture-retention-secret" && retained.CompletionBufferMs == 1500 &&
                modeModule.CreateRetentionOption(retentionPath).Index == 1, "Native retention menu failed to persist or overwrote advanced/connection settings.");
            retention.OnValueChange(false);
            Check(RecorderConfig.Load(retentionPath).CleanRawAfterExport && modeModule.CreateRetentionOption(retentionPath).Index == 0,
                "Turning retention off did not restore the shared cleanup preference.");
            void Notice(string key) => typeof(AutoRecordModule).GetMethod("OnNotice", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(modeModule, [new Notice(key)]);
            Notice("armed");
            typeof(RecorderService).GetField("status", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(modeRecorder, new RecorderStatus(true, true, "recording"));
            settings.HideAllWhileRecording = true;
            foreach (var key in new[] { "started", "manual_saved", "finish_confirm", "error", "completed" }) Notice(key);
            Check(modeModule.HideRecordingInfo && !modeModule.TryTakeNotice(out _), "Recording hide mode retained notices, confirmations or warnings.");
            Check(modeModule.CreateRetentionOption(retentionPath).Disabled, "Retention menu changed an active capture's cleanup policy.");
            var hiddenHud = (RecorderHud)RuntimeHelpers.GetUninitializedObject(typeof(RecorderHud));
            typeof(RecorderHud).GetField("module", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(hiddenHud, modeModule);
            hiddenHud.Render(); // Hidden render must not touch fonts/graphics, including processing progress.
            settings.HideAllWhileRecording = false;
            Check(!modeModule.HideRecordingInfo, "Disabling hide mode did not restore live information.");
            settings.HideAllWhileRecording = true;
            typeof(RecorderService).GetField("status", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(modeRecorder, new RecorderStatus(true, false, "waiting"));
            Notice("completed");
            Check(!modeModule.HideRecordingInfo && modeModule.TryTakeNotice(out var completed) && completed!.Key == "completed" && !modeModule.TryTakeNotice(out _),
                "After recording stopped, notifications stayed hidden or suppressed recording notices reappeared.");
            settings.HideAllWhileRecording = false;
        } finally { modeRecorder.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
        Check(!settings.RecordMenusAndLobbies && settings.MinimalDisplay && !settings.HideAllWhileRecording, "Capture/minimal/hidden display defaults are incorrect.");
        Check(settings.FinishCombination.Keys.SequenceEqual(new[] { Microsoft.Xna.Framework.Input.Keys.LeftControl, Microsoft.Xna.Framework.Input.Keys.F }), "Default finish chord is not Ctrl+F.");
        var binding = typeof(AutoRecordSettings).GetProperty("FinishCombination")!.GetCustomAttribute<DefaultButtonBindingAttribute>()!;
        Check(binding.Keys.SequenceEqual(settings.FinishCombination.Keys), "Everest finish binding differs from initialized defaults.");
        var manualBinding = typeof(AutoRecordSettings).GetProperty("ManualCheckpointCombination")!.GetCustomAttribute<DefaultButtonBindingAttribute>()!;
        Check(settings.ManualCheckpointCombination.Keys.SequenceEqual(new[] { Microsoft.Xna.Framework.Input.Keys.LeftControl, Microsoft.Xna.Framework.Input.Keys.P }) &&
            manualBinding.Keys.SequenceEqual(settings.ManualCheckpointCombination.Keys), "Default manual chord is not Ctrl+P.");
        var manualChord = new RecordingChord();
        var held = new HashSet<Microsoft.Xna.Framework.Input.Keys> { Microsoft.Xna.Framework.Input.Keys.P };
        Check(!manualChord.Pressed(manualBinding.Keys, held.Contains), "P alone saved a manual point.");
        held.Add(Microsoft.Xna.Framework.Input.Keys.RightControl);
        Check(manualChord.Pressed(manualBinding.Keys, held.Contains) && !manualChord.Pressed(manualBinding.Keys, held.Contains), "Right Ctrl+P or held-chord suppression failed.");
        held.Remove(Microsoft.Xna.Framework.Input.Keys.P); manualChord.Pressed(manualBinding.Keys, held.Contains);
        held.Add(Microsoft.Xna.Framework.Input.Keys.P);
        Check(manualChord.Pressed(manualBinding.Keys, held.Contains), "A released/repressed Ctrl+P did not save again.");
        Check(RecordingChord.Describe(manualBinding.Keys, []) == "Ctrl+P", "Manual reminder shortcut label is incorrect.");
        var confirm = new FinishConfirmation();
        Check(!confirm.Press("first", 0) && confirm.Press("first", 1), "Double confirmation did not confirm.");
        Check(!confirm.Press("first", 2) && !confirm.Press("second", 3), "Confirmation carried across maps.");
        Check(!confirm.Press("second", 8) && confirm.Press("second", 9), "Expired confirmation did not require a new first press.");
        confirm.Press("first", 10); confirm.Reset();
        Check(!confirm.Press("first", 11), "Reset/death/toggle did not cancel confirmation.");
        foreach (var key in new[] { "armed", "started", "ended", "stopped", "merging", "completed", "completed_partial", "completed_user", "not_recording", "resume_missing", "partial", "finish_confirm", "cleanup_deferred", "debug_suspended", "debug_resumed", "manual_hint", "manual_saved", "manual_unavailable", "recording_protected", "practice_paused", "practice_resumed", "cleanup_done", "cleanup_partial" })
            Check(NoticeVisibility.ShouldShow(new Notice(key), true), "Minimal display hid essential notice: " + key);
        foreach (var key in new[] { "saved", "connecting", "healthy", "configured" })
            Check(!NoticeVisibility.ShouldShow(new Notice(key), true) && NoticeVisibility.ShouldShow(new Notice(key), false), "Minimal/full notice policy failed: " + key);
        Check(NoticeVisibility.ShouldShow(new Notice("future-warning", Error: true), true), "Minimal display hid a new error.");
        Check(NoticeVisibility.ShouldRender(new Notice("started"), true, false) &&
            !NoticeVisibility.ShouldRender(new Notice("saved"), true, true) &&
            NoticeVisibility.ShouldRender(new Notice("finish_confirm"), false, false), "Minimal/confirmation notices were suppressed by old preferences.");
        Check(new[] { "manual_hint", "manual_saved", "manual_unavailable" }.All(key => NoticeVisibility.ShouldRender(new Notice(key), true, false) && NoticeVisibility.ShouldRender(new Notice(key), false, false)),
            "Manual feedback/reminder was suppressed by disabled notice preferences.");
        Check(ProcessingDisplay.ShouldRender(true, false, false, 1) && !ProcessingDisplay.ShouldRender(true, true, true, 0),
            "Minimal mode hid ongoing progress or retained it after completion.");
        var progress = ProcessingDisplay.Build(new ProcessingView("cutting", "encoding", "Test map", 0.42, 91, 10, 2, false));
        Check(progress.Heading.Contains("42%", StringComparison.Ordinal) && progress.Heading.Contains("Test map", StringComparison.Ordinal) &&
            progress.Detail.Contains("02:00", StringComparison.Ordinal) && progress.Detail.Contains("2", StringComparison.Ordinal), "Progress percentage, rounded ETA or queue count was omitted.");
        var queue = ProcessingDisplay.Build(new ProcessingView("waiting", "encoding", "Queued", 0.9, 5, 0, 0, false));
        Check(!queue.Heading.Contains('%') && queue.Fraction == null && !queue.Detail.Contains("00:05", StringComparison.Ordinal), "Queue wait displayed a fictitious progress or ETA.");
        var estimating = ProcessingDisplay.Build(new ProcessingView("cutting", "preparing", "", null, null, 0, 0, false));
        Check(estimating.Detail == RecorderText.Get("AUTORECORD_ESTIMATING"), "First-run calibration has no visible explanation.");
        // Use initialized native scene infrastructure without constructing a
        // graphics device or running a completion screen's gameplay constructor.
        Monocle.Tracker.Initialize(); Tags.Initialize();
        var overlayModule = new AutoRecordModule();
        typeof(AutoRecordModule).GetMethod("OnNotice", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(overlayModule, [new Notice("started")]);
        Check(overlayModule.TryTakeNotice(out var startNotice) && startNotice!.Key == "started" &&
            overlayModule.TryTakeNotice(out var hintNotice) && hintNotice!.Key == "manual_hint", "Recording start did not queue the manual-save reminder.");
        foreach (var sceneType in new[] { typeof(AreaComplete), typeof(LevelExit) }) {
            var baseline = new Monocle.Scene();
            var scene = (Monocle.Scene)RuntimeHelpers.GetUninitializedObject(sceneType);
            foreach (var field in typeof(Monocle.Scene).GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                field.SetValue(scene, field.GetValue(baseline));
            overlayModule.AttachHud(scene); overlayModule.AttachHud(scene);
            Check(scene.Entities.ToAdd.OfType<RecorderHud>().Count() == 1, "Completion/exit HUD was absent or duplicated before scene update.");
            scene.Entities.UpdateLists(); scene.RendererList.UpdateLists(); overlayModule.AttachHud(scene); scene.RendererList.UpdateLists();
            Check(scene.RendererList.Renderers.OfType<RecorderOverlayRenderer>().Count() == 1, "Completion/exit progress has no renderer or duplicates.");
        }
        var map = (MapData)RuntimeHelpers.GetUninitializedObject(typeof(MapData));
        var first = (LevelData)RuntimeHelpers.GetUninitializedObject(typeof(LevelData));
        var second = (LevelData)RuntimeHelpers.GetUninitializedObject(typeof(LevelData));
        first.Entities = []; first.Triggers = []; second.Entities = []; second.Triggers = [];
        map.Levels = [first, second];
        Check(MapClassifier.Classify(null) == CaptureLocation.OutsideMap && MapClassifier.Classify(map) == CaptureLocation.GameplayMap,
            "Unknown/ordinary map classification failed.");
        second.Triggers.Add(new EntityData { Name = "CollabUtils2/ChapterPanelTrigger" });
        Check(MapClassifier.Classify(map) == CaptureLocation.LobbyMap, "Chapter panel in another room was missed.");
        second.Triggers.Clear(); second.Entities.Add(new EntityData { Name = "OtherMod/ChapterPanelTrigger" });
        Check(MapClassifier.Classify(map) == CaptureLocation.GameplayMap, "An unrelated mod's trigger excluded a map.");
        second.Entities.Clear(); second.Entities.Add(new EntityData { Name = "CollabUtils2/WarpPedestal" });
        Check(MapClassifier.Classify(map) == CaptureLocation.LobbyMap, "Generated chapter panel was missed.");
        second.Entities.Clear(); second.Triggers.Add(new EntityData { Name = "CollabUtils2/ExitFromGymTrigger" });
        Check(MapClassifier.Classify(map) == CaptureLocation.LobbyMap, "ChapterPanelTrigger's gym alias was missed.");
        Console.WriteLine("PASS lobby classification, Ctrl+F confirmation, minimal progress/ETA and completion/exit overlay attachment");
    }
    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
