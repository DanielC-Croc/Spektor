using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace Spektor.Controls;

/// <summary>
/// A button that shows the current color and opens a small picker: hex field, R/G/B sliders and preset swatches.
/// SelectedColor updates live while the user drags sliders or picks a swatch.
/// </summary>
public sealed class ColorPickerButton : Button
{
    public static readonly DependencyProperty SelectedColorProperty = DependencyProperty.Register(
        nameof(SelectedColor),
        typeof(Color),
        typeof(ColorPickerButton),
        new FrameworkPropertyMetadata(Colors.White, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnSelectedColorChanged));

    private static readonly (string Name, Color Color)[] Presets =
    {
        ("White", Color.FromRgb(0xF4, 0xF1, 0xEA)),
        ("Black", Color.FromRgb(0x00, 0x00, 0x00)),
        ("Ink", Color.FromRgb(0x10, 0x12, 0x16)),
        ("Orange", Color.FromRgb(0xFF, 0x7A, 0x18)),
        ("Amber", Color.FromRgb(0xFF, 0xB0, 0x3B)),
        ("Yellow", Color.FromRgb(0xFF, 0xE1, 0x66)),
        ("Green", Color.FromRgb(0x6F, 0xD0, 0xA8)),
        ("Mint", Color.FromRgb(0x3D, 0xD5, 0x9B)),
        ("Cyan", Color.FromRgb(0x5C, 0xD6, 0xF0)),
        ("Blue", Color.FromRgb(0x5B, 0x9B, 0xD5)),
        ("Violet", Color.FromRgb(0xA7, 0x8B, 0xFA)),
        ("Pink", Color.FromRgb(0xF4, 0x72, 0xB6)),
        ("Red", Color.FromRgb(0xE8, 0x4A, 0x4A)),
        ("Gray", Color.FromRgb(0x8D, 0x96, 0xA3))
    };

    private Popup? _popup;
    private Border? _swatch;
    private TextBlock? _hexLabel;
    private TextBox? _hexBox;
    private Slider? _redSlider;
    private Slider? _greenSlider;
    private Slider? _blueSlider;
    private TextBlock? _redValue;
    private TextBlock? _greenValue;
    private TextBlock? _blueValue;
    private bool _updating;

    public ColorPickerButton()
    {
        SetResourceReference(StyleProperty, "GhostButton");
        Cursor = Cursors.Hand;
        Focusable = true;
        BuildContent();
        Click += (_, _) => TogglePopup();
    }

    public Color SelectedColor
    {
        get => (Color)GetValue(SelectedColorProperty);
        set => SetValue(SelectedColorProperty, value);
    }

    public event EventHandler? ColorChanged;

    /// <summary>Raised when the picker popup closes, so live edits can be grouped per open picker session.</summary>
    public event EventHandler? PickerClosed;

