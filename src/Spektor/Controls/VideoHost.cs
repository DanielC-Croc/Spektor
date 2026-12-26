using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace Spektor.Controls;

public sealed class VideoMouseButtonEventArgs : EventArgs
{
    public VideoMouseButtonEventArgs(int x, int y)
    {
        X = x;
        Y = y;
    }

    public int X { get; }
    public int Y { get; }
}

/// <summary>
/// Native child window that mpv renders into (--wid). A borderless mpv process creates its
/// video window as a child of this HWND. Mouse messages on both HWNDs are subclassed so
/// hover, double-click and mini-player dragging work even though WPF cannot overlay an HwndHost.
/// </summary>
public sealed class VideoHost : HwndHost
{
    private const int WsChild = 0x40000000;
    private const int WsClipChildren = 0x02000000;
    private const int WsClipSiblings = 0x04000000;
    private const int SsBlackRect = 0x00000004;
    private const int SsNotify = 0x00000100;

    private const uint WmSize = 0x0005;
    private const uint WmShowWindow = 0x0018;
    private const uint WmEraseBkgnd = 0x0014;
    private const uint WmWindowPosChanging = 0x0046;
    private const uint WmSetCursor = 0x0020;
    private const uint WmMouseMove = 0x0200;
    private const uint WmLButtonDown = 0x0201;
    private const uint WmLButtonUp = 0x0202;
    private const uint WmLButtonDblClk = 0x0203;
    private const uint WmMouseLeave = 0x02A3;
    private const uint WmCaptureChanged = 0x0215;
    private const uint WmMouseWheel = 0x020A;

    private const int SwHide = 0;
    private const int SwShowNa = 8;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;

    private const uint TmeLeave = 0x0002;
    private const int IdcArrow = 32512;
    private const int SmCxDoubleClk = 36;
    private const int SmCyDoubleClk = 37;
    private const uint BlackBrushIndex = 4;

    private static readonly UIntPtr HostSubclassId = new(1);
    private static readonly UIntPtr ChildSubclassId = new(2);

    private readonly SubclassProc _subclassProc;
    private GCHandle _selfHandle;
    private IntPtr _hostHwnd;
    private IntPtr _mpvChildHwnd;
    private bool _hostSubclassed;
    private bool _childSubclassed;
    private bool _trackingMouse;
    private bool _surfaceVisible;
    private int _mpvProcessId;
    private long _lastClickTick;
    private int _lastClickX;
    private int _lastClickY;

    public VideoHost()
    {
        _subclassProc = WindowSubclassProc;
        Focusable = false;
        IsHitTestVisible = false;
    }

    public IntPtr HostHandle => _hostHwnd;
    public IntPtr MpvChildHandle => _mpvChildHwnd;
    public bool HasMpvChild => _mpvChildHwnd != IntPtr.Zero && IsWindow(_mpvChildHwnd);

    public event EventHandler? VideoMouseMoved;
    public event EventHandler? VideoMouseLeft;
    public event EventHandler<VideoMouseButtonEventArgs>? VideoMouseDown;
    public event EventHandler? VideoDoubleClicked;
    public event EventHandler<int>? VideoMouseWheel;

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        if (!_selfHandle.IsAllocated)
        {
            _selfHandle = GCHandle.Alloc(this, GCHandleType.Normal);
        }

        var style = WsChild | WsClipChildren | WsClipSiblings | SsBlackRect | SsNotify;
        _hostHwnd = CreateWindowEx(
            0,
            "static",
            "",
            style,
            0,
            0,
            Math.Max(1, (int)ActualWidth),
            Math.Max(1, (int)ActualHeight),
            hwndParent.Handle,
            IntPtr.Zero,
            IntPtr.Zero,
            IntPtr.Zero);

