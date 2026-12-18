using CelesteAutoRecord.Core;

internal static partial class Program
{
    private static async Task ClearMaterials()
    {
        static void AttachProof(MapRecording map) {
            var visits = map.SuccessfulClips.GroupBy(c => c.SourceRunId!).Select(g =>
                new SourceContribution(g.Key, 1, 0, 0, 1, 60)).ToList();
            map.SourceAudit = new(SourceAudit.Signature(map), MediaFileStamp.Read(map.FinalPath!), visits);
        }
        (RecorderConfig Config, RunManifest Run, MapRecording Map, string Job, string Raw, string Final) Fixture(string state = "completed", RecorderConfig? shared = null)
        {
            var options = shared ?? new RecorderConfig { TimingMode = "Manual", OutputDirectory = Path.Combine(testRoot, "cleanup-" + Guid.NewGuid().ToString("N")),
                FfmpegPath = config.FfmpegPath, FfprobePath = config.FfprobePath };
            var run = new RunManifest { OutputDirectory = options.OutputDirectory, RecordingStopped = true, RawFiles = ["0.mkv"] };
            run.Directory = IntervalSources.RunDirectory(run.OutputDirectory, run.Id);
            Directory.CreateDirectory(Path.Combine(run.Directory, "raw")); var raw = Path.Combine(run.Directory, "raw", "0.mkv"); File.Copy(fixture, raw);
            var ledger = new SegmentLedger(run); Apply(ledger, GameEventKind.MapStart, 0); Apply(ledger, GameEventKind.Complete, 1);
            var map = ledger.Current!; var final = Path.Combine(run.OutputDirectory, "Completed", map.Id + ".mkv");
            Directory.CreateDirectory(Path.GetDirectoryName(final)!); File.Copy(fixture, final); map.FinalPath = final;
            AttachProof(map);
            JsonFiles.Save(Path.Combine(run.Directory, "session.json"), run);
            var job = BackgroundProcessing.Prepare(run, map, options);
            JsonFiles.Save(BackgroundProcessing.StatusPath(job), new ProcessingStatus { State = state, FinalPath = final, FinalFile = MediaFileStamp.Read(final) });
            return (options, run, map, job, raw, final);
        }
        async Task Retained(RecorderConfig options, string raw)
        {
            var result = await MaterialCleanup.ClearAsync(options);
            Check(result.Files == 0 && result.RetainedRuns == 1 && File.Exists(raw), "Unverified material was deleted instead of retained.");
        }
        async Task Blocked(RecorderConfig options, string raw, string reason)
        {
            var blocked = false;
            try { await MaterialCleanup.ClearAsync(options); }
            catch (CleanupBlockedException ex) { blocked = ex.Reason == reason; }
            catch (InvalidDataException) { blocked = reason == "unsafe"; }
            Check(blocked && File.Exists(raw), "Material cleanup did not reject " + reason + " before deleting sources.");
        }
        foreach (var state in new[] { "failed", "pending", "cutting" }) {
            var f = Fixture(state); await Retained(f.Config, f.Raw);
        }
        var locked = Fixture();
        using (var held = new FileStream(Path.Combine(locked.Run.OutputDirectory, ".autorecord", "processing.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            await Blocked(locked.Config, locked.Raw, "busy");
        using (var held = new FileStream(Path.Combine(Path.GetDirectoryName(locked.Job)!, "worker.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            await Blocked(locked.Config, locked.Raw, "busy");
        var unfinished = Fixture();
        unfinished.Run.Maps.Add(new MapRecording { Key = "unfinished", Sid = "other" });
        JsonFiles.Save(Path.Combine(unfinished.Run.Directory, "session.json"), unfinished.Run);
        await Retained(unfinished.Config, unfinished.Raw);
        var invalid = Fixture(); invalid.Run.RawFiles = ["../../outside.mkv"];
        JsonFiles.Save(Path.Combine(invalid.Run.Directory, "session.json"), invalid.Run);
        await Blocked(invalid.Config, invalid.Raw, "unsafe");
        var changed = Fixture(); File.AppendAllText(changed.Final, "modified");
        await Retained(changed.Config, changed.Raw);
        var missing = Fixture(); File.Delete(missing.Final); await Retained(missing.Config, missing.Raw);
        var legacy = Fixture(); legacy.Map.SourceAudit = null;
        SaveRecoveryRun(legacy.Run); await Retained(legacy.Config, legacy.Raw);
        var altered = Fixture(); altered.Map.Attempts.Single().Clip!.RequestedEnd += 1;
        SaveRecoveryRun(altered.Run); await Retained(altered.Config, altered.Raw);
        var mixed = Fixture();
        var mixedFailed = Fixture("failed", mixed.Config);
        var mixedPending = Fixture("pending", mixed.Config);
        var mixedMissing = Fixture("completed", mixed.Config); File.Delete(mixedMissing.Final);
        var partial = await MaterialCleanup.ClearAsync(mixed.Config);
        Check(partial.Files == 1 && partial.RetainedRuns == 3 && !File.Exists(mixed.Raw) &&
            File.Exists(mixedFailed.Raw) && File.Exists(mixedPending.Raw) && File.Exists(mixedMissing.Raw),
            "An unrelated failed/pending/missing-output job blocked verified source cleanup or lost protected materials.");
        var published = Fixture("failed"); published.Run.HadError = true;
        IntervalSources.CleanupVerified(published.Run, published.Map, false);
        Check(File.Exists(published.Raw) && (await MaterialCleanup.ClearAsync(published.Config)).Files == 1 && !File.Exists(published.Raw) &&
            BackgroundProcessing.ReadStatus(published.Job)?.State == "completed",
            "A verified publication with a stale failed status could not be cleaned/reconciled.");
        var shared = Fixture(); var borrower = Fixture("pending", shared.Config);
        borrower.Map.Completed = false; borrower.Map.FinalPath = null; borrower.Map.RouteId = Guid.NewGuid().ToString("N");
        borrower.Map.PrefixClips = shared.Map.SuccessfulClips.ToList(); borrower.Map.Attempts.Clear();
        JsonFiles.Save(Path.Combine(borrower.Run.Directory, "session.json"), borrower.Run);
        IntervalSources.CleanupVerified(shared.Run, shared.Map, true);
        Check(File.Exists(shared.Raw), "Automatic cleanup deleted originals referenced by another unfinished route.");
        var protectedResult = await MaterialCleanup.ClearAsync(shared.Config);
        Check(protectedResult.Files == 0 && protectedResult.RetainedRuns == 2 && File.Exists(shared.Raw) && File.Exists(borrower.Raw),
            "Manual cleanup deleted shared sources still needed by an unfinished route.");
        borrower.Map.Completed = true; borrower.Map.FinalPath = borrower.Final;
        SaveRecoveryRun(borrower.Run);
        Check((await MaterialCleanup.ClearAsync(shared.Config)).Files == 0 && File.Exists(shared.Raw) && File.Exists(borrower.Raw),
            "A prefix-only final released the source recordings.");
        borrower.Map.Attempts.Add(new Attempt { Clip = new SavedClip { SourceRunId = borrower.Run.Id, RequestedEnd = 1 } });
        AttachProof(borrower.Map);
        JsonFiles.Save(Path.Combine(borrower.Run.Directory, "session.json"), borrower.Run);
        JsonFiles.Save(BackgroundProcessing.StatusPath(borrower.Job), new ProcessingStatus { State = "completed", FinalPath = borrower.Final, FinalFile = MediaFileStamp.Read(borrower.Final) });
        Check((await MaterialCleanup.ClearAsync(shared.Config)).Files == 2 && !File.Exists(shared.Raw) && !File.Exists(borrower.Raw),
            "Verified completion of the borrowing route did not release shared originals.");
        var success = Fixture();
        var clips = Path.Combine(success.Run.Directory, "clips"); Directory.CreateDirectory(clips); File.WriteAllText(Path.Combine(clips, "old.mkv"), "snapshot");
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(success.Job)!, "verified.mkv"), "intermediate");
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(success.Job)!, "graph_test.txt"), "graph");
        var cache = Path.Combine(success.Run.Directory, "merge", success.Map.Id, "checkpoints"); Directory.CreateDirectory(cache);
        File.WriteAllText(Path.Combine(cache, "encoded_test.mkv"), "retry cache");
        File.WriteAllText(Path.Combine(cache, "detection.json"), "{}");
        var hash = System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(success.Final));
        var result = await MaterialCleanup.ClearAsync(success.Config);
        Check(result.Files == 5 && !File.Exists(success.Raw) && Directory.GetFiles(clips).Length == 0 &&
            !File.Exists(Path.Combine(cache, "encoded_test.mkv")) && File.Exists(Path.Combine(cache, "detection.json")) &&
            File.Exists(success.Job) && File.Exists(BackgroundProcessing.StatusPath(success.Job)) && File.Exists(Path.Combine(success.Run.Directory, "session.json")) &&
            hash.SequenceEqual(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(success.Final))),
            "Cleanup lost a completed video/manifest/status or left source/intermediate materials behind.");
        Check((await MaterialCleanup.ClearAsync(success.Config)).Files == 0, "Repeated cleanup was not idempotent.");
        var resumed = Fixture();
        resumed.Map.Completed = false; resumed.Map.Suspended = resumed.Map.Exited = true; resumed.Map.FinalPath = null;
        JsonFiles.Save(Path.Combine(resumed.Run.Directory, "session.json"), resumed.Run); File.Delete(resumed.Job);
        var finalRun = new RunManifest { OutputDirectory = resumed.Config.OutputDirectory, RecordingStopped = true };
        finalRun.Directory = IntervalSources.RunDirectory(finalRun.OutputDirectory, finalRun.Id); Directory.CreateDirectory(finalRun.Directory);
        var finalMap = new MapRecording { Sid = resumed.Map.Sid, RouteId = resumed.Map.RouteId, SaveSlot = resumed.Map.SaveSlot,
            Completed = true, PrefixClips = resumed.Map.SuccessfulClips.ToList(), FinalPath = Path.Combine(finalRun.OutputDirectory, "Completed", "resumed.mkv") };
        File.Copy(fixture, finalMap.FinalPath); finalRun.Maps.Add(finalMap);
        finalMap.Attempts.Add(new Attempt { Clip = new SavedClip { SourceRunId = finalRun.Id, RequestedEnd = 1 } });
        AttachProof(finalMap);
        JsonFiles.Save(Path.Combine(finalRun.Directory, "session.json"), finalRun);
        var finalJob = BackgroundProcessing.Prepare(finalRun, finalMap, resumed.Config);
        JsonFiles.Save(BackgroundProcessing.StatusPath(finalJob), new ProcessingStatus { State = "completed", FinalPath = finalMap.FinalPath, FinalFile = MediaFileStamp.Read(finalMap.FinalPath) });
        Check((await MaterialCleanup.ClearAsync(resumed.Config)).Files == 1 && !File.Exists(resumed.Raw) && File.Exists(finalMap.FinalPath),
            "Verified continuation coverage did not release its earlier source materials.");
        Check(JsonFiles.ReadManifest(Path.Combine(resumed.Run.Directory, "session.json")).Maps.Single().ExportedTo?.RunId == finalRun.Id,
            "Cleaning an old continuation failed to persist its final video reference.");
    }

