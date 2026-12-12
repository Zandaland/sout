using System;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Sout.App.Windows;
using Sout.Core.App;
using Sout.Core.MagicFormat;

namespace Sout.App.Views;

public partial class MagicFormatView : UserControl
{
    private readonly AppState _state;
    private readonly Action _stateChangedHandler;
    private readonly DispatcherTimer _autoSaveTimer;
    private bool _loading;
    private bool _subscribed;

    public MagicFormatView(AppState state)
    {
        InitializeComponent();
        _state = state;
        _stateChangedHandler = () => Dispatcher.BeginInvoke(RefreshLocalGemmaStatus);

        _autoSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _autoSaveTimer.Tick += (_, _) =>
        {
            _autoSaveTimer.Stop();
            PersistAllFields(showSavedStatus: true);
        };

        Loaded += (_, _) =>
        {
            if (!_subscribed)
            {
                _state.StateChanged += _stateChangedHandler;
                _subscribed = true;
            }
            LoadFieldsFromState();
        };

        Unloaded += (_, _) =>
        {
            if (_autoSaveTimer.IsEnabled)
            {
                _autoSaveTimer.Stop();
                PersistAllFields(showSavedStatus: false);
            }
            if (_subscribed)
            {
                _state.StateChanged -= _stateChangedHandler;
                _subscribed = false;
            }
        };
    }

    public void LoadFieldsFromState()
    {
        _loading = true;
        var s = _state.LlmSettings;
        EnableMagicFormatCheck.IsChecked = s.Enabled;
        LearnFromEditsCheck.IsChecked = s.LearnFromEditsEnabled;

        ProviderCombo.SelectedIndex = s.Provider switch
        {
            MagicFormatProvider.LocalGemma => 1,
            MagicFormatProvider.OpenAiCompatible => 2,
            _ => 0
        };

        ModelPresetCombo.SelectedIndex = s.ModelPreset switch
        {
            LlmModelPreset.Gpt41Mini => 1,
            LlmModelPreset.Custom => 2,
            _ => 0
        };

        EndpointBox.Text = s.EndpointUrl;
        CustomModelBox.Text = s.CustomModelId;
        SystemPromptBox.Text = s.ApiSystemPrompt;
        VocabularyBox.Text = s.KeywordsRaw;

        var existingKey = _state.Vault.GetSecret(LlmSettings.ApiKeyVaultKey);
        if (!string.IsNullOrEmpty(existingKey) && string.IsNullOrEmpty(ApiKeyBox.Password))
        {
            ApiKeyBox.Password = existingKey;
        }

        SelectKeepAlive(s.LocalKeepAliveSeconds);
        UpdateProviderPanels();
        RefreshLocalGemmaStatus();
        RenderAppPrompts();
        RenderSnippets();
        RenderPronunciations();
        AutoSaveStatusText.Text = "";
        _loading = false;
    }

