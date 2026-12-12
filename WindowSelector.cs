namespace WindowMirror;

/// <summary>
/// A short description of the source window that can be written into a command line: the program it belongs to
/// (for example "notepad"). Window handles and process IDs change from run to run, and titles change while a
/// program runs, so the program's name is what identifies the window. (A part of the title is only used when the
/// program's name can't be read, and old packed codes may still contain one.)
/// </summary>
public sealed class WindowSelector
{
    /// <summary>The program's name without ".exe" (not case-sensitive), or null.</summary>
    public string? Process { get; init; }

    /// <summary>A part of the window's title (not case-sensitive), or null.</summary>
    public string? Title { get; init; }

    public bool IsEmpty => Process is null && Title is null;

    /// <summary>For messages: what this selector asks for.</summary>
    public string Describe() => (Process, Title) switch
    {
        ({ } p, { } t) => $"the program \"{p}\" with \"{t}\" in the title",
        ({ } p, null) => $"the program \"{p}\"",
        (null, { } t) => $"\"{t}\" in the title",
        _ => "(nothing)"
    };

    /// <summary>
    /// Finds the window this selector describes: among the windows of the program (if one is given) whose title
    /// contains the fragment (if one is given), the one nearest the front. Returns null if there is none.
    /// </summary>
    public T? Resolve<T>(IEnumerable<T> windows, Func<T, string> title, Func<T, string> process, Func<T, int> zOrder)
        where T : class
    {
        IEnumerable<T> candidates = windows;

        if (Process is not null)
            candidates = candidates.Where(w => string.Equals(process(w), Process, StringComparison.OrdinalIgnoreCase));
        if (Title is not null)
            candidates = candidates.Where(w => title(w).Contains(Title, StringComparison.OrdinalIgnoreCase));

        return candidates.OrderBy(zOrder).FirstOrDefault();
    }

    /// <summary>
    /// How to name the window with the given title and program in a command line: by its program, for example
    /// "notepad". Only if the program can't be read is a part of the title used instead: the shortest part that none
    /// of <paramref name="others"/> (the other windows) contains.
    /// </summary>
    public static WindowSelector For(string title, string process, IReadOnlyList<(string Title, string Process)> others)
    {
        if (!string.IsNullOrEmpty(process)) return new WindowSelector { Process = process };

        string fragment = ShortestUniqueFragment(title, others.Select(o => o.Title)) ?? title;
        return new WindowSelector { Title = fragment };
    }

    /// <summary>
    /// The shortest part of <paramref name="title"/> (at least 3 characters, no space at either end) that none of
    /// the other titles contain, or null if there is none.
    /// </summary>
    private static string? ShortestUniqueFragment(string title, IEnumerable<string> otherTitles)
    {
        var others = otherTitles.ToList();

        for (int length = Math.Min(3, title.Length); length <= title.Length; length++)
        {
            for (int start = 0; start + length <= title.Length; start++)
            {
                string fragment = title.Substring(start, length);
                if (fragment.Length != fragment.Trim().Length) continue;

                if (!others.Any(o => o.Contains(fragment, StringComparison.OrdinalIgnoreCase))) return fragment;
            }
        }
        return null;
    }
}
