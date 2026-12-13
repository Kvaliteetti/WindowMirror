using System.Globalization;
using System.IO;
using System.Text;

namespace WindowMirror;

/// <summary>Command-line options, plus the reverse: building a command line from current settings.</summary>
public sealed class CliOptions
{
    public const double MinOpacity = 0;     // percent (0 = fully transparent)
    public const double MaxOpacity = 100;

    public string? Window { get; private set; }
    /// <summary>The settings from a packed -p code, or null if there was none.</summary>
    public PackedSettings? Packed { get; private set; }

    /// <summary>The regions given on the command line (empty if none were).</summary>
    public List<RegionSpec> Regions { get; } = new();
    public bool Start { get; private set; }
    public bool Edit { get; private set; }
    public bool Help { get; private set; }
    public List<string> Errors { get; } = new();

    public const string Usage =
        "Usage: WindowMirror.exe [options]\n\n" +
        "  -p CODE            All settings in one short code, as made by Copy command. Starts mirroring.\n" +
        "  --window NAME      Source window: the name of its program, such as notepad (the front-most window of\n" +
        "                     that program is used). The window's title, or part of it, also works.\n" +
        "  --region \"name\"    Start a new region. The options below apply to it until the next --region.\n" +
        "                     Options given before the first --region apply to a first region.\n" +
        "  --source X,Y,W,H   Region of the source window's client area to mirror (pixels)\n" +
        "  --scale S          Target size = source region size × S (default 1, e.g. 0.5 or 1.5)\n" +
        "  --position X,Y     Top-left corner of the target on screen (pixels; default: just right of the source region)\n" +
        "  --opacity P        Target opacity in percent, 0 to 100 (default 100)\n" +
        "  --hide-when-inactive  Show the target only while the source window is active\n" +
        "  --start            Start mirroring immediately. If the source window isn't open yet, wait for it\n" +
        "                     (and wait again whenever it has been closed).\n" +
        "  --edit             Start mirroring and open in edit mode\n" +
        "  --help             Show this help\n\n" +
        "Example (two regions of one window):\n" +
        "  WindowMirror.exe --window \"Notepad\" --region \"Top\" --source 0,0,400,100 --scale 1.5 --position 100,100\n" +
        "                   --region \"Bottom\" --source 0,200,400,100 --position 100,400 --start";

    public static CliOptions Parse(IReadOnlyList<string> args)
    {
        var o = new CliOptions();
        int i = 0;

        // Region options apply to the region started by the last --region (or to a first, implicit one).
        RegionSpec? current = null;
        RegionSpec CurrentSpec()
        {
            if (current is null)
            {
                current = new RegionSpec();
                o.Regions.Add(current);
            }
            return current;
        }

        while (i < args.Count)
        {
            string arg = args[i++];
            string name = arg;
            string? inline = null;

            // Accept both "--name value" and "--name=value".
            int eq = arg.IndexOf('=');
            if (arg.StartsWith("--", StringComparison.Ordinal) && eq > 2)
            {
                name = arg[..eq];
                inline = arg[(eq + 1)..];
            }

            string? Value() => inline ?? (i < args.Count ? args[i++] : null);

            switch (name.ToLowerInvariant())
            {
                case "-p":
                case "--packed":
                {
                    string? code = Value();
                    if (string.IsNullOrWhiteSpace(code)) o.Errors.Add("-p needs a code.");
                    else if (PackedSettings.TryDecode(code, out var packed, out var packedError)) o.Packed = packed;
                    else o.Errors.Add(packedError);
                    break;
                }

                case "--window":
                    o.Window = Value();
                    if (string.IsNullOrWhiteSpace(o.Window))
                    {
                        o.Window = null;
                        o.Errors.Add("--window needs a title.");
                    }
                    break;

                case "--region":
                {
                    string? regionName = Value();
                    if (string.IsNullOrWhiteSpace(regionName)) o.Errors.Add("--region needs a name.");

                    current = new RegionSpec { Name = string.IsNullOrWhiteSpace(regionName) ? null : regionName.Trim() };
                    o.Regions.Add(current);
                    break;
                }

                case "--source":
                    if (TryParseRect(Value(), out var src)) CurrentSpec().Source = src;
                    else o.Errors.Add("--source must look like X,Y,W,H (whole numbers, W and H greater than 0).");
                    break;

                case "--scale":
                    if (TryParseScale(Value(), out var scale)) CurrentSpec().Scale = scale;
                    else o.Errors.Add("--scale must be a number greater than 0 (for example 0.5, 1 or 1.5).");
                    break;

                case "--position":
                    if (TryParsePoint(Value(), out var pos)) CurrentSpec().Position = pos;
                    else o.Errors.Add("--position must look like X,Y (whole numbers).");
                    break;

                case "--opacity":
                    if (TryParseOpacity(Value(), out var opacity)) CurrentSpec().Opacity = opacity;
                    else o.Errors.Add("--opacity must be a number from 0 to 100 (percent).");
                    break;

                case "--hide-when-inactive":
                    CurrentSpec().HideWhenInactive = true;
                    break;

                case "--start":
                    o.Start = true;
                    break;

                case "--edit":
                    o.Edit = true;
                    break;

                case "--help":
                case "-h":
                case "/?":
                    o.Help = true;
                    break;

                default:
                    o.Errors.Add($"Unknown option: {arg}");
                    break;
            }
        }

        if (o.Packed is not null) o.Start = true;   // a packed code is what a shortcut runs: it starts mirroring

        return o;
    }

