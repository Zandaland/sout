using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Sout.App.Services;
using Sout.App.Windows;
using Sout.Core.App;
using Sout.Core.Dictation;
using Sout.Core.Settings;

namespace Sout.App.Views;

public partial class SettingsView : UserControl
{
    private readonly AppState _state;
    private bool _loading;
    private string? _capturingTarget;
    private int _pendingModifierVk;
    private HotkeyModifiers _pendingModifiers;

    public SettingsView(AppState state)
    {
        InitializeComponent();
        _state = state;
        Loaded += (_, _) => Refresh();
        PreviewKeyDown += OnCapturePreviewKeyDown;
        PreviewKeyUp += OnCapturePreviewKeyUp;
    }

    public void Refresh()
    {
        _loading = true;
        var g = _state.GeneralSettings;

        StyleKeycap(DictationKeyBtn, _capturingTarget == "dictation",
            _capturingTarget == "dictation" ? "Press any key…" : g.Hotkeys.Dictation.DisplayString);
        StyleKeycap(ToggleDictationKeyBtn, _capturingTarget == "toggle",
            _capturingTarget == "toggle" ? "Press key…" : (g.Hotkeys.ToggleDictation?.DisplayString ?? "Off"));
        StyleKeycap(PasteLastKeyBtn, _capturingTarget == "paste",
            _capturingTarget == "paste" ? "Press combo…" : g.Hotkeys.PasteLastTranscript.DisplayString);
        StyleKeycap(EditModeKeyBtn, _capturingTarget == "edit",
            _capturingTarget == "edit" ? "Press key…" : (g.Hotkeys.EditMode?.DisplayString ?? "Off"));

        AutoSubmitCheck.IsChecked = g.AutoSubmitEnabled;
        TrailingSpaceCheck.IsChecked = g.AppendTrailingSpace;
        PreRollCheck.IsChecked = g.EnableAudioPreRoll;
        LivePreviewCheck.IsChecked = g.LiveTranscriptionPreviewEnabled;
        FollowActiveMonitorCheck.IsChecked = g.FollowActiveMonitor;
        HideIdleCheck.IsChecked = g.HideFloatingIndicatorWhenIdle;
        ClickThroughIdleCheck.IsChecked = g.ClickThroughPillWhenIdle;
        HideFullscreenCheck.IsChecked = g.HidePillInFullscreenApps;
        ShowsMeetingTimeCheck.IsChecked = g.ShowsMeetingTime;
        SoundFeedbackCheck.IsChecked = g.SoundFeedbackEnabled;
        WindowsMicaCheck.IsChecked = g.EnableWindowsMica;
        LaunchAtLoginCheck.IsChecked = _state.LaunchAtLogin.IsEnabled();
        StartMinimizedCheck.IsChecked = g.StartMinimizedToTray;
        MinimizeOnCloseCheck.IsChecked = g.MinimizeToTrayOnClose;
        CliAccessCheck.IsChecked = g.CommandLineAccessEnabled;
        AutoUpdateCheck.IsChecked = g.AutomaticallyChecksForUpdates;
        SelectComboByTag(UpdateChannelCombo, g.UpdateChannel.ToString(), fallbackIndex: 0);
        var ms = _state.MeetingSettings;
        RefreshMeetingTranscriptModelCombo(ms.TranscriptModelId);
        SelectComboByTag(MeetingSummaryModelCombo, ms.SummaryModel.ToString(), fallbackIndex: 0);
        MeetingSummaryModelBox.Text = ms.ApiSummaryModelId ?? "";
        SelectComboByTag(MeetingRetentionCombo, ms.AudioRetention.ToString(), fallbackIndex: 1);
        UpdateRepoBox.Text = g.UpdateRepoSlug ?? "";
        RenderUpdateStatus();

        ThemeSystemRadio.IsChecked = g.Appearance == AppAppearance.System;
        ThemeLightRadio.IsChecked = g.Appearance == AppAppearance.Light;
        ThemeDarkRadio.IsChecked = g.Appearance == AppAppearance.Dark;

        InsertDirectRadio.IsChecked = g.InsertionMode == TextInsertionMode.DirectUnicodeTyping;
        InsertClipboardRadio.IsChecked = g.InsertionMode != TextInsertionMode.DirectUnicodeTyping;

        ClipboardDelayCombo.SelectedIndex = g.ClipboardRestoreDelayMs switch
        {
            <= 0 => 0,
            <= 300 => 1,
            <= 600 => 2,
            _ => 3
        };

        HighlightPillPosition(g.PillPosition);

        VadLowRadio.IsChecked = g.VadSensitivity == VadSensitivity.Low;
        VadBalancedRadio.IsChecked = g.VadSensitivity == VadSensitivity.Balanced;
        VadHighRadio.IsChecked = g.VadSensitivity == VadSensitivity.High;

        UnloadModelCombo.SelectedIndex = g.ModelUnloadTimeout switch
        {
            ModelUnloadTimeout.Immediately => 1,
            ModelUnloadTimeout.After2Minutes => 2,
            ModelUnloadTimeout.After5Minutes => 3,
            ModelUnloadTimeout.After15Minutes => 4,
            ModelUnloadTimeout.After1Hour => 5,
            _ => 0
        };

        AutoDuckCombo.SelectedIndex = !g.AutoDuckSystemAudio ? 0 : g.AutoDuckVolumePercent switch
        {
            <= 0 => 1,
            <= 20 => 2,
            <= 35 => 3,
            _ => 4
        };

        SelectComboByTag(DictationLanguageCombo, g.ActiveDictationLanguage ?? "auto", fallbackIndex: 0);
        SelectComboByTag(TranslateToCombo, g.TranslateToLanguage ?? "", fallbackIndex: 0);

        HighlightAccentSwatch(g.AccentColor);

        var privacy = g.Privacy;
        RedactCloudCheck.IsChecked = privacy.RedactBeforeCloud;
        RedactHistoryCheck.IsChecked = privacy.RedactInHistory;
        RedactCardCheck.IsChecked = privacy.RedactCardNumbers;
        RedactEmailCheck.IsChecked = privacy.RedactEmailAddresses;
        RedactPhoneCheck.IsChecked = privacy.RedactPhoneNumbers;
        PrivateWindowCheck.IsChecked = privacy.IncognitoInPrivateWindows;
        RefreshIncognitoList();

        VersionFooterText.Text = $"Sout for Windows v{AppState.AppVersion} · Local-first speech dictation";
        _loading = false;
    }

