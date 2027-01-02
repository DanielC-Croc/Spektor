using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Spektor.Services;

namespace Spektor.Controls;

/// <summary>Storyboard strip under the seek bar: one tile per even time step, filled as frames arrive.</summary>
public sealed class StoryboardStrip : FrameworkElement
{
    public const double PreferredHeight = 36.0;
    private const double Gap = 1.0;

    private static SolidColorBrush TileBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x16, 0x1A, 0x20)));
    private static SolidColorBrush TileEdgeBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x25, 0x2A, 0x33)));

    static StoryboardStrip()
    {
        ApplyPalette();
        ThemeManager.Changed += ApplyPalette;
    }

    /// <summary>Reads the active theme colors for the storyboard tiles.</summary>
    public static void ApplyPalette()
    {
        var palette = ThemeManager.Palette;
        TileBrush = Freeze(new SolidColorBrush(palette.Graphite));
        TileEdgeBrush = Freeze(new SolidColorBrush(palette.Slate));
    }

    private IReadOnlyList<StoryboardTile> _tiles = Array.Empty<StoryboardTile>();
    private readonly Dictionary<int, ImageSource> _frames = new();
    private double _duration;

    public StoryboardStrip()
    {
        Focusable = false;
        Cursor = Cursors.Hand;
        Height = PreferredHeight;
        SnapsToDevicePixels = true;
    }

    public event EventHandler<double>? SeekRequested;

    public int TileCount => _tiles.Count;

    public void SetTiles(IReadOnlyList<StoryboardTile> tiles, double duration)
    {
        _tiles = tiles ?? Array.Empty<StoryboardTile>();
        _duration = duration;
        _frames.Clear();
        InvalidateVisual();
    }

    public void SetFrame(int index, ImageSource frame)
    {
        if (index < 0 || index >= _tiles.Count)
        {
            return;
        }

        _frames[index] = frame;
        InvalidateVisual();
    }

    public void Clear()
    {
        _tiles = Array.Empty<StoryboardTile>();
        _frames.Clear();
        _duration = 0;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        var width = ActualWidth;
        var height = ActualHeight;
        var count = _tiles.Count;
        if (width <= 2 || height <= 2 || count == 0)
        {
            return;
        }

        var tileWidth = (width - Gap * (count - 1)) / count;
        if (tileWidth < 2)
        {
            return;
        }

        for (var i = 0; i < count; i++)
        {
            var rect = new Rect(i * (tileWidth + Gap), 1, tileWidth, Math.Max(1, height - 2));
            var geometry = new RectangleGeometry(rect, 4, 4);
            dc.PushClip(geometry);
            dc.DrawRectangle(TileBrush, null, rect);
            if (_frames.TryGetValue(i, out var image) && image.Width > 0 && image.Height > 0)
            {
                // UniformToFill: cover the tile and crop the overflow.
                var scale = Math.Max(rect.Width / image.Width, rect.Height / image.Height);
                var drawWidth = image.Width * scale;
                var drawHeight = image.Height * scale;
                var drawRect = new Rect(
                    rect.X + (rect.Width - drawWidth) / 2.0,
                    rect.Y + (rect.Height - drawHeight) / 2.0,
                    drawWidth,
                    drawHeight);
                RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.LowQuality);
                dc.DrawImage(image, drawRect);
            }

            dc.Pop();
            dc.DrawRoundedRectangle(null, new Pen(TileEdgeBrush, 1), rect, 4, 4);
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        var count = _tiles.Count;
        var width = ActualWidth;
        if (count == 0 || width <= 2 || _duration <= 0.01)
        {
            return;
        }

        var tileWidth = (width - Gap * (count - 1)) / count;
        var x = e.GetPosition(this).X;
        var index = (int)Math.Floor(x / Math.Max(1, tileWidth + Gap));
        index = Math.Clamp(index, 0, count - 1);
        SeekRequested?.Invoke(this, _tiles[index].TimeSeconds);
        e.Handled = true;
    }

    private static SolidColorBrush Freeze(SolidColorBrush brush)
    {
        brush.Freeze();
        return brush;
    }
}