        if (_hostHwnd == IntPtr.Zero)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not create the video host window.");
        }

        _hostSubclassed = SetWindowSubclass(_hostHwnd, _subclassProc, HostSubclassId, GCHandle.ToIntPtr(_selfHandle));
        ShowWindow(_hostHwnd, _surfaceVisible ? SwShowNa : SwHide);
        return new HandleRef(this, _hostHwnd);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        DetachMpvChild();
        var handle = hwnd.Handle;
        if (_hostSubclassed && handle != IntPtr.Zero)
        {
            RemoveWindowSubclass(handle, _subclassProc, HostSubclassId);
            _hostSubclassed = false;
        }

        if (handle != IntPtr.Zero)
        {
            DestroyWindow(handle);
        }

        _hostHwnd = IntPtr.Zero;
        if (_selfHandle.IsAllocated)
        {
            _selfHandle.Free();
        }
    }

    protected override void OnWindowPositionChanged(Rect rcBoundingBox)
    {
        base.OnWindowPositionChanged(rcBoundingBox);

        // HwndHost shows the hosted window during layout. While idle or loading, the host must
        // stay hidden so the WPF overlay above it is visible. Keep the HWND alive for --wid.
        if (!_surfaceVisible && _hostHwnd != IntPtr.Zero)
        {
            ShowWindow(_hostHwnd, SwHide);
        }

        ResizeMpvChild();
    }

    /// <summary>Finds mpv's child window for this process, subclasses it and keeps it hidden for now.</summary>
    public async Task<bool> AttachToMpvChildAsync(Process process, TimeSpan timeout, CancellationToken cancellationToken)
    {
        DetachMpvChild();
        _mpvProcessId = process.Id;
        var stopwatch = Stopwatch.StartNew();

        while (stopwatch.Elapsed < timeout)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (process.HasExited)
            {
                return false;
            }

            if (_hostHwnd != IntPtr.Zero)
            {
                var child = FindChildForProcess(_hostHwnd, process.Id);
                if (child != IntPtr.Zero)
                {
                    _mpvChildHwnd = child;
                    _childSubclassed = SetWindowSubclass(child, _subclassProc, ChildSubclassId, GCHandle.ToIntPtr(_selfHandle));
                    ResizeMpvChild();
                    ShowWindow(child, _surfaceVisible ? SwShowNa : SwHide);
                    if (_surfaceVisible)
                    {
                        ResizeMpvChild();
                    }

                    return true;
                }
            }

            await Task.Delay(60, cancellationToken).ConfigureAwait(true);
        }

        return false;
    }

    public void DetachMpvChild()
    {
        if (_mpvChildHwnd != IntPtr.Zero && IsWindow(_mpvChildHwnd))
        {
            if (_childSubclassed)
            {
                RemoveWindowSubclass(_mpvChildHwnd, _subclassProc, ChildSubclassId);
                _childSubclassed = false;
            }

            ShowWindow(_mpvChildHwnd, SwHide);
        }

        _mpvChildHwnd = IntPtr.Zero;
        _childSubclassed = false;
        _mpvProcessId = 0;
        _trackingMouse = false;
    }

    /// <summary>
    /// Shows or hides the embedded video surface. The host HWND itself stays alive so mpv's
    /// --wid handle never changes, but it is hidden while idle/loading so WPF overlays are visible.
    /// </summary>
    public void SetSurfaceVisible(bool visible)
    {
        _surfaceVisible = visible;

        if (_hostHwnd != IntPtr.Zero)
        {
            ShowWindow(_hostHwnd, visible ? SwShowNa : SwHide);
        }

        if (_mpvChildHwnd != IntPtr.Zero && IsWindow(_mpvChildHwnd))
        {
            if (visible)
            {
                ResizeMpvChild();
                SetWindowPos(
                    _mpvChildHwnd,
                    IntPtr.Zero,
                    0,
                    0,
                    Math.Max(1, (int)ActualWidth),
                    Math.Max(1, (int)ActualHeight),
                    SwpNoZOrder | SwpNoActivate | SwpShowWindow);
            }
            else
            {
                ShowWindow(_mpvChildHwnd, SwHide);
            }
        }
    }

    private void ResizeMpvChild()
    {
        if (_hostHwnd == IntPtr.Zero || _mpvChildHwnd == IntPtr.Zero || !IsWindow(_mpvChildHwnd))
        {
            return;
        }

        if (!GetClientRect(_hostHwnd, out var rect))
        {
            return;
        }

        var width = Math.Max(1, rect.Right - rect.Left);
        var height = Math.Max(1, rect.Bottom - rect.Top);
        SetWindowPos(_mpvChildHwnd, IntPtr.Zero, 0, 0, width, height, SwpNoZOrder | SwpNoActivate);
    }

    private IntPtr WindowSubclassProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, IntPtr dwRefData)
    {
        if (dwRefData != IntPtr.Zero && GCHandle.FromIntPtr(dwRefData).Target is VideoHost host)
        {
            if (host.HandleNativeMessage(hWnd, msg, wParam, lParam))
            {
                return IntPtr.Zero;
            }
        }

        return DefSubclassProc(hWnd, msg, wParam, lParam);
    }

    private bool HandleNativeMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        var isHostWindow = hWnd == _hostHwnd;

        switch (msg)
        {
            case WmWindowPosChanging when isHostWindow && !_surfaceVisible:
            {
                // WPF's HwndHost.UpdateWindowPos posts ShowWindowAsync(SW_SHOW) after every layout
                // pass. That asynchronous show can land after our hide and leave the host window
                // covering the WPF overlay with a gray pane. Remove SWP_SHOWWINDOW from the request
                // so the host stays hidden while a surface is not wanted.
                if (lParam != IntPtr.Zero)
                {
                    var position = Marshal.PtrToStructure<WindowPos>(lParam);
                    if ((position.Flags & SwpShowWindow) != 0)
                    {
                        position.Flags &= ~SwpShowWindow;
                        Marshal.StructureToPtr(position, lParam, false);
                    }
                }

                return false;
            }

            case WmShowWindow when isHostWindow && !_surfaceVisible && wParam != IntPtr.Zero:
            {
                // A show request still reached the window (for example ShowWindowAsync from WPF's
                // HwndHost). Hide it again before it can paint over the overlay.
                ShowWindow(hWnd, SwHide);
                return false;
            }

            case WmEraseBkgnd when isHostWindow:
            {
                if (GetClientRect(hWnd, out var rect))
                {
                    var hdc = wParam;
                    var brush = GetStockObject((int)BlackBrushIndex);
                    FillRect(hdc, ref rect, brush);
                }

                return true;
            }

            case WmSize when isHostWindow:
                ResizeMpvChild();
                return false;

            case WmSetCursor:
            {
                if ((lParam.ToInt64() & 0xFFFF) == 1)
                {
                    SetCursor(LoadCursor(IntPtr.Zero, IdcArrow));
                    return true;
                }

                return false;
            }

            case WmMouseMove:
            {
                if (!isHostWindow && hWnd != _mpvChildHwnd)
                {
                    return false;
                }

                if (!_trackingMouse)
                {
                    var track = new TrackMouseEventData
                    {
                        Size = (uint)Marshal.SizeOf<TrackMouseEventData>(),
                        Flags = TmeLeave,
                        TrackWindow = hWnd,
                        HoverTime = 0
                    };
                    if (TrackMouseEvent(ref track))
                    {
                        _trackingMouse = true;
                    }
                }

                VideoMouseMoved?.Invoke(this, EventArgs.Empty);
                return true;
            }

            case WmMouseLeave:
            {
                _trackingMouse = false;
                VideoMouseLeft?.Invoke(this, EventArgs.Empty);
                return true;
            }

            case WmCaptureChanged:
                return false;

            case WmLButtonDblClk:
            {
                _lastClickTick = 0;
                VideoDoubleClicked?.Invoke(this, EventArgs.Empty);
                return true;
            }

            case WmLButtonDown:
            {
                var x = unchecked((short)(lParam.ToInt64() & 0xFFFF));
                var y = unchecked((short)((lParam.ToInt64() >> 16) & 0xFFFF));
                var now = Environment.TickCount64;
                var withinTime = now - _lastClickTick <= GetDoubleClickTime();
                var withinX = Math.Abs(x - _lastClickX) <= Math.Max(2, GetSystemMetrics(SmCxDoubleClk));
                var withinY = Math.Abs(y - _lastClickY) <= Math.Max(2, GetSystemMetrics(SmCyDoubleClk));

                if (withinTime && withinX && withinY)
                {
                    _lastClickTick = 0;
                    VideoDoubleClicked?.Invoke(this, EventArgs.Empty);
                    return true;
                }

                _lastClickTick = now;
                _lastClickX = x;
                _lastClickY = y;
                VideoMouseDown?.Invoke(this, new VideoMouseButtonEventArgs(x, y));
                return true;
            }

            case WmLButtonUp:
                return false;

            case WmMouseWheel:
            {
                if (!isHostWindow && hWnd != _mpvChildHwnd)
                {
                    return false;
                }

                var delta = unchecked((short)((wParam.ToInt64() >> 16) & 0xFFFF));
                VideoMouseWheel?.Invoke(this, delta);
                return true;
            }
        }

        return false;
    }

    private static IntPtr FindChildForProcess(IntPtr parent, int processId)
    {
        var found = IntPtr.Zero;

        EnumChildWindows(parent, (child, _) =>
        {
            if (GetParent(child) != parent)
            {
                return true;
            }

            GetWindowThreadProcessId(child, out var childProcessId);
            if (childProcessId == processId)
            {
                found = child;
                return false;
            }

            return true;
        }, IntPtr.Zero);

        return found;
    }

    private delegate IntPtr SubclassProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, IntPtr dwRefData);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPos
    {
        public IntPtr Hwnd;
        public IntPtr InsertAfter;
        public int X;
        public int Y;
        public int Cx;
        public int Cy;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrackMouseEventData
    {
        public uint Size;
        public uint Flags;
        public IntPtr TrackWindow;
        public uint HoverTime;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(
        int exStyle,
        string className,
        string windowName,
        int style,
        int x,
        int y,
        int width,
        int height,
        IntPtr parent,
        IntPtr menu,
        IntPtr instance,
        IntPtr param);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int command);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(IntPtr hWnd, out NativeRect rect);

    [DllImport("user32.dll")]
    private static extern IntPtr GetParent(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadCursor(IntPtr instance, int cursorName);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr cursor);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    private static extern uint GetDoubleClickTime();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TrackMouseEvent(ref TrackMouseEventData eventData);

    [DllImport("gdi32.dll")]
    private static extern IntPtr GetStockObject(int index);

    [DllImport("user32.dll")]
    private static extern int FillRect(IntPtr hdc, ref NativeRect rect, IntPtr brush);

    [DllImport("comctl32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProc callback, UIntPtr id, IntPtr refData);

    [DllImport("comctl32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(IntPtr hWnd, SubclassProc callback, UIntPtr id);

    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
}
