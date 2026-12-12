using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using Sout.Core.App;
using Sout.Core.Meetings;

namespace Sout.App.Views;

public partial class MeetingsView : UserControl
{
    private sealed record SpeakerTurn(Guid Id, MeetingTrack Track, double StartSeconds, string Text);
    private HashSet<Guid> _highlights = new();

    private readonly AppState _state;
    private readonly Action _stateChangedHandler;
    private readonly DispatcherTimer _liveTimer;
    private readonly DispatcherTimer _notesSaveTimer;
    private readonly DispatcherTimer _summarySaveTimer;

    private List<MeetingRecord> _records = new();
    private MeetingRecord? _selected;
    private IReadOnlyList<MeetingSegment> _selectedSegments = Array.Empty<MeetingSegment>();
    private List<SpeakerTurn> _selectedTurns = new();
    private bool _isSummaryEditMode;
    private bool _loadingDetail;
    private bool _subscribed;
    private double _smoothedYou;
    private double _smoothedThem;

    public MeetingsView(AppState state)
    {
        InitializeComponent();
        _state = state;
        _stateChangedHandler = () => Dispatcher.BeginInvoke(Refresh);

        _liveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _liveTimer.Tick += (_, _) => UpdateLiveElapsed();

        _notesSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(800) };
        _notesSaveTimer.Tick += (_, _) =>
        {
            _notesSaveTimer.Stop();
            SaveNotesNow();
        };

