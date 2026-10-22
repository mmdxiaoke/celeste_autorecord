using System.Globalization;
using System.Reflection;
using System.Text.Json;
using CelesteAutoRecord.Core;

internal static partial class Program
{
    private static async Task BatchAudioClock()
    {
        var root = Path.Combine(testRoot, "audio-clock"); Directory.CreateDirectory(root);
        var input = Path.Combine(root, "pcm-overhang.mkv");
        await MediaExporter.ProcessAsync(config.FfmpegPath, ["-v", "error", "-f", "lavfi", "-i", "color=red:s=160x90:r=60:d=0.5",
            "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=0.56",
            "-f", "lavfi", "-i", "sine=frequency=220:sample_rate=48000:duration=0.56",
            "-map", "0:v", "-map", "1:a", "-map", "2:a", "-c:v", "libx264", "-c:a", "pcm_s16le", "-threads", "2", input], default);
        var list = Path.Combine(root, "old.txt");
        File.WriteAllLines(list, new[] { "ffconcat version 1.0" }.Concat(Enumerable.Range(0, 3).SelectMany(_ =>
            new[] { "file '" + input.Replace('\\', '/') + "'", "duration 0.500000" })));
        bool reproduced = false;
        try {
            await MediaExporter.ProcessAsync(config.FfmpegPath, ["-v", "error", "-xerror", "-f", "concat", "-safe", "0", "-i", list,
                "-map", "0", "-c:v", "copy", "-c:a", "aac", "-threads", "2", Path.Combine(root, "broken.mkv")], default);
        } catch (IOException ex) when (ex.Message.Contains("Non-monotonic DTS", StringComparison.Ordinal)) { reproduced = true; }
        Check(reproduced, "Fixture failed to reproduce the reported PCM/AAC batch boundary error.");
        var media = new MediaExporter(config); var output = Path.Combine(root, "fixed.mkv");
        var join = typeof(MediaExporter).GetMethod("JoinEncodedBatchesAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await (Task)join.Invoke(media, new object?[] { new[] { input, input, input }, output, root, CancellationToken.None, null })!;
        await media.ValidateAsync(output, 1.5, default);
        Check((await Pixels(output, "audio-clock")).Length / 12 == 90 && (await media.ProbeAsync(output, default)).AudioTracks == 2,
            "Audio repair changed video frames or dropped tracks.");
        var json = await MediaExporter.ProcessAsync(config.FfprobePath, ["-v", "error", "-select_streams", "a", "-show_packets",
            "-show_entries", "packet=stream_index,dts_time", "-of", "json", output], default);
        using var doc = JsonDocument.Parse(json); var clocks = new Dictionary<int, double>();
        foreach (var packet in doc.RootElement.GetProperty("packets").EnumerateArray()) {
            var track = packet.GetProperty("stream_index").GetInt32();
            var time = double.Parse(packet.GetProperty("dts_time").GetString()!, CultureInfo.InvariantCulture);
            Check(!clocks.TryGetValue(track, out var previous) || time > previous, "AAC timestamps still go backwards."); clocks[track] = time;
        }
        Check(clocks.Count == 2 && clocks.Values.All(t => Math.Abs(t - 1.5) < 0.08), "Audio drift accumulated across corrected joins.");
    }

    private static async Task ExportRetryCheckpoints()
    {
        var run = ContinuedRun(); var map = new MapRecording { Completed = true, Name = "Retry checkpoints" }; run.Maps.Add(map);
        for (int i = 0; i < 65; i++) map.Attempts.Add(new Attempt { Clip = new SavedClip { SourceRunId = run.Id, Start = 0, RequestedEnd = 0.1, Revision = 1 } });
        var settings = new RecorderConfig { TimingMode = "Manual", FfmpegPath = config.FfmpegPath, FfprobePath = config.FfprobePath };
        var root = Path.Combine(run.Directory, "merge", map.Id, "checkpoints");
        var output = Path.Combine(run.Directory, "retry.mkv");
        File.WriteAllText(output, "prior output must survive a failed retry");
        bool interrupted = false;
        try {
            await new MediaExporter(settings).CompleteAsync(run, map, default, output, new ProgressScope((_, stage) => {
                if (stage == "encoding" && Directory.GetFiles(root, "encoded_*.mkv").Any(p => !p.Contains(".part.", StringComparison.Ordinal)))
                    throw new IOException("Injected interruption after one committed batch.");
            }));
        } catch (IOException ex) when (ex.Message.Contains("Injected interruption", StringComparison.Ordinal)) { interrupted = true; }
        Check(interrupted && File.ReadAllText(output) == "prior output must survive a failed retry", "Failed retry overwrote the prior output or did not stop between committed batches.");
        var firstBatch = Directory.GetFiles(root, "encoded_*.mkv").Single(); var batchStamp = MediaFileStamp.Read(firstBatch);
        var scan = Directory.GetFiles(root, "*.json").Single(p => File.ReadAllText(p).Contains("\"Cuts\"", StringComparison.Ordinal));
        var scanStamp = MediaFileStamp.Read(scan);
        await new MediaExporter(settings).CompleteAsync(run, map, default, output);
        Check(batchStamp.Matches(firstBatch) && scanStamp.Matches(scan), "Retry repeated a committed scan or encoding batch.");
        Check((await Pixels(output, "retry-checkpoints")).Length / 12 == 390, "Checkpoint retry lost or duplicated video frames.");
        var stages = new List<string>();
        await new MediaExporter(settings).CompleteAsync(run, map, default, output, new ProgressScope((_, stage) => stages.Add(stage)));
        Check(!stages.Contains("encoding") && !stages.Contains("joining"), "Verified output was unnecessarily rebuilt on retry.");
        // A damaged receipt is recomputed. A changed batch must be rebuilt if the
        // final output is unavailable; unrelated cached batches remain reusable.
        File.WriteAllText(scan, "{broken"); File.Delete(output);
        using (var file = File.Open(firstBatch, FileMode.Append)) file.WriteByte(0);
        await new MediaExporter(settings).CompleteAsync(run, map, default, output);
        Check(!batchStamp.Matches(firstBatch) && File.ReadAllText(scan).Contains("\"Cuts\"", StringComparison.Ordinal), "Corrupt checkpoints were reused.");
        var stableScan = MediaFileStamp.Read(scan); var count = Directory.GetFiles(root, "encoded_*.mkv").Length;
        settings.Crf++;
        await new MediaExporter(settings).CompleteAsync(run, map, default, output);
        Check(stableScan.Matches(scan) && Directory.GetFiles(root, "encoded_*.mkv").Length > count, "Encoding settings failed to invalidate batches or unnecessarily invalidated black scans.");
        var scans = Directory.GetFiles(root, "*.json").Count(p => File.ReadAllText(p).Contains("\"Cuts\"", StringComparison.Ordinal));
        settings.BlackPixelThreshold = 0.06;
        await new MediaExporter(settings).CompleteAsync(run, map, default, output);
        Check(Directory.GetFiles(root, "*.json").Count(p => File.ReadAllText(p).Contains("\"Cuts\"", StringComparison.Ordinal)) > scans,
            "Black detection thresholds reused stale results.");
        var raw = IntervalSources.RawPaths(run).Single(); var rawTime = File.GetLastWriteTimeUtc(raw); File.SetLastWriteTimeUtc(raw, rawTime.AddSeconds(2));
        count = Directory.GetFiles(root, "encoded_*.mkv").Length;
        await new MediaExporter(settings).CompleteAsync(run, map, default, output);
        Check(Directory.GetFiles(root, "encoded_*.mkv").Length > count, "Changed raw media reused stale encoding results.");
    }

    private static async Task LongScanCheckpoints()
    {
        var run = ContinuedRun(); var raw = IntervalSources.RawPaths(run).Single(); File.Delete(raw);
        await MediaExporter.ProcessAsync(config.FfmpegPath, ["-v", "error", "-f", "lavfi", "-i",
            "color=red:s=160x90:r=60:d=31,drawbox=color=black:t=fill:enable='between(n,1794,1805)'", "-c:v", "libx264", "-crf", "0", "-threads", "2", raw], default);
        var map = new MapRecording { Completed = true, Name = "Long scan" }; run.Maps.Add(map);
        map.Attempts.Add(new Attempt { Clip = new SavedClip { SourceRunId = run.Id, Start = 0.013, RequestedEnd = 31, Revision = 1 } });
        var root = Path.Combine(run.Directory, "merge", map.Id, "checkpoints"); var output = Path.Combine(run.Directory, "long.mkv");
        bool interrupted = false;
        try {
            await new MediaExporter(config).CompleteAsync(run, map, default, output, new ProgressScope((_, stage) => {
                if (stage == "scanning_black" && Directory.GetFiles(root, "*.json").Length > 0) throw new IOException("Injected scan interruption.");
            }));
        } catch (IOException ex) when (ex.Message.Contains("Injected scan interruption", StringComparison.Ordinal)) { interrupted = true; }
        var first = Directory.GetFiles(root, "*.json").Single(); var stamp = MediaFileStamp.Read(first);
        Check(interrupted, "Long scan was not checkpointed before the full interval finished.");
        var result = await new MediaExporter(config).CompleteWithResultAsync(run, map, default, output);
        Check(stamp.Matches(first) && (await Pixels(output, "long-scan")).Length / 12 == 1847 && result.Cleanup.RemovedIntervals == 1,
            "Resuming a scan duplicated boundary black cuts or lost successful frames.");
    }

    private static async Task ExactBlackMetadata()
    {
        var flags = BindingFlags.NonPublic | BindingFlags.Static;
        var filter = (string)typeof(BlackFrameCleaner).GetMethod("Filter", flags)!.Invoke(null, new object[] { config, false })!;
        var metadata = await MediaExporter.ProcessAsync(config.FfmpegPath, ["-v", "error", "-f", "lavfi", "-i",
            "color=red:s=160x90:r=60:d=0.2,drawbox=color=black:t=fill:enable='eq(n,4)'", "-vf",
            "settb=expr=1/1000000,setpts=PTS+10000.123/TB," + filter, "-fps_mode", "passthrough", "-enc_time_base:v", "1:1000000", "-f", "null", "-"], default);
        var cuts = (List<VideoRange>)typeof(BlackFrameCleaner).GetMethod("Parse", flags)!.Invoke(null, new object[] { metadata, 10001.0 })!;
        var rounded = System.Text.RegularExpressions.Regex.Match(metadata, @"lavfi\.black_start=([-+0-9.eE]+)");
        Check(cuts.Count == 1 && Math.Abs(cuts[0].Start - 10000.189667) < 0.000002 && Math.Abs(cuts[0].End - 10000.206333) < 0.000002,
            "Long-recording black detection lost integer PTS precision.");
        Check(rounded.Success, "Black event metadata is missing.");
        var coarse = System.Text.RegularExpressions.Regex.Replace(metadata, @"lavfi\.black_(start|end)=([-+0-9.eE]+)",
            match => "lavfi.black_" + match.Groups[1].Value + "=" + double.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture).ToString("F1", CultureInfo.InvariantCulture));
        var recovered = (List<VideoRange>)typeof(BlackFrameCleaner).GetMethod("Parse", flags)!.Invoke(null, new object[] { coarse, 10001.0 })!;
        Check(recovered.SequenceEqual(cuts), "Coarsely printed black seconds overrode the precise frame timestamps.");
    }

