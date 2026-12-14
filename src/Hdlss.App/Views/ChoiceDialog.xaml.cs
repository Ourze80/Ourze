using System.Windows;

namespace Hdlss.App.Views;

/// <summary>Small themed question with a primary action and a cancel button. Enter and Esc = cancel (the primary action may be destructive).</summary>
public partial class ChoiceDialog : Window
{
    /// <param name="mustTick">When set, a check box with this text must be ticked before the primary button works.</param>
    public ChoiceDialog(string title, string message, string primary, string cancel, string? mustTick = null)
    {
        InitializeComponent();
        Title = title;
        MessageText.Text = message;
        PrimaryButton.Content = primary;
        CancelButton.Content = cancel;
        if (mustTick != null)
        {
            TickBox.Content = mustTick;
            TickBox.Visibility = Visibility.Visible;
            PrimaryButton.IsEnabled = false;
            PrimaryButton.Style = (Style)FindResource("DangerButton");
        }
    }

    private void Tick_Changed(object sender, RoutedEventArgs e) => PrimaryButton.IsEnabled = TickBox.IsChecked == true;

    private void Primary_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
