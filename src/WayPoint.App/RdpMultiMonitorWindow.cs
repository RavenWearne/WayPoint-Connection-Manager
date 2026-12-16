using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace WayPoint.App;

internal sealed class RdpMultiMonitorWindow(Window window)
{
    private Rect? previousBounds;
    private WindowStyle previousStyle;
    private ResizeMode previousResizeMode;
    private WindowState previousState;

    internal void SetFullScreen(bool enabled)
    {
        if (enabled)
        {
            if (previousBounds is null)
            {
                previousBounds = window.WindowState == WindowState.Normal
                    ? new Rect(window.Left, window.Top, window.ActualWidth > 0 ? window.ActualWidth : window.Width,
                        window.ActualHeight > 0 ? window.ActualHeight : window.Height) : window.RestoreBounds;
                previousStyle = window.WindowStyle;
                previousResizeMode = window.ResizeMode;
                previousState = window.WindowState;
            }
            window.WindowState = WindowState.Normal;
            window.WindowStyle = WindowStyle.None;
            window.ResizeMode = ResizeMode.NoResize;
            // Screen.Bounds are physical pixels, including negative coordinates.
            // Use the HWND directly so mixed DPI WPF units and maximize-to-workarea
            // behavior cannot constrain the host to the primary monitor.
            var screens = System.Windows.Forms.Screen.AllScreens;
            var bounds = screens[0].Bounds;
            foreach (var screen in screens.Skip(1)) bounds = System.Drawing.Rectangle.Union(bounds, screen.Bounds);
            var handle = new WindowInteropHelper(window).EnsureHandle();
            if (!SetWindowPos(handle, IntPtr.Zero, bounds.Left, bounds.Top, bounds.Width, bounds.Height, 0x0020 | 0x0010 | 0x0004))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        else if (previousBounds is { } bounds)
        {
            previousBounds = null;
            window.WindowStyle = previousStyle;
            window.ResizeMode = previousResizeMode;
            window.Left = bounds.Left;
            window.Top = bounds.Top;
            window.Width = bounds.Width;
            window.Height = bounds.Height;
            window.WindowState = previousState;
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
}
