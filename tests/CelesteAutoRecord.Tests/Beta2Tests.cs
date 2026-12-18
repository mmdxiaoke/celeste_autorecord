using CelesteAutoRecord.Core;

internal static partial class Program
{
    private static Task RespawnPointAndClock()
    {
        var ledger = new SegmentLedger(new RunManifest(), 1, 0.05, true);
        var map = Map() with { Room = "B", RespawnPosition = new(100, 0, "B") };
        void Event(GameEventKind kind, double time, double x) => ledger.Apply(new(kind, map, time, Position: new(x, 0, "B")), time);
        Event(GameEventKind.MapStart, 0, 0); Event(GameEventKind.ManualCheckpoint, 1, 0);
        Event(GameEventKind.PositionSample, 2, 50); Event(GameEventKind.PositionSample, 3, 100);
        Event(GameEventKind.Death, 4, 150); Event(GameEventKind.Respawn, 5, 50);
        Check(ledger.Current!.Attempts[0].Clip is { RequestedEnd: 3, PositionJoin.Target.X: 100, PositionJoin.Distance: 0 }, "Moving after respawn changed the match target away from the actual spawn point.");
        Check(PositionJoinResolver.RespawnTarget(Map() with { RespawnPointId = "none" }, new(50, 0, "B")) == null,
            "Missing actual respawn point silently fell back to the moved player.");
        Check(PositionJoinResolver.RespawnTarget(Map() with { RespawnPointId = "100,20", Room = "B" }, new(50, 0, "B")) == new PlayerPosition(100, 20, "B"),
            "Legacy point identity did not recover the actual saved coordinate.");
        var samples = new[] { new ObsClockSample(100, 10, 0.001), new(101, 11.001, 0.002), new(102, 12, 0.003), new(103, 50, 1), new(double.NaN, 1, 0.001) };
        Check(Math.Abs(ObsClock.Estimate(samples) + 90) < 0.0001, "Slow/invalid OBS responses corrupted the clock estimate.");
        Check(ObsClock.Adjust(-90, -89.98) == -89.999 && ObsClock.Adjust(-90, -89) == -90, "Clock correction jumped the video timeline.");
        Check(ObsClock.EstimateOrDefault([new(1, 2, 1)], -90) == -90, "Poor clock samples prevented recording instead of retaining its anchor.");
        Check(new RecorderConfig().TelescopeCameraTolerancePixels == 2, "Portable camera tolerance default changed.");
        foreach (var tolerance in new[] { -1, 33, double.NaN, double.PositiveInfinity }) {
            var invalid = new RecorderConfig { TimingMode = "Manual", TelescopeCameraTolerancePixels = tolerance };
            var rejected = false;
            try { invalid.Validate(); } catch (ArgumentException) { rejected = true; }
            Check(rejected, "Invalid telescope camera tolerance was accepted.");
        }
        return Task.CompletedTask;
    }
    private static async Task TelescopeMedia()
    {
        var run = ContinuedRun();
        File.Copy(Path.Combine(testRoot, "media", "raw", "0.mkv"), Path.Combine(run.Directory, "raw", "0.mkv"), true);
        File.Copy(Path.Combine(testRoot, "media", "raw", "1.mkv"), Path.Combine(run.Directory, "raw", "1.mkv"));
        run.RawFiles = ["0.mkv", "1.mkv"];
        var ledger = new SegmentLedger(run, 1, 0.05, true);
        Apply(ledger, GameEventKind.MapStart, 0);
        ledger.Apply(new(GameEventKind.ManualCheckpoint, Map(), 1, Position: new(0, 0, "A")), 1);
        Apply(ledger, GameEventKind.TelescopeStart, 2.5); Apply(ledger, GameEventKind.TelescopeStart, 2.6);
        ledger.Apply(new(GameEventKind.PositionSample, Map(), 3, Position: new(100, 0, "A")), 3);
        Check(ledger.TelescopeActive && ledger.Current!.Attempts[0].PendingPositions.Count == 1, "Telescope camera movement entered the join candidates.");
        Apply(ledger, GameEventKind.TelescopeEnd, 4); Apply(ledger, GameEventKind.Complete, 6);
        Check(run.ExcludedIntervals is [{ Start: 2.5, End: 4 }] && !ledger.TelescopeActive, "Duplicate telescope signals changed exclusion boundaries.");
        JsonFiles.Save(Path.Combine(run.Directory, "session.json"), run);
        var enabled = new RecorderConfig { TimingMode = "Manual", FfmpegPath = config.FfmpegPath, FfprobePath = config.FfprobePath, RemoveTelescopeSegments = true };
        var media = new MediaExporter(enabled); await IntervalSources.BindAsync(run, media, default);
        var output = await media.CompleteAsync(run, ledger.Current!, default);
        var pixels = await Pixels(output, "telescope-two-files");
        Check(pixels.Length / 12 == 270 && (await media.ProbeAsync(output, default)).AudioTracks == 2, "Telescope exclusion lost non-viewing frames or audio tracks.");
        for (int i = 0; i < pixels.Length; i += 12) Check(i / 12 < 150 ? pixels[i] > 150 : pixels[i + 2] > 150, "Telescope footage or a wrong raw-file offset entered the final video.");
        var next = ContinuedRun(); var imported = new MapRecording { Name = "Imported telescope", Completed = true, PrefixClips = ledger.Current!.SuccessfulClips.ToList() };
        next.Maps.Add(imported);
        var rejected = false;
        try { await media.CompleteAsync(next, imported, default); } catch (InvalidDataException) { rejected = true; }
        Check(rejected, "History alone was published without a current visit.");
        imported.Attempts.Add(new Attempt { Clip = new SavedClip { SourceRunId = next.Id, Start = 4, RequestedEnd = 5, Revision = 1 } });
        var resumed = await media.CompleteAsync(next, imported, default);
        Check((await Pixels(resumed, "telescope-imported")).Length / 12 == 270 + 60, "Imported clips lost their original telescope exclusions.");
        var keep = new RecorderConfig { TimingMode = "Manual", FfmpegPath = config.FfmpegPath, FfprobePath = config.FfprobePath, RemoveTelescopeSegments = false };
        var uncut = await new MediaExporter(keep).CompleteAsync(next, imported, default, Path.Combine(next.Directory, "telescope-kept.mkv"));
        Check((await Pixels(uncut, "telescope-disabled-import")).Length / 12 == 360 + 60 && (await media.ProbeAsync(uncut, default)).AudioTracks == 2,
            "Disabled telescope editing still cut imported viewing frames or audio.");
        var interrupted = new SegmentLedger(new RunManifest());
        Apply(interrupted, GameEventKind.MapStart, 0); Apply(interrupted, GameEventKind.TelescopeStart, 1); Apply(interrupted, GameEventKind.Death, 2);
        Check(interrupted.Run.ExcludedIntervals is [{ Start: 1, End: 2 }], "Death did not close an active telescope exclusion.");
    }
    private static async Task RelaxedBlack()
    {
        var root = Path.Combine(testRoot, "relaxed-black"); Directory.CreateDirectory(root);
        var input = Path.Combine(root, "overlay.mkv");
        await MediaExporter.ProcessAsync(config.FfmpegPath, ["-v", "error", "-f", "lavfi", "-i",
            "color=c=red:s=160x90:r=60:d=1.5,drawbox=color=black:t=fill:enable='between(n,30,59)',drawbox=color=white:x=0:y=0:w=25:h=8:t=fill:enable='between(n,30,59)',drawbox=color=white:x=0:y=84:w=25:h=5:t=fill:enable='between(n,30,59)',drawbox=color=0x101010:t=fill:enable='gte(n,60)'",
            "-c:v", "libx264", "-crf", "0", "-threads", "2", input], default);
        var strict = new RecorderConfig { TimingMode = "Manual", FfmpegPath = config.FfmpegPath, FfprobePath = config.FfprobePath, BlackPixelThreshold = 0.02, BlackPictureThreshold = 0.995 };
        Check((await new BlackFrameCleaner(strict).DetectAsync(input, default)).Count == 0, "Corner overlays did not reproduce the old black-screen miss.");
        var output = Path.Combine(root, "clean.mkv");
        var result = await new BlackFrameCleaner(config).CleanAsync(input, output, Path.Combine(root, "scratch"), default);
        Check(result.RemovedIntervals == 1 && (await Pixels(output, "relaxed-dark-preserved")).Length / 12 == 60, "Relaxed cleanup retained overlays or removed normal dark footage.");
        var legacy = Path.Combine(root, "old.json");
        JsonFiles.Save(legacy, new { config.OutputDirectory, config.FfmpegPath, config.FfprobePath, BlackPixelThreshold = 0.02, BlackPictureThreshold = 0.995 });
        var upgraded = RecorderConfig.Load(legacy);
        Check(upgraded.BlackPixelThreshold == 0.05 && upgraded.BlackPictureThreshold == 0.975, "Old default thresholds were not upgraded.");
        JsonFiles.Save(legacy, new { config.OutputDirectory, config.FfmpegPath, config.FfprobePath, BlackPixelThreshold = 0.03, BlackPictureThreshold = 0.97 });
        var custom = RecorderConfig.Load(legacy);
        Check(custom.BlackPixelThreshold == 0.03 && custom.BlackPictureThreshold == 0.97, "Custom black thresholds were overwritten.");
        JsonFiles.Save(legacy, strict);
        Check(RecorderConfig.Load(legacy).BlackPictureThreshold == 0.995, "Explicit advanced strict settings were overwritten.");
        JsonFiles.Save(legacy, new RecorderConfig { TimingMode = "Manual", OutputDirectory = config.OutputDirectory, FfmpegPath = config.FfmpegPath, FfprobePath = config.FfprobePath,
            BlackPictureThreshold = 0.95, CompletionBufferMs = 1000 });
        var previous = RecorderConfig.Load(legacy);
        Check(previous.BlackPictureThreshold == 0.95 && previous.CompletionBufferMs == 1000, "Updating defaults overwrote an existing explicit configuration.");
    }
}
