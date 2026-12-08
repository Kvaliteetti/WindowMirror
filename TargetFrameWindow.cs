using System.Runtime.InteropServices;

namespace WindowMirror;

/// <summary>
/// The orange frame shown around the target in edit mode. It is a separate window on top of the target,
/// exactly the same size, so it is not affected by the target's opacity and the mirrored image keeps its
/// full size: the frame is simply drawn over the image's outermost pixels.
///
/// It uses per-pixel alpha: the border is opaque orange and the inside is almost fully transparent
/// (alpha 1, black), which is invisible but still catches the mouse, so the middle can be dragged to move.
/// </summary>
public sealed class TargetFrameWindow : FrameWindowBase
{
    private const int BorderThickness = 4;
    private const int RingColor = unchecked((int)0xFFFF8C00);   // opaque orange, premultiplied ARGB
    private const int InteriorColor = 0x01000000;               // alpha 1, black

    private int[] _pixels = Array.Empty<int>();
    private int _bitmapW, _bitmapH;

    public TargetFrameWindow() : base(perPixelAlpha: true)
    {
        UniformResize = true;   // the target's size is source size × scale, so resizing only changes the scale
        SetEditing(true);       // this window exists to be dragged, so it always receives the mouse
    }

    // The contents come from UpdateLayeredWindow, not from WM_PAINT.
    protected override void Paint(IntPtr hdc, RECT client) { }

    protected override void OnPlaced() => UpdateBitmap();

    // A frame that was hidden is drawn again from scratch the next time it is shown, so it never comes back empty.
    protected override void OnHidden()
    {
        _bitmapW = 0;
        _bitmapH = 0;
    }

    private void UpdateBitmap()
    {
        if (!IsVisible) return;

        NativeMethods.GetWindowRect(Handle, out var wr);
        int w = wr.Right - wr.Left, h = wr.Bottom - wr.Top;
        if (w <= 0 || h <= 0) return;
        if (w == _bitmapW && h == _bitmapH) return;   // a plain move keeps the existing picture

        int count = w * h;
        if (_pixels.Length < count) _pixels = new int[count];
        FillPixels(_pixels, w, h);

        var header = new BITMAPINFOHEADER
        {
            biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
            biWidth = w,
            biHeight = -h,          // negative = top-down rows
            biPlanes = 1,
            biBitCount = 32,
            biCompression = 0       // BI_RGB
        };

        IntPtr memDc = NativeMethods.CreateCompatibleDC(IntPtr.Zero);
        IntPtr dib = IntPtr.Zero;
        IntPtr old = IntPtr.Zero;

        try
        {
            dib = NativeMethods.CreateDIBSection(memDc, ref header, 0, out IntPtr bits, IntPtr.Zero, 0);
            if (dib == IntPtr.Zero || bits == IntPtr.Zero) return;

            old = NativeMethods.SelectObject(memDc, dib);
            Marshal.Copy(_pixels, 0, bits, count);

            var size = new SIZE { cx = w, cy = h };
            var src = new POINT(0, 0);
            var blend = new BLENDFUNCTION
            {
                BlendOp = 0,                 // AC_SRC_OVER
                BlendFlags = 0,
                SourceConstantAlpha = 255,
                AlphaFormat = 1              // AC_SRC_ALPHA: use the per-pixel alpha
            };

            if (NativeMethods.UpdateLayeredWindow(Handle, IntPtr.Zero, IntPtr.Zero, ref size,
                                                  memDc, ref src, 0, ref blend, NativeMethods.ULW_ALPHA))
            {
                _bitmapW = w;
                _bitmapH = h;
            }
        }
        finally
        {
            if (old != IntPtr.Zero) NativeMethods.SelectObject(memDc, old);
            if (dib != IntPtr.Zero) NativeMethods.DeleteObject(dib);
            NativeMethods.DeleteDC(memDc);
        }
    }

    /// <summary>Orange ring around a nearly transparent interior.</summary>
    private static void FillPixels(int[] px, int w, int h)
    {
        int t = Math.Min(BorderThickness, (Math.Min(w, h) + 1) / 2);

        Array.Fill(px, InteriorColor, 0, w * h);
        Array.Fill(px, RingColor, 0, t * w);                      // top
        Array.Fill(px, RingColor, (h - t) * w, t * w);            // bottom
        for (int y = t; y < h - t; y++)
        {
            Array.Fill(px, RingColor, y * w, t);                  // left
            Array.Fill(px, RingColor, y * w + w - t, t);          // right
        }
    }
}
