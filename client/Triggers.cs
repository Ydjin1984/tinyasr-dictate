using System.Globalization;

namespace TinyDictate;

internal enum TriggerKind
{
    Keyboard,
    Mouse,
    Hid,
}

/// <summary>One physical button on a HID device, addressed as "byte N, bit M of report R".</summary>
internal sealed class HidButtonSpec : IEquatable<HidButtonSpec>
{
    public ushort VendorId { get; init; }
    public ushort ProductId { get; init; }
    public ushort UsagePage { get; init; }
    public ushort Usage { get; init; }
    public byte ReportId { get; init; }
    public int ByteIndex { get; init; }
    public int BitIndex { get; init; }

    public bool Equals(HidButtonSpec? other) =>
        other is not null &&
        VendorId == other.VendorId &&
        ProductId == other.ProductId &&
        UsagePage == other.UsagePage &&
        Usage == other.Usage &&
        ReportId == other.ReportId &&
        ByteIndex == other.ByteIndex &&
        BitIndex == other.BitIndex;

    public override bool Equals(object? obj) => Equals(obj as HidButtonSpec);

    public override int GetHashCode() =>
        HashCode.Combine(VendorId, ProductId, UsagePage, Usage, ReportId, ByteIndex, BitIndex);

    /// <summary>The persistent form: <c>hid:0B0E:0300:0B:0005:2:0:0</c>.</summary>
    public string Serialize() => string.Create(CultureInfo.InvariantCulture,
        $"hid:{VendorId:X4}:{ProductId:X4}:{UsagePage:X2}:{Usage:X4}:{ReportId}:{ByteIndex}:{BitIndex}");

    public static bool TryParse(string text, out HidButtonSpec spec)
    {
        spec = null!;
        var parts = text.Split(':');
        if (parts.Length != 8 || !parts[0].Equals("hid", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            spec = new HidButtonSpec
            {
                VendorId = ushort.Parse(parts[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                ProductId = ushort.Parse(parts[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                UsagePage = ushort.Parse(parts[3], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                Usage = ushort.Parse(parts[4], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                ReportId = byte.Parse(parts[5], CultureInfo.InvariantCulture),
                ByteIndex = int.Parse(parts[6], CultureInfo.InvariantCulture),
                BitIndex = int.Parse(parts[7], CultureInfo.InvariantCulture),
            };
            return true;
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>Anything that can start or stop a recording: a keyboard combo, a mouse button or a headset button.</summary>
internal sealed class Trigger
{
    public TriggerKind Kind { get; init; }
    public string Key { get; init; } = "";
    public string MouseButton { get; init; } = "";
    public HidButtonSpec? Hid { get; init; }

    public string Serialize() => Kind switch
    {
        TriggerKind.Keyboard => "key:" + Key,
        TriggerKind.Mouse => "mouse:" + MouseButton,
        _ => Hid!.Serialize(),
    };

    public static Trigger? TryParse(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        if (text.StartsWith("key:", StringComparison.OrdinalIgnoreCase))
        {
            var key = text[4..].Trim();
            return key.Length == 0 ? null : new Trigger { Kind = TriggerKind.Keyboard, Key = key };
        }

        if (text.StartsWith("mouse:", StringComparison.OrdinalIgnoreCase))
        {
            var button = text[6..].Trim();
            return button.Length == 0 ? null : new Trigger { Kind = TriggerKind.Mouse, MouseButton = button };
        }

        return HidButtonSpec.TryParse(text, out var hid) ? new Trigger { Kind = TriggerKind.Hid, Hid = hid } : null;
    }

    public string Describe() => Kind switch
    {
        TriggerKind.Keyboard => "клавиатура · " + Key,
        TriggerKind.Mouse => "мышь · " + MouseLabel(MouseButton),
        _ => "гарнитура · " + HidLabel(Hid!),
    };

    public static string MouseLabel(string button) => button switch
    {
        "Middle" => "средняя кнопка",
        "XButton1" => "боковая кнопка 1",
        "XButton2" => "боковая кнопка 2",
        _ => button,
    };

    private static string HidLabel(HidButtonSpec spec)
    {
        if (spec.UsagePage == 0x0B)
        {
            // Telephony headset: the hook switch is the "receiver" key on a Jabra-style headset.
            if (spec.Usage == 0x05 && spec.ReportId == 2 && spec.ByteIndex == 0 && spec.BitIndex == 0)
            {
                return "трубочка";
            }

            return $"кнопка телефонии {spec.Usage:X4} (байт {spec.ByteIndex}, бит {spec.BitIndex})";
        }

        if (spec.UsagePage == 0x0C)
        {
            return $"кнопка громкости/mute (байт {spec.ByteIndex}, бит {spec.BitIndex})";
        }

        return $"кнопка HID {spec.VendorId:X4}:{spec.ProductId:X4} · {spec.UsagePage:X2}/{spec.Usage:X4} · байт {spec.ByteIndex}, бит {spec.BitIndex}";
    }
}
