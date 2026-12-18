using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace CelesteAutoRecord.Core;

public sealed class ProcessingJob
{
    public int Schema { get; set; } = 1;
    public string RunId { get; set; } = "";
    public string MapId { get; set; } = "";
    public string OutputDirectory { get; set; } = "";
    // No OBS credentials are needed by a video-processing job.
    public RecorderConfig Media { get; set; } = new();
}
public sealed class ProcessingStatus
{
    public string State { get; set; } = "pending";
    public int ProcessId { get; set; }
    public DateTimeOffset ProcessStarted { get; set; }
    public DateTimeOffset Updated { get; set; } = DateTimeOffset.UtcNow;
    public string MapName { get; set; } = "";
    public string Stage { get; set; } = "preparing";
    public double? Fraction { get; set; }
    public double? EstimatedRemainingSeconds { get; set; }
    public double ElapsedSeconds { get; set; }
    public DateTimeOffset ProgressUpdated { get; set; } = DateTimeOffset.UtcNow;
    public string? FinalPath { get; set; }
    public double FinalSeconds { get; set; }
    public double RemovedBlackSeconds { get; set; }
    public MediaFileStamp? FinalFile { get; set; }
    public bool Partial { get; set; }
    public bool UserFinished { get; set; }
    public string Error { get; set; } = "";
    public string CleanupWarning { get; set; } = "";
}

