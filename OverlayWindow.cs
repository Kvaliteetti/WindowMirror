namespace WindowMirror;

/// <summary>
/// The target: a click-through window showing a live DWM thumbnail of a region of the source window.
/// Its opacity is set with <see cref="SetOpacity"/>. In edit mode a separate, fully opaque orange
/// <see cref="TargetFrameWindow"/> is shown on top of it and handles moving/resizing; this window
/// follows the frame and forwards its <see cref="FrameWindowBase.UserRectChanged"/> events.
/// </summary>
public sealed class OverlayWindow : FrameWindowBase
{
    private readonly TargetFrameWindow _frame = new();
    private IntPtr _thumb = IntPtr.Zero;
    private PxRect _src;
    private IntPtr _sourceHwnd;
    private int _sourceClientW, _sourceClientH;   // client size of the source window when the thumbnail was last set
    private bool _editMode;
    private bool _selectable;   // edit mode, region not active: clicking this target asks for its region to be selected
    private bool _hiddenByPolicy;   // hidden on purpose (source minimized or inactive): moving the window must not show it

    public OverlayWindow()
    {
        _frame.UserRectChanged += OnFrameMoved;
        _frame.PointerPressed += () =>
        {
            // Clicking the orange frame brings the whole target to the front.
            BringTargetToFront();
        };
    }

    private void OnFrameMoved(PxRect r)
    {
        Place(r);                    // the image window follows the frame
        RaiseUserRectChanged(r);
    }

    protected override void Paint(IntPtr hdc, RECT client) => Fill(hdc, client, 0, 0, 0);

    /// <summary>
    /// Places the target at <paramref name="dst"/> (screen pixels) and mirrors
    /// <paramref name="src"/> (pixels, relative to the source window's client area) into it.
    /// Returns the HRESULT (0 = success).
    /// </summary>
    public int Start(IntPtr source, PxRect src, PxRect dst)
    {
        ReleaseThumbnail();
        _sourceHwnd = source;
        _src = src;

        Place(dst);

        int hr = NativeMethods.DwmRegisterThumbnail(Handle, source, out _thumb);
        if (hr != 0)
        {
            _thumb = IntPtr.Zero;
            return hr;
        }
        return UpdateThumbnail();
    }

    /// <summary>Changes the mirrored region and the window rectangle together (used for live updates).</summary>
    public void SetRegions(PxRect src, PxRect dst)
    {
        _src = src;
        Place(dst);   // also refreshes the thumbnail and the frame
    }

    /// <summary>Changes the mirrored region without re-registering (used for live preview while editing).</summary>
    public void SetSourceRegion(PxRect src)
    {
        _src = src;
        UpdateThumbnail();
    }

    /// <summary>
    /// Sets how opaque the target is (percent, 0–100) using the layered-window alpha, so the mirrored
    /// image fades into whatever is behind it. The orange edit frame is a separate window and is not affected.
    /// </summary>
    public void SetOpacity(double percent)
    {
        byte alpha = (byte)Math.Clamp(Math.Round(percent / 100.0 * 255.0), 0, 255);
        NativeMethods.SetLayeredWindowAttributes(Handle, 0, alpha, NativeMethods.LWA_ALPHA);
    }

    /// <summary>Edit mode shows the orange frame over the target; the target window itself always stays click-through.</summary>
    public override void SetEditing(bool editing)
    {
        if (editing == _editMode) return;   // nothing to change (and no needless re-raising of the frame)
        _editMode = editing;

        if (!editing)
        {
            _frame.Hide();
            return;
        }

        // The orange frame appears on top of the target image.
        if (IsVisible) _frame.Place(CurrentRect, raise: true);
    }

    /// <summary>Brings the whole target in front of the other frames: the image first, then the orange frame on top of it.</summary>
    public void BringTargetToFront()
    {
        BringToFront();
        _frame.BringToFront();
    }

    /// <summary>Raised when the user clicks this target while it is selectable (see <see cref="SetSelectable"/>).</summary>
    public event Action? SelectRequested;

    /// <summary>
    /// In edit mode the targets of the regions that are not active are made clickable, so a click on one of them can
    /// select its region. Otherwise targets are click-through.
    /// </summary>
    public void SetSelectable(bool selectable)
    {
        if (selectable == _selectable) return;

        _selectable = selectable;
        SetClickThrough(!selectable);
    }

