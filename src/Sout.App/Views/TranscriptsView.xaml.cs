using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Microsoft.Win32;
using Sout.Core.App;
using Sout.Core.Library;

namespace Sout.App.Views;

public partial class TranscriptsView : UserControl
{
    private readonly AppState _state;
    private readonly Action _stateChangedHandler;
    private IReadOnlyList<DailyWordCount> _sparklineDays = Array.Empty<DailyWordCount>();
    private bool _updatingAppFilter;
    private string? _selectedAppFilter;
    private string? _lastHistorySignature;
    private bool _subscribed;

    public TranscriptsView(AppState state)
    {
        InitializeComponent();
        _state = state;
        _stateChangedHandler = () => Dispatcher.BeginInvoke(Refresh);
        Loaded += (_, _) =>
        {
            if (!_subscribed)
            {
                _state.StateChanged += _stateChangedHandler;
                _subscribed = true;
            }
            _lastHistorySignature = null;
            Refresh();
        };
        Unloaded += (_, _) =>
        {
            if (_subscribed)
            {
                _state.StateChanged -= _stateChangedHandler;
                _subscribed = false;
            }
        };
    }

    public void Refresh()
    {
        var sessions = _state.Stats.LifetimeSessions;
        var words = _state.Stats.LifetimeWords;
        var wpm = _state.Stats.AverageWpm;
        var streak = _state.Stats.CurrentStreakDays();

        _sparklineDays = _state.Stats.DailyWordCounts(14);
        var wordsToday = _sparklineDays.Count > 0 ? _sparklineDays[^1].Words : 0;

        DictationsCountText.Text = $"{sessions:N0}";
        var rawSaved = TranscriptBrowser.FormatTimeSaved(_state.Stats.TimeSaved);
        TimeSavedText.Text = rawSaved.EndsWith(" saved", StringComparison.OrdinalIgnoreCase)
            ? rawSaved[..^6]
            : rawSaved;
        AvgWpmText.Text = $"{wpm} wpm";
        StreakText.Text = $"{streak}d";

        var topApps = DictationStatsStore.ComputeTopApps(_state.History.Items, 1);
        var tail = topApps.Count > 0
            ? $"Top app: {topApps[0].DisplayName}"
            : $"Hold {_state.GeneralSettings.Hotkeys.Dictation.DisplayString} anywhere to dictate";
        SubStatsText.Text = $"{wordsToday:N0} words today · {words:N0} total · {tail}";

        UpdateDictateButton();
        RefreshAppFilterOptions();
        RenderSparkline();

        var sig = ComputeHistorySignature();
        if (sig != _lastHistorySignature)
        {
            _lastHistorySignature = sig;
            RenderHistoryList();
        }
    }

    private string ComputeHistorySignature()
    {
        var items = _state.History.Items;
        var latest = items.Count > 0 ? items[0] : null;
        return $"{items.Count}|{latest?.Id}|{latest?.Text?.Length}|{latest?.WasLlmPolished}|{SearchBox.Text}|{_selectedAppFilter}|{_state.Transcription.LoadedModel?.Id}|{_state.GeneralSettings.Hotkeys.Dictation.DisplayString}";
    }

    private void UpdateDictateButton()
    {
        if (_state.Phase == AppPhase.Recording)
        {
            RecordNowLabel.Text = "Stop";
            RecordNowDot.Visibility = Visibility.Visible;
            RecordNowBtn.IsEnabled = true;
            RecordNowBtn.SetResourceReference(Control.BackgroundProperty, "DangerBrush");
        }
        else if (_state.Phase == AppPhase.Transcribing)
        {
            RecordNowLabel.Text = "Transcribing…";
            RecordNowDot.Visibility = Visibility.Collapsed;
            RecordNowBtn.IsEnabled = false;
            RecordNowBtn.SetResourceReference(Control.BackgroundProperty, "AccentBrush");
        }
        else
        {
            RecordNowLabel.Text = "Dictate";
            RecordNowDot.Visibility = Visibility.Collapsed;
            RecordNowBtn.IsEnabled = true;
            RecordNowBtn.SetResourceReference(Control.BackgroundProperty, "AccentBrush");
        }
    }

