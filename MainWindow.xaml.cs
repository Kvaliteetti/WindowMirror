using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;

namespace WindowMirror;

public partial class MainWindow : Window
{
    private sealed record WindowItem(IntPtr Hwnd, string Title);

    private const int MaxTargetSize = 16384;   // sanity limit for the target width/height, in pixels

    private readonly OverlayWindow _overlay = new();            // target (orange in edit mode)
    private readonly SourceFrameWindow _sourceFrame = new();    // source region marker (blue, edit mode only)
    private readonly DispatcherTimer _monitor = new() { Interval = TimeSpan.FromMilliseconds(300) };

    private IntPtr _ownHwnd;
    private IntPtr _sourceHwnd;
    private bool _mirroring;
    private bool _editing;
    private bool _targetPosCustom;     // true once the target position was set by hand
    private bool _settingTargetPos;    // true while the program itself writes the position fields
    private bool _refreshing;          // true while the window list is being rebuilt (selection events are ignored)
    private bool _suppressAutoStart;   // true while the program itself changes the selected window (command line)
    private bool _needsStart;          // the source window is minimized: (re)start mirroring once it is restored
    private int _startAttempts;        // failed restart attempts after a restore
    private IntPtr _foregroundHook;    // WinEvent hook: tells us at once when the active window changes
    private NativeMethods.WinEventDelegate? _foregroundProc;   // kept in a field so it isn't garbage-collected

    public MainWindow()
    {
        InitializeComponent();

        _monitor.Tick += Monitor_Tick;
        _overlay.UserRectChanged += OverlayMoved;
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
            box.TextChanged += (_, _) => { if (!_mirroring) UpdateDefaultTargetPosition(); };
        foreach (var box in new[] { DstX, DstY })
            box.TextChanged += (_, _) => { if (!_settingTargetPos) _targetPosCustom = true; };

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
            _overlay.Close();
            _sourceFrame.Close();
        };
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

        if (opts.Source is { } s) WriteRect(SrcX, SrcY, SrcW, SrcH, s);
        if (opts.Scale is { } scale) ScaleBox.Text = CliOptions.FormatScale(scale);
        if (opts.Position is { } pos)
        {
            DstX.Text = pos.X.ToString();
            DstY.Text = pos.Y.ToString();
        }

        if (opts.Opacity is { } opacity) OpacityBox.Text = CliOptions.FormatOpacity(opacity);
        if (opts.HideWhenInactive) HideWhenInactiveBox.IsChecked = true;

        string? windowProblem = null;
        if (opts.Window is not null)
        {
            var items = (IEnumerable<WindowItem>)WindowCombo.ItemsSource;
            var match =
                items.FirstOrDefault(i => string.Equals(i.Title, opts.Window, StringComparison.OrdinalIgnoreCase)) ??
                items.FirstOrDefault(i => i.Title.Contains(opts.Window, StringComparison.OrdinalIgnoreCase));

            if (match is null) windowProblem = $"No open window matches \"{opts.Window}\".";
            else
            {
                _suppressAutoStart = true;   // selecting the window must not start mirroring unless --start/--edit says so
                try { WindowCombo.SelectedItem = match; }
                finally { _suppressAutoStart = false; }
            }
        }

        // Problems are reported and block auto-start; values that were valid are still filled in.
        var problems = new List<string>(opts.Errors);
        if (windowProblem is not null) problems.Add(windowProblem);
        if (problems.Count > 0)
        {
            SetStatus(string.Join(" ", problems));
            return;
        }

