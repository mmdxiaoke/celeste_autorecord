using CelesteAutoRecord.Core;

namespace CelesteAutoRecord.Mod;

internal static class NoticeVisibility
{
    public static bool ShouldRender(Notice notice, bool minimal, bool showNotices) =>
        (minimal || showNotices || notice.Error || notice.Key is "finish_confirm" or "manual_hint" or "manual_saved" or "manual_unavailable" or "recording_protected" or "practice_paused" or "practice_resumed" or "cleanup_done" || notice.Key.StartsWith("cleanup_", StringComparison.Ordinal)) && ShouldShow(notice, minimal);
    public static bool ShouldShow(Notice notice, bool minimal) => !minimal || notice.Error || notice.Key is
        "waiting_seal" or "armed" or "started" or "ended" or "stopped" or "merging" or "completed" or "completed_partial" or "completed_user" or "calibrating" or "calibration_check" or "calibrated" or
        "not_recording" or "partial" or "connection_lost" or "external_stop" or "respawn_changed" or "error" or "export_failed" or
        "resume_missing" or "resume_failed" or "resume_choice" or "resume_rollback" or "resumed" or "setup_needed" or "cleanup_deferred" or "finish_confirm" or "finish_unavailable" or
        "debug_suspended" or "debug_resumed" or "manual_hint" or "manual_saved" or "manual_unavailable" or "completion_wait" or "recording_protected" or "practice_paused" or "practice_resumed" or "cleanup_done" or "cleanup_partial";
}