    private void UpdateProviderPanels()
    {
        int idx = ProviderCombo.SelectedIndex;
        LocalGemmaPanel.Visibility = idx is 0 or 1 ? Visibility.Visible : Visibility.Collapsed;
        ApiConfigPanel.Visibility = idx is 0 or 2 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshLocalGemmaStatus()
    {
        var s = _state.LlmSettings;
        bool hasModel = _state.LocalLlmModels.IsInstalled;
        bool hasServer = LlamaServerHost.FindLlamaServerBinary(s.CustomLlamaServerPath) is not null;
        if (_state.LocalGemmaDownloadFraction is double frac)
        {
            LocalGemmaStatusText.Text = $"Downloading Gemma 4 E2B… {frac * 100:0}%";
            DownloadGemmaBtn.IsEnabled = false;
        }
        else if (hasModel)
        {
            LocalGemmaStatusText.Text = hasServer
                ? "Installed and ready (llama-server.exe detected)."
                : "Model downloaded. Place llama-server.exe in the app folder or PATH to run locally.";
            DownloadGemmaBtn.Content = "Installed";
            DownloadGemmaBtn.IsEnabled = false;
        }
        else
        {
            LocalGemmaStatusText.Text = "Not downloaded. Runs offline with llama-server.exe.";
            DownloadGemmaBtn.Content = "Download Gemma 4 E2B (~3.2 GB)";
            DownloadGemmaBtn.IsEnabled = true;
        }
    }

    private void RenderAppPrompts()
    {
        AppPromptsListPanel.Children.Clear();
        var list = _state.LlmSettings.AppPrompts.ToList();
        if (list.Count == 0)
        {
            var empty = new TextBlock
            {
                Text = "No per-app rules yet. Click a preset above or add your own.",
                FontSize = 12,
                Margin = new Thickness(2, 6, 0, 2)
            };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            AppPromptsListPanel.Children.Add(empty);
            return;
        }

        foreach (var binding in list)
        {
            var row = new DockPanel { Margin = new Thickness(0, 4, 0, 4) };
            var del = new Button
            {
                Content = "Remove",
                Style = (Style)FindResource("SecondaryButton"),
                Padding = new Thickness(8, 3, 8, 3),
                FontSize = 11.5
            };
            DockPanel.SetDock(del, Dock.Right);
            del.Click += (_, _) =>
            {
                _state.LlmSettings.AppPrompts.RemoveAll(p => p.Id == binding.Id);
                _state.SaveLlmSettings();
                RenderAppPrompts();
            };
            row.Children.Add(del);
            row.Children.Add(new TextBlock
            {
                Text = $"{binding.ProcessName}: {binding.Prompt}",
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 0, 10, 0)
            });
            AppPromptsListPanel.Children.Add(row);
        }
    }

