using CelesteAutoRecord.Core;

internal static partial class Program
{
    private static async Task DebugContinuations()
    {
        var map1 = Map("debug-first") with { RouteId = Guid.NewGuid().ToString("N"), SaveSlot = 2 };
        var first = ContinuedRun(); var l1 = new SegmentLedger(first, 1, suspendAsDeath: false);
        l1.Apply(new GameEvent(GameEventKind.MapStart, map1, 0.5), 0.5);
        l1.Apply(new GameEvent(GameEventKind.Collectible, map1, 1, "strawberry:F6"), 1);
        l1.Apply(new GameEvent(GameEventKind.DebugSuspend, map1, 2), 2);
        Publish(first, l1.Current!);
        Check(l1.Current!.DebugSuspended && l1.Current.SuccessfulClips.Single().RequestedEnd == 2, "F6 lost the current live tail.");

        var second = ContinuedRun(); var l2 = new SegmentLedger(second, 1, 0.05);
        var map2 = map1 with { Key = "debug-second", Spawn = "teleported", Resuming = true, Partial = true, DebugResumeFrom = map1.Key };
        foreach (var invalid in new[] {
            map2 with { DebugResumeFrom = null }, map2 with { DebugResumeFrom = "stale-visit" },
            map2 with { SaveSlot = 3 }, map2 with { Sid = "other:Normal" },
        }) {
            bool rejected = false;
            try { await ContinuationStore.ImportAsync(second, new MapRecording(), invalid, default); }
            catch (InvalidDataException) { rejected = true; }
            Check(rejected, "An unrelated/stale F6 resume was accepted.");
        }
        var unchanged = new MapRecording();
        Check(await ContinuationStore.ImportAsync(second, unchanged, map2 with { Spawn = map1.Spawn }, default) && !unchanged.Partial,
            "Opening F6 and cancelling marked a complete route partial.");
        l2.Apply(new GameEvent(GameEventKind.MapStart, map2, 2.5), 2.5);
        Check(await ContinuationStore.ImportAsync(second, l2.Current!, map2, default) && l2.Current!.Partial, "F6 changed-spawn resume was not preserved/labelled.");
        l2.Apply(new GameEvent(GameEventKind.Checkpoint, map2 with { Spawn = "C" }, 3), 3);
        l2.Apply(new GameEvent(GameEventKind.Death, map2 with { Spawn = "C" }, 3.3), 3.3);
        l2.Apply(new GameEvent(GameEventKind.DebugSuspend, map2 with { Spawn = "C" }, 3.4), 3.4);
        Publish(second, l2.Current!);
        Check(Math.Abs(l2.Current!.Attempts.Single().Clip!.RequestedEnd - 3.25) < 0.00001, "F6 while dead restored a failed tail.");

        var third = ContinuedRun(); var l3 = new SegmentLedger(third, 1);
        var map3 = map2 with { Key = "debug-third", Spawn = "D", DebugResumeFrom = map2.Key };
        l3.Apply(new GameEvent(GameEventKind.MapStart, map3, 4.5), 4.5);
        Check(await ContinuationStore.ImportAsync(third, l3.Current!, map3, default), "Repeated F6 lost the previous visit.");
        l3.Apply(new GameEvent(GameEventKind.Complete, map3, 5.5), 5.5);
        Check(l3.Current!.PrefixClips.Count == 2 && l3.Current.Collected.Contains("strawberry:F6"), "Repeated F6 lost intervals/collection metadata.");
        var media = new MediaExporter(config);
        await IntervalSources.BindAsync(third, media, default);
        var output = await media.CompleteAsync(third, l3.Current, default);
        var rgb = await Pixels(output, "debug-continued");
        Check(rgb.Length / 12 == 195 && (await media.ProbeAsync(output, default)).AudioTracks == 2, "F6 lost/duplicated frames or audio tracks.");
        for (int i = 0; i < rgb.Length; i += 12)
            Check(i / 12 < 90 ? rgb[i] > 150 && rgb[i+1] < 80 : i / 12 < 135 ? rgb[i+1] > 80 && rgb[i] < 80 : rgb[i+2] > 150 && rgb[i+1] < 80,
                "F6 reordered footage or retained the debug/death gap.");
        l3.Current.FinalPath = output; Publish(third, l3.Current);
        IntervalSources.CleanupVerified(third, l3.Current, true);
        Check(new[] { first, second, third }.All(r => IntervalSources.RawPaths(r).All(p => !File.Exists(p))), "F6 did not clean verified owned sources.");
        Check(new[] { first, second, third }.All(r => JsonFiles.ReadManifest(Path.Combine(r.Directory, "session.json")).Maps.Single().ExportedTo?.RunId == third.Id),
            "F6 source visits were left without their completed export association.");

        var normal = ContinuedRun(); var normalLedger = new SegmentLedger(normal);
        var normalMap = map1 with { Key = "normal-save", RouteId = Guid.NewGuid().ToString("N") };
        normalLedger.Apply(new GameEvent(GameEventKind.MapStart, normalMap, 0), 0);
        normalLedger.Apply(new GameEvent(GameEventKind.Suspend, normalMap, 1), 1);
        Publish(normal, normalLedger.Current!);
        bool normalRejected = false;
        try { await ContinuationStore.ImportAsync(third, new MapRecording(), normalMap with { Resuming = true, DebugResumeFrom = normalMap.Key, Spawn = "changed" }, default); }
        catch (InvalidDataException) { normalRejected = true; }
        Check(normalRejected, "An ordinary save acquired F6's changed-spawn permission.");
    }

