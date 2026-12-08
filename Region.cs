using System.ComponentModel;

namespace WindowMirror;

/// <summary>
/// One source/target pair: a region of the source window (in client-area pixels) and the target
/// that shows it on the screen. Every region has its own target window.
/// </summary>
public sealed class Region : INotifyPropertyChanged
{
    private string _name;

    public Region(string name)
    {
        _name = name;
    }

    /// <summary>The name shown in the region list (and used by --region on the command line).</summary>
    public string Name
    {
        get => _name;
        set
        {
            if (_name == value) return;
            _name = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Name)));   // refreshes the drop-down
        }
    }

    /// <summary>The part of the source window that is mirrored, in client-area pixels.</summary>
    public PxRect Source { get; set; } = new(0, 0, 400, 300);

    /// <summary>The target's size is the source size times this.</summary>
    public double Scale { get; set; } = 1;

    /// <summary>Top-left corner of the target on the screen.</summary>
    public int TargetX { get; set; } = 408;
    public int TargetY { get; set; }

    /// <summary>False while the target still has the default spot (just right of the source region).</summary>
    public bool TargetPositionCustom { get; set; }

    /// <summary>Opacity of the target in percent, 0 to 100.</summary>
    public double Opacity { get; set; } = 100;

    /// <summary>Show the target only while the source window is the active window.</summary>
    public bool HideWhenInactive { get; set; }

    /// <summary>The target window (and, in edit mode, its orange frame). It stays hidden until mirroring starts.</summary>
    public OverlayWindow Overlay { get; } = new();

    public event PropertyChangedEventHandler? PropertyChanged;
}
