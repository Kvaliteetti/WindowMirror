namespace WindowMirror;

/// <summary>
/// A short description of the source window that can be written into a command line: the program it belongs to
/// (for example "notepad") and/or a part of its title. Window handles and process IDs change from run to run,
/// so they can't be used.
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
    /// The shortest selector that still finds the window with the given title and program among
    /// <paramref name="others"/> (all the other windows): just the program if no other window belongs to it,
    /// otherwise the program plus the shortest part of the title that no other window of that program has.
    /// </summary>
    public static WindowSelector For(string title, string process, IReadOnlyList<(string Title, string Process)> others)
    {
        bool knowsProgram = !string.IsNullOrEmpty(process);

        // Windows that must be told apart from this one: those of the same program (or all, if the program is unknown).
        var rivals = knowsProgram
            ? others.Where(o => string.Equals(o.Process, process, StringComparison.OrdinalIgnoreCase)).ToList()
            : others.ToList();

        if (knowsProgram && rivals.Count == 0) return new WindowSelector { Process = process };

        string fragment = ShortestUniqueFragment(title, rivals.Select(o => o.Title)) ?? title;
        return new WindowSelector { Process = knowsProgram ? process : null, Title = fragment };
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
