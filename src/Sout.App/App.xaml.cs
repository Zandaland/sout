using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using Sout.App.Services;
using Sout.App.Windows;
using Sout.Core.App;
using Sout.Core.Control;
using Sout.Core.Settings;

namespace Sout.App;

public partial class App : System.Windows.Application
{
    private Mutex? _singleInstanceMutex;
    private bool _ownsSingleInstanceMutex;
    private AppState? _state;
    private ControlServer? _controlServer;
    private TrayIconService? _trayIcon;
    private FloatingIndicatorWindow? _indicatorWindow;
    private MainWindow? _mainWindow;
    private readonly System.Diagnostics.Stopwatch _startupWatch = System.Diagnostics.Stopwatch.StartNew();
    private bool _firstFrameLogged;

    public static AppState State => ((App)Current)._state ?? throw new InvalidOperationException("AppState not initialized.");
    public bool IsDarkTheme { get; private set; } = true;

    /// <summary>Writes a startup-phase timing line once the logger exists.</summary>
    internal void LogStartup(string message) => _state?.Logger.Info("Startup", message);

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += (_, args) =>
        {
            _state?.Logger.Error("app", "Unhandled UI exception", args.Exception);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
                _state?.Logger.Error("app", "Unhandled domain exception", ex);
        };

        try
        {
            _singleInstanceMutex = new Mutex(true, "Sout.Windows.SingleInstance.v1", out bool isFirst);
            _ownsSingleInstanceMutex = isFirst;
        }
        catch (AbandonedMutexException)
        {
            _ownsSingleInstanceMutex = true;
        }

