namespace WindowMirror;

/// <summary>
/// Semi-transparent blue frame drawn over the source window in edit mode,
/// marking the region being mirrored. Move/resize it to change the source region.
/// </summary>
public sealed class SourceFrameWindow : FrameWindowBase
{
    private const int BorderThickness = 2;

    public SourceFrameWindow()
    {
        // The whole window is semi-transparent so the source window stays visible underneath.
        NativeMethods.SetLayeredWindowAttributes(Handle, 0, 110, NativeMethods.LWA_ALPHA);
    }

    protected override void Paint(IntPtr hdc, RECT client)
    {
        Fill(hdc, client, 0, 90, 200);   // darker blue border

        var inner = new RECT(client.Left + BorderThickness, client.Top + BorderThickness,
                             client.Right - BorderThickness, client.Bottom - BorderThickness);
        if (inner.Right > inner.Left && inner.Bottom > inner.Top)
            Fill(hdc, inner, 90, 200, 255);   // lighter blue fill
    }
}
