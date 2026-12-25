using System.Windows;
using System.Windows.Controls;

namespace Hdlss.App.Views;

/// <summary>Small themed question with a primary action and a cancel button. Enter and Esc = cancel (the primary action may be destructive).</summary>
public partial class ChoiceDialog : Window
{
    private readonly List<RadioButton> _options = [];

    /// <param name="mustTick">When set, a check box with this text must be ticked before the primary button works.</param>
    /// <param name="options">When set, radio choices under the message; the first is selected.</param>
    /// <param name="danger">The primary action is destructive: shown with the danger style.</param>
    public ChoiceDialog(string title, string message, string primary, string cancel, string? mustTick = null,
        IReadOnlyList<string>? options = null, bool danger = false)
    {
        InitializeComponent();
        Title = title;
        MessageText.Text = message;
        PrimaryButton.Content = primary;
        CancelButton.Content = cancel;
        if (danger) PrimaryButton.Style = (Style)FindResource("DangerButton");
        if (options is { Count: > 0 })
        {
            foreach (var text in options)
            {
                var radio = new RadioButton
                {
                    GroupName = "choice", Margin = new Thickness(0, 0, 0, 8), IsChecked = _options.Count == 0,
                    Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
                };
                _options.Add(radio);
                OptionsPanel.Children.Add(radio);
            }
            OptionsPanel.Visibility = Visibility.Visible;
        }
        if (mustTick != null)
        {
            TickBox.Content = mustTick;
            TickBox.Visibility = Visibility.Visible;
            PrimaryButton.IsEnabled = false;
            PrimaryButton.Style = (Style)FindResource("DangerButton");
        }
    }

    /// <summary>Index of the radio choice picked (0 when there are none).</summary>
    public int SelectedOption => Math.Max(0, _options.FindIndex(r => r.IsChecked == true));

    private void Tick_Changed(object sender, RoutedEventArgs e) => PrimaryButton.IsEnabled = TickBox.IsChecked == true;

    private void Primary_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
