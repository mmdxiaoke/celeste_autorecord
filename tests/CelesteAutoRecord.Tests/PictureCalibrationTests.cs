using System.Text.Json;
using CelesteAutoRecord.Core;

internal static partial class Program
{
    private static byte[] MarkerFrame(int id, int width = 640, int height = 360)
    {
        var frame = new byte[width * height];
        // Use a different location and size from the native HUD.
        const int size = 12, left = 76, top = 120;
        for (int y = 0; y < CalibrationMarker.Rows * size; y++)
            for (int x = 0; x < CalibrationMarker.Columns * size; x++)
                frame[(top + y) * width + left + x] = CalibrationMarker.White(id, x / size, y / size) ? (byte)255 : (byte)0;
        return frame;
    }
    private static Task PictureTimingRules()
    {
        foreach (int id in new[] { 1, 31, 256, 2048, 4095 }) {
            var image = MarkerFrame(id);
            Check(CalibrationMarker.Decode(image, 640, 360) == id, "Checksummed picture marker did not round-trip.");
            for (int y = 0; y < 12; y++) for (int x = 0; x < 12; x++) image[(144 + y) * 640 + 112 + x] ^= 255;
            Check(CalibrationMarker.Decode(image, 640, 360) == null, "Corrupt marker was accepted.");
        }
        var automatic = new RecorderConfig { CaptureOffsetMs = 650 };
        Check(automatic.EffectiveCaptureOffsetMs == 0 && automatic.RespawnDelayMs == 0 && automatic.DeathGuardMs == 0,
            "Automatic timing stacked legacy compensation or retained fixed default buffers.");
        automatic.TimingMode = "Manual";
        Check(automatic.EffectiveCaptureOffsetMs == 650, "Explicit manual timing lost its override.");
        var legacy = Path.Combine(testRoot, "legacy-timing.json");
        JsonFiles.Save(legacy, new { OutputDirectory = testRoot, CaptureOffsetMs = 650, RespawnDelayMs = 60, DeathGuardMs = 50 });
        var migrated = RecorderConfig.Load(legacy);
        Check(migrated.TimingMode == "Automatic" && migrated.EffectiveCaptureOffsetMs == 0 && migrated.CaptureOffsetMs == 650 &&
            migrated.RespawnDelayMs == 0 && migrated.DeathGuardMs == 0, "Legacy defaults did not migrate without stacking their offset.");
        JsonFiles.Save(legacy, new { OutputDirectory = testRoot, TimingProfileVersion = 2, TimingMode = "Manual", CaptureOffsetMs = 80, RespawnDelayMs = 100, DeathGuardMs = 30 });
        migrated = RecorderConfig.Load(legacy);
        Check(migrated.EffectiveCaptureOffsetMs == 80 && migrated.RespawnDelayMs == 100 && migrated.DeathGuardMs == 30, "Explicit advanced overrides changed.");
        foreach (bool modeA in new[] { true, false }) {
            var run = NewRun("live-boundary-" + modeA); var ledger = new SegmentLedger(run, 1, 0, modeA);
            ledger.Apply(new(GameEventKind.MapStart, RoomMap("B"), 0), 0);
            ledger.Apply(new(GameEventKind.Checkpoint, RoomMap("B", "new"), 1, Position: new(0, 0, "B")), 1);
            ledger.Apply(new(GameEventKind.PositionSample, RoomMap("B", "new"), 1.98, Position: new(0, 0, "B")), 1.98);
            ledger.Apply(new(GameEventKind.Death, RoomMap("B", "new"), 2, LastAliveTime: 1.98), 2);
            Check(ledger.Current!.SuccessfulClips.Single().DeathLimit == 1.98, "Last live visual boundary was ignored.");
        }
        return Task.CompletedTask;
    }

