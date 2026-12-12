using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Sout.App.Services;
using Sout.App.Views;
using Sout.Core.App;
using Sout.Core.Audio;

namespace Sout.App.Windows;

public partial class MainWindow : Window
{
    private readonly AppState _state;
    private readonly Dictionary<string, UserControl> _viewCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer _toastTimer;
    private readonly Action _stateChangedHandler;
    private Action? _toastAction;
    private IReadOnlyList<AudioInputDevice> _devices = Array.Empty<AudioInputDevice>();
    private bool _loadingDevices;
    private string _currentPage = "dashboard";
    private string? _lastSidebarText;
    private string? _lastSidebarBrushKey;
    private bool _lastSidebarDownloading;
    private string? _lastSidebarUpdateState;

    public MainWindow(AppState state)
    {
        InitializeComponent();
        _state = state;
        var app = (App)System.Windows.Application.Current;
        WindowThemeHelper.ApplyWindowChrome(this, app.IsDarkTheme, _state.GeneralSettings.EnableWindowsMica);

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.6) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            _toastAction = null;
            ToastActionBtn.Visibility = Visibility.Collapsed;
            ToastBanner.Visibility = Visibility.Collapsed;
        };

        _stateChangedHandler = () => Dispatcher.BeginInvoke(RefreshSidebar);
        _state.StateChanged += _stateChangedHandler;
        IsVisibleChanged += (_, _) => { if (IsVisible) RefreshSidebar(); };
        Closed += (_, _) =>
        {
            _toastTimer.Stop();
            _state.StateChanged -= _stateChangedHandler;
        };

        // Fill the picker with a sensible label immediately; enumerating audio
        // devices is comparatively slow, so do it after the first frame paints.
        _loadingDevices = true;
        MicSelectorCombo.Items.Add("Windows default");
        MicSelectorCombo.SelectedIndex = 0;

        NavigateTo("dashboard");
        RefreshSidebar();

        Loaded += (_, _) =>
            Dispatcher.BeginInvoke(LoadMicrophones, DispatcherPriority.Background);
    }

    private UserControl ResolveView(string key)
    {
        string cacheKey = key switch
        {
            "meetings" => "meetings",
            "models" or "speechmodel" => "models",
            "magic" => "magic",
            "settings" or "general" => "settings",
            _ => "dashboard"
        };

        if (_viewCache.TryGetValue(cacheKey, out var cached))
            return cached;

        UserControl created = cacheKey switch
        {
            "meetings" => new MeetingsView(_state),
            "models" => new SpeechModelsView(_state),
            "magic" => new MagicFormatView(_state),
            "settings" => new SettingsView(_state),
            _ => new TranscriptsView(_state)
        };
        _viewCache[cacheKey] = created;
        return created;
    }

    public void ShowToast(string message, string? actionLabel = null, Action? onAction = null, double durationSeconds = 2.6)
    {
        ToastText.Text = message;
        _toastAction = onAction;
        if (!string.IsNullOrWhiteSpace(actionLabel) && onAction is not null)
        {
            ToastActionBtn.Content = actionLabel;
            ToastActionBtn.Visibility = Visibility.Visible;
        }
        else
        {
            ToastActionBtn.Visibility = Visibility.Collapsed;
        }
        ToastBanner.Visibility = Visibility.Visible;
        var ease = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut };
        ToastBanner.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
        ToastTranslate.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, new System.Windows.Media.Animation.DoubleAnimation(12, 0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
        _toastTimer.Stop();
        _toastTimer.Interval = TimeSpan.FromSeconds(Math.Max(1.0, durationSeconds));
        _toastTimer.Start();
    }

    private void ToastActionBtn_Click(object sender, RoutedEventArgs e)
    {
        var action = _toastAction;
        _toastAction = null;
        _toastTimer.Stop();
        ToastActionBtn.Visibility = Visibility.Collapsed;
        ToastBanner.Visibility = Visibility.Collapsed;
        action?.Invoke();
    }

    public void NavigateTo(string page)
    {
        var key = page.ToLowerInvariant();
        if (key.StartsWith("settings")) key = "settings";
        if (key == "style") key = "magic";
        _currentPage = key;

        PageHost.Content = ResolveView(key);

        HighlightNav(key);
        if (SystemParameters.ClientAreaAnimation)
            PageHost.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0.5, 1, TimeSpan.FromMilliseconds(150)));
    }

    private void HighlightNav(string active)
    {
        static void StyleNav(Button btn, bool isActive)
        {
            if (isActive)
            {
                btn.SetResourceReference(Control.BackgroundProperty, "NavActiveBrush");
                btn.SetResourceReference(Control.ForegroundProperty, "AccentBrush");
            }
            else
            {
                btn.Background = Brushes.Transparent;
                btn.SetResourceReference(Control.ForegroundProperty, "TextSecondaryBrush");
            }
            btn.FontWeight = isActive ? FontWeights.SemiBold : FontWeights.Medium;
        }

        StyleNav(NavTranscripts, active == "dashboard");
        StyleNav(NavMeetings, active == "meetings");
        StyleNav(NavModels, active is "models" or "speechmodel");
        StyleNav(NavMagic, active == "magic");
        StyleNav(NavSettings, active is "settings" or "general");
    }

    private void RefreshSidebar()
    {
        if (!IsVisible) return;

        RefreshSidebarUpdate();

        ShortcutLabel.Text = _state.GeneralSettings.Hotkeys.Dictation.DisplayString;
        string dlText = _state.ActiveDownload is { } dl
            ? $"Downloading… {dl.Fraction * 100:0}%"
            : "Downloading model…";

        var readyModelName = _state.Transcription.LoadedModel?.DisplayName
            ?? Sout.Core.SpeechModels.AsrModelCatalog.FindById(_state.GeneralSettings.SelectedAsrModelId)?.DisplayName
            ?? "Ready";

        var (text, brushKey) = _state.Phase switch
        {
            AppPhase.Ready when _state.IsModelUnloadedForIdle => ("Ready on demand", "SuccessBrush"),
            AppPhase.Ready => ("Ready to dictate", "SuccessBrush"),
            AppPhase.Recording => ("Listening…", "AccentBrush"),
            AppPhase.Transcribing => ("Transcribing…", "WarningBrush"),
            AppPhase.DownloadingModel => (dlText, "WarningBrush"),
            AppPhase.Loading => ("Getting ready…", "WarningBrush"),
            AppPhase.NeedsModel => ("Setup needed", "WarningBrush"),
            AppPhase.Error => ("Check speech setup", "DangerBrush"),
            _ => ("Idle", "TextMutedBrush")
        };

        bool isDownloading = _state.Phase == AppPhase.DownloadingModel;
        if (text == _lastSidebarText && brushKey == _lastSidebarBrushKey && isDownloading == _lastSidebarDownloading)
            return;

        _lastSidebarText = text;
        _lastSidebarBrushKey = brushKey;
        _lastSidebarDownloading = isDownloading;

        PhaseStatusText.Text = text;
        PhaseStatusText.ToolTip = readyModelName;
        PhaseDot.SetResourceReference(Shape.FillProperty, brushKey);
        SidebarCancelDownloadBtn.Visibility = isDownloading
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    /// <summary>Shows the install-update pill whenever a newer release is known.</summary>
    private void RefreshSidebarUpdate()
    {
        var release = _state.PendingUpdate;
        bool installing = _state.IsInstallingUpdate;
        string state = release is null
            ? "none"
            : installing
                ? $"installing:{(int)(_state.UpdateInstallProgress * 100)}"
                : $"ready:{release.VersionTag}";
        if (state == _lastSidebarUpdateState) return;
        _lastSidebarUpdateState = state;

        if (release is null)
        {
            SidebarUpdateBtn.Visibility = Visibility.Collapsed;
            SidebarUpdateBtn.IsEnabled = true;
            return;
        }

        SidebarUpdateBtn.Visibility = Visibility.Visible;
        SidebarUpdateBtn.IsEnabled = !installing;
        SidebarUpdateText.Text = installing
            ? $"Installing… {(int)(_state.UpdateInstallProgress * 100)}%"
            : $"Get Sout {release.VersionTag}";
        SidebarUpdateBtn.ToolTip = installing
            ? "Downloading the installer…"
            : $"Download and install Sout {release.VersionTag}";
    }

    private async void SidebarUpdate_Click(object sender, RoutedEventArgs e)
    {
        var release = _state.PendingUpdate;
        if (release is null) return;

        if (string.IsNullOrWhiteSpace(release.InstallerDownloadUrl))
        {
            if (!string.IsNullOrWhiteSpace(release.ReleaseUrl))
            {
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(release.ReleaseUrl) { UseShellExecute = true }); }
                catch (Exception ex) { ShowToast($"Could not open the release page: {ex.Message}"); }
            }
            return;
        }

        try
        {
            var result = await _state.InstallPendingUpdateAsync();
            ShowToast(result.Message, durationSeconds: result.Succeeded ? 5 : 8);
        }
        catch (Exception ex)
        {
            ShowToast($"Update failed: {ex.Message}", durationSeconds: 8);
        }
    }

    private void LoadMicrophones()
    {
        _loadingDevices = true;
        _devices = _state.AudioDevices.ListInputDevices();
        MicSelectorCombo.Items.Clear();
        MicSelectorCombo.Items.Add("Windows default");
        int selectedIdx = 0;

        for (int i = 0; i < _devices.Count; i++)
        {
            var d = _devices[i];
            MicSelectorCombo.Items.Add(d.Name);
            if (_state.GeneralSettings.PreferredInputDeviceId == d.Id)
            {
                selectedIdx = i + 1;
            }
        }
        MicSelectorCombo.SelectedIndex = selectedIdx;
        _loadingDevices = false;
    }

    private void MicSelectorCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingDevices) return;
        int idx = MicSelectorCombo.SelectedIndex;
        if (idx <= 0)
        {
            _state.GeneralSettings.PreferredInputDeviceId = null;
            _state.GeneralSettings.PreferredInputDeviceName = null;
        }
        else if (idx - 1 < _devices.Count)
        {
            var dev = _devices[idx - 1];
            _state.GeneralSettings.PreferredInputDeviceId = dev.Id;
            _state.GeneralSettings.PreferredInputDeviceName = dev.Name;
        }
        _state.SaveGeneralSettings();
    }

    private void MicSelectorCombo_DropDownOpened(object? sender, EventArgs e)
    {
        LoadMicrophones();
    }

    private void RefreshMicsBtn_Click(object sender, RoutedEventArgs e)
    {
        LoadMicrophones();
        ShowToast($"Refreshed {_devices.Count} audio input device{(_devices.Count == 1 ? "" : "s")}.");
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control) return;

        string? target = e.Key switch
        {
            Key.D1 or Key.NumPad1 => "dashboard",
            Key.D2 or Key.NumPad2 => "meetings",
            Key.D3 or Key.NumPad3 => "models",
            Key.D4 or Key.NumPad4 => "magic",
            Key.D5 or Key.NumPad5 or Key.OemComma => "settings",
            _ => null
        };

        if (target is not null)
        {
            e.Handled = true;
            NavigateTo(target);
        }
    }

    private void Nav_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tag)
        {
            NavigateTo(tag);
        }
    }

    private void SidebarCancelDownload_Click(object sender, RoutedEventArgs e)
    {
        _state.CancelModelDownload();
        ShowToast("Model download cancelled.");
    }

    private void Window_Closing(object sender, CancelEventArgs e)
    {
        if (_state.GeneralSettings.MinimizeToTrayOnClose)
        {
            e.Cancel = true;
            Hide();
            _ = _state.UnloadModelForTrayAsync();
        }
        else
        {
            ((App)System.Windows.Application.Current).QuitApplication();
        }
    }
}