    private void RefreshAppFilterOptions()
    {
        _updatingAppFilter = true;
        try
        {
            var distinctApps = _state.History.Items
                .Select(i => i.AppDisplayName)
                .Where(a => !string.IsNullOrWhiteSpace(a))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(a => a, StringComparer.OrdinalIgnoreCase)
                .ToList();

            AppFilterCombo.Items.Clear();
            AppFilterCombo.Items.Add(new ComboBoxItem { Content = "All apps", Tag = "" });
            int selectedIdx = 0;
            for (int i = 0; i < distinctApps.Count; i++)
            {
                var app = distinctApps[i]!;
                AppFilterCombo.Items.Add(new ComboBoxItem { Content = app, Tag = app });
                if (string.Equals(app, _selectedAppFilter, StringComparison.OrdinalIgnoreCase))
                    selectedIdx = i + 1;
            }
            AppFilterCombo.SelectedIndex = selectedIdx;
        }
        finally
        {
            _updatingAppFilter = false;
        }
    }

    private void RenderSparkline(int? hoverIndex = null)
    {
        SparklineCanvas.Children.Clear();
        if (_sparklineDays.Count == 0) return;

        int peak = _sparklineDays.Max(d => d.Words);
        double w = SparklineCanvas.Width;
        double h = SparklineCanvas.Height - 10;
        double baselineY = h + 4;
        double stepX = _sparklineDays.Count > 1 ? w / (_sparklineDays.Count - 1) : w;

        // Subtle baseline
        var baseline = new Line
        {
            X1 = 0,
            Y1 = baselineY,
            X2 = w,
            Y2 = baselineY,
            StrokeThickness = 1,
            Opacity = 0.6
        };
        baseline.SetResourceReference(Shape.StrokeProperty, "BorderSubtleBrush");
        SparklineCanvas.Children.Add(baseline);

        var points = new PointCollection();
        for (int i = 0; i < _sparklineDays.Count; i++)
        {
            double x = i * stepX;
            double ratio = peak > 0 ? (double)_sparklineDays[i].Words / peak : 0;
            double y = h - (ratio * (h - 14)) + 4;
            points.Add(new Point(x, y));
        }

        var accent = (SolidColorBrush)FindResource("AccentBrush");

        // Soft filled area under curve
        var areaPoints = new PointCollection { new Point(0, baselineY) };
        foreach (var pt in points) areaPoints.Add(pt);
        areaPoints.Add(new Point(w, baselineY));

        var fillGrad = new LinearGradientBrush(
            Color.FromArgb(0x42, accent.Color.R, accent.Color.G, accent.Color.B),
            Color.FromArgb(0x04, accent.Color.R, accent.Color.G, accent.Color.B),
            90);

        SparklineCanvas.Children.Add(new Polygon
        {
            Points = areaPoints,
            Fill = fillGrad
        });

        SparklineCanvas.Children.Add(new Polyline
        {
            Points = points,
            Stroke = accent,
            StrokeThickness = 2,
            StrokeLineJoin = PenLineJoin.Round
        });

        int dotIdx = hoverIndex ?? (_sparklineDays.Count - 1);
        var dotPt = points[Math.Clamp(dotIdx, 0, points.Count - 1)];

        if (hoverIndex is int idx && idx >= 0 && idx < _sparklineDays.Count)
        {
            // Vertical dashed crosshair
            var crosshair = new Line
            {
                X1 = dotPt.X,
                Y1 = 2,
                X2 = dotPt.X,
                Y2 = baselineY,
                StrokeThickness = 1,
                StrokeDashArray = new DoubleCollection { 2, 2 },
                Opacity = 0.65
            };
            crosshair.SetResourceReference(Shape.StrokeProperty, "TextMutedBrush");
            SparklineCanvas.Children.Add(crosshair);

            // Soft outer halo ring
            var halo = new Ellipse
            {
                Width = 13,
                Height = 13,
                Fill = new SolidColorBrush(Color.FromArgb(0x38, accent.Color.R, accent.Color.G, accent.Color.B))
            };
            Canvas.SetLeft(halo, dotPt.X - 6.5);
            Canvas.SetTop(halo, dotPt.Y - 6.5);
            SparklineCanvas.Children.Add(halo);

            // Floating date + words tooltip pill
            var d = _sparklineDays[idx];
            var badgeText = new TextBlock
            {
                Text = $"{d.Date:MMM d} · {d.Words:N0}",
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold
            };
            badgeText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

            var badge = new Border
            {
                Child = badgeText,
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(7, 2.5, 7, 2.5),
                BorderThickness = new Thickness(1),
                IsHitTestVisible = false
            };
            badge.SetResourceReference(Border.BackgroundProperty, "PopupBackgroundBrush");
            badge.SetResourceReference(Border.BorderBrushProperty, "BorderSubtleBrush");
            badge.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double bw = badge.DesiredSize.Width;
            double bh = badge.DesiredSize.Height;
            double bx = Math.Clamp(dotPt.X - bw / 2, 0, Math.Max(0, w - bw));
            double by = dotPt.Y > bh + 8 ? dotPt.Y - bh - 8 : Math.Min(baselineY - bh - 4, dotPt.Y + 10);
            Canvas.SetLeft(badge, bx);
            Canvas.SetTop(badge, by);
            SparklineCanvas.Children.Add(badge);

            SparklineCaption.Text = $"{d.Date:ddd, MMM d} · {d.Words:N0} words";
        }
        else
        {
            SparklineCaption.Text = $"Words per day (14d) · Peak {peak:N0}";
        }

        var dot = new Ellipse { Width = 7, Height = 7, Fill = accent };
        Canvas.SetLeft(dot, dotPt.X - 3.5);
        Canvas.SetTop(dot, dotPt.Y - 3.5);
        SparklineCanvas.Children.Add(dot);
    }

