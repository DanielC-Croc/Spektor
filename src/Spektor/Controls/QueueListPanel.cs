using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Spektor.Services;

namespace Spektor.Controls;

/// <summary>
/// Shared queue list used by the Queue sidebar and the Library window. Rows can be dragged
/// to reorder, and files or Library clips can be dropped between rows to add them.
/// </summary>
public sealed class QueueListPanel : StackPanel
{
    public const string CaptureDragFormat = "Spektor.CapturePath";
    public const string QueueDragFormat = "Spektor.QueueIndex";
    private const double DragThreshold = 6;

    private PlaybackSession? _session;
    private InsertionAdorner? _insertAdorner;
    private int _insertIndex = -1;
    private bool _dragCandidate;
    private int _dragIndex = -1;
    private Point _dragStart;

    public QueueListPanel()
    {
        AllowDrop = true;
        Background = Brushes.Transparent;
        MinHeight = 64;
        DragOver += OnDragOver;
        DragLeave += OnDragLeave;
        Drop += OnDrop;
        // Rows cache the theme brushes when they are built, so rebuild them when the palette changes.
        ThemeManager.Changed += OnThemeChanged;
        Loaded += (_, _) =>
        {
            ThemeManager.Changed -= OnThemeChanged;
            ThemeManager.Changed += OnThemeChanged;
            Refresh();
        };
        Unloaded += (_, _) => ThemeManager.Changed -= OnThemeChanged;
    }

    private void OnThemeChanged() => Refresh();

    public PlaybackSession? Session
    {
        get => _session;
        set
        {
            _session = value;
            Refresh();
        }
    }

    /// <summary>Receives short status messages, for example after a drop adds files.</summary>
    public Action<string>? StatusSink { get; set; }

    public string EmptyMessage { get; set; } = "The queue is empty. Drag videos here or add files from the Library.";

    /// <summary>False in windows that only reorder rows; true lets file drops add rows.</summary>
    public bool CanAddFromDrop { get; set; } = true;

