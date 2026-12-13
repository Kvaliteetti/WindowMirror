using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;

namespace WindowMirror;

public partial class MainWindow : Window
{
    private sealed record WindowItem(IntPtr Hwnd, string Title, string Process, int ZOrder);   // ZOrder: 0 = in front

    private const int MaxTargetSize = 16384;   // sanity limit for the target width/height, in pixels

    private readonly ObservableCollection<Region> _regions = new();   // always at least one
    private readonly SourceFrameWindow _sourceFrame = new();          // source region marker (blue, edit mode only)
    private readonly DispatcherTimer _monitor = new() { Interval = TimeSpan.FromMilliseconds(300) };

    private Region? _active;           // the region whose values the fields currently show
    private IntPtr _ownHwnd;
    private IntPtr _sourceHwnd;
    private bool _mirroring;
    private bool _editing;
    private bool _loadingFields;       // true while the program itself writes the fields (not the user)
    private bool _settingTargetPos;    // true while the program itself writes the target position fields
    private bool _changingRegions;     // true while the region list is being replaced (selection events are ignored)
    private bool _refreshing;          // true while the window list is being rebuilt (selection events are ignored)
    private bool _suppressAutoStart;   // true while the program itself changes the selected window (command line)
    private bool _needsStart;          // the source window is minimized: (re)start mirroring once it is restored
    private int _startAttempts;        // failed restart attempts after a restore
    private string _startNote = "";    // remarks from the last start, e.g. a source region that is partly outside the window
    private IntPtr _foregroundHook;    // WinEvent hook: tells us at once when the active window changes
    private NativeMethods.WinEventDelegate? _foregroundProc;   // kept in a field so it isn't garbage-collected

    // Waiting for the source window: if the command line names a program that isn't open yet (or has been closed),
    // a timer looks for it once a second and starts mirroring as soon as it appears.
    private readonly DispatcherTimer _watchTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private Func<IEnumerable<WindowItem>, WindowItem?>? _watchFinder;   // finds the watched window; null = not watching
    private string _watchText = "";    // what is being waited for, for messages
    private bool _watchEdit;           // open edit mode when the window is found (--edit); only the first time

    /// <summary>The region selected in the drop-down.</summary>
    private Region Current => (RegionCombo.SelectedItem as Region) ?? _regions[0];

    public MainWindow()
    {
        InitializeComponent();

        _monitor.Tick += Monitor_Tick;
        _watchTimer.Tick += WatchTick;
        _sourceFrame.UserRectChanged += SourceFrameMoved;
        _sourceFrame.Bounds = () => TryGetSourceBounds(out var b) ? (PxRect?)b : null;   // keep the blue frame inside the source window

        // Number fields: apply when Enter is pressed or the field loses focus (only while mirroring).
        foreach (var box in new[] { SrcX, SrcY, SrcW, SrcH, DstX, DstY, ScaleBox, OpacityBox })
        {
            box.LostKeyboardFocus += (_, _) => CommitFields();
            box.KeyDown += (_, e) => { if (e.Key == Key.Enter) CommitFields(); };
        }

        // Until the target position is set by hand (typing, dragging, --position), it defaults to just right of the
        // source region. That default is only recalculated while nothing is mirrored: once mirroring is on, changing
        // the source region (typing or dragging its frame) never moves the target.
        foreach (var box in new[] { SrcX, SrcY, SrcW, SrcH })
            box.TextChanged += (_, _) =>
            {
                if (_mirroring || _loadingFields) return;
                if (TryReadRect(SrcX, SrcY, SrcW, SrcH, out var src)) UpdateDefaultTargetPosition(Current, src);
            };
        foreach (var box in new[] { DstX, DstY })
            box.TextChanged += (_, _) =>
            {
                if (!_settingTargetPos && !_loadingFields) Current.TargetPositionCustom = true;
            };

        // There is always at least one region.
        var first = CreateRegion("Region 1");
        _regions.Add(first);
        RegionCombo.ItemsSource = _regions;
        RegionCombo.SelectedItem = first;   // the selection handler loads its values into the fields
        UpdateRegionButtons();

        Loaded += (_, _) =>
        {
            _ownHwnd = new WindowInteropHelper(this).Handle;
            // The "Hide when window is inactive" option needs to know right away when another window becomes active.
            _foregroundProc = (_, _, _, _, _, _, _) => UpdateTargetVisibility();
            _foregroundHook = NativeMethods.SetWinEventHook(
                NativeMethods.EVENT_SYSTEM_FOREGROUND, NativeMethods.EVENT_SYSTEM_FOREGROUND,
                IntPtr.Zero, _foregroundProc, 0, 0, NativeMethods.WINEVENT_OUTOFCONTEXT);

            RefreshWindows();
            ApplyCommandLine();
        };
        Closed += (_, _) =>
        {
            if (_foregroundHook != IntPtr.Zero) NativeMethods.UnhookWinEvent(_foregroundHook);
            _monitor.Stop();
            _watchTimer.Stop();
            foreach (var r in _regions) r.Overlay.Close();
            _sourceFrame.Close();
        };
    }

    // ---------- Regions ----------

