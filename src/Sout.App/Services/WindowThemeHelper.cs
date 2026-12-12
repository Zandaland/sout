using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace Sout.App.Services;

public static class WindowThemeHelper
{
    /// <summary>
    /// Shows a top-level window without the white first-frame flash.
    /// Windows paints a brand-new client area white, and DWM composites it as soon as the
    /// window is shown — before WPF has produced its first frame. The window is therefore
    /// cloaked in DWM until <see cref="Window.ContentRendered"/> fires (with an off-screen
    /// parking fallback when composition is unavailable).
    /// Transparent windows have no opaque surface, so they are shown directly.
    /// Call this instead of <see cref="Window.Show()"/>.
    /// </summary>
    public static void ShowWithoutFlash(Window window)
    {
        if (window.IsVisible)
        {
            window.Activate();
            return;
        }

        if (window.AllowsTransparency || window.WindowStyle == WindowStyle.None)
        {
            window.Show();
            return;
        }

        // Create the handle while hidden so the dark title bar, rounded corners and
        // backdrop are applied before Windows composites the window for the first time.
        IntPtr hwnd = IntPtr.Zero;
        try { hwnd = new WindowInteropHelper(window).EnsureHandle(); } catch { }

        // Windows paints a brand-new client area white and DWM composites it the moment
        // the window is shown, before WPF has produced its first frame. Cloaking tells DWM
        // not to composite the window at all, so the white surface is never presented.
        bool cloaked = TrySetCloaked(hwnd, true);

        // Fallback for when DWM refuses to cloak (e.g. composition disabled): park the
        // window outside the desktop and only move it in after the first real frame.
        bool parkedOffScreen = false;
        bool manualStartup = false;
        double savedLeft = 0, savedTop = 0;
        void PlaceOnScreen()
        {
            if (manualStartup)
            {
                window.Left = savedLeft;
                window.Top = savedTop;
                return;
            }

            var work = SystemParameters.WorkArea;
            double w = double.IsNaN(window.ActualWidth) ? 0 : window.ActualWidth;
            double h = double.IsNaN(window.ActualHeight) ? 0 : window.ActualHeight;
            window.Left = work.Left + Math.Max(0, (work.Width - w) / 2);
            window.Top = work.Top + Math.Max(0, (work.Height - h) / 2);
        }

        if (!cloaked)
        {
            savedLeft = window.Left;
            savedTop = window.Top;
            manualStartup = window.WindowStartupLocation == WindowStartupLocation.Manual &&
                            !double.IsNaN(savedLeft) && !double.IsNaN(savedTop);

            double width = double.IsNaN(window.Width) || window.Width <= 0 ? 900 : window.Width;
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = SystemParameters.VirtualScreenLeft - width - 200;
            if (double.IsNaN(window.Top) || window.Top < SystemParameters.VirtualScreenTop)
                window.Top = SystemParameters.VirtualScreenTop;
            parkedOffScreen = true;
        }

        // Make the first painted frame the theme colour rather than default white.
        if (window.Background is null && window.TryFindResource("AppBackgroundBrush") is Brush brush)
            window.Background = brush;

        bool revealed = false;
        void Reveal(bool fromWatchdog)
        {
            if (revealed) return;
            revealed = true;

            try
            {
                if (cloaked)
                {
                    TrySetCloaked(hwnd, false);
                }
                else if (parkedOffScreen)
                {
                    PlaceOnScreen();
                }
            }
            finally
            {
                // Whatever happened, the window must never stay invisible.
                if (cloaked) TrySetCloaked(hwnd, false);

                (Application.Current as App)?.LogStartup(
                    $"{window.GetType().Name} shown after first frame (cloaked={cloaked}, watchdog={fromWatchdog}).");
            }
        }

        window.ContentRendered += (_, _) => Reveal(false);
        window.Show();

        // Safety net: never leave a window invisible if ContentRendered never arrives.
        var watchdog = new System.Windows.Threading.DispatcherTimer(
            System.Windows.Threading.DispatcherPriority.Background, window.Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(900)
        };
        watchdog.Tick += (_, _) =>
        {
            watchdog.Stop();
            Reveal(true);
        };
        watchdog.Start();
        window.Closed += (_, _) => watchdog.Stop();
    }