    // ---------- Parsing helpers ----------

    /// <summary>Parses a number; both "1.5" and "1,5" are accepted. Must be finite.</summary>
    public static bool TryParseNumber(string? text, out double value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;

        string normalized = text.Trim().Replace(',', '.');
        return double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
               && double.IsFinite(value);
    }

    /// <summary>Scale factor: any number greater than 0.</summary>
    public static bool TryParseScale(string? text, out double scale) =>
        TryParseNumber(text, out scale) && scale > 0;

    /// <summary>Opacity in percent, from <see cref="MinOpacity"/> to <see cref="MaxOpacity"/>.</summary>
    public static bool TryParseOpacity(string? text, out double opacity) =>
        TryParseNumber(text, out opacity) && opacity >= MinOpacity && opacity <= MaxOpacity;

    public static string FormatScale(double scale) => scale.ToString("0.####", CultureInfo.InvariantCulture);

    public static string FormatOpacity(double opacity) => opacity.ToString("0.##", CultureInfo.InvariantCulture);

    private static bool TryParseRect(string? text, out PxRect rect)
    {
        rect = default;
        if (text is null) return false;

        var parts = text.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length != 4) return false;

        var c = CultureInfo.InvariantCulture;
        if (!int.TryParse(parts[0], NumberStyles.Integer, c, out int x) ||
            !int.TryParse(parts[1], NumberStyles.Integer, c, out int y) ||
            !int.TryParse(parts[2], NumberStyles.Integer, c, out int w) ||
            !int.TryParse(parts[3], NumberStyles.Integer, c, out int h) ||
            w <= 0 || h <= 0)
            return false;

        rect = new PxRect(x, y, w, h);
        return true;
    }

    private static bool TryParsePoint(string? text, out POINT point)
    {
        point = default;
        if (text is null) return false;

        var parts = text.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length != 2) return false;

        var c = CultureInfo.InvariantCulture;
        if (!int.TryParse(parts[0], NumberStyles.Integer, c, out int x) ||
            !int.TryParse(parts[1], NumberStyles.Integer, c, out int y))
            return false;

        point = new POINT(x, y);
        return true;
    }

    // ---------- Building a command line from the current settings ----------

    /// <summary>
    /// The shortest command line: the program plus one packed code that holds the source window and all regions.
    /// (A shortcut's Target field only holds about 260 characters, the program's path included.)
    /// </summary>
    public static string BuildPackedCommandLine(string? exePath, WindowSelector window, IEnumerable<Region> regions)
    {
        string exe = string.IsNullOrEmpty(exePath) ||
                     Path.GetFileName(exePath).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase)
            ? "WindowMirror.exe"
            : exePath;

        string code = PackedSettings.Encode(window, regions.ToList());
        return $"{(exe.Contains(' ') ? $"\"{exe}\"" : exe)} -p {code}";
    }

    /// <summary>Builds a long, readable command line that recreates the current window choice and all regions.</summary>
    public static string BuildCommandLine(string? exePath, WindowSelector window, IEnumerable<Region> regions)
    {
        // Under "dotnet run"/"dotnet app.dll" the process would be dotnet.exe; fall back to the plain name.
        string exe = string.IsNullOrEmpty(exePath) ||
                     Path.GetFileName(exePath).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase)
            ? "WindowMirror.exe"
            : exePath;

        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.Append(exe.Contains(' ') ? $"\"{exe}\"" : exe);
        sb.Append(" --window ").Append(QuoteIfNeeded(window.Process ?? window.Title ?? ""));

        foreach (var r in regions)
        {
            sb.Append(" --region ").Append(Quote(r.Name));
            sb.Append(string.Create(inv, $" --source {r.Source.X},{r.Source.Y},{r.Source.W},{r.Source.H}"));
            sb.Append(" --scale ").Append(FormatScale(r.Scale));
            sb.Append(string.Create(inv, $" --position {r.TargetX},{r.TargetY}"));
            sb.Append(" --opacity ").Append(FormatOpacity(r.Opacity));
            if (r.HideWhenInactive) sb.Append(" --hide-when-inactive");
        }

        sb.Append(" --start");
        return sb.ToString();
    }

    /// <summary>Quotes an argument only if it needs it (it is empty or contains a space or a quote).</summary>
    private static string QuoteIfNeeded(string s) =>
        s.Length > 0 && s.IndexOfAny(new[] { ' ', '\t', '"' }) < 0 ? s : Quote(s);

    /// <summary>Quotes an argument following the standard Windows command-line rules.</summary>
    private static string Quote(string s)
    {
        var sb = new StringBuilder("\"");
        int backslashes = 0;

        foreach (char ch in s)
        {
            if (ch == '\\')
            {
                backslashes++;
                continue;
            }

            if (ch == '"')
                sb.Append('\\', backslashes * 2 + 1).Append('"');   // escape the quote (and any backslashes before it)
            else
                sb.Append('\\', backslashes).Append(ch);

            backslashes = 0;
        }

        sb.Append('\\', backslashes * 2).Append('"');
        return sb.ToString();
    }
}

/// <summary>The settings given for one region on the command line. Anything left out keeps its default.</summary>
public sealed class RegionSpec
{
    public string? Name { get; set; }
    public PxRect? Source { get; set; }
    public double? Scale { get; set; }
    public POINT? Position { get; set; }
    public double? Opacity { get; set; }
    public bool HideWhenInactive { get; set; }
}
