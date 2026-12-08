using System.ComponentModel;
using System.Runtime.InteropServices;

namespace WindowMirror;

/// <summary>
/// A borderless, always-on-top, layered Win32 window placed with pixel precision (screen coordinates).
/// Normally click-through; in edit mode it receives the mouse and can be moved (drag the middle)
/// or resized (drag an edge or corner).
///
/// This is a plain Win32 window rather than a WPF window on purpose: layered-window opacity and
/// DWM thumbnails behave predictably on a plain window.
/// </summary>
public abstract class FrameWindowBase
{
    private const string WindowClassName = "WindowMirror.FrameWindow";
    private const int Grip = 6;      // width of the edge/corner grab zone, in pixels
    private const int MinSize = 16;  // smallest size reachable by dragging, in pixels

    private enum Zone { None, Move, Left, Right, Top, Bottom, TopLeft, TopRight, BottomLeft, BottomRight }

    // The window procedure must stay alive for as long as the window class exists.
    private static readonly WndProcDelegate s_wndProc = StaticWndProc;
    private static readonly Dictionary<IntPtr, FrameWindowBase> s_instances = new();
    private static FrameWindowBase? s_pending;      // the instance whose window is being created right now
    private static bool s_classRegistered;

    private Zone _zone = Zone.None;
    private POINT _startCursor;
    private PxRect _startRect;

    /// <summary>
    /// When set (to the main window's handle), every frame is placed directly below that window in the
    /// z-order, so the main window always stays above the target and source frames. That window must itself
    /// be top-most, otherwise the frames would drop below normal windows.
    /// </summary>
    public static IntPtr StackBelow { get; set; }

    public IntPtr Handle { get; private set; }
    public bool Editing { get; private set; }
    public bool IsDragging => _zone != Zone.None;
    public bool IsVisible => Handle != IntPtr.Zero && NativeMethods.IsWindowVisible(Handle);

    /// <summary>
    /// When true, every resize (edge or corner) scales the frame uniformly, so its aspect ratio never changes.
    /// When false, width and height change independently.
    /// </summary>
    public bool UniformResize { get; set; }

    /// <summary>Raised when the user presses the mouse on this window in edit mode (it was just brought to the front).</summary>
    public event Action? PointerPressed;

    /// <summary>Raised while the user moves/resizes the window with the mouse (screen pixels).</summary>
    public event Action<PxRect>? UserRectChanged;

    /// <summary>Optional area (screen pixels) the frame may not leave while dragging; null result = unrestricted.</summary>
    public Func<PxRect?>? Bounds { get; set; }

    public PxRect CurrentRect
    {
        get
        {
            NativeMethods.GetWindowRect(Handle, out var r);
            return NativeMethods.ToPx(r);
        }
    }

    /// <param name="perPixelAlpha">
    /// True for windows whose look is supplied with UpdateLayeredWindow (per-pixel alpha); such a window must not
    /// have SetLayeredWindowAttributes called on it. False for windows painted in WM_PAINT with a uniform opacity.
    /// </param>
    protected FrameWindowBase(bool perPixelAlpha = false)
    {
        EnsureWindowClass();

        s_pending = this;
        try
        {
            // Tool window (no Alt+Tab entry), never activates, always on top, and click-through
            // (layered + transparent) until edit mode is switched on.
            Handle = NativeMethods.CreateWindowEx(
                NativeMethods.WS_EX_TOPMOST | NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE |
                NativeMethods.WS_EX_LAYERED | NativeMethods.WS_EX_TRANSPARENT,
                WindowClassName, "", NativeMethods.WS_POPUP,
                0, 0, 16, 16, IntPtr.Zero, IntPtr.Zero, NativeMethods.GetModuleHandle(null), IntPtr.Zero);
        }
        finally
        {
            s_pending = null;
        }

        if (Handle == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());

        // A layered window shows nothing until its attributes are set (per-pixel-alpha windows are set up
        // by their owner with UpdateLayeredWindow instead).
        if (!perPixelAlpha)
            NativeMethods.SetLayeredWindowAttributes(Handle, 0, 255, NativeMethods.LWA_ALPHA);
    }