        if (opts.Edit) EditToggle.IsChecked = true;     // the Checked handler starts mirroring and reports problems
        else if (opts.Start) ApplyAndReport();
    }

    /// <summary>
    /// Default target position: just right of the source region on screen, top edges aligned.
    /// Applies only until the position has been set by hand.
    /// </summary>
    private void UpdateDefaultTargetPosition()
    {
        if (_targetPosCustom) return;
        if (WindowCombo.SelectedItem is not WindowItem item) return;
        if (NativeMethods.IsIconic(item.Hwnd)) return;
        if (!TryReadRect(SrcX, SrcY, SrcW, SrcH, out var src)) return;

        var origin = new POINT(0, 0);   // the source window's client-area origin, in screen pixels
        if (!NativeMethods.ClientToScreen(item.Hwnd, ref origin)) return;

        const int gap = 8;
        _settingTargetPos = true;
        try
        {
            DstX.Text = (origin.X + src.X + src.W + gap).ToString();
            DstY.Text = (origin.Y + src.Y).ToString();
        }
        finally
        {
            _settingTargetPos = false;
        }
    }

    private void CopyCommand_Click(object sender, RoutedEventArgs e)
    {
        if (WindowCombo.SelectedItem is not WindowItem item)
        {
            SetStatus("Select a source window first.");
            return;
        }
        if (!TryReadRect(SrcX, SrcY, SrcW, SrcH, out var src))
        {
            SetStatus("Fix the Source values first (whole numbers, Width/Height > 0).");
            return;
        }
        if (!TryReadPoint(DstX, DstY, out var pos))
        {
            SetStatus("Target X and Y must be whole numbers.");
            return;
        }
        if (!CliOptions.TryParseScale(ScaleBox.Text, out double scale))
        {
            SetStatus("Scale must be a number greater than 0 (for example 0.5, 1 or 1.5).");
            return;
        }
        if (!CliOptions.TryParseOpacity(OpacityBox.Text, out double opacity))
        {
            SetStatus("Opacity must be a number from 0 to 100 (percent).");
            return;
        }

        string command = CliOptions.BuildCommandLine(Environment.ProcessPath, item.Title, src, scale, pos, opacity,
            HideWhenInactiveBox.IsChecked == true);
        CommandBox.Text = command;
        CommandBox.Visibility = Visibility.Visible;

        try
        {
            Clipboard.SetText(command);
            SetStatus("Command copied to the clipboard. Paste it into a terminal or the Win+R dialog.");
        }
        catch (Exception)
        {
            SetStatus("Couldn't access the clipboard. Select the text above and copy it manually.");
        }
    }

    // ---------- Source window list ----------

    private void RefreshWindows()
    {
        var items = new List<WindowItem>();

        NativeMethods.EnumWindows((h, _) =>
        {
            if (h == _ownHwnd || h == _overlay.Handle || h == _sourceFrame.Handle) return true;
            if (!NativeMethods.IsWindowVisible(h)) return true;

            // Skip "cloaked" windows (e.g. suspended UWP apps, windows on other virtual desktops).
            if (NativeMethods.DwmGetWindowAttribute(h, NativeMethods.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0
                && cloaked != 0) return true;

            string title = NativeMethods.GetTitle(h);
            if (title.Length > 0) items.Add(new WindowItem(h, title));
            return true;
        }, IntPtr.Zero);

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

    /// <summary>The window list is rebuilt every time the dropdown is opened, so it is always current.</summary>
    private void WindowCombo_DropDownOpened(object? sender, EventArgs e) => RefreshWindows();

    private void WindowCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshing) return;

        UpdateSourceInfo();
        UpdateDefaultTargetPosition();   // a newly chosen window gets the default spot right of its source region

        // Picking a window starts mirroring right away (and switches the mirror if another window was mirrored).
        if (!_suppressAutoStart && WindowCombo.SelectedItem is WindowItem item && (!_mirroring || item.Hwnd != _sourceHwnd))
            ApplyAndReport();
    }

    /// <summary>Shows the selected window's client size and refreshes the default target position.</summary>
    private void UpdateSourceInfo()
    {
        if (WindowCombo.SelectedItem is not WindowItem item)
        {
            SourceInfo.Text = "";
            return;
        }

        if (NativeMethods.IsIconic(item.Hwnd))
            SourceInfo.Text = "Window is minimized";
        else if (NativeMethods.GetClientRect(item.Hwnd, out var c))
            SourceInfo.Text = $"Client area: {c.Right - c.Left} × {c.Bottom - c.Top} px";
    }

    // ---------- Start / stop ----------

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
        if (!TryReadRect(SrcX, SrcY, SrcW, SrcH, out var src))
        {
            error = "Source: X, Y, Width and Height must be whole numbers (Width/Height > 0).";
            return false;
        }
        if (!_mirroring && !_targetPosCustom) UpdateDefaultTargetPosition();   // starting from idle: the source window may have moved since it was selected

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
        if (src.W * scale > MaxTargetSize || src.H * scale > MaxTargetSize)
        {
            error = $"The target would be larger than {MaxTargetSize} px. Use a smaller scale.";
            return false;
        }

        if (NativeMethods.GetClientRect(item.Hwnd, out var c))
        {
            int cw = c.Right - c.Left, ch = c.Bottom - c.Top;
            if (src.X < 0 || src.Y < 0 || src.X + src.W > cw || src.Y + src.H > ch)
            {
                error = $"Source region falls outside the window's client area ({cw} × {ch} px).";
                return false;
            }
        }

        _sourceHwnd = item.Hwnd;
        _overlay.SetVisible(ShouldShowTarget(item.Hwnd));   // decided before placing it, so it never flashes
        _overlay.SetOpacity(opacity);
        int hr = _overlay.Start(_sourceHwnd, src, TargetRect(pos, src, scale));
        if (hr != 0)
        {
            StopMirroring();
            error = $"DWM call failed (HRESULT 0x{hr:X8}).";
            return false;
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
        if (_mirroring || _needsStart)
        {
            StopMirroring();
            SetStatus("Stopped.");
        }
        else
        {
            ApplyAndReport();
        }
    }

    private void UpdateStartStopButton() =>
        StartStopButton.Content = _mirroring || _needsStart ? "Stop" : "Start";

    private void ApplyAndReport()
    {
        if (!TryStart(out var error))
        {
            SetStatus(error);
            return;
        }

        if (_editing) SyncSourceFrame(force: true);   // re-place the frames from the typed values
        SetStatus(_editing
            ? "Applied. Edit mode is on."
            : "Mirroring. Edit a value and press Enter (or click elsewhere) to apply it.");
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
        _overlay.Clear();
        _sourceFrame.Hide();
        UpdateStartStopButton();
    }

    private void Monitor_Tick(object? sender, EventArgs e)
    {
        if (!NativeMethods.IsWindow(_sourceHwnd))
        {
            StopMirroring();
            SetStatus("Source window was closed. Pick a window to start again.");
            return;
        }

        bool minimized = NativeMethods.IsIconic(_sourceHwnd);

        // Hide the target while the source is minimized (or inactive, if that option is on).
        UpdateTargetVisibility();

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
                SetStatus(_editing
                    ? "Source window restored. Edit mode is on."
                    : "Source window restored. Mirroring started.");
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

    // ---------- Edit mode ----------

    private void EditToggle_Checked(object sender, RoutedEventArgs e)
    {
        // Entering edit mode (re)starts mirroring from the current values so both frames can be shown.
        // Edit mode always shows the target, even with "Hide when window is inactive" on.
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

        _overlay.SetEditing(true);
        _sourceFrame.SetEditing(true);
        SyncSourceFrame(force: true);

        SetStatus("Edit mode: orange frame = target, blue frame = source. Drag the middle to move, " +
                  "drag edges or corners to resize. Resizing the target changes Scale.");
    }

    private void EditToggle_Unchecked(object sender, RoutedEventArgs e)
    {
        _editing = false;

        // Back to normal: the frames go above everything again, and this window is a regular window
        // (in front only while it is the active one).
        FrameWindowBase.StackBelow = IntPtr.Zero;
        Topmost = false;

        _overlay.SetEditing(false);
        _sourceFrame.SetEditing(false);
        _sourceFrame.Hide();
        UpdateTargetVisibility();   // may hide the target again ("Hide when window is inactive")
        SetStatus("Edit mode off. The target is click-through again.");
    }

    /// <summary>Target frame moved or resized → update the X/Y fields and, if its size changed, Scale.</summary>
    private void OverlayMoved(PxRect r)
    {
        DstX.Text = r.X.ToString();
        DstY.Text = r.Y.ToString();

        if (TryReadRect(SrcX, SrcY, SrcW, SrcH, out var src))
        {
            bool hasScale = CliOptions.TryParseScale(ScaleBox.Text, out double current);

            // The frame resizes uniformly, so its width alone gives the new scale.
            // (Skipped for a plain move, so rounding doesn't nudge the typed value.)
            if (!hasScale || TargetSize(src, current) != (r.W, r.H))
                ScaleBox.Text = CliOptions.FormatScale((double)r.W / src.W);
        }
    }

    /// <summary>Source frame dragged/resized → update the Source fields; the target follows its size.</summary>
    private void SourceFrameMoved(PxRect r)
    {
        if (!TryGetSourceBounds(out var b)) return;

        var src = new PxRect(r.X - b.X, r.Y - b.Y, r.W, r.H);
        WriteRect(SrcX, SrcY, SrcW, SrcH, src);

        if (CliOptions.TryParseScale(ScaleBox.Text, out double scale))
        {
            // Only the size of the target follows the source region; its position stays where it is.
            var current = _overlay.CurrentRect;
            _overlay.SetRegions(src, TargetRect(new POINT(current.X, current.Y), src, scale));
        }
        else
        {
            _overlay.SetSourceRegion(src);
        }
    }

    /// <summary>Places the blue frame over the source window according to the Source fields.</summary>
    private void SyncSourceFrame(bool force)
    {
        if (!_editing || !_mirroring) return;

        if (NativeMethods.IsIconic(_sourceHwnd))
        {
            _sourceFrame.Hide();
            return;
        }
        if (_sourceFrame.IsDragging) return;
        if (!TryReadRect(SrcX, SrcY, SrcW, SrcH, out var src)) return;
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

    private void HideWhenInactive_Changed(object sender, RoutedEventArgs e) => UpdateTargetVisibility();

    /// <summary>Applies the visibility rules to a running mirror: minimized or (optionally) inactive source hides the target.</summary>
    private void UpdateTargetVisibility()
    {
        if (!_mirroring) return;
        _overlay.SetVisible(ShouldShowTarget(_sourceHwnd));
    }

    private bool ShouldShowTarget(IntPtr source)
    {
        if (NativeMethods.IsIconic(source)) return false;   // a minimized window has nothing to show
        if (_editing) return true;                           // edit mode always shows the target
        return HideWhenInactiveBox.IsChecked != true || IsActiveWindow(source);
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
}
