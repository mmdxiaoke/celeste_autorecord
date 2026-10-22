using Celeste;

namespace CelesteAutoRecord.Mod;

internal static class GameplayVisibility
{
    public static bool CanStart(Level level, Player? player) => player != null && !player.Dead && player.Visible &&
        (player.StateMachine == null || player.StateMachine.State != Player.StIntroRespawn) && !level.FrozenOrPaused &&
        (level.Wipe == null || level.Wipe.WipeIn && (level.Wipe.Completed || level.Wipe.Percent >= 1));
}

internal sealed class VisibleStartGate
{
    private double? visibleSince;
    private int updates;
    public double? FirstVisibleAt => visibleSince;
    public double StartTime(int delayMs) => (visibleSince ?? throw new InvalidOperationException("No visible start.")) + delayMs / 1000d;
    public void Reset() { visibleSince = null; updates = 0; }
    public bool Ready(bool visible, double now, int delayMs)
    {
        if (!visible) { Reset(); return false; }
        visibleSince ??= now;
        return ++updates >= 2 && now - visibleSince.Value >= delayMs / 1000.0;
    }
}
