using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Spektor.Models;
using Spektor.Services;

namespace Spektor.Views;

/// <summary>
/// Details window: reads, edits and saves the metadata of the open photo or video.
/// Container tags are editable rows; technical file information stays read-only.
/// </summary>
public partial class MediaDetailsWindow : Window
{
    private sealed class TagRow
    {
        public TextBox? KeyBox { get; init; }
        public TextBlock? KeyLabel { get; init; }
        public TextBox ValueBox { get; init; } = null!;
        public Button? RemoveButton { get; init; }
        public string Key => (KeyBox?.Text ?? KeyLabel?.Text ?? "").Trim();
        public string Value => ValueBox.Text ?? "";
    }

    private readonly string _filePath;
    private readonly AppSettings _settings;
    private readonly List<TagRow> _rows = new();
    private MediaMetadataSnapshot? _snapshot;
    private bool _busy;

    /// <summary>True after at least one successful save in this window.</summary>
    public bool Saved { get; private set; }

    public MediaDetailsWindow(string filePath, AppSettings settings)
    {
        InitializeComponent();
        WindowAppearance.ApplyDarkTitleBar(this);

        _filePath = (filePath ?? "").Trim();
        _settings = (settings ?? new AppSettings()).Clone();
        HeaderFileNameText.Text = _filePath.Length == 0 ? "No file" : Path.GetFileName(_filePath);
        HeaderPathText.Text = _filePath;
        HeaderPathText.ToolTip = _filePath.Length == 0 ? null : _filePath;
        HeaderFormatText.Text = "";
        TagsHintText.Text = "";
        StatusText.Text = "";
        DetailsSaveButton.IsEnabled = false;
        DetailsAddTagButton.IsEnabled = false;
    }

