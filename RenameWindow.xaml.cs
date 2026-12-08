using System.Windows;

namespace WindowMirror;

/// <summary>Small dialog that asks for a new name for a region.</summary>
public partial class RenameWindow : Window
{
    private readonly Func<string, bool> _isTaken;

    /// <summary>The name that was entered (valid when the dialog returned true).</summary>
    public string RegionName { get; private set; } = "";

    /// <param name="current">The name the text box starts with.</param>
    /// <param name="isNameTaken">Tells whether another region already uses a name.</param>
    public RenameWindow(string current, Func<string, bool> isNameTaken)
    {
        InitializeComponent();
        _isTaken = isNameTaken;

        NameBox.Text = current;
        Loaded += (_, _) =>
        {
            NameBox.Focus();
            NameBox.SelectAll();
        };
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        string name = NameBox.Text.Trim();

        if (name.Length == 0)
        {
            ErrorText.Text = "Enter a name.";
            return;
        }
        if (_isTaken(name))
        {
            ErrorText.Text = "Another region already has this name.";
            return;
        }

        RegionName = name;
        DialogResult = true;
    }
}
