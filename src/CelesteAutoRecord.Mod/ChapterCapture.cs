using System.Collections;
using Celeste;
using CelesteAutoRecord.Core;
using Panel = On.Celeste.OuiChapterPanel;

namespace CelesteAutoRecord.Mod;

// A preview is provisional until its destination is confirmed and the same area actually loads.
internal sealed class SelectionTimeline
{
    private double? opened;
    private string? destination;
    private double confirmed;
    public void View(double now) { opened = now; destination = null; }
    public void ConfirmVisible(string sid, double at, double now)
    {
        if (destination != null) return;
        opened ??= at; Start(sid, now);
    }
    public void Leave() { if (destination == null) opened = null; }
    public void Start(string sid, double now) { opened ??= now; destination = sid; confirmed = now; }
    public double? Consume(string sid, double now, int limit)
    {
        var result = destination == sid && now >= confirmed && now - confirmed <= 120 ? opened : null;
        opened = null; destination = null;
        return limit > 0 && result.HasValue ? Math.Max(result.Value, confirmed - limit) : result;
    }
}

internal sealed class StatisticsTail
{
    public double? CardEnd, Transition, Menu, Finished, LastFrame, FirstStable;
    public bool Running;
    public void Draw(double now)
    {
        LastFrame = now;
        if (Finished.HasValue) FirstStable ??= now;
    }
    public double? Ready(double now, double hold)
    {
        if (FirstStable is double stable && LastFrame >= stable + hold) return LastFrame;
        if (!Running && Menu is double menu && now - menu >= 3) return LastFrame ?? Transition ?? menu;
        if (Menu is double start && now - start >= 90) return LastFrame ?? start;
        return null;
    }
}

public sealed partial class AutoRecordModule
{
    private readonly SelectionTimeline selection = new();
    private double? lobbySince, introStart;
    private StatisticsTail? stats;
    private OuiChapterPanel? statsPanel;
    private bool CanView => Settings.RecordMenusAndLobbies && Settings.KeepIntro && Recorder.Status.Recording && !Calibration.Active;
    private void InstallPanels()
    {
        On.Celeste.LevelEnter.Go += BeginLevel;
        Panel.Enter += Opening; Panel.Leave += Leaving; Panel.Start += Starting;
        Panel.IncrementStats += Increment; Panel.Render += DrawPanel;
    }
    private void RemovePanels()
    {
        On.Celeste.LevelEnter.Go -= BeginLevel;
        Panel.Enter -= Opening; Panel.Leave -= Leaving; Panel.Start -= Starting;
        Panel.IncrementStats -= Increment; Panel.Render -= DrawPanel;
    }
    private IEnumerator Opening(Panel.orig_Enter orig, OuiChapterPanel panel, Oui from)
    {
        firstDraw = null; shownSid = null; listTime = null;
        if (CanView) selection.View(RecordClock.Now);
        return orig(panel, from);
    }
    private IEnumerator Leaving(Panel.orig_Leave orig, OuiChapterPanel panel, Oui next)
    {
        firstDraw = null; shownSid = null;
        selection.Leave();
        if (panel == statsPanel && stats != null) FinishCompletionEarly();
        return orig(panel, next);
    }
    private void Confirm(string sid, AreaMode mode)
    {
        if (stats != null) FinishCompletionEarly();
        if (!CanView) return;
        var now = RecordClock.Now;
        listTime = null;
        selection.Start(sid + ":" + mode, now);
    }
    private void Starting(Panel.orig_Start orig, OuiChapterPanel panel, string checkpoint)
    {
        Confirm(panel.Area.SID, panel.Area.Mode);
        orig(panel, checkpoint);
    }
    private string? shownSid;
    private double? firstDraw;
    private void BeginLevel(On.Celeste.LevelEnter.orig_Go orig, Session next, bool fromSaveData)
    {
        // Search and custom panels can enter a map without calling the standard Start method.
        if (CanView && next != null) {
            if (listTime is double selected && Monocle.Engine.Scene is Overworld world &&
                world.Current?.GetType().FullName is "Celeste.Mod.UI.OuiMapList" or "Celeste.Mod.UI.OuiMapSearch") {
                selection.View(selected);
                Confirm(next.Area.SID, next.Area.Mode);
            } else if (firstDraw is double drawn && shownSid == next.Area.SID) {
                selection.ConfirmVisible(next.Area.SID + ":" + next.Area.Mode, drawn, RecordClock.Now);
            }
        }
        firstDraw = listTime = null; shownSid = null; lastItem = null;
        orig(next, fromSaveData);
    }
    private object? lastItem;
    private double? listTime;
    private void ObserveList()
    {
        if (Monocle.Engine.Scene is not Overworld world) return;
        if (!CanView || world.Current?.GetType().FullName is not ("Celeste.Mod.UI.OuiMapList" or "Celeste.Mod.UI.OuiMapSearch")) {
            lastItem = null; listTime = null; return;
        }
        var item = world.Entities.OfType<TextMenu>().FirstOrDefault(m => m.Focused)?.Current;
        if (item != null && item != lastItem) { lastItem = item; listTime = RecordClock.Now; }
    }
    private IEnumerator Increment(Panel.orig_IncrementStats orig, OuiChapterPanel panel, bool complete)
    {
        var inner = orig(panel, complete);
        if (stats is not { } tail || pendingCompletion?.Session.Area.ID != panel.Area.ID) return inner;
        statsPanel = panel;
        tail.Running = true;
        return Observe(inner, tail);
    }
    internal static IEnumerator Observe(IEnumerator original, StatisticsTail tail)
    {
        try { while (original.MoveNext()) yield return original.Current; }
        finally {
            (original as IDisposable)?.Dispose();
            tail.Finished = RecordClock.Now;
        }
    }
    private void DrawPanel(Panel.orig_Render orig, OuiChapterPanel panel)
    {
        orig(panel);
        if (CanView && panel.Focused && panel.Data != null && stats == null && shownSid != panel.Data.SID) {
            firstDraw = RecordClock.Now;
            shownSid = panel.Data.SID;
        }
        if (panel == statsPanel && stats != null) {
            stats.Draw(RecordClock.Now);
            AdvanceCompletion(RecordClock.Now);
        }
    }
}