    // ---------- Public operations ----------

    /// <summary>Lets a derived class raise <see cref="UserRectChanged"/> (e.g. to forward another window's drag).</summary>
    protected void RaiseUserRectChanged(PxRect r) => UserRectChanged?.Invoke(r);

    /// <summary>Called after the window was hidden with <see cref="Hide"/>.</summary>
    protected virtual void OnHidden() { }

    /// <summary>Called after the window was moved/resized or its mode changed.</summary>
    protected virtual void OnPlaced() { }

    /// <summary>
    /// Called when the left mouse button is pressed on this window while it is not in edit mode (which only happens
    /// if click-through was switched off). Return true if the click was handled.
    /// </summary>
    protected virtual bool OnIdleClick() => false;

    /// <summary>Switches click-through on or off: when on, the mouse passes to whatever is underneath the window.</summary>
    protected void SetClickThrough(bool clickThrough)
    {
        if (Handle == IntPtr.Zero) return;

        int ex = NativeMethods.GetWindowLong(Handle, NativeMethods.GWL_EXSTYLE);
        ex = clickThrough ? ex | NativeMethods.WS_EX_TRANSPARENT : ex & ~NativeMethods.WS_EX_TRANSPARENT;
        NativeMethods.SetWindowLong(Handle, NativeMethods.GWL_EXSTYLE, ex);
    }

    /// <summary>When false, <see cref="Place"/> moves the window but doesn't make a hidden window visible.</summary>
    protected virtual bool AllowShow => true;

    /// <summary>Draws the window's client area (GDI).</summary>
    protected abstract void Paint(IntPtr hdc, RECT client);

    /// <summary>The window to insert this one after in the z-order: the main window when set, otherwise the top of the top-most band.</summary>
    private static IntPtr InsertAfterHandle() =>
        StackBelow != IntPtr.Zero && NativeMethods.IsWindow(StackBelow) ? StackBelow : NativeMethods.HWND_TOPMOST;

    /// <summary>
    /// Moves/resizes the window to <paramref name="r"/> (screen pixels) and shows it. The z-order is left alone
    /// (so moving one frame never reshuffles the others) unless <paramref name="raise"/> is true or the window
    /// is being shown for the first time.
    /// </summary>
    public void Place(PxRect r, bool raise = false)
    {
        if (Handle == IntPtr.Zero) return;

        bool changeZOrder = raise || !IsVisible;
        NativeMethods.SetWindowPos(Handle, InsertAfterHandle(), r.X, r.Y, r.W, r.H,
            NativeMethods.SWP_NOACTIVATE | (AllowShow ? NativeMethods.SWP_SHOWWINDOW : 0u) |
            (changeZOrder ? 0u : NativeMethods.SWP_NOZORDER));
        OnPlaced();
    }

