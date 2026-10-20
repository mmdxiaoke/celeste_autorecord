using System.Text.Json;
using CelesteAutoRecord.Core;

internal static partial class Program
{
    private static Task Boundaries()
    {
        var ledger = new SegmentLedger(new RunManifest(), 1, 0.05, suspendAsDeath: false);
        Apply(ledger, GameEventKind.MapStart, 0);
        Apply(ledger, GameEventKind.Checkpoint, 10, "B");
        Check(ledger.Current!.Attempts[0].Clip!.RequestedEnd == 10, "Baseline was not journaled.");
        Check(Apply(ledger, GameEventKind.Advance, 10.9, "B") == null, "Post-roll ended early.");
        Check(Apply(ledger, GameEventKind.Advance, 11.1, "B")!.End == 11, "A full safe second was not retained.");
        Apply(ledger, GameEventKind.Checkpoint, 12, "C");
        Apply(ledger, GameEventKind.Death, 12.4, "C");
        Check(Math.Abs(ledger.Current.Attempts[0].Clip!.RequestedEnd - 12.35) < 0.00001, "Death guard failed.");
        Check(Apply(ledger, GameEventKind.Advance, 13.1, "C") == null, "Dead timer extended footage.");
        Apply(ledger, GameEventKind.Respawn, 14, "C");
        ledger.Apply(new GameEvent(GameEventKind.Collectible, Map(spawn: "C"), 15, "strawberry:1"), 15);
        Apply(ledger, GameEventKind.Death, 15.02, "C");
        Check(Math.Abs(ledger.Current.Attempts.Last().Clip!.RequestedEnd - 14.97) < 0.00001, "Same-frame pickup/death retained black frames.");
        Apply(ledger, GameEventKind.Respawn, 16, "C");
        Check(!ledger.Current.Partial, "Collectible changed expected spawn.");
        ledger.Apply(new GameEvent(GameEventKind.Collectible, Map(spawn: "C"), 17, "strawberry:1"), 17);
        Check(ledger.Current.Attempts.Last().Clip == null, "Duplicate collection saved twice.");
        Apply(ledger, GameEventKind.Checkpoint, 18, "D");
        Apply(ledger, GameEventKind.Checkpoint, 18.5, "E");
        Apply(ledger, GameEventKind.Advance, 19.5, "E");
        Check(ledger.Current.Attempts.Last().Clip!.RequestedEnd == 19.5, "Consecutive points did not coalesce.");
        Apply(ledger, GameEventKind.Suspend, 20, "E");
        Check(ledger.Current.Suspended && ledger.Current.ResumeSpawn == "E" && ledger.Current.Attempts.Last().Clip!.RequestedEnd == 20, "Suspension tail lost.");
        Check(ledger.Current.SuccessfulClips.All(c => c.SourceRunId == ledger.Run.Id && c.Path == null), "Journal exported checkpoint files.");
        return Task.CompletedTask;
    }
    private static RunManifest ContinuedRun(string? source = null)
    {
        var run = new RunManifest { OutputDirectory = config.OutputDirectory, RecordingStopped = true };
        run.Directory = IntervalSources.RunDirectory(run.OutputDirectory, run.Id);
        Directory.CreateDirectory(Path.Combine(run.Directory, "raw"));
        File.Copy(source ?? fixture, Path.Combine(run.Directory, "raw", "0.mkv"));
        run.RawFiles = ["0.mkv"];
        return run;
    }
    private static void Publish(RunManifest run, MapRecording map)
    {
        JsonFiles.Save(Path.Combine(run.Directory, "session.json"), run);
        ContinuationStore.Publish(run, map);
    }
    private static async Task Continuations()
    {
        var route = Guid.NewGuid().ToString("N");
        var map1 = Map() with { RouteId = route, SaveSlot = 3 };
        var first = ContinuedRun(); var l1 = new SegmentLedger(first, 1, suspendAsDeath: false);
        l1.Apply(new GameEvent(GameEventKind.MapStart, map1, 0.5), 0.5);
        l1.Apply(new GameEvent(GameEventKind.Collectible, map1, 1.5, "strawberry:A"), 1.5);
        l1.Apply(new GameEvent(GameEventKind.Suspend, map1, 2), 2);
        first.HadError = true; // A recovered earlier visit must not permanently block source cleanup.
        Publish(first, l1.Current!);
        var second = ContinuedRun(); var l2 = new SegmentLedger(second, 1, suspendAsDeath: false);
        var map2 = map1 with { Key = "visit2", Resuming = true, Partial = true };
        l2.Apply(new GameEvent(GameEventKind.MapStart, map2, 4), 4);
        Check(await ContinuationStore.ImportAsync(second, l2.Current!, map2, default), "First visit not restored.");
        l2.Apply(new GameEvent(GameEventKind.Suspend, map2, 5), 5);
        Publish(second, l2.Current!);
        foreach (var mismatch in new[] { map2 with { SaveSlot = 4 }, map2 with { Sid = "other" }, map2 with { Spawn = "other" } }) {
            bool rejected = false;
            try { await ContinuationStore.ImportAsync(second, new MapRecording(), mismatch, default); } catch (InvalidDataException) { rejected = true; }
            Check(rejected, "Unrelated save accepted.");
        }
        var third = ContinuedRun(); var l3 = new SegmentLedger(third, 1);
        var map3 = map2 with { Key = "visit3" };
        l3.Apply(new GameEvent(GameEventKind.MapStart, map3, 4.5), 4.5);
        Check(await ContinuationStore.ImportAsync(third, l3.Current!, map3, default), "Second visit not restored.");
        l3.Apply(new GameEvent(GameEventKind.Complete, map3, 5.5), 5.5);
        Check(l3.Current!.PrefixClips.Count == 2 && !l3.Current.Partial && l3.Current.Collected.Contains("strawberry:A"), "Continuation metadata lost.");
        Check(!Directory.Exists(Path.Combine(third.Directory, "continued")) && !Directory.Exists(Path.Combine(first.Directory, "clips")), "Resume copied/exported footage.");
        var media = new MediaExporter(config);
        await IntervalSources.BindAsync(third, media, default);
        var output = await media.CompleteAsync(third, l3.Current, default);
        Check(Math.Abs((await media.ProbeAsync(output, default)).VideoDuration - 3.5) < 0.05, "Continuation duration wrong.");
        var rgb = await Pixels(output, "continued");
        Check(rgb.Length / 12 == 210, "Lost or duplicated continuation frames.");
        for (int i = 0; i < rgb.Length; i += 12) Check(i / 12 < 90 ? rgb[i] > 150 && rgb[i+1] < 80 : rgb[i+2] > 150 && rgb[i+1] < 80, "Continuation colors/order wrong.");
        l3.Current.FinalPath = output; Publish(third, l3.Current);
        IntervalSources.CleanupVerified(third, l3.Current, true);
        Check(new[] { first, second, third }.All(r => IntervalSources.RawPaths(r).All(p => !File.Exists(p))), "Verified continuation did not clean all owned sources.");
        Check(new[] { first, second, third }.All(r => JsonFiles.ReadManifest(Path.Combine(r.Directory, "session.json")).Maps.Single().ExportedTo?.RunId == third.Id),
            "Continuation completion was not propagated to all earlier visits.");
    }
    private static async Task<byte[]> Pixels(string output, string name)
    {
        var path = Path.Combine(testRoot, name + ".rgb");
        await MediaExporter.ProcessAsync(config.FfmpegPath, ["-v", "error", "-i", output, "-vf", "scale=2:2", "-pix_fmt", "rgb24", "-fps_mode", "passthrough", "-f", "rawvideo", path], default);
        return File.ReadAllBytes(path);
    }
    private static async Task VisibleMedia()
    {
        var source = Path.Combine(testRoot, "visible.mkv");
        await MediaExporter.ProcessAsync(config.FfmpegPath, ["-v", "error", "-f", "lavfi", "-i", "color=red:s=160x90:r=60:d=1", "-f", "lavfi", "-i", "color=black:s=160x90:r=60:d=1", "-f", "lavfi", "-i", "color=blue:s=160x90:r=60:d=1", "-f", "lavfi", "-i", "color=green:s=160x90:r=60:d=1", "-filter_complex", "[0:v][1:v][2:v][3:v]concat=n=4:v=1:a=0[v]", "-map", "[v]", "-c:v", "libx264", "-threads", "2", source], default);
        var run = ContinuedRun(source); var ledger = new SegmentLedger(run, 1, 0.05);
        Apply(ledger, GameEventKind.MapStart, 0); Apply(ledger, GameEventKind.Checkpoint, 0.5, "B");
        Apply(ledger, GameEventKind.Death, 1, "B"); Apply(ledger, GameEventKind.Respawn, 2.12, "B");
        Apply(ledger, GameEventKind.Complete, 3, "B");
        var media = new MediaExporter(config); await IntervalSources.BindAsync(run, media, default);
        var output = await media.CompleteAsync(run, ledger.Current!, default);
        var rgb = await Pixels(output, "visible");
        Check(rgb.Length / 12 is >= 109 and <= 111, "Respawn/death buffers trimmed an unexpected amount.");
        for (int i=0;i<rgb.Length;i+=12) Check((rgb[i]>150 || rgb[i+2]>150) && rgb[i+1]<80, "Black or failed frame entered completion.");
    }
    private static async Task JournalServiceFlow()
    {
        var fake = new FakeObs { Source = fixture };
        await using var service = new RecorderService(() => config, () => fake, LaunchTestJob);
        var failures = new List<string>(); service.Notification += n => { if(n.Error) lock(failures) failures.Add(n.Detail); };
        var started = NoticeTask(service,"started"); service.Toggle(Map()); await started.WaitAsync(TimeSpan.FromSeconds(10));
        var raw = fake.RawFile!; var journal = Path.Combine(Path.GetDirectoryName(raw)!,"..","session.json");
        var saved = NoticeTask(service,"saved"); var now = RecordClock.Now;
        service.Submit(new GameEvent(GameEventKind.Checkpoint,Map(spawn:"B"),now+0.3)); await saved.WaitAsync(TimeSpan.FromSeconds(5));
        service.Submit(new GameEvent(GameEventKind.Checkpoint,Map(spawn:"C"),now+0.5));
        await Task.Delay(100);
        var during = JsonFiles.ReadManifest(journal);
        Check(fake.Splits==0 && fake.Starts==1 && fake.Stops==0 && service.Status.PendingJobs==0, "Gameplay split or exported video.");
        Check(!Directory.Exists(Path.Combine(during.Directory,"clips")) && during.Maps[0].SuccessfulClips.Count()==1 && during.Maps[0].SuccessfulClips.All(c=>c.Path==null), "Checkpoint rendered a snapshot.");
        var complete = NoticeTask(service,"completed_partial"); service.Submit(new GameEvent(GameEventKind.Complete,Map(spawn:"C"),now+0.8));
        await complete.WaitAsync(TimeSpan.FromSeconds(30)); await service.StopAndWaitAsync();
        var after = JsonFiles.ReadManifest(journal);
        Check(File.Exists(after.Maps[0].FinalPath) && !File.Exists(raw) && after.Maps[0].SuccessfulClips.Single().Sources.Count==1, "Completion or cleanup failed.");
        Check(fake.Splits==0 && fake.CurrentDirectory=="original", "OBS splitting/settings restoration failed.");
        lock(failures) Check(failures.Count==0,string.Join("; ",failures));
    }
    private static async Task WaitFor(Func<bool> ready)
    {
        for(int i=0;i<200;i++) { if(ready()) return; await Task.Delay(50); }
        throw new TimeoutException("Service readiness timed out.");
    }
    private static async Task ServiceContinuation()
    {
        var fake = new FakeObs { Source=fixture };
        await using var service = new RecorderService(()=>config,()=>fake,LaunchTestJob);
        service.SetLocation(CaptureLocation.GameplayMap);
        var started = NoticeTask(service,"started"); service.Toggle(); await started.WaitAsync(TimeSpan.FromSeconds(10));
        var map = Map("first") with { RouteId=Guid.NewGuid().ToString("N"), SaveSlot=5 };
        service.Submit(new GameEvent(GameEventKind.MapStart,map,RecordClock.Now)); await Task.Delay(70);
        service.Submit(new GameEvent(GameEventKind.ManualCheckpoint,map,RecordClock.Now)); await Task.Delay(80);
        service.Submit(new GameEvent(GameEventKind.Suspend,map,RecordClock.Now));
        await WaitFor(()=>fake.Stops>=1 && !service.Status.Recording);
        Check(fake.Starts==1,"Default policy started an empty project after suspension.");
        Check(service.Status.PendingJobs==0 && File.Exists(fake.Recordings[0]),"Suspend exported/deleted raw.");
        var entry = map with { Key="second", Resuming=true, Partial=true };
        var resumed = NoticeTask(service,"resumed"); service.Submit(new GameEvent(GameEventKind.MapStart,entry,RecordClock.Now)); await resumed.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(150); var complete=NoticeTask(service,"completed"); service.Submit(new GameEvent(GameEventKind.Complete,entry,RecordClock.Now));
        await complete.WaitAsync(TimeSpan.FromSeconds(30)); await service.StopAndWaitAsync();
        var run=JsonFiles.ReadManifest(Path.Combine(Path.GetDirectoryName(fake.Recordings[1])!,"..","session.json"));
        Check(run.Maps.Single().PrefixClips.Count==1 && !run.Maps[0].Partial && File.Exists(run.Maps[0].FinalPath),"Service omitted earlier visit.");
        Check(fake.Splits==0 && !File.Exists(fake.Recordings[0]) && !File.Exists(fake.Recordings[1]),"Continuation source cleanup failed.");
    }
    private static async Task StartWhileDead()
    {
        var fake = new FakeObs { Source=fixture };
        await using var service = new RecorderService(()=>config,()=>fake,LaunchTestJob);
        service.SetLocation(CaptureLocation.GameplayMap);
        var started=NoticeTask(service,"started"); service.Toggle(); await started.WaitAsync(TimeSpan.FromSeconds(10));
        var raw=fake.RawFile!; service.Submit(new GameEvent(GameEventKind.Respawn,Map(),RecordClock.Now)); await Task.Delay(150);
        var complete=NoticeTask(service,"completed_partial"); service.Submit(new GameEvent(GameEventKind.Complete,Map(),RecordClock.Now));
        await complete.WaitAsync(TimeSpan.FromSeconds(30)); await service.StopAndWaitAsync();
        Check(JsonFiles.ReadManifest(Path.Combine(Path.GetDirectoryName(raw)!,"..","session.json")).Maps.Single().Partial,"Activation while dead was mislabeled.");
    }
    private static Task PortableSetup()
    {
        var directory=Path.Combine(testRoot,"portable"); Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory,"ffmpeg.exe"),""); File.WriteAllText(Path.Combine(directory,"ffprobe.exe"),"");
        var path=Path.Combine(directory,"settings.json"); JsonFiles.Save(path,new RecorderConfig { FfmpegPath=@"Z:\old-machine\ffmpeg.exe", FfprobePath=@"Z:\old-machine\ffprobe.exe" });
        var migrated=RecorderConfig.Load(path,directory);
        Check(migrated.FfmpegPath==Path.Combine(directory,"ffmpeg.exe") && Path.IsPathFullyQualified(migrated.OutputDirectory),"Machine-specific tool paths were not repaired.");
        var obs=Path.Combine(directory,"obs.json"); File.WriteAllText(obs,"{\"server_enabled\":true,\"server_port\":4466,\"auth_required\":true,\"server_password\":\"fixture-password\"}");
        Check(ObsDiscovery.TryImport(migrated,[obs]) && migrated.ObsPort==4466 && migrated.ObsPassword=="fixture-password","OBS discovery failed.");
        File.WriteAllText(obs,"{\"server_enabled\":false}"); Check(!ObsDiscovery.TryImport(migrated,[obs]),"Disabled server imported.");
        Check(!Enum.GetNames<GameEventKind>().Contains("Manual"),"Manual feature still exposed.");
        return Task.CompletedTask;
    }
    private static async Task SafeCleanup()
    {
        var source=ContinuedRun(); var ledger=new SegmentLedger(source, suspendAsDeath: false);
        Apply(ledger,GameEventKind.MapStart,0); Apply(ledger,GameEventKind.Suspend,1);
        var other=new MapRecording { Key="unrelated", Sid="unrelated", Attempts=[new Attempt { Clip=new SavedClip { Start=2, RequestedEnd=3, SourceRunId=source.Id } }] }; source.Maps.Add(other); Publish(source,ledger.Current!);
        var final=ContinuedRun(); Directory.CreateDirectory(Path.Combine(final.OutputDirectory,"Completed"));
        var safeFinal=Path.Combine(final.OutputDirectory,"Completed",final.Id+".mkv"); File.Copy(fixture,safeFinal);
        var map=new MapRecording { Completed=true, PrefixClips=ledger.Current!.SuccessfulClips.ToList(), Sid=ledger.Current.Sid, FinalPath=safeFinal }; final.Maps.Add(map);
        IntervalSources.CleanupVerified(final,map,true);
        Check(File.Exists(IntervalSources.RawPaths(source)[0]),"Cleanup deleted a raw file used by an unrelated map.");
        var bad=ContinuedRun(); var badLedger=new SegmentLedger(bad); Apply(badLedger,GameEventKind.MapStart,0); Apply(badLedger,GameEventKind.Complete,20);
        bool rejected=false; try { await IntervalSources.BindAsync(bad,new MediaExporter(config),default); } catch(InvalidDataException) { rejected=true; }
        Check(rejected && File.Exists(IntervalSources.RawPaths(bad)[0]) && badLedger.Current!.FinalPath==null,"Failed export deleted raw.");
    }
    private static async Task JournalRecovery()
    {
        var run=ContinuedRun(); var ledger=new SegmentLedger(run); Apply(ledger,GameEventKind.MapStart,0.5); Apply(ledger,GameEventKind.Complete,2);
        var path=Path.Combine(run.Directory,"session.json"); JsonFiles.Save(path,run);
        await Recovery.RecoverAsync(path,config,false,_=>{}); var first=JsonFiles.ReadManifest(path).Maps.Single().FinalPath;
        await Recovery.RecoverAsync(path,config,false,_=>{});
        Check(first!=null && File.Exists(first) && JsonFiles.ReadManifest(path).Maps.Single().FinalPath==first && File.Exists(IntervalSources.RawPaths(run)[0]),"Recovery was not idempotent/source preserving.");
    }
    private static async Task DirectRawMedia()
    {
        var run=ContinuedRun();
        File.Copy(Path.Combine(testRoot,"media","raw","0.mkv"),Path.Combine(run.Directory,"raw","0.mkv"),true);
        File.Copy(Path.Combine(testRoot,"media","raw","1.mkv"),Path.Combine(run.Directory,"raw","1.mkv"));
        run.RawFiles=["0.mkv","1.mkv"];
        var ledger=new SegmentLedger(run); Apply(ledger,GameEventKind.MapStart,2); Apply(ledger,GameEventKind.Complete,4.5);
        var media=new MediaExporter(config); await IntervalSources.BindAsync(run,media,default);
        Check(ledger.Current!.SuccessfulClips.Single().Sources.Count==2,"A cross-file interval was not bound to both raw files.");
        var mp4Run=ContinuedRun(); Directory.CreateDirectory(Path.Combine(mp4Run.Directory,"raw","nested"));
        var mp4=Path.Combine(mp4Run.Directory,"raw","nested","source.mp4");
        await MediaExporter.ProcessAsync(config.FfmpegPath,["-v","error","-i",fixture,"-map","0","-c","copy",mp4],default);
        File.Delete(Path.Combine(mp4Run.Directory,"raw","0.mkv")); mp4Run.RawFiles=IntervalSources.FindRawFiles(mp4Run);
        Check(mp4Run.RawFiles.Single()==Path.Combine("nested","source.mp4"),"Nested OBS filenames were lost.");
        var second=new SegmentLedger(mp4Run); Apply(second,GameEventKind.MapStart,4.5); Apply(second,GameEventKind.Complete,5.5);
        second.Current!.PrefixClips=ledger.Current.SuccessfulClips.ToList();
        await IntervalSources.BindAsync(mp4Run,media,default);
        var final=await media.CompleteAsync(mp4Run,second.Current,default);
        var rgb=await Pixels(final,"mixed-containers"); Check(rgb.Length/12==210,"Mixed-container direct export lost frames.");
        Check((await media.ProbeAsync(final,default)).AudioTracks==2,"Mixed-container export lost audio tracks.");
        for(int i=0;i<rgb.Length;i+=12) Check(i/12<30?rgb[i]>150:i/12<120?rgb[i+1]>80 && rgb[i]<80:rgb[i+2]>150,"Mixed-container order/seek was wrong.");
        var manyRun=ContinuedRun(); var many=new MapRecording { Name="Many raw intervals", Completed=true };
        manyRun.RawFiles=IntervalSources.FindRawFiles(manyRun);
        File.Copy(mp4,Path.Combine(manyRun.Directory,"raw","0.mp4"));
        Check(IntervalSources.FindRawFiles(manyRun).SequenceEqual(new[]{"0.mkv"}),"Auto-remux duplicate entered the raw time axis.");
        manyRun.Maps.Add(many);
        for(int i=0;i<65;i++) many.Attempts.Add(new Attempt { Clip=new SavedClip { SourceRunId=manyRun.Id, Start=0, RequestedEnd=0.1, Revision=1 } });
        await IntervalSources.BindAsync(manyRun,media,default);
        var manyOutput=await media.CompleteAsync(manyRun,many,default);
        Check(Math.Abs((await media.ProbeAsync(manyOutput,default)).VideoDuration-6.5)<0.05,"Many-input batches added gaps/lost frames.");
        Check((await Pixels(manyOutput,"many-single-encode")).Length/12==390,"Stream-copy batch joining duplicated or lost video frames.");
        Check((await media.ProbeAsync(manyOutput,default)).AudioTracks==2,"Stream-copy batch joining lost audio tracks.");
        var duration=await MediaExporter.ProcessAsync(config.FfprobePath,["-v","error","-show_entries","format=duration","-of","default=nw=1:nk=1",manyOutput],default);
        Check(Math.Abs(double.Parse(duration,System.Globalization.CultureInfo.InvariantCulture)-6.5)<0.06,"Batch joining accumulated AAC padding or audio gaps.");
    }
}
