using CelesteAutoRecord.Core;

internal static partial class Program
{
    private static Task RoomJudgments()
    {
        var ledger = new SegmentLedger(new RunManifest(), 1);
        MapInfo At(string room, string point = "10,20") => Map(spawn: room + ":" + point) with { Room = room, RespawnPointId = point };
        ClipRequest? Event(GameEventKind kind, double time, string room, string point = "10,20") => ledger.Apply(new(kind, At(room, point), time), time);
        Event(GameEventKind.MapStart, 0, "A");
        Event(GameEventKind.RoomChange, 1, "B");
        Event(GameEventKind.Checkpoint, 1.1, "B"); // Defensive deduplication at the ledger boundary.
        Event(GameEventKind.Death, 2, "B");
        Event(GameEventKind.Respawn, 3, "A");
        Check(!ledger.Current!.Partial && ledger.Current.Room == "A" && !ledger.Current.SuccessfulClips.Any(), "Room-only failure was retained or marked partial.");
        Event(GameEventKind.RoomChange, 4, "B");
        Event(GameEventKind.RoomChange, 5, "C");
        Event(GameEventKind.Checkpoint, 6, "C", "30,40");
        Event(GameEventKind.Advance, 7, "C", "30,40");
        var clip = ledger.Current.SuccessfulClips.Single();
        Check(clip.Start == 3 && clip.RequestedEnd == 6, "Real checkpoint lost successful intervening rooms or guessed an approach without position samples.");
        ledger.Apply(new(GameEventKind.Collectible, At("C", "30,40"), 8, "strawberry:1"), 8);
        Event(GameEventKind.Complete, 9, "D", "30,40");
        Check(ledger.Current.SuccessfulClips.Single() == clip && clip.RequestedEnd == 9 && ledger.Current.Room == "D", "Collection/completion did not extend the same successful life.");
        return Task.CompletedTask;
    }
    private static async Task OptimizedCompletion()
    {
        var root = Path.Combine(testRoot, "optimized"); Directory.CreateDirectory(root);
        var input = Path.Combine(root, "source.mkv");
        await MediaExporter.ProcessAsync(config.FfmpegPath, ["-v", "error", "-f", "lavfi", "-i",
            "color=c=red:s=160x90:r=60,drawbox=color=black:t=fill:enable='between(n,60,65)+between(n,90,149)',drawbox=color=blue:t=fill:enable='gte(n,150)'",
            "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000", "-f", "lavfi", "-i", "sine=frequency=220:sample_rate=48000",
            "-map", "0:v", "-map", "1:a", "-map", "2:a", "-t", "3", "-c:v", "libx264", "-crf", "0", "-c:a", "aac", "-threads", "2", input], default);
        var run = ContinuedRun(); var raw = IntervalSources.RawPaths(run).Single();
        File.Copy(input, raw, true);
        var map = new MapRecording { Name = "Optimized completion", Completed = true };
        run.Maps.Add(map);
        foreach (var range in new[] { new VideoRange(0, 1.5), new VideoRange(2.5, 3) })
            map.Attempts.Add(new Attempt { Clip = new SavedClip { SourceRunId = run.Id, Start = range.Start, RequestedEnd = range.End, Revision = 1 } });
        var media = new MediaExporter(config);
        await IntervalSources.BindAsync(run, media, default);
        var saved = JsonFiles.ReadManifest(Path.Combine(run.Directory, "session.json"));
        Check(saved.RawMedia.Count == 1 && Math.Abs(saved.RawMedia.Values.Single().Info.FrameDuration - 1.0 / 60) < 0.0001, "Closed-file duration/frame timing was not persisted.");
        var unavailable = new RecorderConfig { TimingMode = "Manual", FfprobePath = Path.Combine(root, "missing-probe.exe"), FfmpegPath = Path.Combine(root, "missing-encoder.exe") };
        var cachedMedia = new MediaExporter(unavailable);
        Check((await cachedMedia.ProbeClosedAsync(saved, raw, default)).VideoDuration > 2.9, "A restarted worker re-probed an unchanged closed recording.");
        var writeTime = File.GetLastWriteTimeUtc(raw); File.SetLastWriteTimeUtc(raw, writeTime.AddSeconds(1));
        bool invalidated = false;
        try { await cachedMedia.ProbeClosedAsync(saved, raw, default); }
        catch (System.ComponentModel.Win32Exception) { invalidated = true; }
        finally { File.SetLastWriteTimeUtc(raw, writeTime); }
        Check(invalidated, "Changed raw file reused stale metadata.");
        var result = await media.CompleteWithResultAsync(run, map, default);
        var pixels = await Pixels(result.Path, "optimized-result");
        Check(pixels.Length / 12 == 114 && result.Cleanup.RemovedIntervals == 1 && Math.Abs(result.Cleanup.RemovedSeconds - 0.1) < 0.01, "Failed black tail was included in cleanup, or successful frames were lost.");
        for (int i = 0; i < pixels.Length; i += 12) Check(i / 12 < 84 ? pixels[i] > 150 : pixels[i + 2] > 150, "Successful intervals were reordered.");
        Check((await media.ProbeAsync(result.Path, default)).AudioTracks == 2, "Single-pass completion lost audio tracks.");
        var probe = config.FfprobePath; var encoder = config.FfmpegPath;
        try {
            config.FfprobePath = unavailable.FfprobePath; config.FfmpegPath = unavailable.FfmpegPath;
            await media.ValidateAsync(result.Path, 1.9, default, rejectBlackFrames: true);
            bool wrongDuration = false;
            try { await media.ValidateAsync(result.Path, 4, default, rejectBlackFrames: true); }
            catch (InvalidDataException) { wrongDuration = true; }
            Check(wrongDuration, "Cached verification skipped the expected-duration check.");
        } finally { config.FfprobePath = probe; config.FfmpegPath = encoder; }
    }
}
