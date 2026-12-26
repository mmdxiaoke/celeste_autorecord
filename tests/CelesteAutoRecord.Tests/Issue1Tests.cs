using System.Diagnostics;
using CelesteAutoRecord.Core;

internal static partial class Program
{
    private static async Task EmptyInterruptedRecording()
    {
        var cfg = new RecorderConfig { OutputDirectory = Path.Combine(testRoot, "empty-library") };
        var run = new RunManifest { OutputDirectory = cfg.OutputDirectory, RecordingProcessId = Environment.ProcessId,
            RecordingProcessStarted = Process.GetCurrentProcess().StartTime.ToUniversalTime() };
        run.Directory = IntervalSources.RunDirectory(cfg.OutputDirectory, run.Id);
        var raw = Path.Combine(run.Directory, "raw");
        Directory.CreateDirectory(raw);
        var path = Path.Combine(run.Directory, "session.json");
        JsonFiles.Save(path, run);
        LibraryItem Item() => RecordingLibrary.Scan(cfg.OutputDirectory).Single();
        Task Act(string action) => RecordingLibrary.ExecuteAsync(cfg, new(action, [Item().Key]));
        using (var owner = RecoveryJournal.TryLock(run))
            Check(Item().State == "录制中", "Live empty recording was not protected.");
        var hidden = Path.Combine(raw, "obs", "unlisted.mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(hidden)!);
        File.WriteAllText(hidden, "not yet journaled");
        Check(Item().State == "中断", "Unlisted raw recording lost protection.");
        var blocked = false;
        try { await Act("trash"); } catch (InvalidDataException) { blocked = true; }
        Check(blocked && File.Exists(hidden), "Unlisted raw file moved.");
        File.Delete(hidden);
        run.Maps.Add(new MapRecording());
        JsonFiles.Save(path, run);
        Check(Item().State == "中断", "Interrupted map lost protection.");
        run.Maps.Clear();
        JsonFiles.Save(path, run);
        Check(Item().State == "无区间", "Empty interrupted recording cannot be recycled.");
        await Act("trash");
        Check(Item().State == "回收站", "Empty project was not recycled.");
        await Act("restore");
        Check(Item().State == "无区间", "Empty project was not restored.");
        await Act("trash");
        await Act("purge");
        Check(!RecordingLibrary.Scan(cfg.OutputDirectory).Any(), "Empty project was not purged.");
    }

    private static async Task AudioCalibrationMedia()
    {
        var output = Path.Combine(testRoot, "audio-sync");
        Directory.CreateDirectory(output);
        var video = Path.Combine(output, "markers.gray");
        using (var file = File.Create(video)) {
            var clean = Enumerable.Repeat((byte)120, 640 * 360).ToArray();
            for (int i = 0; i < 240; i++) file.Write(i < 120 ? MarkerFrame(i + 1) : clean);
        }
        const int rate = 16000;
        double[] cues = [.20, .43, .74, 1.10];
        async Task<RunManifest> Record(double lag)
        {
            var run = new RunManifest { OutputDirectory = output, RecordingStopped = true, RawFiles = ["obs.mkv"] };
            run.Directory = IntervalSources.RunDirectory(output, run.Id);
            Directory.CreateDirectory(Path.Combine(run.Directory, "raw"));
            var source = IntervalSources.RawPaths(run).Single();
            var samples = Path.Combine(run.Directory, "audio.pcm");
            using (var writer = new BinaryWriter(File.Create(samples))) {
                for (int i = 0; i < 4.1 * rate; i++) {
                    // Video starts 100ms after audio. Only track 0 captures the game.
                    double t = i / (double)rate - .1;
                    bool cue = cues.Any(c => t - c - lag is >= 0 and < .07);
                    short Tone(double hz) => (short)(5000 * Math.Sin(2 * Math.PI * hz * t));
                    writer.Write(cue ? Tone(2400) : t - lag is >= 2.4 and < 2.5 ? Tone(600) : (short)0);
                    writer.Write(t is >= 2.4 and < 2.5 ? Tone(800) : (short)0);
                }
            }
            await MediaExporter.ProcessAsync(config.FfmpegPath, ["-v", "error", "-itsoffset", "0.1", "-f", "rawvideo",
                "-pixel_format", "gray", "-video_size", "640x360", "-framerate", "60", "-i", video,
                "-f", "s16le", "-ar", "16000", "-ac", "2", "-i", samples, "-filter_complex", "[1:a]pan=mono|c0=c0[a];[1:a]pan=mono|c0=c1[b]",
                "-map", "0:v", "-map", "[a]", "-map", "[b]", "-c:v", "libx264", "-g", "60", "-threads", "2", "-pix_fmt", "yuv420p",
                "-c:a", "aac", "-ar", "48000", source], default);
            run.PictureCalibration = new() {
                RecordingOffset = -1000, HeaderEnd = 2, AudioCueStart = 1000,
                Observations = Enumerable.Range(1, 120).Select(i => new MarkerObservation(i, 1000 + (i - 1) / 60d)).ToList()
            };
            await PictureClockCalibration.ApplyAsync(run, config, default);
            var measured = run.PictureCalibration.AudioTrackLags;
            Check(measured is [double offset, null] && Math.Abs(offset - lag) <= .006, "Wrong lag or unmarked track shifted.");
            return run;
        }
        var first = await Record(.175);
        var last = await Record(-.080);
        SavedClip Clip(RunManifest r) => new() { SourceRunId = r.Id, Start = 2, RequestedEnd = 3, Sources = [new(r.Id, "obs.mkv", 2, 3)] };
        var map = new MapRecording { Name = "Audio", Completed = true, PrefixClips = [Clip(first)], Attempts = [new() { Clip = Clip(last) }] };
        last.Maps.Add(map);
        var media = new MediaExporter(config);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        // Render once without corrections to exercise both the mono AAC encoder
        // and checkpoint invalidation when timing changes but source bytes do not.
        var journal = Path.Combine(first.Directory, "session.json");
        var firstLags = first.PictureCalibration!.AudioTrackLags;
        var lastLags = last.PictureCalibration!.AudioTrackLags;
        first.PictureCalibration.AudioTrackLags = [];
        last.PictureCalibration.AudioTrackLags = [];
        JsonFiles.Save(journal, first);
        var final = Path.Combine(last.Directory, "check.mkv");
        await media.CompleteAsync(last, map, timeout.Token, final);
        first.PictureCalibration.AudioTrackLags = firstLags;
        last.PictureCalibration.AudioTrackLags = lastLags;
        JsonFiles.Save(journal, first);
        await media.CompleteAsync(last, map, timeout.Token, final);
        await CheckOutput(final, "single");

        // Both events now cross an OBS file boundary, in opposite directions.
        async Task Split(RunManifest run, string boundary)
        {
            string input = IntervalSources.RawPaths(run).Single();
            run.RawFiles = ["left.mkv", "right.mkv"];
            foreach (var (file, range) in IntervalSources.RawPaths(run).Zip(new[] { $"start=0.1:end={boundary}", $"start={boundary}" })) {
                await MediaExporter.ProcessAsync(config.FfmpegPath, ["-v", "error", "-copyts", "-i", input,
                    "-map", "0", "-vf", $"trim={range},setpts=PTS-STARTPTS", "-af", $"atrim={range},asetpts=PTS-STARTPTS",
                    "-c:v", "libx264", "-threads", "2", "-c:a", "pcm_s16le", file], default);
            }
            JsonFiles.Save(Path.Combine(run.Directory, "session.json"), run);
        }
        await Split(first, "2.6");
        await Split(last, "2.45");
        foreach (var clip in map.SuccessfulClips) clip.Sources.Clear();
        await IntervalSources.BindAsync(first, media, default, map.PrefixClips);
        await IntervalSources.BindAsync(last, media, default);
        var split = Path.Combine(last.Directory, "split.mkv");
        await media.CompleteAsync(last, map, timeout.Token, split);
        await CheckOutput(split, "split");

        async Task CheckOutput(string path, string kind)
        {
            var info = await media.ProbeAsync(path, default);
            Check(info.VideoPackets == 120 && info.AudioTracks == 2, "Audio correction changed video frames or tracks.");
            for (int a = 0; a < 2; a++) {
                var pcm = Path.Combine(output, $"{kind}-track{a}.pcm");
                await MediaExporter.ProcessAsync(config.FfmpegPath, ["-v", "error", "-i", path, "-map", $"0:a:{a}", "-ac", "1", "-ar", "16000", "-f", "s16le", pcm], default);
                var bytes = File.ReadAllBytes(pcm);
                for (int visit = 0; visit < 2; visit++) {
                    var onset = Enumerable.Range(visit * rate, rate).First(i => Math.Abs((int)BitConverter.ToInt16(bytes, 2 * i)) > 1000);
                    double timing = onset / (double)rate - visit - info.FirstPts;
                    Console.WriteLine($"{kind} track {a}, visit {visit}: {timing:F3}s (expected 0.400s)");
                    Check(Math.Abs(timing - .4) < .018, "Audio and video differ by more than one frame.");
                }
            }
        }
    }
}