    private static async Task PictureCalibrationMedia()
    {
        var root = Path.Combine(testRoot, "picture-calibration"); Directory.CreateDirectory(root);
        var raw = Path.Combine(root, "markers.gray");
        // 650ms capture delay, 2 seconds of per-render markers, then clean play.
        using (var file = File.Create(raw)) {
            var clean = Enumerable.Repeat((byte)120, 640 * 360).ToArray();
            for (int n = 0; n < 300; n++) file.Write(n is >= 39 and < 159 ? MarkerFrame(n - 38) : clean);
        }
        foreach (int fps in new[] { 30, 60 }) {
            var source = Path.Combine(root, $"markers-{fps}.mkv");
            await MediaExporter.ProcessAsync(config.FfmpegPath, ["-v", "error", "-y", "-f", "rawvideo", "-pixel_format", "gray", "-video_size", "640x360", "-framerate", "60", "-i", raw,
                "-vf", $"fps={fps},scale=512:288,pad=640:360:64:36", "-c:v", "libx264", "-preset", "ultrafast", "-crf", "18", "-pix_fmt", "yuv420p", source], default);
            var media = new MediaExporter(config); var info = await media.ProbeAsync(source, default);
            var matches = await PictureClockCalibration.ReadAsync(source, info, config, default);
            var run = NewRun("picture-" + fps); var ledger = new SegmentLedger(run, 0, 0, true);
            ledger.Apply(new(GameEventKind.MapStart, Map(), 2.3), 2.3);
            ledger.Apply(new(GameEventKind.Complete, Map(), 3.3), 3.3);
            run.PictureCalibration = new() { RecordingOffset = -999.9, HeaderEnd = 2.1,
                Observations = Enumerable.Range(1, 120).Select(id => new MarkerObservation(id, 1000 + (id - 1) / 60d)).ToList() };
            var imported = new SavedClip { SourceRunId = Guid.NewGuid().ToString("N"), Start = 1, RequestedEnd = 2 };
            run.Maps.Single().PrefixClips.Add(imported);
            PictureClockCalibration.Apply(run, matches, info.FrameDuration);
            double measured = run.PictureCalibration.MeasuredOffset!.Value;
            Check(Math.Abs(measured - (-999.35)) <= 1d / fps + .001, "Picture calibration did not recover the known capture delay.");
            Check(run.PictureCalibration.State == "applied" && run.ClockTailStatus == "picture_calibrated" && imported.Start == 1 && imported.RequestedEnd == 2,
                "Picture calibration changed imported source clocks.");
            var shifted = run.Maps.Single().Attempts.Single().Start;
            PictureClockCalibration.Apply(run, matches, info.FrameDuration);
            Check(run.Maps.Single().Attempts.Single().Start == shifted && run.ExcludedIntervals.Count == 1, "Picture calibration applied twice on retry.");
            Check(run.ExcludedIntervals.Single().End >= matches.Max(m => m.VideoTime), "The marker header could enter the final video.");
            JsonFiles.Save(Path.Combine(root, $"result-{fps}.json"), run.PictureCalibration);

            // Persisted failure is explicit, retains the file, and cannot bind
            // uncalibrated intervals. A retry with valid observations succeeds.
            var failure = NewRun("picture-failure-" + fps); failure.RecordingStopped = true;
            var filePath = Path.Combine(failure.Directory, "raw", "0.mkv"); File.Copy(source, filePath); failure.RawFiles = ["0.mkv"];
            failure.PictureCalibration = new() { RecordingOffset = -999.9 };
            bool refused = false;
            try { await PictureClockCalibration.ApplyAsync(failure, config, default); } catch (InvalidDataException) { refused = true; }
            Check(refused && failure.PictureCalibration.State == "failed" && File.Exists(filePath), "A bad calibration silently exported or deleted raw footage.");
            refused = false;
            try { await IntervalSources.BindAsync(failure, media, default); } catch (InvalidDataException) { refused = true; }
            Check(refused, "Uncalibrated raw intervals were bound.");
            failure.PictureCalibration.Observations = run.PictureCalibration.Observations;
            await PictureClockCalibration.ApplyAsync(failure, config, default);
            Check(failure.PictureCalibration.State == "applied", "Retry did not recover picture calibration.");
        }
        var unstable = NewRun("picture-unstable");
        unstable.PictureCalibration = new() { Observations = Enumerable.Range(1, 60).Select(i => new MarkerObservation(i, 1000 + i / 30d)).ToList() };
        bool rejected = false;
        try { PictureClockCalibration.Apply(unstable, Enumerable.Range(1, 60).Select(i => new MarkerMatch(i, i / 30d + (i % 2) * .25)), 1 / 30d); }
        catch (InvalidDataException) { rejected = true; }
        Check(rejected, "Variable capture latency was accepted as a precise measurement.");

        var options = new RecorderConfig { OutputDirectory = Path.Combine(root, "service"), FfmpegPath = config.FfmpegPath,
            FfprobePath = config.FfprobePath, CaptureOffsetMs = 650, CleanRawAfterExport = false, RemoveBlackFrames = false };
        var obs = new FakeObs { Source = Path.Combine(root, "markers-60.mkv") };
        var display = new SyntheticCalibrationDisplay();
        await using var service = new RecorderService(() => options, () => obs, LaunchTestJob, display);
        var started = NoticeTask(service, "started"); service.Toggle(Map()); await started.WaitAsync(TimeSpan.FromSeconds(10));
        Check(display.Ended && obs.Starts == 1 && obs.Stops == 0, "Calibration split gameplay or left its hold active.");
        var completed = NoticeTask(service, "completed_partial");
        service.Submit(new(GameEventKind.Complete, Map(), RecordClock.Now + 1));
        await completed.WaitAsync(TimeSpan.FromSeconds(30)); await service.StopAndWaitAsync();
        var journal = Path.Combine(Path.GetDirectoryName(obs.RawFile!)!, "..", "session.json");
        var manifest = JsonFiles.ReadManifest(journal);
        Check(manifest.PictureCalibration?.State == "applied" && manifest.CaptureOffsetMs == 0 && manifest.ClockTailCorrectionSeconds == null,
            "Service stacked old 650ms/tail compensation on picture calibration.");
        var final = manifest.Maps.Single().FinalPath!;
        var finalInfo = await new MediaExporter(options).ProbeAsync(final, default);
        Check((await PictureClockCalibration.ReadAsync(final, finalInfo, options, default)).Count == 0,
            "Calibration markers survived into the final video.");
    }

