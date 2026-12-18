using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using Celeste;
using Celeste.Mod;
using Celeste.Mod.Meta;
using CelesteAutoRecord.Core;
using CelesteAutoRecord.Mod;
using Microsoft.Xna.Framework;
using Monocle;

internal static partial class Program
{
    private static void TestCompletionEnding(string evidence, string package)
    {
        var tail = new CompletionTail(10, 1, true);
        Check(tail.ReadyAt(20) == null, "A scene/loading delay replaced actual artwork rendering.");
        tail.PictureRendered(20, false); tail.PictureRendered(21, true);
        Check(tail.ReadyAt(30) == null, "Completion stopped without a second rendered frame.");
        tail.PictureRendered(21.99, true); Check(tail.ReadyAt(30) == null, "Artwork buffer was shorter than one second.");
        tail.PictureRendered(22, true); Check(tail.ReadyAt(22) == 22, "The one-second artwork buffer did not end.");
        Check(tail.FinishEarly(23) == 22, "Leaving the card included later menu footage.");
        var noPicture = new CompletionTail(10, 1, false);
        Check(noPicture.ReadyAt(10.999) == null && noPicture.ReadyAt(30) == 11, "No-artwork buffer did not use the actual completion time.");
        var zero = new CompletionTail(10, 0, true);
        zero.PictureRendered(11, true); Check(zero.ReadyAt(11) == null, "A zero buffer stopped before any frame could be presented.");
        zero.PictureRendered(11.01, true); Check(zero.ReadyAt(11.01) == 11.01, "Zero buffer did not stop after presentation.");
        var areas = AreaData.Areas; var save = SaveData.Instance; var xml = GFX.CompleteScreensXml;
        try { ExerciseCompletionEnding(evidence, package).GetAwaiter().GetResult(); }
        finally { AreaData.Areas = areas; SaveData.Instance = save; GFX.CompleteScreensXml = xml; }
    }

