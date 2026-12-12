using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace HidProbe;

/// <summary>
/// One-shot HID sniffer for the Jabra headset.
/// Enumerates every HID collection of the device, dumps its report descriptor,
/// then prints every input report as it arrives (with timestamps) to stdout and to a log file.
/// </summary>
internal static class Program
{
    // ---- win32 surface -------------------------------------------------------

    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint OPEN_EXISTING = 3;
    private const uint CM_GET_DEVICE_INTERFACE_LIST_PRESENT = 0;
    private const uint IOCTL_HID_GET_REPORT_DESCRIPTOR = 0x000B0000;

    private static readonly Guid HidInterfaceGuid = new("4D1E55B2-F16F-11CF-88CB-001111000030");

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_Interface_List_SizeW(out uint size, ref Guid interfaceClass, string? devInst, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_Interface_ListW(ref Guid interfaceClass, string? devInst,
        [Out] char[] buffer, uint bufferLen, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode,
        IntPtr security, uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadFile(SafeFileHandle file, [Out] byte[] buffer, uint count, out uint read, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, IntPtr inBuffer, uint inSize,
        [Out] byte[] outBuffer, uint outSize, out uint returned, IntPtr overlapped);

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

    // ---- sniffer -------------------------------------------------------------

    private static readonly object Gate = new();
    private static StreamWriter? _log;

    private static void Out(string line)
    {
        lock (Gate)
        {
            Console.WriteLine(line);
            Console.Out.Flush();
            try
            {
                _log?.WriteLine(line);
                _log?.Flush();
            }
            catch
            {
                // logging must never take the sniffer down
            }
        }
    }

    private static int Main(string[] args)
    {
        var logPath = Path.Combine(AppContext.BaseDirectory, "hidprobe.log");
        _log = new StreamWriter(new FileStream(logPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
        _log.WriteLine($"# hidprobe started {DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}");

        var filter = args.Length > 0 ? args[0] : "0B0E";
        Out($"# log: {logPath}");
        Out($"# enumerating HID interfaces, vendor filter: {filter}");

        var interfaces = EnumerateHidInterfaces();
        Out($"# {interfaces.Count} HID interface(s) on the system");

        var opened = 0;
        foreach (var path in interfaces)
        {
            var handle = CreateFileW(path, GENERIC_READ | GENERIC_WRITE,
                FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                handle.Dispose();
                Out($"!! cannot open {path} (error {Marshal.GetLastWin32Error()})");
                continue;
            }

            var attributes = new HiddAttributes { Size = (uint)Marshal.SizeOf<HiddAttributes>() };
            if (!HidD_GetAttributes(handle, ref attributes))
            {
                handle.Dispose();
                continue;
            }

            var vendorMatches = attributes.VendorId.ToString("X4").Equals(filter, StringComparison.OrdinalIgnoreCase);
            if (!vendorMatches)
            {
                handle.Dispose();
                continue;
            }

            if (!HidD_GetPreparsedData(handle, out var preparsed))
            {
                Out($"!! no preparsed data for {path}");
                handle.Dispose();
                continue;
            }

            var caps = new HidpCaps { Reserved = new ushort[17] };
            var capsStatus = HidP_GetCaps(preparsed, out caps);
            HidD_FreePreparsedData(preparsed);

            var product = new StringBuilder(128);
            HidD_GetProductString(handle, product, (uint)(product.Capacity * 2));

            Out("");
            Out($"===== device ==================================================");
            Out($"  path        : {path}");
            Out($"  vendor      : 0x{attributes.VendorId:X4}  product: 0x{attributes.ProductId:X4}  version: 0x{attributes.VersionNumber:X4}");
            Out($"  product     : {product}");
            if (capsStatus >= 0)
            {
                Out($"  usage page  : 0x{caps.UsagePage:X2}   usage: 0x{caps.Usage:X4}");
                Out($"  input report: {caps.InputReportByteLength} byte(s)   output: {caps.OutputReportByteLength}   feature: {caps.FeatureReportByteLength}");
                Out($"  collections : {caps.NumberLinkCollectionNodes} link collection node(s)");
            }
            else
            {
                Out($"  HidP_GetCaps failed: {capsStatus}");
            }

            DumpDescriptor(handle);

            var inputLength = caps.InputReportByteLength;
            if (inputLength == 0)
            {
                Out("  (no input reports on this collection)");
                handle.Dispose();
                continue;
            }

            opened++;
            var reader = new Thread(() => ReadLoop(path, handle, inputLength)) { IsBackground = true, Name = "hid-read" };
            reader.Start();
        }

        Out("");
        Out($"# listening on {opened} collection(s). Press the headset button now; Ctrl+C stops (window closes anyway).");
        if (opened == 0)
        {
            Out("!! nothing to listen on - is the headset connected and did it match the vendor filter?");
        }

        var wait = new ManualResetEventSlim(false);
        Console.CancelKeyPress += (_, _) =>
        {
            Out("# stopped by Ctrl+C");
            wait.Set();
        };
        wait.Wait();
        _log?.Dispose();
        return 0;
    }

    private static List<string> EnumerateHidInterfaces()
    {
        var guid = HidInterfaceGuid;
        var status = CM_Get_Device_Interface_List_SizeW(out var size, ref guid, null, CM_GET_DEVICE_INTERFACE_LIST_PRESENT);
        if (status != 0 || size == 0)
        {
            Out($"!! CM_Get_Device_Interface_List_Size failed: {status}");
            return [];
        }

        var buffer = new char[size];
        status = CM_Get_Device_Interface_ListW(ref guid, null, buffer, size, CM_GET_DEVICE_INTERFACE_LIST_PRESENT);
        if (status != 0)
        {
            Out($"!! CM_Get_Device_Interface_List failed: {status}");
            return [];
        }

        var result = new List<string>();
        var current = new StringBuilder();
        foreach (var c in buffer)
        {
            if (c == '\0')
            {
                if (current.Length > 0)
                {
                    result.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(c);
            }
        }

        if (current.Length > 0)
        {
            result.Add(current.ToString());
        }

        return result;
    }

    private static void DumpDescriptor(SafeFileHandle handle)
    {
        var descriptor = new byte[4096];
        if (!DeviceIoControl(handle, IOCTL_HID_GET_REPORT_DESCRIPTOR, IntPtr.Zero, 0, descriptor,
                (uint)descriptor.Length, out var returned, IntPtr.Zero) || returned == 0)
        {
            Out($"  report descriptor: unavailable (error {Marshal.GetLastWin32Error()})");
            return;
        }

        var used = descriptor.Take((int)returned).ToArray();
        Out($"  report descriptor ({used.Length} bytes):");
        Out("    " + Convert.ToHexString(used));
        foreach (var line in DescribeReportDescriptor(used))
        {
            Out("    " + line);
        }
    }

    private static void ReadLoop(string path, SafeFileHandle handle, int length)
    {
        var buffer = new byte[length];
        var tag = ShortTag(path);
        Out($"  [{tag}] reading {length}-byte reports");
        while (true)
        {
            try
            {
                if (!ReadFile(handle, buffer, (uint)length, out var read, IntPtr.Zero) || read == 0)
                {
                    Out($"  [{tag}] read failed or empty (error {Marshal.GetLastWin32Error()}); stopping this collection");
                    return;
                }

                var hex = Convert.ToHexString(buffer, 0, (int)read);
                Out($"{DateTime.Now:HH:mm:ss.fff}  [{tag}]  {hex}");
            }
            catch (Exception error)
            {
                Out($"  [{tag}] exception: {error.Message}");
                return;
            }
        }
    }

    private static string ShortTag(string path)
    {
        // ...\hid#vid_0b0e&pid_0300&mi_03&col02#7&...
        var hash = path.IndexOf("hid#", StringComparison.OrdinalIgnoreCase);
        if (hash < 0)
        {
            return path.Length > 40 ? path[^40..] : path;
        }

        var end = path.IndexOf('#', hash + 4);
        return end < 0 ? path[hash..] : path[hash..end];
    }

    // ---- report descriptor decoder -------------------------------------------

    private sealed record UsageRecord(ushort Page, ushort Id);

    private static List<string> DescribeReportDescriptor(byte[] data)
    {
        var lines = new List<string>();
        var usagePage = 0;
        var usage = 0;
        var usageMinimum = -1;
        var usageMaximum = -1;
        var reportId = 0;
        var reportSize = 0;
        var reportCount = 0;
        var bitOffsets = new Dictionary<int, int>();
        var collectionDepth = 0;
        var pendingUsages = new List<UsageRecord>();

        var i = 0;
        while (i < data.Length)
        {
            var prefix = data[i];
            if (prefix == 0xFE)
            {
                lines.Add($"  (long item, {data.Length - i} bytes left - skipping)");
                break;
            }

            i++;
            var sizeCode = prefix & 0x03;
            var size = sizeCode switch { 0 => 0, 1 => 1, 2 => 2, _ => 4 };

            if (i + size > data.Length)
            {
                break;
            }

            var value = 0u;
            for (var b = 0; b < size; b++)
            {
                value |= (uint)data[i + b] << (8 * b);
            }

            i += size;

            var type = prefix & 0xFC;
            switch (type)
            {
                case 0x04: // Usage Page
                    usagePage = (int)value;
                    break;
                case 0x08: // Usage
                    pendingUsages.Add(new UsageRecord((ushort)usagePage, (ushort)(value & 0xFFFF)));
                    usage = (int)value;
                    break;
                case 0x18: // Usage Minimum
                    usageMinimum = (int)value;
                    break;
                case 0x28: // Usage Maximum
                    usageMaximum = (int)value;
                    break;
                case 0x84: // Report ID
                    reportId = (int)value;
                    break;
                case 0x74: // Report Size
                    reportSize = (int)value;
                    break;
                case 0x94: // Report Count
                    reportCount = (int)value;
                    break;
                case 0x80: // Input
                case 0x90: // Output
                case 0xB0: // Feature
                {
                    var kind = type switch { 0x80 => "Input", 0x90 => "Output", _ => "Feature" };
                    var isConstant = (value & 0x01) == 0;
                    var bits = reportSize * reportCount;
                    bitOffsets.TryGetValue(reportId, out var offset);
                    bitOffsets[reportId] = offset + bits;

                    if (isConstant)
                    {
                        lines.Add($"  rd={reportId} {kind,-7} bits {offset,3}..{offset + bits - 1,-3}  (padding)");
                    }
                    else if (pendingUsages.Count > 0)
                    {
                        foreach (var u in pendingUsages)
                        {
                            var name = ReadableUsage(u.Page, u.Id);
                            lines.Add($"  rd={reportId} {kind,-7} bits {offset,3}..{offset + bits - 1,-3}  page=0x{u.Page:X2} usage=0x{u.Id:X4}  {name}");
                        }
                    }
                    else if (usageMinimum >= 0)
                    {
                        lines.Add($"  rd={reportId} {kind,-7} bits {offset,3}..{offset + bits - 1,-3}  page=0x{usagePage:X2} usage 0x{usageMinimum:X4}..0x{usageMaximum:X4}");
                    }
                    else
                    {
                        lines.Add($"  rd={reportId} {kind,-7} bits {offset,3}..{offset + bits - 1,-3}  page=0x{usagePage:X2} usage=0x{usage:X4}  {ReadableUsage((ushort)usagePage, (ushort)usage)}");
                    }

                    pendingUsages.Clear();
                    usageMinimum = usageMaximum = -1;
                    break;
                }
                case 0xA0: // Collection
                    collectionDepth++;
                    if (collectionDepth == 1)
                    {
                        var collectionUsage = pendingUsages.Count > 0 ? pendingUsages[^1] : new UsageRecord((ushort)usagePage, (ushort)usage);
                        lines.Add($"  collection: page=0x{collectionUsage.Page:X2} usage=0x{collectionUsage.Id:X4}  {ReadableUsage(collectionUsage.Page, collectionUsage.Id)}  (type={value})");
                    }
                    pendingUsages.Clear();
                    usageMinimum = usageMaximum = -1;
                    break;
                case 0xC0: // End Collection
                    collectionDepth--;
                    pendingUsages.Clear();
                    break;
                default:
                    if (type == 0x0C || type == 0x2C || type == 0x3C || type == 0x4C || type == 0x5C ||
                        type == 0x6C || type == 0x7C || type == 0x8C || type == 0x9C || type == 0xAC || type == 0xBC)
                    {
                        // local items: clear after main items only; keep minimal state
                    }
                    break;
            }
        }

        if (lines.Count == 0)
        {
            lines.Add("  (descriptor did not decode)");
        }

        return lines;
    }

    private static string ReadableUsage(ushort page, ushort id)
    {
        return page switch
        {
            0x01 => id switch
            {
                0x02 => "Mouse",
                0x04 => "Joystick",
                0x06 => "Keyboard",
                0x07 => "Keypad",
                0x08 => "Multi-axis controller",
                0x0C => "Consumer control?",
                _ => "",
            },
            0x0B => id switch
            {
                0x01 => "Phone",
                0x02 => "Answering machine",
                0x04 => "Modem",
                0x05 => "Headset (telephony)",
                0x20 => "Hook switch",
                0x21 => "Flash",
                0x22 => "Feature",
                0x2F => "Phone mute",
                0x30 => "Phone mute (2)",
                0xB0 => "Line",
                0xB1 => "Speaker",
                0xB2 => "Microphone",
                _ => "",
            },
            0x0C => id switch
            {
                0x01 => "Consumer control",
                0xE9 => "Volume increment",
                0xEA => "Volume decrement",
                0xCD => "Play/pause",
                0xE2 => "Mute",
                0xCF => "Voice command",
                0x00 => "Undefined",
                _ => "",
            },
            0xFF00 or 0xFF01 or 0xFF02 or 0xFF03 or 0xFF04 => "vendor-defined",
            _ => "",
        };
    }
}
