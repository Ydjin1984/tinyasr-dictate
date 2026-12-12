using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace TinyDictate;

/// <summary>
/// Listens to the HID collections of the headset that carry buttons: telephony (page 0x0B) and consumer
/// control (page 0x0C). Vendor-defined collections are ignored on purpose - the Jabra LED/state reports
/// live there, and they would trigger a second press for every real one.
/// </summary>
internal sealed class HeadsetListener : IDisposable
{
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint ShareRead = 0x00000001;
    private const uint ShareWrite = 0x00000002;
    private const uint OpenExisting = 0x00000003;
    private const uint ListPresent = 0;

    private static readonly Guid HidInterfaceGuid = new("4D1E55B2-F16F-11CF-88CB-001111000030");

    private readonly object _gate = new();
    private readonly Dictionary<string, Collection> _open = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Thread> _threads = [];
    private Thread? _watchdog;
    private volatile bool _running;
    private int _disposed;

    /// <summary>A button on a HID collection changed its state.</summary>
    public event Action<HidButtonSpec, bool>? Changed;

    public bool IsRunning => _running;

    public int OpenCollections
    {
        get
        {
            lock (_gate)
            {
                return _open.Count;
            }
        }
    }

    public void Start()
    {
        if (_running)
        {
            return;
        }

        _running = true;
        Scan();

        _watchdog = new Thread(WatchdogLoop) { IsBackground = true, Name = "hid-watch" };
        _watchdog.Start();
    }

    private void WatchdogLoop()
    {
        while (_running)
        {
            Thread.Sleep(5000);
            if (!_running)
            {
                return;
            }

            try
            {
                Scan();
            }
            catch (Exception error)
            {
                Log.Write($"hid watchdog failed: {error.Message}");
            }
        }
    }

    private void Scan()
    {
        foreach (var path in EnumerateHidInterfaces())
        {
            lock (_gate)
            {
                if (_open.ContainsKey(path))
                {
                    continue;
                }
            }

            TryOpen(path);
        }
    }

    private void TryOpen(string path)
    {
        var handle = CreateFileW(path, GenericRead | GenericWrite, ShareRead | ShareWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            return;
        }

        var attributes = new HiddAttributes { Size = (uint)Marshal.SizeOf<HiddAttributes>() };
        if (!HidD_GetAttributes(handle, ref attributes) ||
            !HidD_GetPreparsedData(handle, out var preparsed))
        {
            handle.Dispose();
            return;
        }

        var caps = new HidpCaps { Reserved = new ushort[17] };
        var status = HidP_GetCaps(preparsed, out caps);
        HidD_FreePreparsedData(preparsed);
        if (status < 0)
        {
            handle.Dispose();
            return;
        }

        // Only the collections that actually report buttons.
        if (caps.UsagePage is not (0x0B or 0x0C))
        {
            handle.Dispose();
            return;
        }

        if (caps.InputReportByteLength == 0)
        {
            handle.Dispose();
            return;
        }

        var product = new StringBuilder(128);
        HidD_GetProductString(handle, product, (uint)(product.Capacity * 2));

        var length = caps.InputReportByteLength;
        var collection = new Collection
        {
            Path = path,
            Handle = handle,
            Length = length,
            VendorId = attributes.VendorId,
            ProductId = attributes.ProductId,
            UsagePage = caps.UsagePage,
            Usage = caps.Usage,
            Name = product.ToString(),
            Previous = new byte[length],
        };

        lock (_gate)
        {
            _open[path] = collection;
        }

        var thread = new Thread(() => ReadLoop(collection)) { IsBackground = true, Name = "hid-read" };
        _threads.Add(thread);
        thread.Start();

        Log.Write($"hid: listening on {collection.Name} usage {caps.UsagePage:X2}/{caps.Usage:X4} ({length}-byte reports)");
    }

    private void ReadLoop(Collection collection)
    {
        var buffer = new byte[collection.Length];
        while (_running)
        {
            uint read;
            bool ok;
            lock (collection)
            {
                ok = ReadFile(collection.Handle, buffer, (uint)collection.Length, out read, IntPtr.Zero);
            }

            if (!ok || read == 0)
            {
                lock (_gate)
                {
                    _open.Remove(collection.Path);
                }

                collection.Handle.Dispose();
                if (_running)
                {
                    Log.Write($"hid: read on {collection.Name} stopped (error {Marshal.GetLastWin32Error()})");
                }

                return;
            }

            try
            {
                Parse(collection, buffer, (int)read);
            }
            catch (Exception error)
            {
                Log.Write($"hid: parse failed: {error.Message}");
            }
        }
    }

