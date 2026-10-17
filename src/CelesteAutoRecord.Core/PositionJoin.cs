namespace CelesteAutoRecord.Core;

public sealed class PositionJoin
{
    public double JudgmentTime { get; set; }
    public double? DeathTime { get; set; }
    public double? SearchEnd { get; set; }
    public bool Pending { get; set; }
    public List<PositionSample> Samples { get; set; } = [];
    public int SampleCount { get; set; }
    public PlayerPosition? Target { get; set; }
    public PositionSample? Selected { get; set; }
    public double? Distance { get; set; }
    public string Outcome { get; set; } = "awaiting_death";
}

public static class PositionJoinResolver
{
    public static PlayerPosition? RespawnTarget(MapInfo map, PlayerPosition? legacyPosition)
    {
        if (map.RespawnPosition != null) return map.RespawnPosition;
        if (map.RespawnPointId == null) return legacyPosition;
        var parts = map.RespawnPointId.Split(',');
        if (parts.Length == 2 && double.TryParse(parts[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var x) &&
            double.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var y)) return new(x, y, map.Room);
        return null;
    }
    public static bool Valid(PlayerPosition? position) => position != null && double.IsFinite(position.X) && double.IsFinite(position.Y);
    public static bool Resolve(SavedClip clip, PlayerPosition? target)
    {
        if (clip.PositionJoin is not { Pending: true, SearchEnd: { } end } join) return false;
        join.Target = Valid(target) ? target : null;
        PositionSample? selected = null;
        var best = double.PositiveInfinity;
        if (Valid(target)) {
            foreach (var sample in join.Samples) {
                if (!double.IsFinite(sample.Time) || sample.Time < join.JudgmentTime || sample.Time > end || !Valid(sample.Position) ||
                    sample.Position.Room != target!.Room) continue;
                var dx = sample.Position.X - target.X; var dy = sample.Position.Y - target.Y;
                var distance = dx * dx + dy * dy;
                if (!double.IsFinite(distance)) continue;
                if (distance < best || distance == best && (selected == null || sample.Time < selected.Time)) {
                    best = distance; selected = sample;
                }
            }
        }
        join.Pending = false;
        join.Selected = selected;
        join.Distance = selected == null ? null : Math.Sqrt(best);
        join.Outcome = selected != null ? "matched" : Valid(target) ? "no_same_room_sample" : "no_position";
        join.SampleCount = join.Samples.Count;
        join.Samples.Clear();
        // Never move the cut before a confirmed judgment, even if death's
        // protection buffer overlaps that judgment or an old candidate is exact.
        if (selected != null) {
            clip.RequestedEnd = Math.Max(clip.RequestedEnd, Math.Max(join.JudgmentTime, selected.Time));
            clip.Revision++;
            clip.Sources.Clear();
        }
        return true;
    }
    public static void Seal(SavedClip? clip, string outcome)
    {
        if (clip?.PositionJoin is not { } join) return;
        join.Pending = false; join.Outcome = outcome;
        join.SampleCount = join.Samples.Count; join.Samples.Clear();
    }
}
