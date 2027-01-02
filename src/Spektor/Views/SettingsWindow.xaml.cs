using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Spektor.Models;
using Spektor.Services;

namespace Spektor.Views;

public partial class SettingsWindow : Window
{
    private readonly AppSettings _original;
    private readonly AppSettings _live;
    private readonly string _originalPassword;
    private readonly List<LanguageOption> _subtitleLanguageOptions;
    private readonly List<LanguageOption> _speechLanguageOptions;
    private readonly ShellContextMenu _shellMenu = new();
    private CancellationTokenSource? _modelDownloadCts;
    private bool _modelDownloading;
    private bool _tokenForgotten;
    private bool _loaded;
    private bool _settingsNavReady;
    private string? _activeSectionName;
    private bool _scrollHighlightLocked;
    private bool _themePreviewReady;

    private sealed record ThemeOption(string Id, string Label);
    private sealed record ThemeModeOption(string Value, string Label);

    public SettingsWindow(AppSettings current)
    {
        InitializeComponent();
        WindowAppearance.ApplyDarkTitleBar(this);

        _live = current;
        _original = current.Clone();
        _originalPassword = current.OpenSubtitlesPassword;

        PreferredQualityBox.ItemsSource = new[]
        {
            new QualityOption(VideoQuality.Best, "Best"),
            new QualityOption(VideoQuality.P1080, "1080p"),
            new QualityOption(VideoQuality.P720, "720p"),
            new QualityOption(VideoQuality.P480, "480p")
        };

        ForwardSlider.Value = current.ForwardBufferMb;
        BackSlider.Value = current.BackBufferMb;
        ForwardValueText.Text = $"{current.ForwardBufferMb} MB";
        BackValueText.Text = $"{current.BackBufferMb} MB";

        SkipSlider.Value = current.SkipSeconds;
        SkipValueText.Text = $"{current.SkipSeconds} s";
        ScreenshotToastSlider.Value = Math.Clamp(current.ScreenshotToastSeconds, 1, 15);
        ScreenshotToastValueText.Text = $"{Math.Clamp(current.ScreenshotToastSeconds, 1, 15)} s";
        LinkTimeoutSlider.Value = Math.Clamp(current.LinkTimeoutSeconds, YtDlpService.MinTimeoutSeconds, YtDlpService.MaxTimeoutSeconds);
        LinkTimeoutValueText.Text = $"{(int)Math.Round(LinkTimeoutSlider.Value)} s";
        CaptureFolderBox.Text = current.CaptureFolder;

        var quality = VideoQualityExtensions.Parse(current.PreferredMaxResolution);
        PreferredQualityBox.SelectedItem = PreferredQualityBox.Items.Cast<QualityOption>().FirstOrDefault(q => q.Value == quality)
                                          ?? PreferredQualityBox.Items[0];

        var sideOptions = new[]
        {
            new SideOption("Right", "Right side"),
            new SideOption("Left", "Left side")
        };
        QueueSidebarSideBox.ItemsSource = sideOptions;
        QueueSidebarSideBox.SelectedItem = sideOptions.FirstOrDefault(o => string.Equals(o.Value, current.QueueSidebarSide, StringComparison.OrdinalIgnoreCase))
                                           ?? sideOptions[0];

        RememberPlaybackStateCheck.IsChecked = current.RememberPlaybackState;
        ShowSeekPreviewCheck.IsChecked = current.ShowSeekPreview;
        ShowStoryboardCheck.IsChecked = current.ShowStoryboard;
        AlwaysOnTopCheck.IsChecked = current.AlwaysOnTop;
        GlobalMediaKeysCheck.IsChecked = current.GlobalMediaKeys;

        var wheelVideoOptions = new[]
        {
            new WheelOption("Volume", "Volume (±5%)"),
            new WheelOption("Seek", "Seek (skip amount)"),
            new WheelOption("Off", "Off")
        };
        WheelOnVideoBox.ItemsSource = wheelVideoOptions;
        WheelOnVideoBox.SelectedItem = wheelVideoOptions.FirstOrDefault(o => string.Equals(o.Value, current.WheelOnVideo, StringComparison.OrdinalIgnoreCase))
                                         ?? wheelVideoOptions[0];
        var wheelTimelineOptions = new[]
        {
            new WheelOption("Seek", "Seek (skip amount)"),
            new WheelOption("Volume", "Volume (±5%)"),
            new WheelOption("Off", "Off")
        };
        WheelOnTimelineBox.ItemsSource = wheelTimelineOptions;
        WheelOnTimelineBox.SelectedItem = wheelTimelineOptions.FirstOrDefault(o => string.Equals(o.Value, current.WheelOnTimeline, StringComparison.OrdinalIgnoreCase))
                                            ?? wheelTimelineOptions[0];

        UserAgentBox.Text = current.DefaultUserAgent;
        CookiesBox.Text = current.CookiesPath;
        PipeFallbackCheck.IsChecked = current.PipeFallbackEnabled;
        MpvPathBox.Text = current.MpvPath;
        YtDlpPathBox.Text = current.YtDlpPath;
        FfmpegPathBox.Text = current.FfmpegPath;
        FfprobePathBox.Text = current.FfprobePath;
        ExplorerMenuCheck.IsChecked = current.ExplorerContextMenuEnabled;
        UpdateExplorerStatus();
        ApiKeyBox.Text = current.OpenSubtitlesApiKey;
        UsernameBox.Text = current.OpenSubtitlesUsername;
        PasswordBox.Password = current.OpenSubtitlesPassword;
        LocalBinHintText.Text = $"Local bin folder: {BinaryLocator.BinDirectory}";

        PasswordPlaceholder.Visibility = string.IsNullOrEmpty(PasswordBox.Password) ? Visibility.Visible : Visibility.Collapsed;
        UpdateTokenStatus();

        AutoUpdateCheck.IsChecked = current.AutoUpdateEnabled;
        UpdateStatusText.Text = $"Installed version: {AppUpdater.CurrentVersionText}. Click Check now to ask GitHub for a newer release.";

        AutoSubsCheck.IsChecked = current.AutoLoadBuiltInSubtitles;
        _subtitleLanguageOptions = BuildSubtitleLanguageOptions();
        SubtitlePreferenceBox.ItemsSource = _subtitleLanguageOptions;
        SubtitlePreferenceBox.SelectedItem = PickLanguage(_subtitleLanguageOptions, current.SubtitleLanguage, "en");

        SpeechFallbackCheck.IsChecked = current.SpeechFallbackEnabled;
        WhisperServerBox.Text = current.WhisperServerPath;
        WhisperModelBox.Text = current.WhisperModelPath;
        _speechLanguageOptions = BuildSpeechLanguageOptions();
        SpeechLanguageBox.ItemsSource = _speechLanguageOptions;
        SpeechLanguageBox.SelectedItem = PickLanguage(_speechLanguageOptions, current.SpeechLanguage, "en");
        UpdateSpeechSetupStatus();

        AccentColorPicker.SelectedColor = ThemeAccent.Parse(current.AccentColor);
        var presetOptions = ThemeManager.Presets.Select(p => new ThemeOption(p.Id, p.Name + " · " + p.Summary)).ToList();
        ThemePresetBox.ItemsSource = presetOptions;
        ThemePresetBox.SelectedItem = presetOptions.FirstOrDefault(o => o.Id == ThemeManager.NormalizePreset(current.ThemePreset)) ?? presetOptions[0];
        var modeOptions = new[]
        {
            new ThemeModeOption("Dark", "Dark"),
            new ThemeModeOption("Light", "Light"),
            new ThemeModeOption(ThemeManager.FollowWindowsMode, "Follow Windows")
        };
        ThemeModeBox.ItemsSource = modeOptions;
        ThemeModeBox.SelectedItem = modeOptions.FirstOrDefault(o => o.Value == ThemeManager.NormalizeMode(current.ThemeMode)) ?? modeOptions[0];
        ExportFolderBox.Text = current.ExportFolder;
        AutoPlaylistCheck.IsChecked = current.AutoPlaylist;
        _themePreviewReady = true;
        ThemePresetBox.SelectionChanged += ThemePresetBox_SelectionChanged;
        ThemeModeBox.SelectionChanged += ThemeModeBox_SelectionChanged;
        AccentColorPicker.ColorChanged += AccentColorPicker_ColorChanged;
        Closed += (_, _) =>
        {
            // Closing without Save puts the saved theme back (the dialog previews changes live).
            if (DialogResult != true)
            {
                ThemeManager.ApplyFromSettings(_original);
            }
        };
        EditorNewClipSecondsBox.Text = Math.Clamp(current.EditorNewClipSeconds, 1, 120).ToString();
        EditorUndoStepsBox.Text = Math.Clamp(current.EditorUndoSteps, EditorDocument.MinHistoryLimit, EditorDocument.MaxHistoryLimit).ToString();

        foreach (var navChild in SettingsNavPanel.Children)
        {
            if (navChild is Button { Tag: string sectionTag } navButton)
            {
                AutomationProperties.SetAutomationId(navButton, "SettingsNav_" + sectionTag);
            }
        }

        _settingsNavReady = true;
        SettingsContentScroll.ScrollChanged += SettingsContentScroll_ScrollChanged;
        SettingsContentScroll.PreviewMouseWheel += (_, _) => ReleaseScrollHighlightLock();
        SettingsContentScroll.PreviewMouseDown += SettingsContentScroll_PreviewMouseDown;
        SettingsContentScroll.PreviewKeyDown += SettingsContentScroll_PreviewKeyDown;
        SettingsContentScroll.ScrollToTop();
        SetActiveSettingsSection(FirstSettingsSectionName());
        _loaded = true;
    }

