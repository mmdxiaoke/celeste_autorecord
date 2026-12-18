using Microsoft.Xna.Framework.Input;

namespace CelesteAutoRecord.Mod;

public sealed class RecordingChord
{
    public static string Describe(IEnumerable<Keys> keys, IEnumerable<Buttons> buttons)
    {
        var keyboard = string.Join("+", keys.Select(key => key switch {
            Keys.LeftControl or Keys.RightControl => "Ctrl",
            Keys.LeftShift or Keys.RightShift => "Shift",
            Keys.LeftAlt or Keys.RightAlt => "Alt",
            _ => key.ToString()
        }).Distinct());
        var controller = string.Join("+", buttons.Distinct());
        return string.Join(" / ", new[] { keyboard, controller }.Where(text => text.Length > 0));
    }
    private bool held;
    public bool Pressed(IEnumerable<Keys> keys, Func<Keys, bool> check, bool controllerHeld = false, bool inputAvailable = true)
    {
        // Losing focus or temporarily disabling input is not a physical release.
        // Wait for an available, released sample before accepting another press.
        if (!inputAvailable) { held = true; return false; }
        var configured = keys.Distinct().ToArray();
        bool Down(Keys key) => key switch {
            Keys.LeftControl or Keys.RightControl => check(Keys.LeftControl) || check(Keys.RightControl),
            Keys.LeftShift or Keys.RightShift => check(Keys.LeftShift) || check(Keys.RightShift),
            Keys.LeftAlt or Keys.RightAlt => check(Keys.LeftAlt) || check(Keys.RightAlt),
            _ => check(key)
        };
        var down = configured.Length > 0 && configured.All(Down) || controllerHeld;
        var pressed = down && !held;
        held = down;
        return pressed;
    }
}
