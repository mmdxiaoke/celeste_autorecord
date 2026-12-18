using System.Reflection;
using Celeste;
using Microsoft.Xna.Framework;
using Monocle;

namespace CelesteAutoRecord.Mod;

internal sealed class TelescopeUsage
{
    private static readonly FieldInfo Interacting = typeof(Lookout).GetField("interacting", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private const string PortableBuilder = "Celeste.Mod.SpeedrunTool.Other.LookoutBuilder";
    internal const double ReturnLimitSeconds = 1.5;
    private Lookout? viewing, ignoredInteraction;
    private Coroutine? viewingRoutine, portableReturn;
    private Level? viewingLevel;
    private string? viewingRoom;
    private Vector2 previousPosition;
    private bool portable, wasDummy;
    private double? releasedAt;
    private int restoredUpdates;
    public static bool Active(Level level) => FindActive(level, null) != null;

    private static Lookout? FindActive(Level level, Lookout? ignored)
    {
        foreach (var entity in level.Entities)
            if (entity is Lookout lookout && lookout != ignored && Interacting.GetValue(lookout) is true) return lookout;
        return null;
    }

    public void Reset()
    {
        viewing = ignoredInteraction = null;
        viewingRoutine = portableReturn = null;
        viewingLevel = null;
        viewingRoom = null;
        releasedAt = null;
        restoredUpdates = 0;
        portable = wasDummy = false;
    }

    public bool Update(Level level, Player player, double tolerance, double time)
    {
        if (ignoredInteraction != null && Interacting.GetValue(ignoredInteraction) is not true) ignoredInteraction = null;
        var active = FindActive(level, ignoredInteraction);
        var visible = GameplayVisibility.CanStart(level, player);
        var state = player.StateMachine?.State;
        if (viewing != null) {
            var canMove = state is Player.StNormal or Player.StClimb or Player.StDash or Player.StSwim or Player.StRedDash or Player.StDreamDash;
            var moved = visible && canMove &&
                Vector2.DistanceSquared(player.Position, previousPosition) > 0.01f;
            if (viewingLevel != level || viewingRoom != level.Session.Level || moved && (active == null || wasDummy))
                return End(active);
        }
        previousPosition = player.Position;
        if (active != null) {
            if (active != viewing || releasedAt.HasValue) {
                viewing = active;
                viewingLevel = level;
                viewingRoom = level.Session.Level;
                portable = active.GetType().DeclaringType?.FullName == PortableBuilder;
                viewingRoutine = active.Get<Coroutine>();
                portableReturn = null;
                wasDummy = false;
            }
            wasDummy |= state == Player.StDummy;
            releasedAt = null;
            restoredUpdates = 0;
            return true;
        }
        if (viewing == null) return false;
        releasedAt ??= time;
        if (time - releasedAt.Value >= ReturnLimitSeconds) return End(null);
        if (portable && FindPortableReturn(player) is { } returning) portableReturn = returning;
        if (!visible || level.Transitioning || Running(viewingRoutine) || Running(portableReturn)) {
            restoredUpdates = 0;
            return true;
        }
        // SpeedrunTool restores its saved camera and lock mode before finishing
        // this coroutine. The new follow target may legitimately be elsewhere.
        if (portableReturn != null) return End(null);
        // For native follow smoothing and unknown variants, allow two stable
        // frames near the normal target while waiting within the same room.
        var restored = level.Camera != null && state.HasValue && state != Player.StDummy &&
            Near(level.Camera.Position, player.CameraTarget, tolerance);
        restoredUpdates = restored ? restoredUpdates + 1 : 0;
        if (restoredUpdates >= 2) return End(null);
        return true;
    }

    private bool End(Lookout? active)
    {
        var ignored = active == viewing ? viewing : ignoredInteraction;
        Reset();
        ignoredInteraction = ignored;
        return false;
    }

    private static bool Running(Coroutine? routine) => routine is { Active: true, Finished: false, Entity: not null };

    private static Coroutine? FindPortableReturn(Player player)
    {
        if (player.Components == null) return null;
        foreach (var component in player.Components) {
            if (component is not Coroutine coroutine || !Running(coroutine) || coroutine.Current?.GetType() is not { } type) continue;
            if (type.DeclaringType?.FullName == PortableBuilder && type.Name.StartsWith("<RestoreCamera>", StringComparison.Ordinal)) return coroutine;
        }
        return null;
    }

    internal static bool Near(Vector2 actual, Vector2 target, double tolerance) =>
        double.IsFinite(tolerance) && tolerance >= 0 &&
        float.IsFinite(actual.X) && float.IsFinite(actual.Y) && float.IsFinite(target.X) && float.IsFinite(target.Y) &&
        Vector2.DistanceSquared(actual, target) <= tolerance * tolerance;
}
