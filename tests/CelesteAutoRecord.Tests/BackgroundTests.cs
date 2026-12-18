using System.Diagnostics;
using CelesteAutoRecord.Core;

internal static partial class Program
{
    private static void LaunchTestJob(string path, RecorderConfig unused) => _ = BackgroundProcessing.RunAsync(path);
    private static async Task BlackCleanup()
    {
        var root = Path.Combine(testRoot, "black-clean"); Directory.CreateDirectory(root);
        var input = Path.Combine(root, "with-black.mkv");
        await MediaExporter.ProcessAsync(config.FfmpegPath, ["-v", "error", "-f", "lavfi", "-i",
            "color=c=red:s=160x90:r=60,drawbox=color=black:t=fill:enable='between(n,0,5)+eq(n,36)+between(n,97,102)',drawbox=color=blue:t=fill:enable='between(n,37,66)',drawbox=color=0x101010:t=fill:enable='between(n,67,96)'",
            "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000", "-f", "lavfi", "-i", "sine=frequency=220:sample_rate=48000",
            "-map", "0:v", "-map", "1:a", "-map", "2:a", "-t", "1.716667", "-c:v", "libx264", "-crf", "0", "-c:a", "aac", "-threads", "2", input], default);
        var output = Path.Combine(root, "clean.mkv");
        var cleaner = new BlackFrameCleaner(config);
        var cuts = await cleaner.DetectAsync(input, default);
        Check(cuts.Count == 3, "Leading, single-frame or EOF black was not detected.");
        var result = await cleaner.CleanAsync(input, output, Path.Combine(root, "scratch"), default);
        var pixels = await Pixels(output, "black-clean-result");
        Check(pixels.Length / 12 == 90, $"Expected 90 non-black frames, got {pixels.Length / 12}.");
        Check(result.RemovedIntervals == 3 && Math.Abs(result.RemovedSeconds - 13.0 / 60) < 0.01, "Black cleanup duration is wrong.");
        for (int i = 0; i < pixels.Length; i += 12) {
            var frame = i / 12;
            Check(frame < 30 ? pixels[i] > 150 : frame < 60 ? pixels[i + 2] > 150 : pixels[i] is >= 10 and <= 25,
                "Black cleanup reordered frames or discarded normal dark footage.");
        }
        Check((await cleaner.DetectAsync(output, default)).Count == 0, "Clean result still has black frames.");
        var audio = await MediaExporter.ProcessAsync(config.FfprobePath,
            ["-v", "error", "-show_streams", "-select_streams", "a", "-of", "json", output], default);
        using var audioDoc = System.Text.Json.JsonDocument.Parse(audio);
        Check(audioDoc.RootElement.GetProperty("streams").GetArrayLength() == 2, "Black cleanup lost an audio track.");
        var whole = await MediaExporter.ProcessAsync(config.FfprobePath,
            ["-v", "error", "-show_entries", "format=duration", "-of", "default=nw=1:nk=1", output], default);
        Check(Math.Abs(double.Parse(whole, System.Globalization.CultureInfo.InvariantCulture) - 1.5) < 0.06, "Audio was not cut with black intervals.");
        var black = Path.Combine(root, "all-black.mkv");
        await MediaExporter.ProcessAsync(config.FfmpegPath, ["-v", "error", "-f", "lavfi", "-i", "color=c=black:s=160x90:r=60:d=0.2", "-c:v", "libx264", black], default);
        var rejected = false;
        try { await cleaner.CleanAsync(black, Path.Combine(root, "empty.mkv"), Path.Combine(root, "empty-scratch"), default); }
        catch (InvalidDataException) { rejected = true; }
        Check(rejected && File.Exists(black) && !File.Exists(Path.Combine(root, "empty.mkv")), "All-black input lost its source or published an empty file.");
        var alternating = Path.Combine(root, "alternating.mkv");
        await MediaExporter.ProcessAsync(config.FfmpegPath, ["-v", "error", "-f", "lavfi", "-i",
            "color=c=red:s=160x90:r=60,drawbox=color=black:t=fill:enable='mod(n,2)'", "-frames:v", "130", "-c:v", "libx264", "-crf", "0", alternating], default);
        var many = Path.Combine(root, "many-clean.mkv");
        await cleaner.CleanAsync(alternating, many, Path.Combine(root, "many-scratch"), default);
        Check((await Pixels(many, "many-black-result")).Length / 12 == 65, "Many black intervals lost non-black frames.");
    }
    private static async Task<string> StageWorker()
    {
        var root = Path.Combine(testRoot, "background-tools");
        Directory.CreateDirectory(Path.Combine(root, "runtime")); Directory.CreateDirectory(Path.Combine(root, "worker"));
        var project = Path.GetFullPath(".");
        foreach (var name in new[] { "ProcessVideo.ps1", "RemoveBlackFrames.ps1" })
            File.WriteAllText(Path.Combine(root, name), File.ReadAllText(Path.Combine(project, "mod", "tools", name)), new System.Text.UTF8Encoding(true));
        var runtimeRoot = Path.Combine(project, ".tools", "dotnet");
        File.Copy(Path.Combine(runtimeRoot, "dotnet.exe"), Path.Combine(root, "runtime", "dotnet.exe"));
        var version = Directory.GetDirectories(Path.Combine(runtimeRoot, "shared", "Microsoft.NETCore.App")).Where(p => Path.GetFileName(p).StartsWith("8.0.", StringComparison.Ordinal)).OrderByDescending(p => Version.Parse(Path.GetFileName(p))).First();
        void CopyTree(string source, string destination) {
            Directory.CreateDirectory(destination);
            foreach (var file in Directory.GetFiles(source)) File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), true);
            foreach (var folder in Directory.GetDirectories(source)) CopyTree(folder, Path.Combine(destination, Path.GetFileName(folder)));
        }
        CopyTree(version, Path.Combine(root, "runtime", "shared", "Microsoft.NETCore.App", Path.GetFileName(version)));
        CopyTree(Path.Combine(runtimeRoot, "host", "fxr", Path.GetFileName(version)), Path.Combine(root, "runtime", "host", "fxr", Path.GetFileName(version)));
        var worker = Path.Combine(project, "src", "CelesteAutoRecord.Cli", "bin", "Release", "net8.0");
        foreach (var file in Directory.GetFiles(worker).Where(p => Path.GetExtension(p) is ".dll" or ".json")) File.Copy(file, Path.Combine(root, "worker", Path.GetFileName(file)));
        await MediaExporter.ProcessAsync(Path.Combine(root, "runtime", "dotnet.exe"), ["--list-runtimes"], default);
        return root;
    }
    private static async Task DetachedWorker()
    {
        var tools = await StageWorker();
        var run = ContinuedRun(); var ledger = new SegmentLedger(run);
        Apply(ledger, GameEventKind.MapStart, 0); Apply(ledger, GameEventKind.Complete, 1);
        JsonFiles.Save(Path.Combine(run.Directory, "session.json"), run);
        var withSecret = new RecorderConfig { TimingMode = "Manual", OutputDirectory = run.OutputDirectory, FfmpegPath = config.FfmpegPath,
            FfprobePath = config.FfprobePath, CleanRawAfterExport = true, ObsPassword = "do-not-copy-this-secret" };
        var job = BackgroundProcessing.Prepare(run, ledger.Current!, withSecret);
        Check(!File.ReadAllText(job).Contains("do-not-copy-this-secret", StringComparison.Ordinal), "Job leaked OBS password.");
        using (var blocker = new FileStream(Path.Combine(run.OutputDirectory, ".autorecord", "processing.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)) {
            // This parent command launches the worker and fully exits while the worker waits.
            await MediaExporter.ProcessAsync(Path.Combine(tools, "runtime", "dotnet.exe"),
                [Path.Combine(tools, "worker", "CelesteAutoRecord.Cli.dll"), "launch-job", job, "--tools", tools], default).WaitAsync(TimeSpan.FromSeconds(10));
            await WaitFor(() => BackgroundProcessing.ReadStatus(job)?.State == "waiting");
            Check(BackgroundProcessing.IsRunning(BackgroundProcessing.ReadStatus(job)), "Worker did not outlive the exited launcher.");
            BackgroundProcessing.Launch(job, tools); // a duplicate must leave the first worker/status alone
            await Task.Delay(600);
            Check(BackgroundProcessing.ReadStatus(job)?.State == "waiting", "Duplicate worker bypassed queue lock.");
        }
        await WaitForJob(job);
        var state = BackgroundProcessing.ReadStatus(job)!;
        Check(state.State == "completed" && File.Exists(state.FinalPath) && !File.Exists(IntervalSources.RawPaths(run)[0]),
            "Detached worker failed or deleted source before publishing: " + state.Error);
        Check(File.Exists(Path.Combine(Path.GetDirectoryName(job)!, "ProcessVideo.ps1")) && File.Exists(Path.Combine(Path.GetDirectoryName(job)!, "RemoveBlackFrames.ps1")), "Per-job scripts missing.");
        string ConsoleLog(string path) {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream); return reader.ReadToEnd();
        }
        await WaitFor(() => Directory.GetFiles(Path.GetDirectoryName(job)!, "worker-console-*.log").Any(p => ConsoleLog(p).Contains("Progress 100.0%", StringComparison.Ordinal)));
        Check(Directory.GetFiles(Path.GetDirectoryName(job)!, "worker-console-*.log").Any(p => ConsoleLog(p).Contains("| ETA ", StringComparison.Ordinal)), "PowerShell did not mirror progress and ETA to its console log.");
        var hash = System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(state.FinalPath!));
        BackgroundProcessing.Launch(job, tools); await Task.Delay(1500); await WaitForJob(job);
        Check(hash.SequenceEqual(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(state.FinalPath!))), "Completed job retry rewrote its final file.");
        var bad = ContinuedRun(); var badLedger = new SegmentLedger(bad);
        Apply(badLedger, GameEventKind.MapStart, 0); Apply(badLedger, GameEventKind.Complete, 20);
        JsonFiles.Save(Path.Combine(bad.Directory, "session.json"), bad);
        var badJob = BackgroundProcessing.Prepare(bad, badLedger.Current!, config);
        Check(await BackgroundProcessing.RunAsync(badJob) == 1 && BackgroundProcessing.ReadStatus(badJob)?.State == "failed" &&
            File.Exists(IntervalSources.RawPaths(bad)[0]) && JsonFiles.ReadManifest(Path.Combine(bad.Directory, "session.json")).Maps.Single().FinalPath == null,
            "Failed worker did not retain its source and error status.");
    }
    private static async Task WaitForJob(string job)
    {
        for (int i = 0; i < 600; i++) {
            if (BackgroundProcessing.ReadStatus(job)?.State is "completed" or "failed") return;
            await Task.Delay(100);
        }
        throw new TimeoutException("Background job did not finish: " + job);
    }
}