    private static void OnSelectedColorChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ColorPickerButton picker)
        {
            picker.RefreshVisuals();
            picker.ColorChanged?.Invoke(picker, EventArgs.Empty);
        }
    }

    private void BuildContent()
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _swatch = new Border
        {
            Width = 16,
            Height = 16,
            CornerRadius = new CornerRadius(3),
            BorderThickness = new Thickness(1),
            BorderBrush = Brushes.White,
            VerticalAlignment = VerticalAlignment.Center
        };
        panel.Children.Add(_swatch);
        _hexLabel = new TextBlock
        {
            Margin = new Thickness(7, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 11.5
        };
        panel.Children.Add(_hexLabel);
        Content = panel;
        RefreshVisuals();
    }

    private void RefreshVisuals()
    {
        var color = SelectedColor;
        if (_swatch is not null)
        {
            _swatch.Background = new SolidColorBrush(color);
            var paper = TryFindResource("PaperBrush") as Brush ?? Brushes.White;
            _swatch.BorderBrush = paper;
        }

        if (_hexLabel is not null)
        {
            _hexLabel.Text = ToHex(color);
        }

        if (_updating)
        {
            return;
        }

        _updating = true;
        try
        {
            if (_hexBox is not null)
            {
                _hexBox.Text = ToHex(color);
            }

            if (_redSlider is not null)
            {
                _redSlider.Value = color.R;
                _greenSlider!.Value = color.G;
                _blueSlider!.Value = color.B;
                _redValue!.Text = color.R.ToString(CultureInfo.InvariantCulture);
                _greenValue!.Text = color.G.ToString(CultureInfo.InvariantCulture);
                _blueValue!.Text = color.B.ToString(CultureInfo.InvariantCulture);
            }
        }
        finally
        {
            _updating = false;
        }
    }

    private void TogglePopup()
    {
        if (_popup is null)
        {
            _popup = BuildPopup();
        }

        _popup.IsOpen = !_popup.IsOpen;
    }

    private Popup BuildPopup()
    {
        var popup = new Popup
        {
            PlacementTarget = this,
            Placement = PlacementMode.Bottom,
            StaysOpen = false,
            AllowsTransparency = true,
            PopupAnimation = PopupAnimation.None,
            VerticalOffset = 4
        };
        popup.Closed += (_, _) => PickerClosed?.Invoke(this, EventArgs.Empty);

        var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 6) };
        panel.Children.Add(new TextBlock { Text = "Color", FontSize = 12, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) });

        var hexRow = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        hexRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        hexRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var hexLabel = new TextBlock { Text = "Hex", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        Grid.SetColumn(hexLabel, 0);
        hexRow.Children.Add(hexLabel);
        _hexBox = new TextBox { Width = 110, Height = 28, Tag = "#RRGGBB" };
        _hexBox.SetResourceReference(StyleProperty, "DarkTextBox");
        _hexBox.TextChanged += (_, _) =>
        {
            if (_updating)
            {
                return;
            }

            var text = _hexBox.Text.Trim();
            if (text.StartsWith('#'))
            {
                text = text[1..];
            }

            if (text.Length == 6 && int.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb))
            {
                SelectedColor = Color.FromRgb((byte)((rgb >> 16) & 0xFF), (byte)((rgb >> 8) & 0xFF), (byte)(rgb & 0xFF));
            }
        };
        Grid.SetColumn(_hexBox, 1);
        hexRow.Children.Add(_hexBox);
        panel.Children.Add(hexRow);

        (_redSlider, _redValue) = AddSlider(panel, "R");
        (_greenSlider, _greenValue) = AddSlider(panel, "G");
        (_blueSlider, _blueValue) = AddSlider(panel, "B");

        var swatches = new WrapPanel { Margin = new Thickness(0, 6, 0, 0), MaxWidth = 188 };
        foreach (var (name, color) in Presets)
        {
            var swatch = new Border
            {
                Width = 22,
                Height = 22,
                Margin = new Thickness(0, 0, 4, 4),
                Background = new SolidColorBrush(color),
                BorderBrush = TryFindResource("SlateBrush") as Brush ?? Brushes.Gray,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(3),
                Cursor = Cursors.Hand,
                ToolTip = name
            };
            var picked = color;
            swatch.MouseLeftButtonDown += (_, e) =>
            {
                SelectedColor = picked;
                e.Handled = true;
            };
            swatches.Children.Add(swatch);
        }

        panel.Children.Add(swatches);

        var done = new Button
        {
            Content = "Done",
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 6, 0, 0),
            Focusable = false
        };
        done.SetResourceReference(StyleProperty, "DenseButton");
        done.Click += (_, _) => popup.IsOpen = false;
        panel.Children.Add(done);

        var surface = new Border
        {
            Background = TryFindResource("GraphiteBrush") as Brush ?? Brushes.Black,
            BorderBrush = TryFindResource("SlateBrush") as Brush ?? Brushes.Gray,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(11),
            Child = panel
        };
        TextElement.SetForeground(surface, TryFindResource("FogBrush") as Brush ?? Brushes.White);
        TextElement.SetFontSize(surface, 11.5);
        popup.Child = surface;
        popup.Opened += (_, _) => RefreshVisuals();
        return popup;
    }

    private (Slider Slider, TextBlock Value) AddSlider(StackPanel panel, string label)
    {
        var row = new Grid { Margin = new Thickness(0, 0, 0, 4) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
        var name = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(name, 0);
        row.Children.Add(name);
        var slider = new Slider
        {
            Minimum = 0,
            Maximum = 255,
            SmallChange = 1,
            LargeChange = 16,
            Width = 140,
            VerticalAlignment = VerticalAlignment.Center
        };
        slider.SetResourceReference(StyleProperty, "VolumeSlider");
        slider.ValueChanged += (_, e) =>
        {
            if (_updating)
            {
                return;
            }

            var r = (byte)Math.Round(_redSlider?.Value ?? SelectedColor.R);
            var g = (byte)Math.Round(_greenSlider?.Value ?? SelectedColor.G);
            var b = (byte)Math.Round(_blueSlider?.Value ?? SelectedColor.B);
            _updating = true;
            try
            {
                // Update the color and the readouts, but not the slider that is being dragged.
                SelectedColor = Color.FromRgb(r, g, b);
                if (_redValue is not null)
                {
                    _redValue.Text = r.ToString(CultureInfo.InvariantCulture);
                    _greenValue!.Text = g.ToString(CultureInfo.InvariantCulture);
                    _blueValue!.Text = b.ToString(CultureInfo.InvariantCulture);
                }

                if (_hexBox is not null)
                {
                    _hexBox.Text = ToHex(SelectedColor);
                }
            }
            finally
            {
                _updating = false;
            }
        };
        Grid.SetColumn(slider, 1);
        row.Children.Add(slider);
        var value = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Right, FontSize = 11 };
        Grid.SetColumn(value, 2);
        row.Children.Add(value);
        panel.Children.Add(row);
        return (slider, value);
    }

    public static string ToHex(Color color) =>
        string.Create(CultureInfo.InvariantCulture, $"#{color.R:X2}{color.G:X2}{color.B:X2}");
}
