using System.Diagnostics;
using System.Text.Json;
using CelesteAutoRecord.Core;

internal static partial class Program
{
    private static async Task RunCrashContinuationTests()
    {
        await Test("crash snapshots append positions, survive torn writes and restore the exact respawn join across raw files", CrashContinuation);
        await Test("killed recording process releases ownership and its periodic snapshot recovers in a new process", KilledRecorderRecovery);
        await Test("ordinary return resumes; earlier spawn rolls back exact footage and completed/discarded ancestors stay excluded", ReturnRollbackAndCatalog);
        await Test("mode B crash guards, buffered first checkpoints and multi-visit rollback keep source clocks and history", RecoveryModesAndHistory);
        await Test("recovery rejects live owners/open files and safely uses a committed backup without crossing identities", RecoveryGuards);
        await Test("ambiguous choices survive completion and game restart without OBS; selection exports once and cleans only covered sources", ContinuationChoicePersistence);
    }
    private static async Task RecoveryModesAndHistory()
    {
        var cfg = ScopeConfig("mode-b-recovery");
        var entry = RecoveryMap("test/mode-b-crash:Normal");
        var source = RecoveryRun(cfg.OutputDirectory);
        source.RecordingPostRollSeconds = .35; source.RecordingDeathGuardSeconds = .05;
        var ledger = new SegmentLedger(source, .35, .05, false);
        ledger.Apply(new(GameEventKind.MapStart, entry, .5), .5);
        ledger.Apply(new(GameEventKind.Collectible, entry, 1, "strawberry:b"), 1);
        SaveRecoveryRun(source);
        new RecoveryJournal().Write(source, ledger, entry, 1.2, [], 0, true);
        var candidate = new ContinuationCatalog().Find(cfg.OutputDirectory, "", entry, false).Single();
        var target = RecoveryRun(cfg.OutputDirectory); target.RecordingStopped = true;
        var next = new SegmentLedger(target, .35, .05, false);
        var returning = entry with { Key = Guid.NewGuid().ToString("N") };
        next.Apply(new(GameEventKind.MapStart, returning, 4.5), 4.5);
        await ContinuationStore.ImportAsync(target, next.Current!, returning, default, cfg, returning.RespawnPosition, candidate);
        Check(Math.Abs(next.Current!.PrefixClips.Single().RequestedEnd - 1.15) < .000001 && next.Current.Collected.Contains("strawberry:b"),
            "Mode B crash recovery lost the saved custom death guard, post-roll or collection.");

        cfg = ScopeConfig("buffered-crash"); entry = RecoveryMap("test/buffered:Normal", "A");
        source = RecoveryRun(cfg.OutputDirectory); ledger = new SegmentLedger(source, 1, 0, true);
        ledger.Apply(new(GameEventKind.MapStart, entry, .5), .5); SaveRecoveryRun(source);
        returning = entry with { Spawn = "B", Key = Guid.NewGuid().ToString("N") };
        var buffered = new[] { new GameEvent(GameEventKind.Checkpoint, entry with { Spawn = "B" }, 1.2),
            new GameEvent(GameEventKind.PositionSample, entry with { Spawn = "B" }, 1.7, Position: new(20, 0, "R")) };
        new RecoveryJournal().Write(source, ledger, entry with { Spawn = "B" }, 1.7, buffered, 0, true);
        candidate = new ContinuationCatalog().Find(cfg.OutputDirectory, "", returning, true).Single();
        target = RecoveryRun(cfg.OutputDirectory); target.RecordingStopped = true; next = new SegmentLedger(target, 1, 0, true);
        next.Apply(new(GameEventKind.MapStart, returning, 4.5), 4.5);
        await ContinuationStore.ImportAsync(target, next.Current!, returning, default, cfg, returning.RespawnPosition, candidate);
        Check(next.Current!.PrefixClips.Single().RequestedEnd == 1.7 && next.Current.PrefixClips.Single().PositionJoin!.JudgmentTime == 1.2,
            "The 1.5s gate's buffered first checkpoint was lost or replayed with a new timestamp.");

        cfg = ScopeConfig("multi-visit-rollback"); entry = RecoveryMap("test/history:Normal", "A");
        source = RecoveryRun(cfg.OutputDirectory); ledger = new SegmentLedger(source, 1, 0, true);
        ledger.Apply(new(GameEventKind.MapStart, entry, .5), .5);
        var atB = entry with { Spawn = "B" };
        ledger.Apply(new(GameEventKind.Checkpoint, atB, 1.5), 1.5);
        ledger.Apply(new(GameEventKind.MapExit, atB, 2), 2);
        source.RecordingStopped = true; SaveRecoveryRun(source);
        returning = atB with { Key = Guid.NewGuid().ToString("N"), RouteId = Guid.NewGuid().ToString("N") };
        candidate = new ContinuationCatalog().Find(cfg.OutputDirectory, "", returning, true).Single();
        target = RecoveryRun(cfg.OutputDirectory); target.RecordingStopped = true; next = new SegmentLedger(target, 1, 0, true);
        next.Apply(new(GameEventKind.MapStart, returning, 4.2), 4.2);
        await ContinuationStore.ImportAsync(target, next.Current!, returning, default, cfg, returning.RespawnPosition, candidate);
        var atC = returning with { Spawn = "C" };
        next.Apply(new(GameEventKind.Checkpoint, atC, 4.5), 4.5);
        next.Apply(new(GameEventKind.MapExit, atC, 4.7), 4.7);
        ClockTailCalibration.Rebase(target, .2); SaveRecoveryRun(target);
        returning = atB with { Key = Guid.NewGuid().ToString("N"), RouteId = Guid.NewGuid().ToString("N") };
        candidate = new ContinuationCatalog().Find(cfg.OutputDirectory, "", returning, true).Single();
        Check(candidate.RunId == target.Id && candidate.Rollback, "An older visit was offered instead of its latest descendant.");
        var third = RecoveryRun(cfg.OutputDirectory); third.RecordingStopped = true;
        var last = new SegmentLedger(third, 1, 0, true); last.Apply(new(GameEventKind.MapStart, returning, 4.5), 4.5);
        await ContinuationStore.ImportAsync(third, last.Current!, returning, default, cfg, returning.RespawnPosition, candidate);
        Check(last.Current!.PrefixClips is [{ SourceRunId: var origin, RequestedEnd: 1.5 }] && origin == source.Id,
            "Multi-visit rollback lost its older checkpoint or rebased its source clock twice.");
        Check(new ContinuationCatalog().Find(cfg.OutputDirectory, "", returning with { Spawn = "A" }, true).Any(),
            "The original entry checkpoint was lost after multiple continuations.");
    }
    private static async Task<int> CrashWriter(string[] args)
    {
        var cfg = new RecorderConfig { TimingMode = "Manual", OutputDirectory = args[1], FfmpegPath = args[3], FfprobePath = args[4], UseRespawnPositionJoin = true };
        var fake = new FakeObs { Source = args[2] };
        await using var service = new RecorderService(() => cfg, () => fake);
        var map = RecoveryMap("test/killed:Normal");
        var started = NoticeTask(service, "started"); service.Toggle(map); await started.WaitAsync(TimeSpan.FromSeconds(10));
        var now = RecordClock.Now;
        service.Submit(new(GameEventKind.ManualCheckpoint, map, now + .1, Position: new(90, 0, "R")));
        service.Submit(new(GameEventKind.PositionSample, map, now + .4, Position: new(20, 0, "R")));
        service.Submit(new(GameEventKind.PositionSample, map, now + .6, Position: new(90, 0, "R")));
        var runDirectory = Path.GetDirectoryName(Path.GetDirectoryName(fake.RawFile!)!)!;
        var snapshotPath = Path.Combine(runDirectory, "recovery", "snapshot.json");
        await WaitFor(() => {
            try { return JsonSerializer.Deserialize<RecoverySnapshot>(File.ReadAllText(snapshotPath), JsonFiles.Options)?.PositionCount >= 3; }
            catch (IOException) { return false; }
        });
        File.WriteAllText(Path.Combine(cfg.OutputDirectory, "writer-ready.txt"), runDirectory);
        await Task.Delay(Timeout.Infinite);
        return 0;
    }
    private static async Task KilledRecorderRecovery()
    {
        var cfg = ScopeConfig("killed-recorder");
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardError = true, RedirectStandardOutput = true };
        if (Path.GetFileNameWithoutExtension(Environment.ProcessPath!).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(Program).Assembly.Location);
        foreach (var arg in new[] { "--crash-writer", cfg.OutputDirectory, Path.GetFullPath(fixture), Path.GetFullPath(cfg.FfmpegPath), Path.GetFullPath(cfg.FfprobePath) })
            start.ArgumentList.Add(arg);
        using var child = Process.Start(start)!;
        var error = child.StandardError.ReadToEndAsync();
        try {
            var ready = Path.Combine(cfg.OutputDirectory, "writer-ready.txt");
            await WaitFor(() => File.Exists(ready) || child.HasExited);
            if (!File.Exists(ready)) throw new Exception("Crash writer failed: " + await error);
            var directory = File.ReadAllText(ready);
            var run = ContinuationCatalog.ReadRun(cfg.OutputDirectory, Path.GetFileName(directory));
            Check(!run.RecordingStopped && RecoveryJournal.Active(run), "The child did not own a live recording.");
            child.Kill(); await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Check(!RecoveryJournal.Active(run), "Killed process left a live ownership claim.");
            var state = JsonSerializer.Deserialize<RecoverySnapshot>(File.ReadAllText(Path.Combine(directory, "recovery", "snapshot.json")), JsonFiles.Options)!;
            var entry = state.Map! with { Key = Guid.NewGuid().ToString("N"), RouteId = Guid.NewGuid().ToString("N") };
            var candidate = new ContinuationCatalog().Find(cfg.OutputDirectory, "", entry, true).Single();
            var target = RecoveryRun(cfg.OutputDirectory); target.RecordingStopped = true;
            var ledger = new SegmentLedger(target, 1, 0, true);
            ledger.Apply(new(GameEventKind.MapStart, entry, 4.5), 4.5);
            await ContinuationStore.ImportAsync(target, ledger.Current!, entry, default, cfg, entry.RespawnPosition, candidate);
            var clip = ledger.Current!.PrefixClips.Single();
            Check(clip.PositionJoin is { Outcome: "matched" } && clip.RequestedEnd < 1 && clip.RequestedEnd == clip.PositionJoin.Selected!.Time,
                "Recovery after process termination failed to use its persisted game position or kept the later raw tail.");
        } finally {
            if (!child.HasExited) { child.Kill(); await child.WaitForExitAsync(); }
        }
    }
    private static MapInfo RecoveryMap(string sid, string spawn = "B") => new(Guid.NewGuid().ToString("N"), sid, "Recovery test", spawn,
        RouteId: Guid.NewGuid().ToString("N"), SaveSlot: 41, Room: "R", RespawnPosition: new(20, 0, "R"));
    private static RunManifest RecoveryRun(string output)
    {
        var run = new RunManifest { OutputDirectory = output, ClockTailStatus = "disabled" };
        run.Directory = IntervalSources.RunDirectory(output, run.Id);
        Directory.CreateDirectory(Path.Combine(run.Directory, "raw"));
        File.Copy(fixture, Path.Combine(run.Directory, "raw", "0.mkv"));
        run.RawFiles = ["0.mkv"];
        return run;
    }
    private static void SaveRecoveryRun(RunManifest run)
    {
        run.ManifestRevision++;
        JsonFiles.SaveDurable(Path.Combine(run.Directory, "session.json"), run);
    }
    private static async Task CrashContinuation()
    {
        var cfg = ScopeConfig("crash-continuation");
        var entry = RecoveryMap("test/crash:Normal", "A");
        var source = RecoveryRun(cfg.OutputDirectory);
        var ledger = new SegmentLedger(source, 1, 0, true);
        ledger.Apply(new(GameEventKind.MapStart, entry, .5), .5);
        var checkpoint = entry with { Spawn = "B" };
        ledger.Apply(new(GameEventKind.Checkpoint, checkpoint, 1.2, Position: new(90, 0, "R")), 1.2);
        SaveRecoveryRun(source);
        ledger.Apply(new(GameEventKind.PositionSample, checkpoint, 1.7, Position: new(20, 0, "R")), 1.7);
        ledger.Apply(new(GameEventKind.PositionSample, checkpoint, 1.9, Position: new(80, 0, "R")), 1.9);
        var journal = new RecoveryJournal();
        journal.Write(source, ledger, checkpoint, 1.9, [], 0, true);
        var snapshotPath = Path.Combine(source.Directory, "recovery", "snapshot.json");
        var snap = JsonSerializer.Deserialize<RecoverySnapshot>(File.ReadAllText(snapshotPath), JsonFiles.Options)!;
        var positionsPath = Path.Combine(source.Directory, "recovery", snap.PositionsFile!);
        var firstLength = new FileInfo(positionsPath).Length;
        ledger.Apply(new(GameEventKind.PositionSample, checkpoint, 2, Position: new(85, 0, "R")), 2);
        journal.Write(source, ledger, checkpoint, 2, [], 0, true);
        Check(new FileInfo(positionsPath).Length > firstLength && File.ReadAllLines(positionsPath).Length == 2,
            "Position snapshots rewrote their history instead of appending new samples.");
        // Interrupted final writes must not invalidate a committed snapshot.
        File.AppendAllText(positionsPath, "{truncated");
        File.WriteAllText(snapshotPath, "{truncated");
        var saved = ContinuationCatalog.ReadRun(cfg.OutputDirectory, source.Id);
        Check(saved.Maps.Single().Attempts.Single().PendingPositions.Count == 0 && !saved.RecordingStopped,
            "The fixture did not lose in-memory samples or remain unclosed.");
        var returning = checkpoint with { Key = Guid.NewGuid().ToString("N"), RouteId = Guid.NewGuid().ToString("N") };
        var catalog = new ContinuationCatalog();
        var candidate = catalog.Find(cfg.OutputDirectory, "", returning, true).Single();
        Check(!candidate.Rollback && candidate.RequiresChoice, "A different route ID must require an explicit choice, even after a crash.");
        var target = RecoveryRun(cfg.OutputDirectory); target.RecordingStopped = true;
        var next = new SegmentLedger(target, 1, 0, true);
        next.Apply(new(GameEventKind.MapStart, returning, 4.3), 4.3);
        await ContinuationStore.ImportAsync(target, next.Current!, returning, default, cfg, returning.RespawnPosition, candidate);
        Check(next.Current!.PrefixClips.Single().RequestedEnd == 1.7 && next.Current.RouteId == entry.RouteId,
            "Crash recovery lost the matching position, used OBS's later tail or failed to adopt the route.");
        next.Apply(new(GameEventKind.Complete, returning, 5.5), 5.5);
        var media = new MediaExporter(cfg); await IntervalSources.BindAsync(target, media, default);
        var output = await media.CompleteAsync(target, next.Current, default);
        var pixels = await Pixels(output, "crash-recovered");
        Check(pixels.Length / 12 == 144 && (await media.ProbeAsync(output, default)).AudioTracks == 2,
            "Crash continuation lost frames or audio tracks.");
        for (int frame = 0; frame < pixels.Length / 12; frame++)
            Check(pixels[frame * 12 + 1] < 80 && (frame < 72 ? pixels[frame * 12] > 150 : pixels[frame * 12 + 2] > 150),
                "Crash/desktop/failed footage leaked into the recovered route.");
        var recovered = ContinuationCatalog.ReadRun(cfg.OutputDirectory, source.Id);
        Check(recovered.RecordingStopped && recovered.Maps.Single().Suspended && recovered.Maps.Single().Interruption == "crash",
            "Crash recovery did not publish a closed, suspended source.");
        var write = File.GetLastWriteTimeUtc(Path.Combine(source.Directory, "session.json"));
        await ContinuationCatalog.PrepareAsync(recovered, recovered.Maps.Single(), cfg, default);
        Check(File.GetLastWriteTimeUtc(Path.Combine(source.Directory, "session.json")) == write, "Repeated recovery reapplied the old snapshot.");
    }
    private static async Task ReturnRollbackAndCatalog()
    {
        var cfg = ScopeConfig("return-rollback");
        var first = RecoveryMap("test/return:Normal", "A");
        var source = RecoveryRun(cfg.OutputDirectory);
        var ledger = new SegmentLedger(source, 0, 0, true);
        ledger.Apply(new(GameEventKind.MapStart, first, .5), .5);
        ledger.Apply(new(GameEventKind.Checkpoint, first with { Spawn = "B" }, 1.5), 1.5);
        ledger.Apply(new(GameEventKind.Checkpoint, first with { Spawn = "C" }, 3), 3);
        ledger.Apply(new(GameEventKind.MapExit, first with { Spawn = "C" }, 3.2), 3.2);
        source.RecordingStopped = true; SaveRecoveryRun(source);
        Check(ledger.Current is { Suspended: true, Interruption: "return", ResumeSpawn: "C" }, "Ordinary return was not registered for continuation.");
        var returning = first with { Key = Guid.NewGuid().ToString("N"), RouteId = Guid.NewGuid().ToString("N"), Spawn = "B" };
        var catalog = new ContinuationCatalog();
        var candidate = catalog.Find(cfg.OutputDirectory, "", returning, true).Single();
        Check(candidate.Rollback, "Returning to an earlier respawn did not select a rollback point.");
        var target = RecoveryRun(cfg.OutputDirectory); target.RecordingStopped = true;
        var next = new SegmentLedger(target, 0, 0, true);
        next.Apply(new(GameEventKind.MapStart, returning, 4.5), 4.5);
        await ContinuationStore.ImportAsync(target, next.Current!, returning, default, cfg, returning.RespawnPosition, candidate);
        next.Apply(new(GameEventKind.Complete, returning, 5.5), 5.5);
        var media = new MediaExporter(cfg); await IntervalSources.BindAsync(target, media, default);
        var output = await media.CompleteAsync(target, next.Current!, default);
        var pixels = await Pixels(output, "rollback-recovered");
        // Rollback includes the confirmed checkpoint's frame.
        Check(pixels.Length / 12 == 121 && pixels.Where((_, i) => i % 12 == 1).All(value => value < 80),
            "Rollback retained replayed green progress or lost the checkpoint frame.");
        Check(ContinuationCatalog.ReadRun(cfg.OutputDirectory, source.Id).Maps.Single().SuccessfulClips.Single().RequestedEnd == 3,
            "Rollback destroyed the original successful route.");
        SaveRecoveryRun(target);
        Check(catalog.Find(cfg.OutputDirectory, "", returning, true).Count == 0, "A completed descendant allowed its old ancestors to reconnect.");
        Check(catalog.Find(cfg.OutputDirectory, "", returning with { NewAttempt = true }, true).Count == 0, "Explicit chapter restart auto-joined an old route.");

        var abandoned = RecoveryRun(cfg.OutputDirectory);
        var dead = new SegmentLedger(abandoned, 0, 0, true);
        dead.Apply(new(GameEventKind.MapStart, returning, .5), .5);
        dead.Apply(new(GameEventKind.ManualCheckpoint, returning, 1), 1);
        dead.Apply(new(GameEventKind.Abandon, returning, 2), 2);
        abandoned.RecordingStopped = true; SaveRecoveryRun(abandoned);
        Check(catalog.Find(cfg.OutputDirectory, "", returning, true).Count == 0, "A discarded restart was considered recoverable.");
    }
    private static async Task RecoveryGuards()
    {
        var cfg = ScopeConfig("recovery-guards"); var entry = RecoveryMap("test/guards:Normal");
        var run = RecoveryRun(cfg.OutputDirectory); var ledger = new SegmentLedger(run, 1, 0, true);
        ledger.Apply(new(GameEventKind.MapStart, entry, .5), .5);
        ledger.Apply(new(GameEventKind.ManualCheckpoint, entry, 1.2), 1.2);
        run.RecordingProcessId = Environment.ProcessId; run.RecordingProcessStarted = Process.GetCurrentProcess().StartTime.ToUniversalTime();
        SaveRecoveryRun(run);
        using (var owner = RecoveryJournal.TryLock(run)) {
            Check(new ContinuationCatalog().Find(cfg.OutputDirectory, "", entry, true).Count == 0, "A live game's recording was offered for recovery.");
            var rejected = false;
            try { await ContinuationCatalog.PrepareAsync(run, ledger.Current!, cfg, default); } catch (IOException) { rejected = true; }
            Check(rejected && !run.RecordingStopped, "Recovery finalized a project still owned by the game.");
        }
        using (var raw = new FileStream(Path.Combine(run.Directory, "raw", "0.mkv"), FileMode.Open, FileAccess.Read, FileShare.Read)) {
            var rejected = false;
            try { await ContinuationCatalog.PrepareAsync(run, ledger.Current!, cfg, default); } catch (IOException) { rejected = true; }
            Check(rejected && !ContinuationCatalog.ReadRun(cfg.OutputDirectory, run.Id).RecordingStopped, "Recovery marked an open raw file stopped.");
        }
        // A bad latest manifest can fall back to the previous committed copy.
        SaveRecoveryRun(run); File.WriteAllText(Path.Combine(run.Directory, "session.json"), "{truncated");
        var recovered = ContinuationCatalog.ReadRun(cfg.OutputDirectory, run.Id);
        await ContinuationCatalog.PrepareAsync(recovered, recovered.Maps.Single(), cfg, default);
        Check(recovered.Maps.Single().SuccessfulClips.Single().RequestedEnd == 1.2, "Fallback invented an unconfirmed crash tail.");
        var catalog = new ContinuationCatalog();
        Check(catalog.Find(cfg.OutputDirectory, "", entry with { SaveSlot = 42 }, true).Count == 0 &&
            catalog.Find(cfg.OutputDirectory, "", entry with { Sid = "test/guards:BSide" }, true).Count == 0 &&
            catalog.Find(cfg.OutputDirectory, "", entry, false).Count == 0, "Scan crossed a save slot, difficulty or recording mode.");
        var outsider = Path.Combine(testRoot, "outside-recovery.jsonl"); File.WriteAllText(outsider, "keep");
        Check(File.ReadAllText(outsider) == "keep", "Unrelated files were changed.");
    }
    private static async Task ContinuationChoicePersistence()
    {
        var cfg = ScopeConfig("continuation-choices");
        cfg.CleanRawAfterExport = true;
        var entry = RecoveryMap("test/choice:Normal");
        var originals = new List<RunManifest>();
        for (var i = 0; i < 2; i++) {
            var source = RecoveryRun(cfg.OutputDirectory); var ledger = new SegmentLedger(source, 0, 0, true);
            var old = entry with { RouteId = Guid.NewGuid().ToString("N") };
            ledger.Apply(new(GameEventKind.MapStart, old, .5), .5);
            ledger.Apply(new(GameEventKind.ManualCheckpoint, old, 1.2), 1.2);
            ledger.Apply(new(GameEventKind.MapExit, old, 1.4), 1.4);
            source.RecordingStopped = true; SaveRecoveryRun(source); originals.Add(source);
        }
        var launched = new List<string>();
        var fake = new FakeObs { Source = fixture };
        string manifest;
        await using (var service = new RecorderService(() => cfg, () => fake, (path, _) => launched.Add(path))) {
            var started = NoticeTask(service, "started"); service.Toggle(entry); await started.WaitAsync(TimeSpan.FromSeconds(10));
            await WaitFor(() => service.ContinuationChoices.Count == 1);
            Check(service.ContinuationChoices.Single().Candidates.Count == 2, "Ambiguous routes were automatically merged.");
            service.Submit(new(GameEventKind.Complete, entry, RecordClock.Now + .3));
            await WaitFor(() => !service.Status.Recording);
            manifest = Path.Combine(Path.GetDirectoryName(fake.RawFile!)!, "..", "session.json");
            Check(launched.Count == 0 && JsonFiles.ReadManifest(manifest).Maps.Single().PendingContinuationEntry != null,
                "The completed video was exported before the player chose a prefix.");
        }
        var connections = 0;
        IObsClient UnexpectedConnection() {
            Interlocked.Increment(ref connections);
            throw new InvalidOperationException("Continuation choice restoration should not instantiate OBS.");
        }
        await using (var restored = new RecorderService(() => cfg, UnexpectedConnection, (path, _) => launched.Add(path))) {
            restored.ResumeProcessing();
            await WaitFor(() => restored.ContinuationChoices.Count == 1);
            Check(connections == 0, "Restoring menu choices connected to OBS without arming.");
            var choice = restored.ContinuationChoices.Single(); var candidate = choice.Candidates[0];
            restored.ChooseContinuation(choice.Id, candidate.RunId, candidate.MapId);
            await WaitFor(() => launched.Count == 1);
            var final = JsonFiles.ReadManifest(manifest);
            Check(final.Maps.Single().PrefixClips.Count == 1 && final.Maps.Single().PendingContinuationEntry == null &&
                final.Maps.Single().PreviousRunId == candidate.RunId, "A saved choice did not restore its selected prefix.");
            var job = launched.Single();
            Check(await BackgroundProcessing.RunAsync(job) == 0, "The chosen completed route could not be processed.");
            Check(!File.Exists(Path.Combine(originals.Single(r => r.Id == candidate.RunId).Directory, "raw", "0.mkv")) &&
                File.Exists(Path.Combine(originals.Single(r => r.Id != candidate.RunId).Directory, "raw", "0.mkv")),
                "Cleanup removed an unselected project or retained a fully covered selected source.");
        }
        // A second crash while a menu decision is outstanding must not make
        // that pending recording/choice invisible at the next startup.
        var interrupted = RecoveryRun(cfg.OutputDirectory);
        var pending = new SegmentLedger(interrupted, 1, 0, true);
        var crashedEntry = entry with { Key = Guid.NewGuid().ToString("N"), RouteId = Guid.NewGuid().ToString("N") };
        pending.Apply(new(GameEventKind.MapStart, crashedEntry, .5), .5);
        pending.Apply(new(GameEventKind.ManualCheckpoint, crashedEntry, 1, Position: new(90, 0, "R")), 1);
        pending.Current!.PendingContinuationEntry = crashedEntry;
        SaveRecoveryRun(interrupted);
        pending.Apply(new(GameEventKind.PositionSample, crashedEntry, 1.4, Position: new(20, 0, "R")), 1.4);
        new RecoveryJournal().Write(interrupted, pending, crashedEntry, 1.4, [], 0, true);
        await using var recoveredChoice = new RecorderService(() => cfg, UnexpectedConnection);
        recoveredChoice.ResumeProcessing(); await WaitFor(() => recoveredChoice.ContinuationChoices.Count == 1);
        recoveredChoice.ChooseContinuation(recoveredChoice.ContinuationChoices.Single().Id, null, null);
        await WaitFor(() => recoveredChoice.ContinuationChoices.Count == 0);
        var sealedChoice = ContinuationCatalog.ReadRun(cfg.OutputDirectory, interrupted.Id);
        Check(sealedChoice.RecordingStopped && sealedChoice.Maps.Single().PendingContinuationEntry == null &&
            sealedChoice.Maps.Single().SuccessfulClips.Single().PositionJoin is { Pending: true, Samples.Count: > 0 } && connections == 0,
            "An outstanding choice lost its crash snapshot or contacted OBS during offline recovery.");
    }
}
