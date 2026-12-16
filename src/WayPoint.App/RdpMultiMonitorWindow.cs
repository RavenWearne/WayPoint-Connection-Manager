using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace WayPoint.App;

internal sealed class RdpMultiMonitorWindow
{
    private readonly Window window;
    private readonly Action reenterNativeFullScreen;
    private Rect? previousBounds;
    private WindowStyle previousStyle;
    private ResizeMode previousResizeMode;
    private WindowState previousState;
    private bool isFullScreen;
    private bool changingWindowState;
    private bool restoreFullScreenAfterMinimize;

    internal RdpMultiMonitorWindow(Window window, Action reenterNativeFullScreen)
    {
        this.window = window;
        this.reenterNativeFullScreen = reenterNativeFullScreen;
        window.StateChanged += Window_StateChanged;
    }

    internal void SetFullScreen(bool enabled)
    {
        if (enabled)
        {
            if (isFullScreen) return;
            previousBounds = window.WindowState == WindowState.Normal
                ? new Rect(window.Left, window.Top, window.ActualWidth > 0 ? window.ActualWidth : window.Width,
                    window.ActualHeight > 0 ? window.ActualHeight : window.Height) : window.RestoreBounds;
            previousStyle = window.WindowStyle;
            previousResizeMode = window.ResizeMode;
            previousState = window.WindowState;
            try
            {
                changingWindowState = true;
                window.WindowState = WindowState.Normal;
                window.WindowStyle = WindowStyle.None;
                window.ResizeMode = ResizeMode.NoResize;
                // Screen.Bounds are physical pixels, including negative coordinates.
                // Use the HWND directly so mixed DPI WPF units and maximize-to-workarea
                // behavior cannot constrain the host to the primary monitor.
                var screens = System.Windows.Forms.Screen.AllScreens;
                if (screens.Length == 0) throw new InvalidOperationException("Windows did not report any displays for the RDP session.");
                var bounds = screens[0].Bounds;
                foreach (var screen in screens.Skip(1)) bounds = System.Drawing.Rectangle.Union(bounds, screen.Bounds);
                var handle = new WindowInteropHelper(window).EnsureHandle();
                if (!SetWindowPos(handle, IntPtr.Zero, bounds.Left, bounds.Top, bounds.Width, bounds.Height, 0x0020 | 0x0010 | 0x0004))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                isFullScreen = true;
            }
            catch
            {
                RestoreWindowedState();
                throw;
            }
            finally { changingWindowState = false; }
        }
        else if (isFullScreen)
        {
            changingWindowState = true;
            try { RestoreWindowedState(); }
            finally { changingWindowState = false; }
        }
    }

    internal void MinimizeFromRemoteToolbar()
    {
        restoreFullScreenAfterMinimize = true;
        SetFullScreen(false);
        window.WindowState = WindowState.Minimized;
    }

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        if (changingWindowState) return;
        if (window.WindowState == WindowState.Minimized)
        {
            if (isFullScreen) restoreFullScreenAfterMinimize = true;
            return;
        }

        bool shouldResume = restoreFullScreenAfterMinimize || window.WindowState == WindowState.Maximized;
        if (!shouldResume || isFullScreen) return;
        restoreFullScreenAfterMinimize = false;
        _ = window.Dispatcher.BeginInvoke(new Action(() =>
        {
            try { reenterNativeFullScreen(); }
            catch (Exception ex) { DiagnosticLog.Write("RDP multi-monitor session could not be restored after a window state change", ex); }
        }), DispatcherPriority.Loaded);
    }

    private void RestoreWindowedState()
    {
        if (previousBounds is not { } bounds) return;
        previousBounds = null;
        isFullScreen = false;
        window.WindowStyle = previousStyle;
        window.ResizeMode = previousResizeMode;
        window.Left = bounds.Left;
        window.Top = bounds.Top;
        window.Width = bounds.Width;
        window.Height = bounds.Height;
        window.WindowState = previousState;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
}