        _summarySaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(800) };
        _summarySaveTimer.Tick += (_, _) =>
        {
            _summarySaveTimer.Stop();
            SaveSummaryNow();
        };

        Loaded += (_, _) =>
        {
            if (!_subscribed)
            {
                _state.StateChanged += _stateChangedHandler;
                _state.MeetingRecorder.LevelsUpdated += OnMeetingLevelsUpdated;
                _subscribed = true;
            }
            SetSummaryMode(editMode: false);
            Refresh();
        };

        Unloaded += (_, _) =>
        {
            _liveTimer.Stop();
            _notesSaveTimer.Stop();
            _summarySaveTimer.Stop();
            if (_subscribed)
            {
                _state.StateChanged -= _stateChangedHandler;
                _state.MeetingRecorder.LevelsUpdated -= OnMeetingLevelsUpdated;
                _subscribed = false;
            }
        };
    }

    private void OnMeetingLevelsUpdated(float youRms, float themRms)
    {
        Dispatcher.BeginInvoke(() =>
        {
            // Gentle boost + smooth decay so quiet speech is still clearly visible
            double targetYou = Math.Clamp(Math.Sqrt(Math.Max(0, youRms)) * 1.9, 0, 1);
            double targetThem = Math.Clamp(Math.Sqrt(Math.Max(0, themRms)) * 1.9, 0, 1);

            _smoothedYou = targetYou > _smoothedYou ? targetYou : _smoothedYou * 0.72 + targetYou * 0.28;
            _smoothedThem = targetThem > _smoothedThem ? targetThem : _smoothedThem * 0.72 + targetThem * 0.28;

            if (YouMeterTrack.ActualWidth > 0)
                YouMeterFill.Width = Math.Max(0, YouMeterTrack.ActualWidth * _smoothedYou);
            if (ThemMeterTrack.ActualWidth > 0)
                ThemMeterFill.Width = Math.Max(0, ThemMeterTrack.ActualWidth * _smoothedThem);
        }, DispatcherPriority.Background);
    }

    private void UpdateLiveElapsed()
    {
        var active = _state.ActiveMeeting;
        if (active is null)
        {
            _liveTimer.Stop();
            return;
        }
        var elapsed = DateTimeOffset.Now - active.StartedAt;
        if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
        LiveElapsedText.Text = elapsed.TotalHours >= 1
            ? $"{(int)elapsed.TotalHours}:{elapsed.Minutes:00}:{elapsed.Seconds:00}"
            : $"{elapsed.Minutes:00}:{elapsed.Seconds:00}";
    }

    public void Refresh()
    {
        var templates = _state.MeetingTemplates.List();
        if (TemplateCombo.ItemsSource is null)
        {
            TemplateCombo.ItemsSource = templates;
            TemplateCombo.SelectedValuePath = "Id";
            TemplateCombo.SelectedValue = _state.MeetingSettings.TemplateId;
        }

        bool isLive = _state.ActiveMeeting is not null;
        LiveRecordingBanner.Visibility = isLive ? Visibility.Visible : Visibility.Collapsed;
        RecordMeetingBtn.IsEnabled = !isLive;
        if (isLive)
        {
            bool paused = _state.MeetingRecorder.IsPaused;
            PauseMeetingBtn.Content = paused ? "Resume" : "Pause";
            LiveMeetingStatusText.Text = paused
                ? "Meeting paused"
                : (_state.ActiveMeeting!.HasCallTrack ? "Recording You + Them" : "Recording You (mic)");
            LivePulseDot.Fill = paused
                ? (Brush)FindResource("WarningBrush")
                : new SolidColorBrush((Color)ColorConverter.ConvertFromString("#EF4444"));
            ThemMeterPanel.Visibility = _state.ActiveMeeting!.HasCallTrack ? Visibility.Visible : Visibility.Collapsed;
            UpdateLiveElapsed();
            if (!_liveTimer.IsEnabled) _liveTimer.Start();
        }
        else
        {
            _liveTimer.Stop();
            _smoothedYou = 0;
            _smoothedThem = 0;
            YouMeterFill.Width = 0;
            ThemMeterFill.Width = 0;
        }

        var query = MeetingSearchBox.Text?.Trim() ?? "";
        var all = _state.MeetingStore.ListRecords();
        _records = string.IsNullOrWhiteSpace(query)
            ? all.ToList()
            : all.Where(m => m.Title.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();

        var selectedId = _selected?.Id ?? _state.ActiveMeeting?.Id;

        _loadingDetail = true;
        try
        {
            var items = _records.Select(BuildMeetingListCard).ToList();
            MeetingsListBox.ItemsSource = items;

            if (_records.Count == 0)
            {
                MeetingsListBox.Visibility = Visibility.Collapsed;
                MeetingsListEmptyState.Visibility = Visibility.Visible;
                MeetingsListEmptyTitle.Text = string.IsNullOrWhiteSpace(query) ? "No meetings yet" : "No matching meetings";
                MeetingsListEmptyBody.Text = string.IsNullOrWhiteSpace(query)
                    ? "Click Record to capture your mic and system call audio."
                    : "Try a different search term.";
            }
            else
            {
                MeetingsListBox.Visibility = Visibility.Visible;
                MeetingsListEmptyState.Visibility = Visibility.Collapsed;
            }

            MeetingRecord? toSelect = null;
            if (selectedId.HasValue)
                toSelect = _records.FirstOrDefault(r => r.Id == selectedId.Value);
            toSelect ??= _records.FirstOrDefault();

            if (toSelect is not null)
            {
                int idx = _records.FindIndex(r => r.Id == toSelect.Id);
                if (idx >= 0) MeetingsListBox.SelectedIndex = idx;
                LoadMeetingDetail(toSelect);
            }
            else
            {
                _selected = null;
                DetailContentGrid.Visibility = Visibility.Collapsed;
                DetailEmptyState.Visibility = Visibility.Visible;
            }
        }
        finally
        {
            _loadingDetail = false;
        }
    }

    private ListBoxItem BuildMeetingListCard(MeetingRecord record)
    {
        var (dotBrushKey, statusLabel) = GetStatusStyle(record.Status);

        var card = new StackPanel { Margin = new Thickness(2, 2, 2, 2) };

        // Row 1: Status dot + Bold Title
        var topRow = new Grid();
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var dot = new Ellipse
        {
            Width = 7,
            Height = 7,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 7, 0),
            ToolTip = statusLabel
        };
        dot.SetResourceReference(Shape.FillProperty, dotBrushKey);
        Grid.SetColumn(dot, 0);
        topRow.Children.Add(dot);

        var title = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(record.Title) ? "Untitled Meeting" : record.Title,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        Grid.SetColumn(title, 1);
        topRow.Children.Add(title);
        card.Children.Add(topRow);

        // Row 2: Date + Duration pill + Dual-track icon
        var bottomRow = new DockPanel { Margin = new Thickness(14, 4, 0, 0) };

        // Right-aligned dual-track or mic icon
        var trackIcon = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse(record.HasCallTrack
                ? "M 2,8 A 6,6 0 0 1 14,8 V 11.5 A 1.5,1.5 0 0 1 12.5,13 H 11.5 V 8.5 H 14 M 2,8 V 11.5 A 1.5,1.5 0 0 0 3.5,13 H 4.5 V 8.5 H 2"
                : "M 8,2 A 2,2 0 0 1 10,4 V 7.5 A 2,2 0 0 1 6,7.5 V 4 A 2,2 0 0 1 8,2 Z M 4.5,7 A 3.5,3.5 0 0 0 11.5,7 M 8,10.5 V 13"),
            Width = 11,
            Height = 11,
            Stretch = Stretch.Uniform,
            StrokeThickness = 1.4,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = record.HasCallTrack ? "Dual-track (You + Them)" : "Microphone only"
        };
        trackIcon.SetResourceReference(Shape.StrokeProperty, "TextMutedBrush");
        DockPanel.SetDock(trackIcon, Dock.Right);
        bottomRow.Children.Add(trackIcon);

        // Duration pill
        var durText = new TextBlock
        {
            Text = FormatDurationCompact(record.Duration),
            FontSize = 10.5,
            FontWeight = FontWeights.Medium
        };
        durText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        var durPill = new Border
        {
            Child = durText,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(5, 1, 5, 1),
            Margin = new Thickness(6, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        durPill.SetResourceReference(Border.BackgroundProperty, "CardHoverBrush");
        DockPanel.SetDock(durPill, Dock.Right);
        bottomRow.Children.Add(durPill);

        var dateText = new TextBlock
        {
            Text = record.StartedAt.LocalDateTime.ToString("MMM d, h:mm tt"),
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        dateText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        bottomRow.Children.Add(dateText);

        card.Children.Add(bottomRow);

        return new ListBoxItem
        {
            Tag = record,
            Content = card,
            Padding = new Thickness(9, 8, 9, 8),
            Margin = new Thickness(0, 0, 0, 4)
        };
    }

    private static (string BrushKey, string Label) GetStatusStyle(MeetingStatus status) => status switch
    {
        MeetingStatus.Recording => ("DangerBrush", "Recording"),
        MeetingStatus.Paused => ("WarningBrush", "Paused"),
        MeetingStatus.Finishing => ("WarningBrush", "Transcribing…"),
        MeetingStatus.Summarizing => ("WarningBrush", "Summarizing…"),
        MeetingStatus.Done => ("SuccessBrush", "Ready"),
        MeetingStatus.SummaryFailed => ("DangerBrush", "Summary failed"),
        MeetingStatus.Interrupted => ("WarningBrush", "Interrupted"),
        MeetingStatus.NoSpeech => ("TextMutedBrush", "No speech detected"),
        _ => ("TextMutedBrush", "Not transcribed")
    };

    private static string FormatDurationCompact(TimeSpan duration)
    {
        if (duration < TimeSpan.Zero) duration = TimeSpan.Zero;
        if (duration.TotalHours >= 1) return $"{(int)duration.TotalHours}h {duration.Minutes:00}m";
        if (duration.TotalMinutes >= 1) return $"{(int)duration.TotalMinutes}m";
        return $"{Math.Max(1, (int)duration.TotalSeconds)}s";
    }

    private void LoadMeetingDetail(MeetingRecord record)
    {
        if (_selected?.Id != record.Id) HighlightsOnly.IsChecked = false;
        _selected = record;
        DetailEmptyState.Visibility = Visibility.Collapsed;
        DetailContentGrid.Visibility = Visibility.Visible;

        _loadingDetail = true;
        try
        {
            TitleBox.Text = record.Title;
            var (_, statusLabel) = GetStatusStyle(record.Status);
            MeetingMetaText.Text = $"{record.StartedAt.LocalDateTime:ddd, MMM d · h:mm tt} · {FormatDurationCompact(record.Duration)} · {statusLabel}" +
                                   (record.HasCallTrack ? " · Dual-track (You + Them)" : " · Mic only");
            TemplateCombo.SelectedValue = record.TemplateId;

            var summary = _state.MeetingStore.LoadSummary(record.Id);
            SummaryBox.Text = summary;
            RenderSummaryMarkdown(summary);
            SummarySavedText.Text = "";

            NotesBox.Text = _state.MeetingStore.LoadNotes(record.Id);
            NotesSavedText.Text = "";

            _selectedSegments = _state.MeetingStore.LoadSegments(record.Id);
            _selectedTurns = BuildSpeakerTurns(_selectedSegments);
            _highlights = _state.MeetingStore.LoadHighlights(record.Id);
            ShowTalkTime(record.HasCallTrack);
            RenderTranscriptTurns();

            DeleteMeetingMenuItem.IsEnabled = _state.ActiveMeeting?.Id != record.Id;
        }
        finally
        {
            _loadingDetail = false;
        }
    }

    private void ShowTalkTime(bool dual)
    {
        var (you, them) = MeetingReview.TalkSeconds(_selectedSegments);
        var total = you + them;
        TalkPanel.Visibility = total > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (total == 0) return;
        var share = (int)Math.Round(100 * you / total);
        TalkLabel.Text = dual
            ? $"Est. talk time   ·   You {FormatTimestamp(you)} ({share}%)   ·   Them {FormatTimestamp(them)} ({100 - share}%)"
            : $"Est. talk time   ·   {FormatTimestamp(total)}";
        TalkBar.Visibility = dual ? Visibility.Visible : Visibility.Collapsed;
        TalkBar.ColumnDefinitions[0].Width = new GridLength(you, GridUnitType.Star);
        TalkBar.ColumnDefinitions[1].Width = new GridLength(them, GridUnitType.Star);
    }

    private static List<SpeakerTurn> BuildSpeakerTurns(IReadOnlyList<MeetingSegment> segments)
    {
        var turns = new List<SpeakerTurn>();
        if (segments.Count == 0) return turns;

        var sorted = segments.OrderBy(s => s.AudioStartSample).ThenBy(s => s.Track).ToList();
        MeetingTrack? currentTrack = null;
        long turnStartSample = 0;
        Guid firstId = Guid.Empty;
        var parts = new List<string>();

        void Flush()
        {
            if (parts.Count == 0 || currentTrack is null) return;
            turns.Add(new SpeakerTurn(
                firstId,
                currentTrack.Value,
                turnStartSample / (double)MeetingTranscriptFormatter.SampleRate,
                string.Join(" ", parts)));
            parts.Clear();
        }

        foreach (var seg in sorted)
        {
            var txt = seg.Text?.Trim();
            if (string.IsNullOrWhiteSpace(txt)) continue;
            if (currentTrack != seg.Track || seg.AudioStartSample - turnStartSample >= 25L * MeetingTranscriptFormatter.SampleRate)
            {
                Flush();
                firstId = seg.Id;
                currentTrack = seg.Track;
                turnStartSample = seg.AudioStartSample;
            }
            parts.Add(txt);
        }
        Flush();
        return turns;
    }

    private void RenderTranscriptTurns()
    {
        TranscriptTurnsPanel.Children.Clear();
        if (_selected is null) return;

        var query = TranscriptSearchBox.Text?.Trim() ?? "";
        var starred = _selectedTurns.Count(t => _highlights.Contains(t.Id));
        HighlightsOnly.Content = $"Highlights only ({starred})";
        CopyHighlights.IsEnabled = starred > 0;
        var only = HighlightsOnly.IsChecked == true;
        var filtered = _selectedTurns.Where(t => (!only || _highlights.Contains(t.Id)) &&
            t.Text.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();

        if (_selectedTurns.Count == 0)
        {
            TranscriptCountText.Text = "";
            var empty = new TextBlock
            {
                Text = _state.ActiveMeeting?.Id == _selected.Id
                    ? "Recording in progress. The speaker transcript will appear here after you stop recording."
                    : "No transcript segments for this meeting yet.",
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(8, 16, 8, 16)
            };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            TranscriptTurnsPanel.Children.Add(empty);
            return;
        }

        TranscriptCountText.Text = !only && string.IsNullOrWhiteSpace(query)
            ? $"{_selectedTurns.Count} turn{(_selectedTurns.Count == 1 ? "" : "s")}"
            : $"{filtered.Count} of {_selectedTurns.Count} turns";

        if (filtered.Count == 0)
        {
            var noMatch = new TextBlock
            {
                Text = only && starred == 0 ? "Show all turns and select ☆ to save a highlight." : $"No turns match \"{query}\".",
                TextWrapping = TextWrapping.Wrap,
                FontSize = 13,
                Margin = new Thickness(8, 16, 8, 16)
            };
            noMatch.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            TranscriptTurnsPanel.Children.Add(noMatch);
            return;
        }

        bool hasCallTrack = _selected.HasCallTrack;
        foreach (var turn in filtered)
        {
            TranscriptTurnsPanel.Children.Add(BuildSpeakerTurnRow(turn, hasCallTrack));
        }
    }

    private UIElement BuildSpeakerTurnRow(SpeakerTurn turn, bool hasCallTrack)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel();
        var headerRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };

        if (hasCallTrack)
        {
            bool isYou = turn.Track == MeetingTrack.You;
            var speakerLabel = new TextBlock
            {
                Text = isYou ? "You" : "Them",
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold
            };
            speakerLabel.SetResourceReference(TextBlock.ForegroundProperty, isYou ? "AccentBrush" : "TextPrimaryBrush");

            var pill = new Border
            {
                Child = speakerLabel,
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 1.5, 6, 1.5),
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            pill.SetResourceReference(Border.BackgroundProperty, isYou ? "AccentSoftBrush" : "CardHoverBrush");
            headerRow.Children.Add(pill);
        }

        var ts = new TextBlock
        {
            Text = FormatTimestamp(turn.StartSeconds),
            FontFamily = new FontFamily("Consolas"),
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center
        };
        ts.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        headerRow.Children.Add(ts);
        var saved = _highlights.Contains(turn.Id);
        var star = new Button { Content = saved ? "★" : "☆", FontSize = 16,
            Style = (Style)FindResource("IconButton"), Width = 26, Height = 26,
            Margin = new Thickness(6, 0, 0, 0), ToolTip = saved ? "Remove highlight" : "Save highlight" };
        star.SetResourceReference(Control.ForegroundProperty, saved ? "AccentBrush" : "TextSecondaryBrush");
        star.Click += (_, _) =>
        {
            if (_selected is null) return;
            var next = new HashSet<Guid>(_highlights);
            if (!next.Add(turn.Id)) next.Remove(turn.Id);
            try { _state.MeetingStore.SaveHighlights(_selected.Id, next); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                NotifyMeeting("Could not save highlights. Check folder permissions and disk space.");
                return;
            }
            _highlights = next;
            RenderTranscriptTurns();
        };
        headerRow.Children.Add(star);

        left.Children.Add(headerRow);

        var body = new TextBlock
        {
            Text = turn.Text,
            FontSize = 13.5,
            LineHeight = 20,
            TextWrapping = TextWrapping.Wrap
        };
        body.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        left.Children.Add(body);

        Grid.SetColumn(left, 0);
        grid.Children.Add(left);

        var copyIcon = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M 5,5 H 13 V 13 H 5 Z M 3,11 H 2 V 2 H 11 V 3"),
            Width = 12,
            Height = 12,
            Stretch = Stretch.Uniform,
            StrokeThickness = 1.5,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        };
        copyIcon.SetResourceReference(Shape.StrokeProperty, "TextSecondaryBrush");

        var copyBtn = new Button
        {
            Content = copyIcon,
            Style = (Style)FindResource("IconButton"),
            Width = 26,
            Height = 26,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(10, 0, 0, 0),
            ToolTip = "Copy turn",
            Opacity = 0,
            IsHitTestVisible = false
        };
        copyBtn.Click += (_, _) =>
        {
            _state.TextInsertion.CopyToClipboard(turn.Text);
            if (Window.GetWindow(this) is Sout.App.Windows.MainWindow mw)
                mw.ShowToast("Copied speaker turn.");
        };
        Grid.SetColumn(copyBtn, 1);
        grid.Children.Add(copyBtn);

        var container = new Border
        {
            Child = grid,
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(10, 8, 8, 8),
            Margin = new Thickness(0, 0, 0, 4),
            Background = Brushes.Transparent
        };
        container.MouseEnter += (_, _) =>
        {
            container.SetResourceReference(Border.BackgroundProperty, "CardHoverBrush");
            copyBtn.Opacity = 1;
            copyBtn.IsHitTestVisible = true;
        };
        container.MouseLeave += (_, _) =>
        {
            container.Background = Brushes.Transparent;
            copyBtn.Opacity = 0;
            copyBtn.IsHitTestVisible = false;
        };

        return container;
    }

    private static string FormatTimestamp(double seconds)
    {
        if (seconds < 0) seconds = 0;
        var ts = TimeSpan.FromSeconds(seconds);
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours}:{ts.Minutes:00}:{ts.Seconds:00}"
            : $"{ts.Minutes:00}:{ts.Seconds:00}";
    }

    private void SetSummaryMode(bool editMode)
    {
        _isSummaryEditMode = editMode;
        SummaryReaderContainer.Visibility = editMode ? Visibility.Collapsed : Visibility.Visible;
        SummaryBox.Visibility = editMode ? Visibility.Visible : Visibility.Collapsed;

        StyleModeButton(SummaryReadModeBtn, !editMode);
        StyleModeButton(SummaryEditModeBtn, editMode);

        if (!editMode)
            RenderSummaryMarkdown(SummaryBox.Text);
    }

    private static void StyleModeButton(Button btn, bool active)
    {
        if (active)
        {
            btn.SetResourceReference(Control.BackgroundProperty, "CardBackgroundBrush");
            btn.SetResourceReference(Control.ForegroundProperty, "TextPrimaryBrush");
            btn.FontWeight = FontWeights.SemiBold;
        }
        else
        {
            btn.Background = Brushes.Transparent;
            btn.SetResourceReference(Control.ForegroundProperty, "TextMutedBrush");
            btn.FontWeight = FontWeights.Normal;
        }
    }

    private void RenderSummaryMarkdown(string markdown)
    {
        SummaryReaderPanel.Children.Clear();

        if (string.IsNullOrWhiteSpace(markdown))
        {
            var empty = new TextBlock
            {
                Text = "No summary yet. Choose a template above and click Summarize, or switch to Edit to write your own.",
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 8, 0, 8)
            };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            SummaryReaderPanel.Children.Add(empty);
            return;
        }

        var lines = markdown.Replace("\r\n", "\n").Split('\n');
        bool firstBlock = true;

        foreach (var rawLine in lines)
        {
            var line = rawLine.TrimEnd();
            if (string.IsNullOrWhiteSpace(line)) continue;

            if (line.StartsWith("### ", StringComparison.Ordinal))
            {
                var h3 = new TextBlock
                {
                    Text = line[4..].Trim(),
                    FontSize = 14,
                    FontWeight = FontWeights.SemiBold,
                    Margin = new Thickness(0, firstBlock ? 0 : 12, 0, 4)
                };
                h3.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
                SummaryReaderPanel.Children.Add(h3);
            }
            else if (line.StartsWith("## ", StringComparison.Ordinal) || line.StartsWith("# ", StringComparison.Ordinal))
            {
                var text = line.StartsWith("## ", StringComparison.Ordinal) ? line[3..].Trim() : line[2..].Trim();
                var h2 = new TextBlock
                {
                    Text = text,
                    FontSize = 15.5,
                    FontWeight = FontWeights.SemiBold,
                    Margin = new Thickness(0, firstBlock ? 0 : 16, 0, 6)
                };
                h2.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
                SummaryReaderPanel.Children.Add(h2);
            }
            else if (line.TrimStart().StartsWith("- [ ] ", StringComparison.Ordinal) ||
                     line.TrimStart().StartsWith("- [x] ", StringComparison.OrdinalIgnoreCase))
            {
                var trimmed = line.TrimStart();
                bool isChecked = trimmed.StartsWith("- [x] ", StringComparison.OrdinalIgnoreCase);
                var body = trimmed[6..].Trim();

                var row = new Grid { Margin = new Thickness(4, 3, 0, 3) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var box = new Border
                {
                    Width = 14,
                    Height = 14,
                    CornerRadius = new CornerRadius(3),
                    BorderThickness = new Thickness(1.2),
                    Margin = new Thickness(0, 3, 9, 0),
                    VerticalAlignment = VerticalAlignment.Top
                };
                if (isChecked)
                {
                    box.SetResourceReference(Border.BackgroundProperty, "AccentBrush");
                    box.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
                    box.Child = new TextBlock
                    {
                        Text = "✓",
                        FontSize = 9.5,
                        FontWeight = FontWeights.Bold,
                        Foreground = Brushes.White,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                }
                else
                {
                    box.Background = Brushes.Transparent;
                    box.SetResourceReference(Border.BorderBrushProperty, "TextMutedBrush");
                }
                Grid.SetColumn(box, 0);
                row.Children.Add(box);

                var tb = BuildFormattedTextBlock(body, 13.5);
                if (isChecked) tb.Opacity = 0.7;
                Grid.SetColumn(tb, 1);
                row.Children.Add(tb);

                SummaryReaderPanel.Children.Add(row);
            }
            else if (line.TrimStart().StartsWith("- ", StringComparison.Ordinal) ||
                     line.TrimStart().StartsWith("* ", StringComparison.Ordinal))
            {
                var body = line.TrimStart()[2..].Trim();
                var row = new Grid { Margin = new Thickness(6, 2.5, 0, 2.5) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var bullet = new TextBlock
                {
                    Text = "•",
                    FontSize = 13.5,
                    Margin = new Thickness(0, 0, 8, 0),
                    VerticalAlignment = VerticalAlignment.Top
                };
                bullet.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
                Grid.SetColumn(bullet, 0);
                row.Children.Add(bullet);

                var tb = BuildFormattedTextBlock(body, 13.5);
                Grid.SetColumn(tb, 1);
                row.Children.Add(tb);

                SummaryReaderPanel.Children.Add(row);
            }
            else
            {
                var p = BuildFormattedTextBlock(line.Trim(), 13.5);
                p.Margin = new Thickness(0, 2, 0, 6);
                SummaryReaderPanel.Children.Add(p);
            }

            firstBlock = false;
        }
    }

    private static TextBlock BuildFormattedTextBlock(string text, double fontSize)
    {
        var tb = new TextBlock
        {
            FontSize = fontSize,
            LineHeight = 20,
            TextWrapping = TextWrapping.Wrap
        };
        tb.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

        int idx = 0;
        while (idx < text.Length)
        {
            int boldStart = text.IndexOf("**", idx, StringComparison.Ordinal);
            if (boldStart < 0)
            {
                tb.Inlines.Add(new Run(text[idx..]));
                break;
            }
            if (boldStart > idx)
                tb.Inlines.Add(new Run(text[idx..boldStart]));

            int boldEnd = text.IndexOf("**", boldStart + 2, StringComparison.Ordinal);
            if (boldEnd < 0)
            {
                tb.Inlines.Add(new Run(text[boldStart..]));
                break;
            }

            tb.Inlines.Add(new Run(text[(boldStart + 2)..boldEnd]) { FontWeight = FontWeights.SemiBold });
            idx = boldEnd + 2;
        }

        return tb;
    }

    private void RecordMeetingBtn_Click(object sender, RoutedEventArgs e)
    {
        var rec = _state.StartMeeting();
        _selected = rec;
        MeetingTabs.SelectedIndex = 1; // Focus Notes while recording
        Refresh();
    }

    private void PauseMeetingBtn_Click(object sender, RoutedEventArgs e) => _state.PauseOrResumeMeeting();

    private async void StopMeetingBtn_Click(object sender, RoutedEventArgs e)
    {
        StopMeetingBtn.IsEnabled = false;
        try
        {
            var finished = await _state.StopMeetingAndProcessAsync();
            if (finished is not null)
            {
                _selected = finished;
                MeetingTabs.SelectedIndex = 0;
                SetSummaryMode(editMode: false);
            }
        }
        finally
        {
            StopMeetingBtn.IsEnabled = true;
            Refresh();
        }
    }

    private void MeetingsListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingDetail) return;
        if (MeetingsListBox.SelectedItem is ListBoxItem item && item.Tag is MeetingRecord rec)
        {
            LoadMeetingDetail(rec);
        }
    }

    private void MeetingSearchBox_TextChanged(object sender, TextChangedEventArgs e) => Refresh();

    private void TitleBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_selected is null || string.IsNullOrWhiteSpace(TitleBox.Text)) return;
        var trimmed = TitleBox.Text.Trim();
        if (string.Equals(_selected.Title, trimmed, StringComparison.Ordinal)) return;
        _selected.Title = trimmed;
        _selected.TitleSource = "user";
        _state.MeetingStore.SaveRecord(_selected);
        Refresh();
    }

    private void NotesBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loadingDetail || _selected is null) return;
        NotesSavedText.Text = "Saving…";
        _notesSaveTimer.Stop();
        _notesSaveTimer.Start();
    }

    private void NotesBox_LostFocus(object sender, RoutedEventArgs e)
    {
        _notesSaveTimer.Stop();
        SaveNotesNow();
    }

    private void SaveNotesNow()
    {
        if (_selected is null) return;
        _state.MeetingStore.SaveNotes(_selected.Id, NotesBox.Text);
        NotesSavedText.Text = "Saved";
    }

    private void SummaryBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loadingDetail || _selected is null) return;
        SummarySavedText.Text = "Saving…";
        _summarySaveTimer.Stop();
        _summarySaveTimer.Start();
    }

    private void SummaryBox_LostFocus(object sender, RoutedEventArgs e)
    {
        _summarySaveTimer.Stop();
        SaveSummaryNow();
    }

    private void SaveSummaryNow()
    {
        if (_selected is null) return;
        _state.MeetingStore.SaveSummary(_selected.Id, SummaryBox.Text);
        _selected.SummaryEditedAt = DateTimeOffset.Now;
        _state.MeetingStore.SaveRecord(_selected);
        SummarySavedText.Text = "Saved";
        if (!_isSummaryEditMode)
            RenderSummaryMarkdown(SummaryBox.Text);
    }

    private void SummaryReadModeBtn_Click(object sender, RoutedEventArgs e) => SetSummaryMode(editMode: false);

    private void SummaryEditModeBtn_Click(object sender, RoutedEventArgs e)
    {
        SetSummaryMode(editMode: true);
        SummaryBox.Focus();
    }

    private void TranscriptSearchBox_TextChanged(object sender, TextChangedEventArgs e) => RenderTranscriptTurns();

    private void NotifyMeeting(string message) => (Window.GetWindow(this) as Sout.App.Windows.MainWindow)?.ShowToast(message);

    private void HighlightsOnly_Click(object sender, RoutedEventArgs e) => RenderTranscriptTurns();

    private void CopyHighlights_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is not { } meeting) return;
        var quotes = _selectedTurns.Where(t => _highlights.Contains(t.Id)).Select(t =>
            $"[{FormatTimestamp(t.StartSeconds)}] {(meeting.HasCallTrack ? t.Track + ": " : "")}{t.Text}");
        _state.TextInsertion.CopyToClipboard(meeting.Title + Environment.NewLine + string.Join(Environment.NewLine, quotes));
        NotifyMeeting("Copied all highlights with timestamps.");
    }

    private void CopyTranscriptBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null) return;
        var formatted = MeetingTranscriptFormatter.FormatTurns(_selectedSegments, _selected.HasCallTrack);
        if (string.IsNullOrWhiteSpace(formatted))
        {
            if (Window.GetWindow(this) is Sout.App.Windows.MainWindow mwEmpty)
                mwEmpty.ShowToast("No transcript to copy yet.");
            return;
        }
        _state.TextInsertion.CopyToClipboard(formatted);
        if (Window.GetWindow(this) is Sout.App.Windows.MainWindow mw)
            mw.ShowToast("Copied full transcript.");
    }

    private async void RegenerateBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null) return;
        var tplId = TemplateCombo.SelectedValue as string ?? "general";
        RegenerateBtn.IsEnabled = false;
        RegenerateBtn.Content = "Summarizing…";
        try
        {
            await _state.RegenerateMeetingSummaryAsync(_selected.Id, tplId);
            MeetingTabs.SelectedIndex = 0;
            SetSummaryMode(editMode: false);
            Refresh();
        }
        finally
        {
            RegenerateBtn.Content = "Summarize";
            RegenerateBtn.IsEnabled = true;
        }
    }

    private async void ExtractActionsBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null) return;
        ExtractActionsBtn.IsEnabled = false;
        ExtractActionsBtn.Content = "Extracting…";
        try
        {
            await _state.RegenerateMeetingSummaryAsync(_selected.Id, "action-items");
            MeetingTabs.SelectedIndex = 0;
            SetSummaryMode(editMode: false);
            Refresh();
            if (Window.GetWindow(this) is Sout.App.Windows.MainWindow mw)
                mw.ShowToast("Decisions & Action Items extracted.");
        }
        finally
        {
            ExtractActionsBtn.Content = "Actions";
            ExtractActionsBtn.IsEnabled = true;
        }
    }

    private void ExportMenuBtn_Click(object sender, RoutedEventArgs e)
    {
        if (ExportMenuBtn.ContextMenu is null) return;
        ExportMenuBtn.ContextMenu.PlacementTarget = ExportMenuBtn;
        ExportMenuBtn.ContextMenu.IsOpen = true;
    }

    private void MoreMenuBtn_Click(object sender, RoutedEventArgs e)
    {
        if (MoreMenuBtn.ContextMenu is null) return;
        DeleteMeetingMenuItem.IsEnabled = _selected is not null && _state.ActiveMeeting?.Id != _selected.Id;
        MoreMenuBtn.ContextMenu.PlacementTarget = MoreMenuBtn;
        MoreMenuBtn.ContextMenu.IsOpen = true;
    }

    private void RenameMeetingMenu_Click(object sender, RoutedEventArgs e)
    {
        TitleBox.Focus();
        TitleBox.SelectAll();
    }

    private void CopyMarkdownMenu_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null) return;
        var md = MeetingTranscriptFormatter.ExportMarkdown(
            _selected,
            _state.MeetingStore.LoadSummary(_selected.Id),
            _state.MeetingStore.LoadNotes(_selected.Id),
            _state.MeetingStore.LoadSegments(_selected.Id));
        _state.TextInsertion.CopyToClipboard(md);
        if (Window.GetWindow(this) is Sout.App.Windows.MainWindow mw)
            mw.ShowToast("Copied meeting Markdown to clipboard.");
    }

    private void VaultExportBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null) return;
        var folder = _state.MeetingSettings.MarkdownExportFolder;
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            var dlg = new OpenFolderDialog
            {
                Title = "Select Obsidian vault or Markdown export folder"
            };
            if (dlg.ShowDialog() != true) return;
            folder = dlg.FolderName;
            _state.MeetingSettings.MarkdownExportFolder = folder;
            _state.SaveMeetingSettings();
        }

        var md = MeetingTranscriptFormatter.ExportMarkdown(
            _selected,
            _state.MeetingStore.LoadSummary(_selected.Id),
            _state.MeetingStore.LoadNotes(_selected.Id),
            _state.MeetingStore.LoadSegments(_selected.Id));
        var fileName = MeetingTranscriptFormatter.BuildSafeExportFileName(_selected);
        var fullPath = System.IO.Path.Combine(folder, fileName);
        File.WriteAllText(fullPath, md);

        if (Window.GetWindow(this) is Sout.App.Windows.MainWindow mw)
            mw.ShowToast($"Saved {fileName} to vault.");
    }

    private void Subtitles_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null) return;
        var subtitles = MeetingReview.Subtitles(_selectedSegments, _selected.HasCallTrack);
        if (subtitles.Length == 0) { NotifyMeeting("No timed transcript to export yet."); return; }
        var dialog = new SaveFileDialog
        {
            Filter = "SubRip subtitles (*.srt)|*.srt", DefaultExt = ".srt",
            FileName = System.IO.Path.ChangeExtension(MeetingTranscriptFormatter.BuildSafeExportFileName(_selected), ".srt")
        };
        if (dialog.ShowDialog() != true) return;
        try
        {
            File.WriteAllText(dialog.FileName, subtitles);
            NotifyMeeting("Exported subtitles.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            NotifyMeeting("Could not save subtitles. Try another folder.");
        }
    }

    private void ExportBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null) return;
        var dlg = new SaveFileDialog
        {
            Filter = "Markdown (*.md)|*.md",
            FileName = MeetingTranscriptFormatter.BuildSafeExportFileName(_selected)
        };
        if (dlg.ShowDialog() == true)
        {
            var md = MeetingTranscriptFormatter.ExportMarkdown(
                _selected,
                _state.MeetingStore.LoadSummary(_selected.Id),
                _state.MeetingStore.LoadNotes(_selected.Id),
                _state.MeetingStore.LoadSegments(_selected.Id));
            File.WriteAllText(dlg.FileName, md);
            if (Window.GetWindow(this) is Sout.App.Windows.MainWindow mw)
                mw.ShowToast("Exported meeting to Markdown.");
        }
    }

    private void DeleteMeetingBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null) return;
        if (_state.ActiveMeeting?.Id == _selected.Id) return;

        var res = MessageBox.Show(
            $"Delete \"{_selected.Title}\"? This permanently removes its recording, transcript, notes, and summary.",
            "Delete meeting",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (res != MessageBoxResult.Yes) return;

        var deletedTitle = _selected.Title;
        _state.MeetingStore.DeleteMeeting(_selected.Id);
        _selected = null;
        Refresh();
        if (Window.GetWindow(this) is Sout.App.Windows.MainWindow mw)
            mw.ShowToast($"Deleted \"{deletedTitle}\".");
    }
}
