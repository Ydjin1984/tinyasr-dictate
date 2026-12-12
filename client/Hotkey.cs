using System.Runtime.InteropServices;

namespace TinyDictate;

/// <summary>A global hotkey such as "Ctrl+R" or "Ctrl+0", registered on a window handle.</summary>
internal sealed class Hotkey
{
    public const int WmHotkey = 0x0312;

    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModShift = 0x0004;
    private const uint ModWin = 0x0008;
    private const uint ModNoRepeat = 0x4000;

    public string Text { get; }
    public uint Modifiers { get; }
    public uint VirtualKey { get; }
    public int Id { get; init; }

    private Hotkey(string text, uint modifiers, uint virtualKey)
    {
        Text = text;
        Modifiers = modifiers;
        VirtualKey = virtualKey;
    }

    public static bool TryParse(string text, int id, out Hotkey hotkey)
    {
        hotkey = null!;
        var parts = text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            return false;
        }

        uint modifiers = 0;
        for (var i = 0; i < parts.Length - 1; i++)
        {
            switch (parts[i].ToLowerInvariant())
            {
                case "ctrl" or "control": modifiers |= ModControl; break;
                case "alt": modifiers |= ModAlt; break;
                case "shift": modifiers |= ModShift; break;
                case "win" or "windows": modifiers |= ModWin; break;
                default: return false;
            }
        }

        var key = parts[^1].ToUpperInvariant();
        uint virtualKey;
        // The numeric keypad is a different key from the number row: "Numpad0" is VK_NUMPAD0 (0x60),
        // while a bare "0" is VK_0 (0x30). Both are accepted; the keypad one needs NumLock on.
        if (key.StartsWith("NUMPAD", StringComparison.Ordinal) || key.StartsWith("NUM", StringComparison.Ordinal))
        {
            var rest = key.StartsWith("NUMPAD", StringComparison.Ordinal) ? key[6..] : key[3..];
            virtualKey = rest switch
            {
                "0" => 0x60,
                "1" => 0x61,
                "2" => 0x62,
                "3" => 0x63,
                "4" => 0x64,
                "5" => 0x65,
                "6" => 0x66,
                "7" => 0x67,
                "8" => 0x68,
                "9" => 0x69,
                "ADD" or "+" => 0x6B,
                "SUBTRACT" or "-" => 0x6D,
                "MULTIPLY" or "*" => 0x6A,
                "DIVIDE" or "/" => 0x6F,
                "DECIMAL" or "." or "," => 0x6E,
                _ => 0,
            };
            if (virtualKey == 0)
            {
                return false;
            }
        }
        else if (key.Length == 1)
        {
            var ch = key[0];
            if (ch is >= 'A' and <= 'Z' or >= '0' and <= '9')
            {
                virtualKey = ch;
            }
            else
            {
                return false;
            }
        }
        else if (key.StartsWith('F') && int.TryParse(key[1..], out var f) && f is >= 1 and <= 24)
        {
            virtualKey = (uint)(0x70 + f - 1);
        }
        else
        {
            virtualKey = key switch
            {
                "SPACE" => 0x20,
                "ENTER" => 0x0D,
                "TAB" => 0x09,
                "ESC" or "ESCAPE" => 0x1B,
                "BACKSPACE" => 0x08,
                "INSERT" => 0x2D,
                "DELETE" => 0x2E,
                "HOME" => 0x24,
                "END" => 0x23,
                "PAGEUP" => 0x21,
                "PAGEDOWN" => 0x22,
                "UP" => 0x26,
                "DOWN" => 0x28,
                "LEFT" => 0x25,
                "RIGHT" => 0x27,
                "PAUSE" => 0x13,
                "SCROLLLOCK" => 0x91,
                "PRINTSCREEN" => 0x2C,
                _ => 0,
            };
            if (virtualKey == 0)
            {
                return false;
            }
        }

        hotkey = new Hotkey(text, modifiers | ModNoRepeat, virtualKey) { Id = id };
        return true;
    }

    /// <summary>The text form of one key, e.g. "R", "F5", "Numpad0".</summary>
    public static string KeyName(uint virtualKey)
    {
        if (virtualKey is >= 0x41 and <= 0x5A)
        {
            return ((char)virtualKey).ToString();
        }

        if (virtualKey is >= 0x30 and <= 0x39)
        {
            return ((char)virtualKey).ToString();
        }

        if (virtualKey is >= 0x60 and <= 0x69)
        {
            return "Numpad" + (virtualKey - 0x60);
        }

        if (virtualKey is >= 0x70 and <= 0x87)
        {
            return "F" + (virtualKey - 0x70 + 1);
        }

        return virtualKey switch
        {
            0x20 => "Space",
            0x0D => "Enter",
            0x09 => "Tab",
            0x1B => "Escape",
            0x08 => "Backspace",
            0x2D => "Insert",
            0x2E => "Delete",
            0x24 => "Home",
            0x23 => "End",
            0x21 => "PageUp",
            0x22 => "PageDown",
            0x26 => "Up",
            0x28 => "Down",
            0x25 => "Left",
            0x27 => "Right",
            0x13 => "Pause",
            0x91 => "ScrollLock",
            0x2C => "PrintScreen",
            0x6B => "NumpadAdd",
            0x6D => "NumpadSubtract",
            0x6A => "NumpadMultiply",
            0x6F => "NumpadDivide",
            0x6E => "NumpadDecimal",
            _ => "VK" + virtualKey.ToString("X2"),
        };
    }

    /// <summary>The text form of a whole combination, e.g. "Ctrl+R".</summary>
    public static string Describe(uint modifiers, uint virtualKey)
    {
        var parts = new List<string>();
        if ((modifiers & ModControl) != 0)
        {
            parts.Add("Ctrl");
        }

        if ((modifiers & ModAlt) != 0)
        {
            parts.Add("Alt");
        }

        if ((modifiers & ModShift) != 0)
        {
            parts.Add("Shift");
        }

        if ((modifiers & ModWin) != 0)
        {
            parts.Add("Win");
        }

        parts.Add(KeyName(virtualKey));
        return string.Join("+", parts);
    }

    /// <summary>Does this hotkey describe the given momentary key state?</summary>
    public bool Matches(uint modifiers, uint virtualKey) =>
        VirtualKey == virtualKey && (Modifiers & 0x3FFF) == modifiers;

    /// <summary>Same physical combination, ignoring the internal no-repeat flag.</summary>
    public bool SameCombination(Hotkey other) =>
        VirtualKey == other.VirtualKey && (Modifiers & 0x3FFF) == (other.Modifiers & 0x3FFF);

    public bool Register(IntPtr window)
    {
        var ok = RegisterHotKey(window, Id, Modifiers, VirtualKey);
        if (!ok)
        {
            Log.Write($"hotkey {Text} could not be registered (error {Marshal.GetLastWin32Error()}); it is used by another program");
        }
        return ok;
    }

    public void Unregister(IntPtr window)
    {
        UnregisterHotKey(window, Id);
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint virtualKey);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr window, int id);
}
