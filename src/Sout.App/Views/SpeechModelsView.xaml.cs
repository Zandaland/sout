using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Microsoft.Win32;
using Sout.App.Windows;
using Sout.Core.App;
using Sout.Core.SpeechModels;

namespace Sout.App.Views;

public partial class SpeechModelsView : UserControl
{
    private readonly AppState _state;
    private readonly System.Windows.Threading.DispatcherTimer _debounceTimer;
    private readonly Action _stateChangedHandler;
    private string? _lastSignature;
    private string _searchQuery = "";
    private bool _showAllModels;
    private bool _updatingLangCombo;
    private string? _expandedModelId;

    public SpeechModelsView(AppState state)
    {
        InitializeComponent();
        _state = state;

        _debounceTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(100)
        };
        _debounceTimer.Tick += (_, _) =>
        {
            _debounceTimer.Stop();
            if (IsVisible) Refresh(forceRebuild: false);
        };

        _stateChangedHandler = () => Dispatcher.BeginInvoke(() =>
        {
            if (!IsVisible) return;
            UpdateDownloadBannerOnly();
            UpdateActiveHeroCard();
            if (!_debounceTimer.IsEnabled) _debounceTimer.Start();
        });

        Loaded += (_, _) =>
        {
            _state.StateChanged -= _stateChangedHandler;
            _state.StateChanged += _stateChangedHandler;
            UpdateHardwareBadge();
            Refresh(forceRebuild: true);
        };
        Unloaded += (_, _) =>
        {
            _debounceTimer.Stop();
            _state.StateChanged -= _stateChangedHandler;
        };
    }

    private void UpdateHardwareBadge()
    {
        var hw = HardwareAccelerationDetector.Detect();
        HardwareBadgeText.Text = hw.SummaryBadge;
        HardwareBadgeDot.SetResourceReference(Shape.FillProperty, hw.IsGpuAccelerated ? "SuccessBrush" : "TextMutedBrush");
        HardwareBadge.ToolTip = hw.HasLocalGgufRuntime
            ? $"Detected {hw.AdapterName} ({hw.BackendLabel}). Bundled Sout speech runtime ready."
            : $"Detected {hw.AdapterName} ({hw.BackendLabel}). ONNX runtime ready.";
    }

    private void UpdateDownloadBannerOnly()
    {
        if (_state.ActiveDownload is { } dl)
        {
            DownloadBanner.Visibility = Visibility.Visible;
            var entry = AsrModelCatalog.FindById(dl.ModelId);
            DownloadStatusText.Text = $"{entry?.DisplayName ?? dl.ModelId}: {dl.Stage} ({dl.Fraction * 100:0}%)";
            DownloadProgressBar.Value = dl.Fraction;
        }
        else
        {
            DownloadBanner.Visibility = Visibility.Collapsed;
        }
    }

    private void UpdateActiveHeroCard()
    {
        var loaded = _state.Transcription.LoadedModel;
        var selectedId = loaded?.Id ?? _state.GeneralSettings.SelectedAsrModelId;
        var model = loaded ?? (!string.IsNullOrWhiteSpace(selectedId) ? AsrModelCatalog.FindById(selectedId) : null);
        bool busy = _state.Phase is AppPhase.DownloadingModel or AppPhase.Loading or AppPhase.Recording or AppPhase.Transcribing;

        if (model is null)
        {
            HeroModelNameText.Text = "No speech model selected";
            HeroModelMetaText.Text = "Download or select a model below to start offline dictation.";
            HeroStatusDot.SetResourceReference(Shape.FillProperty, "WarningBrush");
            HeroStreamingPill.Visibility = Visibility.Collapsed;
            HeroRamActionBtn.Visibility = Visibility.Collapsed;
            return;
        }

        HeroModelNameText.Text = model.DisplayName;
        HeroStreamingPill.Visibility = model.SupportsStreaming ? Visibility.Visible : Visibility.Collapsed;

        string ramState;
        if (loaded is not null)
        {
            ramState = "Loaded in RAM";
            HeroStatusDot.SetResourceReference(Shape.FillProperty, "SuccessBrush");
            HeroRamActionBtn.Content = "Free up memory";
            HeroRamActionBtn.Tag = "unload";
            HeroRamActionBtn.Visibility = Visibility.Visible;
            HeroRamActionBtn.IsEnabled = !busy;
        }
        else if (_state.Phase == AppPhase.Loading)
        {
            ramState = "Loading into memory…";
            HeroStatusDot.SetResourceReference(Shape.FillProperty, "WarningBrush");
            HeroRamActionBtn.Visibility = Visibility.Collapsed;
        }
        else if (_state.Models.IsInstalled(model))
        {
            ramState = "Unloaded (reloads automatically when you dictate)";
            HeroStatusDot.SetResourceReference(Shape.FillProperty, "TextMutedBrush");
            HeroRamActionBtn.Content = "Keep ready";
            HeroRamActionBtn.Tag = "load";
            HeroRamActionBtn.Visibility = Visibility.Visible;
            HeroRamActionBtn.IsEnabled = !busy;
        }
        else
        {
            ramState = "Not downloaded yet";
            HeroStatusDot.SetResourceReference(Shape.FillProperty, "WarningBrush");
            HeroRamActionBtn.Visibility = Visibility.Collapsed;
        }

        long bytes = _state.Models.IsInstalled(model) ? _state.Models.GetInstalledSizeBytes(model) : model.EstimatedSizeBytes;
        double mb = (bytes > 0 ? bytes : model.EstimatedSizeBytes) / (1024.0 * 1024.0);
        string sizeStr = mb >= 1024.0 ? $"{mb / 1024.0:0.0} GB" : $"{mb:0} MB";
        string speedPart = model.SpeedAccelerated > 0 ? $" · {model.SpeedAccelerated:0.0}× GPU" : "";
        HeroModelMetaText.Text = $"{ramState} · {sizeStr}{speedPart} · {model.Summary}";
    }

    private async void HeroRamActionBtn_Click(object sender, RoutedEventArgs e)
    {
        var action = HeroRamActionBtn.Tag as string;
        HeroRamActionBtn.IsEnabled = false;
        try
        {
            if (action == "unload")
            {
                await _state.Transcription.UnloadAsync();
                if (Window.GetWindow(this) is MainWindow mw)
                    mw.ShowToast("Speech model unloaded from RAM.");
            }
            else if (action == "load" && !string.IsNullOrWhiteSpace(_state.GeneralSettings.SelectedAsrModelId))
            {
                await _state.SelectModelAsync(_state.GeneralSettings.SelectedAsrModelId);
                if (Window.GetWindow(this) is MainWindow mw)
                    mw.ShowToast("Speech model loaded into RAM.");
            }
        }
        finally
        {
            Refresh(forceRebuild: true);
        }
    }

    private IReadOnlyList<string> GetUserLanguages() =>
        AsrModelCatalog.NormalizeUserLanguages(_state.GeneralSettings.PreferredLanguages);

    public void Refresh(bool forceRebuild = false)
    {
        if (!IsVisible && !forceRebuild) return;

        UpdateDownloadBannerOnly();
        UpdateActiveHeroCard();

        ImportGgufBtn.IsEnabled = TranscribeCppEngine.IsRuntimeAvailable;

        var userLangs = GetUserLanguages();
        var activeId = _state.Transcription.LoadedModel?.Id ?? _state.GeneralSettings.SelectedAsrModelId ?? "";
        var dlModelId = _state.ActiveDownload?.ModelId ?? "";
        bool busy = _state.Phase is AppPhase.DownloadingModel or AppPhase.Loading or AppPhase.Recording or AppPhase.Transcribing;
        var installedSig = string.Join(",", AsrModelCatalog.Entries.Select(m => _state.Models.IsInstalled(m) ? m.Id : ""));
        var langSig = string.Join(",", userLangs);
        var darkSig = ((App)Application.Current).IsDarkTheme ? "D" : "L";
        var signature = $"{busy}|{activeId}|{dlModelId}|{installedSig}|{langSig}|{_searchQuery}|{_showAllModels}|{darkSig}|{_expandedModelId}|{_state.Transcription.LoadedModel?.Id}";

        if (!forceRebuild && signature == _lastSignature)
            return;

        _lastSignature = signature;
        RebuildLanguageBar(userLangs);
        RebuildCatalogTable(userLangs, activeId, dlModelId);
    }

    private void RebuildLanguageBar(IReadOnlyList<string> userLangs)
    {
        SelectedLanguagesPanel.Children.Clear();
        foreach (var code in userLangs)
        {
            var pill = new Border
            {
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(8, 3, 6, 3),
                Margin = new Thickness(0, 0, 6, 0)
            };
            pill.SetResourceReference(Border.BackgroundProperty, "CardBackgroundBrush");
            pill.SetResourceReference(Border.BorderBrushProperty, "BorderSubtleBrush");

            var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            sp.Children.Add(new TextBlock
            {
                Text = SpeechLanguages.GetShortCode(code),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = SpeechLanguages.GetDisplayName(code)
            });

            if (userLangs.Count > 1)
            {
                var removeBtn = new Button
                {
                    Content = "×",
                    FontSize = 12,
                    Style = (Style)FindResource("IconButton"),
                    Padding = new Thickness(4, 0, 4, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    ToolTip = $"Remove {SpeechLanguages.GetDisplayName(code)}"
                };
                removeBtn.SetResourceReference(Control.ForegroundProperty, "TextMutedBrush");
                removeBtn.Click += (_, _) =>
                {
                    var list = GetUserLanguages().ToList();
                    list.RemoveAll(c => c.Equals(code, StringComparison.OrdinalIgnoreCase));
                    if (list.Count == 0) list.Add("en");
                    _state.GeneralSettings.PreferredLanguages = list;
                    _state.SaveGeneralSettings();
                    Refresh(forceRebuild: true);
                };
                sp.Children.Add(removeBtn);
            }

            pill.Child = sp;
            SelectedLanguagesPanel.Children.Add(pill);
        }

        _updatingLangCombo = true;
        AddLanguageCombo.Items.Clear();
        AddLanguageCombo.Items.Add(new ComboBoxItem { Content = "+ Add language", Tag = "" });
        foreach (var lang in SpeechLanguages.Common)
        {
            if (userLangs.Any(c => c.Equals(lang.Code, StringComparison.OrdinalIgnoreCase)))
                continue;
            AddLanguageCombo.Items.Add(new ComboBoxItem
            {
                Content = $"{lang.ShortCode} · {lang.Name}",
                Tag = lang.Code
            });
        }
        AddLanguageCombo.SelectedIndex = 0;
        _updatingLangCombo = false;
    }

    private void RebuildCatalogTable(IReadOnlyList<string> userLangs, string activeId, string dlModelId)
    {
        CatalogSectionsPanel.Children.Clear();
        bool busy = _state.Phase is AppPhase.DownloadingModel or AppPhase.Loading or AppPhase.Recording or AppPhase.Transcribing;
        bool ggufAvailable = TranscribeCppEngine.IsRuntimeAvailable;
        var displayLangs = userLangs.Take(6).ToList();

        var ranked = AsrModelCatalog.RankForLanguages(userLangs, ggufAvailable);
        var badgeLookup = ranked.ToDictionary(r => r.Model.Id, r => r.Badge, StringComparer.OrdinalIgnoreCase);

        bool MatchesSearch(AsrModelEntry m) =>
            string.IsNullOrWhiteSpace(_searchQuery) ||
            m.DisplayName.Contains(_searchQuery, StringComparison.OrdinalIgnoreCase) ||
            m.Summary.Contains(_searchQuery, StringComparison.OrdinalIgnoreCase) ||
            m.Languages.Contains(_searchQuery, StringComparison.OrdinalIgnoreCase);

        var installedModels = AsrModelCatalog.Entries
            .Where(m => _state.Models.IsInstalled(m) && MatchesSearch(m))
            .OrderByDescending(m => m.Id.Equals(activeId, StringComparison.OrdinalIgnoreCase))
            .ThenBy(m => m.AverageErrorForLanguages(userLangs) ?? 99.0)
            .ToList();

        var installedIds = new HashSet<string>(installedModels.Select(m => m.Id), StringComparer.OrdinalIgnoreCase);

        var recommendedModels = ranked
            .Where(r => !installedIds.Contains(r.Model.Id) && MatchesSearch(r.Model))
            .Select(r => r.Model)
            .ToList();

        // Section 1: On this computer
        if (installedModels.Count > 0)
        {
            CatalogSectionsPanel.Children.Add(BuildSectionHeader("On this computer", displayLangs, showColumns: true));
            foreach (var model in installedModels)
            {
                badgeLookup.TryGetValue(model.Id, out var badge);
                CatalogSectionsPanel.Children.Add(BuildModelRow(
                    model, displayLangs, badge,
                    isInstalled: true,
                    isActive: model.Id.Equals(activeId, StringComparison.OrdinalIgnoreCase),
                    isDownloading: _state.Phase == AppPhase.DownloadingModel && dlModelId.Equals(model.Id, StringComparison.OrdinalIgnoreCase),
                    busy: busy));
            }
        }

        // Section 2: For your languages
        var langSectionTitle = userLangs.Count == 1
            ? $"For {SpeechLanguages.GetDisplayName(userLangs[0])}"
            : "For your languages";

        CatalogSectionsPanel.Children.Add(BuildSectionHeader(
            langSectionTitle,
            displayLangs,
            showColumns: installedModels.Count == 0,
            topMargin: installedModels.Count > 0 ? 22 : 0));

        if (recommendedModels.Count == 0)
        {
            var empty = new TextBlock
            {
                Text = "No additional models match this filter.",
                FontSize = 13,
                Margin = new Thickness(4, 12, 0, 12)
            };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            CatalogSectionsPanel.Children.Add(empty);
        }
        else
        {
            foreach (var model in recommendedModels)
            {
                badgeLookup.TryGetValue(model.Id, out var badge);
                CatalogSectionsPanel.Children.Add(BuildModelRow(
                    model, displayLangs, badge,
                    isInstalled: false,
                    isActive: false,
                    isDownloading: _state.Phase == AppPhase.DownloadingModel && dlModelId.Equals(model.Id, StringComparison.OrdinalIgnoreCase),
                    busy: busy));
            }
        }

        // Optional Section 3: Other models
        if (_showAllModels)
        {
            var shownIds = new HashSet<string>(installedIds.Concat(recommendedModels.Select(m => m.Id)), StringComparer.OrdinalIgnoreCase);
            var others = AsrModelCatalog.Entries
                .Where(m => !shownIds.Contains(m.Id) && MatchesSearch(m))
                .ToList();

            if (others.Count > 0)
            {
                CatalogSectionsPanel.Children.Add(BuildSectionHeader("Other languages and specialized models", displayLangs, showColumns: false, topMargin: 22));
                foreach (var model in others)
                {
                    CatalogSectionsPanel.Children.Add(BuildModelRow(
                        model, displayLangs, badge: null,
                        isInstalled: false,
                        isActive: false,
                        isDownloading: _state.Phase == AppPhase.DownloadingModel && dlModelId.Equals(model.Id, StringComparison.OrdinalIgnoreCase),
                        busy: busy));
                }
            }
        }
    }

    private static Grid CreateRowGrid(int langCount)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); // Name + desc
        for (int i = 0; i < langCount; i++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) }); // Language grade
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(54) }); // Speed bars
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(66) }); // Size
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(112) }); // Explicit action pill
        return grid;
    }

    private UIElement BuildSectionHeader(string title, IReadOnlyList<string> displayLangs, bool showColumns, double topMargin = 0)
    {
        var border = new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(10, 0, 10, 8),
            Margin = new Thickness(0, topMargin, 0, 6)
        };
        border.SetResourceReference(Border.BorderBrushProperty, "BorderSubtleBrush");

        var grid = CreateRowGrid(displayLangs.Count);

        var titleText = new TextBlock
        {
            Text = title,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        titleText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        Grid.SetColumn(titleText, 0);
        grid.Children.Add(titleText);

        if (showColumns)
        {
            for (int i = 0; i < displayLangs.Count; i++)
            {
                var codeText = new TextBlock
                {
                    Text = SpeechLanguages.GetShortCode(displayLangs[i]),
                    FontSize = 11.5,
                    FontWeight = FontWeights.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    ToolTip = SpeechLanguages.GetDisplayName(displayLangs[i])
                };
                codeText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
                Grid.SetColumn(codeText, 1 + i);
                grid.Children.Add(codeText);
            }

            var speedCol = new TextBlock
            {
                Text = "Speed",
                FontSize = 11.5,
                FontWeight = FontWeights.Medium,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            speedCol.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            Grid.SetColumn(speedCol, 1 + displayLangs.Count);
            grid.Children.Add(speedCol);

            var sizeCol = new TextBlock
            {
                Text = "Size",
                FontSize = 11.5,
                FontWeight = FontWeights.Medium,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            };
            sizeCol.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            Grid.SetColumn(sizeCol, 2 + displayLangs.Count);
            grid.Children.Add(sizeCol);

            var actionCol = new TextBlock
            {
                Text = "Status",
                FontSize = 11.5,
                FontWeight = FontWeights.Medium,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            };
            actionCol.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            Grid.SetColumn(actionCol, 3 + displayLangs.Count);
            grid.Children.Add(actionCol);
        }

        border.Child = grid;
        return border;
    }

    private UIElement BuildModelRow(
        AsrModelEntry model,
        IReadOnlyList<string> displayLangs,
        string? badge,
        bool isInstalled,
        bool isActive,
        bool isDownloading,
        bool busy)
    {
        bool isGguf = model.Family == AsrModelFamily.TranscribeCppGguf;
        bool canRun = !isGguf || TranscribeCppEngine.IsRuntimeAvailable;
        bool isExpanded = string.Equals(_expandedModelId, model.Id, StringComparison.OrdinalIgnoreCase);

        var row = new Border
        {
            BorderThickness = (isActive || isExpanded) ? new Thickness(1) : new Thickness(0, 0, 0, 1),
            CornerRadius = (isActive || isExpanded) ? new CornerRadius(8) : new CornerRadius(0),
            Padding = new Thickness(10, 12, 10, 12),
            Margin = (isActive || isExpanded) ? new Thickness(0, 3, 0, 6) : new Thickness(0),
            Cursor = Cursors.Hand
        };
        if (isActive || isExpanded)
            row.SetResourceReference(Border.BackgroundProperty, "CardBackgroundBrush");
        else
            row.Background = Brushes.Transparent;
        row.SetResourceReference(Border.BorderBrushProperty, isActive ? "AccentBrush" : "BorderSubtleBrush");

        var outerStack = new StackPanel();
        var grid = CreateRowGrid(displayLangs.Count);

        // Col 0: Name + Tag + Description
        var infoPanel = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        var chevron = new TextBlock
        {
            Text = isExpanded ? "▾" : "▸",
            FontSize = 11,
            Margin = new Thickness(0, 0, 7, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        chevron.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        titleRow.Children.Add(chevron);

        titleRow.Children.Add(new TextBlock
        {
            Text = model.DisplayName,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        if (!string.IsNullOrEmpty(badge))
        {
            var badgeText = new TextBlock { Text = badge, FontSize = 11 };
            badgeText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            var badgeBorder = new Border
            {
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(8, 1, 8, 2),
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = badgeText
            };
            badgeBorder.SetResourceReference(Border.BorderBrushProperty, "BorderSubtleBrush");
            titleRow.Children.Add(badgeBorder);
        }

        if (model.SupportsStreaming)
        {
            var liveText = new TextBlock
            {
                Text = "Live",
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "Supports real-time streaming preview"
            };
            liveText.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
            titleRow.Children.Add(liveText);
        }

        infoPanel.Children.Add(titleRow);

        var summaryText = model.Summary;
        if (isInstalled && _state.Models.IsExternalModel(model))
            summaryText += " · Shared cache";
        else if (!canRun)
            summaryText += " · Requires transcribe.dll";

        var descText = new TextBlock
        {
            Text = summaryText,
            FontSize = 12.5,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(15, 3, 0, 0),
            ToolTip = model.Summary
        };
        descText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        infoPanel.Children.Add(descText);

        Grid.SetColumn(infoPanel, 0);
        grid.Children.Add(infoPanel);

        // Col 1..N: Per-language grade chips
        for (int i = 0; i < displayLangs.Count; i++)
        {
            var langCode = displayLangs[i];
            var grade = model.GetGradeForLanguage(langCode);
            var chip = BuildGradeChip(langCode, grade);
            Grid.SetColumn(chip, 1 + i);
            grid.Children.Add(chip);
        }

        // Speed meter
        var speedMeter = BuildSpeedMeter(model);
        Grid.SetColumn(speedMeter, 1 + displayLangs.Count);
        grid.Children.Add(speedMeter);

        // Size
        long installedBytes = isInstalled ? _state.Models.GetInstalledSizeBytes(model) : 0;
        long displayBytes = installedBytes > 0 ? installedBytes : model.EstimatedSizeBytes;
        double mb = displayBytes / (1024.0 * 1024.0);
        string sizeStr = mb >= 1024.0 ? $"{mb / 1024.0:0.0} GB" : $"{mb:0} MB";

        var sizeText = new TextBlock
        {
            Text = sizeStr,
            FontSize = 12.5,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        sizeText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        Grid.SetColumn(sizeText, 2 + displayLangs.Count);
        grid.Children.Add(sizeText);

        // Action Pill
        var actionPill = BuildActionPill(model, isInstalled, isActive, isDownloading, busy, canRun);
        Grid.SetColumn(actionPill, 3 + displayLangs.Count);
        grid.Children.Add(actionPill);

        outerStack.Children.Add(grid);

        // Expandable Details Drawer
        if (isExpanded)
        {
            outerStack.Children.Add(BuildExpandedDetails(model, displayLangs, isInstalled, isGguf, busy));
        }

        row.Child = outerStack;
        row.MouseLeftButtonUp += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject d && FindAncestor<Button>(d) is not null)
                return;
            _expandedModelId = isExpanded ? null : model.Id;
            Refresh(forceRebuild: true);
        };

        return row;
    }

    private UIElement BuildExpandedDetails(AsrModelEntry model, IReadOnlyList<string> displayLangs, bool isInstalled, bool isGguf, bool busy)
    {
        var drawer = new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0),
            Margin = new Thickness(15, 12, 0, 0),
            Padding = new Thickness(0, 10, 0, 0)
        };
        drawer.SetResourceReference(Border.BorderBrushProperty, "BorderSubtleBrush");

        var stack = new StackPanel();

        var fullSummary = new TextBlock
        {
            Text = model.Summary,
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8)
        };
        fullSummary.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        stack.Children.Add(fullSummary);

        // Speed + Runtime info
        var runtimeLabel = isGguf ? "GGUF (Vulkan GPU / CPU)" : "ONNX Runtime";
        var speedBreakdown = model.SpeedAccelerated > 0
            ? $"Runtime: {runtimeLabel} · GPU: {model.SpeedAccelerated:0.0}× real-time · CPU: {model.SpeedCpu:0.0}× real-time · Languages: {model.Languages}"
            : $"Runtime: {runtimeLabel} · Speed: {model.SpeedLabel} · Languages: {model.Languages}";

        var techLine = new TextBlock
        {
            Text = speedBreakdown,
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8)
        };
        techLine.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        stack.Children.Add(techLine);

        // Per-language FLEURS WER breakdown
        var werPanel = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        foreach (var langCode in displayLangs)
        {
            var g = model.GetGradeForLanguage(langCode);
            var label = g.ErrorPercent is double err
                ? $"{SpeechLanguages.GetShortCode(langCode)}: {g.Label} ({err:0.1}% WER)"
                : $"{SpeechLanguages.GetShortCode(langCode)}: {(g.IsSupported ? "Supported" : "N/A")}";

            var chipText = new TextBlock { Text = label, FontSize = 11 };
            chipText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            var chip = new Border
            {
                Child = chipText,
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(7, 2.5, 7, 2.5),
                Margin = new Thickness(0, 0, 6, 4)
            };
            chip.SetResourceReference(Border.BackgroundProperty, "AppBackgroundBrush");
            werPanel.Children.Add(chip);
        }
        stack.Children.Add(werPanel);

        // Actions row (Link .gguf, Delete with confirmation)
        var actionBar = new StackPanel { Orientation = Orientation.Horizontal };
        if (isGguf && TranscribeCppEngine.IsRuntimeAvailable)
        {
            var linkBtn = new Button
            {
                Content = isInstalled && _state.Models.IsExternalModel(model) ? "Change linked .gguf…" : "Link local .gguf…",
                Style = (Style)FindResource("SecondaryButton"),
                Padding = new Thickness(10, 4, 10, 4),
                FontSize = 11.5,
                Margin = new Thickness(0, 0, 8, 0),
                IsEnabled = !busy
            };
            linkBtn.Click += async (_, e) =>
            {
                e.Handled = true;
                await BrowseLocalGgufAsync(model.Id);
            };
            actionBar.Children.Add(linkBtn);
        }

        if (isInstalled && !_state.Models.IsExternalModel(model))
        {
            var removeBtn = new Button
            {
                Content = "Remove downloaded model",
                Style = (Style)FindResource("SecondaryButton"),
                Padding = new Thickness(10, 4, 10, 4),
                FontSize = 11.5,
                IsEnabled = !busy
            };
            removeBtn.SetResourceReference(Control.ForegroundProperty, "DangerBrush");
            removeBtn.Click += async (_, e) =>
            {
                e.Handled = true;
                var confirm = MessageBox.Show(
                    $"Remove {model.DisplayName} from this computer? You can re-download it anytime.",
                    "Remove speech model",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);
                if (confirm != MessageBoxResult.Yes) return;
                await _state.DeleteModelAsync(model.Id);
                if (Window.GetWindow(this) is MainWindow mw)
                    mw.ShowToast($"Removed {model.DisplayName}.");
            };
            actionBar.Children.Add(removeBtn);
        }

        if (actionBar.Children.Count > 0)
            stack.Children.Add(actionBar);

        drawer.Child = stack;
        return drawer;
    }

    private UIElement BuildActionPill(AsrModelEntry model, bool isInstalled, bool isActive, bool isDownloading, bool busy, bool canRun)
    {
        if (isActive)
        {
            var label = new TextBlock
            {
                Text = "✓ Active",
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            label.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");

            var pill = new Border
            {
                Child = label,
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 4, 10, 4),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "Currently active speech model"
            };
            pill.SetResourceReference(Border.BackgroundProperty, "AccentSoftBrush");
            pill.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
            return pill;
        }

        if (isDownloading)
        {
            var stopBtn = new Button
            {
                Content = "Stop",
                Style = (Style)FindResource("DangerButton"),
                Padding = new Thickness(12, 4, 12, 4),
                FontSize = 11.5,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "Stop download"
            };
            stopBtn.Click += (_, e) =>
            {
                e.Handled = true;
                _state.CancelModelDownload();
            };
            return stopBtn;
        }

        if (isInstalled)
        {
            var useBtn = new Button
            {
                Content = "Use",
                Style = (Style)FindResource("SecondaryButton"),
                Padding = new Thickness(14, 4, 14, 4),
                FontSize = 11.5,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                IsEnabled = !busy && canRun,
                ToolTip = $"Switch active model to {model.DisplayName}"
            };
            useBtn.Click += async (_, e) =>
            {
                e.Handled = true;
                await _state.SelectModelAsync(model.Id);
                if (Window.GetWindow(this) is MainWindow mw) mw.ShowToast($"Switched to {model.DisplayName}.");
            };
            return useBtn;
        }

        var dlBtn = new Button
        {
            Content = "↓ Download",
            Style = (Style)FindResource("SecondaryButton"),
            Padding = new Thickness(10, 4, 10, 4),
            FontSize = 11.5,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            IsEnabled = !busy && canRun,
            ToolTip = $"Download {model.DisplayName} ({model.FormattedSize})"
        };
        dlBtn.Click += async (_, e) =>
        {
            e.Handled = true;
            await _state.DownloadAndSelectModelAsync(model.Id);
        };
        return dlBtn;
    }

    private UIElement BuildGradeChip(string langCode, LanguageGrade grade)
    {
        bool dark = ((App)Application.Current).IsDarkTheme;
        string langName = SpeechLanguages.GetDisplayName(langCode);
        string tip = grade.ErrorPercent is double err
            ? $"{langName}: {grade.Label} ({err:0.1}% WER on FLEURS)"
            : (grade.IsSupported ? $"{langName}: Supported" : $"{langName}: Not supported");

        if (!grade.IsSupported)
        {
            var dash = new TextBlock
            {
                Text = "—",
                FontSize = 12,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = tip
            };
            dash.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            return dash;
        }

        Brush bg, fg, border;
        switch (grade.Tier)
        {
            case 5: // A, A-
                bg = dark ? new SolidColorBrush(Color.FromRgb(0xEC, 0xEC, 0xE8)) : new SolidColorBrush(Color.FromRgb(0x18, 0x18, 0x17));
                fg = dark ? new SolidColorBrush(Color.FromRgb(0x12, 0x12, 0x12)) : Brushes.White;
                border = Brushes.Transparent;
                break;
            case 4: // B+, B, B-
                bg = dark ? new SolidColorBrush(Color.FromRgb(0x2E, 0x2E, 0x2B)) : new SolidColorBrush(Color.FromRgb(0xE5, 0xE2, 0xDA));
                fg = (Brush)FindResource("TextPrimaryBrush");
                border = Brushes.Transparent;
                break;
            default: // C+, C, C-, D, F
                bg = Brushes.Transparent;
                fg = (Brush)FindResource("TextSecondaryBrush");
                border = (Brush)FindResource("BorderSubtleBrush");
                break;
        }

        return new Border
        {
            Width = 34,
            Height = 23,
            CornerRadius = new CornerRadius(5),
            Background = bg,
            BorderBrush = border,
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = tip,
            Child = new TextBlock
            {
                Text = grade.Label,
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = fg,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
    }

    private UIElement BuildSpeedMeter(AsrModelEntry model)
    {
        int bars = model.SpeedBarCount;
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = model.SpeedAccelerated > 0
                ? $"{model.SpeedLabel} · {model.SpeedAccelerated:0.0}× GPU · {model.SpeedCpu:0.0}× CPU"
                : model.SpeedLabel
        };

        double[] heights = { 5, 9, 13, 17 };

        for (int i = 0; i < 4; i++)
        {
            var bar = new Border
            {
                Width = 4,
                Height = heights[i],
                CornerRadius = new CornerRadius(1.2),
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(i == 0 ? 0 : 3, 0, 0, 0)
            };
            bar.SetResourceReference(Border.BackgroundProperty, i < bars ? "TextSecondaryBrush" : "BorderSubtleBrush");
            panel.Children.Add(bar);
        }

        return panel;
    }

    private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T match) return match;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }

    private void AddLanguageCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingLangCombo) return;
        if (AddLanguageCombo.SelectedItem is ComboBoxItem item && item.Tag is string code && !string.IsNullOrWhiteSpace(code))
        {
            var list = GetUserLanguages().ToList();
            if (!list.Any(c => c.Equals(code, StringComparison.OrdinalIgnoreCase)))
            {
                list.Add(code);
                _state.GeneralSettings.PreferredLanguages = list;
                _state.SaveGeneralSettings();
                Refresh(forceRebuild: true);
            }
        }
    }

    private void ShowAllCheck_Changed(object sender, RoutedEventArgs e)
    {
        _showAllModels = ShowAllCheck.IsChecked == true;
        Refresh(forceRebuild: true);
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _searchQuery = SearchBox.Text.Trim();
        Refresh(forceRebuild: true);
    }

    private void ImportGguf_Click(object sender, RoutedEventArgs e)
    {
        var ggufModels = AsrModelCatalog.Entries
            .Where(m => m.Family == AsrModelFamily.TranscribeCppGguf)
            .ToList();

        if (ggufModels.Count == 0) return;

        var menu = new ContextMenu();
        foreach (var model in ggufModels)
        {
            var item = new MenuItem { Header = $"Link to {model.DisplayName}" };
            var targetId = model.Id;
            item.Click += async (_, _) => await BrowseLocalGgufAsync(targetId);
            menu.Items.Add(item);
        }
        menu.PlacementTarget = ImportGgufBtn;
        menu.IsOpen = true;
    }

    private void OpenModelsFolder_Click(object sender, RoutedEventArgs e)
    {
        Process.Start(new ProcessStartInfo { FileName = _state.Paths.ModelsDirectory, UseShellExecute = true });
    }

    private async System.Threading.Tasks.Task BrowseLocalGgufAsync(string modelId)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select local GGUF speech model",
            Filter = "GGUF Models (*.gguf;*.bin)|*.gguf;*.bin|All Files (*.*)|*.*"
        };
        if (dlg.ShowDialog() == true)
        {
            await _state.LinkLocalModelAndSelectAsync(modelId, dlg.FileName);
            if (Window.GetWindow(this) is MainWindow mw) mw.ShowToast("Local GGUF model linked.");
        }
    }

    private void CancelDownload_Click(object sender, RoutedEventArgs e)
    {
        _state.CancelModelDownload();
        if (Window.GetWindow(this) is MainWindow mw) mw.ShowToast("Model download cancelled.");
    }
}