    private static async Task RetryCleanup()
    {
        var options = new RecorderConfig { TimingMode = "Manual", OutputDirectory = Path.Combine(testRoot, "retry-cleanup"), FfmpegPath = config.FfmpegPath,
            FfprobePath = config.FfprobePath, CleanRawAfterExport = true };
        var run = new RunManifest { OutputDirectory = options.OutputDirectory, RecordingStopped = true, RawFiles = ["0.mkv"] };
        run.Directory = IntervalSources.RunDirectory(run.OutputDirectory, run.Id);
        Directory.CreateDirectory(Path.Combine(run.Directory, "raw"));
        var raw = Path.Combine(run.Directory, "raw", "0.mkv"); File.Copy(fixture, raw);
        var ledger = new SegmentLedger(run); Apply(ledger, GameEventKind.MapStart, 0.5); Apply(ledger, GameEventKind.Complete, 2);
        JsonFiles.Save(Path.Combine(run.Directory, "session.json"), run);
        var jobPath = BackgroundProcessing.Prepare(run, ledger.Current!, options);
        var job = System.Text.Json.JsonSerializer.Deserialize<ProcessingJob>(File.ReadAllText(jobPath), JsonFiles.Options)!;
        job.Media.FfmpegPath = Path.Combine(testRoot, "missing-for-first-attempt.exe"); JsonFiles.Save(jobPath, job);
        Check(await BackgroundProcessing.RunAsync(jobPath) == 1 && File.Exists(raw) && JsonFiles.ReadManifest(Path.Combine(run.Directory, "session.json")).HadError,
            "Failure did not preserve its originals and historical error marker.");
        job.Media.FfmpegPath = config.FfmpegPath; JsonFiles.Save(jobPath, job);
        Check(await BackgroundProcessing.RunAsync(jobPath) == 0 && !File.Exists(raw), "A historical error still blocked cleanup after a successful retry.");
        var result = JsonFiles.ReadManifest(Path.Combine(run.Directory, "session.json"));
        var completed = result.Maps.Single(); var stamp = MediaFileStamp.Read(completed.FinalPath!);
        Check(result.HadError && completed.ExportedTo is { } proof && proof.File == stamp && BackgroundProcessing.ReadStatus(jobPath)?.State == "completed",
            "Successful retry lost error history or did not record verified completion.");
        Check(await BackgroundProcessing.RunAsync(jobPath) == 0 && stamp.Matches(completed.FinalPath!),
            "Repeated processing tried to regenerate a verified video after deleting its originals.");
        await Recovery.RecoverAsync(Path.Combine(run.Directory, "session.json"), options, false, _ => { });
        Check(stamp.Matches(completed.FinalPath!), "Recovery tried to rebuild an already verified final from deleted sources.");
    }
}
