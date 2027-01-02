using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Spektor.Views;

/// <summary>
/// Owned, non-topmost overlay window that holds the Replay button over the held last frame.
/// Unlike a WPF Popup it keeps its z-order with the main window and follows it while it moves.
/// </summary>
internal sealed class ReplayOverlayWindow : Window
{
    private const int GwlExStyle = -20;
    private const int WsExNoActivate = 0x08000000;
    private const int WsExToolWindow = 0x80;
    private const int WmMouseActivate = 0x0021;
    private const int MaNoActivate = 3;
    private const double ButtonSize = 86;

    private double _lastLeft = double.NaN;
    private double _lastTop = double.NaN;

    public ReplayOverlayWindow(Window owner)
    {
        Owner = owner;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = false;
        Focusable = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = -32000;
        Top = -32000;
        Width = ButtonSize;
        Height = ButtonSize;

        var button = new Button
        {
            Width = ButtonSize,
            Height = ButtonSize,
            Focusable = false,
            Cursor = Cursors.Hand,
            ToolTip = "Replay (Space)",
            Style = owner.TryFindResource("CircleReplayButton") as Style
        };
        var icon = new Path
        {
            Data = owner.TryFindResource("IconPlay") as Geometry,
            Fill = owner.TryFindResource("InkBrush") as Brush ?? Brushes.Black,
            Width = 34,
            Height = 38,
            Stretch = Stretch.Uniform,
            Margin = new Thickness(5, 0, 0, 0)
        };
        button.Content = icon;
        // Replay starts on the press, not on the release: the overlay hides as soon as the player
        // window deactivates, so a click that waits for the release could be lost if the press
        // changed focus. A repeated press is harmless because the session ignores Replay once the
        // end state is left.
        button.PreviewMouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            RequestReplay();
        };
        Content = button;

        SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(this).Handle;
            if (handle == IntPtr.Zero)
            {
                return;
            }

            try
            {
                var style = GetWindowLongPtr(handle, GwlExStyle).ToInt64();
                SetWindowLongPtr(handle, GwlExStyle, new IntPtr(style | WsExNoActivate | WsExToolWindow));
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }

            if (PresentationSource.FromVisual(this) is HwndSource source)
            {
                source.AddHook(WndProc);
            }
        };
    }

    public event EventHandler? ReplayRequested;

    private void RequestReplay() => ReplayRequested?.Invoke(this, EventArgs.Empty);

    // A press on this window must never activate it: that would deactivate the player, which hides
    // this overlay while the mouse button is still down and the click would be lost. Answering
    // WM_MOUSEACTIVATE here covers the activation path that WS_EX_NOACTIVATE alone does not.
    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmMouseActivate)
        {
            handled = true;
            return new IntPtr(MaNoActivate);
        }

        return IntPtr.Zero;
    }

    /// <summary>Shows the window without activating it and places it at a screen point in device-independent pixels.</summary>
    public void ShowAt(double left, double top, bool topmost)
    {
        Topmost = topmost;
        if (!IsVisible)
        {
            Show();
        }

        Place(left, top, topmost);
    }

    /// <summary>Moves the window to a screen point in device-independent pixels.</summary>
    public void Place(double left, double top, bool topmost)
    {
        left = Math.Round(left);
        top = Math.Round(top);
        Topmost = topmost;
        if (double.IsNaN(_lastLeft) || double.IsNaN(_lastTop) || Math.Abs(_lastLeft - left) > 0.4 || Math.Abs(_lastTop - top) > 0.4)
        {
            _lastLeft = left;
            _lastTop = top;
            Left = left;
            Top = top;
        }
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
}
