using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime;
using System.Threading;
using System.Threading.Tasks;
using Sout.Core.Audio;
using Sout.Core.Dictation;
using Sout.Core.Library;
using Sout.Core.MagicFormat;
using Sout.Core.Meetings;
using Sout.Core.Privacy;
using Sout.Core.Settings;
using Sout.Core.Shared;
using Sout.Core.SpeechModels;

namespace Sout.Core.App;

public enum AppPhase
{
    NeedsModel,
    DownloadingModel,
    Loading,
    Ready,
    Recording,
    Transcribing,
    Error
}

public enum IndicatorKind
{
    Idle,
    Listening,
    ListeningManual,
    ListeningEdit,
    ProcessingTranscribing,
    ProcessingFormatting,
    Notice
}

public sealed record FloatingIndicatorState(
    IndicatorKind Kind,
    string? PreviewText = null,
    string? Message = null,
    bool IsError = false
);

public enum DictationDestination
{
    SystemInsertion,
    EditRewrite,
    OnboardingPractice
}

/// <summary>
/// Central state machine orchestrating dictation, Edit Mode, speech models, Magic Format, Meetings, and settings.
/// </summary>
public sealed class AppState : IDisposable
{
    public const string AppVersion = "0.1.5-beta";

    public AppPaths Paths { get; }
    public AppLogger Logger { get; }
    public ICredentialVault Vault { get; }
    public JsonFileStore<GeneralSettings> GeneralSettingsStore { get; }
    public JsonFileStore<LlmSettings> LlmSettingsStore { get; }
    public JsonFileStore<MeetingSettings> MeetingSettingsStore { get; }
    public PromptFileStore PromptFileStore { get; }
    public LaunchAtLoginService LaunchAtLogin { get; }
    public HistoryStore History { get; }
    public DictationStatsStore Stats { get; }
    public AudioDeviceService AudioDevices { get; }
    public IAudioCaptureService AudioCapture { get; }
    public ISystemAudioDucker AudioDucker { get; }
    public ModelManager Models { get; }
    public ITranscriptionService Transcription { get; }
    public IGlobalHotkeyService Hotkeys { get; }
    public ITextInsertionService TextInsertion { get; }
    public ISoundFeedbackService Sounds { get; }
    public LocalLlmModelManager LocalLlmModels { get; }
    public LlamaServerHost LlamaServer { get; }
    public MagicFormatCoordinator MagicFormat { get; }
    public MeetingStore MeetingStore { get; }
    public MeetingTemplateStore MeetingTemplates { get; }
    public MeetingRecorder MeetingRecorder { get; }
    public MeetingTranscriber MeetingTranscriber { get; }
    public LiveMeetingTranscriber LiveMeetingTranscriber { get; }
    public MeetingSummaryWriter MeetingSummaryWriter { get; }
    public UpdateService Updates { get; } = new();
    public UpdateCheckResult? LatestUpdateCheck { get; private set; }

    /// <summary>The release the user can install right now, if the last check found a newer version.</summary>
    public UpdateReleaseInfo? PendingUpdate =>
        LatestUpdateCheck is { IsUpdateAvailable: true } check ? check.LatestRelease : null;

    public bool IsInstallingUpdate { get; private set; }
    public double UpdateInstallProgress { get; private set; }

    public GeneralSettings GeneralSettings { get; private set; }
    public LlmSettings LlmSettings { get; private set; }
    public MeetingSettings MeetingSettings { get; private set; }

    public AppPhase Phase { get; private set; } = AppPhase.Loading;
    public FloatingIndicatorState Indicator { get; private set; } = new(IndicatorKind.Idle);
    public ModelDownloadProgress? ActiveDownload { get; private set; }
    public double? LocalGemmaDownloadFraction { get; private set; }
    public string? LastErrorMessage { get; private set; }
    public MeetingRecord? ActiveMeeting { get; private set; }
    public string? OnboardingPracticeText { get; private set; }

    private readonly DictationShortcutGesture _gesture = new();
    private readonly PartialTranscriptionScheduler _livePreview = new();
    private readonly SemaphoreSlim _modelOpLock = new(1, 1);
    private CancellationTokenSource? _downloadCts;
    private CancellationTokenSource? _noticeCts;
    private CancellationTokenSource? _tapExpiryCts;
    private CancellationTokenSource? _idleUnloadCts;
    private Task? _modelReloadTask;
    private Task? _audioStartTask;
    private Task? _duckTask;
    public bool IsModelUnloadedForIdle { get; private set; }

    private DateTimeOffset _recordingStartedAt;
    public DateTimeOffset RecordingStartedAt => _recordingStartedAt;
    public string? ActiveAppProfileName { get; private set; }
    public int EditModeSelectionLength { get; private set; }
    private DictationDestination _currentDestination = DictationDestination.SystemInsertion;
    private ForegroundAppInfo? _recordingTargetApp;
    private string? _editModeSelectedText;
    private volatile bool _editModeKeyHeld;
    private long _editModeCaptureGeneration;

    /// <summary>True when the current/most recent dictation targets an excluded (incognito) app.</summary>
    public bool IsIncognito { get; private set; }

    public event Action? StateChanged;
    public event Action<float>? AudioLevelChanged;
    public event Action<float, float>? MeetingLevelsChanged;
    public event Action<MeetingSegment>? LiveMeetingSegmentAdded;
    public event Action<string>? OpenPageRequested;

    public AppState(
        AppPaths? paths = null,
        ICredentialVault? vault = null,
        IAudioCaptureService? audioCapture = null,
        ITranscriptionService? transcription = null,
        IGlobalHotkeyService? hotkeys = null,
        ITextInsertionService? textInsertion = null,
        ISoundFeedbackService? sounds = null,
        ISystemAudioDucker? audioDucker = null)
    {
        Paths = paths ?? new AppPaths();
        Paths.EnsureDirectories();
        Logger = new AppLogger(Paths);
        Vault = vault ?? new WindowsCredentialVault(Paths);

        GeneralSettingsStore = new JsonFileStore<GeneralSettings>(Paths.GeneralSettingsPath);
        LlmSettingsStore = new JsonFileStore<LlmSettings>(Paths.LlmSettingsPath);
        MeetingSettingsStore = new JsonFileStore<MeetingSettings>(Paths.MeetingSettingsPath);
        PromptFileStore = new PromptFileStore(Paths.PromptsDirectory, Paths.AppPromptsDirectory);
        LaunchAtLogin = new LaunchAtLoginService();

        GeneralSettings = GeneralSettingsStore.Load();
        if (GeneralSettings.Privacy is null)
        {
            GeneralSettings.Privacy = new PrivacySettings();
        }
        GeneralSettings.Privacy.IncognitoApps ??= new List<IncognitoAppRule>();
        if (GeneralSettings.SettingsVersion is null or < 3)
        {
            if (GeneralSettings.SettingsVersion is null or < 2 &&
                GeneralSettings.ModelUnloadTimeout == ModelUnloadTimeout.Never)
            {
                GeneralSettings.ModelUnloadTimeout = ModelUnloadTimeout.After5Minutes;
            }
            // Keep the active speech model warm in GPU/RAM when minimizing to tray;
            // the configured ModelUnloadTimeout handles idle unloading cleanly.
            GeneralSettings.UnloadModelOnTrayMinimize = false;
        }
        if (GeneralSettings.SettingsVersion is null or < 4)
        {
            // Older profiles saved Vermilion even when the user never picked a color.
            if (GeneralSettings.AccentColor == AppAccentColor.Vermilion)
                GeneralSettings.AccentColor = GeneralSettings.DefaultAccent;
            GeneralSettings.SettingsVersion = 4;
            GeneralSettingsStore.Save(GeneralSettings);
        }
        LlmSettings = LlmSettingsStore.Load();
        MeetingSettings = MeetingSettingsStore.Load();
        PromptFileStore.SyncFromSettings(LlmSettings);
        // SummaryModelOverride is applied when MeetingSummaryWriter is constructed below.

        History = new HistoryStore(Paths.HistoryPath);
        Stats = new DictationStatsStore(Paths.StatsPath);
        Stats.SeedFromHistoryIfNeeded(History.Items);

        AudioDevices = new AudioDeviceService();
        AudioCapture = audioCapture ?? new WasapiAudioCaptureService(AudioDevices);
        AudioDucker = audioDucker ?? new WasapiSystemAudioDucker();
        Models = new ModelManager(Paths, Logger);

        var vadPath = AppPaths.FindBundledAsset("silero_vad_v5.onnx");
        var vad = new SpeechDetector(vadPath);
        Transcription = transcription ?? new SherpaTranscriptionService(vad, Logger);
        Hotkeys = hotkeys ?? new Win32GlobalHotkeyService();
        TextInsertion = textInsertion ?? new Win32TextInsertionService();
        if (TextInsertion is Win32TextInsertionService win32Insert)
        {
            win32Insert.Mode = GeneralSettings.InsertionMode;
            win32Insert.RestoreDelayMs = GeneralSettings.ClipboardRestoreDelayMs;
        }
        if (Transcription is SherpaTranscriptionService sherpaInit)
            sherpaInit.SpeechDetector.SetSensitivity(GeneralSettings.VadSensitivity);
        Transcription.SetLanguage(GeneralSettings.ActiveDictationLanguage);
        Transcription.SetHotwords(LlmSettings.AllVocabularyTerms());
        Sounds = sounds ?? new WindowsSoundFeedbackService();

        LocalLlmModels = new LocalLlmModelManager(Paths, Logger);
        LlamaServer = new LlamaServerHost(Logger)
        {
            IdleShutdownTimeout = SaturateKeepAlive(LlmSettings.LocalKeepAliveSeconds)
        };
        MagicFormat = new MagicFormatCoordinator(new ChatCompletionClient(), LocalLlmModels, LlamaServer, Vault, Logger);
        // Read live settings so toggling redaction applies to the next cloud call without a restart.
        MagicFormat.CloudRedactionTargets = () => GeneralSettings.Privacy.CloudTargets;

        MeetingStore = new MeetingStore(Paths.MeetingsDirectory);
        MeetingTemplates = new MeetingTemplateStore(Paths.MeetingTemplatesPath);
        MeetingRecorder = new MeetingRecorder(AudioDevices, Logger);
        MeetingTranscriber = new MeetingTranscriber(Transcription, MeetingStore, Logger);
        LiveMeetingTranscriber = new LiveMeetingTranscriber(Transcription, MeetingStore, Logger);
        LiveMeetingTranscriber.SegmentTranscribed += seg =>
        {
            LiveMeetingSegmentAdded?.Invoke(seg);
            NotifyChanged();
        };
        MeetingSummaryWriter = new MeetingSummaryWriter(MagicFormat)
        {
            SummaryModelOverride = MeetingSettings.SummaryModel == MeetingSummaryModelChoice.ApiEndpoint &&
                                   !string.IsNullOrWhiteSpace(MeetingSettings.ApiSummaryModelId)
                ? MeetingSettings.ApiSummaryModelId.Trim()
                : null
        };

        AudioCapture.LevelUpdated += lvl => AudioLevelChanged?.Invoke(lvl);
        MeetingRecorder.LevelsUpdated += (y, t) => MeetingLevelsChanged?.Invoke(y, t);

        Hotkeys.Bindings = GeneralSettings.Hotkeys;
        Hotkeys.DictationKeyDown += OnDictationHotkeyDown;
        Hotkeys.DictationKeyUp += OnDictationHotkeyUp;
        Hotkeys.DictationChordDetected += () => _gesture.OnChordKeyPressed();
        Hotkeys.ToggleDictationTriggered += () => ToggleManualDictation();
        Hotkeys.EditModeKeyDown += OnEditModeHotkeyDown;
        Hotkeys.EditModeKeyUp += OnEditModeHotkeyUp;
        Hotkeys.PasteLastTranscriptTriggered += () => _ = PasteLastTranscriptAsync();
        Hotkeys.CancelKeyPressed += CancelRecording;
    }