    private static async Task PictureContinuations()
    {
        foreach (bool debug in new[] { false, true }) {
            var settings = new RecorderConfig { OutputDirectory = Path.Combine(testRoot, "picture-continuation-" + debug),
                FfmpegPath = config.FfmpegPath, FfprobePath = config.FfprobePath, RemoveBlackFrames = false, CleanRawAfterExport = false };
            var obs = new FakeObs { Source = Path.Combine(testRoot, "picture-calibration", "markers-60.mkv") };
            var display = new SyntheticCalibrationDisplay();
            await using var service = new RecorderService(() => settings, () => obs, LaunchTestJob, display);
            var entry = Map("picture-first") with { RouteId = Guid.NewGuid().ToString("N"), SaveSlot = 7 };
            var started = NoticeTask(service, "started"); service.Toggle(entry); await started.WaitAsync(TimeSpan.FromSeconds(10));
            await Task.Delay(150);
            var saved = NoticeTask(service, "manual_saved"); service.Submit(new(GameEventKind.ManualCheckpoint, entry, RecordClock.Now));
            await saved.WaitAsync(TimeSpan.FromSeconds(5));
            service.Submit(new(debug ? GameEventKind.DebugSuspend : GameEventKind.Suspend, entry, RecordClock.Now));
            service.SetLocation(CaptureLocation.OutsideMap);
            await WaitFor(() => service.Status.State == "waiting" && obs.Stops == 1);
            var firstPath = Path.Combine(Path.GetDirectoryName(obs.Recordings[0])!, "..", "session.json");
            var first = JsonFiles.ReadManifest(firstPath);
            Check(first.PictureCalibration?.State == "applied", "Continuation was published before picture calibration.");
            double originalStart = first.Maps.Single().SuccessfulClips.Single().Start;
            var secondStarted = NoticeTask(service, "started"); service.SetLocation(CaptureLocation.GameplayMap);
            await secondStarted.WaitAsync(TimeSpan.FromSeconds(10));
            var secondEntry = entry with { Key = "picture-second", Resuming = true, DebugResumeFrom = debug ? entry.Key : null };
            var resumed = NoticeTask(service, debug ? "debug_resumed" : "resumed");
            service.Submit(new(GameEventKind.MapStart, secondEntry, RecordClock.Now)); await resumed.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(150);
            var completed = NoticeTask(service, "completed_partial"); service.Submit(new(GameEventKind.Complete, secondEntry, RecordClock.Now));
            await completed.WaitAsync(TimeSpan.FromSeconds(30)); await service.StopAndWaitAsync();
            var last = JsonFiles.ReadManifest(Path.Combine(Path.GetDirectoryName(obs.Recordings[1])!, "..", "session.json"));
            Check(last.PictureCalibration?.State == "applied" && last.Maps.Single().PrefixClips.Single().Start == originalStart &&
                JsonFiles.ReadManifest(firstPath).Maps.Single().SuccessfulClips.Single().Start == originalStart,
                "A new capture rebased the earlier source or omitted its interval.");
            Check(Math.Abs(first.PictureCalibration!.MeasuredOffset!.Value - last.PictureCalibration!.MeasuredOffset!.Value) > 2,
                "Continuation reused an earlier raw file's absolute clock anchor.");
            var media = new MediaExporter(settings); var final = last.Maps.Single().FinalPath!;
            var info = await media.ProbeAsync(final, default);
            Check(info.VideoDuration > .15 && (await PictureClockCalibration.ReadAsync(final, info, settings, default)).Count == 0,
                "Continuation omitted a visit or exported a calibration header.");
        }
    }

    private sealed class SyntheticCalibrationDisplay : ICaptureCalibrationDisplay
    {
        private double began;
        public bool Ended;
        public double? CleanFrameTime { get; private set; }
        public void Begin() => began = RecordClock.Now;
        public IReadOnlyList<MarkerObservation> Snapshot() => Enumerable.Range(1, 120).Select(i => new MarkerObservation(i, began + (i - 1) / 60d)).ToArray();
        public void HideMarker() => CleanFrameTime = RecordClock.Now;
        public void End() => Ended = true;
    }
}
