using System.Globalization;
using CelesteAutoRecord.Core;

namespace CelesteAutoRecord.Mod;

internal sealed record ProcessingDisplayText(string Heading, string Detail, double? Fraction);
internal static class ProcessingDisplay
{
    internal static bool ShouldRender(bool minimal, bool status, bool notices, int pending) => pending > 0 && (minimal || status || notices);
    internal static ProcessingDisplayText Build(ProcessingView view)
    {
        var waiting = view.State is "pending" or "waiting";
        var stage = waiting ? "WAITING" : view.Stage switch {
            "encoding" => "ENCODING", "joining" => "ENCODING", "scanning_black" => "BLACK", "verifying" => "VERIFYING",
            "publishing" => "PUBLISHING", "cleanup" => "CLEANUP", _ => "PREPARING"
        };
        var name = view.MapName.Length <= 42 ? view.MapName : view.MapName[..42] + "…";
        var heading = RecorderText.Format("AUTORECORD_PROCESSING", name) + " · " + RecorderText.Get("AUTORECORD_STAGE_" + stage);
        var fraction = !waiting && view.Fraction is { } f && double.IsFinite(f) ? Math.Clamp(f, 0, 0.99) : (double?)null;
        if (fraction is { } value) heading += " · " + Math.Floor(value * 100).ToString(CultureInfo.InvariantCulture) + "%";
        var detail = waiting ? RecorderText.Get("AUTORECORD_QUEUE_WAITING") : view.Delayed ? RecorderText.Get("AUTORECORD_PROGRESS_DELAYED") :
            view.RemainingSeconds is { } seconds && double.IsFinite(seconds) && seconds > 0
                ? RecorderText.Format("AUTORECORD_ETA", Duration(seconds)) : RecorderText.Get("AUTORECORD_ESTIMATING");
        if (view.QueuedJobs > 0) detail += " · " + RecorderText.Format("AUTORECORD_QUEUED", view.QueuedJobs.ToString(CultureInfo.InvariantCulture));
        return new(heading, detail, fraction);
    }
    private static string Duration(double seconds)
    {
        // Rounded estimates avoid suggesting frame/second-level precision.
        var rounded = seconds < 60 ? Math.Ceiling(seconds / 5) * 5 : Math.Ceiling(seconds / 30) * 30;
        var time = TimeSpan.FromSeconds(Math.Clamp(rounded, 1, 7 * 86400));
        return time.TotalHours >= 1 ? ((int)time.TotalHours).ToString(CultureInfo.InvariantCulture) + time.ToString(@"\:mm\:ss") : time.ToString(@"mm\:ss");
    }
}