    public void StartHotkeys() => Hotkeys.Start();

    public async Task BootstrapAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var preferred = AsrModelCatalog.FindById(GeneralSettings.SelectedAsrModelId) ?? AsrModelCatalog.Default;
        var candidates = new List<AsrModelEntry> { preferred };
        candidates.AddRange(AsrModelCatalog.Entries.Where(e => e.Id != preferred.Id));

        // Probing ~30 model folders hits the disk; keep it off the UI thread so the
        // first window frame is not delayed behind it.
        var installed = await Task.Run(() => candidates.Where(Models.IsInstalled).ToList(), cancellationToken)
            .ConfigureAwait(true);
        if (installed.Count == 0)
        {
            SetPhase(AppPhase.NeedsModel);
            return;
        }

        // Lazy-load ASR weights on first dictation instead of pinning ~1 GB at startup.
        var chosen = installed[0];
        if (!string.Equals(GeneralSettings.SelectedAsrModelId, chosen.Id, StringComparison.Ordinal))
        {
            GeneralSettings.SelectedAsrModelId = chosen.Id;
            GeneralSettingsStore.Save(GeneralSettings);
        }

        IsModelUnloadedForIdle = Transcription.LoadedModel is null;
        SetPhase(AppPhase.Ready);
        await Task.Run(SweepMeetingAudioRetention, cancellationToken).ConfigureAwait(true);
        SyncAudioPreRoll();
        if (GeneralSettings.AutomaticallyChecksForUpdates && !string.IsNullOrWhiteSpace(GeneralSettings.UpdateRepoSlug))
        {
            _ = CheckForUpdatesAsync();
        }
        Logger.Info("Bootstrap", $"Shell ready with lazy model {chosen.Id} (loaded={Transcription.LoadedModel is not null}).");
    }

    /// <summary>Local Gemma keep-alive: clamp to a sane range, 0 means "keep running".</summary>
    public static TimeSpan SaturateKeepAlive(int seconds) =>
        seconds <= 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(Math.Clamp(seconds, 1, 86_400));

    public async Task<UpdateCheckResult> CheckForUpdatesAsync(CancellationToken cancellationToken = default)
    {
        var result = await Updates.CheckForUpdatesAsync(AppVersion, GeneralSettings.UpdateRepoSlug,
            includePrereleases: GeneralSettings.UpdateChannel == Sout.Core.Settings.UpdateChannel.Tip,
            cancellationToken: cancellationToken);
        LatestUpdateCheck = result;
        NotifyChanged();
        return result;
    }

    /// <summary>
    /// Downloads the pending release installer and launches it. Shared by the sidebar and
    /// Settings so the two can never run two installers at once.
    /// </summary>
    public async Task<UpdateInstallResult> InstallPendingUpdateAsync(
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var release = PendingUpdate;
        if (release is null)
            return new UpdateInstallResult(false, null, false, "No update is available.");
        if (IsInstallingUpdate)
            return new UpdateInstallResult(false, null, false, "An update is already downloading.");
        if (string.IsNullOrWhiteSpace(release.InstallerDownloadUrl))
            return new UpdateInstallResult(false, null, false,
                $"Sout {release.VersionTag} has no installer for this PC. Open the release page to pick one.");

        IsInstallingUpdate = true;
        UpdateInstallProgress = 0;
        NotifyChanged();

        int lastPercent = -1;
        var reporter = new Progress<double>(fraction =>
        {
            UpdateInstallProgress = fraction;
            int percent = (int)(fraction * 100);
            if (percent == lastPercent) return;
            lastPercent = percent;
            progress?.Report(fraction);
            NotifyChanged();
        });

        try
        {
            var result = await Updates.DownloadAndLaunchInstallerAsync(
                release, reporter, cancellationToken: cancellationToken).ConfigureAwait(true);
            Logger.Info("Update", result.Message);
            if (result.Succeeded)
                progress?.Report(1.0);
            return result;
        }
        finally
        {
            IsInstallingUpdate = false;
            UpdateInstallProgress = 0;
            NotifyChanged();
        }
    }

    private void SyncAudioPreRoll()
    {
        bool enable = GeneralSettings.EnableAudioPreRoll && ActiveMeeting is null;
        string? deviceId = GeneralSettings.PreferredInputDeviceId;
        _ = Task.Run(() =>
        {
            try { AudioCapture.SetPreRollEnabled(enable, deviceId); }
            catch (Exception ex) { Logger.Warn("Audio", $"Pre-roll sync failed: {ex.Message}"); }
        });
    }

    public void SaveGeneralSettings()
    {
        Hotkeys.Bindings = GeneralSettings.Hotkeys;
        if (TextInsertion is Win32TextInsertionService win32)
        {
            win32.Mode = GeneralSettings.InsertionMode;
            win32.RestoreDelayMs = GeneralSettings.ClipboardRestoreDelayMs;
        }
        if (Transcription is SherpaTranscriptionService sherpa)
            sherpa.SpeechDetector.SetSensitivity(GeneralSettings.VadSensitivity);
        Transcription.SetLanguage(GeneralSettings.ActiveDictationLanguage);
        GeneralSettingsStore.SaveDebounced(GeneralSettings);
        ScheduleIdleModelUnload(justFinishedTranscription: false);
        SyncAudioPreRoll();
        NotifyChanged();
    }

    public void SetActiveDictationLanguage(string languageCode)
    {
        var normalized = string.IsNullOrWhiteSpace(languageCode) ? "auto" : languageCode.Trim().ToLowerInvariant();
        if (string.Equals(GeneralSettings.ActiveDictationLanguage, normalized, StringComparison.OrdinalIgnoreCase))
            return;

        GeneralSettings.ActiveDictationLanguage = normalized;
        SaveGeneralSettings();
        var label = normalized == "auto" ? "Auto-detect" : normalized.ToUpperInvariant();
        ShowTransientNotice($"Language: {label}", isError: false, durationMs: 1600);

        // Whisper & SenseVoice bake language into OfflineRecognizerConfig; reload in background when idle
        var loaded = Transcription.LoadedModel;
        if (loaded is not null &&
            Phase == AppPhase.Ready &&
            (loaded.Family is AsrModelFamily.Whisper or AsrModelFamily.SenseVoice) &&
            !loaded.Id.EndsWith("English", StringComparison.OrdinalIgnoreCase))
        {
            _ = ReloadModelWithCurrentConfigAsync(loaded);
        }
    }

    private async Task ReloadModelWithCurrentConfigAsync(AsrModelEntry entry)
    {
        var path = Models.ResolveModelPath(entry);
        if (path is null) return;
        await _modelOpLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Transcription.LoadedModel?.Id != entry.Id) return;
            await Transcription.LoadModelAsync(entry, path).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.Warn("ASR", $"Background language reload for {entry.Id} failed: {ex.Message}");
        }
        finally
        {
            _modelOpLock.Release();
        }
    }

    public void SetTranslateToLanguage(string targetLanguage)
    {
        var normalized = string.IsNullOrWhiteSpace(targetLanguage) ? "" : targetLanguage.Trim();
        if (string.Equals(GeneralSettings.TranslateToLanguage, normalized, StringComparison.OrdinalIgnoreCase))
            return;

        GeneralSettings.TranslateToLanguage = normalized;
        SaveGeneralSettings();
        var msg = string.IsNullOrEmpty(normalized) ? "Speak-to-Translate off" : $"Translate → {normalized}";
        ShowTransientNotice(msg, isError: false, durationMs: 1800);
    }

    public static TimeSpan? GetUnloadDelay(ModelUnloadTimeout policy) => policy switch
    {
        ModelUnloadTimeout.Immediately => TimeSpan.Zero,
        ModelUnloadTimeout.After2Minutes => TimeSpan.FromMinutes(2),
        ModelUnloadTimeout.After5Minutes => TimeSpan.FromMinutes(5),
        ModelUnloadTimeout.After15Minutes => TimeSpan.FromMinutes(15),
        ModelUnloadTimeout.After1Hour => TimeSpan.FromHours(1),
        _ => null
    };

    private void CancelIdleUnload()
    {
        _idleUnloadCts?.Cancel();
        _idleUnloadCts?.Dispose();
        _idleUnloadCts = null;
    }

    private void ScheduleIdleModelUnload(bool justFinishedTranscription)
    {
        CancelIdleUnload();

        var delay = GetUnloadDelay(GeneralSettings.ModelUnloadTimeout);
        if (delay is null) return;
        if (Transcription.LoadedModel is null) return;
        if (delay.Value == TimeSpan.Zero && !justFinishedTranscription) return;

        var cts = new CancellationTokenSource();
        _idleUnloadCts = cts;
        var ct = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                if (delay.Value > TimeSpan.Zero)
                    await Task.Delay(delay.Value, ct);

                if (ct.IsCancellationRequested) return;
                await _modelOpLock.WaitAsync(ct);
                try
                {
                    if (ct.IsCancellationRequested || Phase != AppPhase.Ready || ActiveMeeting is not null)
                        return;

                    if (Transcription.LoadedModel is not null)
                    {
                        Logger.Info("ModelLifecycle", $"Unloading {Transcription.LoadedModel.Id} after idle policy ({GeneralSettings.ModelUnloadTimeout}).");
                        await Transcription.UnloadAsync(ct).ConfigureAwait(false);
                        IsModelUnloadedForIdle = true;
                        ScheduleMemoryCompaction();
                        NotifyChanged();
                    }
                }
                finally
                {
                    _modelOpLock.Release();
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Logger.Error("ModelLifecycle", "Idle model unload failed", ex);
            }
        }, ct);
    }

    public async Task UnloadModelForTrayAsync()
    {
        if (!GeneralSettings.UnloadModelOnTrayMinimize) return;
        if (GeneralSettings.ModelUnloadTimeout == ModelUnloadTimeout.Never) return;
        if (Transcription.LoadedModel is null) return;

        CancelIdleUnload();
        await _modelOpLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Phase != AppPhase.Ready || ActiveMeeting is not null || Transcription.LoadedModel is null)
                return;

            Logger.Info("ModelLifecycle", $"Unloading {Transcription.LoadedModel.Id} because window minimized to tray.");
            await Transcription.UnloadAsync().ConfigureAwait(false);
            IsModelUnloadedForIdle = true;
            ScheduleMemoryCompaction();
            NotifyChanged();
        }
        catch (Exception ex)
        {
            Logger.Error("ModelLifecycle", "Tray minimize model unload failed", ex);
        }
        finally
        {
            _modelOpLock.Release();
        }
    }

    private static void ScheduleMemoryCompaction()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(1500).ConfigureAwait(false);
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: false, compacting: true);
            }
            catch { }
        });
    }

    public async Task PrewarmSelectedModelAsync(CancellationToken ct = default)
    {
        if (Phase != AppPhase.Ready) return;
        if (GeneralSettings.ModelUnloadTimeout == ModelUnloadTimeout.Immediately) return;
        if (Transcription.LoadedModel is not null) return;

        try
        {
            await EnsureSelectedModelLoadedAsync(ct).ConfigureAwait(false);
            if (Transcription.LoadedModel is not null)
            {
                ScheduleIdleModelUnload(justFinishedTranscription: false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Logger.Warn("ModelLifecycle", $"Background pre-warm skipped: {ex.Message}");
        }
    }

    private async Task EnsureSelectedModelLoadedAsync(CancellationToken ct = default)
    {
        if (Transcription.LoadedModel is not null) return;

        await _modelOpLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Transcription.LoadedModel is not null) return;
            var preferred = AsrModelCatalog.FindById(GeneralSettings.SelectedAsrModelId) ?? AsrModelCatalog.Default;
            var candidates = new List<AsrModelEntry> { preferred };
            candidates.AddRange(AsrModelCatalog.Entries.Where(e => e.Id != preferred.Id));

            foreach (var entry in candidates.Where(Models.IsInstalled))
            {
                try
                {
                    var path = Models.ResolveModelPath(entry) ?? Models.GetModelDirectory(entry);
                    Logger.Info("ModelLifecycle", $"Loading {entry.Id} on demand...");
                    await Transcription.LoadModelAsync(entry, path, ct).ConfigureAwait(false);
                    GeneralSettings.SelectedAsrModelId = entry.Id;
                    IsModelUnloadedForIdle = false;
                    NotifyChanged();
                    return;
                }
                catch (Exception ex)
                {
                    Logger.Error("ModelLifecycle", $"Failed loading {entry.Id} on demand", ex);
                    LastErrorMessage = ex.Message;
                }
            }
        }
        finally
        {
            _modelOpLock.Release();
        }
    }

    public void SaveLlmSettings()
    {
        LlamaServer.IdleShutdownTimeout = SaturateKeepAlive(LlmSettings.LocalKeepAliveSeconds);
        LlmSettingsStore.SaveDebounced(LlmSettings);
        PromptFileStore.SyncFromSettings(LlmSettings);
        Transcription.SetHotwords(LlmSettings.AllVocabularyTerms());
        NotifyChanged();
    }

    public void SaveMeetingSettings()
    {
        MeetingSettingsStore.SaveDebounced(MeetingSettings);
        MeetingSummaryWriter.SummaryModelOverride =
            MeetingSettings.SummaryModel == MeetingSummaryModelChoice.ApiEndpoint &&
            !string.IsNullOrWhiteSpace(MeetingSettings.ApiSummaryModelId)
                ? MeetingSettings.ApiSummaryModelId.Trim()
                : null;
        NotifyChanged();
    }

    /// <summary>Delete wav audio past the retention window for already-finished meetings.</summary>
    public void SweepMeetingAudioRetention()
    {
        try
        {
            foreach (var record in MeetingStore.ListRecords())
                MeetingStore.ApplyAudioRetention(record, MeetingSettings.AudioRetention);
        }
        catch (Exception ex)
        {
            Logger.Warn("Meetings", $"Audio retention sweep failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Loads <paramref name="modelId"/> if it is installed and not already loaded.
    /// Returns false (keeping the current model) when the requested model is unavailable,
    /// so callers can fall back gracefully. Call <see cref="RestoreDictationModelAsync"/>
    /// afterwards to switch back to the dictation model.
    /// Must be called with dictation idle (not recording/transcribing).
    /// </summary>
    public async Task<bool> EnsureMeetingModelLoadedAsync(string? modelId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(modelId)) return false;
        if (Transcription.LoadedModel is { } loaded &&
            string.Equals(loaded.Id, modelId, StringComparison.OrdinalIgnoreCase))
            return true;

        var entry = AsrModelCatalog.FindById(modelId);
        if (entry is null || !Models.IsInstalled(entry))
        {
            Logger.Warn("Meetings", $"Meeting transcript model '{modelId}' is not installed; using dictation model.");
            return false;
        }

        await _modelOpLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Transcription.LoadedModel is not null &&
                string.Equals(Transcription.LoadedModel.Id, modelId, StringComparison.OrdinalIgnoreCase))
                return true;
            if (Transcription.LoadedModel?.Id == GeneralSettings.SelectedAsrModelId &&
                string.Equals(modelId, GeneralSettings.SelectedAsrModelId, StringComparison.OrdinalIgnoreCase))
                return true;
            var path = Models.ResolveModelPath(entry) ?? Models.GetModelDirectory(entry);
            Logger.Info("ModelLifecycle", $"Loading meeting model {entry.Id}...");
            await Transcription.LoadModelAsync(entry, path, cancellationToken).ConfigureAwait(false);
            IsModelUnloadedForIdle = false;
            NotifyChanged();
            return true;
        }
        catch (Exception ex)
        {
            Logger.Error("ModelLifecycle", $"Failed loading meeting model {modelId}", ex);
            return false;
        }
        finally
        {
            _modelOpLock.Release();
        }
    }

    /// <summary>
    /// Reloads the dictation model when a meeting-specific model is still loaded,
    /// so dictation does not silently keep running on the larger meeting model.
    /// </summary>
    public async Task RestoreDictationModelAsync(CancellationToken cancellationToken = default)
    {
        var selectedId = GeneralSettings.SelectedAsrModelId;
        if (string.IsNullOrWhiteSpace(selectedId)) return;
        if (Transcription.LoadedModel is { } current &&
            string.Equals(current.Id, selectedId, StringComparison.OrdinalIgnoreCase))
            return;

        var entry = AsrModelCatalog.FindById(selectedId);
        if (entry is null || !Models.IsInstalled(entry)) return;

        await _modelOpLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Transcription.LoadedModel is { } loaded &&
                string.Equals(loaded.Id, selectedId, StringComparison.OrdinalIgnoreCase))
                return;
            var path = Models.ResolveModelPath(entry) ?? Models.GetModelDirectory(entry);
            Logger.Info("ModelLifecycle", $"Restoring dictation model {entry.Id}...");
            await Transcription.LoadModelAsync(entry, path, cancellationToken).ConfigureAwait(false);
            IsModelUnloadedForIdle = false;
            NotifyChanged();
        }
        catch (Exception ex)
        {
            Logger.Warn("ModelLifecycle", $"Could not restore dictation model: {ex.Message}");
        }
        finally
        {
            _modelOpLock.Release();
        }
    }

    public void RequestOpenPage(string page) => OpenPageRequested?.Invoke(page);

    // -------------------------------------------------------------------------
    // Speech Model Lifecycle
    // -------------------------------------------------------------------------

    public async Task DownloadAndSelectModelAsync(string modelId)
    {
        var entry = AsrModelCatalog.FindById(modelId);
        if (entry is null) return;
        if (Phase is AppPhase.Recording or AppPhase.Transcribing) return;

        await _modelOpLock.WaitAsync();
        bool hadLoaded = Transcription.LoadedModel is not null;
        try
        {
            _downloadCts?.Cancel();
            _downloadCts = new CancellationTokenSource();
            var ct = _downloadCts.Token;

            SetPhase(AppPhase.DownloadingModel);
            ActiveDownload = new ModelDownloadProgress(entry.Id, 0, 0, entry.EstimatedSizeBytes, "Starting...");
            NotifyChanged();

            var progress = new Progress<ModelDownloadProgress>(p =>
            {
                ActiveDownload = p;
                NotifyChanged();
            });

            await Models.DownloadAsync(entry, progress, ct);
            ActiveDownload = null;

            SetPhase(AppPhase.Loading);
            var resolvedPath = Models.ResolveModelPath(entry) ?? Models.GetModelDirectory(entry);
            await Transcription.LoadModelAsync(entry, resolvedPath, ct);
            GeneralSettings.SelectedAsrModelId = entry.Id;
            IsModelUnloadedForIdle = false;
            CancelIdleUnload();
            SaveGeneralSettings();
            LastErrorMessage = null;
            SetPhase(AppPhase.Ready);
        }
        catch (OperationCanceledException)
        {
            ActiveDownload = null;
            SetPhase(hadLoaded ? AppPhase.Ready : AppPhase.NeedsModel);
        }
        catch (Exception ex)
        {
            ActiveDownload = null;
            LastErrorMessage = ex.Message;
            Logger.Error("ModelDownload", $"Failed downloading {modelId}", ex);
            SetPhase(hadLoaded ? AppPhase.Ready : AppPhase.Error);
        }
        finally
        {
            _modelOpLock.Release();
        }
    }

    public void CancelModelDownload()
    {
        if (ActiveDownload is { } dl)
        {
            ActiveDownload = dl with { Stage = "Cancelling..." };
            NotifyChanged();
        }
        _downloadCts?.Cancel();
    }

    public async Task LinkLocalModelAndSelectAsync(string modelId, string path)
    {
        var entry = AsrModelCatalog.FindById(modelId);
        if (entry is null) return;
        Models.LinkLocalModel(modelId, path);
        NotifyChanged();
        if (Models.IsInstalled(entry))
        {
            await SelectModelAsync(modelId);
        }
    }

    public async Task SelectModelAsync(string modelId)
    {
        var entry = AsrModelCatalog.FindById(modelId);
        if (entry is null) return;
        if (!Models.IsInstalled(entry))
        {
            await DownloadAndSelectModelAsync(modelId);
            return;
        }
        if (Phase is AppPhase.Recording or AppPhase.Transcribing) return;

        await _modelOpLock.WaitAsync();
        try
        {
            SetPhase(AppPhase.Loading);
            var resolvedPath = Models.ResolveModelPath(entry) ?? Models.GetModelDirectory(entry);
            await Transcription.LoadModelAsync(entry, resolvedPath);
            GeneralSettings.SelectedAsrModelId = entry.Id;
            IsModelUnloadedForIdle = false;
            CancelIdleUnload();
            SaveGeneralSettings();
            LastErrorMessage = null;
            SetPhase(AppPhase.Ready);
        }
        catch (Exception ex)
        {
            LastErrorMessage = ex.Message;
            Logger.Error("SelectModel", $"Failed loading {modelId}", ex);
            SetPhase(Transcription.LoadedModel is not null ? AppPhase.Ready : AppPhase.Error);
        }
        finally
        {
            _modelOpLock.Release();
        }
    }

    public async Task DeleteModelAsync(string modelId)
    {
        var entry = AsrModelCatalog.FindById(modelId);
        if (entry is null) return;
        if (Phase is AppPhase.Recording or AppPhase.Transcribing) return;

        await _modelOpLock.WaitAsync();
        try
        {
            bool wasActive = Transcription.LoadedModel?.Id == entry.Id;
            if (wasActive)
            {
                await Transcription.UnloadAsync().ConfigureAwait(false);
                ScheduleMemoryCompaction();
            }
            Models.Delete(entry);

            if (wasActive)
            {
                var fallback = AsrModelCatalog.Entries.FirstOrDefault(e => e.Id != entry.Id && Models.IsInstalled(e));
                if (fallback is not null)
                {
                    SetPhase(AppPhase.Loading);
                    await Transcription.LoadModelAsync(fallback, Models.ResolveModelPath(fallback) ?? Models.GetModelDirectory(fallback));
                    GeneralSettings.SelectedAsrModelId = fallback.Id;
                    SaveGeneralSettings();
                    SetPhase(AppPhase.Ready);
                }
                else
                {
                    GeneralSettings.SelectedAsrModelId = AsrModelCatalog.DefaultModelId;
                    SaveGeneralSettings();
                    SetPhase(AppPhase.NeedsModel);
                }
            }
            else
            {
                NotifyChanged();
            }
        }
        finally
        {
            _modelOpLock.Release();
        }
    }

    public async Task DownloadLocalGemmaAsync(CancellationToken cancellationToken = default)
    {
        LocalGemmaDownloadFraction = 0.0;
        NotifyChanged();
        try
        {
            var progress = new Progress<double>(f =>
            {
                LocalGemmaDownloadFraction = f;
                NotifyChanged();
            });
            await LocalLlmModels.DownloadAsync(progress, cancellationToken);
        }
        finally
        {
            LocalGemmaDownloadFraction = null;
            NotifyChanged();
        }
    }

    // -------------------------------------------------------------------------
    // Dictation & Edit Mode Lifecycle
    // -------------------------------------------------------------------------

    private void OnDictationHotkeyDown()
    {
        _tapExpiryCts?.Cancel();
        if (_gesture.OnKeyDown(DateTime.UtcNow, out bool shouldStart) && shouldStart)
        {
            StartDictation(DictationDestination.SystemInsertion, IndicatorKind.Listening);
        }
    }

    private void OnDictationHotkeyUp()
    {
        var action = _gesture.OnKeyUp(DateTime.UtcNow);
        switch (action)
        {
            case GestureReleaseAction.Finish:
                _ = StopAndTranscribeAsync();
                break;

            case GestureReleaseAction.LockHandsFree:
                if (Phase == AppPhase.Recording)
                {
                    SetIndicator(new FloatingIndicatorState(IndicatorKind.ListeningManual, Indicator.PreviewText));
                }
                break;

            case GestureReleaseAction.Discard:
                DiscardRecording(showNotice: false);
                break;

            case GestureReleaseAction.WaitForSecondTap:
                ScheduleSecondTapExpiry();
                break;
        }
    }

    private void ScheduleSecondTapExpiry()
    {
        _tapExpiryCts?.Cancel();
        _tapExpiryCts = new CancellationTokenSource();
        var ct = _tapExpiryCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay((int)(DictationShortcutGesture.TapIntervalSeconds * 1000) + 20, ct);
                if (_gesture.CheckSecondTapExpired(DateTime.UtcNow))
                {
                    DiscardRecording(showNotice: false);
                }
            }
            catch (OperationCanceledException) { }
        }, ct);
    }

    public void ToggleManualDictation(DictationDestination destination = DictationDestination.SystemInsertion)
    {
        if (Phase == AppPhase.Recording)
        {
            _gesture.Reset();
            _ = StopAndTranscribeAsync();
        }
        else if (Phase == AppPhase.Ready)
        {
            StartDictation(destination, IndicatorKind.ListeningManual);
        }
        else if (Phase == AppPhase.NeedsModel)
        {
            ShowTransientNotice("Download a speech model first.", isError: true);
        }
    }

    private void OnEditModeHotkeyDown()
    {
        if (Phase != AppPhase.Ready) return;
        if (!LlmSettings.Enabled || !MagicFormat.IsReady(LlmSettings))
        {
            Sounds.Play(SoundFeedbackEvent.Error, GeneralSettings.SoundFeedbackEnabled);
            ShowTransientNotice("Set up AI Polish to use Edit Mode.", isError: true);
            return;
        }

        _editModeKeyHeld = true;
        long captureGen = Interlocked.Increment(ref _editModeCaptureGeneration);

        _ = Task.Run(async () =>
        {
            var selected = await TextInsertion.CaptureSelectedTextAsync();
            if (!_editModeKeyHeld || Volatile.Read(ref _editModeCaptureGeneration) != captureGen || Phase != AppPhase.Ready)
            {
                return;
            }

            _editModeSelectedText = selected;
            EditModeSelectionLength = _editModeSelectedText?.Length ?? 0;
            StartDictation(DictationDestination.EditRewrite, IndicatorKind.ListeningEdit);

            // Handle race where hotkey was released right as StartDictation transitioned to Recording
            if (!_editModeKeyHeld && Phase == AppPhase.Recording && _currentDestination == DictationDestination.EditRewrite)
            {
                _ = StopAndTranscribeAsync();
            }
        });
    }

    private void OnEditModeHotkeyUp()
    {
        _editModeKeyHeld = false;
        if (Phase == AppPhase.Recording && _currentDestination == DictationDestination.EditRewrite)
        {
            _ = StopAndTranscribeAsync();
        }
    }

    public void StartDictation(DictationDestination destination, IndicatorKind indicatorKind)
    {
        if (Phase != AppPhase.Ready) return;

        try
        {
            CancelIdleUnload();
            if (Transcription.LoadedModel is null)
            {
                _modelReloadTask = EnsureSelectedModelLoadedAsync();
            }

            _currentDestination = destination;
            var foregroundApp = destination == DictationDestination.OnboardingPractice
                ? null
                : TextInsertion.CaptureForegroundApp();
            _recordingTargetApp = destination == DictationDestination.SystemInsertion ? foregroundApp : null;
            IsIncognito = foregroundApp is not null &&
                GeneralSettings.Privacy.IsIncognito(foregroundApp.ProcessName, foregroundApp.WindowTitle);
            if (IsIncognito)
            {
                Logger.Info("Privacy", $"Incognito dictation for {foregroundApp!.ProcessName} ('{foregroundApp.WindowTitle}'): history and stats are skipped.");
            }
            var matchedProfile = destination == DictationDestination.SystemInsertion
                ? LlmSettings.FindAppProfile(_recordingTargetApp?.ProcessName)
                : null;
            ActiveAppProfileName = matchedProfile is not null
                ? (string.IsNullOrWhiteSpace(matchedProfile.AppDisplayName) ? _recordingTargetApp?.ProcessName : matchedProfile.AppDisplayName)
                : null;
            _recordingStartedAt = DateTimeOffset.Now;
            MeetingRecorder.MuteMicForDictation = true;

            // Update UI & pill immediately (<1ms) so the keyboard hook never stalls
            SetPhase(AppPhase.Recording);
            SetIndicator(new FloatingIndicatorState(indicatorKind));

            bool shouldDuck = GeneralSettings.AutoDuckSystemAudio;
            int duckPercent = GeneralSettings.AutoDuckVolumePercent;
            string? preferredDeviceId = GeneralSettings.PreferredInputDeviceId;

            if (shouldDuck)
            {
                _duckTask = Task.Run(() =>
                {
                    if (Phase == AppPhase.Recording)
                    {
                        AudioDucker.Duck(duckPercent);
                    }
                });
            }

            _audioStartTask = Task.Run(() =>
            {
                try
                {
                    AudioCapture.Start(preferredDeviceId);

                    // Start live preview when enabled & supported by current model family
                    if (Phase == AppPhase.Recording &&
                        GeneralSettings.LiveTranscriptionPreviewEnabled &&
                        Transcription.LoadedModel?.SupportsLivePreview == true &&
                        destination != DictationDestination.EditRewrite)
                    {
                        _livePreview.Start(
                            secs => AudioCapture.SnapshotSamples(secs),
                            (samples, ct) => Transcription.TranscribeAsync(samples, DecodeMode.Partial, ct),
                            preview =>
                            {
                                if (Phase == AppPhase.Recording)
                                {
                                    SetIndicator(Indicator with { PreviewText = preview });
                                }
                            });
                    }
                }
                catch (Exception ex)
                {
                    AudioDucker.Restore();
                    MeetingRecorder.MuteMicForDictation = false;
                    Logger.Error("Dictation", "Failed to start recording", ex);
                    Sounds.Play(SoundFeedbackEvent.Error, GeneralSettings.SoundFeedbackEnabled);
                    ShowTransientNotice($"Microphone error: {ex.Message}", isError: true);
                    SetPhase(AppPhase.Ready);
                }
            });
        }
        catch (Exception ex)
        {
            AudioDucker.Restore();
            MeetingRecorder.MuteMicForDictation = false;
            Logger.Error("Dictation", "Failed to start recording", ex);
            Sounds.Play(SoundFeedbackEvent.Error, GeneralSettings.SoundFeedbackEnabled);
            ShowTransientNotice($"Microphone error: {ex.Message}", isError: true);
            SetPhase(AppPhase.Ready);
        }
    }

    public void CancelRecording()
    {
        if (Phase != AppPhase.Recording) return;
        _gesture.Reset();
        DiscardRecording(showNotice: true);
    }

    private void DiscardRecording(bool showNotice)
    {
        if (Phase != AppPhase.Recording) return;
        _livePreview.Stop();
        var startTask = _audioStartTask;
        _audioStartTask = null;
        if (startTask is not null && !startTask.IsCompleted)
        {
            try { startTask.Wait(400); } catch { }
        }
        AudioCapture.Stop();
        var duckTask = _duckTask;
        _duckTask = null;
        if (duckTask is not null && !duckTask.IsCompleted)
        {
            try { duckTask.Wait(300); } catch { }
        }
        AudioDucker.Restore();
        MeetingRecorder.MuteMicForDictation = false;
        SetPhase(AppPhase.Ready);
        if (showNotice)
        {
            ShowTransientNotice("Dictation canceled", isError: false, durationMs: 1200);
        }
        else
        {
            SetIndicator(new FloatingIndicatorState(IndicatorKind.Idle));
        }
    }

    public Task StopAndCopyOnlyAsync()
    {
        if (Phase != AppPhase.Recording) return Task.CompletedTask;
        _gesture.Reset();
        return StopAndTranscribeAsync(copyOnly: true);
    }

    public async Task StopAndTranscribeAsync(bool copyOnly = false)
    {
        if (Phase != AppPhase.Recording) return;

        _livePreview.Stop();
        SetPhase(AppPhase.Transcribing);
        SetIndicator(new FloatingIndicatorState(IndicatorKind.ProcessingTranscribing, Message: "Transcribing…"));

        var startTask = _audioStartTask;
        _audioStartTask = null;
        if (startTask is not null)
        {
            try { await startTask; } catch { }
        }

        // Flush pending audio blocks cleanly instead of an unconditional fixed 120ms sleep
        var samples = await AudioCapture.StopAndFlushAsync();
        var duckTask = _duckTask;
        _duckTask = null;
        if (duckTask is not null)
        {
            try { await duckTask; } catch { }
        }
        AudioDucker.Restore();
        MeetingRecorder.MuteMicForDictation = false;
        if (samples.Length >= WasapiAudioCaptureService.MaxCaptureSamples)
        {
            ShowTransientNotice("Recording hit the 10-minute cap — only the last 10 minutes were transcribed. Release and re-dictate in parts for long notes.", isError: true, durationMs: 4200);
            Logger.Warn("Dictation", $"Capture reached the {WasapiAudioCaptureService.MaxCaptureSamples / WasapiAudioCaptureService.TargetSampleRate}s cap; earliest audio was dropped.");
        }
        var durationSeconds = Math.Max(0.1, (DateTimeOffset.Now - _recordingStartedAt).TotalSeconds);

        try
        {
            var perfTotal = System.Diagnostics.Stopwatch.StartNew();
            long reloadMs = 0, asrMs = 0, formatMs = 0;

            if (_modelReloadTask is not null)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                SetIndicator(new FloatingIndicatorState(IndicatorKind.ProcessingTranscribing, Message: "Loading model…"));
                await _modelReloadTask;
                _modelReloadTask = null;
                reloadMs = sw.ElapsedMilliseconds;
            }
            else if (Transcription.LoadedModel is null)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                SetIndicator(new FloatingIndicatorState(IndicatorKind.ProcessingTranscribing, Message: "Loading model…"));
                await EnsureSelectedModelLoadedAsync();
                reloadMs = sw.ElapsedMilliseconds;
            }

            SetIndicator(new FloatingIndicatorState(IndicatorKind.ProcessingTranscribing, Message: "Transcribing…"));
            var asrSw = System.Diagnostics.Stopwatch.StartNew();
            var rawText = await Transcription.TranscribeAsync(samples, DecodeMode.Final);
            asrMs = asrSw.ElapsedMilliseconds;
            rawText = TranscriptPostProcessor.Process(
                rawText,
                filterHallucinations: GeneralSettings.FilterHallucinationsEnabled,
                removeFillers: GeneralSettings.RemoveFillerWordsEnabled);
            if (string.IsNullOrWhiteSpace(rawText))
            {
                throw new NoSpeechDetectedException();
            }

            if (_currentDestination == DictationDestination.OnboardingPractice)
            {
                OnboardingPracticeText = rawText;
                Sounds.Play(SoundFeedbackEvent.TranscriptionSucceeded, GeneralSettings.SoundFeedbackEnabled);
                SetPhase(AppPhase.Ready);
                SetIndicator(new FloatingIndicatorState(IndicatorKind.Idle));
                return;
            }

            if (_currentDestination == DictationDestination.EditRewrite)
            {
                SetIndicator(new FloatingIndicatorState(IndicatorKind.ProcessingFormatting, Message: "Rewriting…"));
                var rewritten = await MagicFormat.RewriteAsync(rawText, _editModeSelectedText, LlmSettings);
                await TextInsertion.InsertTextAsync(rewritten, autoSubmit: false);
                if (!string.IsNullOrWhiteSpace(_editModeSelectedText))
                {
                    LearnVocabularyFromEdit(_editModeSelectedText, rewritten);
                }
                RecordCompletedResult(rewritten, rawText, durationSeconds, wasPolished: true, _recordingTargetApp);
                Sounds.Play(SoundFeedbackEvent.TranscriptionSucceeded, GeneralSettings.SoundFeedbackEnabled);
                SetPhase(AppPhase.Ready);
                SetIndicator(new FloatingIndicatorState(IndicatorKind.Idle));
                if (IsIncognito) ShowTransientNotice("Incognito — not saved to history", isError: false, durationMs: 1600);
                return;
            }

            // Standalone editing voice commands ("scratch that", "select all", "press enter")
            if (GeneralSettings.VoiceCommandsEnabled && !copyOnly)
            {
                var standaloneCmd = VoiceCommandProcessor.Process(rawText);
                if (standaloneCmd.IsActionOnly && standaloneCmd.ActionCommand is not null)
                {
                    bool executed = await TextInsertion.SendCommandShortcutAsync(standaloneCmd.ActionCommand);
                    Sounds.Play(executed ? SoundFeedbackEvent.TranscriptionSucceeded : SoundFeedbackEvent.Error, GeneralSettings.SoundFeedbackEnabled);
                    SetPhase(AppPhase.Ready);
                    ShowTransientNotice(executed ? $"Command: {rawText}" : $"Could not run command: {rawText}", isError: !executed, durationMs: 1400);
                    return;
                }
            }

            // Read caret context once for both Magic Format context and smart spacing/casing
            var caretContext = copyOnly
                ? new CaretContext(null, null, null)
                : TextInsertion.TryReadCaretContext();

            // Regular dictation: instant voice snippet expansion, pronunciation dictionary, & optional Magic Format polish
            string finalText;
            bool wasPolished = false;
            bool commandPressEnter = false;
            if (VoiceSnippetMatcher.TryExpand(rawText, LlmSettings.VoiceSnippets, out var snippetExpansion))
            {
                finalText = snippetExpansion;
            }
            else
            {
                var correctedText = PronunciationReplacer.Apply(rawText, LlmSettings.PronunciationDictionary);
                finalText = correctedText;
                bool hasTranslate = !string.IsNullOrWhiteSpace(GeneralSettings.TranslateToLanguage);
                if ((LlmSettings.Enabled || hasTranslate) && MagicFormat.IsReady(LlmSettings))
                {
                    var fmtMsg = hasTranslate ? $"Translating → {GeneralSettings.TranslateToLanguage}…" : "Formatting…";
                    SetIndicator(new FloatingIndicatorState(IndicatorKind.ProcessingFormatting, Message: fmtMsg));
                    var fmtSw = System.Diagnostics.Stopwatch.StartNew();
                    var polish = await MagicFormat.PolishAsync(
                        correctedText,
                        LlmSettings,
                        _recordingTargetApp?.ProcessName,
                        translateToLanguage: hasTranslate ? GeneralSettings.TranslateToLanguage : null,
                        dictationLanguageHint: GeneralSettings.ActiveDictationLanguage,
                        surroundingContext: caretContext.SurroundingText);
                    formatMs = fmtSw.ElapsedMilliseconds;
                    finalText = polish.Text;
                    wasPolished = polish.WasPolished;
                }
                finalText = PronunciationReplacer.Apply(finalText, LlmSettings.PronunciationDictionary);
                finalText = VoiceSnippetMatcher.ApplyInline(finalText, LlmSettings.VoiceSnippets);
                if (GeneralSettings.VoiceCommandsEnabled)
                {
                    var cmd = VoiceCommandProcessor.Process(finalText);
                    finalText = cmd.Text;
                    commandPressEnter = cmd.PressEnterAfter;
                }
            }

            Logger.Info("Perf", $"Dictation pipeline ({durationSeconds:0.1}s audio): reload={reloadMs}ms, asr={asrMs}ms, format={formatMs}ms, total={perfTotal.ElapsedMilliseconds}ms");
            RecordCompletedResult(finalText, wasPolished ? rawText : null, durationSeconds, wasPolished, _recordingTargetApp);

            if (copyOnly)
            {
                TextInsertion.CopyToClipboard(finalText);
                Sounds.Play(SoundFeedbackEvent.TranscriptionSucceeded, GeneralSettings.SoundFeedbackEnabled);
                SetPhase(AppPhase.Ready);
                ShowTransientNotice(IsIncognito ? "Copied · incognito (not saved)" : "Copied to clipboard", isError: false, durationMs: 1800);
                return;
            }

            var formattedText = DictationInsertionTextFormatter.FormatForInsertion(finalText, caretContext.PreviousChar, caretContext.NextChar);
            var textToInsert = GeneralSettings.AppendTrailingSpace && caretContext.NextChar is null && !formattedText.EndsWith(" ")
                ? formattedText + " "
                : formattedText;
            bool inserted = await TextInsertion.InsertTextAsync(textToInsert, GeneralSettings.AutoSubmitEnabled || commandPressEnter);
            if (inserted)
            {
                Sounds.Play(SoundFeedbackEvent.TranscriptionSucceeded, GeneralSettings.SoundFeedbackEnabled);
                SetPhase(AppPhase.Ready);
                SetIndicator(new FloatingIndicatorState(IndicatorKind.Idle));
                if (IsIncognito) ShowTransientNotice("Incognito — not saved to history", isError: false, durationMs: 1600);
            }
            else
            {
                TextInsertion.CopyToClipboard(finalText);
                Sounds.Play(SoundFeedbackEvent.Error, GeneralSettings.SoundFeedbackEnabled);
                SetPhase(AppPhase.Ready);
                var blockedReason = TextInsertion.LastBlockedReason;
                var notice = !string.IsNullOrWhiteSpace(blockedReason)
                    ? blockedReason
                    : $"Copied to clipboard — press {GeneralSettings.Hotkeys.PasteLastTranscript.DisplayString} to paste.";
                ShowTransientNotice(notice, isError: true, durationMs: 3200);
            }
        }
        catch (NoSpeechDetectedException)
        {
            Sounds.Play(SoundFeedbackEvent.Error, GeneralSettings.SoundFeedbackEnabled);
            SetPhase(AppPhase.Ready);
            ShowTransientNotice("No speech detected", isError: false, durationMs: 1400);
        }
        catch (Exception ex)
        {
            Logger.Error("Dictation", "Transcription or insertion failed", ex);
            Sounds.Play(SoundFeedbackEvent.Error, GeneralSettings.SoundFeedbackEnabled);
            SetPhase(AppPhase.Ready);
            ShowTransientNotice(ex.Message, isError: true, durationMs: 2800);
        }
        finally
        {
            if (Phase == AppPhase.Ready)
            {
                ScheduleIdleModelUnload(justFinishedTranscription: true);
            }
        }
    }

    public async Task PasteLastTranscriptAsync()
    {
        var last = History.Latest;
        if (last is null || string.IsNullOrWhiteSpace(last.Text))
        {
            ShowTransientNotice("No previous transcript to paste.", isError: false, durationMs: 1500);
            return;
        }

        await TextInsertion.InsertTextAsync(last.Text, autoSubmit: false);
        Sounds.Play(SoundFeedbackEvent.TranscriptionSucceeded, GeneralSettings.SoundFeedbackEnabled);
    }

    private void RecordCompletedResult(string text, string? rawText, double durationSeconds, bool wasPolished, ForegroundAppInfo? targetApp)
    {
        // Per-app incognito: excluded apps get no history entry (and no stats) at all.
        if (IsIncognito)
        {
            return;
        }

        var privacy = GeneralSettings.Privacy;
        var storedText = text;
        string? storedRawText = rawText;
        var historyTargets = privacy.HistoryTargets;
        if (historyTargets != RedactionTargets.None)
        {
            storedText = SensitiveDataRedactor.Redact(text, historyTargets).Text;
            if (rawText is not null)
            {
                storedRawText = SensitiveDataRedactor.Redact(rawText, historyTargets).Text;
            }
        }

        var result = new RecentResult
        {
            Id = Guid.NewGuid(),
            Text = storedText,
            RawText = storedRawText,
            CreatedAt = DateTimeOffset.Now,
            DurationSeconds = durationSeconds,
            WasLlmPolished = wasPolished,
            AppProcessName = targetApp?.ProcessName,
            AppDisplayName = targetApp?.DisplayName,
            ModelId = Transcription.LoadedModel?.DisplayName ?? GeneralSettings.SelectedAsrModelId
        };
        History.Add(result);
        Stats.Record(result);
        NotifyChanged();
    }

    public async Task<(bool Ok, string Message)> ReformatTranscriptAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var item = History.Items.FirstOrDefault(r => r.Id == id);
        if (item is null) return (false, "Transcript not found.");
        if (!MagicFormat.IsReady(LlmSettings)) return (false, "Configure AI Polish first.");

        var source = string.IsNullOrWhiteSpace(item.RawText) ? item.Text : item.RawText;
        var corrected = PronunciationReplacer.Apply(source, LlmSettings.PronunciationDictionary);
        var hasTranslate = !string.IsNullOrWhiteSpace(GeneralSettings.TranslateToLanguage);
        var polish = await MagicFormat.PolishAsync(
            corrected,
            LlmSettings,
            item.AppProcessName,
            cancellationToken,
            translateToLanguage: hasTranslate ? GeneralSettings.TranslateToLanguage : null,
            dictationLanguageHint: GeneralSettings.ActiveDictationLanguage);

        if (!polish.WasPolished)
            return (false, polish.FallbackReason ?? "AI Polish did not modify the transcript.");

        var finalText = PronunciationReplacer.Apply(polish.Text, LlmSettings.PronunciationDictionary);
        finalText = VoiceSnippetMatcher.ApplyInline(finalText, LlmSettings.VoiceSnippets);
        History.Update(id, finalText, wasPolished: true);
        NotifyChanged();
        return (true, "Transcript reformatted.");
    }

    public IReadOnlyList<string> LearnVocabularyFromEdit(string originalText, string editedText)
    {
        if (!LlmSettings.LearnFromEditsEnabled)
            return Array.Empty<string>();
        if (string.IsNullOrWhiteSpace(originalText) || string.IsNullOrWhiteSpace(editedText))
            return Array.Empty<string>();

        var extracted = EditLearningService.ExtractLearnedTerms(
            originalText,
            editedText,
            LlmSettings.AllVocabularyTerms());

        if (extracted.Count == 0)
            return Array.Empty<string>();

        var added = new List<string>();
        foreach (var term in extracted)
        {
            if (LlmSettings.AddVocabularyTerm(term, autoLearned: true))
            {
                added.Add(term);
            }
        }

        if (added.Count > 0)
        {
            SaveLlmSettings();
            Logger.Info("EditLearning", $"Auto-learned vocabulary: {string.Join(", ", added)}");
        }
        return added;
    }

    public IReadOnlyList<string> UpdateTranscriptText(Guid id, string editedText)
    {
        var item = History.Items.FirstOrDefault(r => r.Id == id);
        if (item is null) return Array.Empty<string>();

        var original = item.Text;
        History.Update(id, editedText, item.WasLlmPolished);
        var learned = LearnVocabularyFromEdit(original, editedText);
        NotifyChanged();
        return learned;
    }

    // -------------------------------------------------------------------------
    // Meetings Lifecycle
    // -------------------------------------------------------------------------

    public MeetingRecord StartMeeting(string? title = null, string? callAppName = null)
    {
        if (ActiveMeeting is not null) return ActiveMeeting;

        var id = Guid.NewGuid();
        var record = new MeetingRecord
        {
            Id = id,
            Title = string.IsNullOrWhiteSpace(title) ? $"Meeting {DateTime.Now:MMM d, h:mm tt}" : title.Trim(),
            TitleSource = string.IsNullOrWhiteSpace(title) ? "placeholder" : "user",
            StartedAt = DateTimeOffset.Now,
            CallAppName = callAppName ?? MeetingCallDetector.DetectActiveCallApp(),
            Status = MeetingStatus.Recording,
            TemplateId = MeetingSettings.TemplateId
        };

        // Pause idle pre-roll so the meeting recorder has clean mic access
        AudioCapture.SetPreRollEnabled(false);

        MeetingRecorder.Start(
            MeetingStore.GetYouWavPath(id),
            MeetingStore.GetThemWavPath(id),
            GeneralSettings.PreferredInputDeviceId);

        record.HasCallTrack = MeetingRecorder.HasCallTrack;
        MeetingStore.SaveRecord(record);
        ActiveMeeting = record;
        if (Transcription.LoadedModel is not null)
        {
            LiveMeetingTranscriber.Start(id, MeetingRecorder);
        }
        NotifyChanged();
        return record;
    }

    public void PauseOrResumeMeeting()
    {
        if (ActiveMeeting is null) return;
        if (MeetingRecorder.IsPaused)
        {
            MeetingRecorder.Resume();
            ActiveMeeting.Status = MeetingStatus.Recording;
        }
        else
        {
            MeetingRecorder.Pause();
            ActiveMeeting.Status = MeetingStatus.Paused;
        }
        MeetingStore.SaveRecord(ActiveMeeting);
        NotifyChanged();
    }

    public async Task<MeetingRecord?> StopMeetingAndProcessAsync(CancellationToken cancellationToken = default)
    {
        var record = ActiveMeeting;
        if (record is null) return null;

        var pauses = MeetingRecorder.Stop();
        var liveSegments = LiveMeetingTranscriber.IsRunning
            ? await LiveMeetingTranscriber.FlushAndStopAsync(record.CallPlayedOnSpeakers, cancellationToken)
            : new List<MeetingSegment>();
        record.Pauses = pauses.ToList();
        record.EndedAt = DateTimeOffset.Now;
        record.Status = MeetingStatus.Finishing;
        MeetingStore.SaveRecord(record);
        ActiveMeeting = null;
        SyncAudioPreRoll();
        NotifyChanged();

        try
        {
            var meetingModelId = MeetingSettings.TranscriptModelId;
            bool useMeetingModel = false;
            if (!string.IsNullOrWhiteSpace(meetingModelId))
            {
                await EnsureMeetingModelLoadedAsync(meetingModelId, cancellationToken);
                useMeetingModel = Transcription.LoadedModel is { } loaded &&
                                  string.Equals(loaded.Id, meetingModelId, StringComparison.OrdinalIgnoreCase);
            }
            if (Transcription.LoadedModel is null)
            {
                await EnsureSelectedModelLoadedAsync(cancellationToken);
            }

            if (Transcription.LoadedModel is null && liveSegments.Count == 0)
            {
                record.Status = MeetingStatus.NotTranscribed;
                record.TranscriptFailure = "No speech model loaded.";
                MeetingStore.SaveRecord(record);
                NotifyChanged();
                return record;
            }

            // A dedicated meeting model re-transcribes the saved audio for accuracy;
            // otherwise reuse live segments and only re-run when nothing was captured live.
            var segments = useMeetingModel
                ? await MeetingTranscriber.TranscribeMeetingAsync(record, null, cancellationToken)
                : liveSegments.Count > 0
                    ? liveSegments
                    : await MeetingTranscriber.TranscribeMeetingAsync(record, null, cancellationToken);
            if (segments.Count == 0 && string.IsNullOrWhiteSpace(MeetingStore.LoadNotes(record.Id)))
            {
                record.Status = MeetingStatus.NoSpeech;
                MeetingStore.SaveRecord(record);
                MeetingStore.ApplyAudioRetention(record, MeetingSettings.AudioRetention);
                NotifyChanged();
                return record;
            }

            if (MagicFormat.IsReady(LlmSettings))
            {
                await RegenerateMeetingSummaryAsync(record.Id, record.TemplateId, cancellationToken);
            }
            else
            {
                record.Status = MeetingStatus.Done;
                MeetingStore.SaveRecord(record);
            }

            MeetingStore.ApplyAudioRetention(record, MeetingSettings.AudioRetention);
            NotifyChanged();
            return MeetingStore.LoadRecord(record.Id) ?? record;
        }
        catch (Exception ex)
        {
            Logger.Error("Meetings", "Failed finishing meeting", ex);
            record.Status = MeetingStatus.Interrupted;
            record.TranscriptFailure = ex.Message;
            MeetingStore.SaveRecord(record);
            NotifyChanged();
            return record;
        }
        finally
        {
            // Restore with an independent token: cleanup must not be cancelled halfway.
            await RestoreDictationModelAsync(CancellationToken.None);
        }
    }

    public async Task<MeetingRecord> TranscribeExternalMediaFileAsync(
        string filePath,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            throw new FileNotFoundException("Audio or video file not found.", filePath);

        if (!string.IsNullOrWhiteSpace(MeetingSettings.TranscriptModelId))
        {
            await EnsureMeetingModelLoadedAsync(MeetingSettings.TranscriptModelId, cancellationToken);
        }
        if (Transcription.LoadedModel is null)
        {
            await EnsureSelectedModelLoadedAsync(cancellationToken);
        }
        if (Transcription.LoadedModel is null)
        {
            throw new InvalidOperationException("No speech model is loaded. Download a speech model first.");
        }

        var record = new MeetingRecord
        {
            Id = Guid.NewGuid(),
            Title = Path.GetFileNameWithoutExtension(filePath),
            TitleSource = "user",
            StartedAt = DateTimeOffset.Now,
            HasCallTrack = true,
            CallAppName = "Imported File",
            Status = MeetingStatus.Finishing,
            TemplateId = MeetingSettings.TemplateId
        };
        MeetingStore.SaveRecord(record);
        NotifyChanged();

        try
        {
            var segments = await MeetingTranscriber.TranscribeExternalFileAsync(record, filePath, progress, cancellationToken);
            record.EndedAt = DateTimeOffset.Now;
            if (segments.Count == 0)
            {
                record.Status = MeetingStatus.NoSpeech;
                MeetingStore.SaveRecord(record);
                NotifyChanged();
                return record;
            }

            if (MagicFormat.IsReady(LlmSettings))
            {
                await RegenerateMeetingSummaryAsync(record.Id, record.TemplateId, cancellationToken);
            }
            else
            {
                record.Status = MeetingStatus.Done;
                MeetingStore.SaveRecord(record);
            }

            NotifyChanged();
            return MeetingStore.LoadRecord(record.Id) ?? record;
        }
        catch (Exception ex)
        {
            Logger.Error("Meetings", $"Failed transcribing external file '{filePath}'", ex);
            record.Status = MeetingStatus.Interrupted;
            record.TranscriptFailure = ex.Message;
            record.EndedAt = DateTimeOffset.Now;
            MeetingStore.SaveRecord(record);
            NotifyChanged();
            return record;
        }
        finally
        {
            // Restore with an independent token: cleanup must not be cancelled halfway.
            await RestoreDictationModelAsync(CancellationToken.None);
        }
    }

    public int RenameMeetingSpeaker(Guid meetingId, string oldLabel, string newLabel)
    {
        int updated = MeetingStore.RenameSpeaker(meetingId, oldLabel, newLabel);
        if (updated > 0) NotifyChanged();
        return updated;
    }

    public async Task RegenerateMeetingSummaryAsync(Guid meetingId, string templateId, CancellationToken cancellationToken = default)
    {
        var record = MeetingStore.LoadRecord(meetingId);
        if (record is null) return;

        record.TemplateId = templateId;
        record.Status = MeetingStatus.Summarizing;
        record.SummaryFailure = null;
        MeetingStore.SaveRecord(record);
        NotifyChanged();

        try
        {
            var segments = MeetingStore.LoadSegments(meetingId);
            var notes = MeetingStore.LoadNotes(meetingId);
            var template = MeetingTemplates.Find(templateId);

            var (title, summary) = await MeetingSummaryWriter.SummarizeAsync(record, segments, notes, template, LlmSettings, cancellationToken);
            if (record.TitleSource != "user" && !string.IsNullOrWhiteSpace(title))
            {
                record.Title = title;
                record.TitleSource = "generated";
            }
            MeetingStore.SaveSummary(meetingId, summary);
            record.Status = MeetingStatus.Done;
            record.SummaryEngine = MagicFormat.CanUseLocalGemma(LlmSettings) ? "Local Gemma" : LlmSettings.ResolvedApiModelId;
            MeetingStore.SaveRecord(record);
        }
        catch (Exception ex)
        {
            Logger.Error("Meetings", "Summary generation failed", ex);
            record.Status = MeetingStatus.SummaryFailed;
            record.SummaryFailure = ex.Message;
            MeetingStore.SaveRecord(record);
        }
        NotifyChanged();
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private void SetPhase(AppPhase next)
    {
        Phase = next;
        Hotkeys.IsCancelShortcutEnabled = next == AppPhase.Recording;
        NotifyChanged();
    }

    private void SetIndicator(FloatingIndicatorState state)
    {
        Indicator = state;
        NotifyChanged();
    }

    public void ShowTransientNotice(string message, bool isError, int durationMs = 2000)
    {
        _noticeCts?.Cancel();
        _noticeCts = new CancellationTokenSource();
        var ct = _noticeCts.Token;

        SetIndicator(new FloatingIndicatorState(IndicatorKind.Notice, Message: message, IsError: isError));
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(durationMs, ct);
                if (Phase == AppPhase.Ready && Indicator.Kind == IndicatorKind.Notice)
                {
                    SetIndicator(new FloatingIndicatorState(IndicatorKind.Idle));
                }
            }
            catch (OperationCanceledException) { }
        }, ct);
    }

    private void NotifyChanged() => StateChanged?.Invoke();

    public void Dispose()
    {
        _downloadCts?.Cancel();
        _noticeCts?.Cancel();
        _tapExpiryCts?.Cancel();
        CancelIdleUnload();
        _livePreview.Dispose();
        LiveMeetingTranscriber.Dispose();
        Hotkeys.Dispose();
        AudioCapture.Dispose();
        AudioDucker.Dispose();
        Updates.Dispose();
        MeetingRecorder.Dispose();
        Transcription.Dispose();
        LlamaServer.Dispose();
        GeneralSettingsStore.Dispose();
        LlmSettingsStore.Dispose();
        MeetingSettingsStore.Dispose();
        Stats.Dispose();
        Logger.Dispose();
        _modelOpLock.Dispose();
    }
}
