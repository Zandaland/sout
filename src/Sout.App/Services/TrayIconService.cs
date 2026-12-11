using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Sout.Core.App;
using Sout.Core.SpeechModels;

namespace Sout.App.Services;

public sealed class TrayIconService : IDisposable
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    private readonly AppState _state;
    private readonly NotifyIcon _notifyIcon;
    private readonly Icon _trayIcon;
    private readonly Icon _recordingIcon;
    private readonly Icon _processingIcon;
    private readonly Icon _meetingIcon;
    private readonly ContextMenuStrip _menu;
    private readonly Action _stateChangedHandler;
    private int _currentBadgeState = -1;

    private static readonly (string Code, string Label)[] DictationLanguages =
    {
        ("auto", "Auto-detect"),
        ("en", "English"),
        ("es", "Spanish"),
        ("fr", "French"),
        ("de", "German"),
        ("it", "Italian"),
        ("pt", "Portuguese"),
        ("ja", "Japanese"),
        ("ko", "Korean"),
        ("zh", "Chinese"),
        ("ar", "Arabic"),
        ("hi", "Hindi"),
        ("nl", "Dutch"),
        ("pl", "Polish"),
        ("tr", "Turkish"),
        ("ru", "Russian"),
    };

    private static readonly (string Value, string Label)[] TranslateTargets =
    {
        ("", "Off"),
        ("English", "English"),
        ("Spanish", "Spanish"),
        ("French", "French"),
        ("German", "German"),
        ("Italian", "Italian"),
        ("Portuguese", "Portuguese"),
        ("Japanese", "Japanese"),
        ("Korean", "Korean"),
        ("Chinese", "Chinese"),
        ("Arabic", "Arabic"),
        ("Hindi", "Hindi"),
    };

    public TrayIconService(AppState state, Action onOpen, Action onQuit)
    {
        _state = state;
        _trayIcon = CreateWaveformIcon();
        _recordingIcon = CreateBadgedIcon(_trayIcon, Color.FromArgb(0xFF, 0xE5, 0x4D, 0x2E));
        _processingIcon = CreateBadgedIcon(_trayIcon, Color.FromArgb(0xFF, 0xD9, 0x77, 0x06));
        _meetingIcon = CreateBadgedIcon(_trayIcon, Color.FromArgb(0xFF, 0xF4, 0x3F, 0x5E));

        _menu = new ContextMenuStrip
        {
            ShowImageMargin = false,
            ShowCheckMargin = true,
            Font = new Font("Segoe UI", 9.5f, FontStyle.Regular)
        };

        var statusItem = new ToolStripMenuItem("● Ready") { Enabled = false };
        var openItem = new ToolStripMenuItem("Open Sout", null, (_, _) => onOpen());
        var dictateItem = new ToolStripMenuItem("Start Dictation", null, (_, _) => _state.ToggleManualDictation());
        var pasteItem = new ToolStripMenuItem("Paste Last Transcript", null, (_, _) => _ = _state.PasteLastTranscriptAsync());
        var meetingItem = new ToolStripMenuItem("Start Meeting", null, (_, _) =>
        {
            if (_state.ActiveMeeting is null) _state.StartMeeting();
            else _ = _state.StopMeetingAndProcessAsync();
        });
        var langMenu = new ToolStripMenuItem("Dictation Language");
        var translateMenu = new ToolStripMenuItem("Speak-to-Translate");
        var quitItem = new ToolStripMenuItem("Quit Sout", null, (_, _) => onQuit());

        _menu.Items.Add(statusItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(openItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(dictateItem);
        _menu.Items.Add(pasteItem);
        _menu.Items.Add(meetingItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(langMenu);
        _menu.Items.Add(translateMenu);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(quitItem);

        ApplyMenuTheme();

        _menu.Opening += (_, _) =>
        {
            ApplyMenuTheme();

            // Live status header
            statusItem.Text = BuildStatusHeader();

            // Dynamic action labels & active shortcut hints
            dictateItem.Text = _state.Phase == AppPhase.Recording ? "Stop Dictation" : "Start Dictation";
            dictateItem.ShortcutKeyDisplayString = _state.GeneralSettings.Hotkeys.ToggleDictation?.DisplayString
                ?? _state.GeneralSettings.Hotkeys.Dictation.DisplayString;

            pasteItem.ShortcutKeyDisplayString = _state.GeneralSettings.Hotkeys.PasteLastTranscript.DisplayString;

            meetingItem.Text = _state.ActiveMeeting is not null ? "Stop Meeting" : "Start Meeting";

            // Languages submenu
            langMenu.DropDownItems.Clear();
            var activeLang = _state.GeneralSettings.ActiveDictationLanguage ?? "auto";
            foreach (var (code, label) in DictationLanguages)
            {
                var item = new ToolStripMenuItem(label)
                {
                    Checked = activeLang.Equals(code, StringComparison.OrdinalIgnoreCase)
                };
                item.Click += (_, _) => _state.SetActiveDictationLanguage(code);
                langMenu.DropDownItems.Add(item);
            }

            // Translate submenu
            translateMenu.DropDownItems.Clear();
            var activeTarget = _state.GeneralSettings.TranslateToLanguage ?? "";
            translateMenu.Text = string.IsNullOrWhiteSpace(activeTarget)
                ? "Speak-to-Translate"
                : $"Speak-to-Translate (→ {activeTarget})";
            foreach (var (value, label) in TranslateTargets)
            {
                var item = new ToolStripMenuItem(label)
                {
                    Checked = activeTarget.Equals(value, StringComparison.OrdinalIgnoreCase)
                };
                item.Click += (_, _) => _state.SetTranslateToLanguage(value);
                translateMenu.DropDownItems.Add(item);
            }

            StyleSubmenuColors(langMenu);
            StyleSubmenuColors(translateMenu);
        };

        _notifyIcon = new NotifyIcon
        {
            Icon = _trayIcon,
            Text = "Sout — Local Dictation",
            Visible = true,
            ContextMenuStrip = _menu
        };
        _notifyIcon.DoubleClick += (_, _) => onOpen();
        _stateChangedHandler = () =>
        {
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher is not null && !dispatcher.HasShutdownStarted)
                dispatcher.BeginInvoke(UpdateTrayVisualState);
        };
        _state.StateChanged += _stateChangedHandler;
        UpdateTrayVisualState();
    }

    private void UpdateTrayVisualState()
    {
        int nextState;
        Icon nextIcon;
        string tooltip;

        if (_state.Phase == AppPhase.Recording)
        {
            nextState = 1;
            nextIcon = _recordingIcon;
            tooltip = "Sout — Recording…";
        }
        else if (_state.Phase is AppPhase.Transcribing or AppPhase.DownloadingModel or AppPhase.Loading)
        {
            nextState = 2;
            nextIcon = _processingIcon;
            tooltip = "Sout — Processing…";
        }
        else if (_state.ActiveMeeting is not null)
        {
            nextState = 3;
            nextIcon = _meetingIcon;
            tooltip = "Sout — Recording Meeting";
        }
        else
        {
            nextState = 0;
            nextIcon = _trayIcon;
            tooltip = "Sout — Local Dictation";
        }

        if (nextState != _currentBadgeState)
        {
            _currentBadgeState = nextState;
            _notifyIcon.Icon = nextIcon;
            _notifyIcon.Text = tooltip;
        }
    }

    private static bool IsDarkMode() =>
        System.Windows.Application.Current is App app ? app.IsDarkTheme : true;

    private string BuildStatusHeader()
    {
        if (_state.ActiveMeeting is { } meeting)
        {
            var d = meeting.Duration;
            return $"● Meeting · {(int)d.TotalMinutes:00}:{d.Seconds:00}";
        }

        var loaded = _state.Transcription.LoadedModel;
        var selected = loaded ?? AsrModelCatalog.FindById(_state.GeneralSettings.SelectedAsrModelId);
        var modelName = selected?.DisplayName ?? "No model";

        return _state.Phase switch
        {
            AppPhase.Recording => "● Recording…",
            AppPhase.Transcribing => "● Transcribing…",
            AppPhase.DownloadingModel => "● Downloading model…",
            AppPhase.Loading => "● Loading model…",
            AppPhase.Ready => $"● Ready · {modelName}",
            _ => loaded is not null ? $"● Ready · {modelName}" : $"○ Idle · {modelName}"
        };
    }

    private void ApplyMenuTheme()
    {
        bool dark = IsDarkMode();
        var renderer = new TrayMenuRenderer(dark);
        _menu.Renderer = renderer;
        _menu.BackColor = dark ? Color.FromArgb(0x1C, 0x1C, 0x1B) : Color.FromArgb(0xFA, 0xF8, 0xF4);
        _menu.ForeColor = dark ? Color.FromArgb(0xF2, 0xF2, 0xF0) : Color.FromArgb(0x14, 0x14, 0x13);

        foreach (ToolStripItem item in _menu.Items)
        {
            item.ForeColor = item.Enabled
                ? _menu.ForeColor
                : (dark ? Color.FromArgb(0x9A, 0x9A, 0x95) : Color.FromArgb(0x6E, 0x6D, 0x68));
        }
    }

    private void StyleSubmenuColors(ToolStripMenuItem parent)
    {
        bool dark = IsDarkMode();
        if (parent.DropDown is ToolStripDropDownMenu dd)
        {
            dd.ShowImageMargin = false;
            dd.ShowCheckMargin = true;
            dd.BackColor = _menu.BackColor;
            dd.ForeColor = _menu.ForeColor;
            dd.Renderer = _menu.Renderer;
        }
        foreach (ToolStripItem sub in parent.DropDownItems)
        {
            sub.ForeColor = _menu.ForeColor;
        }
    }

    private sealed class TrayMenuRenderer : ToolStripProfessionalRenderer
    {
        private readonly bool _dark;
        private readonly Color _bg;
        private readonly Color _hover;
        private readonly Color _border;
        private readonly Color _sep;
        private readonly Color _text;
        private readonly Color _muted;

        public TrayMenuRenderer(bool dark) : base(new TrayColorTable(dark))
        {
            _dark = dark;
            _bg = dark ? Color.FromArgb(0x1C, 0x1C, 0x1B) : Color.FromArgb(0xFA, 0xF8, 0xF4);
            _hover = dark ? Color.FromArgb(0x2B, 0x2B, 0x29) : Color.FromArgb(0xE8, 0xE5, 0xDD);
            _border = dark ? Color.FromArgb(0x36, 0x36, 0x33) : Color.FromArgb(0xD8, 0xD4, 0xCB);
            _sep = dark ? Color.FromArgb(0x2E, 0x2E, 0x2B) : Color.FromArgb(0xE2, 0xDF, 0xD7);
            _text = dark ? Color.FromArgb(0xF2, 0xF2, 0xF0) : Color.FromArgb(0x14, 0x14, 0x13);
            _muted = dark ? Color.FromArgb(0x9A, 0x9A, 0x95) : Color.FromArgb(0x6E, 0x6D, 0x68);
        }

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            using var brush = new SolidBrush(_bg);
            e.Graphics.FillRectangle(brush, e.AffectedBounds);
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            using var pen = new Pen(_border, 1);
            var rect = new Rectangle(0, 0, e.AffectedBounds.Width - 1, e.AffectedBounds.Height - 1);
            e.Graphics.DrawRectangle(pen, rect);
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            var rect = new Rectangle(4, 1, e.Item.Width - 8, e.Item.Height - 2);
            if (e.Item.Selected && e.Item.Enabled)
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using var path = RoundedRect(rect, 5);
                using var brush = new SolidBrush(_hover);
                e.Graphics.FillPath(brush, path);
            }
            else
            {
                using var brush = new SolidBrush(_bg);
                e.Graphics.FillRectangle(brush, e.Item.ContentRectangle);
            }
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            int y = e.Item.Height / 2;
            using var pen = new Pen(_sep, 1);
            e.Graphics.DrawLine(pen, 10, y, e.Item.Width - 10, y);
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? _text : _muted;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            var r = e.ImageRectangle;
            using var pen = new Pen(_dark ? Color.FromArgb(0xE5, 0x4D, 0x2E) : Color.FromArgb(0xE5, 0x4D, 0x2E), 1.8f);
            e.Graphics.DrawLines(pen, new[]
            {
                new Point(r.Left + 3, r.Top + r.Height / 2),
                new Point(r.Left + r.Width / 2 - 1, r.Bottom - 4),
                new Point(r.Right - 3, r.Top + 4)
            });
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = _muted;
            base.OnRenderArrow(e);
        }

        private static GraphicsPath RoundedRect(Rectangle bounds, int radius)
        {
            int d = radius * 2;
            var path = new GraphicsPath();
            path.AddArc(bounds.Left, bounds.Top, d, d, 180, 90);
            path.AddArc(bounds.Right - d, bounds.Top, d, d, 270, 90);
            path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
            path.AddArc(bounds.Left, bounds.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }

    private sealed class TrayColorTable : ProfessionalColorTable
    {
        private readonly Color _bg;
        private readonly Color _hover;
        private readonly Color _border;

        public TrayColorTable(bool dark)
        {
            _bg = dark ? Color.FromArgb(0x1C, 0x1C, 0x1B) : Color.FromArgb(0xFA, 0xF8, 0xF4);
            _hover = dark ? Color.FromArgb(0x2B, 0x2B, 0x29) : Color.FromArgb(0xE8, 0xE5, 0xDD);
            _border = dark ? Color.FromArgb(0x36, 0x36, 0x33) : Color.FromArgb(0xD8, 0xD4, 0xCB);
        }

        public override Color ToolStripDropDownBackground => _bg;
        public override Color ImageMarginGradientBegin => _bg;
        public override Color ImageMarginGradientMiddle => _bg;
        public override Color ImageMarginGradientEnd => _bg;
        public override Color MenuBorder => _border;
        public override Color MenuItemBorder => Color.Transparent;
        public override Color MenuItemSelected => _hover;
        public override Color MenuItemSelectedGradientBegin => _hover;
        public override Color MenuItemSelectedGradientEnd => _hover;
        public override Color SeparatorDark => _border;
        public override Color SeparatorLight => _bg;
    }

    private static Icon CreateWaveformIcon()
    {
        try
        {
            var streamInfo = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/Sout.ico"));
            if (streamInfo?.Stream is not null)
            {
                using var s = streamInfo.Stream;
                return new Icon(s, new Size(32, 32));
            }
        }
        catch { }

        try
        {
            var exePath = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exePath))
            {
                var extracted = Icon.ExtractAssociatedIcon(exePath);
                if (extracted is not null) return extracted;
            }
        }
        catch { }

        return SystemIcons.Application;
    }

    private static Icon CreateBadgedIcon(Icon baseIcon, Color badgeColor)
    {
        try
        {
            using var bmp = new Bitmap(32, 32);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawIcon(baseIcon, new Rectangle(0, 0, 32, 32));

                // Draw crisp status dot in bottom-right corner with dark ring for contrast
                using var ringBrush = new SolidBrush(Color.FromArgb(0xEE, 0x12, 0x12, 0x12));
                g.FillEllipse(ringBrush, 18, 18, 13, 13);
                using var dotBrush = new SolidBrush(badgeColor);
                g.FillEllipse(dotBrush, 20, 20, 9, 9);
            }
            IntPtr hIcon = bmp.GetHicon();
            try
            {
                using var temp = Icon.FromHandle(hIcon);
                return (Icon)temp.Clone();
            }
            finally
            {
                DestroyIcon(hIcon);
            }
        }
        catch
        {
            return (Icon)baseIcon.Clone();
        }
    }

    public void Dispose()
    {
        _state.StateChanged -= _stateChangedHandler;
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _menu.Dispose();
        _recordingIcon.Dispose();
        _processingIcon.Dispose();
        _meetingIcon.Dispose();
        _trayIcon.Dispose();
    }
}
