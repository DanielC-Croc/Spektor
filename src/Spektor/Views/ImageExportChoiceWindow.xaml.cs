using System.IO;
using System.Windows;
using Spektor.Services;

namespace Spektor.Views;

public enum ImageExportChoice
{
    None,
    Replace,
    Copy
}

/// <summary>
/// Modal choice shown after pressing Export in the image editor: replace the original file or save a new copy.
/// Replace is only offered when the export format matches the original file's format family.
/// </summary>
public partial class ImageExportChoiceWindow : Window
{
    public ImageExportChoiceWindow(string sourcePath, string format, bool canReplace, string? replaceBlockReason)
    {
        InitializeComponent();
        WindowAppearance.ApplyDarkTitleBar(this);

        var normalizedFormat = ImageEditFormats.Normalize(format);
        var fileName = Path.GetFileName(sourcePath ?? "image");
        FormatHintText.Text = $"The edited image will be written as {ImageEditFormats.DisplayName(normalizedFormat)} at full resolution.";

        if (canReplace)
        {
            ReplaceHintText.Text = $"Overwrites {fileName}. This cannot be undone from Spektor. Save a project first if you may want the edits again.";
            ReplaceButton.IsEnabled = true;
            ReplaceButton.ToolTip = "Overwrite the original image with the edited result";
        }
        else
        {
            ReplaceHintText.Text = string.IsNullOrWhiteSpace(replaceBlockReason)
                ? $"Replacing the original needs the source file format. Choose {ImageEditFormats.DisplayName(normalizedFormat)} with Save a copy instead."
                : replaceBlockReason;
            ReplaceButton.IsEnabled = false;
            ReplaceButton.ToolTip = ReplaceHintText.Text;
        }

        CopyHintText.Text = $"Saves a new {Path.GetFileNameWithoutExtension(fileName)}_edited{ImageEditFormats.Extension(normalizedFormat)} file next to the original. The original stays untouched.";

        Loaded += (_, _) =>
        {
            if (ReplaceButton.IsEnabled)
            {
                ReplaceButton.Focus();
            }
            else
            {
                CopyButton.Focus();
            }
        };
    }

    public ImageExportChoice Choice { get; private set; } = ImageExportChoice.None;

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        Choice = ImageExportChoice.Copy;
        DialogResult = true;
    }

    private void Replace_Click(object sender, RoutedEventArgs e)
    {
        if (!ReplaceButton.IsEnabled)
        {
            return;
        }

        Choice = ImageExportChoice.Replace;
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        Choice = ImageExportChoice.None;
        DialogResult = false;
    }
}
