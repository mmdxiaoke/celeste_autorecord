using CelesteAutoRecord.Core;

internal static partial class Program
{
    private static Task ProgressEstimates()
    {
        var estimate = new ProgressEstimator(0);
        Check(estimate.Remaining(0) == null, "First run invented an ETA before measuring speed.");
        for (int second = 1; second <= 10; second++) estimate.Observe(second / 20.0, second);
        Check(estimate.Remaining(10) is >= 8 and <= 12, "Steady throughput did not predict remaining time.");
        var previous = estimate.Remaining(10);
        Check(estimate.Remaining(30) > previous, "Stalled work counted down toward false completion.");
        estimate.Observe(0.1, 31); estimate.Observe(double.NaN, 32); estimate.Observe(1, 33);
        Check(estimate.Fraction == 0.99 && double.IsFinite(estimate.Remaining(33)!.Value), "Progress regressed or claimed completion before publishing.");
        var now = DateTimeOffset.UtcNow;
        var waiting = new ProcessingStatus { State = "waiting", MapName = "Queued map" };
        var active = new ProcessingStatus { State = "cutting", Stage = "encoding", MapName = "Active map", Fraction = 0.25,
            EstimatedRemainingSeconds = 60, Updated = now, ProgressUpdated = now };
        var view = ProcessingViews.Create([waiting, active], 2, now)!;
        Check(view.MapName == "Active map" && view.Fraction == 0.25 && view.RemainingSeconds == 60 && view.QueuedJobs == 1, "Queued job obscured an active export.");
        Check(ProcessingViews.Create([waiting], 1, now) is { RemainingSeconds: null, Fraction: null }, "Queue wait included a misleading processing ETA.");
        Check(ProcessingViews.Create([active], 1, now.AddSeconds(25)) is { Delayed: true, RemainingSeconds: null }, "Stale telemetry kept claiming a reliable ETA.");
        var legacy = new ProcessingStatus { State = "cutting" };
        Check(ProcessingViews.Create([legacy], 1, now) is { Fraction: null, RemainingSeconds: null }, "Old worker status was mistaken for zero-percent progress.");
        Check(ProcessingViews.Create([active], 0, now) == null, "Finished exports left a persistent progress card.");
        return Task.CompletedTask;
    }
    private static async Task FfmpegTelemetry()
    {
        var samples = new List<double>();
        var midway = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var task = MediaExporter.FfmpegAsync(config.FfmpegPath,
            ["-v", "error", "-nostdin", "-re", "-i", fixture, "-t", "3", "-map", "0:v", "-f", "null", "-"], default,
            3, new ProgressScope((fraction, _) => { samples.Add(fraction); if (fraction is > 0.05 and < 0.9) midway.TrySetResult(); }), "verifying");
        await midway.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(!task.IsCompleted, "FFmpeg progress was buffered until process exit.");
        await task;
        Check(samples.Count > 3 && samples.Last() == 1 && samples.All(double.IsFinite), "FFmpeg time telemetry was incomplete.");
        var cleaner = new BlackFrameCleaner(config);
        var plain = await cleaner.DetectAsync(fixture, default);
        var reported = await cleaner.DetectAsync(fixture, default, new ProgressScope((_, _) => { }));
        Check(plain.SequenceEqual(reported), "Progress output corrupted the black-frame metadata stream.");
        var failScope = new List<double>(); var rejected = false;
        try {
            await MediaExporter.FfmpegAsync(config.FfmpegPath, ["-v", "error", "-i", fixture + ".missing", "-f", "null", "-"], default,
                3, new ProgressScope((fraction, _) => failScope.Add(fraction)), "verifying");
        } catch (IOException ex) { rejected = ex.Message.Contains("failed", StringComparison.Ordinal) && ex.Message.Length > 40; }
        Check(rejected && !failScope.Contains(1), "Failed FFmpeg work claimed success or lost diagnostics.");
        var writeFailed = false;
        try {
            await MediaExporter.ProcessAsync(config.FfmpegPath,
                ["-v", "error", "-progress", "pipe:2", "-i", fixture, "-f", "null", "-"], default,
                _ => throw new IOException("Fixture status write failed.")).WaitAsync(TimeSpan.FromSeconds(5));
        } catch (IOException ex) { writeFailed = ex.Message == "Fixture status write failed."; }
        Check(writeFailed, "A failed progress callback hung the process or swallowed its error.");
    }
    private static async Task LiveProcessingStatus()
    {
        var source = Path.Combine(testRoot, "progress-hd-source.mkv");
        await MediaExporter.ProcessAsync(config.FfmpegPath, ["-v", "error", "-f", "lavfi", "-i",
            "testsrc2=s=1280x720:r=60:d=12,drawbox=color=black:t=fill:enable='between(t,5,5.1)'",
            "-c:v", "libx264", "-preset", "ultrafast", "-crf", "28", "-threads", "2", source], default);
        // Orphan discovery can now schedule other completed fixture maps. This queue has one live job.
        var options = ScopeConfig("live-processing");
        var run = RecoveryRun(options.OutputDirectory);
        File.Copy(source, IntervalSources.RawPaths(run).Single(), true);
        run.RecordingStopped = true;
        var ledger = new SegmentLedger(run);
        Apply(ledger, GameEventKind.MapStart, 0); Apply(ledger, GameEventKind.Complete, 12);
        JsonFiles.Save(Path.Combine(run.Directory, "session.json"), run);
        var job = BackgroundProcessing.Prepare(run, ledger.Current!, options);
        using var blocker = new FileStream(Path.Combine(run.OutputDirectory, ".autorecord", "processing.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var console = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var worker = BackgroundProcessing.RunAsync(job, console.Enqueue);
        await WaitFor(() => BackgroundProcessing.ReadStatus(job)?.State == "waiting");
        int duplicateLaunches = 0;
        await using var service = new RecorderService(() => options, launchProcessing: (_, _) => Interlocked.Increment(ref duplicateLaunches));
        service.ResumeProcessing();
        await WaitFor(() => service.Status.Processing?.State == "waiting");
        Check(service.Status.Processing is { RemainingSeconds: null, MapName: "Test Map" }, "Service lost queued-job identity or invented an ETA.");
        var observed = new List<ProcessingStatus>();
        var reader = Task.Run(async () => {
            while (!worker.IsCompleted) {
                if (BackgroundProcessing.ReadStatus(job) is { } status) observed.Add(status);
                await Task.Delay(10);
            }
        });
        blocker.Dispose();
        Check(await worker == 0, "Instrumented job failed."); await reader;
        await WaitFor(() => service.Status.PendingJobs == 0);
        var completed = BackgroundProcessing.ReadStatus(job)!;
        Check(observed.Any(s => s.State != "waiting" && s.Fraction is > 0 and < 1), "Worker published no real intermediate progress.");
        Check(observed.Any(s => s.State is "cutting" or "removing_black" && s.EstimatedRemainingSeconds is > 0 && s.Fraction is > 0 and < 0.97),
            "Real video processing never estimated remaining time before final publication.");
        var values = observed.Where(s => s.Fraction != null).Select(s => s.Fraction!.Value).ToArray();
        Check(values.Zip(values.Skip(1)).All(p => p.First <= p.Second), "Job progress moved backwards across phases.");
        Check(completed is { State: "completed", Fraction: 1, EstimatedRemainingSeconds: 0 } && File.Exists(completed.FinalPath), "100% was not tied to a successfully published file.");
        Check(service.Status.Processing == null, "Service did not remove completed progress.");
        Check(duplicateLaunches == 0, "Resume duplicated a live worker.");
        Check(console.Any(s => s.StartsWith("Progress ", StringComparison.Ordinal) && !s.StartsWith("Progress 100", StringComparison.Ordinal) && s.Contains("| ETA ", StringComparison.Ordinal)) &&
            console.Any(s => s.StartsWith("Progress 100.0%", StringComparison.Ordinal)), "Console progress was missing before completion or never reached verified 100%.");
        JsonFiles.Save(Path.Combine(testRoot, "processing-progress-evidence.json"), observed);
    }
}