    private static async Task ExerciseCompletionEnding(string evidence, string package)
    {
        Scene NativeScene(Type type)
        {
            var source = new Scene();
            var scene = (Scene)RuntimeHelpers.GetUninitializedObject(type);
            foreach (var field in typeof(Scene).GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                field.SetValue(scene, field.GetValue(source));
            return scene;
        }
        void Set(object target, string name, object value) => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.SetValue(target, value);
        var map = (MapData)RuntimeHelpers.GetUninitializedObject(typeof(MapData));
        var room = (LevelData)RuntimeHelpers.GetUninitializedObject(typeof(LevelData)); room.Name = "A"; room.Entities = []; room.Triggers = []; map.Levels = [room];
        var area = new AreaData { ID = 0, SID = "fixture/ending", Name = "fixture/ending", CompleteScreenName = "", Mode = [new ModeProperties { MapData = map }] };
        AreaData.Areas = [area];
        SaveData.Instance = (SaveData)RuntimeHelpers.GetUninitializedObject(typeof(SaveData)); SaveData.Instance.FileSlot = 7;
        var xmlSession = (Session)RuntimeHelpers.GetUninitializedObject(typeof(Session)); xmlSession.Area = new AreaKey(0, AreaMode.Normal);
        GFX.CompleteScreensXml = new System.Xml.XmlDocument(); GFX.CompleteScreensXml.LoadXml("<Screens><fixture atlas='fixture/artwork'/></Screens>");
        area.CompleteScreenName = "fixture";
        Check(CompletionPictureObserver.HasPicture(xmlSession), "XML completion artwork was not detected.");
        area.CompleteScreenName = "";
        Check(!CompletionPictureObserver.HasPicture(xmlSession), "A map without artwork was classified as having a card.");
        var toolsModule = new AutoRecordModule { Metadata = new EverestModuleMetadata { Name = "CelesteAutoRecord", Version = new Version(1, 1, 4), PathArchive = package } };
        var tools = toolsModule.PrepareToolsAt(Path.Combine(evidence, "ending tools"));
        foreach (var scenario in new[] { "picture-A", "picture-B", "no-picture", "skip-picture", "leave", "picture-stats" }) {
            var hasPicture = scenario != "no-picture";
            area.Meta = hasPicture ? new MapMeta { CompleteScreen = new MapMetaCompleteScreen { Atlas = "fixture/artwork" } } : null;
            var session = (Session)RuntimeHelpers.GetUninitializedObject(typeof(Session));
            session.Area = new AreaKey(0, AreaMode.Normal); session.Level = "A"; session.RespawnPoint = new Vector2(10, 20);
            session.StartedFromBeginning = true; session.Strawberries = []; session.Keys = []; session.SummitGems = new bool[6];
            var level = (Level)NativeScene(typeof(Level)); level.Session = session;
            var player = (Player)RuntimeHelpers.GetUninitializedObject(typeof(Player)); player.Visible = true;
            level.Tracker.Entities[typeof(Player)] = [player];
            var options = new RecorderConfig { TimingMode = "Manual", OutputDirectory = Path.Combine(evidence, scenario), FfmpegPath = Path.Combine(tools, "ffmpeg.exe"),
                FfprobePath = Path.Combine(tools, "ffprobe.exe"), CompletionBufferMs = scenario.StartsWith("picture-") ? 40 : 5000,
                UseRespawnPositionJoin = scenario != "picture-B", PostRollSeconds = 3 };
            var obs = new NativeFixtureObs(); var jobs = new ConcurrentQueue<string>(); var notices = new ConcurrentQueue<Notice>();
            await using var recorder = new RecorderService(() => options, () => obs, (path, _) => jobs.Enqueue(path));
            recorder.Notification += notices.Enqueue;
            var module = new AutoRecordModule { _Settings = new AutoRecordSettings { KeepStats = scenario == "picture-stats" }, _Session = new AutoRecordSession() };
            typeof(AutoRecordModule).GetProperty(nameof(AutoRecordModule.Recorder))!.SetValue(module, recorder);
            void Invoke(string name, params object[] args) => typeof(AutoRecordModule).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(module, args);
            CompletionTail PendingTail()
            {
                var pending = typeof(AutoRecordModule).GetField("pendingCompletion", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(module)!;
                return (CompletionTail)pending.GetType().GetProperty("Tail")!.GetValue(pending)!;
            }
            async Task Ready(Func<bool> predicate)
            {
                for (int i = 0; i < 300; i++) { if (predicate()) return; await Task.Delay(10); }
                throw new TimeoutException("Native completion fixture timed out: " + scenario);
            }
            recorder.Toggle(); await Ready(() => recorder.Status.Armed);
            module.SceneTransition(new Scene(), level); await Ready(() => recorder.Status.Recording);
            Invoke("AfterUpdate", level); await Task.Delay(20); Invoke("AfterUpdate", level);
            var journal = Path.Combine(Path.GetDirectoryName(obs.Files.Single())!, "..", "session.json");
            await Ready(() => JsonFiles.ReadManifest(journal).Maps.Count == 1);
            await Task.Delay(25); Invoke("AfterUpdate", level); // at least one actual gameplay frame before completion
            Invoke("Complete", level);
            await Ready(() => JsonFiles.ReadManifest(journal).Maps.Single().SuccessfulClips.Any());
            Check(recorder.Status.Recording && jobs.IsEmpty && !JsonFiles.ReadManifest(journal).Maps.Single().Completed,
                "Completion closed the recording before its ending: " + scenario);
            var ending = PendingTail(); var baseline = JsonFiles.ReadManifest(journal).Maps.Single().SuccessfulClips.Single().RequestedEnd;
            var exit = (LevelExit)NativeScene(typeof(LevelExit));
            Invoke("Exit", level, exit, scenario == "skip-picture" ? LevelExit.Mode.CompletedInterlude : LevelExit.Mode.Completed, session, null!);
            module.SceneTransition(level, exit);
            if (scenario.StartsWith("picture-")) {
                module.AdvanceCompletion(ending.Started + 10);
                Check(recorder.Status.Recording && jobs.IsEmpty, "Loading/scope transition stopped the pending artwork recording.");
                var card = (AreaComplete)NativeScene(typeof(AreaComplete)); card.Session = session;
                var renderer = (CompleteRenderer)RuntimeHelpers.GetUninitializedObject(typeof(CompleteRenderer));
                Set(card, "complete", renderer); Set(card, "finishedSlide", false); Set(renderer, "fadeAlpha", 0f);
                var uiCalls = 0; renderer.RenderPostUI = () => uiCalls++;
                module.SceneTransition(exit, card);
                renderer.RenderPostUI(); Check(recorder.Status.Recording, "An unfinished slide counted as a visible card.");
                Set(card, "finishedSlide", true); Set(renderer, "fadeAlpha", 1f);
                renderer.RenderPostUI(); Check(recorder.Status.Recording, "A black fade counted as a visible card.");
                Set(renderer, "fadeAlpha", 0f); renderer.RenderPostUI();
                module.AdvanceCompletion(ending.Started + 10);
                Check(recorder.Status.Recording && jobs.IsEmpty, "Wall time without more rendered frames bypassed the card buffer.");
                await Task.Delay(50); renderer.RenderPostUI();
                if (scenario == "picture-stats") {
                    Check(jobs.IsEmpty && recorder.Status.Recording, "Card closed before stats");
                    await Task.Delay(60);
                    module.SceneTransition(card, NativeScene(typeof(Overworld)));
                    var stats = (StatisticsTail)typeof(AutoRecordModule).GetField("stats", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(module)!;
                    stats.Running = true;
                    var t = RecordClock.Now;
                    stats.Draw(t); module.AdvanceCompletion(t + 5);
                    Check(jobs.IsEmpty && recorder.Status.Recording, "Stats cut short");
                    stats.Finished = t + 5;
                    stats.Draw(t + 5); stats.Draw(t + 6); module.AdvanceCompletion(t + 6);
                }
                await Ready(() => jobs.Count == 1);
                if (scenario == "picture-stats") {
                    var done = JsonFiles.ReadManifest(journal);
                    Check(done.ExcludedIntervals.Any(e => e.Reason == "card-idle") &&
                        done.Maps.Single().SuccessfulClips.Single().RequestedEnd > baseline + 5, "Card wait or stats boundary lost");
                }
                renderer.RenderPostUI(); Check(uiCalls == 5 && jobs.Count == 1, "The observer replaced the original UI or finalized twice.");
                Check(JsonFiles.ReadManifest(journal).Maps.Single().SuccessfulClips.Single().RequestedEnd >= baseline + 0.04,
                    "The visible card buffer did not enter the retained interval.");
            } else if (scenario == "leave") {
                module.SceneTransition(exit, NativeScene(typeof(Overworld)));
            } else {
                module.AdvanceCompletion(ending.Started + 4.999);
                Check(recorder.Status.Recording && jobs.IsEmpty, "No-picture completion did not wait for its five-second buffer.");
                module.AdvanceCompletion(ending.Started + 5);
            }
            await Ready(() => jobs.Count == 1);
            var final = JsonFiles.ReadManifest(journal).Maps.Single();
            Check(final.Completed && !final.Exited && notices.Count(n => n.Key == "ended") == 1 && File.Exists(obs.Files.Single()),
                "Completion was abandoned, duplicated or deleted before export: " + scenario);
            if (scenario is "no-picture" or "skip-picture")
                Check(Math.Abs(final.SuccessfulClips.Single().RequestedEnd - baseline - 5) < 0.005, "Completion buffer depended on mode B's three-second post-roll.");
            await recorder.StopAndWaitAsync();
        }
        Console.WriteLine("PASS completion artwork actual-render gate, five-second/custom/zero buffers, both modes, no artwork, interlude skip and early menu exit");
    }
}
