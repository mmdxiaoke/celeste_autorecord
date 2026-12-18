using CelesteAutoRecord.Core;

internal static partial class Program
{
    private static async Task PracticeRecording()
    {
        foreach (var modeA in new[] { true, false }) {
            var run = ContinuedRun(); var ledger = new SegmentLedger(run, 1, 0.05, modeA);
            Apply(ledger, GameEventKind.MapStart, 0); Apply(ledger, GameEventKind.Checkpoint, 1, "B");
            Apply(ledger, GameEventKind.JudgmentsPause, 1.5, "B");
            var frozen = ledger.Current!.SuccessfulClips.Single().Revision;
            Apply(ledger, GameEventKind.Checkpoint, 2, "C");
            ledger.Apply(new(GameEventKind.Collectible, Map() with { Spawn = "C" }, 2.1, "practice-berry"), 2.1);
            Apply(ledger, GameEventKind.ManualCheckpoint, 2.2, "C"); Apply(ledger, GameEventKind.Advance, 2.4, "C");
            Check(ledger.JudgmentsPaused && ledger.Current.SuccessfulClips.Single().Revision == frozen && ledger.Current.Collected.Count == 0,
                "A saved-state practice updated a checkpoint/collectible/manual judgment.");
            Apply(ledger, GameEventKind.JudgmentsPause, 2.5, "C");
            Apply(ledger, GameEventKind.JudgmentsResume, 3, "C");
            Apply(ledger, GameEventKind.Checkpoint, 4, "D"); Apply(ledger, GameEventKind.Complete, 5, "D");
            Check(run.ExcludedIntervals is [{ Start: 1.5, End: 3, Reason: "speedrun-state" }], "Duplicate practice signals changed exclusion bounds.");
            JsonFiles.Save(Path.Combine(run.Directory, "session.json"), run);
            var keepTelescope = new RecorderConfig { TimingMode = "Manual", FfmpegPath = config.FfmpegPath, FfprobePath = config.FfprobePath, RemoveTelescopeSegments = false };
            var media = new MediaExporter(keepTelescope); await IntervalSources.BindAsync(run, media, default);
            var output = await media.CompleteAsync(run, ledger.Current, default);
            Check((await Pixels(output, "practice-" + modeA)).Length / 12 == 210 && (await media.ProbeAsync(output, default)).AudioTracks == 2,
                "Practice footage returned when telescope editing was off, or the resumed success/audio was lost.");
        }
        var interrupted = new SegmentLedger(new RunManifest(), useRespawnPositionJoin: true);
        Apply(interrupted, GameEventKind.MapStart, 0); Apply(interrupted, GameEventKind.ManualCheckpoint, 1);
        Apply(interrupted, GameEventKind.JudgmentsPause, 2); Apply(interrupted, GameEventKind.Death, 3);
        Apply(interrupted, GameEventKind.Respawn, 4, "other"); Apply(interrupted, GameEventKind.Complete, 5);
        Check(interrupted.Run.ExcludedIntervals.Any(r => r is { Start: 2, End: 5, Reason: "speedrun-state" }) &&
            interrupted.Current is { Completed: true, Partial: true } && interrupted.Current.SuccessfulClips.Single().RequestedEnd == 1,
            "Practice death/completion added an unconfirmed tail or lost its exclusion.");
    }
    private static async Task ProtectedToggle()
    {
        var fake = new FakeObs { Source = fixture };
        await using var service = new RecorderService(() => config, () => fake, LaunchTestJob);
        var started = NoticeTask(service, "started"); service.Toggle(Map()); await started.WaitAsync(TimeSpan.FromSeconds(10));
        var blocked = NoticeTask(service, "recording_protected"); service.Toggle(); await blocked.WaitAsync(TimeSpan.FromSeconds(5));
        Check(service.Status.Recording && service.Status.Armed && File.Exists(fake.RawFile), "Ctrl+O stopped the live recording.");
        var cleanup = NoticeTask(service, "cleanup_busy"); service.CleanMaterials(); await cleanup.WaitAsync(TimeSpan.FromSeconds(5));
        Check(service.Status.Recording && File.Exists(fake.RawFile), "Cleanup removed a live recording.");
        var finished = NoticeTask(service, "completed_partial"); service.Submit(new(GameEventKind.FinishRecording, Map(), RecordClock.Now + 1));
        await finished.WaitAsync(TimeSpan.FromSeconds(30));
        var stopped = NoticeTask(service, "stopped"); service.Toggle(); await stopped.WaitAsync(TimeSpan.FromSeconds(5));
        Check(!service.Status.Armed, "Ctrl+O could not disarm after rendering was queued.");
        var menus = new RecorderConfig { TimingMode = "Manual", OutputDirectory = Path.Combine(testRoot, "protected-menus"), RecordMenusAndLobbies = true,
            FfmpegPath = config.FfmpegPath, FfprobePath = config.FfprobePath };
        await using var menuService = new RecorderService(() => menus, () => new FakeObs { Source = fixture });
        started = NoticeTask(menuService, "started"); menuService.Toggle(); await started.WaitAsync(TimeSpan.FromSeconds(10));
        stopped = NoticeTask(menuService, "stopped"); menuService.FinishUnmappedRecording(); await stopped.WaitAsync(TimeSpan.FromSeconds(5));
        Check(!menuService.Status.Armed && !menuService.Status.Recording, "Opt-in menu recording could not finish through the confirmed finish action.");
    }
}