    private const int PageSize = 150;
    private int _visibleLimit = PageSize;

    private void RenderHistoryList()
    {
        GroupsList.Items.Clear();
        var filtered = TranscriptBrowser.Filter(_state.History.Items, SearchBox.Text, _selectedAppFilter);

        if (filtered.Count == 0)
        {
            bool hasFilter = !string.IsNullOrWhiteSpace(SearchBox.Text) || !string.IsNullOrWhiteSpace(_selectedAppFilter);
            GroupsList.Items.Add(BuildEmptyStateCard(hasFilter));
            return;
        }

        var pageItems = filtered.Count > _visibleLimit ? filtered.Take(_visibleLimit).ToList() : filtered;
        var groups = TranscriptBrowser.Group(pageItems);

        foreach (var group in groups)
        {
            var header = new TextBlock
            {
                Text = group.Header,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(8, 14, 0, 6)
            };
            header.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            GroupsList.Items.Add(header);

            foreach (var item in group.Items)
            {
                GroupsList.Items.Add(BuildTranscriptRow(item));
            }
        }

        if (filtered.Count > _visibleLimit)
        {
            int remaining = filtered.Count - _visibleLimit;
            var loadMoreBtn = new Button
            {
                Content = $"Load more ({remaining:N0} remaining)",
                Style = (Style)FindResource("SecondaryButton"),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 14, 0, 18)
            };
            loadMoreBtn.Click += (_, _) =>
            {
                _visibleLimit += PageSize;
                RenderHistoryList();
            };
            GroupsList.Items.Add(loadMoreBtn);
        }
    }

    private UIElement BuildEmptyStateCard(bool isFiltered)
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(32, 34, 32, 34),
            Margin = new Thickness(0, 16, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        card.SetResourceReference(Border.BackgroundProperty, "CardBackgroundBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "BorderSubtleBrush");

        var stack = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            MaxWidth = 420
        };

        var iconWrap = new Border
        {
            Width = 44,
            Height = 44,
            CornerRadius = new CornerRadius(22),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 14)
        };
        iconWrap.SetResourceReference(Border.BackgroundProperty, "AccentSoftBrush");
        var iconPath = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse(isFiltered
                ? "M 6.5,1 A 5.5,5.5 0 1 1 6.49,1 Z M 10.5,10.5 L 14,14"
                : "M 8,1.5 A 2.5,2.5 0 0 1 10.5,4 V 8 A 2.5,2.5 0 0 1 5.5,8 V 4 A 2.5,2.5 0 0 1 8,1.5 Z M 3.5,7.5 A 4.5,4.5 0 0 0 12.5,7.5 M 8,12 V 14.5 M 5.5,14.5 H 10.5"),
            Width = 18,
            Height = 18,
            Stretch = Stretch.Uniform,
            StrokeThickness = 1.6,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        };
        iconPath.SetResourceReference(Shape.StrokeProperty, "AccentBrush");
        iconWrap.Child = iconPath;
        stack.Children.Add(iconWrap);

        var title = new TextBlock
        {
            Text = isFiltered ? "No matching transcripts" : "Ready when you are",
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        stack.Children.Add(title);

        if (isFiltered)
        {
            var sub = new TextBlock
            {
                Text = "Try a different keyword or clear the active app filter.",
                FontSize = 13,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 0, 16)
            };
            sub.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            stack.Children.Add(sub);

            var clearBtn = new Button
            {
                Content = "Clear filters",
                Style = (Style)FindResource("SecondaryButton"),
                HorizontalAlignment = HorizontalAlignment.Center
            };
            clearBtn.Click += (_, _) =>
            {
                SearchBox.Text = "";
                _selectedAppFilter = null;
                Refresh();
            };
            stack.Children.Add(clearBtn);
        }
        else
        {
            var promptRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 8, 0, 18)
            };

            var before = new TextBlock { Text = "Hold ", FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
            before.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");

            var keycapText = new TextBlock
            {
                Text = _state.GeneralSettings.Hotkeys.Dictation.DisplayString,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold
            };
            keycapText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

            var keycap = new Border
            {
                Child = keycapText,
                CornerRadius = new CornerRadius(5),
                BorderThickness = new Thickness(1, 1, 1, 2),
                Padding = new Thickness(8, 2.5, 8, 2.5),
                Margin = new Thickness(3, 0, 3, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            keycap.SetResourceReference(Border.BackgroundProperty, "AppBackgroundBrush");
            keycap.SetResourceReference(Border.BorderBrushProperty, "BorderSubtleBrush");

            var after = new TextBlock { Text = " anywhere to speak.", FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
            after.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");

            promptRow.Children.Add(before);
            promptRow.Children.Add(keycap);
            promptRow.Children.Add(after);
            stack.Children.Add(promptRow);

            var startBtn = new Button
            {
                Content = _state.Transcription.LoadedModel is not null ? "Start dictating" : "Choose a speech model",
                Style = (Style)FindResource("PrimaryButton"),
                HorizontalAlignment = HorizontalAlignment.Center
            };
            startBtn.Click += (_, _) =>
            {
                if (_state.Transcription.LoadedModel is not null)
                    _state.ToggleManualDictation();
                else if (Window.GetWindow(this) is Sout.App.Windows.MainWindow mw)
                    mw.NavigateTo("models");
            };
            stack.Children.Add(startBtn);
        }

        card.Child = stack;
        return card;
    }

    private UIElement BuildTranscriptRow(RecentResult item)
    {
        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(68) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var timeText = new TextBlock
        {
            Text = item.CreatedAt.LocalDateTime.ToString("h:mm tt"),
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 3, 0, 0)
        };
        timeText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        Grid.SetColumn(timeText, 0);
        row.Children.Add(timeText);

        var contentStack = new StackPanel { Cursor = Cursors.Hand, ToolTip = "Click to copy transcript" };

        var textBlock = new TextBlock
        {
            Text = item.Text,
            FontSize = 13.5,
            LineHeight = 20,
            TextWrapping = TextWrapping.Wrap
        };
        textBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        contentStack.Children.Add(textBlock);

        // Inline collapsible Raw vs. Polished comparison box
        bool hasRawDiff = item.WasLlmPolished
            && !string.IsNullOrWhiteSpace(item.RawText)
            && !string.Equals(item.RawText.Trim(), item.Text.Trim(), StringComparison.Ordinal);

        Border? rawDiffPanel = null;
        if (hasRawDiff)
        {
            var rawHeader = new DockPanel { Margin = new Thickness(0, 0, 0, 3) };
            var copyRawBtn = new Button
            {
                Content = "Copy raw",
                FontSize = 11,
                Cursor = Cursors.Hand,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(4, 0, 0, 0)
            };
            copyRawBtn.SetResourceReference(Control.ForegroundProperty, "AccentBrush");
            DockPanel.SetDock(copyRawBtn, Dock.Right);
            copyRawBtn.Click += (_, e) =>
            {
                e.Handled = true;
                _state.TextInsertion.CopyToClipboard(item.RawText!);
                if (Window.GetWindow(this) is Sout.App.Windows.MainWindow mw)
                    mw.ShowToast("Copied raw transcript.");
            };
            rawHeader.Children.Add(copyRawBtn);

            var rawLabel = new TextBlock
            {
                Text = "RAW TRANSCRIPT",
                FontSize = 10,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            };
            rawLabel.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            rawHeader.Children.Add(rawLabel);

            var rawBody = new TextBlock
            {
                Text = item.RawText,
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap,
                FontStyle = FontStyles.Italic
            };
            rawBody.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");

            var rawStack = new StackPanel();
            rawStack.Children.Add(rawHeader);
            rawStack.Children.Add(rawBody);

            rawDiffPanel = new Border
            {
                Child = rawStack,
                Visibility = Visibility.Collapsed,
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(2, 0, 0, 0),
                Padding = new Thickness(10, 6, 10, 6),
                Margin = new Thickness(0, 6, 0, 2)
            };
            rawDiffPanel.SetResourceReference(Border.BackgroundProperty, "CardBackgroundBrush");
            rawDiffPanel.SetResourceReference(Border.BorderBrushProperty, "BorderSubtleBrush");
            contentStack.Children.Add(rawDiffPanel);
        }

        // Metadata line + subtle Magic badge
        var metaRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
        if (item.WasLlmPolished)
        {
            var magicLabel = new TextBlock
            {
                Text = "Polished",
                FontSize = 10,
                FontWeight = FontWeights.SemiBold
            };
            magicLabel.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
            var magicPill = new Border
            {
                Child = magicLabel,
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(5, 1, 5, 1),
                Margin = new Thickness(0, 0, 7, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            magicPill.SetResourceReference(Border.BackgroundProperty, "AccentSoftBrush");
            metaRow.Children.Add(magicPill);
        }

        var metaParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(item.AppDisplayName)) metaParts.Add(item.AppDisplayName);
        if (item.WordCount > 0) metaParts.Add(item.WordCount == 1 ? "1 word" : $"{item.WordCount} words");
        if (item.DurationSeconds >= 0.5) metaParts.Add($"{item.DurationSeconds:0.#}s");
        if (!string.IsNullOrWhiteSpace(item.ModelId)) metaParts.Add(item.ModelId);

        if (metaParts.Count > 0)
        {
            var metaText = new TextBlock
            {
                Text = string.Join(" · ", metaParts),
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center
            };
            metaText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            metaRow.Children.Add(metaText);
        }

        if (metaRow.Children.Count > 0)
            contentStack.Children.Add(metaRow);

        contentStack.MouseLeftButtonUp += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject d &&
                (FindAncestor<Button>(d) is not null || FindAncestor<TextBox>(d) is not null))
                return;
            _state.TextInsertion.CopyToClipboard(item.Text);
            if (Window.GetWindow(this) is Sout.App.Windows.MainWindow mw)
                mw.ShowToast("Copied to clipboard.");
        };

        // Inline edit panel (hidden until Edit button clicked; triggers EditLearningService on save)
        var editPanel = new StackPanel
        {
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(0, 6, 0, 2)
        };
        var editBox = new TextBox
        {
            Text = item.Text,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13,
            Padding = new Thickness(8, 6, 8, 6),
            MinHeight = 52
        };
        var editActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 6, 0, 0)
        };
        var saveEditBtn = new Button
        {
            Content = "Save",
            Padding = new Thickness(10, 4, 10, 4),
            Margin = new Thickness(0, 0, 6, 0),
            Cursor = Cursors.Hand
        };
        var cancelEditBtn = new Button
        {
            Content = "Cancel",
            Padding = new Thickness(10, 4, 10, 4),
            Cursor = Cursors.Hand
        };
        saveEditBtn.Click += (_, e) =>
        {
            e.Handled = true;
            var updated = editBox.Text?.Trim() ?? string.Empty;
            editPanel.Visibility = Visibility.Collapsed;
            if (string.IsNullOrEmpty(updated) || updated == item.Text) return;
            var learned = _state.UpdateTranscriptText(item.Id, updated);
            _lastHistorySignature = null;
            Refresh();
            if (Window.GetWindow(this) is Sout.App.Windows.MainWindow mw)
            {
                var toast = learned.Count > 0
                    ? $"Saved · Auto-learned: {string.Join(", ", learned)}"
                    : "Transcript updated.";
                mw.ShowToast(toast);
            }
        };
        cancelEditBtn.Click += (_, e) =>
        {
            e.Handled = true;
            editBox.Text = item.Text;
            editPanel.Visibility = Visibility.Collapsed;
        };
        editActions.Children.Add(saveEditBtn);
        editActions.Children.Add(cancelEditBtn);
        editPanel.Children.Add(editBox);
        editPanel.Children.Add(editActions);
        contentStack.Children.Add(editPanel);

        Grid.SetColumn(contentStack, 1);
        row.Children.Add(contentStack);

        // Hover-revealed sleek icon actions
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(12, 0, 0, 0),
            Opacity = 0,
            IsHitTestVisible = false
        };

        if (hasRawDiff && rawDiffPanel is not null)
        {
            var diffBtn = CreateRowIconButton(
                "M 2,5 H 14 M 2,9 H 10 M 2,13 H 12",
                "Compare raw vs. AI Polish");
            diffBtn.Click += (_, e) =>
            {
                e.Handled = true;
                rawDiffPanel.Visibility = rawDiffPanel.Visibility == Visibility.Visible
                    ? Visibility.Collapsed
                    : Visibility.Visible;
            };
            actions.Children.Add(diffBtn);
        }

        var editBtn = CreateRowIconButton(
            "M 2.5,11.5 L 2,14 L 4.5,13.5 L 13,5 L 11,3 Z",
            "Edit transcript & learn vocabulary");
        editBtn.Click += (_, e) =>
        {
            e.Handled = true;
            if (editPanel.Visibility == Visibility.Visible)
            {
                editPanel.Visibility = Visibility.Collapsed;
            }
            else
            {
                editBox.Text = item.Text;
                editPanel.Visibility = Visibility.Visible;
                editBox.Focus();
                editBox.CaretIndex = editBox.Text.Length;
            }
        };
        actions.Children.Add(editBtn);

        var reformatBtn = CreateRowIconButton(
            "M 8,1.5 L 9.6,6.4 L 14.5,8 L 9.6,9.6 L 8,14.5 L 6.4,9.6 L 1.5,8 L 6.4,6.4 Z",
            "Re-run AI Polish");
        reformatBtn.Click += async (_, e) =>
        {
            e.Handled = true;
            reformatBtn.IsEnabled = false;
            try
            {
                var (ok, msg) = await _state.ReformatTranscriptAsync(item.Id);
                if (Window.GetWindow(this) is Sout.App.Windows.MainWindow mw)
                    mw.ShowToast(msg);
                if (!ok) reformatBtn.IsEnabled = true;
            }
            catch
            {
                reformatBtn.IsEnabled = true;
            }
        };
        actions.Children.Add(reformatBtn);

        var copyBtn = CreateRowIconButton(
            "M 5,5 H 13 V 13 H 5 Z M 3,11 H 2 V 2 H 11 V 3",
            "Copy transcript");
        copyBtn.Click += (_, e) =>
        {
            e.Handled = true;
            _state.TextInsertion.CopyToClipboard(item.Text);
            if (Window.GetWindow(this) is Sout.App.Windows.MainWindow mw)
                mw.ShowToast("Copied to clipboard.");
        };
        actions.Children.Add(copyBtn);

        var delBtn = CreateRowIconButton(
            "M 3,4.5 H 13 M 5.5,4.5 V 3 H 10.5 V 4.5 M 4.5,4.5 L 5.2,13 H 10.8 L 11.5,4.5",
            "Delete transcript");
        delBtn.Click += (_, e) =>
        {
            e.Handled = true;
            var deleted = item;
            _state.History.Delete(deleted.Id);
            _lastHistorySignature = null;
            Refresh();
            if (Window.GetWindow(this) is Sout.App.Windows.MainWindow mw)
            {
                mw.ShowToast("Transcript deleted", "Undo", () =>
                {
                    _state.History.Add(deleted);
                    _lastHistorySignature = null;
                    Refresh();
                }, durationSeconds: 5.0);
            }
        };
        actions.Children.Add(delBtn);

        Grid.SetColumn(actions, 2);
        row.Children.Add(actions);

        var container = new Border
        {
            Child = row,
            Padding = new Thickness(10, 10, 10, 10),
            Margin = new Thickness(0, 0, 0, 2),
            CornerRadius = new CornerRadius(8),
            Background = Brushes.Transparent
        };

        container.MouseEnter += (_, _) =>
        {
            container.SetResourceReference(Border.BackgroundProperty, "CardHoverBrush");
            actions.Opacity = 1;
            actions.IsHitTestVisible = true;
        };
        container.MouseLeave += (_, _) =>
        {
            container.Background = Brushes.Transparent;
            actions.Opacity = 0;
            actions.IsHitTestVisible = false;
        };

        return container;
    }

    private Button CreateRowIconButton(string pathData, string tooltip)
    {
        var icon = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse(pathData),
            Width = 13,
            Height = 13,
            Stretch = Stretch.Uniform,
            StrokeThickness = 1.5,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round
        };
        icon.SetResourceReference(Shape.StrokeProperty, "TextSecondaryBrush");

        return new Button
        {
            Content = icon,
            Style = (Style)FindResource("IconButton"),
            Width = 28,
            Height = 28,
            Margin = new Thickness(2, 0, 0, 0),
            ToolTip = tooltip
        };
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

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        bool empty = string.IsNullOrEmpty(SearchBox.Text);
        SearchPlaceholder.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        ClearSearchBtn.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        _lastHistorySignature = null;
        RenderHistoryList();
    }

    private void ClearSearchBtn_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Text = "";
        SearchBox.Focus();
    }

    private void AppFilterCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingAppFilter) return;
        _selectedAppFilter = (AppFilterCombo.SelectedItem as ComboBoxItem)?.Tag as string;
        if (string.IsNullOrWhiteSpace(_selectedAppFilter)) _selectedAppFilter = null;
        _lastHistorySignature = null;
        RenderHistoryList();
    }

    private void ExportHistoryBtn_Click(object sender, RoutedEventArgs e)
    {
        var filtered = TranscriptBrowser.Filter(_state.History.Items, SearchBox.Text, _selectedAppFilter);
        if (filtered.Count == 0)
        {
            if (Window.GetWindow(this) is Sout.App.Windows.MainWindow mw)
                mw.ShowToast("No transcripts to export.");
            return;
        }

        var dlg = new SaveFileDialog
        {
            Filter = "Markdown (*.md)|*.md|Text (*.txt)|*.txt",
            FileName = $"sout-transcripts-{DateTime.Now:yyyy-MM-dd}.md"
        };
        if (dlg.ShowDialog() != true) return;

        var sb = new StringBuilder();
        sb.AppendLine("# Sout Transcripts");
        sb.AppendLine();
        foreach (var group in TranscriptBrowser.Group(filtered))
        {
            sb.AppendLine($"## {group.Header}");
            sb.AppendLine();
            foreach (var item in group.Items)
            {
                var app = string.IsNullOrWhiteSpace(item.AppDisplayName) ? "" : $" · {item.AppDisplayName}";
                sb.AppendLine($"- **{item.CreatedAt.LocalDateTime:h:mm tt}**{app}: {item.Text}");
            }
            sb.AppendLine();
        }

        File.WriteAllText(dlg.FileName, sb.ToString());
        if (Window.GetWindow(this) is Sout.App.Windows.MainWindow mw2)
            mw2.ShowToast($"Exported {filtered.Count} transcript{(filtered.Count == 1 ? "" : "s")}.");
    }

    private void SparklineCanvas_MouseMove(object sender, MouseEventArgs e)
    {
        if (_sparklineDays.Count == 0) return;
        double pos = e.GetPosition(SparklineCanvas).X;
        int idx = (int)Math.Round(pos / SparklineCanvas.Width * (_sparklineDays.Count - 1));
        RenderSparkline(Math.Clamp(idx, 0, _sparklineDays.Count - 1));
    }

    private void SparklineCanvas_MouseLeave(object sender, MouseEventArgs e) => RenderSparkline();

    private void RecordNowBtn_Click(object sender, RoutedEventArgs e) => _state.ToggleManualDictation();
}
