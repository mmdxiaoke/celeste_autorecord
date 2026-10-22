using CelesteAutoRecord.Core;

internal static partial class Program
{
    private static Task PositionJoins()
    {
        var ledger = new SegmentLedger(new RunManifest(), 1, 0.05, true);
        ClipRequest? Event(GameEventKind kind, double time, string spawn, double x, string room = "B", string? item = null) =>
            ledger.Apply(new(kind, Map(spawn: spawn) with { Room = room }, time, item, new(x, 0, room)), time);
        Event(GameEventKind.MapStart, 0, "A", 0, "A");
        Event(GameEventKind.PositionSample, 1, "A", 100); // Before any successful judgment.
        Event(GameEventKind.Checkpoint, 2, "B", 1);
        var first = ledger.Current!.SuccessfulClips.Single();
        Event(GameEventKind.PositionSample, 3, "B", 10);
        Event(GameEventKind.PositionSample, 4, "B", 99);
        Event(GameEventKind.Advance, 4.1, "B", 100);
        Check(first.RequestedEnd == 2 && ledger.Current.UsesRespawnPositionJoin, "Beta still applied fixed post-roll.");
        Event(GameEventKind.PositionSample, 5, "B", 101); // Equal distance: retain earliest time.
        Event(GameEventKind.PositionSample, 5.5, "B", 100, "A"); // Exact coordinates, wrong room.
        Event(GameEventKind.PositionSample, 5.96, "B", 100); // Inside the death protection interval.
        Event(GameEventKind.Death, 6, "B", 100);
        Check(first.RequestedEnd == 2 && first.PositionJoin!.Pending, "Death finalized a cut before stable respawn.");
        Event(GameEventKind.Respawn, 7, "B", 100);
        Check(first.RequestedEnd == 4 && first.PositionJoin is { Pending: false, Distance: 1, Outcome: "matched", Selected.Time: 4 } &&
            first.PositionJoin.Samples.Count == 0 && !ledger.Current.Partial, "Closest room-matched cut, tie policy, death guard or respawn identity failed.");
        Event(GameEventKind.Collectible, 8, "B", 100, item: "berry");
        Event(GameEventKind.PositionSample, 9, "B", 100);
        Event(GameEventKind.Checkpoint, 10, "C", 1, "C");
        Event(GameEventKind.PositionSample, 11, "C", 99, "C");
        Event(GameEventKind.Death, 12, "C", 100, "C");
        Event(GameEventKind.Respawn, 13, "C", 100, "C");
        var second = ledger.Current.Attempts[1].Clip!;
        Check(second.RequestedEnd == 11 && second.PositionJoin!.JudgmentTime == 10, "An exact match before the last judgment removed confirmed success.");
        Event(GameEventKind.ManualCheckpoint, 14, "C", 5, "C");
        Event(GameEventKind.PositionSample, 15, "C", 50, "C");
        Event(GameEventKind.Death, 16, "C", 100, "C");
        Event(GameEventKind.Respawn, 17, "C", 50, "C");
        Check(ledger.Current.Attempts[2].Clip!.RequestedEnd == 15 && !ledger.Current.Partial, "Manual point did not use the beta join policy.");
        Event(GameEventKind.ManualCheckpoint, 18, "C", 1, "C");
        Event(GameEventKind.ManualCheckpoint, 19, "C", 2, "C");
        Event(GameEventKind.Complete, 20, "C", 3, "C");
        Check(ledger.Current.Attempts[3].Clip!.RequestedEnd == 20 && ledger.Current.SuccessfulClips.Count() == 4, "Surviving judgments/completion duplicated or truncated a life.");
        var closeDeath = new SegmentLedger(new RunManifest(), 1, 0.05, true);
        Apply(closeDeath, GameEventKind.MapStart, 0); Apply(closeDeath, GameEventKind.ManualCheckpoint, 2); Apply(closeDeath, GameEventKind.Death, 2.01);
        Apply(closeDeath, GameEventKind.Respawn, 3);
        Check(closeDeath.Current!.SuccessfulClips.Single().RequestedEnd == 2, "Death guard or missing positions cut before the confirmed judgment.");
        var fallback = new SegmentLedger(new RunManifest(), 1, 0.05, true);
        fallback.Apply(new(GameEventKind.MapStart, Map(), 0), 0);
        fallback.Apply(new(GameEventKind.ManualCheckpoint, Map(), 1, Position: new(20, 0, "A")), 1);
        fallback.Apply(new(GameEventKind.PositionSample, Map(), 1.5, Position: new(double.NaN, 0, "B")), 1.5);
        Apply(fallback, GameEventKind.Death, 2);
        fallback.Apply(new(GameEventKind.Respawn, Map(), 3, Position: new(20, 0, "B")), 3);
        Check(fallback.Current!.SuccessfulClips.Single() is { RequestedEnd: 1, PositionJoin.Outcome: "no_same_room_sample" }, "Missing/invalid/different-room samples did not preserve baseline.");
        return Task.CompletedTask;
    }
    private static async Task PositionJoinMedia()
    {
        var route = Guid.NewGuid().ToString("N");
        MapInfo Entry(string spawn, bool resuming = false) => Map(spawn: spawn) with { RouteId = route, SaveSlot = 3, Resuming = resuming, Room = "B" };
        var source = ContinuedRun(); var old = new SegmentLedger(source, 1, 0.05, true);
        void Event(GameEventKind kind, double time, string spawn, double x) => old.Apply(new(kind, Entry(spawn), time, Position: new(x, 0, "B")), time);
        Event(GameEventKind.MapStart, 0, "A", 0);
        Event(GameEventKind.Checkpoint, 0.3, "B", 0);
        Event(GameEventKind.PositionSample, 1, "B", 20);
        Event(GameEventKind.PositionSample, 2, "B", 100);
        Event(GameEventKind.PositionSample, 2.4, "B", 200);
        Event(GameEventKind.Death, 2.5, "B", 200);
        Event(GameEventKind.Suspend, 2.6, "B", 200);
        JsonFiles.Save(Path.Combine(source.Directory, "session.json"), source); ContinuationStore.Publish(source, old.Current!);
        Check(JsonFiles.ReadManifest(Path.Combine(source.Directory, "session.json")).Maps.Single().SuccessfulClips.Single().PositionJoin is { Pending: true, Samples.Count: 4 }, "Pending candidates were not persisted at death/save/quit.");
        var next = ContinuedRun(); var ledger = new SegmentLedger(next, 1, 0.05, true);
        var entry = Entry("B", true);
        ledger.Apply(new(GameEventKind.MapStart, entry, 4.5, Position: new(100, 0, "B")), 4.5);
        Check(await ContinuationStore.ImportAsync(next, ledger.Current!, entry, default, position: new(100, 0, "B")), "Dead save/quit did not resume beta candidates.");
        Check(ledger.Current!.PrefixClips.Single().RequestedEnd == 2 && JsonFiles.ReadManifest(Path.Combine(source.Directory, "session.json")).Maps.Single().SuccessfulClips.Single().RequestedEnd == 2,
            "Resumed join did not extend both source and imported interval on the original raw time axis.");
        ledger.Apply(new(GameEventKind.Complete, entry, 5.5), 5.5);
        var media = new MediaExporter(config); await IntervalSources.BindAsync(next, media, default);
        var output = await media.CompleteAsync(next, ledger.Current, default);
        var pixels = await Pixels(output, "position-join-result");
        Check(pixels.Length / 12 == 180 && (await media.ProbeAsync(output, default)).AudioTracks == 2, "Beta continuation lost frames/audio or still capped extension at one second.");
        for (int i = 0; i < pixels.Length; i += 12)
            Check(i / 12 < 120 ? pixels[i] > 150 && pixels[i + 1] < 80 : pixels[i + 2] > 150 && pixels[i + 1] < 80, "Beta join retained a failed tail or reordered footage.");
    }
    private static async Task PositionJoinService()
    {
        var beta = new RecorderConfig { TimingMode = "Manual", OutputDirectory = Path.Combine(testRoot, "beta-output"), FfmpegPath = config.FfmpegPath, FfprobePath = config.FfprobePath,
            UseRespawnPositionJoin = true, CleanRawAfterExport = true };
        var fake = new FakeObs { Source = fixture };
        await using var service = new RecorderService(() => beta, () => fake, LaunchTestJob);
        var started = NoticeTask(service, "started"); service.Toggle(Map()); await started.WaitAsync(TimeSpan.FromSeconds(10));
        var raw = fake.RawFile!; var journal = Path.Combine(Path.GetDirectoryName(raw)!, "..", "session.json");
        var now = RecordClock.Now; var saved = NoticeTask(service, "manual_saved");
        service.Submit(new(GameEventKind.ManualCheckpoint, Map(), now + 0.2, Position: new(0, 0, "R"))); await saved.WaitAsync(TimeSpan.FromSeconds(5));
        var stamp = MediaFileStamp.Read(journal);
        for (int i = 0; i < 40; i++) service.Submit(new(GameEventKind.PositionSample, Map(), now + 0.3 + i * 0.04, Position: new(i == 30 ? 100 : i * 2, 0, "R")));
        var barrier = NoticeTask(service, "healthy"); service.Diagnose(); await barrier.WaitAsync(TimeSpan.FromSeconds(5));
        Check(stamp.Matches(journal) && service.UsesRespawnPositionJoin, "Position telemetry rewrote the manifest every frame.");
        service.Submit(new(GameEventKind.Death, Map(), now + 2));
        await WaitFor(() => JsonFiles.ReadManifest(journal).Maps.Single().SuccessfulClips.Single().PositionJoin?.Pending == true);
        var matched = NoticeTask(service, "join_matched"); service.Submit(new(GameEventKind.Respawn, Map(), now + 3, Position: new(100, 0, "R")));
        await matched.WaitAsync(TimeSpan.FromSeconds(5));
        var joined = JsonFiles.ReadManifest(journal).Maps.Single().Attempts[0].Clip!;
        Check(joined.PositionJoin!.Outcome == "matched" && joined.RequestedEnd - joined.PositionJoin.JudgmentTime > 1.2, "Service did not resolve the extended endpoint at visible respawn.");
        var completed = NoticeTask(service, "completed_partial"); service.Submit(new(GameEventKind.Complete, Map(), now + 4));
        await completed.WaitAsync(TimeSpan.FromSeconds(30)); await service.StopAndWaitAsync();
        var final = JsonFiles.ReadManifest(journal).Maps.Single();
        Check(!File.Exists(raw) && File.Exists(final.FinalPath) && final.UsesRespawnPositionJoin && fake.Splits == 0, "Mode A did not clean verified originals or changed the unified rendering flow.");
    }
}