    /// <summary>Opens the Details window modally. Returns true when metadata was saved.</summary>
    public static bool ShowDetails(Window? owner, string filePath, AppSettings settings)
    {
        var window = new MediaDetailsWindow(filePath, settings);
        if (owner is not null && owner.IsLoaded)
        {
            try
            {
                window.Owner = owner;
            }
            catch (InvalidOperationException)
            {
            }
        }

        window.ShowDialog();
        return window.Saved;
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        await RefreshAsync();
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_busy)
        {
            e.Cancel = true;
        }
    }

    // =====================================================================
    // Loading and rendering
    // =====================================================================

    private async Task RefreshAsync(string? successMessage = null)
    {
        SetBusy(true);
        SetStatus("Reading metadata…", false);
        MediaMetadataSnapshot snapshot;
        try
        {
            var path = _filePath;
            var settings = _settings;
            snapshot = await Task.Run(() => MediaMetadataService.Read(path, settings));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException or ArgumentException or System.Text.Json.JsonException)
        {
            snapshot = new MediaMetadataSnapshot
            {
                FilePath = _filePath,
                FileName = Path.GetFileName(_filePath),
                FormatLabel = "File",
                Error = "Metadata could not be read: " + ex.Message,
                WriteHint = "Close the window and open the file again."
            };
        }

        ApplySnapshot(snapshot);
        SetBusy(false);

        if (!string.IsNullOrEmpty(successMessage))
        {
            SetStatus(successMessage, false);
        }
        else if (!string.IsNullOrEmpty(snapshot.Error))
        {
            SetStatus(snapshot.Error, true);
        }
        else if (snapshot.CanEditTags)
        {
            SetStatus("No changes are written until you press Save metadata.", false);
        }
        else
        {
            SetStatus(snapshot.WriteHint, false);
        }
    }

    private void ApplySnapshot(MediaMetadataSnapshot snapshot)
    {
        _snapshot = snapshot;

        HeaderFileNameText.Text = string.IsNullOrEmpty(snapshot.FileName) ? Path.GetFileName(_filePath) : snapshot.FileName;
        HeaderPathText.Text = _filePath;
        HeaderPathText.ToolTip = _filePath.Length == 0 ? null : _filePath;
        HeaderFormatText.Text = snapshot.FormatLabel + (snapshot.CanEditTags ? "" : "  ·  read-only");

        TagsPanel.Children.Clear();
        _rows.Clear();
        foreach (var tag in snapshot.Tags)
        {
            AddTagRow(snapshot.KeyEditable, tag.Key, tag.Value, focusNewRow: false);
        }

        UpdateTagHeaderState();

        var hintParts = new List<string>();
        if (snapshot.CanEditTags)
        {
            hintParts.Add("Edit the values below. An empty value removes that tag.");
        }

        if (!string.IsNullOrWhiteSpace(snapshot.WriteHint))
        {
            hintParts.Add(snapshot.WriteHint);
        }

        TagsHintText.Text = string.Join(" ", hintParts);
        DetailsAddTagButton.Visibility = snapshot.CanAddTags && snapshot.CanEditTags ? Visibility.Visible : Visibility.Collapsed;

        ExtraTagsPanel.Children.Clear();
        foreach (var tag in snapshot.ExtraTags)
        {
            ExtraTagsPanel.Children.Add(BuildReadOnlyRow(tag.Key, tag.Value, 230));
        }

        ExtraTagsSection.Visibility = snapshot.ExtraTags.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        SectionsPanel.Children.Clear();
        foreach (var section in snapshot.Sections.Where(item => item.Rows.Count > 0).OrderBy(item => item.Order))
        {
            SectionsPanel.Children.Add(BuildMetadataSection(section));
        }

        InfoPanel.Children.Clear();
        foreach (var tag in snapshot.Info)
        {
            InfoPanel.Children.Add(BuildReadOnlyRow(tag.Key, tag.Value, 180));
        }

        UpdateButtons();
    }

    private UIElement BuildMetadataSection(MetadataSection section)
    {
        var border = new Border
        {
            Style = (Style)FindResource("SectionPanel"),
            Margin = new Thickness(0, 0, 0, 14)
        };

        var panel = new StackPanel();
        panel.Children.Add(new TextBlock
        {
            Style = (Style)FindResource("SectionTitleText"),
            Text = section.Title
        });

        if (!string.IsNullOrWhiteSpace(section.Hint))
        {
            panel.Children.Add(new TextBlock
            {
                Style = (Style)FindResource("HintText"),
                Margin = new Thickness(0, 5, 0, 0),
                TextWrapping = TextWrapping.Wrap,
                Text = section.Hint
            });
        }

        var rows = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        foreach (var row in section.Rows)
        {
            rows.Children.Add(BuildReadOnlyRow(row.Key, row.Value, 180));
        }

        panel.Children.Add(rows);

        var actionLabel = (section.ActionLabel ?? "").Trim();
        var actionUrl = (section.ActionUrl ?? "").Trim();
        if (actionLabel.Length > 0 && actionUrl.Length > 0)
        {
            var button = new Button
            {
                Content = actionLabel,
                Style = (Style)FindResource("DenseButton"),
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 4, 0, 0),
                ToolTip = actionUrl
            };
            AutomationProperties.SetName(button, actionLabel);
            button.Click += (_, _) => OpenExternalLink(actionUrl);
            panel.Children.Add(button);
        }

        border.Child = panel;
        return border;
    }

    private void OpenExternalLink(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            SetStatus("This link is not valid.", true);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException or IOException)
        {
            SetStatus("Could not open the link: " + ex.Message, true);
        }
    }

    private void AddTagRow(bool keyEditable, string key, string value, bool focusNewRow)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(170) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        TextBox? keyBox = null;
        TextBlock? keyLabel = null;
        if (keyEditable)
        {
            keyBox = new TextBox
            {
                Style = (Style)FindResource("DarkTextBox"),
                Height = 30,
                FontSize = 12,
                Margin = new Thickness(0, 0, 8, 0),
                Text = key,
                ToolTip = "Tag name",
                VerticalAlignment = VerticalAlignment.Center
            };
            AutomationProperties.SetName(keyBox, "Tag name");
            Grid.SetColumn(keyBox, 0);
            grid.Children.Add(keyBox);
        }
        else
        {
            keyLabel = new TextBlock
            {
                Text = key,
                Foreground = (Brush)FindResource("FogBrush"),
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Grid.SetColumn(keyLabel, 0);
            grid.Children.Add(keyLabel);
        }

        var valueBox = new TextBox
        {
            Style = (Style)FindResource("DarkTextBox"),
            Height = 32,
            FontSize = 12,
            Text = value,
            ToolTip = "Tag value",
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetName(valueBox, "Tag value");
        Grid.SetColumn(valueBox, 1);
        grid.Children.Add(valueBox);

        Button? removeButton = null;
        if (keyEditable)
        {
            removeButton = new Button
            {
                Content = "Remove",
                Style = (Style)FindResource("DenseButton"),
                Height = 30,
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "Remove this tag"
            };
            Grid.SetColumn(removeButton, 2);
            grid.Children.Add(removeButton);
        }

        var row = new TagRow
        {
            KeyBox = keyBox,
            KeyLabel = keyLabel,
            ValueBox = valueBox,
            RemoveButton = removeButton
        };

        if (removeButton is not null)
        {
            removeButton.Click += (_, _) =>
            {
                TagsPanel.Children.Remove(grid);
                _rows.Remove(row);
                UpdateTagHeaderState();
            };
        }

        _rows.Add(row);
        TagsPanel.Children.Add(grid);

        if (focusNewRow)
        {
            if (keyBox is not null)
            {
                keyBox.Focus();
                keyBox.BringIntoView();
            }
            else
            {
                valueBox.Focus();
                valueBox.BringIntoView();
            }
        }
    }

    private void UpdateTagHeaderState()
    {
        var hasRows = _rows.Count > 0;
        TagHeaderRow.Visibility = hasRows ? Visibility.Visible : Visibility.Collapsed;
        TagsEmptyText.Visibility = hasRows ? Visibility.Collapsed : Visibility.Visible;
        if (_snapshot is null)
        {
            return;
        }

        TagsEmptyText.Text = _snapshot.CanEditTags
            ? (_snapshot.CanAddTags ? "No tags stored in this file yet. Use Add tag to add one." : "No metadata is stored in this image yet. Enter values above and save.")
            : "No editable tags are stored in this file.";
    }

    private UIElement BuildReadOnlyRow(string key, string value, double labelWidth)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 7) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(labelWidth) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var label = new TextBlock
        {
            Text = key,
            Foreground = (Brush)FindResource("AshBrush"),
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 0, 10, 0)
        };
        Grid.SetColumn(label, 0);
        grid.Children.Add(label);

        var valueText = new TextBlock
        {
            Text = string.IsNullOrEmpty(value) ? "—" : value,
            Foreground = (Brush)FindResource("FogBrush"),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Top
        };
        if (value.Length > 60)
        {
            valueText.ToolTip = value;
        }

        Grid.SetColumn(valueText, 1);
        grid.Children.Add(valueText);
        return grid;
    }

    private List<MetadataTag> ReadRows() =>
        _rows.Select(row => new MetadataTag { Key = row.Key, Value = row.Value }).ToList();

    private void UpdateButtons()
    {
        var ready = !_busy && _snapshot is not null && _snapshot.CanEditTags && string.IsNullOrEmpty(_snapshot.Error);
        DetailsSaveButton.IsEnabled = ready;
        DetailsAddTagButton.IsEnabled = ready && _snapshot is not null && _snapshot.CanAddTags;
        DetailsCancelButton.IsEnabled = !_busy;
        DetailsCloseButton.IsEnabled = !_busy;
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        UpdateButtons();
    }

    private void SetStatus(string? message, bool isError)
    {
        StatusText.Text = message ?? "";
        var key = isError ? "ErrorBrush" : "FogBrush";
        StatusText.Foreground = TryFindResource(key) as Brush ?? Brushes.LightGray;
    }

    // =====================================================================
    // User actions
    // =====================================================================

    private void AddTag_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _snapshot is null || !_snapshot.CanAddTags || !_snapshot.CanEditTags)
        {
            return;
        }

        AddTagRow(keyEditable: true, key: "", value: "", focusNewRow: true);
        UpdateTagHeaderState();
        SetStatus("Type a tag name and value, then press Save metadata.", false);
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _snapshot is null)
        {
            return;
        }

        var snapshot = _snapshot;
        if (!snapshot.CanEditTags)
        {
            SetStatus(snapshot.WriteHint.Length > 0 ? snapshot.WriteHint : "This format is read-only here.", true);
            return;
        }

        var rows = ReadRows();
        if (MediaMetadataService.NormalizeRows(rows, snapshot, out var error) is null)
        {
            SetStatus(error ?? "Check the tag rows.", true);
            return;
        }

        SetBusy(true);
        SetStatus("Saving metadata…", false);
        try
        {
            await Task.Run(() => MediaMetadataService.Save(_filePath, snapshot, rows, _settings));
            Saved = true;
            await RefreshAsync($"Metadata saved to {Path.GetFileName(_filePath)}.");
        }
        catch (Exception ex) when (ex is MetadataWriteException or IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException or ArgumentException)
        {
            SetBusy(false);
            SetStatus("Metadata was not saved. " + ex.Message, true);
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (!_busy)
        {
            Close();
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        if (!_busy)
        {
            Close();
        }
    }
}
