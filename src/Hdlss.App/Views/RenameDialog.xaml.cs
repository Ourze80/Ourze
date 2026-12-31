using System.Windows;

namespace Hdlss.App.Views;

/// <summary>One text box for a game's display name; Enter saves, Esc cancels.</summary>
public partial class RenameDialog : Window
{
    public RenameDialog(string current)
    {
        InitializeComponent();
        NameBox.Text = current;
        Loaded += (_, _) =>
        {
            NameBox.Focus();
            NameBox.SelectAll();
        };
    }

    public string Value => NameBox.Text;

    private void Save_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
