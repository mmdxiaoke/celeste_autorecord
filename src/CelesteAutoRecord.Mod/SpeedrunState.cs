using System.Collections;
using System.Reflection;
using CelesteAutoRecord.Core;

namespace CelesteAutoRecord.Mod;

internal static class SpeedrunState
{
    private static PropertyInfo? slots, instance, isSaved;
    private static FieldInfo? slotManager;
    private static double retryAt;
    public static bool HasSave
    {
        get {
            try {
                if (isSaved == null && RecordClock.Now >= retryAt) {
                    retryAt = RecordClock.Now + 1;
                    var assembly = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "SpeedrunTool");
                    var manager = assembly?.GetType("Celeste.Mod.SpeedrunTool.SaveLoad.StateManager");
                    isSaved = manager?.GetProperty("IsSaved");
                    instance = manager?.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static);
                    slots = assembly?.GetType("Celeste.Mod.SpeedrunTool.SaveLoad.SaveSlotsManager")?.GetProperty("SaveSlots", BindingFlags.Public | BindingFlags.Static);
                    slotManager = assembly?.GetType("Celeste.Mod.SpeedrunTool.SaveLoad.SaveSlot")?.GetField("StateManager");
                }
                if (isSaved == null) return false;
                if (slots?.GetValue(null) is IEnumerable values && slotManager != null &&
                    values.Cast<object>().Any(slot => slotManager.GetValue(slot) is { } state && isSaved.GetValue(state) is true)) return true;
                return instance?.GetValue(null) is { } active && isSaved.GetValue(active) is true;
            } catch (Exception ex) when (ex is TargetInvocationException or TypeInitializationException or MemberAccessException) {
                // An unloaded/incompatible optional mod must not crash gameplay.
                return false;
            }
        }
    }
}