    /// <summary>
    /// Tells DWM to stop/start compositing a window. A cloaked window occupies no pixels
    /// at all, which is the only reliable way to hide the white pre-first-frame surface.
    /// </summary>
    private static bool TrySetCloaked(IntPtr hwnd, bool cloak)
    {
        if (hwnd == IntPtr.Zero) return false;
        int value = cloak ? 1 : 0;
        return DwmSetWindowAttribute(hwnd, DwmwaCloak, ref value, sizeof(int)) == 0;
    }

    /// <summary>Lets the Mica backdrop show through the client area.</summary>
    private static void UseMicaSurface(Window window, IntPtr hwnd)
    {
        var source = HwndSource.FromHwnd(hwnd);
        if (source?.CompositionTarget is not null)
        {
            source.CompositionTarget.BackgroundColor = Colors.Transparent;
        }
        window.Background = Brushes.Transparent;
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Window, object> _micaPending = new();

    /// <summary>
    /// Hands the client area over to Mica only once the window has painted a real frame,
    /// so the window never sits as an unpainted (white) transparent surface.
    /// </summary>
    private static void DeferMicaSurface(Window window)
    {
        if (_micaPending.TryGetValue(window, out _)) return;
        _micaPending.Add(window, new object());

        void OnRendered(object? sender, EventArgs e)
        {
            window.ContentRendered -= OnRendered;
            _micaPending.Remove(window);
            UseMicaSurface(window, new WindowInteropHelper(window).Handle);
            (Application.Current as App)?.LogStartup($"{window.GetType().Name} Mica surface applied after first frame.");
        }

        window.ContentRendered += OnRendered;
    }
    private const int DwmwaCloak = 13;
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

                bool wantMica = enableMica && IsMicaSupported && window is Sout.App.Windows.MainWindow;
                bool micaApplied = false;
                if (wantMica)
                {
                    var margins = new Margins { Left = -1, Right = -1, Top = -1, Bottom = -1 };
                    _ = DwmExtendFrameIntoClientArea(hwnd, ref margins);

                    // Only go transparent if DWM actually accepts the Mica backdrop;
                    // a transparent client area with no backdrop paints white.
                    int backdrop = DwmsbtMainWindowMica;
                    micaApplied = DwmSetWindowAttribute(hwnd, DwmwaSystemBackdropType, ref backdrop, sizeof(int)) == 0;
                    if (micaApplied)
                    {
                        // Going transparent before the first frame leaves the client area
                        // unpainted, which DWM shows as white. Keep the opaque theme surface
                        // until the first frame exists, then hand the area over to Mica.
                        if (window.IsVisible)
                            UseMicaSurface(window, hwnd);
                        else
                            DeferMicaSurface(window);
                    }
                    else
                    {
                        // Roll the extended frame back so the solid theme background wins.
                        var none = new Margins();
                        _ = DwmExtendFrameIntoClientArea(hwnd, ref none);
                    }
                }

                if (!micaApplied)
                {
                    window.SetResourceReference(Control.BackgroundProperty, "AppBackgroundBrush");
                    int backdrop = DwmsbtNone;
                    _ = DwmSetWindowAttribute(hwnd, DwmwaSystemBackdropType, ref backdrop, sizeof(int));
                }
            }
        }

        if (window.IsLoaded)
        {
            Apply();
            return;
        }

        // Create the HWND now, while the window is still invisible, so the dark
        // title bar and backdrop exist before Windows composites it for the first
        // time. Without this the frame is briefly painted in the light theme.
        try { _ = new WindowInteropHelper(window).EnsureHandle(); } catch { }
        window.SourceInitialized += (_, _) => Apply();
        Apply(); // EnsureHandle already raised SourceInitialized; applying twice is harmless.
    }

    public static void ApplyTitleBarTheme(Window window, bool isDark) =>
        ApplyWindowChrome(window, isDark, enableMica: true);
}