    private static async Task EncodingBlackGuard()
    {
        var run = ContinuedRun(); var raw = IntervalSources.RawPaths(run).Single(); File.Delete(raw);
        await MediaExporter.ProcessAsync(config.FfmpegPath, ["-v", "error", "-f", "lavfi", "-i",
            "nullsrc=s=160x90:r=30:d=0.4,geq=lum='if(lt(N,2),26,if(eq(N,2),27,30))':cb=128:cr=128",
            "-color_range", "tv", "-c:v", "libx264", "-crf", "0", "-threads", "2", raw], default);
        var nominal = await new BlackFrameCleaner(config).DetectAsync(raw, default);
        var info = await new MediaExporter(config).ProbeAsync(raw, default);
        var guarded = await new BlackFrameCleaner(config, true).DetectRangeAsync(raw, info, new(info.FirstPts, info.FirstPts + info.VideoDuration), default);
        Check(nominal.Count == 1 && guarded.Count == 1 && guarded[0].End > nominal[0].End + 0.02,
            "Source analysis did not reserve a small loss-encoding tolerance around near-black frames.");
        var map = new MapRecording { Name = "Encoding black guard", Completed = true }; run.Maps.Add(map);
        map.Attempts.Add(new Attempt { Clip = new SavedClip { SourceRunId = run.Id, Start = 0, RequestedEnd = 0.4, Revision = 1 } });
        var result = await new MediaExporter(config).CompleteAsync(run, map, default);
        Check((await Pixels(result, "encoding-guard")).Length / 12 == 9 && (await new BlackFrameCleaner(config).DetectAsync(result, default)).Count == 0,
            "Encoding guard discarded legitimate dark footage or left black output frames.");
    }

