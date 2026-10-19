using System.Text.Json;
using CelesteAutoRecord.Core;

internal static partial class Program
{
    private static async Task SuspensionDeaths()
    {
        Check(new RecorderConfig().SuspendAsDeath && JsonSerializer.Deserialize<RecorderConfig>("{}")!.SuspendAsDeath,
            "New and existing configurations must default to death-style suspension.");
        foreach (var kind in new[] { GameEventKind.Suspend, GameEventKind.DebugSuspend })
        foreach (var modeA in new[] { true, false }) {
            var entry = Map() with { RouteId = Guid.NewGuid().ToString("N"), SaveSlot = 4, Room = "R", RespawnPosition = new(20, 0, "R") };
            var source = ContinuedRun();
            var ledger = new SegmentLedger(source, 1, 0.05, modeA);
            ledger.Apply(new(GameEventKind.MapStart, entry, 0.5), 0.5);
            ledger.Apply(new(kind, entry, 0.8), 0.8);
            Check(!ledger.Current!.SuccessfulClips.Any(), "Suspension invented a progress point for an unsuccessful life.");

            source = ContinuedRun(); ledger = new SegmentLedger(source, 1, 0.05, modeA);
            ledger.Apply(new(GameEventKind.MapStart, entry, 0.5), 0.5);
            ledger.Apply(new(GameEventKind.Collectible, entry, 1, "strawberry:suspend", new(80, 0, "R")), 1);
            ledger.Apply(new(GameEventKind.PositionSample, entry, 1.5, Position: new(20, 0, "R")), 1.5);
            ledger.Apply(new(GameEventKind.PositionSample, entry, 3, Position: new(90, 0, "R")), 3);
            ledger.Apply(new(kind, entry, 4), 4);
            var clip = ledger.Current!.SuccessfulClips.Single();
            Check(!ledger.Current.Attempts.Single().Alive && ledger.Current.Suspended && ledger.Current.Exited,
                "Suspension did not close the current life and preserve continuation metadata.");
            Check(modeA ? clip.PositionJoin is { Pending: true, DeathTime: 4, SearchEnd: 3.95 } && clip.RequestedEnd == 1
                        : clip.RequestedEnd == 2,
                "Suspension kept the unconfirmed live tail or lost normal death timing.");
            Publish(source, ledger.Current);
            var next = ContinuedRun(); var resumed = new SegmentLedger(next, 1, 0.05, modeA);
            var returnMap = entry with { Key = Guid.NewGuid().ToString("N"), Resuming = true,
                DebugResumeFrom = kind == GameEventKind.DebugSuspend ? entry.Key : null };
            resumed.Apply(new(GameEventKind.MapStart, returnMap, 4.5), 4.5);
            Check(await ContinuationStore.ImportAsync(next, resumed.Current!, returnMap, default, position: returnMap.RespawnPosition),
                "Death-style suspension failed to resume its exact saved route.");
            var imported = resumed.Current!.PrefixClips.Single();
            Check(imported.RequestedEnd == (modeA ? 1.5 : 2) && resumed.Current.Collected.Contains("strawberry:suspend"),
                "Resume did not match the saved respawn point or lost a collectible judgment.");
            if (modeA) Check(JsonFiles.ReadManifest(Path.Combine(source.Directory, "session.json")).Maps.Single().SuccessfulClips.Single().RequestedEnd == 1.5,
                "Resolved cut was not persisted on the original raw-file clock.");
            resumed.Apply(new(GameEventKind.Complete, returnMap, 5.5), 5.5);
            var media = new MediaExporter(config);
            await IntervalSources.BindAsync(next, media, default);
            var output = await media.CompleteAsync(next, resumed.Current, default);
            var pixels = await Pixels(output, $"suspend-{kind}-{modeA}");
            var prefixFrames = modeA ? 60 : 90;
            Check(pixels.Length / 12 == prefixFrames + 60 && (await media.ProbeAsync(output, default)).AudioTracks == 2,
                "Suspension/resume exported failed footage, lost frames or changed the audio tracks.");
            for (int i = 0; i < pixels.Length; i += 12)
                Check(i / 12 < prefixFrames ? pixels[i] > 150 && pixels[i + 1] < 80 : pixels[i + 2] > 150 && pixels[i + 1] < 80,
                    "Suspension/resume retained the gap or reordered source files.");

            var legacy = new SegmentLedger(new RunManifest(), 1, 0.05, modeA, suspendAsDeath: false);
            legacy.Apply(new(GameEventKind.MapStart, entry, 0.5), 0.5);
            legacy.Apply(new(kind, entry, 4), 4);
            Check(legacy.Current!.SuccessfulClips.Single().RequestedEnd == 4,
                "Disabling death-style suspension did not restore direct tail continuation.");

            var alreadyDead = new SegmentLedger(new RunManifest(), 1, 0.05, modeA);
            alreadyDead.Apply(new(GameEventKind.MapStart, entry, 0.5), 0.5);
            alreadyDead.Apply(new(GameEventKind.ManualCheckpoint, entry, 1, Position: new(20, 0, "R")), 1);
            alreadyDead.Apply(new(GameEventKind.Death, entry, 1.2), 1.2);
            alreadyDead.Apply(new(kind, entry, 4), 4);
            Check(modeA ? alreadyDead.Current!.SuccessfulClips.Single().PositionJoin!.DeathTime == 1.2
                        : Math.Abs(alreadyDead.Current!.SuccessfulClips.Single().RequestedEnd - 1.15) < 0.00001,
                "Suspending an already dead player extended the original death boundary.");
        }
    }
}
