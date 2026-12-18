using CelesteAutoRecord.Core;

internal static partial class Program
{
    private static async Task ManualCheckpoints()
    {
        // Use an unchanged respawn location throughout a special-room route.
        var run = ContinuedRun(); var ledger = new SegmentLedger(run, 1, 0.05);
        Apply(ledger, GameEventKind.MapStart, 0);
        Apply(ledger, GameEventKind.ManualCheckpoint, 0.5);
        var clip = ledger.Current!.SuccessfulClips.Single();
        Check(clip.Start == 0 && clip.RequestedEnd == 0.5, "Manual baseline was not journaled immediately.");
        Apply(ledger, GameEventKind.ManualCheckpoint, 1);
        Apply(ledger, GameEventKind.Death, 1.25);
        Check(ledger.Current.SuccessfulClips.Single() == clip && Math.Abs(clip.RequestedEnd - 1.2) < 0.0001,
            "Repeated manual points duplicated a life or post-roll included death.");
        var revision = clip.Revision;
        Apply(ledger, GameEventKind.ManualCheckpoint, 1.5);
        Check(clip.Revision == revision, "Manual point while dead extended the failed tail.");
        Apply(ledger, GameEventKind.Respawn, 4.5);
        Check(!ledger.Current.Partial, "Manual point changed the expected respawn destination.");
        Apply(ledger, GameEventKind.Complete, 5.5);
        Check(ledger.Current.SuccessfulClips.Count() == 2, "Completion overwrote the manually saved life.");
        var media = new MediaExporter(config); await IntervalSources.BindAsync(run, media, default);
        var output = await media.CompleteAsync(run, ledger.Current, default);
        var pixels = await Pixels(output, "manual-checkpoint-result");
        Check(pixels.Length / 12 == 132, "Manual completion lost or duplicated frames.");
        for (int i = 0; i < pixels.Length; i += 12)
            Check(i / 12 < 72 ? pixels[i] > 150 && pixels[i + 1] < 80 : pixels[i + 2] > 150 && pixels[i + 1] < 80, "Failed special-room tail entered the manually saved video.");
        Check((await media.ProbeAsync(output, default)).AudioTracks == 2, "Manual completion lost an audio track.");
        var sameFrame = new SegmentLedger(new RunManifest(), 1, 0.05);
        Apply(sameFrame, GameEventKind.MapStart, 0); Apply(sameFrame, GameEventKind.ManualCheckpoint, 1); Apply(sameFrame, GameEventKind.Death, 1);
        Check(sameFrame.Current!.SuccessfulClips.Single().RequestedEnd == 1, "Same-frame death removed confirmed manual progress.");
        var postRoll = new SegmentLedger(new RunManifest(), 1);
        Apply(postRoll, GameEventKind.MapStart, 0); Apply(postRoll, GameEventKind.ManualCheckpoint, 1); Apply(postRoll, GameEventKind.Advance, 2);
        Check(postRoll.Current!.SuccessfulClips.Single().RequestedEnd == 2, "Manual point did not inherit checkpoint post-roll.");
    }
    private static async Task ManualServiceFlow()
    {
        var fake = new FakeObs { Source = fixture };
        await using var service = new RecorderService(() => config, () => fake, LaunchTestJob);
        var accepted = 0; service.Notification += n => { if (n.Key == "manual_saved") Interlocked.Increment(ref accepted); };
        var started = NoticeTask(service, "started"); service.Toggle(Map()); await started.WaitAsync(TimeSpan.FromSeconds(10));
        var raw = fake.RawFile!; var journal = Path.Combine(Path.GetDirectoryName(raw)!, "..", "session.json");
        var now = RecordClock.Now;
        var saved = NoticeTask(service, "manual_saved");
        service.Submit(new(GameEventKind.ManualCheckpoint, Map(), now + 0.2)); await saved.WaitAsync(TimeSpan.FromSeconds(5));
        service.Submit(new(GameEventKind.ManualCheckpoint, Map(), now + 0.3));
        await WaitFor(() => Volatile.Read(ref accepted) == 2);
        var manifest = JsonFiles.ReadManifest(journal);
        Check(manifest.Maps[0].SuccessfulClips.Count() == 1 && fake.Splits == 0 && fake.Stops == 0 && fake.Starts == 1 && service.Status.PendingJobs == 0 &&
            !Directory.Exists(Path.Combine(manifest.Directory, "clips")), "Manual point split/exported a recording or failed to persist its interval.");
        service.Submit(new(GameEventKind.Death, Map(), now + 0.4));
        service.Submit(new(GameEventKind.ManualCheckpoint, Map(), now + 0.5));
        service.Submit(new(GameEventKind.Respawn, Map(), now + 0.6));
        var completed = NoticeTask(service, "completed_partial"); service.Submit(new(GameEventKind.Complete, Map(), now + 0.8));
        await completed.WaitAsync(TimeSpan.FromSeconds(30)); await service.StopAndWaitAsync();
        var final = JsonFiles.ReadManifest(journal).Maps.Single();
        Check(accepted == 2 && final.SuccessfulClips.Count() == 2 && File.Exists(final.FinalPath) && File.Exists(raw),
            "Manual save acknowledged a dead attempt, was lost at completion, or deleted the original recording.");
    }
}