    /// <summary>
    /// Sidebar navigation: moves the content so the chosen category sits in the middle of the viewport
    /// (or as close to it as the top and bottom limits allow) and marks it active.
    /// </summary>
    private void SettingsNav_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string name })
        {
            return;
        }

        if (FindName(name) is not FrameworkElement section)
        {
            return;
        }

        _scrollHighlightLocked = true;
        SetActiveSettingsSection(name);
        try
        {
            var centerInView = section.TransformToAncestor(SettingsContentScroll)
                .Transform(new Point(0, section.ActualHeight / 2)).Y;
            var target = SettingsContentScroll.VerticalOffset + centerInView - SettingsContentScroll.ActualHeight / 2;
            SettingsContentScroll.ScrollToVerticalOffset(Math.Clamp(target, 0, SettingsContentScroll.ScrollableHeight));
        }
        catch (InvalidOperationException)
        {
            section.BringIntoView();
        }
    }

    /// <summary>Keeps the active category in sync while the content is scrolled by hand.</summary>
    private void SettingsContentScroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (!_settingsNavReady || _scrollHighlightLocked || e.OriginalSource is not ScrollViewer)
        {
            return;
        }

        UpdateActiveSectionFromScroll();
    }

    /// <summary>
    /// A click on the chosen category keeps it active even when the page cannot scroll far enough
    /// to center it (near the top or bottom). The next manual scroll releases the choice.
    /// </summary>
    private void SettingsContentScroll_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && IsInsideScrollBar(source))
        {
            ReleaseScrollHighlightLock();
        }
    }

    private void SettingsContentScroll_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.PageUp or Key.PageDown or Key.Up or Key.Down or Key.Home or Key.End or Key.Space)
        {
            ReleaseScrollHighlightLock();
        }
    }

    private bool IsInsideScrollBar(DependencyObject source)
    {
        DependencyObject? current = source;
        while (current is not null && !ReferenceEquals(current, SettingsContentScroll))
        {
            if (current is System.Windows.Controls.Primitives.ScrollBar)
            {
                return true;
            }

            current = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current) ?? LogicalTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return false;
    }

    private void ReleaseScrollHighlightLock()
    {
        if (!_scrollHighlightLocked)
        {
            return;
        }

        _scrollHighlightLocked = false;
        // The wheel/key event arrives before the scroll position changes, so read it on the next pass.
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_scrollHighlightLocked)
            {
                UpdateActiveSectionFromScroll();
            }
        }), DispatcherPriority.Background);
    }

    /// <summary>
    /// The active category is the one under the middle of the content viewport, or the nearest one
    /// when the center sits in the gap between two categories or past the end of the page.
    /// </summary>
    private void UpdateActiveSectionFromScroll()
    {
        var viewCenter = SettingsContentScroll.ActualHeight / 2;
        string? bestName = null;
        var bestDistance = double.PositiveInfinity;
        foreach (var child in SettingsContentPanel.Children)
        {
            if (child is not Border border || !IsSettingsSection(border))
            {
                continue;
            }

            double top;
            try
            {
                top = border.TransformToAncestor(SettingsContentScroll).Transform(new Point(0, 0)).Y;
            }
            catch (InvalidOperationException)
            {
                continue;
            }

            var bottom = top + border.ActualHeight;
            var distance = viewCenter < top ? top - viewCenter : viewCenter > bottom ? viewCenter - bottom : 0;
            if (distance < bestDistance)
            {
                bestDistance = distance;
                bestName = border.Name;
            }

            if (distance == 0)
            {
                // Categories do not overlap, so this is the one at the center of the viewport.
                break;
            }
        }

        SetActiveSettingsSection(bestName ?? FirstSettingsSectionName());
    }

    private string? FirstSettingsSectionName()
    {
        foreach (var child in SettingsContentPanel.Children)
        {
            if (child is Border border && IsSettingsSection(border))
            {
                return border.Name;
            }
        }

        return null;
    }

    private static bool IsSettingsSection(Border border) =>
        !string.IsNullOrEmpty(border.Name) && border.Name.EndsWith("Section", StringComparison.Ordinal);

    private void SetActiveSettingsSection(string? name)
    {
        if (string.IsNullOrEmpty(name) || SettingsContentPanel is null)
        {
            return;
        }

        if (string.Equals(_activeSectionName, name, StringComparison.Ordinal))
        {
            return;
        }

        _activeSectionName = name;
        UpdateSettingsNavHighlight();
        UpdateSettingsSectionHighlight();
    }

    /// <summary>
    /// Sidebar state: the active category gets a slight accent tint, a left accent bar and accent text.
    /// Other clickable categories stay bright and bold, so they read clearly apart from the dim group headings.
    /// </summary>
    private void UpdateSettingsNavHighlight()
    {
        if (SettingsNavPanel is null)
        {
            return;
        }

        var activeForeground = TryFindResource("SignalLightBrush") as Brush ?? Brushes.Orange;
        var activeBackground = TryFindResource("SelectionWashBrush") as Brush ?? Brushes.Transparent;
        var activeBorder = TryFindResource("SignalBrush") as Brush ?? Brushes.Orange;
        var idleForeground = TryFindResource("PaperBrush") as Brush ?? Brushes.White;
        foreach (var child in SettingsNavPanel.Children)
        {
            if (child is not Button nav)
            {
                continue;
            }

            var isActive = string.Equals(nav.Tag as string, _activeSectionName, StringComparison.Ordinal);
            nav.Foreground = isActive ? activeForeground : idleForeground;
            nav.Background = isActive ? activeBackground : Brushes.Transparent;
            nav.BorderBrush = isActive ? activeBorder : Brushes.Transparent;
        }
    }

    /// <summary>
    /// Content state: the active category panel gets a slight tint of the accent color, an accent border
    /// and an accent-tinted title, so the category you jumped to is easy to spot.
    /// </summary>
    private void UpdateSettingsSectionHighlight()
    {
        if (SettingsContentPanel is null)
        {
            return;
        }

        var carbon = FindResource("CarbonColor") is Color carbonColor ? carbonColor : Color.FromRgb(0x11, 0x13, 0x17);
        var accent = ThemeAccent.Current;
        var tint = Color.FromRgb(
            (byte)Math.Round(carbon.R + (accent.R - carbon.R) * 0.16),
            (byte)Math.Round(carbon.G + (accent.G - carbon.G) * 0.16),
            (byte)Math.Round(carbon.B + (accent.B - carbon.B) * 0.16));
        var tintBrush = new SolidColorBrush(tint);
        tintBrush.Freeze();
        var edgeBrush = new SolidColorBrush(Color.FromArgb(0xA8, accent.R, accent.G, accent.B));
        edgeBrush.Freeze();

        var idleBackground = TryFindResource("CarbonBrush") as Brush ?? Brushes.Transparent;
        var idleBorder = TryFindResource("SlateBrush") as Brush ?? Brushes.Transparent;
        var activeTitle = TryFindResource("SignalLightBrush") as Brush ?? Brushes.Orange;
        var idleTitle = TryFindResource("PaperBrush") as Brush ?? Brushes.White;
        foreach (var child in SettingsContentPanel.Children)
        {
            if (child is not Border border || !IsSettingsSection(border))
            {
                continue;
            }

            var isActive = string.Equals(border.Name, _activeSectionName, StringComparison.Ordinal);
            border.Background = isActive ? tintBrush : idleBackground;
            border.BorderBrush = isActive ? edgeBrush : idleBorder;
            var title = FindSectionTitle(border);
            if (title is not null)
            {
                title.Foreground = isActive ? activeTitle : idleTitle;
            }
        }
    }

    private static TextBlock? FindSectionTitle(Border section)
    {
        if (section.Child is StackPanel panel)
        {
            foreach (var child in panel.Children)
            {
                if (child is TextBlock title)
                {
                    return title;
                }
            }
        }

        return null;
    }

    protected override void OnClosed(EventArgs e)
    {
        try
        {
            _modelDownloadCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        base.OnClosed(e);
    }

    private static List<LanguageOption> BuildSubtitleLanguageOptions()
    {
        var options = new List<LanguageOption> { new("auto", "Auto (first available)") };
        options.AddRange(LanguageCatalog.SubtitleChoices());
        return options;
    }

    private static List<LanguageOption> BuildSpeechLanguageOptions() => LanguageCatalog.SpeechChoices().ToList();

    private static LanguageOption PickLanguage(IReadOnlyList<LanguageOption> options, string? code, string fallbackCode)
    {
        var wanted = (code ?? "").Trim();
        return options.FirstOrDefault(o => string.Equals(o.Code, wanted, StringComparison.OrdinalIgnoreCase))
               ?? options.FirstOrDefault(o => o.Code != "auto" && LanguageCodes.Matches(o.Code, wanted))
               ?? options.FirstOrDefault(o => string.Equals(o.Code, fallbackCode, StringComparison.OrdinalIgnoreCase))
               ?? options[0];
    }

    private void WhisperPath_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loaded)
        {
            UpdateSpeechSetupStatus();
        }
    }

    private void BrowseWhisperServer_Click(object sender, RoutedEventArgs e)
    {
        BrowseExecutable(WhisperServerBox, "Choose whisper-server.exe");
        UpdateSpeechSetupStatus();
    }

    private void BrowseWhisperModel_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Choose the Whisper model",
            Filter = "Whisper model (*.bin)|*.bin|All files (*.*)|*.*",
            CheckFileExists = true
        };

        var current = CurrentModelPath();
        try
        {
            var directory = Path.GetDirectoryName(current);
            if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory))
            {
                dialog.InitialDirectory = directory;
            }
            else if (Directory.Exists(SpeechSetup.ModelsDirectory))
            {
                dialog.InitialDirectory = SpeechSetup.ModelsDirectory;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
        }

        if (dialog.ShowDialog(this) == true)
        {
            WhisperModelBox.Text = dialog.FileName;
            UpdateSpeechSetupStatus();
        }
    }

    private string CurrentServerPath()
    {
        var text = CleanPath(WhisperServerBox.Text);
        if (text.Length == 0)
        {
            return SpeechSetup.DefaultServerPath;
        }

        var expanded = Environment.ExpandEnvironmentVariables(text);
        try
        {
            if (Directory.Exists(expanded))
            {
                return Path.Combine(expanded, SpeechSetup.ServerFileName);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
        }

        return expanded;
    }

    private string CurrentModelPath()
    {
        var text = CleanPath(WhisperModelBox.Text);
        if (text.Length == 0)
        {
            return SpeechSetup.DefaultModelPath;
        }

        try
        {
            return Environment.ExpandEnvironmentVariables(text);
        }
        catch (ArgumentException)
        {
            return text;
        }
    }

    private void UpdateSpeechSetupStatus()
    {
        var server = CurrentServerPath();
        WhisperServerStatusText.Text = File.Exists(server)
            ? $"Found · {server}"
            : $"Not found · expected at {server} (keep its DLL files in the same folder)";

        if (_modelDownloading)
        {
            return;
        }

        var model = CurrentModelPath();
        if (File.Exists(model))
        {
            var megabytes = new FileInfo(model).Length / (1024.0 * 1024.0);
            WhisperModelStatusText.Text = $"Installed · {megabytes:0} MB · {model}";
            DownloadModelButton.Content = "Re-download";
        }
        else
        {
            WhisperModelStatusText.Text = $"Not downloaded. About 574 MB from Hugging Face (ggerganov/whisper.cpp). Target: {model}";
            DownloadModelButton.Content = "Download model";
        }
    }

    private async void DownloadModel_Click(object sender, RoutedEventArgs e)
    {
        if (_modelDownloading)
        {
            return;
        }

        var modelPath = CurrentModelPath();
        _modelDownloading = true;
        DownloadModelButton.IsEnabled = false;
        DownloadModelButton.Content = "Downloading…";
        ModelDownloadBar.Visibility = Visibility.Visible;
        ModelDownloadBar.IsIndeterminate = false;
        ModelDownloadBar.Value = 0;
        ModelDownloadBar.ToolTip = null;
        ValidationText.Text = string.Empty;

        var cts = new CancellationTokenSource();
        _modelDownloadCts = cts;
        var progress = new Progress<ModelDownloadProgress>(report =>
        {
            if (!_modelDownloading)
            {
                return;
            }

            var receivedMb = report.BytesReceived / (1024.0 * 1024.0);
            if (report.Fraction is { } fraction)
            {
                ModelDownloadBar.IsIndeterminate = false;
                ModelDownloadBar.Value = fraction * 100.0;
                var totalMb = report.TotalBytes is > 0 ? $"{report.TotalBytes.Value / (1024.0 * 1024.0):0} MB" : "?";
                WhisperModelStatusText.Text = $"Downloading {SpeechSetup.ModelFileName}: {receivedMb:0} MB of {totalMb}";
            }
            else
            {
                ModelDownloadBar.IsIndeterminate = true;
                WhisperModelStatusText.Text = $"Downloading {SpeechSetup.ModelFileName}: {receivedMb:0} MB";
            }
        });

        var succeeded = false;
        try
        {
            await SpeechSetup.DownloadModelAsync(modelPath, progress, cts.Token);
            succeeded = true;
        }
        catch (OperationCanceledException)
        {
            WhisperModelStatusText.Text = "Model download cancelled. The partial file was removed.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException or ArgumentException or NotSupportedException)
        {
            WhisperModelStatusText.Text = "Model download failed: " + ex.Message;
        }
        finally
        {
            _modelDownloading = false;
            _modelDownloadCts = null;
            cts.Dispose();
            ModelDownloadBar.Visibility = Visibility.Collapsed;
            DownloadModelButton.IsEnabled = true;
        }

        if (succeeded)
        {
            ValidationText.Text = string.Empty;
            UpdateSpeechSetupStatus();
        }
        else if (!File.Exists(modelPath))
        {
            DownloadModelButton.Content = "Download model";
        }
    }

    public AppSettings? Result { get; private set; }

    private void BufferSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_loaded)
        {
            return;
        }

        ForwardValueText.Text = $"{(int)Math.Round(ForwardSlider.Value)} MB";
        BackValueText.Text = $"{(int)Math.Round(BackSlider.Value)} MB";
    }

    private void SkipSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_loaded || SkipValueText is null)
        {
            return;
        }

        SkipValueText.Text = $"{(int)Math.Round(SkipSlider.Value)} s";
    }

    private void ScreenshotToastSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_loaded || ScreenshotToastValueText is null)
        {
            return;
        }

        ScreenshotToastValueText.Text = $"{(int)Math.Round(ScreenshotToastSlider.Value)} s";
    }

    private void LinkTimeoutSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_loaded || LinkTimeoutValueText is null)
        {
            return;
        }

        LinkTimeoutValueText.Text = $"{(int)Math.Round(LinkTimeoutSlider.Value)} s";
    }

    private string CurrentThemePresetId => (ThemePresetBox.SelectedItem as ThemeOption)?.Id ?? "midnight";

    private string CurrentThemeMode => (ThemeModeBox.SelectedItem as ThemeModeOption)?.Value ?? "Dark";

    private void ThemePresetBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_themePreviewReady)
        {
            return;
        }

        // A new preset brings its own accent color for the active mode.
        _themePreviewReady = false;
        AccentColorPicker.SelectedColor = ThemeManager.SuggestedAccent(CurrentThemePresetId, CurrentThemeMode);
        _themePreviewReady = true;
        PreviewTheme();
    }

    private void ThemeModeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_themePreviewReady)
        {
            return;
        }

        _themePreviewReady = false;
        AccentColorPicker.SelectedColor = ThemeManager.SuggestedAccent(CurrentThemePresetId, CurrentThemeMode);
        _themePreviewReady = true;
        PreviewTheme();
    }

    private void AccentColorPicker_ColorChanged(object? sender, EventArgs e)
    {
        if (_themePreviewReady)
        {
            PreviewTheme();
        }
    }

    private void PreviewTheme()
    {
        ThemeManager.Apply(CurrentThemePresetId, CurrentThemeMode, ThemeAccent.ToHex(AccentColorPicker.SelectedColor));
        WindowAppearance.ApplyTitleBar(this);
    }

    private void BrowseExportFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Choose the export folder",
            Multiselect = false
        };
        var current = CleanPath(ExportFolderBox.Text);
        var resolved = current.Length > 0 ? Environment.ExpandEnvironmentVariables(current) : ExportPaths.Root(null);
        if (Directory.Exists(resolved))
        {
            dialog.InitialDirectory = resolved;
        }

        if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            ExportFolderBox.Text = dialog.FolderName;
        }
    }

    private void BrowseCaptureFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Choose the capture folder",
            Multiselect = false
        };

        var current = CleanPath(CaptureFolderBox.Text);
        try
        {
            var resolved = current.Length > 0 ? Environment.ExpandEnvironmentVariables(current) : LibraryService.DefaultCaptureFolder();
            if (Directory.Exists(resolved))
            {
                dialog.InitialDirectory = resolved;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
        }

        if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            CaptureFolderBox.Text = dialog.FolderName;
            ValidationText.Text = "";
        }
    }

    private void PasswordBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (PasswordPlaceholder is not null)
        {
            PasswordPlaceholder.Visibility = string.IsNullOrEmpty(PasswordBox.Password) ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void BrowseCookies_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Choose a cookies file",
            Filter = "Cookies files (*.txt)|*.txt|All files (*.*)|*.*",
            CheckFileExists = true
        };

        var current = CookiesBox.Text.Trim().Trim('"');
        if (current.Length > 0)
        {
            try
            {
                var directory = Path.GetDirectoryName(current);
                if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory))
                {
                    dialog.InitialDirectory = directory;
                }
            }
            catch (ArgumentException)
            {
            }
        }

        if (dialog.ShowDialog(this) == true)
        {
            CookiesBox.Text = dialog.FileName;
            ValidationText.Text = "";
        }
    }

    private void BrowseMpv_Click(object sender, RoutedEventArgs e)
    {
        BrowseExecutable(MpvPathBox, "Choose mpv.exe");
    }

    private void BrowseYtDlp_Click(object sender, RoutedEventArgs e)
    {
        BrowseExecutable(YtDlpPathBox, "Choose yt-dlp.exe");
    }

    private void BrowseFfmpeg_Click(object sender, RoutedEventArgs e)
    {
        BrowseExecutable(FfmpegPathBox, "Choose ffmpeg.exe");
    }

    private void BrowseFfprobe_Click(object sender, RoutedEventArgs e)
    {
        BrowseExecutable(FfprobePathBox, "Choose ffprobe.exe");
    }

    private void UpdateExplorerStatus()
    {
        if (ExplorerStatusText is null)
        {
            return;
        }

        ExplorerStatusText.Text = _shellMenu.IsInstalled()
            ? "Currently added for this Windows user."
            : "Currently not added. Save with the box checked to add it.";
    }

    private void BrowseExecutable(TextBox target, string title)
    {
        var dialog = new OpenFileDialog
        {
            Title = title,
            Filter = "Executable (*.exe)|*.exe|All files (*.*)|*.*",
            CheckFileExists = true
        };

        var current = target.Text.Trim().Trim('"');
        if (current.Length > 0)
        {
            try
            {
                var directory = Path.GetDirectoryName(current);
                if (string.IsNullOrEmpty(directory) && Directory.Exists(current))
                {
                    directory = current;
                }

                if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory))
                {
                    dialog.InitialDirectory = directory;
                }
            }
            catch (ArgumentException)
            {
            }
        }
        else if (Directory.Exists(BinaryLocator.BinDirectory))
        {
            dialog.InitialDirectory = BinaryLocator.BinDirectory;
        }

        if (dialog.ShowDialog(this) == true)
        {
            target.Text = dialog.FileName;
            ValidationText.Text = "";
        }
    }

    private void ForgetToken_Click(object sender, RoutedEventArgs e)
    {
        _tokenForgotten = true;
        _original.OpenSubtitlesToken = "";
        _original.OpenSubtitlesTokenExpiresUtc = null;
        UpdateTokenStatus();
    }

    private void UpdateTokenStatus()
    {
        if (_tokenForgotten)
        {
            TokenStatusText.Text = "Cached token will be removed when you save.";
            ForgetTokenButton.IsEnabled = false;
            return;
        }

        if (OpenSubtitlesService.HasValidCachedToken(_original))
        {
            var hours = Math.Max(1, (int)Math.Ceiling((_original.OpenSubtitlesTokenExpiresUtc!.Value - DateTimeOffset.UtcNow).TotalHours));
            TokenStatusText.Text = $"Cached sign-in token is valid for about {hours} more hour{(hours == 1 ? "" : "s")}.";
            ForgetTokenButton.IsEnabled = true;
        }
        else if (!string.IsNullOrWhiteSpace(_original.OpenSubtitlesToken))
        {
            TokenStatusText.Text = "The cached token has expired. The next download signs in again if credentials are saved.";
            ForgetTokenButton.IsEnabled = true;
        }
        else if (!string.IsNullOrWhiteSpace(_original.OpenSubtitlesUsername) && !string.IsNullOrEmpty(_originalPassword))
        {
            TokenStatusText.Text = "Not signed in yet. The next subtitle download signs in and caches the token for 24 hours.";
            ForgetTokenButton.IsEnabled = false;
        }
        else
        {
            TokenStatusText.Text = "No account sign-in saved. Downloads use the API key's anonymous quota.";
            ForgetTokenButton.IsEnabled = false;
        }
    }

    private void OpenToolsGuide_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new ToolsGuideWindow(_live) { Owner = this };
        dialog.ShowDialog();
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        ValidationText.Text = "";

        var mpvPath = CleanPath(MpvPathBox.Text);
        if (mpvPath.Length > 0 && !File.Exists(mpvPath))
        {
            ValidationText.Text = "mpv.exe was not found at that path. Choose the file again, or leave it empty to use the bin folder.";
            MpvPathBox.Focus();
            return;
        }

        var ytDlpPath = CleanPath(YtDlpPathBox.Text);
        if (ytDlpPath.Length > 0 && !File.Exists(ytDlpPath))
        {
            ValidationText.Text = "yt-dlp.exe was not found at that path. Choose the file again, or leave it empty to use the bin folder.";
            YtDlpPathBox.Focus();
            return;
        }

        var ffmpegPath = CleanPath(FfmpegPathBox.Text);
        if (ffmpegPath.Length > 0 && !File.Exists(ffmpegPath))
        {
            ValidationText.Text = "ffmpeg.exe was not found at that path. Choose the file again, or leave it empty to use the bin folder.";
            FfmpegPathBox.Focus();
            return;
        }

        var ffprobePath = CleanPath(FfprobePathBox.Text);
        if (ffprobePath.Length > 0 && !File.Exists(ffprobePath))
        {
            ValidationText.Text = "ffprobe.exe was not found at that path. Choose the file again, or leave it empty to use the bin folder.";
            FfprobePathBox.Focus();
            return;
        }

        if (_modelDownloading)
        {
            ValidationText.Text = "The Whisper model is still downloading. Wait for it to finish, then save again.";
            return;
        }

        var whisperServerPath = CleanPath(WhisperServerBox.Text);
        if (whisperServerPath.Length > 0)
        {
            var resolvedServer = Directory.Exists(whisperServerPath)
                ? Path.Combine(whisperServerPath, SpeechSetup.ServerFileName)
                : whisperServerPath;
            if (!File.Exists(resolvedServer))
            {
                ValidationText.Text = "whisper-server.exe was not found at that path. Choose the file again, or leave the field empty to use the bin folder.";
                WhisperServerBox.Focus();
                return;
            }

            whisperServerPath = resolvedServer;
        }

        var cookiesPath = CleanPath(CookiesBox.Text);
        if (cookiesPath.Length > 0 && !File.Exists(cookiesPath))
        {
            ValidationText.Text = "The cookies file does not exist. Choose an existing cookies.txt, or leave the field empty.";
            CookiesBox.Focus();
            return;
        }

        var username = UsernameBox.Text.Trim();
        var password = PasswordBox.Password;
        if ((username.Length > 0) != (password.Length > 0))
        {
            ValidationText.Text = "Enter both the OpenSubtitles username and password, or leave both empty.";
            return;
        }

        var apiKey = ApiKeyBox.Text.Trim();
        var userAgent = HeaderSanitizer.CleanOrEmpty(UserAgentBox.Text);
        var selectedQuality = PreferredQualityBox.SelectedItem as QualityOption ?? new QualityOption(VideoQuality.Best, "Best");

        if (!int.TryParse(EditorNewClipSecondsBox.Text.Trim(), out var newClipSeconds) || newClipSeconds < 1 || newClipSeconds > 120)
        {
            ValidationText.Text = "New clip window must be a whole number from 1 to 120 seconds.";
            EditorNewClipSecondsBox.Focus();
            return;
        }

        if (!int.TryParse(EditorUndoStepsBox.Text.Trim(), out var undoSteps) || undoSteps < EditorDocument.MinHistoryLimit || undoSteps > EditorDocument.MaxHistoryLimit)
        {
            ValidationText.Text = "Undo history must be a whole number from 1 to 200 changes.";
            EditorUndoStepsBox.Focus();
            return;
        }

        var updated = _original.Clone();
        updated.ThemePreset = CurrentThemePresetId;
        updated.ThemeMode = CurrentThemeMode;
        updated.AutoPlaylist = AutoPlaylistCheck.IsChecked == true;
        updated.ExportFolder = CleanPath(ExportFolderBox.Text);
        updated.AccentColor = ThemeAccent.ToHex(AccentColorPicker.SelectedColor);
        updated.EditorNewClipSeconds = newClipSeconds;
        updated.EditorUndoSteps = undoSteps;
        updated.RememberPlaybackState = RememberPlaybackStateCheck.IsChecked == true;
        updated.ShowSeekPreview = ShowSeekPreviewCheck.IsChecked == true;
        updated.ShowStoryboard = ShowStoryboardCheck.IsChecked == true;
        updated.AlwaysOnTop = AlwaysOnTopCheck.IsChecked == true;
        updated.GlobalMediaKeys = GlobalMediaKeysCheck.IsChecked == true;
        updated.WheelOnVideo = (WheelOnVideoBox.SelectedItem as WheelOption)?.Value ?? "Volume";
        updated.WheelOnTimeline = (WheelOnTimelineBox.SelectedItem as WheelOption)?.Value ?? "Seek";
        updated.ForwardBufferMb = Math.Clamp((int)Math.Round(ForwardSlider.Value), 50, 500);
        updated.BackBufferMb = Math.Clamp((int)Math.Round(BackSlider.Value), 0, 250);
        updated.PreferredMaxResolution = selectedQuality.Value.Label();
        updated.QueueSidebarSide = (QueueSidebarSideBox.SelectedItem as SideOption)?.Value ?? "Right";
        updated.SkipSeconds = Math.Clamp((int)Math.Round(SkipSlider.Value), 1, 60);
        updated.ScreenshotToastSeconds = Math.Clamp((int)Math.Round(ScreenshotToastSlider.Value), 1, 15);
        updated.LinkTimeoutSeconds = YtDlpService.ClampTimeout((int)Math.Round(LinkTimeoutSlider.Value));
        updated.CaptureFolder = CleanPath(CaptureFolderBox.Text);
        updated.DefaultUserAgent = userAgent;
        updated.CookiesPath = cookiesPath;
        updated.PipeFallbackEnabled = PipeFallbackCheck.IsChecked == true;
        updated.MpvPath = mpvPath;
        updated.YtDlpPath = ytDlpPath;
        updated.FfmpegPath = ffmpegPath;
        updated.FfprobePath = ffprobePath;
        updated.ExplorerContextMenuEnabled = ExplorerMenuCheck.IsChecked == true;
        updated.AutoUpdateEnabled = AutoUpdateCheck.IsChecked == true;
        updated.AutoLoadBuiltInSubtitles = AutoSubsCheck.IsChecked == true;
        updated.SubtitleLanguage = (SubtitlePreferenceBox.SelectedItem as LanguageOption)?.Code ?? "en";
        updated.SpeechFallbackEnabled = SpeechFallbackCheck.IsChecked == true;
        updated.WhisperServerPath = whisperServerPath;
        updated.WhisperModelPath = CleanPath(WhisperModelBox.Text);
        updated.SpeechLanguage = (SpeechLanguageBox.SelectedItem as LanguageOption)?.Code ?? "en";
        updated.OpenSubtitlesApiKey = apiKey;
        updated.OpenSubtitlesUsername = username;
        updated.OpenSubtitlesPassword = password;

        var credentialsChanged = !string.Equals(username, _original.OpenSubtitlesUsername, StringComparison.Ordinal) ||
                                 !string.Equals(password, _originalPassword, StringComparison.Ordinal);
        var keyChanged = !string.Equals(apiKey, _original.OpenSubtitlesApiKey, StringComparison.Ordinal);

        if (_tokenForgotten || credentialsChanged || keyChanged)
        {
            updated.OpenSubtitlesToken = "";
            updated.OpenSubtitlesTokenExpiresUtc = null;
        }
        else
        {
            // Keep whatever token the subtitle service cached after this dialog opened.
            updated.OpenSubtitlesToken = _live.OpenSubtitlesToken;
            updated.OpenSubtitlesTokenExpiresUtc = _live.OpenSubtitlesTokenExpiresUtc;
        }

        try
        {
            if (updated.ExplorerContextMenuEnabled)
            {
                var exePath = Environment.ProcessPath ?? "";
                _shellMenu.Install(exePath);
            }
            else
            {
                // Always remove all three verbs, including a leftover partial install.
                _shellMenu.Uninstall();
            }
        }
        catch (ShellIntegrationException ex)
        {
            ValidationText.Text = ex.Message;
            return;
        }

        updated.Normalize();
        Result = updated;
        DialogResult = true;
        Close();
    }

    private async void CheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        if (CheckUpdatesButton is null || UpdateStatusText is null)
        {
            return;
        }

        CheckUpdatesButton.IsEnabled = false;
        UpdateStatusText.Text = "Checking GitHub for releases...";
        try
        {
            var result = await AppUpdater.CheckLatestAsync();
            if (UpdateStatusText is null)
            {
                return;
            }

            if (result.HasError)
            {
                UpdateStatusText.Text = result.Error;
            }
            else if (!result.HasUpdate || result.NewerVersion is null)
            {
                UpdateStatusText.Text = $"You have the latest version ({AppUpdater.CurrentVersionText}).";
            }
            else
            {
                var versionText = AppUpdater.FormatVersion(result.NewerVersion);
                UpdateStatusText.Text = AutoUpdateCheck?.IsChecked == true
                    ? $"Spektor {versionText} is available. It installs when you close Spektor."
                    : $"Spektor {versionText} is available on GitHub. Turn on automatic updates or download it from the Releases page.";
            }
        }
        catch (OperationCanceledException)
        {
            if (UpdateStatusText is not null)
            {
                UpdateStatusText.Text = "The update check was cancelled.";
            }
        }
        finally
        {
            if (CheckUpdatesButton is not null)
            {
                CheckUpdatesButton.IsEnabled = true;
            }
        }
    }

    private static string CleanPath(string? path)
    {
        return (path ?? "").Trim().Trim('"').Trim();
    }

    public sealed record SideOption(string Value, string Label);
    public sealed record WheelOption(string Value, string Label);
}
