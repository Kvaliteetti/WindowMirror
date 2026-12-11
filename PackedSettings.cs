using System.Text;

namespace WindowMirror;

/// <summary>
/// All settings in one short code, for the -p command-line option (Copy command makes it).
///
/// Layout: a version byte, the window selector, the number of regions, then for each region a flags byte followed by
/// only the values that differ from their defaults. Numbers take one byte when they are small. The bytes are written
/// as URL-safe Base64 without padding, so the code only contains letters, digits, '-' and '_' and needs no quoting.
/// </summary>
public sealed class PackedSettings
{
    private const int FormatVersion = 1;
    private const int MaxRegions = 64;
    private const int MaxTextBytes = 2000;

    // Bits of a region's flags byte: which values are stored (anything else has its default).
    private const int HasName = 1, HasSource = 2, HasScale = 4, HasPosition = 8, HasOpacity = 16, HideFlag = 32;

    private const string Damaged =
        "-p: the code is incomplete or damaged. (A shortcut's Target field cuts off commands that are too long.)";
    private const string Newer = "-p: this code was made by a newer version of Window Mirror.";

    private static readonly UTF8Encoding Utf8 = new(false, true);   // throws on invalid bytes
    private static readonly PxRect DefaultSource = new(0, 0, 400, 300);

    public WindowSelector Window { get; init; } = new();
    public List<RegionSpec> Regions { get; } = new();

    // ---------- Writing ----------

    public static string Encode(WindowSelector window, IReadOnlyList<Region> regions)
    {
        var bytes = new List<byte> { FormatVersion };

        bytes.Add((byte)((window.Process is not null ? 2 : 0) | (window.Title is not null ? 1 : 0)));
        if (window.Process is not null) WriteString(bytes, window.Process);
        if (window.Title is not null) WriteString(bytes, window.Title);

        WriteUInt(bytes, (uint)regions.Count);
        for (int i = 0; i < regions.Count; i++)
        {
            var r = regions[i];

            int flags = 0;
            if (r.Name != $"Region {i + 1}") flags |= HasName;
            if (r.Source != DefaultSource) flags |= HasSource;
            if (Math.Abs(r.Scale - 1) > 1e-9) flags |= HasScale;
            if (r.TargetPositionCustom) flags |= HasPosition;   // otherwise the default spot is worked out at launch
            if (Math.Abs(r.Opacity - 100) > 1e-9) flags |= HasOpacity;
            if (r.HideWhenInactive) flags |= HideFlag;
            bytes.Add((byte)flags);

            if ((flags & HasName) != 0) WriteString(bytes, r.Name);
            if ((flags & HasSource) != 0)
            {
                WriteInt(bytes, r.Source.X);
                WriteInt(bytes, r.Source.Y);
                WriteUInt(bytes, (uint)r.Source.W);
                WriteUInt(bytes, (uint)r.Source.H);
            }
            if ((flags & HasScale) != 0) WriteUInt(bytes, (uint)Math.Round(r.Scale * 10000));
            if ((flags & HasPosition) != 0)
            {
                WriteInt(bytes, r.TargetX);
                WriteInt(bytes, r.TargetY);
            }
            if ((flags & HasOpacity) != 0) WriteUInt(bytes, (uint)Math.Round(r.Opacity * 100));
        }

        return Convert.ToBase64String(bytes.ToArray()).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static void WriteUInt(List<byte> bytes, uint value)
    {
        while (value >= 0x80)
        {
            bytes.Add((byte)(value | 0x80));
            value >>= 7;
        }
        bytes.Add((byte)value);
    }

    /// <summary>Signed numbers are "zigzag" coded so that small negative numbers are short too.</summary>
    private static void WriteInt(List<byte> bytes, int value) => WriteUInt(bytes, (uint)((value << 1) ^ (value >> 31)));

    private static void WriteString(List<byte> bytes, string text)
    {
        var data = Utf8.GetBytes(text);
        WriteUInt(bytes, (uint)data.Length);
        bytes.AddRange(data);
    }

    // ---------- Reading ----------

    public static bool TryDecode(string code, out PackedSettings? settings, out string error)
    {
        settings = null;
        error = "";

        try
        {
            settings = Decode(code);
            return true;
        }
        catch (FormatException ex)
        {
            error = ex.Message.StartsWith("-p:", StringComparison.Ordinal) ? ex.Message : Damaged;
        }
        catch (ArgumentException)
        {
            error = Damaged;   // e.g. text that isn't valid UTF-8
        }
        return false;
    }

    private static PackedSettings Decode(string code)
    {
        string text = code.Trim().Replace('-', '+').Replace('_', '/');
        text = text.PadRight(text.Length + (4 - text.Length % 4) % 4, '=');
        var reader = new Reader(Convert.FromBase64String(text));   // FormatException if it isn't valid Base64

        int version = reader.Byte();
        if (version > FormatVersion) throw new FormatException(Newer);
        if (version != FormatVersion) throw new FormatException(Damaged);

        int kind = reader.Byte();
        string? process = (kind & 2) != 0 ? reader.String() : null;
        string? title = (kind & 1) != 0 ? reader.String() : null;
        var settings = new PackedSettings { Window = new WindowSelector { Process = process, Title = title } };

        uint count = reader.UInt();
        if (count > MaxRegions) throw new FormatException(Damaged);

        for (uint i = 0; i < count; i++)
        {
            int flags = reader.Byte();
            var spec = new RegionSpec { HideWhenInactive = (flags & HideFlag) != 0 };

            if ((flags & HasName) != 0) spec.Name = reader.String();
            if ((flags & HasSource) != 0)
            {
                int x = reader.Int(), y = reader.Int();
                uint w = reader.UInt(), h = reader.UInt();
                if (w == 0 || h == 0 || w > 100000 || h > 100000) throw new FormatException(Damaged);
                spec.Source = new PxRect(x, y, (int)w, (int)h);
            }
            if ((flags & HasScale) != 0)
            {
                double scale = reader.UInt() / 10000.0;
                if (scale <= 0) throw new FormatException(Damaged);
                spec.Scale = scale;
            }
            if ((flags & HasPosition) != 0) spec.Position = new POINT(reader.Int(), reader.Int());
            if ((flags & HasOpacity) != 0)
            {
                double opacity = reader.UInt() / 100.0;
                if (opacity < CliOptions.MinOpacity || opacity > CliOptions.MaxOpacity) throw new FormatException(Damaged);
                spec.Opacity = opacity;
            }

            settings.Regions.Add(spec);
        }

        if (reader.Remaining != 0) throw new FormatException(Damaged);   // data left over
        return settings;
    }

    private sealed class Reader
    {
        private readonly byte[] _data;
        private int _position;

        public Reader(byte[] data) => _data = data;

        public int Remaining => _data.Length - _position;

        public int Byte()
        {
            if (_position >= _data.Length) throw new FormatException(Damaged);   // the code ended too early
            return _data[_position++];
        }

        public uint UInt()
        {
            uint result = 0;
            for (int shift = 0; shift <= 28; shift += 7)
            {
                int b = Byte();
                result |= (uint)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) return result;
            }
            throw new FormatException(Damaged);
        }

        public int Int()
        {
            uint value = UInt();
            return (int)(value >> 1) ^ -(int)(value & 1);
        }

        public string String()
        {
            uint length = UInt();
            if (length > MaxTextBytes || length > Remaining) throw new FormatException(Damaged);

            string text = Utf8.GetString(_data, _position, (int)length);
            _position += (int)length;
            return text;
        }
    }
}
