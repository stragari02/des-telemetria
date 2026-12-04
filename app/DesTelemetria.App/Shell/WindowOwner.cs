using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;

namespace DesTelemetria;

/// <summary>
/// Makes a window «owned» by the one that opened it (like a Win32 dialog): it always stays above its owner,
/// minimizes and closes with it, but it is not «always on top» of other programs.
/// </summary>
internal static class WindowOwner
{
    private const int GWLP_HWNDPARENT = -8;

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    /// <summary>Sets the window that contains <paramref name="from"/> (or the main window) as owner of <paramref name="child"/>.</summary>
    public static void Set(Window child, FrameworkElement? from)
    {
        try
        {
            var owner = IntPtr.Zero;
            if (from?.XamlRoot?.ContentIslandEnvironment is { } env)
                owner = Microsoft.UI.Win32Interop.GetWindowFromWindowId(env.AppWindowId);
            if (owner == IntPtr.Zero) owner = WinRT.Interop.WindowNative.GetWindowHandle(App.Shell);
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(child);
            if (owner != IntPtr.Zero && owner != hwnd) SetWindowLongPtr(hwnd, GWLP_HWNDPARENT, owner);
        }
        catch { /* without an owner it still works, it can just go behind */ }
    }
}
