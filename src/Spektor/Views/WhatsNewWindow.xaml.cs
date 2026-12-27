using System.Windows;
using Spektor.Services;

namespace Spektor.Views;

/// <summary>Release notes shown once after Spektor updated itself to a new version.</summary>
public partial class WhatsNewWindow : Window
{
    public WhatsNewWindow(string version, string notes)
    {
        InitializeComponent();
        WindowAppearance.ApplyDarkTitleBar(this);

        Title = $"What's new in Spektor {version}";
        VersionText.Text = $"Spektor {version}";
        NotesText.Text = AppUpdater.MarkdownToText(notes);
        Loaded += (_, _) =>
        {
            if (CloseButton is not null)
            {
                CloseButton.Focus();
            }
        };
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
