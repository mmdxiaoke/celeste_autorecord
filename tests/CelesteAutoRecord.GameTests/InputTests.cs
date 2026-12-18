using CelesteAutoRecord.Mod;
using Microsoft.Xna.Framework.Input;

internal static partial class Program
{
    private static void TestInputContext()
    {
        foreach (var key in new[] { Keys.O, Keys.F, Keys.P }) {
            var keys = new[] { Keys.LeftControl, key };
            var held = new HashSet<Keys>();
            var chord = new RecordingChord();
            Check(!chord.Pressed(keys, held.Contains), "Idle shortcut triggered.");
            held.UnionWith(keys);
            Check(chord.Pressed(keys, held.Contains), "Available shortcut press was lost.");
            Check(!chord.Pressed(keys, _ => false, inputAvailable: false), "Disabled input triggered a shortcut.");
            Check(!chord.Pressed(keys, held.Contains), "A held shortcut fired again after input was re-enabled.");
            held.Remove(key);
            Check(!chord.Pressed(keys, held.Contains), "Release triggered a shortcut.");
            held.Add(key);
            Check(chord.Pressed(keys, held.Contains), "A fresh press after focus restoration was lost.");

            var unfocused = new RecordingChord();
            Check(!unfocused.Pressed(keys, held.Contains, inputAvailable: false) && !unfocused.Pressed(keys, held.Contains),
                "A shortcut first held outside the game fired on focus restoration.");
            held.Clear(); unfocused.Pressed(keys, held.Contains);
            held.Add(key); Check(!unfocused.Pressed(keys, held.Contains), "The non-modifier key alone fired after focus restoration.");
            held.Add(Keys.RightControl);
            Check(unfocused.Pressed(keys, held.Contains), "Right Ctrl shortcut no longer works after focus restoration.");
        }
        var controller = new RecordingChord();
        Check(controller.Pressed([], _ => false, true), "A configured controller shortcut was lost.");
        controller.Pressed([], _ => false, false, false);
        Check(!controller.Pressed([], _ => false, true), "Held controller shortcut fired again after input interruption.");
        controller.Pressed([], _ => false);
        Check(controller.Pressed([], _ => false, true), "A fresh controller press was lost.");
        Console.WriteLine("PASS shortcuts require release after focus/input interruption; Ctrl+O/F/P and controller hold suppression");
    }
}