    private static async Task MixedFrameRates()
    {
        var run = ContinuedRun(); File.Delete(IntervalSources.RawPaths(run).Single()); run.RawFiles = ["0.mkv", "1.mkv"];
        for (int i = 0; i < 2; i++) {
            await MediaExporter.ProcessAsync(config.FfmpegPath, ["-v", "error", "-f", "lavfi", "-i", $"color={(i == 0 ? "red" : "blue")}:s=160x90:r={(i == 0 ? 30 : 60)}:d=1",
                "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=1", "-f", "lavfi", "-i", "sine=frequency=220:sample_rate=48000:duration=1",
                "-map", "0:v", "-map", "1:a", "-map", "2:a", "-c:v", "libx264", "-c:a", "aac", "-threads", "2", Path.Combine(run.Directory, "raw", i + ".mkv")], default);
        }
        var map = new MapRecording { Name = "30 then 60 FPS", Completed = true }; run.Maps.Add(map);
        map.Attempts.Add(new Attempt { Clip = new SavedClip { SourceRunId = run.Id, Start = 0, RequestedEnd = 2, Revision = 1 } });
        var media = new MediaExporter(config); var output = await media.CompleteAsync(run, map, default);
        Check((await Pixels(output, "mixed-fps")).Length / 12 == 90 && (await media.ProbeAsync(output, default)).AudioTracks == 2,
            "Mixed frame rates lost frames or audio tracks.");
        var json = await MediaExporter.ProcessAsync(config.FfprobePath, ["-v", "error", "-select_streams", "v:0", "-show_packets", "-show_entries", "packet=pts_time", "-of", "json", output], default);
        using var doc = JsonDocument.Parse(json);
        var pts = doc.RootElement.GetProperty("packets").EnumerateArray().Select(p => p.GetProperty("pts_time").GetString()).ToArray();
        Check(pts.Distinct().Count() == 90, "30-FPS encoder time base collapsed 60-FPS presentation timestamps.");
    }
}
