using System.Windows.Input;

namespace FloatingMediaController.Infrastructure;

/// <summary>A global keyboard shortcut such as Ctrl+Alt+M, as stored in settings.json.</summary>
public readonly record struct Hotkey(ModifierKeys Modifiers, Key Key)
{
    public const string Default = "Ctrl+Alt+M";

    // MOD_* flags of RegisterHotKey.
    public uint NativeModifiers =>
        (Modifiers.HasFlag(ModifierKeys.Alt) ? 0x1u : 0) |
        (Modifiers.HasFlag(ModifierKeys.Control) ? 0x2u : 0) |
        (Modifiers.HasFlag(ModifierKeys.Shift) ? 0x4u : 0) |
        (Modifiers.HasFlag(ModifierKeys.Windows) ? 0x8u : 0);

    public uint VirtualKey => (uint)KeyInterop.VirtualKeyFromKey(Key);

    public override string ToString()
    {
        var parts = new List<string>();
        if (Modifiers.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (Modifiers.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (Modifiers.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (Modifiers.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        parts.Add(KeyName(Key));
        return string.Join("+", parts);
    }

    /// <summary>Parses "Ctrl+Alt+M" (case-insensitive). Null for empty or unknown text.</summary>
    public static Hotkey? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var mods = ModifierKeys.None;
        Key? key = null;
        foreach (var raw in text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (raw.ToLowerInvariant())
            {
                case "ctrl" or "control": mods |= ModifierKeys.Control; break;
                case "alt": mods |= ModifierKeys.Alt; break;
                case "shift": mods |= ModifierKeys.Shift; break;
                case "win" or "windows": mods |= ModifierKeys.Windows; break;
                default:
                    if (key is not null || !TryParseKey(raw, out var k))
                    {
                        return null;
                    }

                    key = k;
                    break;
            }
        }

        return key is { } found ? new Hotkey(mods, found) : null;
    }

    /// <summary>
    /// Why this combination can't be a global hotkey, or null if it can. A plain key (or Shift+key) would
    /// swallow ordinary typing in every app, so Ctrl, Alt or Win is required, except for F13–F24.
    /// </summary>
    public string? Validate()
    {
        if (IsModifierKey(Key) || Key == Key.None)
        {
            return "Add a key after the modifiers (for example Ctrl+Alt+M).";
        }

        if (VirtualKey == 0)
        {
            return $"{KeyName(Key)} can't be used in a shortcut.";
        }

        var hasCore = Modifiers.HasFlag(ModifierKeys.Control) || Modifiers.HasFlag(ModifierKeys.Alt) || Modifiers.HasFlag(ModifierKeys.Windows);
        if (!hasCore && Key is not (>= Key.F13 and <= Key.F24))
        {
            return "Use Ctrl, Alt or Win with the key, so the shortcut doesn't block normal typing.";
        }

        if (Key is Key.Tab && Modifiers == ModifierKeys.Alt || Key is Key.Escape && Modifiers.HasFlag(ModifierKeys.Control) ||
            Key is Key.Delete && Modifiers == (ModifierKeys.Control | ModifierKeys.Alt) || Key is Key.L && Modifiers == ModifierKeys.Windows)
        {
            return $"{this} is reserved by Windows.";
        }

        return null;
    }

    /// <summary>Builds a hotkey from a key press in the settings panel (Alt combinations arrive as Key.System).</summary>
    public static Hotkey FromKeyPress(Key key, Key systemKey, ModifierKeys modifiers) =>
        new(modifiers, key == Key.System ? systemKey : key);

    public static bool IsModifierKey(Key key) => key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or
        Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin or Key.System;

    private static string KeyName(Key key) => key switch
    {
        >= Key.D0 and <= Key.D9 => ((char)('0' + (key - Key.D0))).ToString(),
        >= Key.NumPad0 and <= Key.NumPad9 => "Num" + (key - Key.NumPad0),
        Key.OemPlus => "Plus",
        Key.OemMinus => "Minus",
        Key.OemComma => "Comma",
        Key.OemPeriod => "Period",
        Key.Oem2 => "Slash",
        Key.Oem3 => "Backtick",
        Key.Oem5 => "Backslash",
        Key.Next => "PageDown",
        Key.Prior => "PageUp",
        Key.Return => "Enter",
        _ => key.ToString(),
    };

    private static bool TryParseKey(string text, out Key key)
    {
        key = Key.None;
        if (text.Length == 1 && char.IsDigit(text[0]))
        {
            key = Key.D0 + (text[0] - '0');
            return true;
        }

        if (text.StartsWith("Num", StringComparison.OrdinalIgnoreCase) && text.Length == 4 && char.IsDigit(text[3]))
        {
            key = Key.NumPad0 + (text[3] - '0');
            return true;
        }

        var alias = text.ToLowerInvariant() switch
        {
            "plus" => Key.OemPlus,
            "minus" => Key.OemMinus,
            "comma" => Key.OemComma,
            "period" => Key.OemPeriod,
            "slash" => Key.Oem2,
            "backtick" => Key.Oem3,
            "backslash" => Key.Oem5,
            "pagedown" => Key.Next,
            "pageup" => Key.Prior,
            "enter" => Key.Return,
            _ => Key.None,
        };
        if (alias != Key.None)
        {
            key = alias;
            return true;
        }

        return Enum.TryParse(text, ignoreCase: true, out key) && key != Key.None && !IsModifierKey(key);
    }
}
