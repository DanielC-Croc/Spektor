using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Spektor.Services;

namespace Spektor.Views;

/// <summary>Small modal prompt for a preset name. Shows "Replace" when the name already exists.</summary>
public partial class NamePromptDialog : Window
{
    private readonly HashSet<string> _existing;

    public NamePromptDialog(string title, string initialName = "", IEnumerable<string>? existingNames = null)
    {
        InitializeComponent();
        WindowAppearance.ApplyDarkTitleBar(this);

        Title = string.IsNullOrWhiteSpace(title) ? "Save preset" : title.Trim();
        HeadingText.Text = Title;
        _existing = new HashSet<string>(
            (existingNames ?? Array.Empty<string>()).Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()),
            StringComparer.OrdinalIgnoreCase);

        NameBox.Text = initialName ?? "";
        Loaded += (_, _) =>
        {
            NameBox.Focus();
            NameBox.SelectAll();
            UpdateState();
        };
        UpdateState();
    }

    public string PresetName => ExportPresetsService.NormalizeName(NameBox.Text);

    private void NameBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateState();

    private void UpdateState()
    {
        if (SaveButton is null || HintText is null)
        {
            return;
        }

        var name = ExportPresetsService.NormalizeName(NameBox.Text);
        if (name.Length == 0)
        {
            SaveButton.IsEnabled = false;
            SaveButton.Content = "Save";
            HintText.Text = "Enter a preset name.";
            HintText.Foreground = (Brush)FindResource("AshBrush");
            return;
        }

        SaveButton.IsEnabled = true;
        if (_existing.Contains(name))
        {
            SaveButton.Content = "Replace";
            HintText.Text = "A preset with this name already exists. Replace it?";
            HintText.Foreground = (Brush)FindResource("SignalLightBrush");
        }
        else
        {
            SaveButton.Content = "Save";
            HintText.Text = "Up to 40 characters.";
            HintText.Foreground = (Brush)FindResource("AshBrush");
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (ExportPresetsService.NormalizeName(NameBox.Text).Length == 0)
        {
            return;
        }

        DialogResult = true;
    }
}
