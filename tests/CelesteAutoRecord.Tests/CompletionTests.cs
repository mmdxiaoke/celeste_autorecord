using CelesteAutoRecord.Core;

internal static partial class Program
{
    private static async Task CompletionEnding()
    {
        Check(new RecorderConfig().CompletionBufferMs == 5000, "Completion buffer default is not five seconds.");
        foreach (var invalid in new[] { -1, 5001 }) {
            var rejected = false;
            try { new RecorderConfig { TimingMode = "Manual", CompletionBufferMs = invalid }.Validate(); } catch (ArgumentException) { rejected = true; }
            Check(rejected, "Invalid completion buffer was accepted.");
        }
        foreach (var modeA in new[] { true, false }) {
            var run = ContinuedRun();
            var ledger = new SegmentLedger(run, 3, 0.05, modeA);
            Apply(ledger, GameEventKind.MapStart, 0);
            Apply(ledger, GameEventKind.Checkpoint, 1, "B");
            Apply(ledger, GameEventKind.TelescopeStart, 1.1, "B");
            var baseline = Apply(ledger, GameEventKind.CompletionPending, 2, "B")!;
            Check(!ledger.Current!.Completed && baseline.End == 2 && !ledger.TelescopeActive && ledger.Current.Attempts[0].PendingEnd == null,
                "Completion preparation closed the map, lost the success baseline or left a telescope/post-roll pending.");
            Apply(ledger, GameEventKind.Advance, 10, "B");
            Check(baseline.Clip.RequestedEnd == 2, "Mode B post-roll replaced the completion endpoint.");
            Apply(ledger, GameEventKind.Complete, 3, "B");
            Check(ledger.Current.Completed && baseline.Clip.RequestedEnd == 3 && ledger.Current.SuccessfulClips.Count() == 1,
                "Ending footage was not added to the same successful interval.");
            // Exclude the telescope before exporting; the visible ending must
            // remain outside that exclusion and appear with synchronized audio.
            run.ExcludedIntervals.Clear();
            JsonFiles.Save(Path.Combine(run.Directory, "session.json"), run);
            var media = new MediaExporter(config);
            await IntervalSources.BindAsync(run, media, default);
            var output = await media.CompleteAsync(run, ledger.Current, default);
            Check((await Pixels(output, "completion-" + modeA)).Length / 12 == 180 && (await media.ProbeAsync(output, default)).AudioTracks == 2,
                "Completion tail lost frames or audio.");
        }
        var local = new RecorderConfig { TimingMode = "Manual", OutputDirectory = Path.Combine(testRoot, "completion-service"), FfmpegPath = config.FfmpegPath,
            FfprobePath = config.FfprobePath, CleanRawAfterExport = false };
        var fake = new FakeObs { Source = fixture };
        await using var service = new RecorderService(() => local, () => fake, LaunchTestJob);
        var started = NoticeTask(service, "started"); service.Toggle(Map()); await started.WaitAsync(TimeSpan.FromSeconds(10));
        Check(service.CompletionBufferMs == 5000, "The game adapter did not receive the completion buffer.");
        var raw = fake.RawFile!; var manifest = Path.Combine(Path.GetDirectoryName(raw)!, "..", "session.json");
        var now = RecordClock.Now;
        service.Submit(new(GameEventKind.CompletionPending, Map(), now + 1));
        var barrier = NoticeTask(service, "healthy"); service.Diagnose(); await barrier.WaitAsync(TimeSpan.FromSeconds(5));
        Check(service.Status.Recording && !JsonFiles.ReadManifest(manifest).Maps.Single().Completed && !BackgroundProcessing.FindJobs(local.OutputDirectory).Any(),
            "The completion baseline stopped OBS or queued rendering before the ending was visible.");
        var finished = NoticeTask(service, "completed_partial"); service.Submit(new(GameEventKind.Complete, Map(), now + 2));
        service.Submit(new(GameEventKind.Complete, Map(), now + 2.1));
        await finished.WaitAsync(TimeSpan.FromSeconds(30)); await service.StopAndWaitAsync();
        Check(BackgroundProcessing.FindJobs(local.OutputDirectory).Count() == 1 && File.Exists(JsonFiles.ReadManifest(manifest).Maps.Single().FinalPath),
            "Deferred completion exported twice or failed to publish.");
    }
}
