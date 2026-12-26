using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Spektor.Controls;

namespace Spektor.Views;

/// <summary>
/// A small owned, non-activating window that holds a second mpv surface for a picture-in-picture video layer.
/// It floats above the main video host and never takes keyboard focus or mouse input.
/// </summary>
internal sealed class LayerPreviewWindow : Window
{
    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x20;
    private const int WsExToolWindow = 0x80;
    private const int WsExNoActivate = 0x08000000;

    private double _lastLeft = double.NaN;
    private double _lastTop = double.NaN;
    private double _lastWidth = double.NaN;
    private double _lastHeight = double.NaN;

    public LayerPreviewWindow(Window owner)
    {
        Owner = owner;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        AllowsTransparency = false;
        Background = Brushes.Black;
        Topmost = false;
        Focusable = false;
        IsHitTestVisible = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = -32000;
        Top = -32000;
        Width = 64;
        Height = 64;
        Host = new VideoHost();
        Content = Host;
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
                SetWindowLongPtr(handle, GwlExStyle, new IntPtr(style | WsExTransparent | WsExNoActivate | WsExToolWindow));
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }
        };
    }

    public VideoHost Host { get; }

    public IntPtr Handle => new WindowInteropHelper(this).Handle;

    /// <summary>Shows the window without activating it, above its owner.</summary>
    public void ShowPassive(bool topmost)
    {
        Topmost = topmost;
        if (!IsVisible)
        {
            Show();
        }
    }

    /// <summary>Places the window at a screen rectangle in device-independent pixels.</summary>
    public void Place(double left, double top, double width, double height, bool topmost)
    {
        left = Math.Round(left);
        top = Math.Round(top);
        width = Math.Max(2, Math.Round(width));
        height = Math.Max(2, Math.Round(height));
        Topmost = topmost;
        // The cached values start as NaN: NaN comparisons are false, so test for it explicitly.
        // Otherwise the window keeps its parked startup rectangle forever.
        if (double.IsNaN(_lastLeft) || double.IsNaN(_lastTop) || Math.Abs(_lastLeft - left) > 0.4 || Math.Abs(_lastTop - top) > 0.4)
        {
            _lastLeft = left;
            _lastTop = top;
            Left = left;
            Top = top;
        }

        if (double.IsNaN(_lastWidth) || double.IsNaN(_lastHeight) || Math.Abs(_lastWidth - width) > 0.4 || Math.Abs(_lastHeight - height) > 0.4)
        {
            _lastWidth = width;
            _lastHeight = height;
            Width = width;
            Height = height;
        }
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
}