    protected override bool OnIdleClick()
    {
        if (!_selectable) return false;

        SelectRequested?.Invoke();
        return true;
    }

    protected override bool AllowShow => !_hiddenByPolicy;

    protected override void OnPlaced()
    {
        UpdateThumbnail();

        // The orange frame follows this window's position and size (its z-order stays above the image).
        if (_editMode && IsVisible) _frame.Place(CurrentRect);
    }

    /// <summary>Shows or hides the target on purpose (source minimized, or inactive with that option on).</summary>
    public void SetVisible(bool visible)
    {
        _hiddenByPolicy = !visible;
        if (_thumb == IntPtr.Zero) return;

        if (visible && !IsVisible)
        {
            Show();
            if (_editMode) _frame.Place(CurrentRect);
        }
        else if (!visible && IsVisible)
        {
            Hide();
            _frame.Hide();
        }
    }

    public void Clear()
    {
        ReleaseThumbnail();
        Hide();
        _frame.Hide();
    }

    public override void Close()
    {
        ReleaseThumbnail();
        _frame.Close();
        base.Close();
    }

    /// <summary>Re-clips the region if the source window has been resized since the thumbnail was last set.</summary>
    public void RefreshIfSourceResized()
    {
        if (_thumb == IntPtr.Zero || _sourceHwnd == IntPtr.Zero) return;
        if (!NativeMethods.GetClientRect(_sourceHwnd, out var sc)) return;
        if (sc.Right == _sourceClientW && sc.Bottom == _sourceClientH) return;

        UpdateThumbnail();
    }

    /// <summary>
    /// Shows the part of the source region that lies inside the source window's client area. That part is drawn in
    /// the matching place of the target, at the same scale as the whole region would have; whatever lies outside the
    /// window stays black (the target window's own background).
    /// </summary>
    private int UpdateThumbnail()
    {
        if (_thumb == IntPtr.Zero) return 0;

        NativeMethods.GetClientRect(Handle, out var c);   // this window, i.e. the whole target
        if (c.Right <= 0 || c.Bottom <= 0) return 0;

        NativeMethods.GetClientRect(_sourceHwnd, out var sc);
        _sourceClientW = sc.Right;
        _sourceClientH = sc.Bottom;
        PxRect visible = _src.Intersect(new PxRect(0, 0, sc.Right, sc.Bottom));

        var props = new DWM_THUMBNAIL_PROPERTIES
        {
            dwFlags = NativeMethods.DWM_TNP_RECTDESTINATION | NativeMethods.DWM_TNP_OPACITY |
                      NativeMethods.DWM_TNP_VISIBLE | NativeMethods.DWM_TNP_SOURCECLIENTAREAONLY,
            opacity = 255,
            fSourceClientAreaOnly = true   // source coordinates are always relative to the client area
        };

        if (visible.IsEmpty)
        {
            // Nothing of the region is inside the window: the target stays black.
            props.fVisible = false;
            props.rcDestination = new RECT(0, 0, c.Right, c.Bottom);
        }
        else
        {
            // Where the visible part goes inside the target: the same fraction of the target as of the region.
            double sx = (double)c.Right / _src.W, sy = (double)c.Bottom / _src.H;
            int left = (int)Math.Round((visible.X - _src.X) * sx);
            int top = (int)Math.Round((visible.Y - _src.Y) * sy);
            int right = Math.Max(left + 1, (int)Math.Round((visible.Right - _src.X) * sx));
            int bottom = Math.Max(top + 1, (int)Math.Round((visible.Bottom - _src.Y) * sy));

            props.dwFlags |= NativeMethods.DWM_TNP_RECTSOURCE;
            props.fVisible = true;
            props.rcSource = new RECT(visible.X, visible.Y, visible.Right, visible.Bottom);
            props.rcDestination = new RECT(left, top, right, bottom);
        }

        return NativeMethods.DwmUpdateThumbnailProperties(_thumb, ref props);
    }

    private void ReleaseThumbnail()
    {
        if (_thumb != IntPtr.Zero)
        {
            NativeMethods.DwmUnregisterThumbnail(_thumb);
            _thumb = IntPtr.Zero;
        }
    }
}
