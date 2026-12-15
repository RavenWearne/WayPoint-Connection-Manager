using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace WayPoint.App;

/// <summary>Keeps a maximized WPF window inside the monitor work area so the taskbar stays visible.</summary>
internal sealed class WindowWorkAreaBehavior : IDisposable
{
    private const int WmGetMinMaxInfo = 0x0024;
    private const int WmSize = 0x0005;
    private const uint MonitorDefaultToNearest = 0x00000002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMinMaxInfo
    {
        public NativePoint Reserved;
        public NativePoint MaxSize;
        public NativePoint MaxPosition;
        public NativePoint MinTrackSize;
        public NativePoint MaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left; public int Top; public int Right; public int Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct NativeMonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref NativeMonitorInfo info);

    [DllImport("user32.dll")]
    private static extern bool IsZoomed(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

    private readonly Window window;
    private readonly Func<bool> isFullscreen;
    private HwndSource? source;
    private bool disposed;

    public WindowWorkAreaBehavior(Window window, Func<bool> isFullscreen)
    {
        this.window = window ?? throw new ArgumentNullException(nameof(window));
        this.isFullscreen = isFullscreen ?? throw new ArgumentNullException(nameof(isFullscreen));
        window.Closed += Window_Closed;
        AttachHook();
    }

    private void Window_Closed(object? sender, EventArgs e) => Dispose();

    private void AttachHook()
    {
        if (disposed || source is not null) return;
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;
        source = HwndSource.FromHwnd(handle);
        source?.AddHook(WindowMessageHook);
    }

    private IntPtr WindowMessageHook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (isFullscreen()) return IntPtr.Zero;
        var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        if (monitor == IntPtr.Zero) return IntPtr.Zero;
        var monitorInfo = new NativeMonitorInfo { Size = Marshal.SizeOf<NativeMonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref monitorInfo)) return IntPtr.Zero;

        if (message == WmSize && IsZoomed(hwnd) && GetWindowRect(hwnd, out var currentRect))
        {
            int workWidth = monitorInfo.Work.Right - monitorInfo.Work.Left;
            int workHeight = monitorInfo.Work.Bottom - monitorInfo.Work.Top;
            if (currentRect.Left != monitorInfo.Work.Left || currentRect.Top != monitorInfo.Work.Top ||
                currentRect.Right - currentRect.Left != workWidth || currentRect.Bottom - currentRect.Top != workHeight)
                _ = SetWindowPos(hwnd, IntPtr.Zero, monitorInfo.Work.Left, monitorInfo.Work.Top, workWidth, workHeight, SwpNoZOrder | SwpNoActivate);
            return IntPtr.Zero;
        }

        if (message != WmGetMinMaxInfo || lParam == IntPtr.Zero) return IntPtr.Zero;
        var sizing = Marshal.PtrToStructure<NativeMinMaxInfo>(lParam);
        sizing.MaxPosition.X = monitorInfo.Work.Left - monitorInfo.Monitor.Left;
        sizing.MaxPosition.Y = monitorInfo.Work.Top - monitorInfo.Monitor.Top;
        sizing.MaxSize.X = monitorInfo.Work.Right - monitorInfo.Work.Left;
        sizing.MaxSize.Y = monitorInfo.Work.Bottom - monitorInfo.Work.Top;
        Marshal.StructureToPtr(sizing, lParam, false);
        handled = true;
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        window.Closed -= Window_Closed;
        source?.RemoveHook(WindowMessageHook);
        source = null;
    }
}