    /// <summary>Brings this window in front of the other frames (still below the main window while editing).</summary>
    public void BringToFront()
    {
        if (Handle == IntPtr.Zero || !IsVisible) return;

        NativeMethods.SetWindowPos(Handle, InsertAfterHandle(), 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
    }

    public void Show()
    {
        if (Handle != IntPtr.Zero) NativeMethods.ShowWindow(Handle, NativeMethods.SW_SHOWNOACTIVATE);
    }

    public void Hide()
    {
        if (Handle == IntPtr.Zero) return;

        NativeMethods.ShowWindow(Handle, NativeMethods.SW_HIDE);
        OnHidden();
    }

    public virtual void Close()
    {
        if (Handle == IntPtr.Zero) return;

        IntPtr h = Handle;
        Handle = IntPtr.Zero;
        NativeMethods.DestroyWindow(h);
    }

    public virtual void SetEditing(bool editing)
    {
        if (Handle == IntPtr.Zero) return;

        if (!editing) EndDrag();
        Editing = editing;

        // Click-through is WS_EX_TRANSPARENT: on = mouse passes through, off = the window gets the mouse.
        int ex = NativeMethods.GetWindowLong(Handle, NativeMethods.GWL_EXSTYLE);
        ex = editing ? ex & ~NativeMethods.WS_EX_TRANSPARENT : ex | NativeMethods.WS_EX_TRANSPARENT;
        NativeMethods.SetWindowLong(Handle, NativeMethods.GWL_EXSTYLE, ex);

        NativeMethods.InvalidateRect(Handle, IntPtr.Zero, false);
        OnPlaced();
    }

    /// <summary>Fills a rectangle with a solid colour.</summary>
    protected static void Fill(IntPtr hdc, RECT rect, int r, int g, int b)
    {
        IntPtr brush = NativeMethods.CreateSolidBrush((uint)(r | (g << 8) | (b << 16)));
        NativeMethods.FillRect(hdc, ref rect, brush);
        NativeMethods.DeleteObject(brush);
    }

    // ---------- Window class and message routing ----------

    private static void EnsureWindowClass()
    {
        if (s_classRegistered) return;

        var wc = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            style = NativeMethods.CS_HREDRAW | NativeMethods.CS_VREDRAW,
            lpfnWndProc = s_wndProc,
            hInstance = NativeMethods.GetModuleHandle(null),
            hCursor = NativeMethods.LoadCursor(IntPtr.Zero, (IntPtr)NativeMethods.IDC_ARROW),
            lpszClassName = WindowClassName
        };

        if (NativeMethods.RegisterClassEx(ref wc) == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
        s_classRegistered = true;
    }

    private static IntPtr StaticWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (!s_instances.TryGetValue(hwnd, out var self))
        {
            // Messages sent while CreateWindowEx is still running arrive before we know the handle.
            if (s_pending is null) return NativeMethods.DefWindowProc(hwnd, msg, wParam, lParam);
            self = s_pending;
            s_instances[hwnd] = self;
        }
        return self.HandleMessage(hwnd, msg, wParam, lParam);
    }

    private IntPtr HandleMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case NativeMethods.WM_ERASEBKGND:
                return (IntPtr)1;   // we paint the whole client area ourselves

            case NativeMethods.WM_PAINT:
            {
                NativeMethods.BeginPaint(hwnd, out var ps);
                NativeMethods.GetClientRect(hwnd, out var client);
                Paint(ps.hdc, client);
                NativeMethods.EndPaint(hwnd, ref ps);
                return IntPtr.Zero;
            }

            case NativeMethods.WM_SIZE:
                NativeMethods.InvalidateRect(hwnd, IntPtr.Zero, false);
                break;

            case NativeMethods.WM_SETCURSOR:
                if (Editing && (int)(lParam.ToInt64() & 0xFFFF) == NativeMethods.HTCLIENT)
                {
                    NativeMethods.SetCursor(CursorFor(CurrentZone()));
                    return (IntPtr)1;
                }
                break;

            case NativeMethods.WM_LBUTTONDOWN:
                if (Editing)
                {
                    BeginDrag();
                    return IntPtr.Zero;
                }
                if (OnIdleClick()) return IntPtr.Zero;
                break;

            case NativeMethods.WM_MOUSEMOVE:
                if (IsDragging)
                {
                    if ((wParam.ToInt64() & NativeMethods.MK_LBUTTON) == 0) EndDrag();
                    else Drag();
                    return IntPtr.Zero;
                }
                break;

            case NativeMethods.WM_LBUTTONUP:
                EndDrag();
                return IntPtr.Zero;

            case NativeMethods.WM_CAPTURECHANGED:
                _zone = Zone.None;
                break;