    private static async Task DebugServiceFlow()
    {
        var localConfig = ScopeConfig("debug-service");
        localConfig.CleanRawAfterExport = true;
        var fake = new FakeObs { Source = fixture };
        await using var service = new RecorderService(() => localConfig, () => fake, LaunchTestJob);
        service.SetLocation(CaptureLocation.GameplayMap);
        var started = NoticeTask(service, "started"); service.Toggle(); await started.WaitAsync(TimeSpan.FromSeconds(10));
        var source = Map("debug-live") with { RouteId = Guid.NewGuid().ToString("N"), SaveSlot = 6 };
        service.Submit(new GameEvent(GameEventKind.MapStart, source, RecordClock.Now)); await Task.Delay(80);
        service.Submit(new GameEvent(GameEventKind.ManualCheckpoint, source, RecordClock.Now)); await Task.Delay(100);
        var suspended = NoticeTask(service, "debug_suspended");
        service.Submit(new GameEvent(GameEventKind.DebugSuspend, source, RecordClock.Now));
        service.SetLocation(CaptureLocation.OutsideMap);
        await suspended.WaitAsync(TimeSpan.FromSeconds(10));
        Check(fake.Stops == 1 && fake.Starts == 1 && service.Status.Armed && !service.Status.Recording && service.Status.PendingJobs == 0,
            "F6 exported or started an empty debug-map project.");
        var oldRaw = fake.Recordings.Single();
        var oldRun = JsonFiles.ReadManifest(Path.Combine(Path.GetDirectoryName(oldRaw)!, "..", "session.json"));
        Check(oldRun.RecordingStopped && oldRun.Maps.Single().DebugSuspended && File.Exists(oldRaw), "Scope change abandoned F6 before publication.");
        service.Submit(new GameEvent(GameEventKind.Death, source, RecordClock.Now)); // Late old-scene event.
        await Task.Delay(100);
        var entry = source with { Key = "debug-return", Spawn = "changed", Resuming = true, DebugResumeFrom = source.Key };
        var resumed = NoticeTask(service, "debug_resumed");
        service.SetLocation(CaptureLocation.GameplayMap);
        await WaitFor(() => fake.Starts == 2 && service.Status.Recording);
        await Task.Delay(100);
        service.Submit(new GameEvent(GameEventKind.MapStart, entry, RecordClock.Now));
        await resumed.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(180);
        var complete = NoticeTask(service, "completed_partial");
        service.Submit(new GameEvent(GameEventKind.Complete, entry, RecordClock.Now));
        await complete.WaitAsync(TimeSpan.FromSeconds(30)); await service.StopAndWaitAsync();
        var final = JsonFiles.ReadManifest(Path.Combine(Path.GetDirectoryName(fake.Recordings.Last())!, "..", "session.json"));
        Check(final.Maps.Single().PrefixClips.Count == 1 && File.Exists(final.Maps[0].FinalPath) && fake.Splits == 0,
            "F6 service omitted the earlier file or split footage during gameplay.");
        Check(fake.Recordings.All(p => !File.Exists(p)) && fake.CurrentDirectory == "original", "F6 raw cleanup/OBS settings restoration failed.");
    }
}