    /// <summary>Turns the raw report into "this bit went 0 -> 1" / "this bit went 1 -> 0" events.</summary>
    private void Parse(Collection collection, byte[] report, int length)
    {
        if (length < 2)
        {
            return;
        }

        // Keep the telephony reports visible in the log: it is the only way to tell "the button did
        // not send anything" from "we ignored it".
        if (collection.UsagePage == 0x0B)
        {
            Log.Write($"hid: raw {collection.Name} {Convert.ToHexString(report, 0, length)}");
        }

        var reportId = report[0];
        for (var index = 1; index < length; index++)
        {
            var now = report[index];
            var before = collection.Previous[index];
            if (now == before)
            {
                continue;
            }

            var changed = (byte)(now ^ before);
            for (var bit = 0; bit < 8; bit++)
            {
                if ((changed & (1 << bit)) == 0)
                {
                    continue;
                }

                var pressed = (now & (1 << bit)) != 0;
                collection.Previous[index] = now;
                var spec = new HidButtonSpec
                {
                    VendorId = collection.VendorId,
                    ProductId = collection.ProductId,
                    UsagePage = collection.UsagePage,
                    Usage = collection.Usage,
                    ReportId = reportId,
                    // Byte index is counted inside the data, without the leading report id.
                    ByteIndex = index - 1,
                    BitIndex = bit,
                };

                Log.Write($"hid: {collection.Name} report {reportId} byte {index - 1} bit {bit} {(pressed ? "down" : "up")}");
                Changed?.Invoke(spec, pressed);
            }

            collection.Previous[index] = now;
        }
    }

    private static List<string> EnumerateHidInterfaces()
    {
        var guid = HidInterfaceGuid;
        if (CM_Get_Device_Interface_List_SizeW(out var size, ref guid, null, ListPresent) != 0 || size == 0)
        {
            return [];
        }

        var buffer = new char[size];
        if (CM_Get_Device_Interface_ListW(ref guid, null, buffer, size, ListPresent) != 0)
        {
            return [];
        }

        var result = new List<string>();
        var current = new StringBuilder();
        foreach (var character in buffer)
        {
            if (character == '\0')
            {
                if (current.Length > 0)
                {
                    result.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(character);
            }
        }

        if (current.Length > 0)
        {
            result.Add(current.ToString());
        }

        return result;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _running = false;
        lock (_gate)
        {
            foreach (var collection in _open.Values)
            {
                try
                {
                    collection.Handle.Dispose();
                }
                catch
                {
                    // best effort
                }
            }

            _open.Clear();
        }
    }

    private sealed class Collection
    {
        public string Path = "";
        public SafeFileHandle Handle = null!;
        public int Length;
        public ushort VendorId;
        public ushort ProductId;
        public ushort UsagePage;
        public ushort Usage;
        public string Name = "";
        public byte[] Previous = [];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HiddAttributes
    {
        public uint Size;
        public ushort VendorId;
        public ushort ProductId;
        public ushort VersionNumber;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HidpCaps
    {
        public ushort Usage;
        public ushort UsagePage;
        public ushort InputReportByteLength;
        public ushort OutputReportByteLength;
        public ushort FeatureReportByteLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)] public ushort[] Reserved;
        public ushort NumberLinkCollectionNodes;
        public ushort NumberInputButtonCaps;
        public ushort NumberInputValueCaps;
        public ushort NumberInputDataIndices;
        public ushort NumberOutputButtonCaps;
        public ushort NumberOutputValueCaps;
        public ushort NumberOutputDataIndices;
        public ushort NumberFeatureButtonCaps;
        public ushort NumberFeatureValueCaps;
        public ushort NumberFeatureDataIndices;
    }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_Interface_List_SizeW(out uint size, ref Guid interfaceClass, string? devInst, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_Interface_ListW(ref Guid interfaceClass, string? devInst, [Out] char[] buffer, uint bufferLen, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode, IntPtr security, uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadFile(SafeFileHandle file, [Out] byte[] buffer, uint count, out uint read, IntPtr overlapped);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_GetAttributes(SafeFileHandle device, ref HiddAttributes attributes);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_GetPreparsedData(SafeFileHandle device, out IntPtr preparsed);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_FreePreparsedData(IntPtr preparsed);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern int HidP_GetCaps(IntPtr preparsed, out HidpCaps caps);

    [DllImport("hid.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool HidD_GetProductString(SafeFileHandle device, [Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder buffer, uint bufferLength);
}
