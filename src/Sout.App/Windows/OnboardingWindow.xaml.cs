using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using NAudio.Wave;
using Sout.App.Services;
using Sout.Core.App;
using Sout.Core.Audio;
using Sout.Core.Settings;
using Sout.Core.SpeechModels;

namespace Sout.App.Windows;

public partial class OnboardingWindow : Window
{
    private const int TotalSteps = 6;

    private readonly AppState _state;
    private readonly Action _onFinished;
    private readonly Action _stateChangedHandler;
    private readonly Action<float> _audioLevelHandler;
    private IReadOnlyList<AudioInputDevice> _devices = Array.Empty<AudioInputDevice>();
    private WaveInEvent? _micTestWaveIn;
    private bool _loadingMics;
    private int _step;

    public OnboardingWindow(AppState state, Action onFinished)
    {
        InitializeComponent();
        _state = state;
        _onFinished = onFinished;
        WindowThemeHelper.ApplyWindowChrome(this, ((App)Application.Current).IsDarkTheme, _state.GeneralSettings.EnableWindowsMica);

        _stateChangedHandler = () => Dispatcher.BeginInvoke(RefreshStep);
        _audioLevelHandler = level =>
        {
            if (_step != 3 || _state.Phase != AppPhase.Recording) return;
            Dispatcher.BeginInvoke(() => UpdateMicMeter(level));
        };

        _state.StateChanged += _stateChangedHandler;
        _state.AudioLevelChanged += _audioLevelHandler;

        Closed += (_, _) =>
        {
            StopMicTest();
            _state.StateChanged -= _stateChangedHandler;
            _state.AudioLevelChanged -= _audioLevelHandler;
        };

        BuildLanguageChips();
        PopulateMicrophones();
        RefreshStep();
    }

    private void PopulateMicrophones()
    {
        _loadingMics = true;
        MicSelectorCombo.Items.Clear();
        _devices = _state.AudioDevices.ListInputDevices();
        MicSelectorCombo.Items.Add("System default microphone");
        int selectedIndex = 0;
        for (int i = 0; i < _devices.Count; i++)
        {
            var d = _devices[i];
            MicSelectorCombo.Items.Add(d.Name);
            if (_state.GeneralSettings.PreferredInputDeviceId == d.Id)
                selectedIndex = i + 1;
        }
        MicSelectorCombo.SelectedIndex = selectedIndex;
        _loadingMics = false;
    }

