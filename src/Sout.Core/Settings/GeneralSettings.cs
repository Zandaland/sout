using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using Microsoft.Win32;
using Sout.Core.Dictation;
using Sout.Core.Privacy;
using Sout.Core.Shared;

namespace Sout.Core.Settings;

public enum AppAppearance
{
    System,
    Light,
    Dark
}

public enum AppAccentColor
{
    Vermilion,
    Cobalt,
    Forest,
    Ochre,
    Graphite,
    Teal,
    Violet = Teal // Accept the old name in saved settings.
}

public enum TextInsertionMode
{
    ClipboardPaste,
    DirectUnicodeTyping
}

public enum FloatingPillPosition
{
    BottomCenter,
    TopCenter,
    BottomRight,
    TopRight
}

public enum VadSensitivity
{
    Low,
    Balanced,
    High
}

public enum ModelUnloadTimeout
{
    Never,
    Immediately,
    After2Minutes,
    After5Minutes,
    After15Minutes,
    After1Hour
}

public enum OnboardingProgress
{
    NotStarted,
    SpeakReached,
    TypeAnywhereReached,
    Finished
}

public enum UpdateChannel
{
    Stable,
    Tip
}

public sealed class GeneralSettings
{
    // Audio & VAD
    public string? PreferredInputDeviceId { get; set; }
    public string? PreferredInputDeviceName { get; set; }
    public bool SoundFeedbackEnabled { get; set; } = true;
    public VadSensitivity VadSensitivity { get; set; } = VadSensitivity.Balanced;
    public bool AutoDuckSystemAudio { get; set; } = false;
    public int AutoDuckVolumePercent { get; set; } = 15;
    public bool EnableAudioPreRoll { get; set; } = false;

    // Shortcuts & Insertion
    public HotkeyBindings Hotkeys { get; set; } = HotkeyBindings.CreateDefault();
    public bool AutoSubmitEnabled { get; set; } = false;
    public bool AppendTrailingSpace { get; set; } = false;
    public TextInsertionMode InsertionMode { get; set; } = TextInsertionMode.ClipboardPaste;
    public int ClipboardRestoreDelayMs { get; set; } = 450; // 0 = keep pasted text on clipboard
    public bool VoiceCommandsEnabled { get; set; } = true;
    public bool FilterHallucinationsEnabled { get; set; } = true;
    public bool RemoveFillerWordsEnabled { get; set; } = false;

    // Floating Indicator
    public bool LiveTranscriptionPreviewEnabled { get; set; } = true;
    public bool HideFloatingIndicatorWhenIdle { get; set; } = false;
    public FloatingPillPosition PillPosition { get; set; } = FloatingPillPosition.BottomCenter;
    public bool FollowActiveMonitor { get; set; } = true;
    public bool ShowsMeetingTime { get; set; } = true;
    public double? CustomPillX { get; set; }
    public double? CustomPillY { get; set; }
    public bool ClickThroughPillWhenIdle { get; set; } = false;
    public bool HidePillInFullscreenApps { get; set; } = true;

    // Speech Model & Languages
    public string SelectedAsrModelId { get; set; } = "cohere-transcribe-2.0";
    public List<string> PreferredLanguages { get; set; } = new() { "en" };
    public string ActiveDictationLanguage { get; set; } = "auto";
    public string TranslateToLanguage { get; set; } = "";
    public ModelUnloadTimeout ModelUnloadTimeout { get; set; } = ModelUnloadTimeout.After5Minutes;
    public bool UnloadModelOnTrayMinimize { get; set; } = false;
    /// <summary>Null for legacy settings files written before the versioned migration existed.</summary>
    public int? SettingsVersion { get; set; }

    // App / System / Windows Native
    public AppAppearance Appearance { get; set; } = AppAppearance.Dark;
    public const AppAccentColor DefaultAccent = AppAccentColor.Teal; // Songbird yellow uses the legacy settings key.
    public AppAccentColor AccentColor { get; set; } = DefaultAccent;
    public bool EnableWindowsMica { get; set; } = true;
    public bool LaunchAtLogin { get; set; } = false;
    public bool StartMinimizedToTray { get; set; } = false;
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public bool CommandLineAccessEnabled { get; set; } = false;
    public UpdateChannel UpdateChannel { get; set; } = UpdateChannel.Stable;
    public bool AutomaticallyChecksForUpdates { get; set; } = true;
    public string UpdateRepoSlug { get; set; } = "Zandaland/sout";

    // Onboarding & Internal State
    public OnboardingProgress OnboardingProgress { get; set; } = OnboardingProgress.NotStarted;
    public bool MagicFormatNudgeDismissed { get; set; } = false;

    // Privacy
    public PrivacySettings Privacy { get; set; } = new();
}

public enum MeetingAudioRetention
{
    UntilTranscript,
    SevenDays,
    ThirtyDays
}

public enum MeetingSummaryModelChoice
{
    Automatic,
    ApiEndpoint
}

public sealed class MeetingSettings
{
    public string TemplateId { get; set; } = "general";
    public string? TranscriptModelId { get; set; } = null; // null = same as dictation
    public MeetingAudioRetention AudioRetention { get; set; } = MeetingAudioRetention.SevenDays;
    public MeetingSummaryModelChoice SummaryModel { get; set; } = MeetingSummaryModelChoice.Automatic;
    public string ApiSummaryModelId { get; set; } = "";
    public string? MarkdownExportFolder { get; set; }
}

/// <summary>An app whose dictation is never written to history or stats.</summary>
public sealed class IncognitoAppRule
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string ProcessName { get; set; } = "";
    public string DisplayName { get; set; } = "";
}

