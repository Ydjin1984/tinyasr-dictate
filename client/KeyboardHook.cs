using System.Runtime.InteropServices;

namespace TinyDictate;

/// <summary>
/// A global low-level keyboard hook. Unlike RegisterHotKey it also reports the key release, which is what
/// push-to-talk needs, and it does not steal the combination from the focused application.
/// </summary>
internal sealed class KeyboardHook : IDisposable
{
    public const uint ModAlt = 0x0001;
    public const uint ModControl = 0x0002;
    public const uint ModShift = 0x0004;
    public const uint ModWin = 0x0008;

    private const int WhKeyboardLl = 13;
    private const int WmKeyDown = 0x0100;
    private const int WmKeyUp = 0x0101;
    private const int WmSysKeyDown = 0x0104;
    private const int WmSysKeyUp = 0x0105;

    private const uint LlkhfInjected = 0x10;

    private const int VkShift = 0x10;
    private const int VkControl = 0x11;
    private const int VkMenu = 0x12;
    private const int VkLWin = 0x5B;
    private const int VkRWin = 0x5C;

    private readonly LowLevelKeyboardProc _callback;
    private IntPtr _handle;
    private static KeyboardHook? _current;

    /// <summary>Virtual key, modifier mask, pressed.</summary>
    public event Action<int, uint, bool>? Key;

    public KeyboardHook() => _callback = Callback;

    public bool IsInstalled => _handle != IntPtr.Zero;

    public bool Install()
    {
        if (_handle != IntPtr.Zero)
        {
            return true;
        }

        _current = this;
        _handle = SetWindowsHookEx(WhKeyboardLl, _callback, IntPtr.Zero, 0);
        if (_handle == IntPtr.Zero)
        {
            Log.Write($"keyboard hook failed (error {Marshal.GetLastWin32Error()})");
            _current = null;
            return false;
        }

        Log.Write("keyboard hook installed");
        return true;
    }

    public void Dispose()
    {
        if (_handle != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_handle);
            _handle = IntPtr.Zero;
        }

        if (ReferenceEquals(_current, this))
        {
            _current = null;
        }

        _current = null;
    }

    private static IntPtr Callback(int code, IntPtr wParam, IntPtr lParam)
    {
        var self = _current;
        if (code >= 0 && self is not null)
        {
            var message = (int)wParam;
            var data = Marshal.PtrToStructure<KbdLlHookStruct>(lParam);
            var down = message is WmKeyDown or WmSysKeyDown;
            var up = message is WmKeyUp or WmSysKeyUp;
            if ((down || up) && (data.Flags & LlkhfInjected) == 0)
            {
                try
                {
                    self.Key?.Invoke((int)data.VkCode, CurrentModifiers(), down);
                }
                catch (Exception error)
                {
                    Log.Write($"keyboard hook handler failed: {error.Message}");
                }
            }
        }

        return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
    }

    /// <summary>The modifier mask of the moment, read straight from the async key state.</summary>
    public static uint CurrentModifiers()
    {
        uint modifiers = 0;
        if ((GetAsyncKeyState(VkControl) & 0x8000) != 0)
        {
            modifiers |= ModControl;
        }

        if ((GetAsyncKeyState(VkMenu) & 0x8000) != 0)
        {
            modifiers |= ModAlt;
        }

        if ((GetAsyncKeyState(VkShift) & 0x8000) != 0)
        {
            modifiers |= ModShift;
        }

        if ((GetAsyncKeyState(VkLWin) & 0x8000) != 0 || (GetAsyncKeyState(VkRWin) & 0x8000) != 0)
        {
            modifiers |= ModWin;
        }

        return modifiers;
    }

    /// <summary>True when a key may be used bare without breaking normal typing.</summary>
    public static bool IsSafeWithoutModifiers(int virtualKey) =>
        virtualKey is >= 0x70 and <= 0x87 // F1..F24
            or 0x2D or 0x2E or 0x24 or 0x23 or 0x21 or 0x22 // Insert Delete Home End PgUp PgDn
            or 0x13 or 0x91 or 0x2C // Pause ScrollLock PrintScreen
            or 0xB0 or 0xB1 or 0xB2 or 0xB3; // media keys

    [StructLayout(LayoutKind.Sequential)]
    private struct KbdLlHookStruct
    {
        public uint VkCode;
        public uint ScanCode;
        public uint Flags;
        public uint Time;
        public UIntPtr ExtraInfo;
    }

    private delegate IntPtr LowLevelKeyboardProc(int code, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int hook, LowLevelKeyboardProc callback, IntPtr module, uint thread);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr handle, int code, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);
}
