using CelesteAutoRecord.Core;

internal static partial class Program
{
    private static async Task Run140()
    {
        await Test("readable multilingual names, collision, first day and non-destructive re-export", Names140);
        await Test("100 golden restarts, one capture, intro, card idle, two maps and deferred export", Continuous140);
        await Test("intro and stats cannot mask a filtered gameplay section", Filtered140);
        await Test("recording library exact join, preview, direct join, recycle, restore and shared-source guard", Library140);
    }
    private static async Task Names140()
    {
        var (cfg, entry, old) = FirstDay("names140");
        var today = LastDay(cfg, entry);
        var map = today.Maps.Single(); map.Name = "春の山巅 Normal";
        JsonFiles.Save(Manifest(today), today);
        var path = await Recovery.ReexportAsync(Manifest(today), cfg, Manifest(old));
        var again = await Recovery.ReexportAsync(Manifest(today), cfg, Manifest(old));
        Check(File.Exists(path) && Path.GetFileName(path).StartsWith($"春の山巅 - {old.Created:yyyy-MM-dd HH-mm-ss}") &&
            again.EndsWith(" (2).mkv") && File.Exists(again), "Filename collision or wrong day");
    }
    private static async Task Continuous140()
    {
        var cfg = ScopeConfig("record140"); cfg.RecordMenusAndLobbies = true;
        var fake = new FakeObs { Source = fixture };
        var jobs = new List<string>();
        await using var service = new RecorderService(() => cfg, () => fake, (path, _) => jobs.Add(path));
        var started = NoticeTask(service, "started"); service.Toggle(); await started.WaitAsync(TimeSpan.FromSeconds(15));
        var now = RecordClock.Now;
        for (int i = 0; i < 100; i++) {
            var entry = Map("gold" + i) with { NewAttempt = i > 0 };
            service.Submit(new(GameEventKind.MapStart, entry, now + .4 + i * .01, PanelStart: i == 0 ? now : null));
            service.Submit(new(GameEventKind.Checkpoint, entry, now + .401 + i * .01));
            service.Submit(new(GameEventKind.Death, entry, now + .405 + i * .01));
            service.Submit(new(GameEventKind.Abandon, entry, now + .408 + i * .01, GoldenRestart: true));
        }
        var win = Map("win") with { NewAttempt = true };
        service.Submit(new(GameEventKind.MapStart, win, now + 1.5));
        service.Submit(new(GameEventKind.Complete, win, now + 3, GapStart: now + 2.1, GapEnd: now + 2.6));
        var next = Map("second");
        service.Submit(new(GameEventKind.MapStart, next, now + 4));
        service.Submit(new(GameEventKind.Complete, next, now + 5));
        await service.StopAndWaitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        var run = JsonFiles.ReadManifest(Path.Combine(Path.GetDirectoryName(fake.RawFile!)!, "..", "session.json"));
        var map = run.Maps.Single(m => m.Key == "win");
        Check(fake.Starts == 1 && fake.Stops == 1 && jobs.Count == 2 && map.GoldenRestarts == 100 &&
            map.SuccessfulClips.Count() == 2 && map.Intro != null && map.Attempts.Single().Start > map.Intro.RequestedEnd + 1 &&
            run.ExcludedIntervals.Single().Reason == "card-idle", "Restart lost intro, retained failed life, or closed capture");
        foreach (var job in jobs) Check(await BackgroundProcessing.RunAsync(job, Console.WriteLine) == 0, "Multi-map export failed");
        var saved = IntervalSources.LoadRun(cfg.OutputDirectory, run.Id);
        Check(saved.Maps.Count(m => File.Exists(m.FinalPath)) == 2, "Missing shared outputs");
        var duration = (await new MediaExporter(cfg).ProbeAsync(saved.Maps.Single(m => m.Key == "win").FinalPath!, default)).VideoDuration;
        Check(Math.Abs(duration - 1.4) < .09, $"Expected intro plus gameplay minus gap: {duration}");
        var rows = RecordingLibrary.Scan(cfg.OutputDirectory);
        var renamed = saved.Maps.Single(m => m.Key == "win");
        var row = rows.Single(r => r.Final == renamed.FinalPath);
        renamed.Name = "山巅 BSide";
        JsonFiles.Save(Manifest(saved), saved);
        await RecordingLibrary.ExecuteAsync(cfg, new("rename", [row.Key]));
        var updated = IntervalSources.LoadRun(cfg.OutputDirectory, run.Id).Maps.Single(m => m.Key == "win");
        Check(File.Exists(updated.FinalPath) && Path.GetFileName(updated.FinalPath!).StartsWith("山巅 B面 - ") &&
            updated.ExportedTo?.FinalPath == updated.FinalPath && !File.Exists(row.Final) &&
            BackgroundProcessing.ReadStatus(jobs[0])?.FinalPath == updated.FinalPath, "Rename broke job receipt");
        try { await RecordingLibrary.ExecuteAsync(cfg, new("trash", [rows[0].Key])); throw new Exception("Deleted shared raw"); }
        catch (InvalidDataException) { }
    }
    private static async Task Filtered140()
    {
        var (cfg, entry, _) = FirstDay("card-only");
        var run = LastDay(cfg, entry);
        var map = run.Maps.Single();
        map.Intro = new SavedClip { Start = 0, RequestedEnd = .5, IsIntro = true, SourceRunId = run.Id, MapSessionId = map.Id };
        map.GameplayEnd = 4.8;
        run.ExcludedIntervals.Add(new(4, 4.85, "speedrun-state"));
        SaveRecoveryRun(run);
        var job = BackgroundProcessing.Prepare(run, map, cfg);
        Check(await BackgroundProcessing.RunAsync(job) == 1 && BackgroundProcessing.ReadStatus(job)!.Error.Contains("No gameplay frames") &&
            File.Exists(IntervalSources.RawPaths(run).Single()), "Menu-only export allowed");
    }
    private static async Task Library140()
    {
        var (cfg, entry, old) = FirstDay("lib140");
        var last = LastDay(cfg, entry);
        var before = File.ReadAllBytes(Manifest(last));
        var keys = RecordingLibrary.Scan(cfg.OutputDirectory).OrderBy(r => r.Time).Select(r => r.Key).ToArray();
        Check(keys.Length == 2, "Library list missing runs");
        var media = new MediaExporter(cfg);
        foreach (var action in new[] {"join", "preview", "concat"}) {
            var result = (string)await RecordingLibrary.ExecuteAsync(cfg, new(action, keys));
            Check(Math.Abs((await media.ProbeAsync(result, default)).VideoDuration - 2) < .1, "Join duration " + action);
        }
        Check(before.SequenceEqual(File.ReadAllBytes(Manifest(last))), "Changed manifest");
        await RecordingLibrary.ExecuteAsync(cfg, new("trash", [keys[0]]));
        Check(!File.Exists(Manifest(old)) && RecordingLibrary.Scan(cfg.OutputDirectory).Any(r => r.State == "回收站"), "Recycle failed");
        await RecordingLibrary.ExecuteAsync(cfg, new("restore", ["trash/" + keys[0]]));
        Check(File.Exists(Manifest(old)), "Restore failed");
        var cache = Path.Combine(old.Directory, "merge", old.Maps.Single().Id, "checkpoints");
        Directory.CreateDirectory(cache);
        var tmp = Path.Combine(cache, "encoded_test.mkv"); File.WriteAllText(tmp, "test cache");
        await RecordingLibrary.ExecuteAsync(cfg, new("cache", [keys[0]]));
        Check(!File.Exists(tmp) && File.Exists(IntervalSources.RawPaths(old).Single()), "Cache cleanup touched original");
        var job = BackgroundProcessing.Prepare(last, last.Maps.Single(), cfg);
        JsonFiles.Save(BackgroundProcessing.StatusPath(job), new ProcessingStatus { State = "failed" });
        var retried = (string)await RecordingLibrary.ExecuteAsync(cfg, new("retry", [keys[1]]));
        Check(File.Exists(retried) && BackgroundProcessing.ReadStatus(job)?.State == "completed", "Library retry failed");
        last = IntervalSources.LoadRun(cfg.OutputDirectory, last.Id);
        last.Maps[0].PreviousRunId = old.Id; JsonFiles.Save(Manifest(last), last);
        try { await RecordingLibrary.ExecuteAsync(cfg, new("trash", [keys[0]])); throw new Exception("Deleted referenced raw"); }
        catch (InvalidDataException) { }
    }
}