    private static void StyleKeycap(Button btn, bool capturing, string label)
    {
        btn.Content = label;
        if (capturing)
        {
            btn.SetResourceReference(Control.BackgroundProperty, "AccentSoftBrush");
            btn.SetResourceReference(Control.BorderBrushProperty, "AccentBrush");
            btn.SetResourceReference(Control.ForegroundProperty, "AccentBrush");
        }
        else
        {
            btn.SetResourceReference(Control.BackgroundProperty, "AppBackgroundBrush");
            btn.SetResourceReference(Control.BorderBrushProperty, "BorderSubtleBrush");
            btn.SetResourceReference(Control.ForegroundProperty, "TextPrimaryBrush");
        }
    }

    private void HighlightPillPosition(FloatingPillPosition pos)
    {
        static void StyleAnchor(Button btn, bool selected)
        {
            if (selected)
            {
                btn.SetResourceReference(Control.BackgroundProperty, "AccentBrush");
                btn.SetResourceReference(Control.BorderBrushProperty, "AccentBrush");
            }
            else
            {
                btn.SetResourceReference(Control.BackgroundProperty, "CardHoverBrush");
                btn.SetResourceReference(Control.BorderBrushProperty, "BorderSubtleBrush");
            }
        }

        StyleAnchor(PillPosTopCenterBtn, pos == FloatingPillPosition.TopCenter);
        StyleAnchor(PillPosTopRightBtn, pos == FloatingPillPosition.TopRight);
        StyleAnchor(PillPosBottomCenterBtn, pos == FloatingPillPosition.BottomCenter);
        StyleAnchor(PillPosBottomRightBtn, pos == FloatingPillPosition.BottomRight);

        PillPositionCaption.Text = pos switch
        {
            FloatingPillPosition.TopCenter => "Top center",
            FloatingPillPosition.TopRight => "Top right",
            FloatingPillPosition.BottomRight => "Bottom right",
            _ => "Bottom center"
        };
    }

