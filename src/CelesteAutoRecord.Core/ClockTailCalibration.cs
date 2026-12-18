namespace CelesteAutoRecord.Core;

// GetRecordStatus counts encoded/output frames, which can lag behind capture.
// Normal OBS StopRecord uses the stop request's monotonic timestamp as its
// cutoff. The closed media tail gives a second, encoder-buffer-free anchor.
public static class ClockTailCalibration
{
    public static bool Apply(RunManifest run, double duration, double stopGameTime, double recordingOffset, double roundTrip)
    {
        if (run.ClockTailStatus != "pending") return false;
        var shift = duration - (stopGameTime + recordingOffset);
        if (!double.IsFinite(shift) || !double.IsFinite(duration) || duration <= 0 || !double.IsFinite(roundTrip) ||
            roundTrip < 0 || roundTrip > 0.1 || Math.Abs(shift) > 0.75) {
            run.ClockTailStatus = "unreliable_tail"; return false;
        }
        Rebase(run, shift);
        run.ClockTailCorrectionSeconds = shift; run.ClockTailStatus = "calibrated";
        return true;
    }
    public static void Rebase(RunManifest run, double shift)
    {
        double T(double time) => Math.Max(0, time + shift);
        double? N(double? time) => time is { } t ? T(t) : null;
        void Clip(SavedClip? clip)
        {
            if (clip == null || clip.SourceRunId != run.Id) return;
            clip.Start = T(clip.Start); clip.RequestedEnd = T(clip.RequestedEnd); clip.SavedEnd = T(clip.SavedEnd);
            clip.DeathLimit = N(clip.DeathLimit); clip.Sources.Clear();
            if (clip.PositionJoin is not { } join) return;
            join.JudgmentTime = T(join.JudgmentTime); join.DeathTime = N(join.DeathTime); join.SearchEnd = N(join.SearchEnd);
            for (int i = 0; i < join.Samples.Count; i++) join.Samples[i] = join.Samples[i] with { Time = T(join.Samples[i].Time) };
            if (join.Selected is { } selected) join.Selected = selected with { Time = T(selected.Time) };
        }
        foreach (var map in run.Maps) {
            for (int i = 0; i < map.ResumePoints.Count; i++) if (map.ResumePoints[i].SourceRunId == run.Id)
                map.ResumePoints[i] = map.ResumePoints[i] with { End = T(map.ResumePoints[i].End) };
            foreach (var attempt in map.Attempts) {
                attempt.Start = T(attempt.Start); attempt.PendingEnd = N(attempt.PendingEnd); attempt.ConfirmedEnd = N(attempt.ConfirmedEnd);
                if (attempt.Approach is { } approach) { approach.UpdatedAt = T(approach.UpdatedAt); approach.ReachedAt = N(approach.ReachedAt); }
                for (int i = 0; i < attempt.PendingPositions.Count; i++) attempt.PendingPositions[i] = attempt.PendingPositions[i] with { Time = T(attempt.PendingPositions[i].Time) };
                Clip(attempt.Clip);
            }
            map.GameplayEnd = N(map.GameplayEnd);
            Clip(map.Intro);
            foreach (var clip in map.ManualClips) Clip(clip);
        }
        for (int i = 0; i < run.ExcludedIntervals.Count; i++) {
            var range = run.ExcludedIntervals[i]; run.ExcludedIntervals[i] = range with { Start = T(range.Start), End = T(range.End) };
        }
    }
}