    private void RenderSnippets()
    {
        SnippetsListPanel.Children.Clear();
        var list = _state.LlmSettings.VoiceSnippets.ToList();
        if (list.Count == 0)
        {
            var empty = new TextBlock
            {
                Text = "No voice snippets yet. Add a trigger phrase above to expand it instantly offline.",
                FontSize = 12,
                Margin = new Thickness(2, 6, 0, 2)
            };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            SnippetsListPanel.Children.Add(empty);
            return;
        }

        foreach (var snippet in list)
        {
            var row = new DockPanel { Margin = new Thickness(0, 4, 0, 4) };
            var del = new Button
            {
                Content = "Remove",
                Style = (Style)FindResource("SecondaryButton"),
                Padding = new Thickness(8, 3, 8, 3),
                FontSize = 11.5
            };
            DockPanel.SetDock(del, Dock.Right);
            del.Click += (_, _) =>
            {
                _state.LlmSettings.VoiceSnippets.RemoveAll(s => s.Id == snippet.Id);
                _state.SaveLlmSettings();
                RenderSnippets();
            };
            row.Children.Add(del);
            row.Children.Add(new TextBlock
            {
                Text = $"\"{snippet.Trigger}\"  →  {snippet.Expansion}",
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 0, 10, 0)
            });
            SnippetsListPanel.Children.Add(row);
        }
    }

    private void RenderPronunciations()
    {
        PronunciationListPanel.Children.Clear();
        var list = _state.LlmSettings.PronunciationDictionary.ToList();
        if (list.Count == 0)
        {
            var empty = new TextBlock
            {
                Text = "No pronunciation rules yet.",
                FontSize = 12,
                Margin = new Thickness(2, 6, 0, 2)
            };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            PronunciationListPanel.Children.Add(empty);
            return;
        }

        foreach (var entry in list)
        {
            var row = new DockPanel { Margin = new Thickness(0, 4, 0, 4) };
            var del = new Button
            {
                Content = "Remove",
                Style = (Style)FindResource("SecondaryButton"),
                Padding = new Thickness(8, 3, 8, 3),
                FontSize = 11.5
            };
            DockPanel.SetDock(del, Dock.Right);
            del.Click += (_, _) =>
            {
                _state.LlmSettings.PronunciationDictionary.RemoveAll(p => p.Id == entry.Id);
                _state.SaveLlmSettings();
                RenderPronunciations();
            };
            row.Children.Add(del);
            row.Children.Add(new TextBlock
            {
                Text = $"{entry.SoundsLikeRaw}  →  {entry.Term}",
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 0, 10, 0)
            });
            PronunciationListPanel.Children.Add(row);
        }
    }

    private void AddSnippetBtn_Click(object sender, RoutedEventArgs e)
    {
        var trigger = NewSnippetTriggerBox.Text.Trim();
        var expansion = NewSnippetExpansionBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(trigger) || string.IsNullOrWhiteSpace(expansion)) return;

        _state.LlmSettings.VoiceSnippets.RemoveAll(s => s.Trigger.Equals(trigger, StringComparison.OrdinalIgnoreCase));
        _state.LlmSettings.VoiceSnippets.Add(new VoiceSnippet { Trigger = trigger, Expansion = expansion });
        _state.SaveLlmSettings();
        NewSnippetTriggerBox.Text = "";
        NewSnippetExpansionBox.Text = "";
        RenderSnippets();
        AutoSaveStatusText.Text = "Saved";
    }

    private void AddPronunciationBtn_Click(object sender, RoutedEventArgs e)
    {
        var term = NewPronTermBox.Text.Trim();
        var aliases = NewPronAliasesBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(term) || string.IsNullOrWhiteSpace(aliases)) return;

        _state.LlmSettings.PronunciationDictionary.RemoveAll(p => p.Term.Equals(term, StringComparison.OrdinalIgnoreCase));
        _state.LlmSettings.PronunciationDictionary.Add(new PronunciationEntry { Term = term, SoundsLikeRaw = aliases });
        _state.SaveLlmSettings();
        NewPronTermBox.Text = "";
        NewPronAliasesBox.Text = "";
        RenderPronunciations();
        AutoSaveStatusText.Text = "Saved";
    }

    private void PersistAllFields(bool showSavedStatus = true)
    {
        var s = _state.LlmSettings;
        s.Enabled = EnableMagicFormatCheck.IsChecked == true;
        s.LearnFromEditsEnabled = LearnFromEditsCheck.IsChecked == true;
        s.Provider = ProviderCombo.SelectedIndex switch
        {
            1 => MagicFormatProvider.LocalGemma,
            2 => MagicFormatProvider.OpenAiCompatible,
            _ => MagicFormatProvider.Automatic
        };
        s.ModelPreset = ModelPresetCombo.SelectedIndex switch
        {
            1 => LlmModelPreset.Gpt41Mini,
            2 => LlmModelPreset.Custom,
            _ => LlmModelPreset.Gemini25Flash
        };
        s.EndpointUrl = EndpointBox.Text.Trim();
        s.CustomModelId = CustomModelBox.Text.Trim();
        s.ApiSystemPrompt = SystemPromptBox.Text;
        s.KeywordsRaw = VocabularyBox.Text;
        if (KeepAliveCombo.SelectedItem is ComboBoxItem keepAlive &&
            int.TryParse(keepAlive.Tag?.ToString(), out var keepAliveSeconds))
        {
            s.LocalKeepAliveSeconds = keepAliveSeconds;
        }

        _state.Vault.SetSecret(LlmSettings.ApiKeyVaultKey, ApiKeyBox.Password);
        _state.SaveLlmSettings();
        if (showSavedStatus)
            AutoSaveStatusText.Text = "Saved";
    }

    private void ScheduleAutoSave()
    {
        if (_loading) return;
        AutoSaveStatusText.Text = "Saving…";
        _autoSaveTimer.Stop();
        _autoSaveTimer.Start();
    }

    private void AutoSaveField_Changed(object sender, TextChangedEventArgs e) => ScheduleAutoSave();

    private void ApiKeyBox_PasswordChanged(object sender, RoutedEventArgs e) => ScheduleAutoSave();

    private void AutoSaveField_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _autoSaveTimer.Stop();
        PersistAllFields(showSavedStatus: true);
    }

    private void SettingsChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        PersistAllFields(showSavedStatus: true);
    }

    private void ProviderCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        UpdateProviderPanels();
        PersistAllFields(showSavedStatus: true);
    }

    private void ModelPresetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        PersistAllFields(showSavedStatus: true);
    }

    private void KeepAliveCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        PersistAllFields(showSavedStatus: true);
    }

    private void SelectKeepAlive(int seconds)
    {
        foreach (var item in KeepAliveCombo.Items.OfType<ComboBoxItem>())
        {
            if (item.Tag?.ToString() == seconds.ToString())
            {
                KeepAliveCombo.SelectedItem = item;
                return;
            }
        }

        // Preserve a value set elsewhere (config file / CLI) by showing it explicitly.
        var custom = new ComboBoxItem
        {
            Content = seconds <= 0 ? "Keep running until Sout closes" : $"Shut down after {seconds / 60.0:0.#} minutes",
            Tag = seconds.ToString()
        };
        KeepAliveCombo.Items.Add(custom);
        KeepAliveCombo.SelectedItem = custom;
    }

    private void ResetPromptBtn_Click(object sender, RoutedEventArgs e)
    {
        SystemPromptBox.Text = LlmSettings.DefaultApiSystemPrompt;
        _autoSaveTimer.Stop();
        PersistAllFields(showSavedStatus: true);
        if (Window.GetWindow(this) is MainWindow mw)
            mw.ShowToast("System prompt reset to default.");
    }

    private async void RunTestBtn_Click(object sender, RoutedEventArgs e)
    {
        _autoSaveTimer.Stop();
        PersistAllFields(showSavedStatus: true);
        var sample = TestInputBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(sample)) return;

        RunTestBtn.IsEnabled = false;
        RunTestBtn.Content = "Testing…";
        TestDiffCard.Visibility = Visibility.Visible;
        TestLatencyBadge.Visibility = Visibility.Collapsed;
        TestBeforeText.Text = sample;
        TestAfterLabel.Text = $"TESTING ({_state.LlmSettings.ResolvedApiModelId})…";
        TestAfterLabel.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        TestAfterText.Text = "Waiting for response…";

        var sw = Stopwatch.StartNew();
        try
        {
            if (VoiceSnippetMatcher.TryExpand(sample, _state.LlmSettings.VoiceSnippets, out var snippetOut))
            {
                sw.Stop();
                ShowTestOutcome("AFTER (SNIPPET · INSTANT)", snippetOut, "SuccessBrush", sw.ElapsedMilliseconds);
                return;
            }

            var preprocessed = PronunciationReplacer.Apply(sample, _state.LlmSettings.PronunciationDictionary);
            var testSettings = new LlmSettings
            {
                Enabled = true,
                Provider = _state.LlmSettings.Provider,
                EndpointUrl = _state.LlmSettings.EndpointUrl,
                ModelPreset = _state.LlmSettings.ModelPreset,
                CustomModelId = _state.LlmSettings.CustomModelId,
                TimeoutSeconds = Math.Max(_state.LlmSettings.TimeoutSeconds, 15.0),
                ApiSystemPrompt = _state.LlmSettings.ApiSystemPrompt,
                LocalGemmaPrompt = _state.LlmSettings.LocalGemmaPrompt,
                KeywordsRaw = _state.LlmSettings.KeywordsRaw,
                AutoLearnedKeywordsRaw = _state.LlmSettings.AutoLearnedKeywordsRaw,
                PronunciationDictionary = _state.LlmSettings.PronunciationDictionary,
                CustomLlamaServerPath = _state.LlmSettings.CustomLlamaServerPath
            };

            var outcome = await _state.MagicFormat.PolishAsync(preprocessed, testSettings);
            var finalOutput = PronunciationReplacer.Apply(outcome.Text, _state.LlmSettings.PronunciationDictionary);
            finalOutput = VoiceSnippetMatcher.ApplyInline(finalOutput, _state.LlmSettings.VoiceSnippets);
            sw.Stop();

            if (outcome.WasPolished)
            {
                ShowTestOutcome("AFTER (AI POLISH)", finalOutput, "SuccessBrush", sw.ElapsedMilliseconds);
            }
            else if (!string.Equals(finalOutput, sample, StringComparison.Ordinal))
            {
                ShowTestOutcome("AFTER (OFFLINE RULES)", finalOutput, "SuccessBrush", sw.ElapsedMilliseconds);
            }
            else
            {
                ShowTestOutcome("FALLBACK", outcome.FallbackReason ?? "Not configured or unchanged.", "DangerBrush", sw.ElapsedMilliseconds);
            }
        }
        catch (Exception ex)
        {
            sw.Stop();
            ShowTestOutcome("ERROR", ex.Message, "DangerBrush", sw.ElapsedMilliseconds);
        }
        finally
        {
            RunTestBtn.Content = "Run test";
            RunTestBtn.IsEnabled = true;
        }
    }

    private void ShowTestOutcome(string label, string output, string brushKey, long elapsedMs)
    {
        TestAfterLabel.Text = label;
        TestAfterLabel.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
        TestAfterText.Text = output;
        TestLatencyText.Text = $"{elapsedMs} ms";
        TestLatencyBadge.Visibility = Visibility.Visible;
    }

    private void AddPresetProfile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string key }) return;
        var (display, procs, prompt) = key switch
        {
            "chat" => ("Chat", "slack, discord, ms-teams, WhatsApp", "Keep it casual, concise, and natural for team chat. Skip trailing periods on short one-sentence messages."),
            "email" => ("Email", "outlook, olk, thunderbird, HxMail", "Format as a crisp, polite, well-structured email with clear paragraphs and proper punctuation."),
            "code" => ("Code / IDE", "Code, Cursor, devenv, rider64, WindowsTerminal", "Preserve technical terminology, identifiers (camelCase, snake_case), CLI commands, and file paths accurately."),
            "docs" => ("Docs", "Notion, Obsidian, WINWORD", "Format into clean, readable prose with bullet points or headings when the speaker enumerates items."),
            _ => ("", "", "")
        };
        if (string.IsNullOrEmpty(procs)) return;

        _state.LlmSettings.AppPrompts.RemoveAll(a => a.AppDisplayName.Equals(display, StringComparison.OrdinalIgnoreCase));
        _state.LlmSettings.AppPrompts.Add(new AppPromptBinding
        {
            ProcessName = procs,
            AppDisplayName = display,
            Prompt = prompt
        });
        _state.SaveLlmSettings();
        RenderAppPrompts();
        AutoSaveStatusText.Text = "Saved";
    }

    private void AddAppPromptBtn_Click(object sender, RoutedEventArgs e)
    {
        var proc = NewAppProcBox.Text.Trim();
        var prompt = NewAppPromptBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(proc) || string.IsNullOrWhiteSpace(prompt)) return;

        _state.LlmSettings.AppPrompts.RemoveAll(a => a.ProcessName.Equals(proc, StringComparison.OrdinalIgnoreCase));
        _state.LlmSettings.AppPrompts.Add(new AppPromptBinding
        {
            ProcessName = proc,
            AppDisplayName = proc,
            Prompt = prompt
        });
        NewAppProcBox.Text = "";
        NewAppPromptBox.Text = "";
        PersistAllFields(showSavedStatus: true);
        RenderAppPrompts();
    }

    private async void DownloadGemmaBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await _state.DownloadLocalGemmaAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Download failed: {ex.Message}", "Local Gemma", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