        if (!_ownsSingleInstanceMutex)
        {
            bool silentLaunch = e.Args.Any(a =>
                a.Equals("--background", StringComparison.OrdinalIgnoreCase) ||
                a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
            if (!silentLaunch)
            {
                TryActivateExistingInstance();
            }
            _singleInstanceMutex?.Dispose();
            _singleInstanceMutex = null;
            Shutdown();
            return;
        }

        _state = new AppState();
        _state.Logger.Info("Startup", $"AppState ready in {_startupWatch.ElapsedMilliseconds} ms.");
        ApplyTheme(_state.GeneralSettings.Appearance, _state.GeneralSettings.AccentColor, _state.GeneralSettings.EnableWindowsMica);
        SystemEvents.UserPreferenceChanged += OnSystemUserPreferenceChanged;

        _controlServer = new ControlServer(_state);
        _controlServer.Start();

        _state.StartHotkeys();
        _state.OpenPageRequested += page => Dispatcher.Invoke(() => ShowMainWindow(page));
        _state.StateChanged += () => Dispatcher.BeginInvoke(SyncFloatingIndicatorLifecycle);

        _trayIcon = new TrayIconService(
            _state,
            onOpen: () => Dispatcher.Invoke(() => ShowMainWindow()),
            onQuit: () => Dispatcher.Invoke(QuitApplication));

        SyncFloatingIndicatorLifecycle();

        bool launchedBackground = e.Args.Any(a =>
            a.Equals("--background", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("--minimized", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("--launched-by-cli", StringComparison.OrdinalIgnoreCase)) ||
            _state.GeneralSettings.StartMinimizedToTray;

        if (!launchedBackground)
        {
            if (_state.GeneralSettings.OnboardingProgress != OnboardingProgress.Finished)
            {
                var onboarding = new OnboardingWindow(_state, () => ShowMainWindow("dashboard"));
                WindowThemeHelper.ShowWithoutFlash(onboarding);
            }
            else
            {
                ShowMainWindow("dashboard");
            }
        }

        if (!launchedBackground)
        {
            // Let the first frame reach the screen before startup work begins, so the
            // window never sits as a blank white surface waiting on the UI thread.
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
        }

        await _state.BootstrapAsync();
        _state.Logger.Info("Startup", $"Bootstrap finished in {_startupWatch.ElapsedMilliseconds} ms.");
        if (!launchedBackground)
        {
            ScheduleModelPrewarm();
        }
    }

    /// <summary>
    /// Warms the selected ASR model a little after launch instead of immediately. Loading a
    /// ~1 GB model immediately contends with the UI thread and XAML JIT, which reads as a slow
    /// start; dictation loads the model on demand anyway, so a short delay still leaves it warm.
    /// </summary>
    private void ScheduleModelPrewarm()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
                if (_state is not null)
                    await _state.PrewarmSelectedModelAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _state?.Logger.Warn("ModelLifecycle", $"Deferred pre-warm skipped: {ex.Message}");
            }
        });
    }

    private void OnMainWindowFirstFrame(object? sender, EventArgs e)
    {
        if (_firstFrameLogged) return;
        _firstFrameLogged = true;
        _state?.Logger.Info("Startup", $"Main window first frame painted in {_startupWatch.ElapsedMilliseconds} ms.");
    }

    private void SyncFloatingIndicatorLifecycle()
    {
        if (_state is null) return;

        bool shouldExist =
            !_state.GeneralSettings.HideFloatingIndicatorWhenIdle ||
            _state.Indicator.Kind != IndicatorKind.Idle ||
            _state.ActiveMeeting is not null;

        if (shouldExist)
        {
            if (_indicatorWindow is null || !_indicatorWindow.IsLoaded)
            {
                _indicatorWindow = new FloatingIndicatorWindow(_state);
                _indicatorWindow.Closed += (_, _) => _indicatorWindow = null;
                WindowThemeHelper.ShowWithoutFlash(_indicatorWindow);
            }
        }
        else if (_indicatorWindow is not null)
        {
            var win = _indicatorWindow;
            _indicatorWindow = null;
            win.Close();
        }
    }

    public void ShowMainWindow(string? page = null)
    {
        if (_state is not null && _state.Transcription.LoadedModel is null && _state.Phase == AppPhase.Ready)
        {
            _ = Task.Run(() => _state.PrewarmSelectedModelAsync());
        }

        if (_mainWindow is null || !_mainWindow.IsLoaded)
        {
            _mainWindow = new MainWindow(_state!);
            _mainWindow.Closed += (_, _) => _mainWindow = null;
            _mainWindow.ContentRendered += OnMainWindowFirstFrame;
            WindowThemeHelper.ShowWithoutFlash(_mainWindow);
        }
        else
        {
            if (_mainWindow.WindowState == WindowState.Minimized)
                _mainWindow.WindowState = WindowState.Normal;
            _mainWindow.Show();
            _mainWindow.Activate();
        }

        if (!string.IsNullOrWhiteSpace(page))
        {
            _mainWindow.NavigateTo(page);
        }
    }

    public void ApplyTheme(AppAppearance appearance, AppAccentColor? accentOverride = null, bool? micaOverride = null)
    {
        bool dark = appearance switch
        {
            AppAppearance.Dark => true,
            AppAppearance.Light => false,
            _ => IsWindowsDarkTheme()
        };
        IsDarkTheme = dark;

        var accent = accentOverride ?? _state?.GeneralSettings.AccentColor ?? AppAccentColor.Vermilion;
        bool mica = micaOverride ?? _state?.GeneralSettings.EnableWindowsMica ?? true;

        var (accentHex, accentHoverHex, accentSoftDark, accentSoftLight) = accent switch
        {
            AppAccentColor.Cobalt   => ("#2563EB", "#3B82F6", "#162133", "#EFF5FF"),
            AppAccentColor.Forest   => ("#15803D", "#16A34A", "#132419", "#EDF9F0"),
            AppAccentColor.Ochre    => ("#D97706", "#F59E0B", "#271E12", "#FEF7EC"),
            AppAccentColor.Graphite => ("#71717A", "#A1A1AA", "#222224", "#F2F2F0"),
            _                       => ("#E54D2E", "#F06042", "#271916", "#FDF1EE")
        };

        var res = Resources;
        bool translucentSidebar = mica && WindowThemeHelper.IsMicaSupported;
        if (dark)
        {
            SetBrush(res, "AppBackgroundBrush", "#121212");
            SetBrush(res, "SidebarBackgroundBrush", translucentSidebar ? "#C8171717" : "#171717");
            SetBrush(res, "CardBackgroundBrush", "#1C1C1B");
            SetBrush(res, "CardHoverBrush", "#242422");
            SetBrush(res, "InputBackgroundBrush", "#161615");
            SetBrush(res, "PopupBackgroundBrush", "#1E1E1D");
            SetBrush(res, "BorderSubtleBrush", "#2B2B29");
            SetBrush(res, "TextPrimaryBrush", "#F2F2F0");
            SetBrush(res, "TextSecondaryBrush", "#A0A09B");
            SetBrush(res, "TextMutedBrush", "#6F6F6A");
            SetBrush(res, "AccentBrush", accentHex);
            SetBrush(res, "AccentHoverBrush", accentHoverHex);
            SetBrush(res, "AccentSoftBrush", accentSoftDark);
            SetBrush(res, "NavActiveBrush", "#222220");
        }
        else
        {
            SetBrush(res, "AppBackgroundBrush", "#F7F6F3");
            SetBrush(res, "SidebarBackgroundBrush", translucentSidebar ? "#D1EFECE6" : "#EFECE6");
            SetBrush(res, "CardBackgroundBrush", "#FFFFFF");
            SetBrush(res, "CardHoverBrush", "#F2EFE9");
            SetBrush(res, "InputBackgroundBrush", "#FFFFFF");
            SetBrush(res, "PopupBackgroundBrush", "#FFFFFF");
            SetBrush(res, "BorderSubtleBrush", "#E3DFD7");
            SetBrush(res, "TextPrimaryBrush", "#141413");
            SetBrush(res, "TextSecondaryBrush", "#5A5955");
            SetBrush(res, "TextMutedBrush", "#8A8882");
            SetBrush(res, "AccentBrush", accentHex);
            SetBrush(res, "AccentHoverBrush", accentHoverHex);
            SetBrush(res, "AccentSoftBrush", accentSoftLight);
            SetBrush(res, "NavActiveBrush", "#E6E2DA");
        }

        foreach (Window win in Windows)
        {
            if (win is Sout.App.Windows.MainWindow or Sout.App.Windows.OnboardingWindow)
            {
                WindowThemeHelper.ApplyWindowChrome(win, dark, mica);
            }
        }
        _indicatorWindow?.RefreshTheme();
    }

    private static void SetBrush(ResourceDictionary res, string key, string hex)
    {
        var brush = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        res[key] = brush;
    }

    private static bool IsWindowsDarkTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int val) return val == 0;
        }
        catch { }
        return true;
    }

    public void QuitApplication()
    {
        _trayIcon?.Dispose();
        _controlServer?.Dispose();
        _indicatorWindow?.Close();
        _indicatorWindow = null;
        _mainWindow?.Close();
        _mainWindow = null;
        _state?.Dispose();
        SystemEvents.UserPreferenceChanged -= OnSystemUserPreferenceChanged;
        if (_ownsSingleInstanceMutex && _singleInstanceMutex is not null)
        {
            try { _singleInstanceMutex.ReleaseMutex(); } catch (ApplicationException) { }
            _ownsSingleInstanceMutex = false;
        }
        _singleInstanceMutex?.Dispose();
        _singleInstanceMutex = null;
        Shutdown();
    }

    private void OnSystemUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category != UserPreferenceCategory.General) return;
        if (_state is null || _state.GeneralSettings.Appearance != AppAppearance.System) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (_state is not null && _state.GeneralSettings.Appearance == AppAppearance.System)
            {
                ApplyTheme(AppAppearance.System);
            }
        });
    }

    private static void TryActivateExistingInstance()
    {
        try
        {
            using var pipe = new System.IO.Pipes.NamedPipeClientStream(".", new Sout.Core.Shared.AppPaths().PipeName, System.IO.Pipes.PipeDirection.InOut);
            pipe.Connect(750);
            using var writer = new System.IO.StreamWriter(pipe, new System.Text.UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            writer.WriteLine("{\"id\":\"activate\",\"method\":\"app.open\",\"params\":{\"page\":\"dashboard\"}}");
            using var reader = new System.IO.StreamReader(pipe, System.Text.Encoding.UTF8, leaveOpen: true);
            _ = reader.ReadLine();
        }
        catch
        {
            // Ignore if the running instance is shutting down or pipe is unavailable.
        }
    }
}
