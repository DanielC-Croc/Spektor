using System.Windows;
using System.Windows.Input;
using Spektor.Services;

namespace Spektor.Views;

/// <summary>Styled modal confirmation shown before editor work is cleared. Enter and Esc keep the editor.</summary>
public partial class ExitEditorDialog : Window
{
    public ExitEditorDialog(string? countDetail = null)
    {
        InitializeComponent();
        WindowAppearance.ApplyDarkTitleBar(this);
        if (!string.IsNullOrWhiteSpace(countDetail))
        {
            CountText.Text = countDetail;
            CountText.Visibility = Visibility.Visible;
        }

        Loaded += (_, _) =>
        {
            StayButton.Focus();
            Keyboard.Focus(StayButton);
        };
    }

    private void Stay_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }

    private void Exit_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
    }
}