    private Region CreateRegion(string name)
    {
        var region = new Region(name);
        region.Overlay.UserRectChanged += r => OverlayMoved(region, r);
        region.Overlay.SelectRequested += () =>
        {
            // Edit mode: clicking another region's target selects that region. The switch happens after the click has
            // been fully handled, because it changes the very window that was clicked (and shows the frames over it).
            Dispatcher.InvokeAsync(() =>
            {
                if (_editing && _regions.Contains(region)) RegionCombo.SelectedItem = region;
            });
        };
        return region;
    }

    /// <summary>The first "Region N" name that no region uses yet.</summary>
    private string NextRegionName()
    {
        for (int n = _regions.Count + 1; ; n++)
        {
            string name = $"Region {n}";
            if (!_regions.Any(r => string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase))) return name;
        }
    }

    private static string UniqueName(string wanted, IEnumerable<Region> existing)
    {
        var names = existing.Select(r => r.Name).ToList();
        if (!names.Contains(wanted, StringComparer.OrdinalIgnoreCase)) return wanted;

        for (int n = 2; ; n++)
        {
            string candidate = $"{wanted} ({n})";
            if (!names.Contains(candidate, StringComparer.OrdinalIgnoreCase)) return candidate;
        }
    }

    private void UpdateRegionButtons() => DeleteRegionButton.IsEnabled = _regions.Count > 1;

    private void RegionCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_changingRegions || RegionCombo.SelectedItem is not Region next) return;

        // Keep what was typed for the region we are leaving (ignored if it isn't valid).
        if (_active is not null && _active != next && _regions.Contains(_active)) ReadFields(_active, out _);

        _active = next;
        LoadFields(next);
        UpdateRegionButtons();

        if (_editing)
        {
            RefreshEditedRegion();               // edit mode follows the selected region
            next.Overlay.BringTargetToFront();   // its target and orange frame go in front, so they are seen at once
        }
    }

    private void NewRegion_Click(object sender, RoutedEventArgs e)
    {
        var template = Current;
        ReadFields(template, out _);   // take over what is typed first

        // The new region starts as a copy of the selected one, with its target moved a little so it doesn't
        // sit exactly on top of the original.
        var region = CreateRegion(NextRegionName());
        region.Source = template.Source;
        region.Scale = template.Scale;
        region.Opacity = template.Opacity;
        region.HideWhenInactive = template.HideWhenInactive;
        region.TargetX = template.TargetX + 40;
        region.TargetY = template.TargetY + 40;
        region.TargetPositionCustom = true;

        _regions.Add(region);
        RegionCombo.SelectedItem = region;   // the selection handler loads it (and follows it in edit mode)
        UpdateRegionButtons();

        if (_mirroring) ApplyAndReport();    // start the new target right away
        else SetStatus($"Added \"{region.Name}\".");
    }

    private void RenameRegion_Click(object sender, RoutedEventArgs e)
    {
        var region = Current;
        var dialog = new RenameWindow(region.Name,
            name => _regions.Any(r => r != region && string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            Owner = this
        };

        if (dialog.ShowDialog() == true) region.Name = dialog.RegionName;
    }

    private void DeleteRegion_Click(object sender, RoutedEventArgs e)
    {
        if (_regions.Count <= 1) return;

        var region = Current;
        var answer = MessageBox.Show(this, $"Delete region \"{region.Name}\"?", "Delete region",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;

        int index = _regions.IndexOf(region);
        var next = _regions[index == 0 ? 1 : index - 1];

        RegionCombo.SelectedItem = next;   // switch first: the handler also moves edit mode to the other region
        _regions.Remove(region);
        region.Overlay.Close();
        UpdateRegionButtons();
        SetStatus($"Deleted \"{region.Name}\".");
    }

    /// <summary>Replaces all regions (used for the regions given on the command line).</summary>
    private void ReplaceRegions(IReadOnlyList<RegionSpec> specs)
    {
        var created = new List<Region>();
        foreach (var spec in specs)
        {
            var region = CreateRegion(UniqueName(spec.Name ?? $"Region {created.Count + 1}", created));
            if (spec.Source is { } source) region.Source = source;
            if (spec.Scale is { } scale) region.Scale = scale;
            if (spec.Opacity is { } opacity) region.Opacity = opacity;
            if (spec.Position is { } pos)
            {
                region.TargetX = pos.X;
                region.TargetY = pos.Y;
                region.TargetPositionCustom = true;
            }
            region.HideWhenInactive = spec.HideWhenInactive;
            created.Add(region);
        }

        _changingRegions = true;
        try
        {
            foreach (var old in _regions) old.Overlay.Close();
            _regions.Clear();
            foreach (var region in created) _regions.Add(region);
        }
        finally
        {
            _changingRegions = false;
        }

        _active = null;
        RegionCombo.SelectedItem = created[0];   // loads its values into the fields
        UpdateRegionButtons();
    }

    // ---------- Fields <-> region ----------

    /// <summary>Shows a region's values in the fields.</summary>
    private void LoadFields(Region r)
    {
        _loadingFields = true;
        try
        {
            WriteRect(SrcX, SrcY, SrcW, SrcH, r.Source);
            DstX.Text = r.TargetX.ToString();
            DstY.Text = r.TargetY.ToString();
            ScaleBox.Text = CliOptions.FormatScale(r.Scale);
            OpacityBox.Text = CliOptions.FormatOpacity(r.Opacity);
            HideWhenInactiveBox.IsChecked = r.HideWhenInactive;
        }
        finally
        {
            _loadingFields = false;
        }
    }

    /// <summary>
    /// Takes what is typed in the fields over into a region. Returns false (and changes nothing) if a field
    /// doesn't hold a valid value.
    /// </summary>
    private bool ReadFields(Region r, out string error)
    {
        error = "";

        if (!TryReadRect(SrcX, SrcY, SrcW, SrcH, out var src))
        {
            error = "Source: X, Y, Width and Height must be whole numbers (Width/Height > 0).";
            return false;
        }
        if (!TryReadPoint(DstX, DstY, out var pos))
        {
            error = "Target: X and Y must be whole numbers.";
            return false;
        }
        if (!CliOptions.TryParseScale(ScaleBox.Text, out double scale))
        {
            error = "Scale must be a number greater than 0 (for example 0.5, 1 or 1.5).";
            return false;
        }
        if (!CliOptions.TryParseOpacity(OpacityBox.Text, out double opacity))
        {
            error = "Opacity must be a number from 0 to 100 (percent).";
            return false;
        }

        r.Source = src;
        r.TargetX = pos.X;
        r.TargetY = pos.Y;
        r.Scale = scale;
        r.Opacity = opacity;
        r.HideWhenInactive = HideWhenInactiveBox.IsChecked == true;
        return true;
    }

    private void WritePositionFields(Region r)
    {
        _settingTargetPos = true;
        try
        {
            DstX.Text = r.TargetX.ToString();
            DstY.Text = r.TargetY.ToString();
        }
        finally
        {
            _settingTargetPos = false;
        }
    }

    // ---------- Command line ----------

    private void ApplyCommandLine()
    {
        var opts = CliOptions.Parse(Environment.GetCommandLineArgs().Skip(1).ToList());

        if (opts.Help)
        {
            MessageBox.Show(CliOptions.Usage, "Window Mirror – command line");
            Close();
            return;
        }

        // Regions given one by one win over those inside a packed -p code.
        var specs = opts.Regions.Count > 0 ? opts.Regions : opts.Packed?.Regions;
        if (specs is { Count: > 0 }) ReplaceRegions(specs);

        // The window: --window wins over the one inside a packed code. Either way it is described by a "finder" that
        // can look for the window again later (if it isn't open yet, or has been closed).
        Func<IEnumerable<WindowItem>, WindowItem?>? finder = null;
        string wanted = "";
        if (opts.Window is not null)
        {
            // The name of the program first ("notepad" or "notepad.exe"): its front-most window is used.
            string program = opts.Window.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? opts.Window[..^4] : opts.Window;
            var byProgram = new WindowSelector { Process = program };
            string byTitle = opts.Window;
            wanted = $"\"{byTitle}\"";

            finder = list =>
                byProgram.Resolve(list, i => i.Title, i => i.Process, i => i.ZOrder) ??
                // Older commands name the window by its title instead: the exact title, else a part of it.
                list.FirstOrDefault(i => string.Equals(i.Title, byTitle, StringComparison.OrdinalIgnoreCase)) ??
                list.FirstOrDefault(i => i.Title.Contains(byTitle, StringComparison.OrdinalIgnoreCase));
        }
        else if (opts.Packed is { Window.IsEmpty: false } packed)
        {
            var selector = packed.Window;
            wanted = selector.Describe();
            finder = list => selector.Resolve(list, i => i.Title, i => i.Process, i => i.ZOrder);
        }

        var match = finder?.Invoke((IEnumerable<WindowItem>)WindowCombo.ItemsSource);
        if (match is not null)
        {
            _suppressAutoStart = true;   // selecting the window must not start mirroring unless --start/--edit/-p says so
            try { WindowCombo.SelectedItem = match; }
            finally { _suppressAutoStart = false; }
        }

        // Problems are reported and block auto-start; values that were valid are still filled in.
        // A window that isn't open yet is no problem when mirroring is meant to start: it is waited for.
        bool watch = finder is not null && (opts.Start || opts.Edit);
        var problems = new List<string>(opts.Errors);
        if (finder is not null && match is null && !watch) problems.Add($"No open window matches {wanted}.");
        if (problems.Count > 0)
        {
            SetStatus(string.Join(" ", problems));
            return;
        }

        if (watch)
        {
            // Keep an eye on the window: wait for it if it isn't open yet, and again whenever it has been closed.
            _watchFinder = finder;
            _watchText = wanted;
            _watchEdit = opts.Edit;
            UpdateStartStopButton();

            if (match is null)
            {
                _watchTimer.Start();
                SetStatus($"Waiting for {wanted} to open…");
                return;
            }
        }

        if (opts.Edit)
        {
            _watchEdit = false;
            EditToggle.IsChecked = true;     // the Checked handler starts mirroring and reports problems
        }
        else if (opts.Start) ApplyAndReport();
    }

    /// <summary>
    /// Default target position of a region: just right of its source region on screen, top edges aligned.
    /// Applies only until the position has been set by hand.
    /// </summary>
    private void UpdateDefaultTargetPosition(Region r, PxRect src)
    {
        if (r.TargetPositionCustom) return;
        if (WindowCombo.SelectedItem is not WindowItem item) return;
        if (NativeMethods.IsIconic(item.Hwnd)) return;

        var origin = new POINT(0, 0);   // the source window's client-area origin, in screen pixels
        if (!NativeMethods.ClientToScreen(item.Hwnd, ref origin)) return;

        const int gap = 8;
        r.TargetX = origin.X + src.X + src.W + gap;
        r.TargetY = origin.Y + src.Y;
        if (r == _active) WritePositionFields(r);
    }

    private void UpdateAllDefaultTargetPositions()
    {
        ReadFields(Current, out _);   // best effort: take over what is typed
        foreach (var r in _regions) UpdateDefaultTargetPosition(r, r.Source);
    }

    private void CopyCommand_Click(object sender, RoutedEventArgs e)
    {
        RefreshWindows();   // the other windows are needed to tell this one apart, so make the list current

        if (WindowCombo.SelectedItem is not WindowItem item)
        {
            SetStatus("Select a source window first.");
            return;
        }
        if (!ReadFields(Current, out var error))
        {
            SetStatus(error);
            return;
        }

        // A shortcut's Target field holds only about 260 characters, so the short packed form is the default.
        // Holding Shift gives the long form with every option written out.
        string command = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)
            ? CliOptions.BuildCommandLine(Environment.ProcessPath, SelectorFor(item), _regions)
            : CliOptions.BuildPackedCommandLine(Environment.ProcessPath, SelectorFor(item), _regions);
        CommandBox.Text = command;
        CommandBox.Visibility = Visibility.Visible;

        try
        {
            Clipboard.SetText(command);
            SetStatus($"Command copied to the clipboard ({command.Length} characters)." +
                      (command.Length > 259 ? " That is more than a shortcut's Target field holds (about 260)." : ""));
        }
        catch (Exception)
        {
            SetStatus("Couldn't access the clipboard. Select the text above and copy it manually.");
        }
    }

    /// <summary>
    /// The shortest description of a window that still finds it again: its program, plus a part of its title if the
    /// program has several windows.
    /// </summary>
    private WindowSelector SelectorFor(WindowItem item)
    {
        var others = ((IEnumerable<WindowItem>)WindowCombo.ItemsSource)
            .Where(i => i.Hwnd != item.Hwnd)
            .Select(i => (i.Title, i.Process))
            .ToList();

        return WindowSelector.For(item.Title, item.Process, others);
    }

    // ---------- Source window list ----------

    /// <summary>The windows that can be mirrored, front to back: visible, with a title, not cloaked.</summary>
    private List<WindowItem> EnumerateWindows()
    {
        var items = new List<WindowItem>();
        var programs = new Dictionary<uint, string>();   // process ID -> program name, looked up once per program
        int zOrder = 0;                                   // EnumWindows lists the windows front to back

        NativeMethods.EnumWindows((h, _) =>
        {
            if (h == _ownHwnd || h == _sourceFrame.Handle) return true;
            if (!NativeMethods.IsWindowVisible(h)) return true;

            // Skip "cloaked" windows (e.g. suspended UWP apps, windows on other virtual desktops).
            if (NativeMethods.DwmGetWindowAttribute(h, NativeMethods.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0
                && cloaked != 0) return true;

            // Our own target and frame windows have no title, so they never show up here.
            string title = NativeMethods.GetTitle(h);
            if (title.Length > 0) items.Add(new WindowItem(h, title, ProgramNameOf(h, programs), zOrder++));
            return true;
        }, IntPtr.Zero);

        return items;
    }

    private void RefreshWindows()
    {
        var items = EnumerateWindows();

        var previous = (WindowCombo.SelectedItem as WindowItem)?.Hwnd;
        var sorted = items.OrderBy(i => i.Title, StringComparer.CurrentCultureIgnoreCase).ToList();

        _refreshing = true;   // replacing the list and restoring the selection is not a choice made by the user
        try
        {
            WindowCombo.ItemsSource = sorted;

            if (previous is not null)
                WindowCombo.SelectedItem = sorted.FirstOrDefault(i => i.Hwnd == previous);
        }
        finally
        {
            _refreshing = false;
        }

        UpdateSourceInfo();
    }

    /// <summary>The name of the program a window belongs to, without ".exe" (empty if it can't be read).</summary>
    private static string ProgramNameOf(IntPtr window, Dictionary<uint, string> cache)
    {
        NativeMethods.GetWindowThreadProcessId(window, out uint processId);
        if (processId == 0) return "";
        if (cache.TryGetValue(processId, out var known)) return known;

        string name;
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById((int)processId);
            name = process.ProcessName;
        }
        catch (Exception)
        {
            name = "";   // the program ended meanwhile, or can't be inspected
        }

        cache[processId] = name;
        return name;
    }

    /// <summary>The window list is rebuilt every time the dropdown is opened, so it is always current.</summary>
    private void WindowCombo_DropDownOpened(object? sender, EventArgs e) => RefreshWindows();

    private void WindowCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshing) return;
        if (!_suppressAutoStart) CancelWatch();   // choosing a window yourself ends any waiting

        UpdateSourceInfo();
        UpdateAllDefaultTargetPositions();   // a newly chosen window gets the default spots right of its source regions

        // Picking a window starts mirroring right away (and switches the mirror if another window was mirrored).
        if (!_suppressAutoStart && WindowCombo.SelectedItem is WindowItem item && (!_mirroring || item.Hwnd != _sourceHwnd))
            ApplyAndReport();
    }

    /// <summary>
    /// Shows the selected window's client size in the header of the source group, for example
    /// "Source region (1920 × 1080 px)".
    /// </summary>
    private void UpdateSourceInfo()
    {
        string? info = null;

        if (WindowCombo.SelectedItem is WindowItem item)
        {
            if (NativeMethods.IsIconic(item.Hwnd))
                info = "Window is minimized";
            else if (NativeMethods.GetClientRect(item.Hwnd, out var c))
                info = $"{c.Right - c.Left} × {c.Bottom - c.Top} px";
        }

        SourceGroup.Header = info is null ? "Source region" : $"Source region ({info})";
    }

    // ---------- Start / stop ----------

    /// <summary>Starts (or updates) the mirror of every region. Nothing is started if any region is invalid.</summary>
    private bool TryStart(out string error)
    {
        error = "";

        if (WindowCombo.SelectedItem is not WindowItem item)
        {
            error = "Select a source window first.";
            return false;
        }
        if (NativeMethods.IsIconic(item.Hwnd))
        {
            // A minimized window has no client area to mirror. Remember it; the monitor timer starts
            // mirroring as soon as the window is restored.
            _sourceHwnd = item.Hwnd;
            _needsStart = true;
            _startAttempts = 0;
            _monitor.Start();
            UpdateStartStopButton();   // waiting for the restore counts as "on": the button offers Stop
            error = "Source window is minimized. Mirroring will start when it is restored.";
            return false;
        }

        // Take over what is typed for the selected region; the other regions keep their stored values.
        if (!ReadFields(Current, out error)) return false;

        if (!_mirroring)
        {
            // Starting from idle: the source window may have moved since it was selected.
            foreach (var r in _regions) UpdateDefaultTargetPosition(r, r.Source);
        }

        // Check every region before starting anything, so a bad region never leaves a half-started mirror.
        // A source region that reaches outside the window is not an error: only the part inside is shown and the
        // rest of the target stays black. It is just mentioned in the status line.
        bool haveClient = NativeMethods.GetClientRect(item.Hwnd, out var c);
        var client = new PxRect(0, 0, c.Right - c.Left, c.Bottom - c.Top);
        var notes = new List<string>();
        foreach (var r in _regions)
        {
            if (r.Source.W * r.Scale > MaxTargetSize || r.Source.H * r.Scale > MaxTargetSize)
            {
                error = $"Region \"{r.Name}\": the target would be larger than {MaxTargetSize} px. Use a smaller scale.";
                return false;
            }

            if (!haveClient) continue;
            var visible = r.Source.Intersect(client);
            if (visible.IsEmpty)
                notes.Add($"Region \"{r.Name}\": the source region is outside the window.");
            else if (visible != r.Source)
                notes.Add($"Region \"{r.Name}\": part of the source region is outside the window, so that part is black.");
        }
        _startNote = string.Join(" ", notes);

        _sourceHwnd = item.Hwnd;
        foreach (var r in _regions)
        {
            r.Overlay.SetVisible(ShouldShowTarget(r, item.Hwnd));   // decided before placing it, so it never flashes
            r.Overlay.SetOpacity(r.Opacity);

            int hr = r.Overlay.Start(_sourceHwnd, r.Source, TargetRect(r));
            if (hr != 0)
            {
                StopMirroring();
                error = $"DWM call failed (HRESULT 0x{hr:X8}) for region \"{r.Name}\".";
                return false;
            }
        }

        _mirroring = true;
        _needsStart = false;
        _monitor.Start();
        UpdateStartStopButton();
        UpdateSourceInfo();
        return true;
    }

    /// <summary>One button for both actions: Start while idle, Stop while mirroring (or waiting for a restore).</summary>
    private void StartStop_Click(object sender, RoutedEventArgs e)
    {
        if (_mirroring || _needsStart || _watchFinder is not null)
        {
            CancelWatch();   // Stop also ends any waiting for the window
            StopMirroring();
            SetStatus("Stopped.");
        }
        else
        {
            ApplyAndReport();
        }
    }

    private void UpdateStartStopButton() =>
        StartStopButton.Content = _mirroring || _needsStart || _watchFinder is not null ? "Stop" : "Start";

    /// <summary>Stops waiting for the source window (and stops resuming when it has been closed).</summary>
    private void CancelWatch()
    {
        if (_watchFinder is null && !_watchTimer.IsEnabled) return;

        _watchFinder = null;
        _watchText = "";
        _watchEdit = false;
        _watchTimer.Stop();
        UpdateStartStopButton();
    }

    /// <summary>Once a second while waiting: looks for the window and starts mirroring as soon as it has appeared.</summary>
    private void WatchTick(object? sender, EventArgs e)
    {
        if (_watchFinder is null)
        {
            _watchTimer.Stop();
            return;
        }
        if (_mirroring || _needsStart) return;   // already mirroring, or waiting for a found window to be restored

        var found = _watchFinder(EnumerateWindows());
        if (found is null) return;

        // Found: put it in the list, select it and start, just as if it had been chosen at launch.
        _watchTimer.Stop();
        RefreshWindows();
        var item = ((IEnumerable<WindowItem>)WindowCombo.ItemsSource).FirstOrDefault(i => i.Hwnd == found.Hwnd);
        if (item is null)
        {
            _watchTimer.Start();   // it is gone again already: keep waiting
            return;
        }

        _suppressAutoStart = true;
        try { WindowCombo.SelectedItem = item; }
        finally { _suppressAutoStart = false; }

        bool edit = _watchEdit;
        _watchEdit = false;
        if (edit) EditToggle.IsChecked = true;
        else ApplyAndReport();

        if (_mirroring)
        {
            if (!edit) SetStatus(WithNote($"Found {_watchText}. Mirroring started."));
        }
        else if (!_needsStart)
        {
            CancelWatch();   // starting failed (the status line says why): don't retry every second
        }
    }

    private void ApplyAndReport()
    {
        if (!TryStart(out var error))
        {
            SetStatus(error);
            return;
        }

        if (_editing) RefreshEditedRegion();   // re-place the frames from the typed values
    }

    /// <summary>Applies typed values right away when Enter is pressed or a field loses focus, if mirroring is running.</summary>
    private void CommitFields()
    {
        if (_mirroring) ApplyAndReport();
    }

    private void StopMirroring()
    {
        _mirroring = false;
        _needsStart = false;
        _monitor.Stop();

        if (EditToggle.IsChecked == true) EditToggle.IsChecked = false;   // leaves edit mode (hides frames)
        foreach (var r in _regions) r.Overlay.Clear();
        _sourceFrame.Hide();
        UpdateStartStopButton();
    }

    private void Monitor_Tick(object? sender, EventArgs e)
    {
        if (!NativeMethods.IsWindow(_sourceHwnd))
        {
            StopMirroring();

            if (_watchFinder is not null)
            {
                // Started from the command line with a program name: resume when that program opens a window again.
                _watchTimer.Start();
                SetStatus($"Source window was closed. Waiting for {_watchText} to open again…");
            }
            else
            {
                SetStatus("Source window was closed. Pick a window to start again.");
            }
            return;
        }

        bool minimized = NativeMethods.IsIconic(_sourceHwnd);

        // Hide the targets while the source is minimized (or inactive, if that option is on).
        UpdateTargetVisibility();

        // If the source window was resized, show again whatever part of each region is now inside it.
        if (_mirroring && !minimized)
            foreach (var r in _regions) r.Overlay.RefreshIfSourceResized();

        if (minimized)
        {
            if (!_needsStart)
            {
                _needsStart = true;
                _startAttempts = 0;
                UpdateStartStopButton();
                SetStatus("Source window is minimized. Mirroring resumes when it is restored.");
            }
        }
        else if (_needsStart)
        {
            // Restored: start (or restart) the mirror from the current values. The window may still be
            // animating, so a few failed attempts are tolerated before giving up.
            if (TryStart(out var error))
            {
                SetStatus("Source window restored.");
            }
            else if (!_needsStart || ++_startAttempts >= 8)   // gave up, or TryStart stopped everything
            {
                _needsStart = false;
                if (!_mirroring) _monitor.Stop();
                UpdateStartStopButton();
                SetStatus(error);
            }
        }

        // Keep the blue source frame glued to the source window if that window moves.
        SyncSourceFrame(force: false);
    }

    // ---------- Target = source size × scale ----------

    private static (int W, int H) TargetSize(PxRect src, double scale) => (
        (int)Math.Clamp(Math.Round(src.W * scale), 1, MaxTargetSize),
        (int)Math.Clamp(Math.Round(src.H * scale), 1, MaxTargetSize));

    /// <summary>The target rectangle on screen: source size × scale, at <paramref name="pos"/>.</summary>
    private static PxRect TargetRect(POINT pos, PxRect src, double scale)
    {
        var (w, h) = TargetSize(src, scale);
        return new PxRect(pos.X, pos.Y, w, h);
    }

    private static PxRect TargetRect(Region r) => TargetRect(new POINT(r.TargetX, r.TargetY), r.Source, r.Scale);

    // ---------- Edit mode ----------

    private void EditToggle_Checked(object sender, RoutedEventArgs e)
    {
        // Entering edit mode (re)starts mirroring from the current values so the frames can be shown.
        // Edit mode shows every target, even with "Hide when window is inactive" on.
        _editing = true;
        if (!TryStart(out var error))
        {
            _editing = false;
            EditToggle.IsChecked = false;
            SetStatus(error);
            return;
        }

        // While editing, this window sits on top of the target and source frames so it stays usable.
        Topmost = true;
        FrameWindowBase.StackBelow = _ownHwnd;

        RefreshEditedRegion();

        SetStatus(WithNote("Edit mode: orange frame = target, blue frame = source. " +
                  "Drag the middle to move, drag edges or corners to resize. "));
    }

    private void EditToggle_Unchecked(object sender, RoutedEventArgs e)
    {
        _editing = false;

        // Back to normal: the frames go above everything again, and this window is a regular window
        // (in front only while it is the active one).
        FrameWindowBase.StackBelow = IntPtr.Zero;
        Topmost = false;

        foreach (var r in _regions)
        {
            r.Overlay.SetEditing(false);
            r.Overlay.SetSelectable(false);   // the targets are click-through again
        }
        _sourceFrame.SetEditing(false);
        _sourceFrame.Hide();
        UpdateTargetVisibility();   // the visibility options apply again ("Hide when window is inactive")
        SetStatus("Edit mode off. The targets are click-through again.");
    }

    /// <summary>
    /// In edit mode every region's target stays visible, but only the selected region gets the frames: its target
    /// the orange one, and its source region the blue one. The other targets keep mirroring, click-through.
    /// </summary>
    private void RefreshEditedRegion()
    {
        UpdateTargetVisibility();

        var current = Current;
        foreach (var r in _regions)
        {
            if (r != current) r.Overlay.SetEditing(false);
            r.Overlay.SetSelectable(r != current);   // a click on another region's target selects that region
        }

        current.Overlay.SetEditing(true);
        _sourceFrame.SetEditing(true);
        SyncSourceFrame(force: true);
    }

    /// <summary>A target frame was moved or resized → remember its position and, if its size changed, Scale.</summary>
    private void OverlayMoved(Region region, PxRect r)
    {
        region.TargetX = r.X;
        region.TargetY = r.Y;
        region.TargetPositionCustom = true;

        // The frame resizes uniformly, so its width alone gives the new scale.
        // (Skipped for a plain move, so rounding doesn't nudge the stored value.)
        if (TargetSize(region.Source, region.Scale) != (r.W, r.H))
            region.Scale = (double)r.W / region.Source.W;

        if (region == Current)
        {
            _loadingFields = true;
            try
            {
                DstX.Text = region.TargetX.ToString();
                DstY.Text = region.TargetY.ToString();
                ScaleBox.Text = CliOptions.FormatScale(region.Scale);
            }
            finally
            {
                _loadingFields = false;
            }
        }
    }

    /// <summary>The source frame was dragged/resized → update the selected region's source; its target follows the size.</summary>
    private void SourceFrameMoved(PxRect r)
    {
        if (!TryGetSourceBounds(out var b)) return;

        var region = Current;
        var src = new PxRect(r.X - b.X, r.Y - b.Y, r.W, r.H);
        region.Source = src;

        _loadingFields = true;
        try { WriteRect(SrcX, SrcY, SrcW, SrcH, src); }
        finally { _loadingFields = false; }

        // Only the size of the target follows the source region; its position stays where it is.
        double scale = CliOptions.TryParseScale(ScaleBox.Text, out double typed) ? typed : region.Scale;
        var current = region.Overlay.CurrentRect;
        region.Overlay.SetRegions(src, TargetRect(new POINT(current.X, current.Y), src, scale));
    }

    /// <summary>Places the blue frame over the source window according to the selected region.</summary>
    private void SyncSourceFrame(bool force)
    {
        if (!_editing || !_mirroring) return;

        if (NativeMethods.IsIconic(_sourceHwnd))
        {
            _sourceFrame.Hide();
            return;
        }
        if (_sourceFrame.IsDragging) return;

        var src = TryReadRect(SrcX, SrcY, SrcW, SrcH, out var typed) ? typed : Current.Source;
        if (!TryGetSourceBounds(out var b)) return;

        var want = new PxRect(b.X + src.X, b.Y + src.Y, src.W, src.H);
        if (force || !_sourceFrame.IsVisible || _sourceFrame.CurrentRect != want)
            _sourceFrame.Place(want);
    }

    /// <summary>Screen-pixel bounds of the source window's client area.</summary>
    private bool TryGetSourceBounds(out PxRect bounds)
    {
        bounds = default;
        if (!NativeMethods.IsWindow(_sourceHwnd)) return false;

        var origin = new POINT(0, 0);
        if (!NativeMethods.ClientToScreen(_sourceHwnd, ref origin)) return false;
        if (!NativeMethods.GetClientRect(_sourceHwnd, out var c)) return false;

        bounds = new PxRect(origin.X, origin.Y, c.Right - c.Left, c.Bottom - c.Top);
        return true;
    }

    private void About_Click(object sender, RoutedEventArgs e) => new AboutWindow { Owner = this }.ShowDialog();

    // ---------- "Hide when window is inactive" ----------

    private void HideWhenInactive_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingFields) return;

        Current.HideWhenInactive = HideWhenInactiveBox.IsChecked == true;
        UpdateTargetVisibility();
    }

    /// <summary>Applies the visibility rules to every target of a running mirror.</summary>
    private void UpdateTargetVisibility()
    {
        if (!_mirroring) return;

        foreach (var r in _regions)
            r.Overlay.SetVisible(ShouldShowTarget(r, _sourceHwnd));
    }

    private bool ShouldShowTarget(Region region, IntPtr source)
    {
        if (NativeMethods.IsIconic(source)) return false;   // a minimized window has nothing to show
        if (_editing) return true;   // edit mode shows every target; only the selected region gets the frames
        return !region.HideWhenInactive || IsActiveWindow(source);
    }

    /// <summary>True if <paramref name="window"/> is the foreground window, or the foreground window belongs to it (a dialog, say).</summary>
    private static bool IsActiveWindow(IntPtr window)
    {
        IntPtr foreground = NativeMethods.GetForegroundWindow();
        if (foreground == IntPtr.Zero) return false;

        return foreground == window || NativeMethods.GetAncestor(foreground, NativeMethods.GA_ROOTOWNER) == window;
    }

    // ---------- 3x3 quick-position buttons ----------

    /// <summary>
    /// Puts the target at the place on the screen that the button stands for (Tag = "row,column", each 0 to 2:
    /// top/middle/bottom and left/center/right). "The screen" is the monitor the target is on now, minus the taskbar.
    /// </summary>
    private void PositionButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string tag }) return;
        var parts = tag.Split(',');
        int row = int.Parse(parts[0]);
        int col = int.Parse(parts[1]);

        if (!TryReadRect(SrcX, SrcY, SrcW, SrcH, out var src) || !CliOptions.TryParseScale(ScaleBox.Text, out double scale))
        {
            SetStatus("Fix the Source and Scale values first, so the size of the target is known.");
            return;
        }
        var (w, h) = TargetSize(src, scale);

        // The monitor the target is on now (the nearest one if it isn't on any monitor).
        var center = TryReadPoint(DstX, DstY, out var pos) ? new POINT(pos.X + w / 2, pos.Y + h / 2) : new POINT(0, 0);
        if (!NativeMethods.TryGetWorkArea(center, out RECT work)) return;

        int x = col switch
        {
            0 => work.Left,
            1 => work.Left + (work.Right - work.Left - w) / 2,
            _ => work.Right - w
        };
        int y = row switch
        {
            0 => work.Top,
            1 => work.Top + (work.Bottom - work.Top - h) / 2,
            _ => work.Bottom - h
        };

        // A target larger than the screen starts at the top left instead of hanging off the left/top edge.
        DstX.Text = Math.Max(work.Left, x).ToString();
        DstY.Text = Math.Max(work.Top, y).ToString();

        CommitFields();   // moves the target right away when mirroring is on
    }

    // ---------- +/- buttons next to the number fields ----------

    private void StepDown_Click(object sender, RoutedEventArgs e) => Step(sender, -1);

    private void StepUp_Click(object sender, RoutedEventArgs e) => Step(sender, +1);

    /// <summary>
    /// Changes the field named in the button's Tag by one step: 0.1 for Scale, 1 for every other field.
    /// Holding Shift makes the step ten times larger (1 for Scale, 10 for the others).
    /// </summary>
    private void Step(object sender, int direction)
    {
        if (sender is not FrameworkElement { Tag: string name } || FindName(name) is not TextBox box) return;

        int multiplier = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 10 : 1;

        if (box == ScaleBox)
        {
            double current = CliOptions.TryParseScale(box.Text, out double scale) ? scale : 1.0;
            double next = Math.Max(0.1, Math.Round(current + direction * multiplier * 0.1, 4));   // rounding avoids 0.30000000000000004
            box.Text = CliOptions.FormatScale(next);
        }
        else if (box == OpacityBox)
        {
            double current = CliOptions.TryParseNumber(box.Text, out double opacity) ? opacity : CliOptions.MaxOpacity;
            double next = Math.Clamp(Math.Round(current + direction * multiplier, 2), CliOptions.MinOpacity, CliOptions.MaxOpacity);
            box.Text = CliOptions.FormatOpacity(next);
        }
        else
        {
            // Source X/Y can't go below 0 (client coordinates) and Source width/height not below 1; target X/Y may be negative.
            int min = box == SrcW || box == SrcH ? 1 : box == SrcX || box == SrcY ? 0 : int.MinValue;
            int current = int.TryParse(box.Text, out int value) ? value : Math.Max(min, 0);
            box.Text = Math.Max(min, current + direction * multiplier).ToString();
        }

        CommitFields();   // applies right away when mirroring is on
    }

    // ---------- Helpers ----------

    private static bool TryReadRect(TextBox x, TextBox y, TextBox w, TextBox h, out PxRect rect)
    {
        rect = default;
        if (!int.TryParse(x.Text, out int px) || !int.TryParse(y.Text, out int py) ||
            !int.TryParse(w.Text, out int pw) || !int.TryParse(h.Text, out int ph) ||
            pw <= 0 || ph <= 0)
            return false;

        rect = new PxRect(px, py, pw, ph);
        return true;
    }

    private static bool TryReadPoint(TextBox x, TextBox y, out POINT point)
    {
        point = default;
        if (!int.TryParse(x.Text, out int px) || !int.TryParse(y.Text, out int py)) return false;

        point = new POINT(px, py);
        return true;
    }

    private static void WriteRect(TextBox x, TextBox y, TextBox w, TextBox h, PxRect r)
    {
        x.Text = r.X.ToString();
        y.Text = r.Y.ToString();
        w.Text = r.W.ToString();
        h.Text = r.H.ToString();
    }

    private void SetStatus(string text) => StatusText.Text = text;

    /// <summary>Adds the remarks of the last start (regions reaching outside the window) to a status message.</summary>
    private string WithNote(string status) => _startNote.Length == 0 ? status : $"{status} {_startNote}";
}
