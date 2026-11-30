using System.Globalization;
using System.Text;
using System.Windows.Input;

namespace FrameCore.Overlay;

/// <summary>
/// A global keyboard shortcut ("Ctrl+Shift+F10") as used by RegisterHotKey. Parsing accepts English and German modifier
/// names; <see cref="ToString"/> produces the canonical (persisted) form, <see cref="DisplayText"/> the German label.
/// </summary>
public readonly record struct HotkeyGesture(ModifierKeys Modifiers, Key Key)
{
    // RegisterHotKey modifier flags
    public const uint MOD_ALT = 0x0001, MOD_CONTROL = 0x0002, MOD_SHIFT = 0x0004, MOD_WIN = 0x0008, MOD_NOREPEAT = 0x4000;

    public uint NativeModifiers =>
        ((Modifiers & ModifierKeys.Alt) != 0 ? MOD_ALT : 0) |
        ((Modifiers & ModifierKeys.Control) != 0 ? MOD_CONTROL : 0) |
        ((Modifiers & ModifierKeys.Shift) != 0 ? MOD_SHIFT : 0) |
        ((Modifiers & ModifierKeys.Windows) != 0 ? MOD_WIN : 0) | MOD_NOREPEAT;

    public uint VirtualKey => (uint)KeyInterop.VirtualKeyFromKey(Key);

    /// <summary>
    /// A usable global hotkey needs at least one of Ctrl/Alt/Win (Shift alone would swallow ordinary typing) or is a
    /// function key F1–F24. Ctrl+Alt is rejected: on German keyboards it is AltGr (e.g. AltGr+E = €).
    /// </summary>
    public bool IsValid
    {
        get
        {
            if (Key is Key.None or Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift
                or Key.LWin or Key.RWin or Key.System or Key.Escape or Key.Tab or Key.Enter or Key.Back) return false;
            bool fKey = Key is >= Key.F1 and <= Key.F24;
            bool ctrlAlt = (Modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) == (ModifierKeys.Control | ModifierKeys.Alt);
            if (ctrlAlt) return false;
            return fKey || (Modifiers & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows)) != 0;
        }
    }

    public override string ToString()
    {
        var sb = new StringBuilder();
        if ((Modifiers & ModifierKeys.Control) != 0) sb.Append("Ctrl+");
        if ((Modifiers & ModifierKeys.Alt) != 0) sb.Append("Alt+");
        if ((Modifiers & ModifierKeys.Shift) != 0) sb.Append("Shift+");
        if ((Modifiers & ModifierKeys.Windows) != 0) sb.Append("Win+");
        sb.Append(KeyName(Key));
        return sb.ToString();
    }

    /// <summary>German label, e.g. "Strg + Umschalt + F10".</summary>
    public string DisplayText
    {
        get
        {
            var parts = new List<string>(4);
            if ((Modifiers & ModifierKeys.Control) != 0) parts.Add("Strg");
            if ((Modifiers & ModifierKeys.Alt) != 0) parts.Add("Alt");
            if ((Modifiers & ModifierKeys.Shift) != 0) parts.Add("Umschalt");
            if ((Modifiers & ModifierKeys.Windows) != 0) parts.Add("Win");
            parts.Add(KeyName(Key));
            return string.Join(" + ", parts);
        }
    }

    private static string KeyName(Key key) => key switch
    {
        >= Key.D0 and <= Key.D9 => ((int)(key - Key.D0)).ToString(CultureInfo.InvariantCulture),
        >= Key.NumPad0 and <= Key.NumPad9 => "Num" + ((int)(key - Key.NumPad0)).ToString(CultureInfo.InvariantCulture),
        // German keyboard labels instead of the WPF enum names ("Space", "OemPlus", …)
        Key.Space => "Leertaste",
        Key.Escape => "Esc",
        Key.Return => "Eingabe",
        Key.Back => "Rücktaste",
        Key.Tab => "Tab",
        Key.Insert => "Einfg",
        Key.Delete => "Entf",
        Key.Home => "Pos1",
        Key.End => "Ende",
        Key.PageUp => "Bild ↑",
        Key.Next => "Bild ↓",
        Key.Up => "↑",
        Key.Down => "↓",
        Key.Left => "←",
        Key.Right => "→",
        Key.Pause => "Pause",
        Key.Scroll => "Rollen",
        Key.Snapshot => "Druck",
        Key.OemPlus => "+",
        Key.OemMinus => "-",
        Key.OemComma => ",",
        Key.OemPeriod => ".",
        Key.Add => "Num +",
        Key.Subtract => "Num -",
        Key.Multiply => "Num *",
        Key.Divide => "Num /",
        Key.Decimal => "Num ,",
        _ => key.ToString()
    };

    public static bool TryParse(string? text, out HotkeyGesture gesture)
    {
        gesture = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var mods = ModifierKeys.None;
        Key key = Key.None;
        foreach (string raw in text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (raw.ToLowerInvariant())
            {
                case "ctrl": case "control": case "strg": mods |= ModifierKeys.Control; continue;
                case "alt": mods |= ModifierKeys.Alt; continue;
                case "shift": case "umschalt": mods |= ModifierKeys.Shift; continue;
                case "win": case "windows": mods |= ModifierKeys.Windows; continue;
            }
            if (key != Key.None) return false;   // two non-modifier keys
            if (raw.Length == 1 && char.IsDigit(raw[0])) key = Key.D0 + (raw[0] - '0');
            else if (raw.StartsWith("Num", StringComparison.OrdinalIgnoreCase) && raw.Length == 4 && char.IsDigit(raw[3]))
                key = Key.NumPad0 + (raw[3] - '0');
            else if (!Enum.TryParse(raw, ignoreCase: true, out key) || int.TryParse(raw, out _)) return false;
        }
        gesture = new HotkeyGesture(mods, key);
        return gesture.IsValid;
    }

    public static HotkeyGesture? FromKeyEvent(ModifierKeys modifiers, Key key)
    {
        var g = new HotkeyGesture(modifiers, key);
        return g.IsValid ? g : null;
    }
}
