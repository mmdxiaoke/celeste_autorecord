using Celeste;
using CelesteAutoRecord.Core;
using System.Globalization;
using Microsoft.Xna.Framework;
using Monocle;

namespace CelesteAutoRecord.Mod;

public sealed class RecorderHud : Entity
{
    private readonly AutoRecordModule module;
    private readonly List<(Notice Notice, double Until)> messages = [];
    public RecorderHud(AutoRecordModule module)
    {
        this.module = module;
        Tag = Tags.HUD | Tags.Global | Tags.PauseUpdate | Tags.TransitionUpdate;
        Depth = -100000;
    }
    public override void Update()
    {
        base.Update();
        module.Tick();
        if (module.HideRecordingInfo) {
            messages.Clear();
            while (module.TryTakeNotice(out _)) { }
            return;
        }
        while (module.TryTakeNotice(out var notice)) {
            if (!NoticeVisibility.ShouldShow(notice!, module.Settings.MinimalDisplay)) continue;
            if (notice!.Key == "ended") messages.RemoveAll(m => m.Notice.Key == "finish_confirm");
            messages.Add((notice, RecordClock.Now + (notice.Key == "finish_confirm" ? FinishConfirmation.WindowSeconds : notice.Error || notice.Key == "manual_hint" ? 12 : 6)));
            if (messages.Count > 3) messages.RemoveAt(0);
        }
        messages.RemoveAll(m => m.Until < RecordClock.Now);
    }
    public override void Render()
    {
        if (module.Calibration.Active) { module.Calibration.Render(); return; }
        if (module.HideRecordingInfo) return;
        var y = 36f;
        var status = module.Recorder.Status;
        if (module.Settings.ShowStatus && !module.Settings.MinimalDisplay) {
            var text = RecorderText.Get(status.Recording ? "AUTORECORD_REC" : status.Armed ? "AUTORECORD_WAITING" : "AUTORECORD_IDLE");
            Paint(text, ref y, status.Recording ? Color.LightGreen : Color.LightGray);
        }
        // Export progress is important and persists until completion, even when
        // minimal mode hides the ordinary status/notices preferences.
        if (ProcessingDisplay.ShouldRender(module.Settings.MinimalDisplay, module.Settings.ShowStatus, module.Settings.ShowNotices, status.PendingJobs)) {
            var view = status.Processing ?? new ProcessingView("pending", "preparing", "", null, null, 0, Math.Max(0, status.PendingJobs - 1), false);
            var display = ProcessingDisplay.Build(view);
            Paint(display.Heading, ref y, Color.LightSkyBlue, display.Fraction);
            Paint(display.Detail, ref y, Color.LightGray);
        }
        foreach (var (notice, _) in messages) {
            if (!NoticeVisibility.ShouldRender(notice, module.Settings.MinimalDisplay, module.Settings.ShowNotices)) continue;
            var argument = notice.Key is "error" or "export_failed" or "resume_failed" ? Shorten(notice.Detail, 95) : TimeSpan.FromSeconds(Math.Max(0, notice.Seconds)).ToString(@"hh\:mm\:ss\.f");
            if (notice.Key == "manual_hint") {
                var binding = module.Settings.ManualCheckpointCombination;
                argument = RecordingChord.Describe(binding.Keys, binding.Buttons);
                if (argument.Length == 0) argument = RecorderText.Get("AUTORECORD_MANUAL_KEY");
            }
            if (notice.Key == "recording_protected") {
                var binding = module.Settings.FinishCombination;
                argument = RecordingChord.Describe(binding.Keys, binding.Buttons);
            }
            if (notice.Key is "cleanup_done" or "cleanup_partial") argument = notice.Detail;
            var text = RecorderText.Format("AUTORECORD_NOTICE_" + notice.Key.ToUpperInvariant(), argument);
            Paint(text, ref y, notice.Error ? Color.OrangeRed : Color.White);
        }
    }
    private static string Shorten(string text, int length) => text.Length <= length ? text : text[..length] + "…";
    private static void Paint(string text, ref float y, Color color, double? fraction = null)
    {
        var scale = Math.Min(0.6f, 1700 / Math.Max(1, ActiveFont.Measure(text).X));
        var size = ActiveFont.Measure(text) * scale;
        Draw.Rect(28, y - 6, size.X + 24, size.Y + 12, Color.Black * 0.72f);
        ActiveFont.DrawOutline(text, new Vector2(40, y), Vector2.Zero, Vector2.One * scale, color, 1, Color.Black);
        if (fraction is { } value) Draw.Rect(28, y + size.Y + 5, (size.X + 24) * (float)value, 3, Color.LightSkyBlue);
        y += size.Y + 22;
    }
}