            case NativeMethods.WM_NCDESTROY:
                s_instances.Remove(hwnd);
                break;
        }

        return NativeMethods.DefWindowProc(hwnd, msg, wParam, lParam);
    }

    // ---------- Mouse dragging (edit mode only) ----------

    private Zone CurrentZone()
    {
        if (IsDragging) return _zone;

        NativeMethods.GetCursorPos(out var p);
        NativeMethods.GetWindowRect(Handle, out var r);
        return HitTest(p, r);
    }

    private void BeginDrag()
    {
        NativeMethods.GetCursorPos(out _startCursor);
        NativeMethods.GetWindowRect(Handle, out var r);
        _startRect = NativeMethods.ToPx(r);
        _zone = HitTest(_startCursor, r);
        NativeMethods.SetCapture(Handle);

        // Clicking a frame puts it (and, for the target, its image) on top of the other one.
        BringToFront();
        PointerPressed?.Invoke();
    }

    private void EndDrag()
    {
        if (!IsDragging) return;
        _zone = Zone.None;
        NativeMethods.ReleaseCapture();
    }

    private void Drag()
    {
        NativeMethods.GetCursorPos(out var p);
        int dx = p.X - _startCursor.X, dy = p.Y - _startCursor.Y;
        var s = _startRect;
        PxRect? bounds = Bounds?.Invoke();
        PxRect rect;

        if (_zone == Zone.Move)
        {
            rect = new PxRect(s.X + dx, s.Y + dy, s.W, s.H);
            if (bounds is { } mb) rect = ShiftInside(rect, mb);
        }
        else if (UniformResize)
        {
            rect = ResizeUniform(s, dx, dy, bounds);
        }
        else
        {
            rect = ResizeFree(s, dx, dy);
            if (bounds is { } fb) rect = ClipTo(rect, fb);
        }

        Place(rect);
        RaiseUserRectChanged(CurrentRect);
    }

    /// <summary>Resize where width and height change independently (the opposite edge/corner stays fixed).</summary>
    private PxRect ResizeFree(PxRect s, int dx, int dy)
    {
        int x = s.X, y = s.Y, w = s.W, h = s.H;

        if (_zone is Zone.Left or Zone.TopLeft or Zone.BottomLeft)
        {
            w = Math.Max(MinSize, s.W - dx);
            x = s.X + (s.W - w);          // keep the right edge fixed
        }
        if (_zone is Zone.Right or Zone.TopRight or Zone.BottomRight)
        {
            w = Math.Max(MinSize, s.W + dx);
        }
        if (_zone is Zone.Top or Zone.TopLeft or Zone.TopRight)
        {
            h = Math.Max(MinSize, s.H - dy);
            y = s.Y + (s.H - h);          // keep the bottom edge fixed
        }
        if (_zone is Zone.Bottom or Zone.BottomLeft or Zone.BottomRight)
        {
            h = Math.Max(MinSize, s.H + dy);
        }

        return new PxRect(x, y, w, h);
    }

    /// <summary>
    /// Resize that scales the frame uniformly, so its aspect ratio at the start of the drag is preserved.
    /// Corner handle: the opposite corner stays fixed. Edge handle: the opposite edge stays fixed and the
    /// frame grows/shrinks symmetrically around its centre on the other axis.
    /// </summary>
    private PxRect ResizeUniform(PxRect s, int dx, int dy, PxRect? bounds)
    {
        bool growRight = _zone is Zone.Right or Zone.TopRight or Zone.BottomRight;
        bool growLeft = _zone is Zone.Left or Zone.TopLeft or Zone.BottomLeft;
        bool growDown = _zone is Zone.Bottom or Zone.BottomLeft or Zone.BottomRight;
        bool growUp = _zone is Zone.Top or Zone.TopLeft or Zone.TopRight;

        // Scale the cursor asks for on each dragged axis (null = that axis isn't being dragged).
        double? scaleX = null, scaleY = null;
        if (growRight) scaleX = (s.W + dx) / (double)s.W;
        else if (growLeft) scaleX = (s.W - dx) / (double)s.W;
        if (growDown) scaleY = (s.H + dy) / (double)s.H;
        else if (growUp) scaleY = (s.H - dy) / (double)s.H;

        // For a corner, follow whichever axis the cursor moved further (relative to the frame size).
        double scale;
        if (scaleX is { } sx && scaleY is { } sy) scale = Math.Abs(sx - 1) >= Math.Abs(sy - 1) ? sx : sy;
        else scale = scaleX ?? scaleY ?? 1.0;

        // Minimum size on both axes.
        scale = Math.Max(scale, Math.Max((double)MinSize / s.W, (double)MinSize / s.H));

        // Largest scale that still fits inside the bounds, given which sides are anchored.
        if (bounds is { } b)
        {
            double max = double.MaxValue;

            if (growRight) max = Math.Min(max, (b.X + b.W - s.X) / (double)s.W);
            else if (growLeft) max = Math.Min(max, (s.X + s.W - b.X) / (double)s.W);
            else
            {
                int c2 = 2 * s.X + s.W;   // twice the horizontal centre
                max = Math.Min(max, Math.Min(c2 - 2 * b.X, 2 * (b.X + b.W) - c2) / (double)s.W);
            }

            if (growDown) max = Math.Min(max, (b.Y + b.H - s.Y) / (double)s.H);
            else if (growUp) max = Math.Min(max, (s.Y + s.H - b.Y) / (double)s.H);
            else
            {
                int c2 = 2 * s.Y + s.H;   // twice the vertical centre
                max = Math.Min(max, Math.Min(c2 - 2 * b.Y, 2 * (b.Y + b.H) - c2) / (double)s.H);
            }

            scale = Math.Min(scale, max);
        }

        scale = Math.Max(scale, 1.0 / Math.Min(s.W, s.H));   // never collapse below 1 px

        int w = Math.Max(1, (int)Math.Floor(s.W * scale + 1e-6));
        int h = Math.Max(1, (int)Math.Floor(s.H * scale + 1e-6));
        int x = growRight ? s.X : growLeft ? s.X + s.W - w : s.X + (s.W - w) / 2;
        int y = growDown ? s.Y : growUp ? s.Y + s.H - h : s.Y + (s.H - h) / 2;

        var rect = new PxRect(x, y, w, h);
        return bounds is { } bb ? ShiftInside(rect, bb) : rect;   // absorbs ±1 px rounding
    }

    /// <summary>Slides the rectangle (and, if too big, shrinks it) so it lies inside <paramref name="b"/>.</summary>
    private static PxRect ShiftInside(PxRect r, PxRect b)
    {
        int w = Math.Min(r.W, b.W), h = Math.Min(r.H, b.H);
        int x = Math.Max(b.X, Math.Min(r.X, b.X + b.W - w));
        int y = Math.Max(b.Y, Math.Min(r.Y, b.Y + b.H - h));
        return new PxRect(x, y, w, h);
    }

    /// <summary>Cuts off whatever part of the rectangle lies outside <paramref name="b"/>.</summary>
    private static PxRect ClipTo(PxRect r, PxRect b)
    {
        int left = Math.Max(r.X, b.X), top = Math.Max(r.Y, b.Y);
        int right = Math.Min(r.X + r.W, b.X + b.W), bottom = Math.Min(r.Y + r.H, b.Y + b.H);
        return new PxRect(left, top, Math.Max(1, right - left), Math.Max(1, bottom - top));
    }

    private static Zone HitTest(POINT p, RECT r)
    {
        bool left = p.X - r.Left < Grip;
        bool right = r.Right - p.X <= Grip;
        bool top = p.Y - r.Top < Grip;
        bool bottom = r.Bottom - p.Y <= Grip;

        if (top && left) return Zone.TopLeft;
        if (top && right) return Zone.TopRight;
        if (bottom && left) return Zone.BottomLeft;
        if (bottom && right) return Zone.BottomRight;
        if (left) return Zone.Left;
        if (right) return Zone.Right;
        if (top) return Zone.Top;
        if (bottom) return Zone.Bottom;
        return Zone.Move;
    }

    private static IntPtr CursorFor(Zone z)
    {
        int id = z switch
        {
            Zone.Left or Zone.Right => NativeMethods.IDC_SIZEWE,
            Zone.Top or Zone.Bottom => NativeMethods.IDC_SIZENS,
            Zone.TopLeft or Zone.BottomRight => NativeMethods.IDC_SIZENWSE,
            Zone.TopRight or Zone.BottomLeft => NativeMethods.IDC_SIZENESW,
            Zone.Move => NativeMethods.IDC_SIZEALL,
            _ => NativeMethods.IDC_ARROW
        };
        return NativeMethods.LoadCursor(IntPtr.Zero, (IntPtr)id);
    }
}
