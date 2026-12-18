using CelesteAutoRecord.Core;

if (args.Length == 0 || args[0] is "help" or "--help") {
    Console.WriteLine("CelesteAutoRecord reexport <session.json> [--previous <earlier-session.json>] [--map-id <id>] [--keep-black] [--config <config.json>]");
    Console.WriteLine("CelesteAutoRecord\n  process-job <job.json>\n  launch-job <job.json> --tools <directory>\n  remove-black <input> <output>\n  inspect <session.json>\n  recover <session.json> --config <config.json> [--recording-stopped]\n  restore-obs-directory <session.json> --config <config.json>\n  doctor --config <config.json>\nOptional: --ffmpeg <path> --ffprobe <path>");
    return 0;
}
string? Option(string name) {
    var index = Array.IndexOf(args, name);
    if (index < 0) return null;
    if (index + 1 >= args.Length) throw new ArgumentException("Missing value: " + name);
    return args[index + 1];
}
try {
    if (args[0] == "library") {
        Console.OutputEncoding = Console.InputEncoding = new System.Text.UTF8Encoding(false);
        var lib = RecorderConfig.Load(Option("--config") ?? throw new ArgumentException("Missing config"),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..")));
        var request = System.Text.Json.JsonSerializer.Deserialize<LibraryRequest>(Console.In.ReadToEnd(), JsonFiles.Options)
            ?? throw new ArgumentException("Missing request");
        var result = await RecordingLibrary.ExecuteAsync(lib, request);
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(result, JsonFiles.Options));
        return 0;
    }
    if (args[0] == "process-job") {
        if (args.Length != 2) throw new ArgumentException("Specify job.json.");
        return await BackgroundProcessing.RunAsync(args[1], Console.WriteLine);
    }
    if (args[0] == "launch-job") {
        if (args.Length < 2) throw new ArgumentException("Specify job.json and --tools <directory>.");
        BackgroundProcessing.Launch(Path.GetFullPath(args[1]), Path.GetFullPath(Option("--tools") ?? throw new ArgumentException("Missing --tools.")));
        return 0;
    }
    var config = RecorderConfig.Load(Option("--config") ?? Path.Combine(AppContext.BaseDirectory, "config.json"), Path.Combine(AppContext.BaseDirectory, "..", "tools"));
    if (Option("--ffmpeg") is { } ffmpeg) config.FfmpegPath = ffmpeg;
    if (Option("--ffprobe") is { } ffprobe) config.FfprobePath = ffprobe;
    switch (args[0]) {
        case "remove-black":
            if (args.Length < 3) throw new ArgumentException("Specify input and a separate output file.");
            var scratch = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(args[2]))!, ".black-clean-" + Guid.NewGuid().ToString("N"));
            var result = await new BlackFrameCleaner(config).CleanAsync(args[1], args[2], scratch, default);
            Console.WriteLine($"Black frames removed: {result.RemovedSeconds:F3}s. Final: {result.FinalSeconds:F3}s. {args[2]}");
            break;
        case "inspect":
            if (args.Length < 2) throw new ArgumentException("Specify session.json.");
            var run = JsonFiles.ReadManifest(args[1]);
            Console.WriteLine($"Recording {run.Id}: stopped={run.RecordingStopped}, errors={run.HadError}");
            foreach (var map in run.Maps) Console.WriteLine($"{map.Name}: completed={map.Completed}, partial={map.Partial}, suspended={map.Suspended}, successful clips={map.SuccessfulClips.Count()}, continued clips={map.PrefixClips.Count}, manual backups={map.ManualClips.Count}\n  {map.FinalPath}");
            break;
        case "reexport":
            if (args.Length < 2) throw new ArgumentException("Specify session.json.");
            if (args.Contains("--keep-black")) config.RemoveBlackFrames = false;
            Console.WriteLine("New video saved: " + await Recovery.ReexportAsync(args[1], config, Option("--previous"), Option("--map-id")));
            break;
        case "recover":
            if (args.Length < 2) throw new ArgumentException("Specify session.json.");
            await Recovery.RecoverAsync(args[1], config, args.Contains("--recording-stopped"), Console.WriteLine);
            break;
        case "doctor":
            await new MediaExporter(config).CheckToolsAsync(default);
            await using (var obs = new ObsClient()) {
                await obs.ConnectAsync(config, default);
                var version = await obs.RequestAsync("GetVersion");
                Console.WriteLine("OBS " + version.GetProperty("obsVersion").GetString());
                Console.WriteLine(await obs.RequestAsync("GetRecordStatus"));
            }
            Console.WriteLine("Connection and video tools ready. No recording settings were changed.");
            break;
        case "restore-obs-directory":
            if (args.Length < 2) throw new ArgumentException("Specify session.json.");
            var original = JsonFiles.ReadManifest(args[1]).OriginalObsDirectory;
            if (string.IsNullOrWhiteSpace(original) || !Path.IsPathFullyQualified(original)) throw new InvalidDataException("No valid original OBS directory in this manifest.");
            await using (var obs = new ObsClient()) {
                await obs.ConnectAsync(config, default);
                var state = await obs.RequestAsync("GetRecordStatus");
                if (state.GetProperty("outputActive").GetBoolean()) throw new InvalidOperationException("Stop OBS recording before restoring its directory.");
                await obs.RequestAsync("SetRecordDirectory", new { recordDirectory = original });
            }
            Console.WriteLine("Original OBS recording directory restored.");
            break;
        default: throw new ArgumentException("Unknown command; run with --help.");
    }
    return 0;
} catch (Exception ex) {
    Console.Error.WriteLine(ex.Message);
    return 1;
}
