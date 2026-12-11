using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace Sout.App.Services;

public static class WindowThemeHelper
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaUseImmersiveDarkModeLegacy = 19;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaSystemBackdropType = 38;

    private const int DwmsbtNone = 1;
    private const int DwmsbtMainWindowMica = 2;
    private const int DwmwcpRound = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct Margins
    {
        public int Left;
        public int Right;
        public int Top;
        public int Bottom;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref Margins pMarInset);

    public static bool IsWindows11OrGreater => Environment.OSVersion.Version.Build >= 22000;
    public static bool IsMicaSupported => Environment.OSVersion.Version.Build >= 22621;

    public static void ApplyWindowChrome(Window window, bool isDark, bool enableMica = true)
    {
        void Apply()
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;

            int darkVal = isDark ? 1 : 0;
            if (DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref darkVal, sizeof(int)) != 0)
            {
                DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkModeLegacy, ref darkVal, sizeof(int));
            }

            if (IsWindows11OrGreater)
            {
                int round = DwmwcpRound;
                _ = DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref round, sizeof(int));

                bool useMicaBackdrop = enableMica && IsMicaSupported && window is Sout.App.Windows.MainWindow;
                if (useMicaBackdrop)
                {
                    var source = HwndSource.FromHwnd(hwnd);
                    if (source?.CompositionTarget is not null)
                    {
                        source.CompositionTarget.BackgroundColor = Colors.Transparent;
                    }
                    var margins = new Margins { Left = -1, Right = -1, Top = -1, Bottom = -1 };
                    _ = DwmExtendFrameIntoClientArea(hwnd, ref margins);
                    window.Background = Brushes.Transparent;
                }
                else
                {
                    window.SetResourceReference(Control.BackgroundProperty, "AppBackgroundBrush");
                }

                int backdrop = (enableMica && IsMicaSupported) ? DwmsbtMainWindowMica : DwmsbtNone;
                _ = DwmSetWindowAttribute(hwnd, DwmwaSystemBackdropType, ref backdrop, sizeof(int));
            }
        }

        if (window.IsLoaded)
            Apply();
        else
            window.SourceInitialized += (_, _) => Apply();
    }

    public static void ApplyTitleBarTheme(Window window, bool isDark) =>
        ApplyWindowChrome(window, isDark, enableMica: true);
}