/// <summary>
/// Per-app incognito rules and automatic redaction of card numbers, e-mail addresses, and
/// phone numbers before cloud AI Polish and before history storage.
/// </summary>
public sealed class PrivacySettings
{
    public bool RedactBeforeCloud { get; set; } = true;
    public bool RedactInHistory { get; set; } = true;
    public bool RedactCardNumbers { get; set; } = true;
    public bool RedactEmailAddresses { get; set; } = true;
    public bool RedactPhoneNumbers { get; set; } = true;
    public bool IncognitoInPrivateWindows { get; set; } = true;

    public List<IncognitoAppRule> IncognitoApps { get; set; } = CreateDefaultRules();

    /// <summary>Redaction kinds the user currently wants detected.</summary>
    [JsonIgnore]
    public RedactionTargets Targets
    {
        get
        {
            var targets = RedactionTargets.None;
            if (RedactCardNumbers) targets |= RedactionTargets.CardNumbers;
            if (RedactEmailAddresses) targets |= RedactionTargets.EmailAddresses;
            if (RedactPhoneNumbers) targets |= RedactionTargets.PhoneNumbers;
            return targets;
        }
    }

    [JsonIgnore]
    public RedactionTargets CloudTargets => RedactBeforeCloud ? Targets : RedactionTargets.None;

    [JsonIgnore]
    public RedactionTargets HistoryTargets => RedactInHistory ? Targets : RedactionTargets.None;

    /// <summary>True when dictation into this app must never be persisted.</summary>
    public bool IsIncognito(string? processName, string? windowTitle = null)
        => IsExcludedApp(processName) ||
           (IncognitoInPrivateWindows && LooksLikePrivateWindow(windowTitle));

    public bool IsExcludedApp(string? processName)
    {
        var target = NormalizeProcessName(processName);
        if (target.Length == 0) return false;
        foreach (var rule in IncognitoApps)
        {
            if (string.IsNullOrWhiteSpace(rule.ProcessName)) continue;
            foreach (var part in rule.ProcessName.Split(new[] { ',', ';', '|' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (NormalizeProcessName(part).Equals(target, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return false;
    }

    private static bool LooksLikePrivateWindow(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return false;
        return title.Contains("incognito", StringComparison.OrdinalIgnoreCase) ||
               title.Contains("inprivate", StringComparison.OrdinalIgnoreCase) ||
               title.Contains("private browsing", StringComparison.OrdinalIgnoreCase) ||
               title.Contains("private window", StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeProcessName(string? raw)
    {
        var s = (raw ?? "").Trim();
        if (s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            s = s[..^4];
        return s.Trim();
    }

    private static List<IncognitoAppRule> CreateDefaultRules()
    {
        string[] defaults =
        {
            "1Password", "Bitwarden", "LastPass", "Dashlane", "KeePass", "KeePassXC",
            "Enpass", "NordPass", "Keeper", "RoboForm", "Proton Pass", "ProtonPass"
        };
        var rules = new List<IncognitoAppRule>(defaults.Length);
        foreach (var name in defaults)
            rules.Add(new IncognitoAppRule { ProcessName = name, DisplayName = name });
        return rules;
    }
}

public sealed class JsonFileStore<T> : IDisposable where T : class, new()
{
    private readonly string _path;
    private readonly object _gate = new();
    private readonly System.Threading.Timer _debounceTimer;
    private T? _pendingValue;
    private bool _disposed;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    public JsonFileStore(string path)
    {
        _path = path;
        _debounceTimer = new System.Threading.Timer(_ => Flush(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public T Load()
    {
        lock (_gate)
        {
            if (!File.Exists(_path)) return new T();
            try
            {
                var json = File.ReadAllText(_path);
                return JsonSerializer.Deserialize<T>(json, JsonOptions) ?? new T();
            }
            catch
            {
                return new T();
            }
        }
    }

    public void Save(T value)
    {
        lock (_gate)
        {
            _pendingValue = null;
            if (!_disposed) _debounceTimer.Change(Timeout.Infinite, Timeout.Infinite);
            SaveCoreLocked(value);
        }
    }

    public void SaveDebounced(T value, int delayMs = 750)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                SaveCoreLocked(value);
                return;
            }
            _pendingValue = value;
            _debounceTimer.Change(delayMs, Timeout.Infinite);
        }
    }

    public void Flush()
    {
        lock (_gate)
        {
            if (_pendingValue is null) return;
            var toWrite = _pendingValue;
            _pendingValue = null;
            try { SaveCoreLocked(toWrite); } catch { }
        }
    }

    private void SaveCoreLocked(T value)
    {
        var dir = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var json = JsonSerializer.Serialize(value, JsonOptions);
        var temp = _path + ".tmp";
        File.WriteAllText(temp, json);
        File.Move(temp, _path, overwrite: true);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _debounceTimer.Change(Timeout.Infinite, Timeout.Infinite);
            if (_pendingValue is not null)
            {
                var toWrite = _pendingValue;
                _pendingValue = null;
                try { SaveCoreLocked(toWrite); } catch { }
            }
        }
        _debounceTimer.Dispose();
    }
}

public sealed class LaunchAtLoginService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Sout";

    public bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(ValueName) is string val && !string.IsNullOrWhiteSpace(val);
        }
        catch
        {
            return false;
        }
    }

    public void SetEnabled(bool enabled, string? executablePath = null)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key is null) return;
            if (enabled)
            {
                var exe = executablePath ?? Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(exe))
                {
                    key.SetValue(ValueName, $"\"{exe}\" --background");
                }
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }
        }
        catch
        {
            // Ignore registry errors in restricted environments.
        }
    }
}