public static class BackgroundProcessing
{
    public static string Prepare(RunManifest run, MapRecording map, RecorderConfig config, bool keepSources = false)
    {
        if (!run.RecordingStopped || !map.Completed) throw new InvalidOperationException("Close the completed map recording before processing.");
        var path = Path.Combine(run.Directory, "jobs", map.Id, "job.json");
        MediaExporter.EnsureOwned(run.Directory, path);
        var job = new ProcessingJob { RunId = run.Id, MapId = map.Id, OutputDirectory = run.OutputDirectory,
            Media = new RecorderConfig {
                OutputDirectory = run.OutputDirectory, FfmpegPath = config.FfmpegPath, FfprobePath = config.FfprobePath,
                Crf = config.Crf, CleanRawAfterExport = !keepSources && config.CleanRawAfterExport, RemoveBlackFrames = config.RemoveBlackFrames,
                RemoveTelescopeSegments = config.RemoveTelescopeSegments,
                BlackPixelThreshold = config.BlackPixelThreshold, BlackPictureThreshold = config.BlackPictureThreshold
            } };
        JsonFiles.Save(path, job);
        JsonFiles.Save(StatusPath(path), new ProcessingStatus { MapName = map.Name });
        return path;
    }
    public static string StatusPath(string jobPath) => Path.Combine(Path.GetDirectoryName(jobPath)!, "status.json");
    public static ProcessingStatus? ReadStatus(string jobPath)
    {
        try {
            // Allow atomic replacement by the worker while a game reads progress.
            using var file = new FileStream(StatusPath(jobPath), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize<ProcessingStatus>(file, JsonFiles.Options);
        } catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException) { return null; }
    }
    public static bool IsRunning(ProcessingStatus? status)
    {
        if (status is not { ProcessId: > 0 } || status.State is "completed" or "failed") return false;
        try {
            using var process = Process.GetProcessById(status.ProcessId);
            return !process.HasExited && Math.Abs((process.StartTime.ToUniversalTime() - status.ProcessStarted.UtcDateTime).TotalSeconds) < 2;
        } catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }
    public static void WriteScripts(string jobPath, string toolsDirectory)
    {
        var script = Path.Combine(toolsDirectory, "ProcessVideo.ps1");
        var cleaner = Path.Combine(toolsDirectory, "RemoveBlackFrames.ps1");
        var runtime = Path.Combine(toolsDirectory, "runtime", "dotnet.exe");
        var worker = Path.Combine(toolsDirectory, "worker", "CelesteAutoRecord.Cli.dll");
        foreach (var required in new[] { script, cleaner, runtime, worker })
            if (!File.Exists(required)) throw new FileNotFoundException("Background processor is missing. Reinstall the complete mod package.", required);
        static string Quote(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
        var text = "$ErrorActionPreference = 'Stop'\r\n& " + Quote(script) + " -JobPath " + Quote(jobPath) + "\r\nexit $LASTEXITCODE\r\n";
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(jobPath)!, "ProcessVideo.ps1"), text, new UTF8Encoding(true));
        var clean = "$ErrorActionPreference = 'Stop'\r\n& " + Quote(cleaner) + " -JobPath " + Quote(jobPath) + "\r\nexit $LASTEXITCODE\r\n";
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(jobPath)!, "RemoveBlackFrames.ps1"), clean, new UTF8Encoding(true));
    }
    public static void Launch(string jobPath, string toolsDirectory)
    {
        WriteScripts(jobPath, toolsDirectory);
        // A normal independent process: no cancellation token, redirected pipe,
        // exit wait, or child-process disposal linked to the game's lifetime.
        var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe")) {
            // Shell launch gives PowerShell its own console handles rather than
            // inheriting a game's log pipe (which can keep the parent open).
            UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = Path.GetDirectoryName(jobPath)!
        };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-WindowStyle", "Hidden", "-ExecutionPolicy", "Bypass", "-File",
            Path.Combine(Path.GetDirectoryName(jobPath)!, "ProcessVideo.ps1") }) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("Unable to start the background video processor.");
    }
    public static IEnumerable<string> FindJobs(string outputDirectory)
    {
        var root = Path.Combine(outputDirectory, ".autorecord");
        if (!Directory.Exists(root)) yield break;
        var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
        foreach (var run in Directory.EnumerateDirectories(root, "*", options)) {
            if (!Guid.TryParseExact(Path.GetFileName(run), "N", out _)) continue;
            var jobs = Path.Combine(run, "jobs");
            if (!Directory.Exists(jobs)) continue;
            foreach (var folder in Directory.EnumerateDirectories(jobs, "*", options)) {
                if (!Guid.TryParseExact(Path.GetFileName(folder), "N", out _)) continue;
                var path = Path.Combine(folder, "job.json");
                MediaExporter.EnsureOwned(root, path);
                if (File.Exists(path)) yield return path;
            }
        }
    }
    public static async Task<int> RunAsync(string jobPath, Action<string>? report = null)
    {
        jobPath = Path.GetFullPath(jobPath);
        var job = JsonSerializer.Deserialize<ProcessingJob>(File.ReadAllText(jobPath), JsonFiles.Options) ?? throw new InvalidDataException("Empty processing job.");
        if (job.Schema != 1 || !Guid.TryParseExact(job.MapId, "N", out _)) throw new InvalidDataException("Invalid processing job.");
        var runDirectory = IntervalSources.RunDirectory(job.OutputDirectory, job.RunId);
        var expectedPath = Path.Combine(runDirectory, "jobs", job.MapId, "job.json");
        if (!jobPath.Equals(Path.GetFullPath(expectedPath), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidDataException("Job is outside its map session.");
        MediaExporter.EnsureOwned(runDirectory, jobPath);
        using var jobLock = TryLock(Path.Combine(Path.GetDirectoryName(jobPath)!, "worker.lock"));
        if (jobLock == null) return 0; // Repeated launches never duplicate a live job.
        var previous = ReadStatus(jobPath);
        var status = new ProcessingStatus { State = "waiting", MapName = previous?.MapName ?? "", ProcessId = Environment.ProcessId,
            ProcessStarted = Process.GetCurrentProcess().StartTime.ToUniversalTime() };
        var gate = new object();
        ProgressEstimator? estimate = null;
        double activeStarted = 0, lastWrite = 0, lastReport = double.NegativeInfinity;
        string lastReportStage = "";
        void SaveStatus(string state, bool log = true) { lock (gate) {
            status.State = state; status.Updated = DateTimeOffset.UtcNow;
            status.ElapsedSeconds = estimate == null ? 0 : Math.Max(0, RecordClock.Now - activeStarted);
            status.EstimatedRemainingSeconds = state is "waiting" or "failed" ? null : state == "completed" ? 0 : estimate?.Remaining(RecordClock.Now);
            JsonFiles.Save(StatusPath(jobPath), status);
            lastWrite = RecordClock.Now;
            if (report != null && (log || status.Stage != lastReportStage || lastWrite - lastReport >= 1)) {
                var percent = status.Fraction is { } fraction ? $"{fraction * 100:F1}%" : "--%";
                var eta = status.EstimatedRemainingSeconds is { } remaining ? TimeSpan.FromSeconds(Math.Max(0, remaining)).ToString(@"hh\:mm\:ss") : "estimating";
                report($"Progress {percent} | {status.MapName} | {status.Stage} | ETA {eta} | {state}");
                lastReport = lastWrite; lastReportStage = status.Stage;
            }
            if (!log) return;
            var line = status.Updated.ToString("O") + " " + state + (status.Error.Length > 0 ? ": " + status.Error : "");
            File.AppendAllText(Path.Combine(Path.GetDirectoryName(jobPath)!, "processing.log"), line + Environment.NewLine);
            if (status.Error.Length > 0) report?.Invoke(line);
        } }
        var progress = new ProgressScope((fraction, stage) => { lock (gate) {
            if (estimate == null) return;
            var changed = status.Stage != stage;
            var now = RecordClock.Now;
            estimate.Observe(fraction, now);
            if (estimate.Fraction > (status.Fraction ?? 0)) status.ProgressUpdated = DateTimeOffset.UtcNow;
            status.Fraction = estimate.Fraction; status.Stage = stage;
            if (changed || now - lastWrite >= 0.5) SaveStatus(status.State, false);
        } });
        SaveStatus("waiting");
        using var heartbeatStop = new CancellationTokenSource();
        var heartbeat = Task.Run(async () => {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            try { while (await timer.WaitForNextTickAsync(heartbeatStop.Token)) { lock (gate) SaveStatus(status.State, false); } }
            catch (OperationCanceledException) when (heartbeatStop.IsCancellationRequested) { }
        });
        try {
        // Serialize heavy jobs across game restarts and maps, also protecting
        // shared continuation sources during final validation and cleanup.
        FileStream? queueLock;
        while ((queueLock = TryLock(Path.Combine(job.OutputDirectory, ".autorecord", "processing.lock"))) == null)
            await Task.Delay(500);
        using (queueLock) {
            RunManifest? run = null;
            try {
                job.Media.Validate();
                run = IntervalSources.LoadRun(job.OutputDirectory, job.RunId);
                var map = run.Maps.Single(m => m.Id == job.MapId);
                var media = new MediaExporter(job.Media);
                if (!run.RecordingStopped) throw new InvalidDataException("Recording is not closed and completed.");
                if (map.PendingContinuationEntry != null)
                    throw new InvalidDataException("Choose an earlier recording or a separate video in AutoRecord settings first.");
                if (run.Schema == 2 && map.Completed && !map.HasLocalFootage(run.Id))
                    throw new InvalidDataException("No confirmed video for this visit. Existing files retained.");
                if (ExportCoverage.Resolve(run, map) is { } published) {
                    // Retrying an exported continuation must not re-open raw
                    // sources that were already safely deleted by its final job.
                    status.MapName = map.Name; status.Partial = map.Partial; status.UserFinished = map.UserFinished;
                    status.FinalPath = published.FinalPath; status.FinalFile = published.File;
                    status.FinalSeconds = (await media.ProbeAsync(published.FinalPath, default)).VideoDuration;
                    status.RemovedBlackSeconds = previous?.RemovedBlackSeconds ?? 0;
                    var owner = published.RunId == run.Id ? run : IntervalSources.LoadRun(job.OutputDirectory, published.RunId);
                    var final = owner.Maps.Single(m => m.Id == published.MapId);
                    try { IntervalSources.CleanupVerified(owner, final, job.Media.CleanRawAfterExport, published.File); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { status.CleanupWarning = ex.Message; }
                    status.Fraction = 1; SaveStatus("completed"); return 0;
                }
                if (!map.Completed) throw new InvalidDataException("Recording is not closed and completed.");
                var destination = MediaExporter.CompletedPath(run, map);
                if (map.FinalPath is { } prior && File.Exists(prior)) {
                    MediaExporter.EnsureOwned(Path.Combine(run.OutputDirectory, "Completed"), prior);
                    destination = prior;
                }
                lock (gate) {
                    activeStarted = RecordClock.Now; estimate = new ProgressEstimator(activeStarted);
                    status.MapName = map.Name; status.ProgressUpdated = DateTimeOffset.UtcNow;
                }
                status.Partial = map.Partial;
                status.UserFinished = map.UserFinished;
                if (previous?.State == "completed" && map.FinalPath == destination && File.Exists(destination)) {
                    if (previous.FinalFile?.Matches(destination) != true) {
                        SaveStatus("verifying");
                        await media.ValidateAsync(destination, previous.FinalSeconds, default, progress: progress.Slice(0, 0.99), rejectBlackFrames: job.Media.RemoveBlackFrames);
                    }
                    status.FinalPath = destination; status.FinalSeconds = previous.FinalSeconds;
                    status.RemovedBlackSeconds = previous.RemovedBlackSeconds;
                    status.FinalFile = MediaFileStamp.Read(destination);
                    try { IntervalSources.CleanupVerified(run, map, job.Media.CleanRawAfterExport, status.FinalFile); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { status.CleanupWarning = ex.Message; }
                    status.Fraction = 1; SaveStatus("completed"); return 0;
                }
                var scratch = Path.GetDirectoryName(jobPath)!;
                var assembled = Path.Combine(scratch, "assembled.mkv");
                var verified = Path.Combine(scratch, "verified.mkv");
                if (map.FinalPath == destination && File.Exists(destination)) {
                    // A crash after the atomic publish but before status/cleanup.
                    var info = await media.ProbeAsync(destination, default);
                    SaveStatus("verifying");
                    await media.ValidateAsync(destination, info.VideoDuration, default, progress: progress.Slice(0, 0.97), rejectBlackFrames: job.Media.RemoveBlackFrames);
                    status.FinalSeconds = info.VideoDuration;
                } else {
                    SaveStatus("cutting");
                    await media.CheckToolsAsync(default);
                    await PictureClockCalibration.ApplyAsync(run, job.Media, default);
                    await IntervalSources.BindAsync(run, media, default);
                    JsonFiles.Save(Path.Combine(run.Directory, "session.json"), run);
                    var export = await media.CompleteWithResultAsync(run, map, default, verified, progress.Slice(0, 0.97));
                    status.FinalSeconds = export.Cleanup.FinalSeconds; status.RemovedBlackSeconds = export.Cleanup.RemovedSeconds;
                    JsonFiles.Save(Path.Combine(scratch, "black-cleanup.json"), export.Cleanup);
                    progress.Update(0.97, "publishing"); SaveStatus("publishing");
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    // Do not replace an unrelated file created while rendering.
                    await VerifiedMediaPublish.MoveAsync(verified, destination, default, overwrite: false);
                    map.FinalPath = destination;
                    JsonFiles.Save(Path.Combine(run.Directory, "session.json"), run);
                }
                status.FinalPath = destination;
                status.FinalFile = MediaFileStamp.Read(destination);
                progress.Update(0.99, "cleanup"); SaveStatus("cleanup");
                try { IntervalSources.CleanupVerified(run, map, job.Media.CleanRawAfterExport, status.FinalFile); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { status.CleanupWarning = ex.Message; }
                try { ExportCheckpoints.CleanMedia(Path.Combine(run.Directory, "merge", map.Id)); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { status.CleanupWarning += " " + ex.Message; }
                // Intermediate assembled material is removed only after a verified publish.
                if (File.Exists(assembled)) { MediaExporter.EnsureOwned(scratch, assembled); File.Delete(assembled); }
                status.Fraction = 1; SaveStatus("completed");
                return 0;
            } catch (Exception ex) {
                try { File.AppendAllText(Path.Combine(Path.GetDirectoryName(jobPath)!, "processing.log"), ex + Environment.NewLine); }
                catch (Exception logError) when (logError is IOException or UnauthorizedAccessException) { }
                if (run != null) { run.HadError = true; JsonFiles.Save(Path.Combine(run.Directory, "session.json"), run); }
                status.Error = ex.Message; SaveStatus("failed"); return 1;
            }
        }
        } finally { heartbeatStop.Cancel(); await heartbeat; }
    }
    private static FileStream? TryLock(string path)
    {
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { return null; }
    }
}
