using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Sout.Core.App;
using Sout.Core.Settings;

namespace Sout.App.Windows;

public partial class FloatingIndicatorWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int QUNS_RUNNING_D3D_FULL_SCREEN = 3;
    private const int QUNS_PRESENTATION_MODE = 4;

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int pquns);

    private static bool IsFullscreenAppActive()
    {
        try
        {
            if (SHQueryUserNotificationState(out int state) == 0)
            {
                return state is QUNS_RUNNING_D3D_FULL_SCREEN or QUNS_PRESENTATION_MODE;
            }
        }
        catch { }
        return false;
    }

    // Shared status accents
    private static readonly SolidColorBrush FallbackAccentBrush = Frozen(0xFF, 0xE5, 0x4D, 0x2E);
    private static readonly SolidColorBrush DotMeetingRed = Frozen(0xFF, 0xF4, 0x3F, 0x5E);
    private static readonly SolidColorBrush DotSuccessGreen = Frozen(0xFF, 0x10, 0xB9, 0x81);
    private static readonly SolidColorBrush EditAmberBrush = Frozen(0xFF, 0xD9, 0x77, 0x06);

    // Dark theme pill palette
    private static readonly SolidColorBrush DarkBgHover = Frozen(0xFF, 0x24, 0x24, 0x21);
    private static readonly SolidColorBrush DarkBgIdle = Frozen(0xFA, 0x20, 0x20, 0x1D);
    private static readonly SolidColorBrush DarkBgListening = Frozen(0xFF, 0x24, 0x24, 0x21);
    private static readonly SolidColorBrush DarkBgListeningEdit = Frozen(0xF4, 0x1F, 0x1A, 0x14);
    private static readonly SolidColorBrush DarkBgNotice = Frozen(0xFF, 0x24, 0x24, 0x21);
    private static readonly SolidColorBrush DarkBgPreview = Frozen(0xFF, 0x24, 0x24, 0x21);
    private static readonly SolidColorBrush DarkBorderSubtle = Frozen(0x36, 0xFF, 0xFF, 0xFF);
    private static readonly SolidColorBrush DarkTextPrimary = Frozen(0xFF, 0xF3, 0xF5, 0xFA);
    private static readonly SolidColorBrush DarkTextMuted = Frozen(0xFF, 0xDD, 0xDA, 0xCE);
    private static readonly SolidColorBrush DarkIconMuted = Frozen(0xFF, 0xD4, 0xD4, 0xD8);
    private static readonly SolidColorBrush DarkDivider = Frozen(0x2E, 0xFF, 0xFF, 0xFF);

    // Light theme pill palette (Gallery Paper)
    private static readonly SolidColorBrush LightBgHover = Frozen(0xFF, 0xFF, 0xFA, 0xE8);
    private static readonly SolidColorBrush LightBgIdle = Frozen(0xFA, 0x20, 0x20, 0x1D);
    private static readonly SolidColorBrush LightBgListening = Frozen(0xFF, 0xFF, 0xFA, 0xE8);
    private static readonly SolidColorBrush LightBgListeningEdit = Frozen(0xF7, 0xFE, 0xF7, 0xEC);
    private static readonly SolidColorBrush LightBgNotice = Frozen(0xFF, 0xFF, 0xFA, 0xE8);
    private static readonly SolidColorBrush LightBgPreview = Frozen(0xFF, 0xFF, 0xFA, 0xE8);
    private static readonly SolidColorBrush LightBorderSubtle = Frozen(0x50, 0x20, 0x20, 0x1D);
    private static readonly SolidColorBrush LightTextPrimary = Frozen(0xFF, 0x14, 0x14, 0x13);
    private static readonly SolidColorBrush LightTextMuted = Frozen(0xFF, 0x5A, 0x59, 0x55);
    private static readonly SolidColorBrush LightIconMuted = Frozen(0xFF, 0x5A, 0x59, 0x55);
    private static readonly SolidColorBrush LightDivider = Frozen(0x24, 0x14, 0x14, 0x13);

    private static readonly IEasingFunction PillEase = CreateFrozenEase();

    private static IEasingFunction CreateFrozenEase()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        ease.Freeze();
        return ease;
    }

    private static SolidColorBrush Frozen(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    private readonly AppState _state;
    private readonly DispatcherTimer _meetingTimer;
    private readonly Action _stateChangedHandler;
    private readonly Action<float> _audioLevelHandler;
    private readonly System.Windows.Controls.Border[] _waveBarControls;
    private readonly double[] _barHeights = new double[9];
    private static readonly double[] BarWeights = { 0.42, 0.62, 0.80, 0.94, 1.0, 0.94, 0.80, 0.62, 0.42 };
    // Per-bar phase and speed offsets turn a uniform pulse into a travelling wave.
    private static readonly double[] BarPhase = { 0.0, 0.9, 1.7, 0.4, 2.2, 1.2, 2.8, 0.7, 1.9 };
    private static readonly double[] BarSpeed = { 0.86, 1.02, 0.94, 1.14, 1.0, 1.08, 0.90, 1.18, 0.96 };
    private volatile float _latestRms;
    private long _lastLevelTimestamp;
    private double _envelope;
    private double _wavePhase;
    private bool _renderHooked;
    private bool _isHovered;
    private bool? _isTopAnchored;
    private double _targetPillHeight = -1;
    private double _targetPillMinWidth = -1;
    private bool _pulseActive;
    private int _lastDisplayedSecond = -1;
    private long _lastRenderTimestamp;
    private bool _isClickThrough;
    private bool _isMouseDown;
    private bool _isDragging;
    private Point _dragStartScreen;
    private double _dragStartLeft;
    private double _dragStartTop;

    public FloatingIndicatorWindow(AppState state)
    {
        InitializeComponent();
        _state = state;
        _waveBarControls = new[] { Bar1, Bar2, Bar3, Bar4, Bar5, Bar6, Bar7, Bar8, Bar9 };
        Loaded += OnLoaded;

        _stateChangedHandler = () => Dispatcher.BeginInvoke(RefreshView);
        _audioLevelHandler = level =>
        {
            if (_state.Phase != AppPhase.Recording) return;
            _latestRms = level;
            _lastLevelTimestamp = Stopwatch.GetTimestamp();
        };

        _state.StateChanged += _stateChangedHandler;
        _state.AudioLevelChanged += _audioLevelHandler;

        _meetingTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _meetingTimer.Tick += (_, _) =>
        {
            if (_state.ActiveMeeting is not null && _state.Indicator.Kind == IndicatorKind.Idle)
            {
                RefreshView();
            }
            else
            {
                _meetingTimer.Stop();
            }
        };

        Closed += (_, _) =>
        {
            SetRenderLoopActive(false);
            SetProcessingPulse(false);
            _meetingTimer.Stop();
            _state.StateChanged -= _stateChangedHandler;
            _state.AudioLevelChanged -= _audioLevelHandler;
        };
    }

    public void RefreshTheme()
    {
        Dispatcher.BeginInvoke(RefreshView);
    }

    private static bool IsDarkMode() =>
        Application.Current is App app ? app.IsDarkTheme : true;

    private void SetRenderLoopActive(bool active)
    {
        if (active && !_renderHooked)
        {
            _lastDisplayedSecond = -1;
            _lastRenderTimestamp = Stopwatch.GetTimestamp();
            _renderHooked = true;
            CompositionTarget.Rendering += OnCompositionRendering;
        }
        else if (!active && _renderHooked)
        {
            _renderHooked = false;
            _lastDisplayedSecond = -1;
            _lastRenderTimestamp = 0;
            CompositionTarget.Rendering -= OnCompositionRendering;
            _latestRms = 0f;
            _envelope = 0.0;
            _lastLevelTimestamp = 0;
            Array.Clear(_barHeights);
        }
    }

    private void SetProcessingPulse(bool active)
    {
        if (active == _pulseActive) return;
        _pulseActive = active;
        if (active)
        {
            var anim = new DoubleAnimation(1.0, 0.30, TimeSpan.FromMilliseconds(650))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
            };
            StatusDot.BeginAnimation(OpacityProperty, anim);
        }
        else
        {
            StatusDot.BeginAnimation(OpacityProperty, null);
            StatusDot.Opacity = 1.0;
        }
    }

    private void AnimatePillGeometry(double targetHeight, double targetMinWidth, double cornerRadius, bool immediate = false)
    {
        PillBorder.CornerRadius = new CornerRadius(cornerRadius);

        if (immediate || _targetPillHeight < 0)
        {
            _targetPillHeight = targetHeight;
            _targetPillMinWidth = targetMinWidth;
            PillBorder.BeginAnimation(HeightProperty, null);
            PillBorder.BeginAnimation(MinWidthProperty, null);
            PillBorder.Height = targetHeight;
            PillBorder.MinWidth = targetMinWidth;
            return;
        }

        if (Math.Abs(_targetPillHeight - targetHeight) > 0.1)
        {
            _targetPillHeight = targetHeight;
            var hAnim = new DoubleAnimation(targetHeight, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = PillEase
            };
            PillBorder.BeginAnimation(HeightProperty, hAnim);
        }

        if (Math.Abs(_targetPillMinWidth - targetMinWidth) > 0.1)
        {
            _targetPillMinWidth = targetMinWidth;
            var wAnim = new DoubleAnimation(targetMinWidth, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = PillEase
            };
            PillBorder.BeginAnimation(MinWidthProperty, wAnim);
        }
    }

    /// <summary>
    /// Maps raw RMS to a 0..1 loudness with a perceptual (decibel) curve, so quiet speech at
    /// -40 dB still moves the bars instead of sitting on the floor.
    /// </summary>
    private static double LoudnessOf(float rms)
    {
        if (rms <= 0.00025f) return 0.0;
        double db = 20.0 * Math.Log10(rms);
        return Math.Clamp((db + 52.0) / 40.0, 0.0, 1.0);
    }

    private void OnCompositionRendering(object? sender, EventArgs e)
    {
        if (_state.Phase != AppPhase.Recording || WaveBars.Visibility != Visibility.Visible)
        {
            SetRenderLoopActive(false);
            return;
        }

        long now = Stopwatch.GetTimestamp();
        double dt = _lastRenderTimestamp > 0
            ? Math.Clamp((now - _lastRenderTimestamp) / (double)Stopwatch.Frequency, 0.001, 0.05)
            : 1.0 / 60.0;
        _lastRenderTimestamp = now;

        // Frame-rate independent animation (identical feel on 60Hz, 144Hz, and 240Hz monitors)
        _wavePhase += dt * 7.5;

        // Microphone RMS for speech is tiny (roughly 0.01-0.05), so a linear multiply left the
        // bars nearly flat. Map decibels to 0..1 instead: -52 dB is room noise, -12 dB is loud.
        double rawLevel = 0.0;
        if (_lastLevelTimestamp > 0)
        {
            double age = (now - _lastLevelTimestamp) / (double)Stopwatch.Frequency;
            if (age < 0.15) rawLevel = LoudnessOf(_latestRms);
        }

        // Fast attack so the bars snap to speech, slower release so they glide back down.
        double slew = 1.0 - Math.Exp(-dt * (rawLevel > _envelope ? 40.0 : 7.5));
        _envelope += (rawLevel - _envelope) * slew;

        // Idle breathing keeps silence from looking frozen while still reading as "quiet".
        double breath = 0.05 + 0.05 * (0.5 + 0.5 * Math.Sin(_wavePhase * 0.6));

        for (int i = 0; i < _waveBarControls.Length; i++)
        {
            // Two out-of-phase sines per bar make a travelling wave rather than a pulsing block.
            double p = _wavePhase * BarSpeed[i] + BarPhase[i];
            double ripple = Math.Clamp(
                0.58 + 0.36 * Math.Sin(p) + 0.24 * Math.Sin(p * 2.1 + 0.9),
                0.12, 1.15);
            double amp = _envelope * (0.55 + 0.45 * BarWeights[i]);
            double target = 3.5 + amp * ripple * 19.0 + breath;
            double smooth = 1.0 - Math.Exp(-dt * (target > _barHeights[i] ? 36.0 : 12.0));
            _barHeights[i] += (target - _barHeights[i]) * smooth;
            _waveBarControls[i].Height = Math.Clamp(_barHeights[i], 3.0, 24.0);
        }

        var elapsed = DateTimeOffset.Now - _state.RecordingStartedAt;
        if (elapsed.TotalSeconds >= 0)
        {
            int totalSec = (int)elapsed.TotalSeconds;
            if (totalSec != _lastDisplayedSecond)
            {
                _lastDisplayedSecond = totalSec;
                ElapsedText.Text = $"{totalSec / 60}:{totalSec % 60:00}";
            }
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)    {
        var hwnd = new WindowInteropHelper(this).Handle;
        int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
        SetWindowLong(hwnd, GWL_EXSTYLE, exStyle | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);

        UpdatePosition();
        RefreshView();
    }

    private Rect GetTargetWorkArea()
    {
        if (!_state.GeneralSettings.FollowActiveMonitor)
            return SystemParameters.WorkArea;

        try
        {
            var cursor = System.Windows.Forms.Cursor.Position;
            var screen = System.Windows.Forms.Screen.FromPoint(cursor);
            var wa = screen.WorkingArea;

            var source = PresentationSource.FromVisual(this);
            if (source?.CompositionTarget is { } target)
            {
                var transform = target.TransformFromDevice;
                var topLeft = transform.Transform(new Point(wa.Left, wa.Top));
                var bottomRight = transform.Transform(new Point(wa.Right, wa.Bottom));
                return new Rect(topLeft, bottomRight);
            }
        }
        catch
        {
            // Fallback to primary work area.
        }

        return SystemParameters.WorkArea;
    }

    private void UpdateClickThrough(bool clickThrough)
    {
        if (_isClickThrough == clickThrough) return;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
        int nextStyle = clickThrough
            ? (exStyle | WS_EX_TRANSPARENT)
            : (exStyle & ~WS_EX_TRANSPARENT);
        SetWindowLong(hwnd, GWL_EXSTYLE, nextStyle);
        _isClickThrough = clickThrough;
    }

    private void UpdatePosition()
    {
        if (_isDragging) return;
        var workArea = GetTargetWorkArea();
        var pos = _state.GeneralSettings.PillPosition;
        const double edgePad = 14;

        if (_state.GeneralSettings.CustomPillX is { } customX && _state.GeneralSettings.CustomPillY is { } customY)
        {
            Left = Math.Clamp(customX, workArea.Left, Math.Max(workArea.Left, workArea.Right - Width));
            Top = Math.Clamp(customY, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - Height));
            bool customTop = (Top + Height / 2.0) < (workArea.Top + workArea.Height / 2.0);
            RootGrid.VerticalAlignment = customTop ? VerticalAlignment.Top : VerticalAlignment.Bottom;
            RootGrid.HorizontalAlignment = HorizontalAlignment.Center;
            PillStack.VerticalAlignment = customTop ? VerticalAlignment.Top : VerticalAlignment.Bottom;
            PillStack.HorizontalAlignment = HorizontalAlignment.Center;
            PillBorder.HorizontalAlignment = HorizontalAlignment.Center;
            ApplyAnchorOrder(customTop);
            return;
        }

        switch (pos)
        {
            case FloatingPillPosition.TopCenter:
                Left = workArea.Left + (workArea.Width - Width) / 2.0;
                Top = workArea.Top + 4;
                RootGrid.VerticalAlignment = VerticalAlignment.Top;
                RootGrid.HorizontalAlignment = HorizontalAlignment.Center;
                PillStack.VerticalAlignment = VerticalAlignment.Top;
                PillStack.HorizontalAlignment = HorizontalAlignment.Center;
                PillBorder.HorizontalAlignment = HorizontalAlignment.Center;
                break;

            case FloatingPillPosition.TopRight:
                Left = workArea.Right - Width - edgePad;
                Top = workArea.Top + 4;
                RootGrid.VerticalAlignment = VerticalAlignment.Top;
                RootGrid.HorizontalAlignment = HorizontalAlignment.Right;
                PillStack.VerticalAlignment = VerticalAlignment.Top;
                PillStack.HorizontalAlignment = HorizontalAlignment.Right;
                PillBorder.HorizontalAlignment = HorizontalAlignment.Right;
                break;

            case FloatingPillPosition.BottomRight:
                Left = workArea.Right - Width - edgePad;
                Top = workArea.Bottom - Height;
                RootGrid.VerticalAlignment = VerticalAlignment.Bottom;
                RootGrid.HorizontalAlignment = HorizontalAlignment.Right;
                PillStack.VerticalAlignment = VerticalAlignment.Bottom;
                PillStack.HorizontalAlignment = HorizontalAlignment.Right;
                PillBorder.HorizontalAlignment = HorizontalAlignment.Right;
                break;

            default: // BottomCenter
                Left = workArea.Left + (workArea.Width - Width) / 2.0;
                Top = workArea.Bottom - Height;
                RootGrid.VerticalAlignment = VerticalAlignment.Bottom;
                RootGrid.HorizontalAlignment = HorizontalAlignment.Center;
                PillStack.VerticalAlignment = VerticalAlignment.Bottom;
                PillStack.HorizontalAlignment = HorizontalAlignment.Center;
                PillBorder.HorizontalAlignment = HorizontalAlignment.Center;
                break;
        }

        bool isTop = pos is FloatingPillPosition.TopCenter or FloatingPillPosition.TopRight;
        ApplyAnchorOrder(isTop);
    }

    private void ApplyAnchorOrder(bool isTop)
    {
        if (_isTopAnchored != isTop)
        {
            _isTopAnchored = isTop;
            PillStack.Children.Clear();
            if (isTop)
            {
                PreviewBubble.Margin = new Thickness(0, 8, 0, 0);
                PillStack.Children.Add(PillBorder);
                PillStack.Children.Add(PreviewBubble);
            }
            else
            {
                PreviewBubble.Margin = new Thickness(0, 0, 0, 8);
                PillStack.Children.Add(PreviewBubble);
                PillStack.Children.Add(PillBorder);
            }
        }
    }

    private Brush ResolveAccentBrush()
    {
        if (Application.Current?.Resources["AccentBrush"] is Brush b) return b;
        return FallbackAccentBrush;
    }

    private void RefreshView()
    {
        UpdatePosition();

        bool dark = IsDarkMode();
        var bgHover = dark ? DarkBgHover : LightBgHover;
        var bgIdle = dark ? DarkBgIdle : LightBgIdle;
        var bgListening = dark ? DarkBgListening : LightBgListening;
        var bgListeningEdit = dark ? DarkBgListeningEdit : LightBgListeningEdit;
        var bgNotice = dark ? DarkBgNotice : LightBgNotice;
        var borderSubtle = dark ? DarkBorderSubtle : LightBorderSubtle;

        PillText.Foreground = dark ? DarkTextPrimary : LightTextPrimary;
        ElapsedText.Foreground = dark ? DarkTextMuted : LightTextMuted;
        PreviewBubble.Background = dark ? DarkBgPreview : LightBgPreview;
        PreviewBubble.BorderBrush = borderSubtle;
        PreviewText.Foreground = dark ? DarkTextPrimary : LightTextPrimary;
        QuickActionsDivider.Background = dark ? DarkDivider : LightDivider;
        CancelIconText.Foreground = dark ? DarkIconMuted : LightIconMuted;
        CopyIconPath.Fill = dark ? DarkIconMuted : LightIconMuted;

        var ind = _state.Indicator;
        bool hasMeeting = _state.ActiveMeeting is not null;

        bool resting = ind.Kind == IndicatorKind.Idle && !hasMeeting && !_isHovered;
        RestWave.Visibility = resting ? Visibility.Visible : Visibility.Collapsed;
        PillMark.Visibility = resting ? Visibility.Collapsed : Visibility.Visible;
        PillText.MaxWidth = 300;
        bool needMeetingTick = hasMeeting && ind.Kind == IndicatorKind.Idle && _state.GeneralSettings.ShowsMeetingTime;
        if (needMeetingTick && !_meetingTimer.IsEnabled) _meetingTimer.Start();
        else if (!needMeetingTick && _meetingTimer.IsEnabled) _meetingTimer.Stop();

        if (ind.Kind == IndicatorKind.Idle && !hasMeeting)
        {
            SetRenderLoopActive(false);
            SetProcessingPulse(false);
            PreviewBubble.Visibility = Visibility.Collapsed;
            WaveBars.Visibility = Visibility.Collapsed;
            ElapsedText.Visibility = Visibility.Collapsed;
            QuickActionsPanel.Visibility = Visibility.Collapsed;
            StatusDot.Visibility = Visibility.Collapsed;

            bool hideForFullscreen = _state.GeneralSettings.HidePillInFullscreenApps && IsFullscreenAppActive();
            if (_state.GeneralSettings.HideFloatingIndicatorWhenIdle || hideForFullscreen)
            {
                UpdateClickThrough(true);
                PillBorder.Visibility = Visibility.Collapsed;
                return;
            }

            UpdateClickThrough(_state.GeneralSettings.ClickThroughPillWhenIdle);
            PillBorder.Visibility = Visibility.Visible;
            if (_isHovered)
            {
                AnimatePillGeometry(44, 196, 22);
                PillBorder.Background = bgHover;
                PillBorder.BorderBrush = ResolveAccentBrush();
                PillText.Text = $"Click to talk or hold {_state.GeneralSettings.Hotkeys.Dictation.DisplayString}";
            }
            else
            {
                AnimatePillGeometry(26, 72, 13);
                PillBorder.Background = bgIdle;
                PillBorder.BorderBrush = borderSubtle;
                PillText.Text = "";
            }
            return;
        }

        UpdateClickThrough(false);
        PillBorder.Visibility = Visibility.Visible;
        AnimatePillGeometry(46, 148, 23);
        PillBorder.BorderBrush = borderSubtle;

        if (ind.Kind == IndicatorKind.Idle && hasMeeting)
        {
            SetRenderLoopActive(false);
            SetProcessingPulse(false);
            PreviewBubble.Visibility = Visibility.Collapsed;
            WaveBars.Visibility = Visibility.Collapsed;
            ElapsedText.Visibility = Visibility.Collapsed;
            QuickActionsPanel.Visibility = Visibility.Collapsed;
            StatusDot.Visibility = Visibility.Visible;
            StatusDot.Fill = DotMeetingRed;
            PillBorder.Background = bgHover;
            var dur = _state.ActiveMeeting!.Duration;
            PillText.Text = _state.GeneralSettings.ShowsMeetingTime
                ? $"Meeting · {(int)dur.TotalMinutes:00}:{dur.Seconds:00}"
                : "Meeting recording";
            return;
        }

        var accentBrush = ResolveAccentBrush();

        switch (ind.Kind)
        {
            case IndicatorKind.Listening:
            case IndicatorKind.ListeningManual:
            case IndicatorKind.ListeningEdit:
                SetProcessingPulse(false);
                bool isEdit = ind.Kind == IndicatorKind.ListeningEdit;
                bool isManual = ind.Kind == IndicatorKind.ListeningManual;
                var waveBrush = isEdit ? EditAmberBrush : accentBrush;
                foreach (var bar in _waveBarControls) bar.Background = waveBrush;
                WaveBars.Visibility = Visibility.Visible;
                ElapsedText.Visibility = Visibility.Visible;
                PillText.MaxWidth = (isManual || _isHovered) ? 144 : 238;
                QuickActionsPanel.Visibility = (isManual || _isHovered) ? Visibility.Visible : Visibility.Collapsed;
                StatusDot.Visibility = Visibility.Collapsed;
                PillBorder.BorderBrush = borderSubtle;
                PillBorder.Background = isEdit ? bgListeningEdit : bgListening;
                if (isEdit)
                {
                    PillText.Text = _state.EditModeSelectionLength > 0
                        ? $"Edit · {_state.EditModeSelectionLength} chars"
                        : "Edit Mode";
                }
                else
                {
                    var translate = _state.GeneralSettings.TranslateToLanguage;
                    var profile = _state.ActiveAppProfileName;
                    var lang = _state.GeneralSettings.ActiveDictationLanguage;

                    if (!string.IsNullOrWhiteSpace(translate))
                        PillText.Text = $"Listening · → {translate}";
                    else if (!string.IsNullOrWhiteSpace(profile))
                        PillText.Text = $"Listening · {profile}";
                    else if (!string.IsNullOrWhiteSpace(lang) && !lang.Equals("auto", StringComparison.OrdinalIgnoreCase))
                        PillText.Text = $"Listening · {lang.ToUpperInvariant()}";
                    else
                        PillText.Text = "Listening";
                }
                if (_state.IsIncognito)
                    PillText.Text = "Incognito · " + PillText.Text;
                SetRenderLoopActive(true);

                if (!string.IsNullOrWhiteSpace(ind.PreviewText))
                {
                    PreviewText.Text = ind.PreviewText;
                    PreviewBubble.Visibility = Visibility.Visible;
                }
                else
                {
                    PreviewBubble.Visibility = Visibility.Collapsed;
                }
                break;

            case IndicatorKind.ProcessingTranscribing:
            case IndicatorKind.ProcessingFormatting:
                SetRenderLoopActive(false);
                PreviewBubble.Visibility = Visibility.Collapsed;
                WaveBars.Visibility = Visibility.Collapsed;
                ElapsedText.Visibility = Visibility.Collapsed;
                QuickActionsPanel.Visibility = Visibility.Collapsed;
                StatusDot.Visibility = Visibility.Visible;
                StatusDot.Fill = accentBrush;
                SetProcessingPulse(true);
                PillBorder.Background = bgHover;
                PillText.Text = ind.Message ?? (ind.Kind == IndicatorKind.ProcessingFormatting ? "Formatting…" : "Transcribing…");
                break;

            case IndicatorKind.Notice:
                SetRenderLoopActive(false);
                SetProcessingPulse(false);
                PreviewBubble.Visibility = Visibility.Collapsed;
                WaveBars.Visibility = Visibility.Collapsed;
                ElapsedText.Visibility = Visibility.Collapsed;
                QuickActionsPanel.Visibility = Visibility.Collapsed;
                StatusDot.Visibility = Visibility.Visible;
                StatusDot.Fill = ind.IsError ? DotMeetingRed : DotSuccessGreen;
                PillBorder.Background = bgNotice;
                PillText.Text = ind.Message ?? "";
                break;
        }
    }

    private void Pill_MouseEnter(object sender, MouseEventArgs e)
    {
        _isHovered = true;
        if (_state.Indicator.Kind is IndicatorKind.Idle or IndicatorKind.Listening or IndicatorKind.ListeningManual or IndicatorKind.ListeningEdit)
            RefreshView();
    }

    private void Pill_MouseLeave(object sender, MouseEventArgs e)
    {
        _isHovered = false;
        if (_state.Indicator.Kind is IndicatorKind.Idle or IndicatorKind.Listening or IndicatorKind.ListeningManual or IndicatorKind.ListeningEdit)
            RefreshView();
    }

    private void Pill_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _isMouseDown = true;
        _isDragging = false;
        _dragStartScreen = PointToScreen(e.GetPosition(this));
        _dragStartLeft = Left;
        _dragStartTop = Top;
        PillBorder.CaptureMouse();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!_isMouseDown || e.LeftButton != MouseButtonState.Pressed) return;

        var currentScreen = PointToScreen(e.GetPosition(this));
        double dx = currentScreen.X - _dragStartScreen.X;
        double dy = currentScreen.Y - _dragStartScreen.Y;
        if (!_isDragging && (Math.Abs(dx) > 5 || Math.Abs(dy) > 5))
        {
            _isDragging = true;
        }

        if (_isDragging)
        {
            var source = PresentationSource.FromVisual(this);
            double scaleX = source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
            double scaleY = source?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;
            Left = _dragStartLeft + dx / scaleX;
            Top = _dragStartTop + dy / scaleY;
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (!_isMouseDown) return;
        _isMouseDown = false;
        if (PillBorder.IsMouseCaptured) PillBorder.ReleaseMouseCapture();

        if (_isDragging)
        {
            _isDragging = false;
            var wa = GetTargetWorkArea();
            double snappedX = Math.Clamp(Left, wa.Left, Math.Max(wa.Left, wa.Right - Width));
            double snappedY = Math.Clamp(Top, wa.Top, Math.Max(wa.Top, wa.Bottom - Height));
            if (Math.Abs(snappedX - wa.Left) < 16) snappedX = wa.Left + 8;
            else if (Math.Abs((wa.Right - Width) - snappedX) < 16) snappedX = wa.Right - Width - 8;
            if (Math.Abs(snappedY - wa.Top) < 16) snappedY = wa.Top + 4;
            else if (Math.Abs((wa.Bottom - Height) - snappedY) < 16) snappedY = wa.Bottom - Height;

            Left = snappedX;
            Top = snappedY;
            _state.GeneralSettings.CustomPillX = snappedX;
            _state.GeneralSettings.CustomPillY = snappedY;
            _state.SaveGeneralSettings();
        }
        else
        {
            _state.ToggleManualDictation();
        }
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonUp(e);
        if (_state.GeneralSettings.CustomPillX.HasValue || _state.GeneralSettings.CustomPillY.HasValue)
        {
            _state.GeneralSettings.CustomPillX = null;
            _state.GeneralSettings.CustomPillY = null;
            _state.SaveGeneralSettings();
            UpdatePosition();
        }
    }

    private void CancelActionBtn_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        _state.CancelRecording();
    }

    private void CopyActionBtn_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        _ = _state.StopAndCopyOnlyAsync();
    }

    private void StopActionBtn_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        _state.ToggleManualDictation();
    }
}
