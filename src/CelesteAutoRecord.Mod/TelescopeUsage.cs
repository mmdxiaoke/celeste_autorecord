using System.Reflection;
using Celeste;
using Microsoft.Xna.Framework;

namespace CelesteAutoRecord.Mod;

internal sealed class TelescopeUsage
{
    private static readonly FieldInfo Interacting = typeof(Lookout).GetField("interacting", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private bool excluding;
    private int restoredUpdates;
    public static bool Active(Level level)
    {
        foreach (var entity in level.Entities) if (entity is Lookout lookout && Interacting.GetValue(lookout) is true) return true;
        return false;
    }

    public void Reset() { excluding = false; restoredUpdates = 0; }

    public bool Update(Level level, Player player, double tolerance)
    {
        if (Active(level)) {
            excluding = true;
            restoredUpdates = 0;
            return true;
        }
        // Normal camera motion outside a telescope must never start an exclusion.
        if (!excluding) return false;
        // CameraTarget is the game's normal follow destination, including room
        // bounds, camera offsets and anchors. GetFullCameraTargetAt invokes
        // triggers and would mutate gameplay, so do not use it for observation.
        var restored = !level.Transitioning && GameplayVisibility.CanStart(level, player) &&
            level.Camera != null && player.StateMachine != null &&
            Near(level.Camera.Position, player.CameraTarget, tolerance);
        restoredUpdates = restored ? restoredUpdates + 1 : 0;
        if (restoredUpdates >= 2) Reset();
        return excluding;
    }

    internal static bool Near(Vector2 actual, Vector2 target, double tolerance) =>
        double.IsFinite(tolerance) && tolerance >= 0 &&
        float.IsFinite(actual.X) && float.IsFinite(actual.Y) && float.IsFinite(target.X) && float.IsFinite(target.Y) &&
        Vector2.DistanceSquared(actual, target) <= tolerance * tolerance;
}