    public void Refresh()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(Refresh), DispatcherPriority.Background);
            return;
        }

        Children.Clear();
        RemoveInsertMarker();
        _dragCandidate = false;

        var session = _session;
        if (session is null)
        {
            return;
        }

        var items = session.GetQueueItems();
        if (items.Count == 0)
        {
            Children.Add(CreateEmptyState());
            return;
        }

        foreach (var item in items)
        {
            Children.Add(CreateRow(item));
        }
    }

    private TextBlock CreateEmptyState()
    {
        return new TextBlock
        {
            Text = EmptyMessage,
            Foreground = TryFindResource("AshBrush") as Brush ?? Brushes.Gray,
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 17,
            Margin = new Thickness(2, 10, 2, 10)
        };
    }

    private Border CreateRow(QueueItemInfo item)
    {
        var index = item.Index;
        var session = _session!;
        var paper = TryFindResource("PaperBrush") as Brush ?? Brushes.White;
        var signalLight = TryFindResource("SignalLightBrush") as Brush ?? Brushes.Orange;
        var ash = TryFindResource("AshBrush") as Brush ?? Brushes.Gray;
        var signalWash = TryFindResource("SignalWashBrush") as Brush ?? Brushes.Transparent;

        var row = new Border
        {
            Background = item.IsCurrent ? signalWash : Brushes.Transparent,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(7, 5, 7, 5),
            Margin = new Thickness(0, 1, 0, 1),
            ToolTip = item.Location,
            AllowDrop = false,
            Tag = index
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var handle = new TextBlock
        {
            Text = "⋮⋮",
            FontFamily = TryFindResource("MonoFont") as FontFamily ?? new FontFamily("Consolas"),
            FontSize = 11,
            Foreground = ash,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 5, 0),
            Cursor = Cursors.SizeAll,
            ToolTip = "Drag to reorder"
        };
        Grid.SetColumn(handle, 0);
        grid.Children.Add(handle);

        var title = new TextBlock
        {
            Text = $"{index + 1}. {item.Title}",
            Foreground = item.IsCurrent ? signalLight : paper,
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 8, 0)
        };
        Grid.SetColumn(title, 1);
        grid.Children.Add(title);

        if (item.IsCurrent)
        {
            var badge = new TextBlock
            {
                Text = "Now playing",
                Foreground = signalLight,
                FontSize = 10.5,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0)
            };
            Grid.SetColumn(badge, 2);
            grid.Children.Add(badge);
        }

        var play = new Button
        {
            Content = "Play",
            Style = TryFindResource("DenseButton") as Style,
            IsEnabled = !item.IsCurrent,
            ToolTip = "Switch to this queue item"
        };
        Grid.SetColumn(play, 3);
        if (!item.IsCurrent)
        {
            play.Click += async (_, _) =>
            {
                StatusSink?.Invoke($"Playing queue item {index + 1}\u2026");
                await session.PlayQueueIndexAsync(index);
            };
        }

        grid.Children.Add(play);

        var remove = new Button
        {
            Content = "Remove",
            Style = TryFindResource("DenseButton") as Style,
            Margin = new Thickness(5, 0, 0, 0),
            ToolTip = "Remove this item from the queue"
        };
        Grid.SetColumn(remove, 4);
        remove.Click += (_, _) =>
        {
            session.RemoveQueueIndex(index);
            Refresh();
        };
        grid.Children.Add(remove);

        row.Child = grid;

        row.PreviewMouseLeftButtonDown += (_, e) => OnRowMouseDown(row, index, e);
        row.PreviewMouseMove += (_, e) => OnRowMouseMove(row, index, e);
        row.PreviewMouseLeftButtonUp += (_, _) => _dragCandidate = false;
        row.MouseLeftButtonDown += async (_, e) =>
        {
            if (e.ClickCount == 2 && !item.IsCurrent)
            {
                e.Handled = true;
                await session.PlayQueueIndexAsync(index);
            }
        };

        return row;
    }

    private void OnRowMouseDown(Border row, int index, MouseButtonEventArgs e)
    {
        _dragCandidate = false;
        if (e.OriginalSource is DependencyObject source && FindAncestor<ButtonBase>(source) is not null)
        {
            return;
        }

        _dragCandidate = true;
        _dragIndex = index;
        _dragStart = e.GetPosition(this);
    }

    private void OnRowMouseMove(Border row, int index, MouseEventArgs e)
    {
        if (!_dragCandidate || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        var position = e.GetPosition(this);
        if (Math.Abs(position.X - _dragStart.X) < DragThreshold && Math.Abs(position.Y - _dragStart.Y) < DragThreshold)
        {
            return;
        }

        _dragCandidate = false;
        _dragIndex = -1;
        var data = new DataObject(QueueDragFormat, index);
        row.Opacity = 0.55;
        try
        {
            DragDrop.DoDragDrop(row, data, DragDropEffects.Move);
        }
        finally
        {
            row.Opacity = 1;
            RemoveInsertMarker();
        }
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (_session is null || !CanAccept(e.Data))
        {
            e.Effects = DragDropEffects.None;
            RemoveInsertMarker();
            e.Handled = true;
            return;
        }

        e.Effects = e.Data.GetDataPresent(QueueDragFormat) ? DragDropEffects.Move : DragDropEffects.Copy;
        var insertIndex = ComputeInsertIndex(e.GetPosition(this).Y);
        ShowInsertMarker(insertIndex);
        e.Handled = true;
    }

    private void OnDragLeave(object sender, DragEventArgs e)
    {
        var position = e.GetPosition(this);
        if (position.X < 0 || position.Y < 0 || position.X >= ActualWidth || position.Y >= ActualHeight)
        {
            RemoveInsertMarker();
        }
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        var data = e.Data;
        var insertIndex = _insertIndex >= 0 ? _insertIndex : ComputeInsertIndex(e.GetPosition(this).Y);
        RemoveInsertMarker();
        e.Handled = true;

        var session = _session;
        if (session is null)
        {
            return;
        }

        if (data.GetDataPresent(QueueDragFormat) && data.GetData(QueueDragFormat) is int from)
        {
            var count = session.QueueCount;
            if (from < 0 || from >= count)
            {
                return;
            }

            var to = insertIndex;
            if (to > from)
            {
                to--;
            }

            to = Math.Clamp(to, 0, count - 1);
            if (to != from)
            {
                session.MoveQueueIndex(from, to);
                StatusSink?.Invoke($"Moved the item to position {to + 1}.");
            }

            return;
        }

        if (!CanAddFromDrop)
        {
            return;
        }

        var paths = new List<string>();
        if (data.GetDataPresent(CaptureDragFormat) && data.GetData(CaptureDragFormat) is string path && path.Length > 0)
        {
            paths.Add(path);
        }
        else if (data.GetDataPresent(DataFormats.FileDrop) && data.GetData(DataFormats.FileDrop) is string[] files)
        {
            paths.AddRange(files.Where(f => !string.IsNullOrWhiteSpace(f)));
        }

        if (paths.Count == 0)
        {
            return;
        }

        var beforeCount = session.QueueCount;
        var target = Math.Clamp(insertIndex, 0, beforeCount);
        try
        {
            var added = await session.InsertLocalInputsAsync(paths, target).ConfigureAwait(true);
            if (added > 0)
            {
                var plural = added == 1 ? "" : "s";
                StatusSink?.Invoke(target >= beforeCount
                    ? $"Added {added} item{plural} to the queue."
                    : $"Added {added} item{plural} at position {target + 1}.");
            }
            else
            {
                StatusSink?.Invoke("No media files were added.");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            StatusSink?.Invoke("The drop could not be added: " + ex.Message);
        }
    }

    private static bool CanAccept(IDataObject data) =>
        data.GetDataPresent(QueueDragFormat) ||
        data.GetDataPresent(CaptureDragFormat) ||
        data.GetDataPresent(DataFormats.FileDrop);

    private int ComputeInsertIndex(double y)
    {
        var rows = Rows();
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            var top = row.TranslatePoint(new Point(0, 0), this).Y;
            if (y < top + row.ActualHeight / 2)
            {
                return i;
            }
        }

        return rows.Count;
    }

    private void ShowInsertMarker(int index)
    {
        if (_insertIndex == index && _insertAdorner is not null)
        {
            return;
        }

        RemoveInsertMarker();
        _insertIndex = index;

        var rows = Rows();
        if (rows.Count == 0)
        {
            return;
        }

        // Draw the insertion line above the rows (an adorner) so the list layout never shifts
        // while the drag moves between items.
        double y;
        if (index < rows.Count)
        {
            y = rows[index].TranslatePoint(new Point(0, 0), this).Y;
        }
        else
        {
            var last = rows[rows.Count - 1];
            y = last.TranslatePoint(new Point(0, last.ActualHeight), this).Y;
        }

        y = Math.Clamp(y, 1, Math.Max(1, ActualHeight - 1));
        var layer = AdornerLayer.GetAdornerLayer(this);
        if (layer is null)
        {
            return;
        }

        _insertAdorner = new InsertionAdorner(this, TryFindResource("SignalBrush") as Brush ?? Brushes.Orange);
        _insertAdorner.SetLine(2, Math.Max(4, ActualWidth - 4), y);
        layer.Add(_insertAdorner);
    }

    private void RemoveInsertMarker()
    {
        if (_insertAdorner is not null)
        {
            AdornerLayer.GetAdornerLayer(this)?.Remove(_insertAdorner);
            _insertAdorner = null;
        }

        _insertIndex = -1;
    }

    private List<Border> Rows()
    {
        return Children.OfType<Border>().Where(b => b.Tag is int).ToList();
    }

    private sealed class InsertionAdorner : Adorner
    {
        private readonly Brush _brush;
        private double _left;
        private double _right;
        private double _y;

        public InsertionAdorner(UIElement adornedElement, Brush brush) : base(adornedElement)
        {
            _brush = brush;
            IsHitTestVisible = false;
        }

        public void SetLine(double left, double right, double y)
        {
            _left = left;
            _right = right;
            _y = y;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext drawingContext)
        {
            base.OnRender(drawingContext);
            if (_right <= _left)
            {
                return;
            }

            const double thickness = 2.0;
            var rect = new Rect(_left, Math.Round(_y) - thickness / 2, _right - _left, thickness);
            drawingContext.DrawRoundedRectangle(_brush, null, rect, 1, 1);
        }
    }

    private static T? FindAncestor<T>(DependencyObject source) where T : DependencyObject
    {
        DependencyObject? current = source;
        while (current is not null)
        {
            if (current is T match)
            {
                return match;
            }

            current = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current) ?? LogicalTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return null;
    }
}
