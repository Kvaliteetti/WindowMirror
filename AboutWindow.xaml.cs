using System.Diagnostics;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Navigation;

namespace WindowMirror;

public partial class AboutWindow : Window
{
    public AboutWindow()
    {
        InitializeComponent();

        VersionText.Text = $"Version {AppInfo.Version}";
        LicenseText.Text = $"Released under the {AppInfo.LicenseName} license.";

        RepoLink.NavigateUri = new Uri(AppInfo.RepositoryUrl);
        RepoLinkText.Text = AppInfo.RepositoryUrl;

        // app.ico contains several sizes; use the largest so the picture is sharp.
        var decoder = BitmapDecoder.Create(new Uri("pack://application:,,,/app.ico"),
            BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        IconImage.Source = decoder.Frames.OrderByDescending(f => f.PixelWidth).First();
    }

    /// <summary>Opens a link in the default browser. This is the only place the app touches the network, and only on a click.</summary>
    private void Link_RequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception)
        {
            // No default browser registered: nothing sensible to do.
        }
        e.Handled = true;
    }
}
