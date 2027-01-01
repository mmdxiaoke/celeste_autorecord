using System.Net;
using System.IO.Compression;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CelesteAutoRecord.Core;

internal static partial class Program
{
    private static int passed;
    private static string testRoot = "";
    private static RecorderConfig config = null!;
    private static string fixture = "";
    public static async Task<int> Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--crash-writer") return await CrashWriter(args);
        testRoot = Path.GetFullPath(Path.Combine("artifacts", "tests", Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(testRoot);
        var media = args.Length > 0 ? args[0] : Path.Combine("dist", "CelesteAutoRecord", "tools");
        config = new RecorderConfig { TimingMode = "Manual", OutputDirectory = Path.Combine(testRoot, "output"), FfmpegPath = Path.Combine(media, "ffmpeg.exe"), FfprobePath = Path.Combine(media, "ffprobe.exe"), UseRespawnPositionJoin = false };
        try {
            if (args.Contains("--v140")) {
                await Test("media fixture", Media);
                await Run140();
                return 0;
            }
            if (args.Contains("--cross-day")) {
                await Test("media fixture", Media);
                await RunCrossDayTests();
                await Test("verified cleanup and unsafe legacy projects", ClearMaterials);
                Console.WriteLine($"PASS: {passed} scenario groups. Evidence: {testRoot}"); return 0;
            }
            if (args.Contains("--recovery-only")) {
                await Test("media fixture and frame/audio checks", Media);
                await RunCrashContinuationTests();
                JsonFiles.Save(Path.Combine(testRoot, "report.json"), new { PassedScenarioGroups = passed, Focus = "crash continuation", GamePlaybackTested = false });
                Console.WriteLine($"PASS: {passed} scenario groups. Evidence: {testRoot}"); return 0;
            }
            await Test("per-source game audio calibration and unaffected second track", AudioCalibrationMedia);
            await Test("empty interrupted project recycle, restore and purge", EmptyInterruptedRecording);
            await Test("video decoder thread budget is bounded and divided across inputs", DecoderThreadBudget);
            if (args.Contains("--issue1")) return 0;
            await Test("picture marker checksums, automatic/manual isolation, migration and last-live death boundaries", PictureTimingRules);
            await Test("verified publication retries transient Windows sharing conflicts and retains both files on persistent failure", TransientPublish);
            await Test("1.5s room returns suppress only checkpoints; death/collection interrupt and timestamps survive buffering", QuickRoomReturns);
            await Test("mode B uses same-room 50px approach plus 1s, bounded 2s fallback and protected baseline; 60ms migration", ApproachModeB);
            await Test("failed lives compact, stationary samples deduplicate and death transfers candidates without copying", RecordingPressure);
            await Test("closed recording tails correct bounded encoder lag once without changing imported source clocks", TailClockCalibration);
            await Test("successful interval replacement and failed tails", Ledger);
            await Test("duplicate spawns, repeated checkpoint and stale-map events", Duplicates);
            await Test("room changes do not keep failed lives; actual respawn changes preserve the whole successful life", RoomJudgments);
            await Test("beta joins use closest same-room positions only after the last judgment; no fixed extension or lost success", PositionJoins);
            await Test("respawn joins use the actual saved point; OBS clock sampling rejects slow/invalid measurements", RespawnPointAndClock);
            await Test("death before checkpoint and abandoned map", Abandoned);
            await Test("ownership checks reject outside files and preserve unrelated data", Ownership);
            await Test("OBS authentication, fragmented/out-of-order replies, errors and disconnect", Protocol);
            await Test("frame-accurate export across source files, two audio tracks, no failed frames", Media);
            await RunCrashContinuationTests();
            await RunCrossDayTests();
            await Run140();
            await Test("picture calibration detects real 30/60 FPS encoded markers after scaling, preserves source clocks, retries safely and excludes the header", PictureCalibrationMedia);
            await Test("automatic F6/save-quit continuation calibrates each raw file independently, joins both visits and excludes both headers", PictureContinuations);
            await Test("recording service filters quick returns, flushes on death and keeps the original OBS-mapped timestamp", QuickReturnService);
            await Test("both modes retain the actual successful video frame at an exact timestamp endpoint", JudgmentFrameProtection);
            await Test("one-second post-roll bounded by death, collection judgment and suspension", Boundaries);
            await Test("manual checkpoints coalesce, bound death/post-roll and retain exact successful footage", ManualCheckpoints);
            await Test("beta death/save/quit continuation persists position candidates and exports exact frames across raw files", PositionJoinMedia);
            await Test("telescope ranges are excluded across raw files and imported clips with synchronized audio", TelescopeMedia);
            await Test("two persistent save/quit continuations, source isolation, no lost or duplicated footage", Continuations);
            await Test("F6/save-quit default to death: discard failed tails, persist respawn joins across raw files, retain audio and support legacy opt-out", SuspensionDeaths);
            await Test("visible respawn intervals exclude synthetic black and failed frames", VisibleMedia);
            await Test("crash recovery from pending save metadata", Recover);
            await Test("existing OBS recording is never taken over", ExistingRecording);
            await Test("no OBS split or video export while playing; one completion render", JournalServiceFlow);
            await Test("manual point persists without an OBS split/export, acknowledges only accepted saves and reaches the final video", ManualServiceFlow);
            await Test("mode A telemetry avoids per-frame journal writes, resolves on respawn and cleans verified raw after completion", PositionJoinService);
            await Test("release modes retain originals and skip telescope editing by default; explicit cleanup still works", ReleaseOptions);
            await Test("completion baseline persists before the ending tail; both modes export the later endpoint once", CompletionEnding);
            await Test("saved-state practice freezes judgments across deaths, resumes and skips its frames/audio in both modes", PracticeRecording);
            await Test("recording toggle cannot stop a live capture; cleanup refuses it and waiting capture can disarm", ProtectedToggle);
            await Test("manual cleanup deletes verified materials among failed/unfinished jobs, persists continuation coverage and protects shared sources", ClearMaterials);
            await Test("failed export then successful retry cleans historical-error sources; another retry reuses the verified final without originals", RetryCleanup);
            await Test("service save/quit persists raw references and resumes across files", ServiceContinuation);
            await Test("F6 repeated/cancelled/dead resumes preserve ordered frames and audio; unrelated sources rejected", DebugContinuations);
            await Test("F6 suspends before scope exit, skips debug-map projects and resumes the same route", DebugServiceFlow);
            await Test("recording enabled while dead starts at the first visible respawn", StartWhileDead);
            await Test("portable defaults, broken tool paths and OBS credential discovery", PortableSetup);
            await Test("source cleanup requires coverage and export failure retains raw", SafeCleanup);
            await Test("schema 2 completion recovery is idempotent", JournalRecovery);
            await Test("direct raw rendering across containers and bounded many-input batches", DirectRawMedia);
            await Test("backslash and slash ZIP tools extract, partial cache repairs and traversal ignored", ArchiveTools);
            await Test("black-frame cleanup includes single frames, leading/trailing black, dark scenes and synchronized audio", BlackCleanup);
            await Test("relaxed black detection tolerates corner overlays, preserves dark footage and migrates only legacy defaults", RelaxedBlack);
            await Test("successful-range black cleanup and persistent media cache with file-change invalidation", OptimizedCompletion);
            await Test("PCM batch overlap reproduces old failure; repaired AAC clocks preserve frames, both tracks and synchronization", BatchAudioClock);
            await Test("retry reuses scans, encoding batches and verification; damaged receipts and changed files/settings invalidate safely", ExportRetryCheckpoints);
            await Test("long black scans checkpoint every 30 seconds and resume correctly across a black boundary", LongScanCheckpoints);
            await Test("long-recording black boundaries use exact integer frame PTS instead of rounded metadata seconds", ExactBlackMetadata);
            await Test("source black detection reserves a small encoding tolerance while preserving normal dark footage", EncodingBlackGuard);
            await Test("30/60 FPS continuation preserves all frames with distinct timestamps and both audio tracks", MixedFrameRates);
            await Test("independent worker outlives its launcher; duplicate launch, retry and safe cleanup", DetachedWorker);
            await Test("armed menu/lobby creates no project; map entry/exit and explicit opt-in control capture", CaptureScope);
            await Test("user finish seals live tail, exports once and ignores duplicate completion", UserFinish);
            await Test("ETA adapts to measured throughput; queue, stale and legacy statuses remain truthful", ProgressEstimates);
            await Test("FFmpeg streams progress before exit without corrupting analysis or failure diagnostics", FfmpegTelemetry);
            await Test("worker status publishes monotonic live progress; game resumes a queue and clears completed jobs", LiveProcessingStatus);
            JsonFiles.Save(Path.Combine(testRoot, "report.json"), new { PassedScenarioGroups = passed, Time = DateTimeOffset.Now, MediaDirectory = media, GamePlaybackTested = false });
            Console.WriteLine($"PASS: {passed} scenario groups. Evidence: {testRoot}");
            return 0;
        } catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }
    private static async Task Test(string name, Func<Task> action) { await action(); passed++; Console.WriteLine("PASS " + name); }
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static MapInfo Map(string key = "map-1", string spawn = "A") => new(key, "test/map:Normal", "Test Map", spawn);
    private static ClipRequest? Apply(SegmentLedger ledger, GameEventKind kind, double time, string spawn = "A", string key = "map-1") => ledger.Apply(new GameEvent(kind, Map(key, spawn), time), time);
    private static Task Ledger()
    {
        var ledger = new SegmentLedger(new RunManifest());
        Apply(ledger, GameEventKind.MapStart, 0);
        var b = Apply(ledger, GameEventKind.Checkpoint, 10, "B")!;
        var c = Apply(ledger, GameEventKind.Checkpoint, 20, "C")!;
        Check(b.Clip == c.Clip && c.Start == 0 && c.End == 20 && c.Revision == 2, "Consecutive checkpoint did not replace the same life.");
        Apply(ledger, GameEventKind.Death, 25, "C");
        Apply(ledger, GameEventKind.Respawn, 26, "C");
        var finish = Apply(ledger, GameEventKind.Complete, 40, "D")!;
        Check(finish.Clip != c.Clip && finish.Start == 26 && finish.End == 40, "Death overwrote a previous successful life.");
        Check(ledger.Current!.Attempts.Count == 2 && ledger.Current.Attempts[0].Clip!.RequestedEnd == 20, "Failed tail was retained.");
        Check(ledger.Current.Completed, "Map completion lost.");
        var rollback = new SegmentLedger(new RunManifest());
        Apply(rollback, GameEventKind.MapStart, 0);
        Apply(rollback, GameEventKind.Checkpoint, 1, "B");
        Apply(rollback, GameEventKind.Death, 2, "B");
        Apply(rollback, GameEventKind.Respawn, 3, "A");
        Check(rollback.Current!.Partial, "Respawn rollback was mislabeled as a complete route.");
        return Task.CompletedTask;
    }
    private static Task Duplicates()
    {
        var ledger = new SegmentLedger(new RunManifest());
        Apply(ledger, GameEventKind.MapStart, 0);
        Apply(ledger, GameEventKind.Respawn, 1);
        Apply(ledger, GameEventKind.MapStart, 2);
        Check(ledger.Current!.Attempts.Count == 1 && ledger.Run.Maps.Count == 1, "Non-death spawn or duplicate enter created an attempt.");
        Apply(ledger, GameEventKind.Checkpoint, 10, "B");
        Check(Apply(ledger, GameEventKind.Checkpoint, 11, "B") == null, "Duplicate checkpoint saved twice.");
        Check(Apply(ledger, GameEventKind.Checkpoint, 12, "X", "old-map") == null, "Stale map event was accepted.");
        Apply(ledger, GameEventKind.MapStart, 15, "A", "map-2");
        Check(ledger.Run.Maps.Count == 2 && ledger.Run.Maps[0].Exited, "Different maps were mixed.");
        return Task.CompletedTask;
    }
    private static Task Abandoned()
    {
        var ledger = new SegmentLedger(new RunManifest());
        Apply(ledger, GameEventKind.MapStart, 0);
        Apply(ledger, GameEventKind.Death, 1);
        Apply(ledger, GameEventKind.Respawn, 2);
        Apply(ledger, GameEventKind.Death, 3);
        Apply(ledger, GameEventKind.Respawn, 4);
        Apply(ledger, GameEventKind.Checkpoint, 5, "B");
        Apply(ledger, GameEventKind.MapExit, 6, "B");
        Check(ledger.Current!.Attempts.Count(a => a.Clip != null) == 1 && !ledger.Current.Completed, "Failed attempts or abandoned map became a complete video.");
        return Task.CompletedTask;
    }
    private static Task Ownership()
    {
        var unrelated = Path.Combine(testRoot, "unrelated.mkv");
        File.WriteAllText(unrelated, "keep");
        var rejected = false;
        try { MediaExporter.EnsureOwned(Path.Combine(testRoot, "owned"), unrelated); } catch (InvalidDataException) { rejected = true; }
        Check(rejected && File.ReadAllText(unrelated) == "keep", "Unrelated file was not protected.");
        Check(MediaExporter.SafeName("a/b:c*?") == "a_b_c__", "Unsafe filename.");
        return Task.CompletedTask;
    }
    private static async Task Protocol()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var server = Task.Run(async () => {
            using var client = await listener.AcceptTcpClientAsync();
            using var stream = client.GetStream();
            var header = new List<byte>();
            var one = new byte[1];
            while (!Encoding.ASCII.GetString(header.ToArray()).EndsWith("\r\n\r\n", StringComparison.Ordinal)) { Check(header.Count < 16384, "Handshake too long."); Check(await stream.ReadAsync(one) == 1, "Client disconnected."); header.Add(one[0]); }
            var key = Encoding.ASCII.GetString(header.ToArray()).Split("\r\n").Single(l => l.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase)).Split(':', 2)[1].Trim();
            var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"));
            using var ws = WebSocket.CreateFromStream(stream, true, null, Timeout.InfiniteTimeSpan);
            await Send(ws, new { op = 0, d = new { rpcVersion = 1, authentication = new { salt = "salt", challenge = "challenge" } } });
            var identify = await Receive(ws);
            string Hash(string text) => Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
            Check(identify.GetProperty("d").GetProperty("authentication").GetString() == Hash(Hash("test-only" + "salt") + "challenge"), "Incorrect OBS authentication.");
            await Send(ws, new { op = 2, d = new { negotiatedRpcVersion = 1 } });
            var first = await Receive(ws);
            var second = await Receive(ws);
            await Send(ws, new { op = 5, d = new { eventType = "RecordStateChanged", eventData = new { outputState = "OBS_WEBSOCKET_OUTPUT_STOPPING" } } });
            foreach (var request in new[] { second, first }) {
                var d = request.GetProperty("d");
                await Send(ws, new { op = 7, d = new { requestId = d.GetProperty("requestId").GetString(), requestStatus = new { result = true, code = 100 }, responseData = new { request = d.GetProperty("requestType").GetString() } } }, true);
            }
            var failed = (await Receive(ws)).GetProperty("d");
            await Send(ws, new { op = 7, d = new { requestId = failed.GetProperty("requestId").GetString(), requestStatus = new { result = false, code = 600, comment = "splitting disabled" } } });
            await Receive(ws);
            ws.Abort();
        });
        try {
            await using var obs = new ObsClient();
            await obs.ConnectAsync(new RecorderConfig { TimingMode = "Manual", ObsPort = port, ObsPassword = "test-only" }, default);
            var results = await Task.WhenAll(obs.RequestAsync("GetVersion"), obs.RequestAsync("GetRecordStatus"));
            Check(obs.StoppingObservedAt is > 0, "OBS stop event did not establish an independent stop clock anchor.");
            Check(results[0].GetProperty("request").GetString() == "GetVersion" && results[1].GetProperty("request").GetString() == "GetRecordStatus", "Concurrent responses mixed up.");
            var rejected = false;
            try { await obs.RequestAsync("SplitRecordFile"); } catch (InvalidOperationException ex) { rejected = ex.Message.Contains("splitting disabled"); }
            Check(rejected, "OBS failure was treated as success.");
            var disconnected = false;
            try { await obs.RequestAsync("DisconnectNow"); } catch (Exception) { disconnected = true; }
            Check(disconnected, "Disconnected pending request did not fail.");
            await server;
        } finally { listener.Stop(); }
    }
    private static async Task Send(WebSocket ws, object value, bool fragmented = false)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value);
        var split = fragmented ? bytes.Length / 2 : 0;
        if (split > 0) await ws.SendAsync(bytes.AsMemory(0, split), WebSocketMessageType.Text, false, default);
        await ws.SendAsync(bytes.AsMemory(split), WebSocketMessageType.Text, true, default);
    }
    private static async Task<JsonElement> Receive(WebSocket ws)
    {
        using var stream = new MemoryStream();
        var bytes = new byte[8192];
        ValueWebSocketReceiveResult part;
        do { part = await ws.ReceiveAsync(bytes.AsMemory(), default); stream.Write(bytes, 0, part.Count); } while (!part.EndOfMessage);
        using var doc = JsonDocument.Parse(stream.ToArray());
        return doc.RootElement.Clone();
    }
    private static async Task Media()
    {
        fixture = Path.Combine(testRoot, "fixture.mkv");
        await MediaExporter.ProcessAsync(config.FfmpegPath, ["-v", "error", "-f", "lavfi", "-i", "color=c=red:s=320x180:r=60:d=2.5", "-f", "lavfi", "-i", "color=c=green:s=320x180:r=60:d=1.5", "-f", "lavfi", "-i", "color=c=blue:s=320x180:r=60:d=2", "-f", "lavfi", "-i", "sine=frequency=330:sample_rate=48000:duration=6", "-f", "lavfi", "-i", "sine=frequency=660:sample_rate=48000:duration=6", "-filter_complex", "[0:v][1:v][2:v]concat=n=3:v=1:a=0[v]", "-map", "[v]", "-map", "3:a", "-map", "4:a", "-c:v", "libx264", "-threads", "2", "-c:a", "aac", fixture], default);
        var run = NewRun("media");
        var raw0 = Path.Combine(run.Directory, "raw", "0.mkv");
        var raw1 = Path.Combine(run.Directory, "raw", "1.mkv");
        foreach (var (path, start) in new[] { (raw0, "0"), (raw1, "3") }) await MediaExporter.ProcessAsync(config.FfmpegPath, ["-v", "error", "-i", fixture, "-ss", start, "-t", "3", "-map", "0", "-c:v", "libx264", "-threads", "2", "-c:a", "aac", path], default);
        run.RawFiles = [raw0, raw1];
        var ledger = new SegmentLedger(run);
        Apply(ledger, GameEventKind.MapStart, 0.5);
        var shortClip = Apply(ledger, GameEventKind.Checkpoint, 1.5, "B")!;
        var media = new MediaExporter(config);
        var shorterPath = await media.ExportAsync(run, shortClip, run.RawFiles, default);
        Commit(shortClip, shorterPath);
        var longer = Apply(ledger, GameEventKind.Checkpoint, 2.5, "C")!;
        Commit(longer, await media.ExportAsync(run, longer, run.RawFiles, default));
        Check(File.Exists(shorterPath), "Exporter deleted the old successful clip before a transaction.");
        Apply(ledger, GameEventKind.Death, 2.8, "C");
        Apply(ledger, GameEventKind.Respawn, 4, "C");
        var end = Apply(ledger, GameEventKind.Complete, 5.5, "D")!;
        Commit(end, await media.ExportAsync(run, end, run.RawFiles, default));
        var final = await media.MergeAsync(run, ledger.Current!, default);
        var info = await media.ProbeAsync(final, default);
        Check(Math.Abs(info.VideoDuration - 3.5) < 0.05 && info.AudioTracks == 2, "Final duration or audio tracks incorrect.");
        var pixels = Path.Combine(testRoot, "pixels.rgb");
        await MediaExporter.ProcessAsync(config.FfmpegPath, ["-v", "error", "-i", final, "-vf", "scale=2:2", "-pix_fmt", "rgb24", "-f", "rawvideo", pixels], default);
        var rgb = File.ReadAllBytes(pixels);
        Check(rgb.Length / 12 == 210, "Final video did not contain exactly 210 frames.");
        for (int i = 0; i < rgb.Length; i += 12) {
            Check(rgb[i + 1] < 80 && (rgb[i] > 150 || rgb[i + 2] > 150), "Green failed-attempt frame leaked into the final video.");
            Check(i / 12 < 120 ? rgb[i] > 150 : rgb[i + 2] > 150, "Successful clips were merged in the wrong order.");
        }
        var cross = new ClipRequest(ledger.Current!, new SavedClip { Start = 2, RequestedEnd = 4.5, Revision = 1 }, 2, 4.5, 1);
        var crossed = await media.ExportAsync(run, cross, run.RawFiles, default);
        Check(Math.Abs((await media.ProbeAsync(crossed, default)).VideoDuration - 2.5) < 0.05, "Cross-file trim lost frames.");
    }
    private static RunManifest NewRun(string name)
    {
        var run = new RunManifest { Directory = Path.Combine(testRoot, name), OutputDirectory = config.OutputDirectory, RecordingStopped = true };
        Directory.CreateDirectory(Path.Combine(run.Directory, "raw"));
        return run;
    }
    private static void Commit(ClipRequest request, string path) { request.Clip.Path = path; request.Clip.SavedEnd = request.End; request.Clip.SavedRevision = request.Revision; }
    private static async Task Recover()
    {
        var run = NewRun("recovery");
        run.Schema = 1;
        var source = Path.Combine(run.Directory, "raw", "0.mkv");
        File.Copy(fixture, source);
        var ledger = new SegmentLedger(run);
        Apply(ledger, GameEventKind.MapStart, 0.5);
        ledger.Current!.ManualClips.Add(new SavedClip { Manual = true, Start = 0.5, RequestedEnd = 1, Revision = 1 });
        Apply(ledger, GameEventKind.Complete, 2.5, "B");
        var path = Path.Combine(run.Directory, "session.json");
        JsonFiles.Save(path, run);
        await Recovery.RecoverAsync(path, config, false, _ => { });
        var restored = JsonFiles.ReadManifest(path);
        Check(File.Exists(restored.Maps[0].FinalPath) && File.Exists(restored.Maps[0].ManualClips[0].Path), "Recovery did not export pending clips.");
        Check(File.Exists(source), "Recovery deleted source footage.");
        // Rerunning recovery must be idempotent and preserve all protected output.
        await Recovery.RecoverAsync(path, config, false, _ => { });
    }
    private static async Task ExistingRecording()
    {
        var fake = new FakeObs { Active = true };
        await using var service = new RecorderService(() => config, () => fake, LaunchTestJob);
        var failure = NoticeTask(service, "error");
        service.Toggle(Map());
        await failure.WaitAsync(TimeSpan.FromSeconds(10));
        Check(fake.Starts == 0 && fake.Stops == 0 && fake.DirectoryChanges == 0 && !service.Status.Recording, "Existing OBS recording was modified.");
    }
    private static Task NoticeTask(RecorderService service, string key)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.Notification += notice => { if (notice.Key == key) completion.TrySetResult(); };
        return completion.Task;
    }
    private static Task ArchiveTools()
    {
        var directory = Path.Combine(testRoot,"archive tools"); Directory.CreateDirectory(directory);
        var archive = Path.Combine(directory,"legacy.zip");
        using (var zip = ZipFile.Open(archive,ZipArchiveMode.Create)) {
            foreach(var name in new[]{@"tools\Configure.ps1","tools/Setup.ps1",@"tools\ffmpeg.exe","tools/ffprobe.exe",@"tools\..\outside.dll","tools/nested/ignored.dll"}) {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open()); writer.Write("fixture:"+name);
            }
        }
        var destination=Path.Combine(directory,"extracted");
        BundledTools.Extract(archive,destination);
        Check(File.ReadAllText(Path.Combine(destination,"Configure.ps1"))==@"fixture:tools\Configure.ps1","Legacy ZIP backslashes lost the configuration script.");
        Check(File.Exists(Path.Combine(destination,"Setup.ps1")) && File.Exists(Path.Combine(destination,"ffmpeg.exe")) && File.Exists(Path.Combine(destination,"ffprobe.exe")),"Mixed ZIP paths lost required tools.");
        Check(Directory.GetFiles(destination).Length==4 && !File.Exists(Path.Combine(directory,"outside.dll")),"Unexpected or traversing ZIP path extracted.");
        File.WriteAllText(Path.Combine(destination,"Configure.ps1"),""); BundledTools.Extract(archive,destination);
        Check(new FileInfo(Path.Combine(destination,"Configure.ps1")).Length>0,"Incomplete cached script was not repaired.");
        return Task.CompletedTask;
    }
    private sealed class FakeObs : IObsClient
    {
        public event Action<Exception>? Disconnected { add { } remove { } }
        public bool Active;
        public int Starts, Stops, DirectoryChanges;
        public int Splits;
        public bool FailDirectoryRestore;
        public readonly List<string> Recordings = [];
        public string CurrentDirectory = "original";
        public string? Source, RawFile;


        public Task ConnectAsync(RecorderConfig cfg, CancellationToken token) => Task.CompletedTask;
        public Task<JsonElement> RequestAsync(string type, object? data = null, CancellationToken token = default)
        {
            object result = new { };
            switch (type) {
                case "GetVersion": result = new { availableRequests = new[] { "GetRecordStatus", "GetRecordDirectory", "SetRecordDirectory", "StartRecord", "StopRecord" } }; break;
                case "GetRecordStatus": result = new { outputActive = Active, outputPaused = false, outputDuration = Active ? 100 : 0 }; break;
                case "GetRecordDirectory": result = new { recordDirectory = CurrentDirectory }; break;
                case "SetRecordDirectory":
                    var requested = JsonSerializer.SerializeToElement(data).GetProperty("recordDirectory").GetString()!;
                    if (FailDirectoryRestore && requested == "original") throw new IOException("Simulated OBS restore failure.");
                    CurrentDirectory = requested; DirectoryChanges++; break;
                case "StartRecord": Starts++; Active = true; RawFile = Path.Combine(CurrentDirectory, "0.mkv"); File.Copy(Source!, RawFile); Recordings.Add(RawFile); break;
                case "StopRecord": Stops++; Active = false; result = new { outputPath = RawFile }; break;
                case "SplitRecordFile":
                    Splits++;
                    throw new InvalidOperationException("SplitRecordFile must never be called.");
            }
            return Task.FromResult(JsonSerializer.SerializeToElement(result));
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
