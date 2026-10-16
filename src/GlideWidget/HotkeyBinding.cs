using System.Windows.Input;
using static GlideWidget.NativeMethods;

namespace GlideWidget;

/// <summary>A global hotkey parsed from text such as "Ctrl+Alt+Down".</summary>
internal readonly record struct HotkeyBinding(uint Modifiers, uint VirtualKey, string Text)
{
    public static bool TryParse(string text, out HotkeyBinding binding, out string error)
    {
        binding = default;
        var parts = text.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            error = $"\"{text}\" needs at least one modifier and a key, like \"Ctrl+Alt+Down\"";
            return false;
        }

        uint modifiers = 0;
        foreach (var part in parts[..^1])
        {
            switch (part.ToLowerInvariant())
            {
                case "ctrl" or "control": modifiers |= MOD_CONTROL; break;
                case "alt": modifiers |= MOD_ALT; break;
                case "shift": modifiers |= MOD_SHIFT; break;
                case "win" or "windows": modifiers |= MOD_WIN; break;
                default:
                    error = $"\"{text}\": unknown modifier \"{part}\" (use Ctrl, Alt, Shift, Win)";
                    return false;
            }
        }

        Key key;
        try
        {
            key = (Key)new KeyConverter().ConvertFromInvariantString(parts[^1])!;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            error = $"\"{text}\": unknown key \"{parts[^1]}\"";
            return false;
        }

        var virtualKey = (uint)KeyInterop.VirtualKeyFromKey(key);
        if (virtualKey == 0 || IsModifierKey(key))
        {
            error = $"\"{text}\": \"{parts[^1]}\" can't be the main key";
            return false;
        }

        binding = new HotkeyBinding(modifiers, virtualKey, Describe(modifiers, key));
        error = "";
        return true;
    }

    private static bool IsModifierKey(Key key) => key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt
        or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin or Key.System;

    // Canonical spelling, so the log and hints read the same however the config spells it.
    private static string Describe(uint modifiers, Key key)
    {
        var names = new List<string>();
        if ((modifiers & MOD_CONTROL) != 0) names.Add("Ctrl");
        if ((modifiers & MOD_ALT) != 0) names.Add("Alt");
        if ((modifiers & MOD_SHIFT) != 0) names.Add("Shift");
        if ((modifiers & MOD_WIN) != 0) names.Add("Win");
        names.Add(key.ToString());
        return string.Join("+", names);
    }
}