    private void MicSelectorCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingMics) return;
        bool wasTesting = _micTestWaveIn is not null;
        if (wasTesting) StopMicTest();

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

        if (wasTesting) StartMicTest();
    }

    private void MicTestBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_micTestWaveIn is not null)
            StopMicTest();
        else
            StartMicTest();
    }

    private void StartMicTest()
    {
        if (_state.Phase == AppPhase.Recording) return;
        StopMicTest();
        try
        {
            int deviceNumber = 0;
            int idx = MicSelectorCombo.SelectedIndex;
            if (idx > 0 && idx - 1 < _devices.Count)
            {
                var targetName = _devices[idx - 1].Name;
                for (int i = 0; i < WaveInEvent.DeviceCount; i++)
                {
                    if (WaveInEvent.GetCapabilities(i).ProductName.Contains(targetName.Substring(0, Math.Min(targetName.Length, 20)), StringComparison.OrdinalIgnoreCase))
                    {
                        deviceNumber = i;
                        break;
                    }
                }
            }

            var wave = new WaveInEvent
            {
                DeviceNumber = deviceNumber,
                WaveFormat = new WaveFormat(16000, 16, 1),
                BufferMilliseconds = 50
            };
            wave.DataAvailable += (_, args) =>
            {
                double sumSq = 0;
                int samples = args.BytesRecorded / 2;
                for (int i = 0; i < args.BytesRecorded - 1; i += 2)
                {
                    short sample = BitConverter.ToInt16(args.Buffer, i);
                    double norm = sample / 32768.0;
                    sumSq += norm * norm;
                }
                float rms = samples > 0 ? (float)Math.Sqrt(sumSq / samples) : 0f;
                Dispatcher.BeginInvoke(() => UpdateMicMeter(rms));
            };
            wave.StartRecording();
            _micTestWaveIn = wave;
            MicTestBtn.Content = "Stop test";
        }
        catch
        {
            StopMicTest();
        }
    }

    private void StopMicTest()
    {
        if (_micTestWaveIn is not null)
        {
            try
            {
                _micTestWaveIn.StopRecording();
                _micTestWaveIn.Dispose();
            }
            catch { }
            _micTestWaveIn = null;
        }
        MicTestBtn.Content = "Test mic";
        MicMeterFill.Width = 0;
    }

    private void UpdateMicMeter(float rms)
    {
        double maxWidth = Math.Max(120, PracticeCard.ActualWidth - 34);
        double pct = Math.Clamp(rms * 6.5, 0.0, 1.0);
        MicMeterFill.Width = maxWidth * pct;
    }

    private void BuildLanguageChips()
    {
        LanguageChipsPanel.Children.Clear();
        var selected = new HashSet<string>(
            _state.GeneralSettings.PreferredLanguages ?? new List<string> { "en" },
            StringComparer.OrdinalIgnoreCase);
        if (selected.Count == 0) selected.Add("en");

        foreach (var lang in SpeechLanguages.Common)
        {
            bool isSelected = selected.Contains(lang.Code);
            var btn = new Button
            {
                Content = $"{lang.ShortCode} · {lang.Name}",
                Tag = lang.Code,
                Margin = new Thickness(0, 0, 6, 6),
                Padding = new Thickness(10, 5, 10, 5),
                FontSize = 12,
                Cursor = System.Windows.Input.Cursors.Hand,
                Style = (Style)FindResource(isSelected ? "PrimaryButton" : "SecondaryButton")
            };
            btn.Click += (_, _) =>
            {
                var list = _state.GeneralSettings.PreferredLanguages ?? new List<string> { "en" };
                if (list.Any(c => c.Equals(lang.Code, StringComparison.OrdinalIgnoreCase)))
                {
                    if (list.Count > 1)
                        list.RemoveAll(c => c.Equals(lang.Code, StringComparison.OrdinalIgnoreCase));
                }
                else
                {
                    list.Add(lang.Code);
                }
                _state.GeneralSettings.PreferredLanguages = list;
                _state.SaveGeneralSettings();
                BuildLanguageChips();
            };
            LanguageChipsPanel.Children.Add(btn);
        }

        SelectedLanguagesSummary.Text = "Selected: " + string.Join(", ",
            selected.Select(c => SpeechLanguages.GetDisplayName(c)));
    }

    private void BuildRecommendedModels()
    {
        RecommendedModelsPanel.Children.Clear();
        var userLangs = AsrModelCatalog.NormalizeUserLanguages(_state.GeneralSettings.PreferredLanguages);
        var ranked = AsrModelCatalog.RankForLanguages(userLangs, TranscribeCppEngine.IsRuntimeAvailable)
            .Take(3)
            .ToList();

        var activeId = _state.Transcription.LoadedModel?.Id ?? _state.GeneralSettings.SelectedAsrModelId ?? "";
        var dlModelId = _state.ActiveDownload?.ModelId ?? "";
        bool busy = _state.Phase is AppPhase.DownloadingModel or AppPhase.Loading;

        for (int i = 0; i < ranked.Count; i++)
        {
            var model = ranked[i].Model;
            var badge = ranked[i].Badge;
            bool isInstalled = _state.Models.IsInstalled(model);
            bool isActive = isInstalled && model.Id.Equals(activeId, StringComparison.OrdinalIgnoreCase);
            bool isDownloading = _state.Phase == AppPhase.DownloadingModel && dlModelId.Equals(model.Id, StringComparison.OrdinalIgnoreCase);

            var rowBorder = new Border
            {
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 10, 12, 10),
                Margin = new Thickness(0, 0, 0, i == ranked.Count - 1 ? 0 : 8)
            };
            rowBorder.SetResourceReference(Border.BackgroundProperty, "AppBackgroundBrush");
            rowBorder.SetResourceReference(Border.BorderBrushProperty, isActive ? "AccentBrush" : "BorderSubtleBrush");

            var dock = new DockPanel();

            // Right action pill
            UIElement actionControl;
            if (isActive)
            {
                var activeLabel = new TextBlock { Text = "✓ Ready", FontSize = 11.5, FontWeight = FontWeights.SemiBold };
                activeLabel.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
                var pill = new Border
                {
                    Child = activeLabel,
                    CornerRadius = new CornerRadius(6),
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(10, 4, 10, 4),
                    VerticalAlignment = VerticalAlignment.Center
                };
                pill.SetResourceReference(Border.BackgroundProperty, "AccentSoftBrush");
                pill.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
                actionControl = pill;
            }
            else if (isDownloading)
            {
                var stopBtn = new Button
                {
                    Content = "Cancel",
                    Style = (Style)FindResource("DangerButton"),
                    Padding = new Thickness(10, 4, 10, 4),
                    FontSize = 11.5,
                    VerticalAlignment = VerticalAlignment.Center
                };
                stopBtn.Click += (_, _) => _state.CancelModelDownload();
                actionControl = stopBtn;
            }
            else if (isInstalled)
            {
                var useBtn = new Button
                {
                    Content = "Use",
                    Style = (Style)FindResource("SecondaryButton"),
                    Padding = new Thickness(12, 4, 12, 4),
                    FontSize = 11.5,
                    VerticalAlignment = VerticalAlignment.Center,
                    IsEnabled = !busy
                };
                var id = model.Id;
                useBtn.Click += async (_, _) => await _state.SelectModelAsync(id);
                actionControl = useBtn;
            }
            else
            {
                var dlBtn = new Button
                {
                    Content = $"↓ {model.FormattedSize}",
                    Style = (Style)FindResource(i == 0 ? "PrimaryButton" : "SecondaryButton"),
                    Padding = new Thickness(11, 4, 11, 4),
                    FontSize = 11.5,
                    VerticalAlignment = VerticalAlignment.Center,
                    IsEnabled = !busy
                };
                var id = model.Id;
                dlBtn.Click += async (_, _) => await _state.DownloadAndSelectModelAsync(id);
                actionControl = dlBtn;
            }

            DockPanel.SetDock(actionControl, Dock.Right);
            dock.Children.Add(actionControl);

            // Left info stack
            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
            var titleRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            titleRow.Children.Add(new TextBlock
            {
                Text = model.DisplayName,
                FontSize = 13.5,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            });
            if (!string.IsNullOrWhiteSpace(badge))
            {
                var bText = new TextBlock { Text = badge, FontSize = 10.5 };
                bText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
                var bPill = new Border
                {
                    Child = bText,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(9),
                    Padding = new Thickness(7, 1, 7, 1),
                    Margin = new Thickness(8, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                bPill.SetResourceReference(Border.BorderBrushProperty, "BorderSubtleBrush");
                titleRow.Children.Add(bPill);
            }
            info.Children.Add(titleRow);

            var desc = new TextBlock
            {
                Text = model.Summary,
                FontSize = 11.5,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 2, 0, 0)
            };
            desc.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            info.Children.Add(desc);

            dock.Children.Add(info);
            rowBorder.Child = dock;
            RecommendedModelsPanel.Children.Add(rowBorder);
        }
    }

    private bool HasAnyInstalledModel() =>
        AsrModelCatalog.Entries.Any(_state.Models.IsInstalled);

    private void RebuildStepperDots()
    {
        StepperDotsPanel.Children.Clear();
        for (int i = 0; i < TotalSteps; i++)
        {
            bool active = i == _step;
            bool done = i < _step;
            var dot = new Border
            {
                Width = active ? 20 : 7,
                Height = 7,
                CornerRadius = new CornerRadius(3.5),
                Margin = new Thickness(i == 0 ? 0 : 5, 0, 0, 0),
                Opacity = done ? 0.65 : 1.0
            };
            dot.SetResourceReference(Border.BackgroundProperty, (active || done) ? "AccentBrush" : "BorderSubtleBrush");
            StepperDotsPanel.Children.Add(dot);
        }
    }

    private void RefreshStep()
    {
        if (_step != 3 && _micTestWaveIn is not null)
            StopMicTest();

        StepIndicatorText.Text = $"{_step + 1} / {TotalSteps}";
        RebuildStepperDots();

        BackBtn.Visibility = _step > 0 ? Visibility.Visible : Visibility.Collapsed;
        WelcomeCardsPanel.Visibility = _step == 0 ? Visibility.Visible : Visibility.Collapsed;
        LanguagePickerCard.Visibility = _step == 1 ? Visibility.Visible : Visibility.Collapsed;
        ModelPickerCard.Visibility = _step == 2 ? Visibility.Visible : Visibility.Collapsed;
        PracticeCard.Visibility = _step == 3 ? Visibility.Visible : Visibility.Collapsed;
        ShortcutsCardsPanel.Visibility = _step == 4 ? Visibility.Visible : Visibility.Collapsed;
        FeaturesCardsPanel.Visibility = _step == 5 ? Visibility.Visible : Visibility.Collapsed;

        switch (_step)
        {
            case 0:
                StepTitle.Text = "Welcome to Sout";
                WelcomeKey.Text = $"2.  Hold {_state.GeneralSettings.Hotkeys.Dictation.DisplayString} and speak.";
                StepSubtitle.Text = "Private local dictation for Windows. Speech recognition runs entirely on your PC — no cloud, no account, no audio ever leaves your machine.";
                NextBtn.Content = "Continue";
                break;

            case 1:
                StepTitle.Text = "Which languages do you speak?";
                StepSubtitle.Text = "We use your choices to suggest the best downloads for your voice.";
                NextBtn.Content = "Continue";
                break;

            case 2:
                StepTitle.Text = "Set up offline dictation";
                StepSubtitle.Text = "Download one speech model so Sout can understand you. You can switch later in Speech setup.";
                BuildRecommendedModels();
                if (_state.Phase == AppPhase.DownloadingModel && _state.ActiveDownload is { } dl)
                {
                    var dlEntry = AsrModelCatalog.FindById(dl.ModelId);
                    DownloadProgressPanel.Visibility = Visibility.Visible;
                    DownloadStageText.Text = $"{dlEntry?.DisplayName ?? dl.ModelId}: {dl.Stage} ({dl.Fraction * 100:0}%)";
                    OnboardingDownloadProgress.Value = dl.Fraction;
                }
                else
                {
                    DownloadProgressPanel.Visibility = Visibility.Collapsed;
                }
                NextBtn.Content = HasAnyInstalledModel() ? "Continue" : "Download later";
                break;

            case 3:
                StepTitle.Text = "Try your microphone";
                StepSubtitle.Text = $"Try the phrase below using {_state.GeneralSettings.Hotkeys.Dictation.DisplayString} or the button below.";
                if (_state.Phase == AppPhase.Recording && _micTestWaveIn is not null)
                    StopMicTest();

                bool modelAvailable = HasAnyInstalledModel() && _state.Phase is AppPhase.Ready or AppPhase.Recording or AppPhase.Transcribing;
                NoModelPracticeNotice.Visibility = modelAvailable ? Visibility.Collapsed : Visibility.Visible;
                PracticeInputArea.Visibility = modelAvailable ? Visibility.Visible : Visibility.Collapsed;

                PracticeSpeakBtn.IsEnabled = _state.Phase is AppPhase.Ready or AppPhase.Recording;
                PracticeSpeakBtn.Content = _state.Phase == AppPhase.Recording ? "Stop speaking" : "Practice speaking";
                if (!string.IsNullOrWhiteSpace(_state.OnboardingPracticeText))
                {
                    PracticeOutputBox.Text = _state.OnboardingPracticeText;
                }
                NextBtn.Content = "Continue";
                break;

            case 4:
                StepTitle.Text = "Type anywhere on Windows";
                StepSubtitle.Text = "Sout works globally in every Windows app. You can customize any shortcut later in Settings.";
                ShortcutHoldKeyText.Text = _state.GeneralSettings.Hotkeys.Dictation.DisplayString;
                ShortcutHandsFreeText.Text = _state.GeneralSettings.Hotkeys.ToggleDictation?.DisplayString ?? "Double-tap";
                ShortcutPasteKeyText.Text = _state.GeneralSettings.Hotkeys.PasteLastTranscript.DisplayString;
                NextBtn.Content = "Continue";
                break;

            case 5:
                StepTitle.Text = HasAnyInstalledModel() ? "You're all set" : "One step left";
                StepSubtitle.Text = !HasAnyInstalledModel() ? "Open Speech setup to download a speech model before you start dictating." : "Open any app and click where you want to type. You can change your shortcut in Settings.";
                NextBtn.Content = "Open Sout";
                break;
        }
    }

    private void GoToModelPicker_Click(object sender, RoutedEventArgs e)
    {
        _step = 2;
        RefreshStep();
    }

    private void PracticeSpeak_Click(object sender, RoutedEventArgs e)
    {
        if (_micTestWaveIn is not null) StopMicTest();
        _state.ToggleManualDictation(DictationDestination.OnboardingPractice);
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (_step > 0)
        {
            _step--;
            RefreshStep();
        }
    }

    private void Next_Click(object sender, RoutedEventArgs e)
    {
        if (_step < TotalSteps - 1)
        {
            _step++;
            _state.GeneralSettings.OnboardingProgress = _step switch
            {
                3 => OnboardingProgress.SpeakReached,
                4 => OnboardingProgress.TypeAnywhereReached,
                _ => _state.GeneralSettings.OnboardingProgress
            };
            _state.SaveGeneralSettings();
            RefreshStep();
        }
        else
        {
            Finish();
        }
    }

    private void Skip_Click(object sender, RoutedEventArgs e) => Finish();

    private void Finish()
    {
        StopMicTest();
        _state.GeneralSettings.OnboardingProgress = OnboardingProgress.Finished;
        _state.SaveGeneralSettings();
        _onFinished();
        Close();
    }
}
