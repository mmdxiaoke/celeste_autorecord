using System.Collections.Concurrent;
using CelesteAutoRecord.Core;

internal static partial class Program
{
    private static RecorderConfig ScopeConfig(string name) => new() {
        TimingMode = "Manual",
        OutputDirectory = Path.Combine(testRoot, name), FfmpegPath = config.FfmpegPath, FfprobePath = config.FfprobePath
    };
    private static async Task CaptureScope()
    {
        var scoped = ScopeConfig("capture-scope"); var fake = new FakeObs { Source = fixture };
        await using var service = new RecorderService(() => scoped, () => fake, LaunchTestJob);
        var armed = NoticeTask(service, "armed"); service.Toggle(); await armed.WaitAsync(TimeSpan.FromSeconds(5));
        Check(service.Status.Armed && !service.Status.Recording && fake.Starts == 0 && fake.DirectoryChanges == 0 &&
            !Directory.Exists(scoped.OutputDirectory), "Arming in menus created a recording/project.");
        service.SetLocation(CaptureLocation.LobbyMap);
        service.Submit(new GameEvent(GameEventKind.MapStart, Map("lobby") with { IsLobby = true }, RecordClock.Now));
        await Task.Delay(150);
        Check(!service.Status.Recording && fake.Starts == 0 && !Directory.Exists(scoped.OutputDirectory), "Excluded lobby created a project.");
        var started = NoticeTask(service, "started"); service.SetLocation(CaptureLocation.GameplayMap);
        await started.WaitAsync(TimeSpan.FromSeconds(10));
        var map = Map("scoped-map"); service.Submit(new GameEvent(GameEventKind.MapStart, map, RecordClock.Now));
        await Task.Delay(100);
        service.Submit(new GameEvent(GameEventKind.MapExit, map, RecordClock.Now));
        service.SetLocation(CaptureLocation.OutsideMap);
        await WaitFor(() => fake.Stops == 1 && service.Status.State == "waiting");
        var projects = Directory.GetDirectories(Path.Combine(scoped.OutputDirectory, ".autorecord")).Length;
        await Task.Delay(1200);
        Check(service.Status.Armed && fake.Starts == 1 && projects == 1 &&
            Directory.GetDirectories(Path.Combine(scoped.OutputDirectory, ".autorecord")).Length == 1, "Menu return created extra projects.");
        scoped.RecordMenusAndLobbies = true;
        service.SetLocation(CaptureLocation.OutsideMap);
        await WaitFor(() => fake.Starts == 2 && service.Status.Recording);
        var lobby = Map("opt-in-lobby") with { IsLobby = true };
        service.SetLocation(CaptureLocation.LobbyMap);
        service.Submit(new GameEvent(GameEventKind.MapStart, lobby, RecordClock.Now));
        await Task.Delay(100);
        var optIn = JsonFiles.ReadManifest(Path.Combine(Path.GetDirectoryName(fake.RawFile!)!, "..", "session.json"));
        Check(optIn.Maps.Single().Key == lobby.Key, "Explicit lobby opt-in was ignored.");
        scoped.RecordMenusAndLobbies = false;
        service.SetLocation(CaptureLocation.LobbyMap);
        await WaitFor(() => fake.Stops == 2 && service.Status.State == "waiting");
        Check(fake.CurrentDirectory == "original", "Exclusion did not restore OBS's original directory.");
    }
    private static async Task UserFinish()
    {
        var scoped = ScopeConfig("user-finish"); var fake = new FakeObs { Source = fixture };
        await using var service = new RecorderService(() => scoped, () => fake, LaunchTestJob);
        var notices = new ConcurrentQueue<Notice>(); service.Notification += notices.Enqueue;
        var map = Map("user-ended"); var started = NoticeTask(service, "started");
        service.SetLocation(CaptureLocation.GameplayMap); service.Toggle(); await started.WaitAsync(TimeSpan.FromSeconds(10));
        service.Submit(new GameEvent(GameEventKind.MapStart, map, RecordClock.Now)); await Task.Delay(150);
        var journal = Path.Combine(Path.GetDirectoryName(fake.RawFile!)!, "..", "session.json");
        var completed = NoticeTask(service, "completed_user");
        service.Submit(new GameEvent(GameEventKind.FinishRecording, map, RecordClock.Now));
        service.Submit(new GameEvent(GameEventKind.FinishRecording, map, RecordClock.Now));
        service.Submit(new GameEvent(GameEventKind.Complete, map, RecordClock.Now));
        await completed.WaitAsync(TimeSpan.FromSeconds(30));
        await WaitFor(() => service.Status.PendingJobs == 0);
        var run = JsonFiles.ReadManifest(journal); var ended = run.Maps.Single();
        Check(ended.Completed && ended.UserFinished && ended.SuccessfulClips.Count() == 1 && File.Exists(ended.FinalPath) &&
            ended.FinalPath!.Contains("_user-ended", StringComparison.Ordinal), "User finish lost its live tail or classification.");
        Check(fake.Starts == 1 && fake.Stops == 1 && service.Status.PendingJobs == 0 && service.Status.Armed && !service.Status.Recording,
            "User finish restarted an empty raw recording or queued duplicate jobs.");
        Check(notices.Count(n => n.Key == "ended") == 1 && notices.Count(n => n.Key == "merging") == 1 && !notices.Any(n => n.Error),
            "User finish notification/export duplicated or failed.");
    }
}
