using System.Runtime.InteropServices;

namespace TinyDictate;

/// <summary>Puts the transcript into whatever window has the focus: clipboard + Ctrl+V, then restores the clipboard.</summary>
internal static class TextInjector
{
    private const uint InputKeyboard = 1;
    private const uint KeyEventKeyUp = 0x0002;
    private const ushort VkControl = 0x11;
    private const ushort VkV = 0x56;

    /// <summary>Must be called on an STA (UI) thread because of the clipboard.</summary>
    public static bool Paste(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var previous = TryGetClipboardText();
        try
        {
            Clipboard.SetText(text);
        }
        catch (Exception error)
        {
            Log.Write($"clipboard write failed: {error.Message}");
            return false;
        }

        Thread.Sleep(60);
        var sent = SendControlV();
        Thread.Sleep(180);

        if (previous is not null)
        {
            try
            {
                Clipboard.SetText(previous);
            }
            catch
            {
                // restoring is best effort
            }
        }
        Log.Write($"pasted {text.Length} chars into the focused window (sendinput={sent})");
        return sent;
    }

    private static string? TryGetClipboardText()
    {
        try
        {
            return Clipboard.ContainsText() ? Clipboard.GetText() : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool SendControlV()
    {
        var inputs = new[]
        {
            Key(VkControl, false),
            Key(VkV, false),
            Key(VkV, true),
            Key(VkControl, true),
        };
        var sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>());
        if (sent != inputs.Length)
        {
            Log.Write($"SendInput sent {sent}/{inputs.Length} events (error {Marshal.GetLastWin32Error()})");
        }
        return sent == inputs.Length;
    }

    private static Input Key(ushort virtualKey, bool up) => new()
    {
        Type = InputKeyboard,
        Union = new InputUnion
        {
            Keyboard = new KeyboardInput
            {
                VirtualKey = virtualKey,
                Scan = 0,
                Flags = up ? KeyEventKeyUp : 0,
                Time = 0,
                ExtraInfo = IntPtr.Zero,
            },
        },
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputUnion Union;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeyboardInput Keyboard;
        [FieldOffset(0)] public HardwareInput Hardware;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort VirtualKey;
        public ushort Scan;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HardwareInput
    {
        public uint Message;
        public ushort ParamL;
        public ushort ParamH;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] inputs, int size);
}
