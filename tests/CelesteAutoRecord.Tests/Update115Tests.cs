using CelesteAutoRecord.Core;

internal static partial class Program
{
    private static MapInfo RoomMap(string room, string point = "0,0") => Map(spawn: room + ":" + point) with {
        Room = room, RespawnPointId = point, RespawnPosition = point == "0,0" ? new(0, 0, room) : new(200, 0, room) };
    private static Task QuickRoomReturns()
    {
        foreach (var duration in new[] { 0.2, 1.5, 1.501 }) {
            var gate = new RoomCheckpointGate(); var accepted = new List<GameEvent>();
            void E(GameEventKind kind, double time, string room) => accepted.AddRange(gate.Push(new(kind, RoomMap(room), time)));
            E(GameEventKind.MapStart, 0, "A"); E(GameEventKind.Checkpoint, 1, "B");
            E(GameEventKind.PositionSample, 1.1, "B"); E(GameEventKind.Checkpoint, 1 + duration, "A");
            accepted.AddRange(gate.Flush());
            Check(accepted.Count(e => e.Kind == GameEventKind.Checkpoint) == (duration <= 1.5 ? 0 : 2), "Quick return boundary did not suppress exactly the room visit's checkpoints.");
            Check(accepted.Select(e => e.Timestamp).SequenceEqual(accepted.Select(e => e.Timestamp).Order()), "Room guard reordered event timestamps.");
        }
        foreach (var interrupt in new[] { GameEventKind.Death, GameEventKind.Collectible, GameEventKind.ManualCheckpoint, GameEventKind.Suspend, GameEventKind.Complete }) {
            var gate = new RoomCheckpointGate(); gate.Push(new(GameEventKind.MapStart, RoomMap("A"), 0));
            Check(gate.Push(new(GameEventKind.Checkpoint, RoomMap("B"), 1)).Count == 0, "A room checkpoint was confirmed before observation.");
            var ready = gate.Push(new(interrupt, RoomMap("B"), 1.1, "berry"));
            Check(ready.Select(e => e.Kind).SequenceEqual(new[] { GameEventKind.Checkpoint, interrupt }) && ready[0].Timestamp == 1,
                "Death/collection/end did not confirm the original checkpoint before the interrupt.");
        }
        var delayed = new RoomCheckpointGate(); delayed.Push(new(GameEventKind.MapStart, RoomMap("A"), 0));
        delayed.Push(new(GameEventKind.Checkpoint, RoomMap("B"), 1));
        delayed.Push(new(GameEventKind.PositionSample, RoomMap("A"), 1.2));
        Check(delayed.Push(new(GameEventKind.Checkpoint, RoomMap("A"), 1.4)).All(e => e.Kind != GameEventKind.Checkpoint), "Restored checkpoint after transition leaked through the guard.");
        var expired = new RoomCheckpointGate(); expired.Push(new(GameEventKind.MapStart, RoomMap("A"), 0));
        expired.Push(new(GameEventKind.Checkpoint, RoomMap("B"), 1));
        Check(expired.Expire(2.5).Count == 0 && expired.Expire(2.501).Single().Timestamp == 1, "Expired room visit shifted its checkpoint time.");
        var off = new RoomCheckpointGate(false);
        Check(off.Push(new(GameEventKind.Checkpoint, RoomMap("B"), 1)).Single().Kind == GameEventKind.Checkpoint, "Disabled room guard still delayed progress.");
        return Task.CompletedTask;
    }
    private static Task ApproachModeB()
    {
        foreach (var reached in new[] { true, false }) {
            var ledger = new SegmentLedger(new RunManifest(), 1, .05);
            void E(GameEventKind kind, double time, double x, string room = "B") => ledger.Apply(new(kind, RoomMap("B"), time, Position: new(x, 0, room)), time);
            E(GameEventKind.MapStart, 0, 0);
            ledger.Apply(new(GameEventKind.Checkpoint, RoomMap("B", "200,0"), 1, Position: new(100, 0, "B")), 1);
            E(GameEventKind.PositionSample, 2, 149); // 51 px from saved target.
            E(GameEventKind.PositionSample, 2.1, 200, "A"); // Same coordinates, wrong room.
            Check(ledger.Current!.Attempts.Single().Approach?.ReachedAt == null, "Mode B accepted distant/different-room samples.");
            if (reached) E(GameEventKind.PositionSample, 3, 150); // Inclusive 50 px.
            E(GameEventKind.Advance, 3.5, 150);
            Check(ledger.Current.SuccessfulClips.Single().RequestedEnd == 1, "Mode B prematurely ended the approach/fallback interval.");
            E(GameEventKind.Death, 5, 250);
            Check(ledger.Current.SuccessfulClips.Single().RequestedEnd == (reached ? 4 : 3), "Mode B did not use approach+1s or update+2s fallback.");
        }
        var immediate = new SegmentLedger(new RunManifest(), 1, .05);
        Apply(immediate, GameEventKind.MapStart, 0); Apply(immediate, GameEventKind.ManualCheckpoint, 1); Apply(immediate, GameEventKind.Death, 1.01);
        Check(immediate.Current!.SuccessfulClips.Single().RequestedEnd == 1, "Death guard moved before confirmed success.");
        var configPath = Path.Combine(testRoot, "respawn-default-migration.json");
        JsonFiles.Save(configPath, new { OutputDirectory = testRoot, RespawnDelayMs = 120 });
        Check(RecorderConfig.Load(configPath).RespawnDelayMs == 0 && new RecorderConfig().IgnoreQuickRoomReturns, "New respawn/default room guard migration failed.");
        JsonFiles.Save(configPath, new { OutputDirectory = testRoot, RespawnDelayMs = 200 });
        Check(RecorderConfig.Load(configPath).RespawnDelayMs == 200, "Custom respawn delay was overwritten.");
        return Task.CompletedTask;
    }
    private static Task RecordingPressure()
    {
        var ledger = new SegmentLedger(new RunManifest(), 1, .05, true);
        Apply(ledger, GameEventKind.MapStart, 0);
        for (int i = 0; i < 10000; i++) {
            Apply(ledger, GameEventKind.Death, i * 2 + 1); Apply(ledger, GameEventKind.Respawn, i * 2 + 2);
        }
        Check(ledger.Current!.Attempts.Count == 1 && ledger.Current.FailedAttempts == 10000, "Failed lives still grow the serialized history.");
        ledger.Apply(new(GameEventKind.ManualCheckpoint, Map(), 20001, Position: new(1, 2, "B")), 20001);
        for (int i = 0; i < 100000; i++) ledger.Apply(new(GameEventKind.PositionSample, Map(), 20002 + i / 60d, Position: new(1, 2, "B")), 20002 + i / 60d);
        var positions = ledger.Current.Attempts.Single().PendingPositions;
        Check(positions.Count == 1, "Stationary telemetry kept duplicate positions.");
        Apply(ledger, GameEventKind.Death, 22000);
        Check(ReferenceEquals(positions, ledger.Current.SuccessfulClips.Single().PositionJoin!.Samples), "Death copied the whole candidate list.");
        return Task.CompletedTask;
    }
    private static Task TailClockCalibration()
    {
        var run = new RunManifest { ClockTailStatus = "pending" };
        var ledger = new SegmentLedger(run, 1, .05, true);
        Apply(ledger, GameEventKind.MapStart, 0.5); Apply(ledger, GameEventKind.ManualCheckpoint, 1);
        ledger.Apply(new(GameEventKind.PositionSample, Map(), 1.5, Position: new(1, 0, "B")), 1.5);
        Apply(ledger, GameEventKind.Death, 2);
        run.ExcludedIntervals.Add(new(.6, .8));
        var foreign = new SavedClip { SourceRunId = Guid.NewGuid().ToString("N"), Start = 5, RequestedEnd = 6 };
        ledger.Current!.PrefixClips.Add(foreign);
        Check(ClockTailCalibration.Apply(run, 10.12, 110, -100, .002), "A reliable encoder-lag correction was rejected.");
        var clip = ledger.Current.Attempts.Single().Clip!;
        Check(Math.Abs(clip.Start - .62) < .00001 && Math.Abs(clip.RequestedEnd - 1.12) < .00001 &&
            Math.Abs(clip.PositionJoin!.Samples.Single().Time - 1.62) < .00001 && foreign.Start == 5 &&
            Math.Abs(run.ExcludedIntervals.Single().Start - .72) < .00001, "Rebasing mixed source clocks, exclusions or candidate positions.");
        Check(!ClockTailCalibration.Apply(run, 10.2, 110, -100, .002), "Retry rebased an already calibrated run twice.");
        Check(!ClockTailCalibration.Apply(new RunManifest { ClockTailStatus = "pending" }, 12, 110, -100, .002) &&
            !ClockTailCalibration.Apply(new RunManifest { ClockTailStatus = "pending" }, 10.1, 110, -100, .2), "Unreliable media anchor was accepted.");
        return Task.CompletedTask;
    }
    private static async Task JudgmentFrameProtection()
    {
        foreach (var fps in new[] { 30, 60 }) {
        var source = Path.Combine(testRoot, "judgment-inclusive-" + fps + ".mkv");
        await MediaExporter.ProcessAsync(config.FfmpegPath, ["-v", "error", "-f", "lavfi", "-i",
            $"color=c=red:s=160x90:r={fps}:d=3,drawbox=color=0x00ff00:t=fill:enable='eq(n,{fps})',drawbox=color=blue:t=fill:enable='gte(n,{fps + 1})'",
            "-c:v", "libx264", "-crf", "0", "-threads", "2", source], default);
        var timing = await new MediaExporter(config).ProbeAsync(source, default);
        Check(timing.DecodeDuration is > 0 && timing.DecodeDuration <= timing.VideoDuration + .001 &&
            timing.VideoDuration - timing.DecodeDuration <= timing.FrameDuration * 3 + .001, "Raw decode-clock tail was unavailable or confused with presentation duration.");
        foreach (var (modeA, deathTime) in new[] { (true, 1.2), (false, 1.01), (false, 1.0) }) {
            var run = ContinuedRun(source); run.IncludeJudgmentFrames = true;
            var ledger = new SegmentLedger(run, 1, .05, modeA);
            Apply(ledger, GameEventKind.MapStart, 0);
            ledger.Apply(new(GameEventKind.ManualCheckpoint, RoomMap("B"), 1, Position: new(0, 0, "B")), 1);
            Apply(ledger, GameEventKind.Death, deathTime);
            ledger.Apply(new(GameEventKind.Respawn, RoomMap("B"), 2, Position: new(0, 0, "B")), 2);
            Apply(ledger, GameEventKind.Complete, 3);
            var media = new MediaExporter(config); await IntervalSources.BindAsync(run, media, default);
            var final = await media.CompleteAsync(run, ledger.Current!, default);
            var data = await Pixels(final, "judgment-protected-" + modeA + "-" + fps + "-" + deathTime);
            var green = Enumerable.Range(0, data.Length / 12).Count(i => data[i * 12 + 1] > 150 && data[i * 12] < 80 && data[i * 12 + 2] < 80);
            Check(data.Length / 12 == fps * 2 + 1 && green == 1, "The actual successful judgment frame was cut off or an extra adjacent frame entered.");
        }
        }
    }
    private static async Task QuickReturnService()
    {
        foreach (var enabled in new[] { true, false }) {
            var options = new RecorderConfig { TimingMode = "Manual", OutputDirectory = Path.Combine(testRoot, "quick-return-service-" + enabled),
                FfmpegPath = config.FfmpegPath, FfprobePath = config.FfprobePath, UseRespawnPositionJoin = true, IgnoreQuickRoomReturns = enabled };
            var fake = new FakeObs { Source = fixture };
            await using var service = new RecorderService(() => options, () => fake, LaunchTestJob);
            var started = NoticeTask(service, "started"); service.Toggle(RoomMap("A")); await started.WaitAsync(TimeSpan.FromSeconds(10));
            var journal = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(fake.RawFile!)!, "..", "session.json"));
            var now = RecordClock.Now;
            service.Submit(new(GameEventKind.Checkpoint, RoomMap("B", "200,0"), now + .01));
            service.Submit(new(GameEventKind.PositionSample, RoomMap("A"), now + .2));
            service.Submit(new(GameEventKind.Checkpoint, RoomMap("A"), now + .21));
            service.Submit(new(GameEventKind.Death, RoomMap("A"), now + .3));
            service.Submit(new(GameEventKind.Respawn, RoomMap("A"), now + .4));
            var barrier = NoticeTask(service, "healthy"); service.Diagnose(); await barrier.WaitAsync(TimeSpan.FromSeconds(5));
            var run = JsonFiles.ReadManifest(journal);
            Check(run.Maps.Single().SuccessfulClips.Count() == (enabled ? 0 : 1), "Service failed to suppress a real return, or disabled filtering still suppressed it.");
            service.Submit(new(GameEventKind.Checkpoint, RoomMap("B", "200,0"), now + .5));
            service.Submit(new(GameEventKind.Death, RoomMap("B", "200,0"), now + .6));
            barrier = NoticeTask(service, "healthy"); service.Diagnose(); await barrier.WaitAsync(TimeSpan.FromSeconds(5));
            run = JsonFiles.ReadManifest(journal);
            var last = run.Maps.Single().SuccessfulClips.Last();
            Check(Math.Abs(last.PositionJoin!.JudgmentTime - (now + .5 + ObsClock.Estimate(run.ClockSamples))) < .00001,
                "Buffered service checkpoint used confirmation time rather than its original OBS-mapped time.");
            await service.StopAndWaitAsync();
        }
    }
}
