using System.Runtime.InteropServices;

namespace TinyDictate;

/// <summary>Global low-level mouse hook that reports only the buttons a hotkey can reasonably use.</summary>
internal sealed class MouseHook : IDisposable
{
    public const string Middle = "Middle";
    public const string XButton1 = "XButton1";
    public const string XButton2 = "XButton2";

    private const int WhMouseLl = 14;
    private const int WmMButtonDown = 0x0207;
    private const int WmMButtonUp = 0x0208;
    private const int WmXButtonDown = 0x020B;
    private const int WmXButtonUp = 0x020C;

    private const uint LlmhfInjected = 0x01;

    private readonly LowLevelMouseProc _callback;
    private IntPtr _handle;
    private static MouseHook? _current;

    /// <summary>Button name ("Middle", "XButton1", "XButton2") and pressed.</summary>
    public event Action<string, bool>? Button;

    public MouseHook() => _callback = Callback;

    public bool Install()
    {
        if (_handle != IntPtr.Zero)
        {
            return true;
        }

        _current = this;
        _handle = SetWindowsHookEx(WhMouseLl, _callback, IntPtr.Zero, 0);
        if (_handle == IntPtr.Zero)
        {
            Log.Write($"mouse hook failed (error {Marshal.GetLastWin32Error()})");
            _current = null;
            return false;
        }

        Log.Write("mouse hook installed");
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
    }

    private static IntPtr Callback(int code, IntPtr wParam, IntPtr lParam)
    {
        var self = _current;
        if (code >= 0 && self is not null)
        {
            var message = (int)wParam;
            if (message is WmMButtonDown or WmMButtonUp or WmXButtonDown or WmXButtonUp)
            {
                var data = Marshal.PtrToStructure<MsLlHookStruct>(lParam);
                if ((data.Flags & LlmhfInjected) == 0)
                {
                    var down = message is WmMButtonDown or WmXButtonDown;
                    var name = message is WmMButtonDown or WmMButtonUp
                        ? Middle
                        : ((data.MouseData >> 16) & 0xFFFF) switch
                        {
                            1 => XButton1,
                            2 => XButton2,
                            _ => null,
                        };

                    if (name is not null)
                    {
                        try
                        {
                            self.Button?.Invoke(name, down);
                        }
                        catch (Exception error)
                        {
                            Log.Write($"mouse hook handler failed: {error.Message}");
                        }
                    }
                }
            }
        }

        return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MsLlHookStruct
    {
        public Point Point;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public UIntPtr ExtraInfo;
    }

    private delegate IntPtr LowLevelMouseProc(int code, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int hook, LowLevelMouseProc callback, IntPtr module, uint thread);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr handle, int code, IntPtr wParam, IntPtr lParam);
}
