using CelesteAutoRecord.Core;
using System.Text.Json;

internal static partial class Program
{
    private static async Task RunCrossDayTests()
    {
        await Test("practice, dead finish and empty sessions never publish or delete unconfirmed visits", CrossDayNoLocal);
        await Test("missing history waits across restart, retries after repair, and validates both visits", CrossDayMissing);
        await Test("a black or excluded first or last visit blocks publication and both cleanup paths", CrossDayFiltered);
        await Test("directory restore failure still queues export; closed orphan is scheduled exactly once", CrossDayOrphans);
        await Test("re-export can attach an earlier visit without changing originals, completed jobs or manifests", CrossDayReexport);
        await Test("rollback to entry and switches of mode or route require explicit choice", CrossDayChoices);
        await Test("missing folder reappears during live recording and separate export is explicit", CrossDayRescan);
    }
    private static string Manifest(RunManifest r) => Path.Combine(r.Directory, "session.json");
    private static (RecorderConfig Cfg, MapInfo Entry, RunManifest Old) FirstDay(string name)
    {
        var cfg = ScopeConfig("two-days-" + name);
        cfg.CleanRawAfterExport = true;
        var entry = RecoveryMap("test/two-days:Normal");
        var old = RecoveryRun(cfg.OutputDirectory); old.Created = old.Created.AddDays(-1);
        var ledger = new SegmentLedger(old, 1, 0, true);
        ledger.Apply(new(GameEventKind.MapStart, entry, .5), .5);
        ledger.Apply(new(GameEventKind.ManualCheckpoint, entry, 1.5), 1.5);
        ledger.Apply(new(GameEventKind.Suspend, entry, 2), 2);
        old.RecordingStopped = true;
        SaveRecoveryRun(old); ContinuationStore.Publish(old, ledger.Current!);
        return (cfg, entry with { Key = "today", Resuming = true, Partial = true }, old);
    }
    private static RunManifest LastDay(RecorderConfig cfg, MapInfo entry)
    {
        var run = RecoveryRun(cfg.OutputDirectory);
        var ledger = new SegmentLedger(run, 1, 0, true);
        ledger.Apply(new(GameEventKind.MapStart, entry, 4.2), 4.2);
        ledger.Apply(new(GameEventKind.Complete, entry, 5.2), 5.2);
        run.RecordingStopped = true; SaveRecoveryRun(run);
        return run;
    }
    private static async Task CrossDayNoLocal()
    {
        foreach (var scenario in new[] { "practice", "dead", "empty" }) {
            var (cfg, entry, old) = FirstDay(scenario);
            if (scenario == "empty") entry = entry with { Sid = "other", Resuming = false, RouteId = Guid.NewGuid().ToString("N") };
            var fake = new FakeObs { Source = fixture };
            var jobs = new List<string>();
            await using var recorder = new RecorderService(() => cfg, () => fake, (job, _) => jobs.Add(job));
            var start = NoticeTask(recorder, "started");
            recorder.Toggle(entry); await start.WaitAsync(TimeSpan.FromSeconds(10));
            var now = RecordClock.Now;
            var warning = NoticeTask(recorder, scenario == "empty" ? "no_footage" : "no_current_footage");
            recorder.Submit(new(scenario == "dead" ? GameEventKind.Death : GameEventKind.JudgmentsPause, entry, now + .1));
            recorder.Submit(new(scenario == "dead" ? GameEventKind.FinishRecording : GameEventKind.Complete, entry, now + .8));
            await warning.WaitAsync(TimeSpan.FromSeconds(10));
            recorder.ResumeProcessing(true); await recorder.StopAndWaitAsync();
            var map = JsonFiles.ReadManifest(Path.Combine(Path.GetDirectoryName(fake.RawFile!)!, "..", "session.json")).Maps.Single();
            Check(jobs.Count == 0 && map.Partial && map.FinalPath == null && !BackgroundProcessing.FindJobs(cfg.OutputDirectory).Any(),
                "Unconfirmed visit created a completion job.");
            await MaterialCleanup.ClearAsync(cfg);
            Check(File.Exists(fake.RawFile) && File.Exists(IntervalSources.RawPaths(old).Single()), "Unconfirmed footage was deleted.");
            if (scenario != "empty")
                Check(new ContinuationCatalog().Find(cfg.OutputDirectory, "", entry, true).Single().RunId == old.Id,
                    "A zero-contribution completion hid the last usable visit.");
        }
    }
    private static async Task CrossDayMissing()
    {
        var (cfg, entry, old) = FirstDay("missing");
        var raw = IntervalSources.RawPaths(old).Single();
        File.Move(raw, raw + ".offline");
        var fake = new FakeObs { Source = fixture };
        var jobs = new List<string>();
        await using (var service = new RecorderService(() => cfg, () => fake, (p, _) => jobs.Add(p))) {
            var started = NoticeTask(service, "started");
            service.Toggle(entry); await started.WaitAsync(TimeSpan.FromSeconds(10));
            Check(service.ContinuationChoices.Count == 1, "Import failure did not retain a choice.");
            service.Submit(new(GameEventKind.Complete, entry, RecordClock.Now + 1));
            await service.StopAndWaitAsync();
            Check(jobs.Count == 0 && File.Exists(fake.RawFile), "Missing history caused a current-only export.");
        }
        File.Move(raw + ".offline", raw);
        await using var retry = new RecorderService(() => cfg, () => throw new Exception("Offline retry opened OBS"), (p, _) => jobs.Add(p));
        retry.ResumeProcessing(true); await retry.StopAndWaitAsync();
        var choice = retry.ContinuationChoices.Single();
        Check(jobs.Count == 0, "Unresolved choice turned into an orphan job.");
        retry.ChooseContinuation(choice.Id, old.Id, old.Maps.Single().Id);
        await retry.StopAndWaitAsync();
        var path = jobs.Single();
        Check(await BackgroundProcessing.RunAsync(path) == 0, "Repaired visit failed to render.");
        var completed = JsonFiles.ReadManifest(Path.Combine(Path.GetDirectoryName(fake.RawFile!)!, "..", "session.json")).Maps.Single();
        Check(completed.SourceAudit?.Visits is [{ KeptFrames: > 0 }, { KeptFrames: > 0 }] && File.Exists(completed.FinalPath),
            "Repaired export did not verify both source visits.");
    }
    private static async Task CrossDayFiltered()
    {
        var black = Path.Combine(testRoot, "cross-black.mkv");
        await MediaExporter.ProcessAsync(config.FfmpegPath, ["-v","error","-f","lavfi","-i","color=black:s=320x180:r=60:d=6",
            "-f","lavfi","-i","sine=duration=6","-map","0:v","-map","1:a","-map","1:a","-c:v","libx264","-c:a","aac",black], default);
        foreach (var first in new[] { true, false }) foreach (var exclusion in new[] { true, false }) {
            var (cfg, entry, old) = FirstDay($"filtered-{first}-{exclusion}");
            var run = LastDay(cfg, entry);
            var map = run.Maps.Single();
            var affected = first ? old : run;
            if (exclusion) affected.ExcludedIntervals.Add(new(0, 6, "speedrun-state"));
            else File.Copy(black, IntervalSources.RawPaths(affected).Single(), true);
            SaveRecoveryRun(affected);
            await ContinuationStore.ImportAsync(run, map, entry, default, cfg);
            SaveRecoveryRun(run);
            var job = BackgroundProcessing.Prepare(run, map, cfg);
            Check(await BackgroundProcessing.RunAsync(job) == 1 && BackgroundProcessing.ReadStatus(job) is { State: "failed" } status &&
                status.Error.Contains(affected.Id), "A fully filtered recording was silently omitted.");
            var stats = JsonSerializer.Deserialize<List<SourceContribution>>(File.ReadAllText(Path.Combine(run.Directory, "merge", map.Id, "source-coverage.json")))!;
            Check(stats.Single(x => x.RunId == affected.Id).KeptFrames == 0 && stats.Single(x => x.RunId != affected.Id).KeptFrames > 0,
                "Audit did not isolate the lost visit.");
            await MaterialCleanup.ClearAsync(cfg);
            Check(new[] { old, run }.All(r => File.Exists(IntervalSources.RawPaths(r).Single())) &&
                !File.Exists(MediaExporter.CompletedPath(run, map)), "Partial output published or originals lost.");
        }
    }
    private static async Task CrossDayOrphans()
    {
        var (cfg, entry, _) = FirstDay("orphan");
        var fake = new FakeObs { Source = fixture, FailDirectoryRestore = true };
        var jobs = new List<string>();
        await using var recorder = new RecorderService(() => cfg, () => fake, (p, _) => jobs.Add(p));
        var started = NoticeTask(recorder, "started"); var warning = NoticeTask(recorder, "restore_directory_failed");
        recorder.Toggle(entry); await started.WaitAsync(TimeSpan.FromSeconds(10));
        recorder.Submit(new(GameEventKind.Complete, entry, RecordClock.Now + .8));
        await recorder.StopAndWaitAsync();
        Check(warning.IsCompleted && jobs.Count == 1, "OBS restore failure lost a completed job.");
        var orphan = LastDay(cfg, entry with { Resuming = false, Sid = "orphan" });
        recorder.ResumeProcessing(); recorder.ResumeProcessing(true); await recorder.StopAndWaitAsync();
        Check(jobs.Count == 2 && jobs[1].Contains(orphan.Id) && !JsonSerializer.Deserialize<ProcessingJob>(File.ReadAllText(jobs[1]))!.Media.CleanRawAfterExport,
            "Recovery did not create exactly one conservative replacement job.");
    }
    private static async Task CrossDayReexport()
    {
        var (cfg, entry, old) = FirstDay("reexport"); cfg.CleanRawAfterExport = false;
        var run = LastDay(cfg, entry);
        var job = BackgroundProcessing.Prepare(run, run.Maps.Single(), cfg);
        Check(await BackgroundProcessing.RunAsync(job) == 0, "Separate fixture failed.");
        var original = BackgroundProcessing.ReadStatus(job)!.FinalPath!;
        var tracked = new[] { Manifest(old), Manifest(run), original, job, BackgroundProcessing.StatusPath(job) };
        var before = tracked.Select(File.ReadAllBytes).ToArray();
        var output = await Recovery.ReexportAsync(Manifest(run), cfg, Manifest(old));
        var pixels = await Pixels(output, "cross-reexport");
        Check(pixels.Length == 120 * 12 && Enumerable.Range(0,120).All(i => pixels[i * 12 + (i < 60 ? 0 : 2)] > 150),
            "Repair did not preserve red then blue in the new file.");
        Check(output != original && tracked.Select((path, i) => File.ReadAllBytes(path).SequenceEqual(before[i])).All(x => x),
            "Re-export changed the old video, project or job.");
        old.Maps.Single().SaveSlot++; SaveRecoveryRun(old);
        bool refused = false;
        try { await Recovery.ReexportAsync(Manifest(run), cfg, Manifest(old)); } catch (InvalidDataException) { refused = true; }
        Check(refused, "Manual repair crossed save slots.");
    }
    private static async Task CrossDayChoices()
    {
        var (cfg, entry, old) = FirstDay("mismatch");
        var catalog = new ContinuationCatalog();
        var lostRoute = entry with { RouteId = Guid.NewGuid().ToString("N"), Spawn = "new-entry" };
        Check(catalog.Find(cfg.OutputDirectory, "", lostRoute, false).Single() is { RequiresChoice: true, FullHistory: true },
            "Loading a save with changed route, spawn and recording mode lost the manual recovery option.");
        Check(catalog.Find(cfg.OutputDirectory, "", entry, false).Single().RequiresChoice, "Mode switch silently discarded history.");
        Check(catalog.Find(cfg.OutputDirectory, "", entry with { RouteId = Guid.NewGuid().ToString("N") }, true).Single().RequiresChoice,
            "Different route auto-joined.");
        old.Maps.Single().ResumeSpawn = "later"; SaveRecoveryRun(old);
        var choice = catalog.Find(cfg.OutputDirectory, "", entry, true).Single();
        Check(choice is { RequiresChoice: true, FullHistory: true, Rollback: false }, "Rollback would drop the entire prior day.");
        var today = LastDay(cfg, entry);
        await ContinuationStore.ImportAsync(today, today.Maps.Single(), entry, default, cfg, candidate: choice);
        Check(today.Maps.Single().PrefixClips.Count == 1 && today.Maps.Single().Partial, "Explicit full history failed.");
    }
    private static async Task CrossDayRescan()
    {
        var (cfg, entry, old) = FirstDay("rescan");
        var path = Manifest(old);
        File.Move(path, path + ".offline");
        var fake = new FakeObs { Source = fixture };
        var jobs = new List<string>();
        await using var service = new RecorderService(() => cfg, () => fake, (p, _) => jobs.Add(p));
        var started = NoticeTask(service, "started");
        service.Toggle(entry); await started.WaitAsync(TimeSpan.FromSeconds(10));
        var first = service.ContinuationChoices.Single();
        Check(first.Candidates.Count == 0, "Missing recording silently selected a stale route.");
        File.Move(path + ".offline", path);
        service.ResumeProcessing(true);
        await WaitFor(() => service.ContinuationChoices.Single().Candidates.Count == 1);
        service.ChooseContinuation(first.Id, null, null);
        service.Submit(new(GameEventKind.Complete, entry, RecordClock.Now + 1));
        await service.StopAndWaitAsync();
        Check(await BackgroundProcessing.RunAsync(jobs.Single()) == 0, "Explicit separate export failed.");
        var final = JsonFiles.ReadManifest(Path.Combine(Path.GetDirectoryName(fake.RawFile!)!, "..", "session.json")).Maps.Single();
        Check(final.SeparateRecording && final.Partial && final.PrefixClips.Count == 0 && final.RouteId != entry.RouteId &&
            File.Exists(fake.RawFile) && File.Exists(IntervalSources.RawPaths(old).Single()), "Separate recording destroyed or replaced prior material.");
    }
}
