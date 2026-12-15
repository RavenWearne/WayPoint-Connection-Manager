using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace WayPoint.App;

internal static class WindowBackdrop
{
    private const int UseImmersiveDarkMode = 20;
    private const int WindowCornerPreference = 33;
    private const int SystemBackdropType = 38;

    public const int MainWindowMaterial = 2;
    public const int TransientWindowMaterial = 3;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    public static void Apply(Window window, bool dark, int material = MainWindowMaterial)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return;

        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;

        int darkMode = dark ? 1 : 0;
        int roundedCorners = 2;
        _ = DwmSetWindowAttribute(hwnd, UseImmersiveDarkMode, ref darkMode, sizeof(int));
        _ = DwmSetWindowAttribute(hwnd, WindowCornerPreference, ref roundedCorners, sizeof(int));

        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621))
        {
            int backdrop = material;
            _ = DwmSetWindowAttribute(hwnd, SystemBackdropType, ref backdrop, sizeof(int));
        }
    }
}
