using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace LanChat.Client;

/// <summary>Темний/світлий заголовок вікна Windows 10/11 (щоб біла рамка не псувала темну тему).</summary>
internal static class TitleBarTheme
{
    private const int DwmUseImmersiveDarkMode = 20;
    private const int DwmUseImmersiveDarkModeLegacy = 19;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    public static void Apply(Window window, bool dark)
    {
        try
        {
            var handle = new WindowInteropHelper(window).Handle;
            if (handle == IntPtr.Zero) return;
            var value = dark ? 1 : 0;
            if (DwmSetWindowAttribute(handle, DwmUseImmersiveDarkMode, ref value, sizeof(int)) != 0)
                DwmSetWindowAttribute(handle, DwmUseImmersiveDarkModeLegacy, ref value, sizeof(int));
        }
        catch (Exception) { /* старі версії Windows — просто звичайний заголовок */ }
    }
}
