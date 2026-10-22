using CelesteAutoRecord.Core;

internal static partial class Program
{
    private static async Task ReleaseOptions()
    {
        var defaults = new RecorderConfig();
        Check(defaults.UseRespawnPositionJoin && defaults.CleanRawAfterExport && defaults.RemoveTelescopeSegments && defaults.PostRollSeconds == 1,
            "Release defaults are not mode A, verified raw cleanup, telescope editing and one-second mode B extension.");
        foreach (var (modeA, retain) in new[] { (false, false), (true, true) }) {
            var options = new RecorderConfig { TimingMode = "Manual", OutputDirectory = Path.Combine(testRoot, $"release-{modeA}-{retain}"),
                FfmpegPath = config.FfmpegPath, FfprobePath = config.FfprobePath,
                UseRespawnPositionJoin = modeA, CleanRawAfterExport = !retain, RemoveTelescopeSegments = false };
            var fake = new FakeObs { Source = fixture };
            await using var service = new RecorderService(() => options, () => fake, LaunchTestJob);
            var started = NoticeTask(service, "started"); service.Toggle(Map()); await started.WaitAsync(TimeSpan.FromSeconds(10));
            Check(service.UsesRespawnPositionJoin == modeA && !service.RemovesTelescopeSegments, "The service ignored release mode/telescope settings.");
            var raw = fake.RawFile!;
            var journal = Path.Combine(Path.GetDirectoryName(raw)!, "..", "session.json");
            var now = RecordClock.Now;
            service.Submit(new(GameEventKind.TelescopeStart, Map(), now + 0.2));
            service.Submit(new(GameEventKind.ManualCheckpoint, Map(), now + 0.3));
            service.Submit(new(GameEventKind.Advance, Map(), now + 1.4));
            service.Submit(new(GameEventKind.TelescopeEnd, Map(), now + 1.5));
            var barrier = NoticeTask(service, "healthy"); service.Diagnose(); await barrier.WaitAsync(TimeSpan.FromSeconds(5));
            Check(JsonFiles.ReadManifest(journal).ExcludedIntervals.Count == 0, "Disabled telescope editing still journaled an exclusion.");
            var completed = NoticeTask(service, "completed_partial"); service.Submit(new(GameEventKind.Complete, Map(), now + 2));
            await completed.WaitAsync(TimeSpan.FromSeconds(30)); await service.StopAndWaitAsync();
            var final = JsonFiles.ReadManifest(journal).Maps.Single();
            Check(File.Exists(final.FinalPath) && File.Exists(raw) == retain && final.UsesRespawnPositionJoin == modeA,
                "Release mode ignored explicit retention or failed to clean verified raw footage.");
            Check(final.ExportedTo?.File.Matches(final.FinalPath!) == true, "Explicit raw retention prevented completion metadata from being recorded.");
            var job = BackgroundProcessing.FindJobs(options.OutputDirectory).Single();
            var queued = System.Text.Json.JsonSerializer.Deserialize<ProcessingJob>(File.ReadAllText(job), JsonFiles.Options)!;
            Check(!queued.Media.RemoveTelescopeSegments && queued.Media.CleanRawAfterExport == !retain, "The detached job lost telescope/retention settings.");
        }
    }
}
