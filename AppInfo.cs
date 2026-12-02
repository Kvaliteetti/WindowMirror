using System.Reflection;

namespace WindowMirror;

/// <summary>Name, version and project links, kept in one place (the About window reads them from here).</summary>
public static class AppInfo
{
    public const string Name = "Window Mirror";
    public const string RepositoryUrl = "https://github.com/Kvaliteetti/WindowMirror";
    public const string LicenseName = "MIT";

    /// <summary>Version as set by &lt;Version&gt; in the project file, e.g. "1.0.0".</summary>
    public static string Version
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            return v is null ? "unknown" : $"{v.Major}.{v.Minor}.{v.Build}";
        }
    }
}