    private void HighlightAccentSwatch(AppAccentColor active)
    {
        static void StyleSwatch(Button btn, bool isActive)
        {
            if (isActive)
                btn.SetResourceReference(Control.BorderBrushProperty, "TextPrimaryBrush");
            else
                btn.BorderBrush = Brushes.Transparent;
        }

        StyleSwatch(SwatchTeal, active == AppAccentColor.Teal);
        StyleSwatch(SwatchVermilion, active == AppAccentColor.Vermilion);
        StyleSwatch(SwatchCobalt, active == AppAccentColor.Cobalt);
        StyleSwatch(SwatchForest, active == AppAccentColor.Forest);
        StyleSwatch(SwatchOchre, active == AppAccentColor.Ochre);
        StyleSwatch(SwatchGraphite, active == AppAccentColor.Graphite);
    }

    private void Toast(string message)
    {
        if (Window.GetWindow(this) is MainWindow mw) mw.ShowToast(message);
    }

    private void ToggleChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var g = _state.GeneralSettings;
        g.AutoSubmitEnabled = AutoSubmitCheck.IsChecked == true;
        g.AppendTrailingSpace = TrailingSpaceCheck.IsChecked == true;
        g.EnableAudioPreRoll = PreRollCheck.IsChecked == true;
        g.LiveTranscriptionPreviewEnabled = LivePreviewCheck.IsChecked == true;
        g.FollowActiveMonitor = FollowActiveMonitorCheck.IsChecked == true;
        g.HideFloatingIndicatorWhenIdle = HideIdleCheck.IsChecked == true;
        g.ClickThroughPillWhenIdle = ClickThroughIdleCheck.IsChecked == true;
        g.HidePillInFullscreenApps = HideFullscreenCheck.IsChecked == true;
        g.ShowsMeetingTime = ShowsMeetingTimeCheck.IsChecked == true;
        g.SoundFeedbackEnabled = SoundFeedbackCheck.IsChecked == true;
        g.StartMinimizedToTray = StartMinimizedCheck.IsChecked == true;
        g.MinimizeToTrayOnClose = MinimizeOnCloseCheck.IsChecked == true;
        g.CommandLineAccessEnabled = CliAccessCheck.IsChecked == true;
        g.AutomaticallyChecksForUpdates = AutoUpdateCheck.IsChecked == true;
        _state.SaveGeneralSettings();
    }

    private void MicaToggleChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        bool mica = WindowsMicaCheck.IsChecked == true;
        _state.GeneralSettings.EnableWindowsMica = mica;
        _state.SaveGeneralSettings();
        ((App)Application.Current).ApplyTheme(_state.GeneralSettings.Appearance, _state.GeneralSettings.AccentColor, mica);
    }

    private void LaunchAtLoginChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        bool enabled = LaunchAtLoginCheck.IsChecked == true;
        _state.LaunchAtLogin.SetEnabled(enabled);
        _state.GeneralSettings.LaunchAtLogin = enabled;
        _state.SaveGeneralSettings();
    }

    private void ThemeRadio_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var next = ThemeLightRadio.IsChecked == true
            ? AppAppearance.Light
            : ThemeDarkRadio.IsChecked == true
                ? AppAppearance.Dark
                : AppAppearance.System;
        _state.GeneralSettings.Appearance = next;
        _state.SaveGeneralSettings();
        ((App)Application.Current).ApplyTheme(next, _state.GeneralSettings.AccentColor, _state.GeneralSettings.EnableWindowsMica);
    }

    private void AccentSwatch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string tag) return;
        if (!Enum.TryParse<AppAccentColor>(tag, out var accent)) return;
        _state.GeneralSettings.AccentColor = accent;
        _state.SaveGeneralSettings();
        ((App)Application.Current).ApplyTheme(_state.GeneralSettings.Appearance, accent, _state.GeneralSettings.EnableWindowsMica);
        HighlightAccentSwatch(accent);
        Toast($"Accent switched to {accent}.");
    }

    private void InsertionModeRadio_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _state.GeneralSettings.InsertionMode = InsertDirectRadio.IsChecked == true
            ? TextInsertionMode.DirectUnicodeTyping
            : TextInsertionMode.ClipboardPaste;
        _state.SaveGeneralSettings();
    }

    private void ClipboardDelayCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (ClipboardDelayCombo.SelectedItem is ComboBoxItem item && int.TryParse(item.Tag?.ToString(), out int ms))
        {
            _state.GeneralSettings.ClipboardRestoreDelayMs = ms;
            _state.SaveGeneralSettings();
        }
    }

    private void PillPositionBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not Button { Tag: string tag }) return;
        if (!Enum.TryParse<FloatingPillPosition>(tag, out var pos)) return;
        _state.GeneralSettings.PillPosition = pos;
        _state.SaveGeneralSettings();
        HighlightPillPosition(pos);
    }

    private void VadRadio_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _state.GeneralSettings.VadSensitivity = VadLowRadio.IsChecked == true
            ? VadSensitivity.Low
            : VadHighRadio.IsChecked == true
                ? VadSensitivity.High
                : VadSensitivity.Balanced;
        _state.SaveGeneralSettings();
    }

    private void UnloadModelCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        _state.GeneralSettings.ModelUnloadTimeout = UnloadModelCombo.SelectedIndex switch
        {
            1 => ModelUnloadTimeout.Immediately,
            2 => ModelUnloadTimeout.After2Minutes,
            3 => ModelUnloadTimeout.After5Minutes,
            4 => ModelUnloadTimeout.After15Minutes,
            5 => ModelUnloadTimeout.After1Hour,
            _ => ModelUnloadTimeout.Never
        };
        _state.SaveGeneralSettings();
    }

    private void PrivacyToggleChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var p = _state.GeneralSettings.Privacy;
        p.RedactBeforeCloud = RedactCloudCheck.IsChecked == true;
        p.RedactInHistory = RedactHistoryCheck.IsChecked == true;
        p.RedactCardNumbers = RedactCardCheck.IsChecked == true;
        p.RedactEmailAddresses = RedactEmailCheck.IsChecked == true;
        p.RedactPhoneNumbers = RedactPhoneCheck.IsChecked == true;
        p.IncognitoInPrivateWindows = PrivateWindowCheck.IsChecked == true;
        _state.SaveGeneralSettings();
    }

    private void AddIncognitoApp_Click(object sender, RoutedEventArgs e) => AddIncognitoApp();

    private void IncognitoAppBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        AddIncognitoApp();
        e.Handled = true;
    }

    private void AddIncognitoApp()
    {
        var processName = (IncognitoAppBox.Text ?? "").Trim();
        if (processName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            processName = processName[..^4];
        if (processName.Length == 0)
        {
            Toast("Enter a process name first.");
            return;
        }

        var privacy = _state.GeneralSettings.Privacy;
        if (privacy.IsExcludedApp(processName))
        {
            Toast($"{processName} is already incognito.");
            IncognitoAppBox.Clear();
            return;
        }

        privacy.IncognitoApps.Add(new IncognitoAppRule
        {
            ProcessName = processName,
            DisplayName = DescribeProcess(processName)
        });
        _state.SaveGeneralSettings();
        IncognitoAppBox.Clear();
        RefreshIncognitoList();
        Toast($"{processName} will no longer be saved to history.");
    }

    private void RemoveIncognitoApp_Click(object sender, RoutedEventArgs e)
    {
        if (IncognitoAppsList.SelectedItem is not IncognitoAppRule rule)
        {
            Toast("Select an app to remove.");
            return;
        }

        _state.GeneralSettings.Privacy.IncognitoApps.RemoveAll(r => r.Id == rule.Id);
        _state.SaveGeneralSettings();
        RefreshIncognitoList();
        Toast($"{rule.ProcessName} can be saved to history again.");
    }

    private void RefreshIncognitoList()
    {
        IncognitoAppsList.ItemsSource = null;
        IncognitoAppsList.ItemsSource = _state.GeneralSettings.Privacy.IncognitoApps.ToArray();
    }

    private static string DescribeProcess(string processName)
    {
        try
        {
            foreach (var process in Process.GetProcessesByName(processName))
            {
                try
                {
                    var description = process.MainModule?.FileVersionInfo.FileDescription;
                    if (!string.IsNullOrWhiteSpace(description)) return description.Trim();
                }
                catch { }
                finally { process.Dispose(); }
            }
        }
        catch { }
        return processName;
    }

    private static void SelectComboByTag(ComboBox combo, string target, int fallbackIndex)
    {
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item &&
                string.Equals(item.Tag?.ToString() ?? "", target, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = i;
                return;
            }
        }
        combo.SelectedIndex = fallbackIndex;
    }

    private void DictationLanguageCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (DictationLanguageCombo.SelectedItem is ComboBoxItem item)
        {
            _state.SetActiveDictationLanguage(item.Tag?.ToString() ?? "auto");
        }
    }

    private void TranslateToCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (TranslateToCombo.SelectedItem is ComboBoxItem item)
        {
            _state.SetTranslateToLanguage(item.Tag?.ToString() ?? "");
        }
    }

    private void AutoDuckCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (AutoDuckCombo.SelectedItem is ComboBoxItem item && int.TryParse(item.Tag?.ToString(), out int pct))
        {
            if (pct < 0)
            {
                _state.GeneralSettings.AutoDuckSystemAudio = false;
            }
            else
            {
                _state.GeneralSettings.AutoDuckSystemAudio = true;
                _state.GeneralSettings.AutoDuckVolumePercent = pct;
            }
            _state.SaveGeneralSettings();
        }
    }

    private void RenderUpdateStatus()
    {
        var check = _state.LatestUpdateCheck;
        if (check is null)
        {
            UpdateBanner.Visibility = Visibility.Collapsed;
            UpdateStatusText.Text = string.IsNullOrWhiteSpace(_state.GeneralSettings.UpdateRepoSlug)
                ? "Enter a GitHub owner/repo above to enable release checks."
                : $"Current version: v{AppState.AppVersion}";
            return;
        }

        UpdateStatusText.Text = check.StatusMessage;
        if (check.IsUpdateAvailable && check.LatestRelease is not null)
        {
            UpdateBanner.Visibility = Visibility.Visible;
            UpdateBannerText.Text = check.StatusMessage;
        }
        else
        {
            UpdateBanner.Visibility = Visibility.Collapsed;
        }
    }

    private void UpdateChannelCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (UpdateChannelCombo.SelectedItem is ComboBoxItem item &&
            Enum.TryParse<UpdateChannel>(item.Tag?.ToString(), out var channel))
        {
            _state.GeneralSettings.UpdateChannel = channel;
            _state.SaveGeneralSettings();
        }
    }

    private void RefreshMeetingTranscriptModelCombo(string? selectedId)
    {
        MeetingTranscriptModelCombo.Items.Clear();
        MeetingTranscriptModelCombo.Items.Add(new ComboBoxItem { Content = "Same as dictation", Tag = "" });
        foreach (var entry in Sout.Core.SpeechModels.AsrModelCatalog.Entries)
        {
            bool installed = _state.Models.IsInstalled(entry);
            MeetingTranscriptModelCombo.Items.Add(new ComboBoxItem
            {
                Content = installed ? entry.DisplayName : $"{entry.DisplayName} (not downloaded)",
                Tag = entry.Id,
                IsEnabled = installed
            });
        }
        if (!string.IsNullOrWhiteSpace(selectedId))
            SelectComboByTag(MeetingTranscriptModelCombo, selectedId, fallbackIndex: 0);
        else
            MeetingTranscriptModelCombo.SelectedIndex = 0;
    }

    private void MeetingTranscriptModelCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (MeetingTranscriptModelCombo.SelectedItem is ComboBoxItem item)
        {
            var id = item.Tag?.ToString();
            _state.MeetingSettings.TranscriptModelId = string.IsNullOrWhiteSpace(id) ? null : id;
            _state.SaveMeetingSettings();
        }
    }

    private void ClearMeetingTranscriptModel_Click(object sender, RoutedEventArgs e)
    {
        _state.MeetingSettings.TranscriptModelId = null;
        _state.SaveMeetingSettings();
        RefreshMeetingTranscriptModelCombo(null);
    }

    private void MeetingSummaryModelCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (MeetingSummaryModelCombo.SelectedItem is ComboBoxItem item &&
            Enum.TryParse<MeetingSummaryModelChoice>(item.Tag?.ToString(), out var choice))
        {
            _state.MeetingSettings.SummaryModel = choice;
            _state.SaveMeetingSettings();
        }
    }

    private void MeetingSummaryModelBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _state.MeetingSettings.ApiSummaryModelId = MeetingSummaryModelBox.Text.Trim();
        _state.SaveMeetingSettings();
    }

    private void MeetingRetentionCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (MeetingRetentionCombo.SelectedItem is ComboBoxItem item &&
            Enum.TryParse<MeetingAudioRetention>(item.Tag?.ToString(), out var retention))
        {
            _state.MeetingSettings.AudioRetention = retention;
            _state.SaveMeetingSettings();
            // Apply the new window immediately instead of waiting for the next startup.
            _state.SweepMeetingAudioRetention();
        }
    }

    private void UpdateRepoBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _state.GeneralSettings.UpdateRepoSlug = UpdateRepoBox.Text.Trim();
        _state.SaveGeneralSettings();
        RenderUpdateStatus();
    }

    private async void CheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        _state.GeneralSettings.UpdateRepoSlug = UpdateRepoBox.Text.Trim();
        _state.SaveGeneralSettings();
        CheckUpdatesBtn.IsEnabled = false;
        UpdateStatusText.Text = "Checking GitHub Releases…";
        try
        {
            var result = await _state.CheckForUpdatesAsync();
            RenderUpdateStatus();
            Toast(result.StatusMessage);
        }
        finally
        {
            CheckUpdatesBtn.IsEnabled = true;
        }
    }

    private async void DownloadUpdate_Click(object sender, RoutedEventArgs e)
    {
        var release = _state.PendingUpdate ?? _state.LatestUpdateCheck?.LatestRelease;
        if (release is null) return;

        if (!string.IsNullOrWhiteSpace(release.InstallerDownloadUrl))
        {
            DownloadUpdateBtn.IsEnabled = false;
            CheckUpdatesBtn.IsEnabled = false;
            var originalContent = DownloadUpdateBtn.Content;
            DownloadUpdateBtn.Content = "Downloading…";
            try
            {
                var progress = new Progress<double>(p =>
                {
                    DownloadUpdateBtn.Content = $"Downloading {(int)(p * 100)}%";
                    UpdateStatusText.Text = $"Downloading Sout {release.VersionTag} ({(int)(p * 100)}%)…";
                });
                var installResult = await _state.InstallPendingUpdateAsync(progress);
                UpdateStatusText.Text = installResult.Message;
                Toast(installResult.Message);
            }
            catch (Exception ex)
            {
                UpdateStatusText.Text = $"Update failed: {ex.Message}";
                Toast($"Update failed: {ex.Message}");
            }
            finally
            {
                DownloadUpdateBtn.Content = originalContent;
                DownloadUpdateBtn.IsEnabled = true;
                CheckUpdatesBtn.IsEnabled = true;
            }
            return;
        }

        if (string.IsNullOrWhiteSpace(release.ReleaseUrl)) return;
        try
        {
            Process.Start(new ProcessStartInfo(release.ReleaseUrl) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Toast($"Could not open link: {ex.Message}");
        }
    }

    private void ExportDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Export Sout Diagnostics",
            Filter = "ZIP Archive (*.zip)|*.zip",
            FileName = $"Sout-Diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.zip"
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            var zipPath = Sout.Core.Shared.DiagnosticsExporter.ExportZip(_state, dlg.FileName);
            Toast($"Diagnostics exported to {System.IO.Path.GetFileName(zipPath)}.");
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{zipPath}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Toast($"Could not export diagnostics: {ex.Message}");
        }
    }

    private void TestSound_Click(object sender, RoutedEventArgs e)
    {
        _state.Sounds.Play(SoundFeedbackEvent.TranscriptionSucceeded, enabled: true);
    }

    private void CaptureDictationKey_Click(object sender, RoutedEventArgs e) => BeginCapture("dictation");
    private void CaptureToggleDictationKey_Click(object sender, RoutedEventArgs e) => BeginCapture("toggle");
    private void CapturePasteLastKey_Click(object sender, RoutedEventArgs e) => BeginCapture("paste");
    private void CaptureEditModeKey_Click(object sender, RoutedEventArgs e) => BeginCapture("edit");

    private void BeginCapture(string target)
    {
        _capturingTarget = target;
        _pendingModifierVk = 0;
        _pendingModifiers = HotkeyModifiers.None;
        Refresh();
        Focus();
    }

    private void ClearToggleDictationKey_Click(object sender, RoutedEventArgs e)
    {
        _state.GeneralSettings.Hotkeys.TrySetToggleDictation(null, out _);
        _state.SaveGeneralSettings();
        Refresh();
    }

    private void ClearEditModeKey_Click(object sender, RoutedEventArgs e)
    {
        _state.GeneralSettings.Hotkeys.TrySetEditMode(null, out _);
        _state.SaveGeneralSettings();
        Refresh();
    }

    private static bool IsModifierVk(int vk) => vk is
        HotkeyConfiguration.VkLControl or HotkeyConfiguration.VkRControl or
        HotkeyConfiguration.VkLMenu or HotkeyConfiguration.VkRMenu or
        HotkeyConfiguration.VkLShift or HotkeyConfiguration.VkRShift or
        HotkeyConfiguration.VkLWin or HotkeyConfiguration.VkRWin;

    private static HotkeyModifiers ReadActiveModifiers(int excludeVk)
    {
        var mods = HotkeyModifiers.None;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control) && excludeVk is not (HotkeyConfiguration.VkLControl or HotkeyConfiguration.VkRControl)) mods |= HotkeyModifiers.Ctrl;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt) && excludeVk is not (HotkeyConfiguration.VkLMenu or HotkeyConfiguration.VkRMenu)) mods |= HotkeyModifiers.Alt;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) && excludeVk is not (HotkeyConfiguration.VkLShift or HotkeyConfiguration.VkRShift)) mods |= HotkeyModifiers.Shift;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Windows) && excludeVk is not (HotkeyConfiguration.VkLWin or HotkeyConfiguration.VkRWin)) mods |= HotkeyModifiers.Win;
        return mods;
    }

    private void UpdateCapturePreview(string preview)
    {
        var btn = _capturingTarget switch
        {
            "dictation" => DictationKeyBtn,
            "toggle" => ToggleDictationKeyBtn,
            "paste" => PasteLastKeyBtn,
            "edit" => EditModeKeyBtn,
            _ => null
        };
        if (btn is not null) btn.Content = preview;
    }

    private void CommitCapturedShortcut(HotkeyConfiguration cfg)
    {
        var target = _capturingTarget;
        _capturingTarget = null;
        _pendingModifierVk = 0;
        _pendingModifiers = HotkeyModifiers.None;

        string? err = null;
        bool ok = target switch
        {
            "dictation" => _state.GeneralSettings.Hotkeys.TrySetDictation(cfg, out err),
            "toggle" => _state.GeneralSettings.Hotkeys.TrySetToggleDictation(cfg, out err),
            "paste" => _state.GeneralSettings.Hotkeys.TrySetPasteLast(cfg, out err),
            "edit" => _state.GeneralSettings.Hotkeys.TrySetEditMode(cfg, out err),
            _ => false
        };

        if (ok)
        {
            _state.SaveGeneralSettings();
            Toast($"Shortcut updated to {cfg.DisplayString}.");
        }
        else if (!string.IsNullOrEmpty(err))
        {
            MessageBox.Show(err, "Shortcut", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        Refresh();
    }

    private void OnCapturePreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_capturingTarget is null) return;
        e.Handled = true;

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Escape)
        {
            _capturingTarget = null;
            _pendingModifierVk = 0;
            _pendingModifiers = HotkeyModifiers.None;
            Refresh();
            return;
        }

        int vk = KeyInterop.VirtualKeyFromKey(key);
        var mods = ReadActiveModifiers(vk);

        if (IsModifierVk(vk))
        {
            _pendingModifierVk = vk;
            _pendingModifiers = mods;
            var liveLabel = new HotkeyConfiguration(vk, mods).DisplayString;
            UpdateCapturePreview($"{liveLabel} + …");
            return;
        }

        CommitCapturedShortcut(new HotkeyConfiguration(vk, mods));
    }

    private void OnCapturePreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (_capturingTarget is null || _pendingModifierVk == 0) return;
        e.Handled = true;

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        int vk = KeyInterop.VirtualKeyFromKey(key);
        if (vk == _pendingModifierVk)
        {
            CommitCapturedShortcut(new HotkeyConfiguration(_pendingModifierVk, _pendingModifiers));
        }
    }

    private void OpenDataFolder_Click(object sender, RoutedEventArgs e)
    {
        Process.Start(new ProcessStartInfo { FileName = _state.Paths.RootDirectory, UseShellExecute = true });
    }

    private void OpenLogFile_Click(object sender, RoutedEventArgs e)
    {
        if (File.Exists(_state.Paths.LogFilePath))
            Process.Start(new ProcessStartInfo { FileName = _state.Paths.LogFilePath, UseShellExecute = true });
        else
            Process.Start(new ProcessStartInfo { FileName = _state.Paths.LogsDirectory, UseShellExecute = true });
    }

    private void ShowOnboarding_Click(object sender, RoutedEventArgs e)
    {
        var w = new OnboardingWindow(_state, () => { });
        WindowThemeHelper.ShowWithoutFlash(w);
    }
}
