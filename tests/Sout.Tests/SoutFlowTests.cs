using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Sout.Core.App;
using Sout.Core.Audio;
using Sout.Core.Control;
using Sout.Core.Dictation;
using Sout.Core.Library;
using Sout.Core.MagicFormat;
using Sout.Core.Meetings;
using Sout.Core.Privacy;
using Sout.Core.Settings;
using Sout.Core.Shared;
using Sout.Core.SpeechModels;
using Xunit;

namespace Sout.Tests;

public sealed class SoutFlowTests : IDisposable
{
    private readonly string _tempDir;
    private readonly AppPaths _paths;

    public SoutFlowTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "sout-tests-" + Guid.NewGuid().ToString("N"));
        _paths = new AppPaths(_tempDir, "sout-test-pipe-" + Guid.NewGuid().ToString("N"));
        _paths.EnsureDirectories();
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void DictationGesture_SupportsHold_DoubleTapLock_ChordCancel_AndShortTapDiscard()
    {
        var g = new DictationShortcutGesture();
        var t0 = new DateTime(2026, 12, 11, 10, 0, 0, DateTimeKind.Utc);

        // 1. Hold >= 0.3s -> Finish
        Assert.True(g.OnKeyDown(t0, out bool start));
        Assert.True(start);
        Assert.Equal(GestureReleaseAction.Finish, g.OnKeyUp(t0.AddMilliseconds(450)));

        // 2. Double-tap < 0.3s -> LockHandsFree, then next tap -> Finish
        Assert.True(g.OnKeyDown(t0.AddSeconds(2), out start));
        Assert.True(start);
        Assert.Equal(GestureReleaseAction.WaitForSecondTap, g.OnKeyUp(t0.AddSeconds(2.1)));
        Assert.True(g.OnKeyDown(t0.AddSeconds(2.25), out start));
        Assert.False(start); // Already recording
        Assert.Equal(GestureReleaseAction.LockHandsFree, g.OnKeyUp(t0.AddSeconds(2.35)));
        Assert.True(g.IsLocked);
        Assert.True(g.OnKeyDown(t0.AddSeconds(5), out _));
        Assert.Equal(GestureReleaseAction.Finish, g.OnKeyUp(t0.AddSeconds(5.1)));
        Assert.False(g.IsLocked);

        // 3. Chord pressed while held -> Discard
        Assert.True(g.OnKeyDown(t0.AddSeconds(7), out _));
        g.OnChordKeyPressed();
        Assert.Equal(GestureReleaseAction.Discard, g.OnKeyUp(t0.AddSeconds(7.5)));

        // 4. Single short tap expires -> CheckSecondTapExpired returns true
        Assert.True(g.OnKeyDown(t0.AddSeconds(9), out _));
        Assert.Equal(GestureReleaseAction.WaitForSecondTap, g.OnKeyUp(t0.AddSeconds(9.08)));
        Assert.True(g.CheckSecondTapExpired(t0.AddSeconds(9.5)));
    }

    [Fact]
    public void InsertionFormatter_AdjustsSpacingAndCapitalizationAroundCaret()
    {
        Assert.Equal(" world", DictationInsertionTextFormatter.FormatForInsertion("World", previousChar: 'o', nextChar: null));
        Assert.Equal(" API", DictationInsertionTextFormatter.FormatForInsertion("API", previousChar: 'e', nextChar: null));
        Assert.Equal("hello ", DictationInsertionTextFormatter.FormatForInsertion("Hello.", previousChar: 'a', nextChar: 't').TrimStart());
    }

    [Fact]
    public void PartialTranscriptStabilizer_PreservesStablePrefix()
    {
        var stab = new PartialTranscriptStabilizer();
        Assert.Equal("Send the report by", stab.Update("Send the report by"));
        // Minor punctuation/casing jitter on prefix is preserved while new tail appends
        var next = stab.Update("send the report by Friday morning");
        Assert.Equal("Send the report by Friday morning", next);
    }

    [Fact]
    public void AudioPreprocessorAndChunker_NormalizeQuietAudioAndSplitAtQuietWindow()
    {
        var quiet = new float[16000];
        for (int i = 0; i < quiet.Length; i++) quiet[i] = 0.005f * MathF.Sin(i * 0.1f);

        var prepped = AudioRecognitionPreprocessor.Prepare(quiet, appendTrailingSilenceForParakeet: true);
        Assert.Equal(16000 + 6400, prepped.Length);
        Assert.True(prepped.Take(16000).Max(Math.Abs) > 0.01f);

        // 10s audio chunked at 6s max
        var longAudio = new float[16000 * 10];
        Array.Fill(longAudio, 0.2f);
        // Carve a quiet valley around 4.0s
        Array.Clear(longAudio, 16000 * 4, 3200);
        var chunks = AudioChunker.Split(longAudio, 16000 * 6);
        Assert.Equal(2, chunks.Count);
        Assert.Equal(longAudio.Length, chunks.Sum(c => c.Length));
    }

    [Fact]
    public void DictationStats_ComputesWpm_TimeSaved_Streak_And14DaySeries()
    {
        var stats = new DictationStatsStore(_paths.StatsPath);
        var today = new DateTimeOffset(2026, 12, 11, 14, 0, 0, TimeSpan.Zero);

        stats.Record(new RecentResult
        {
            Text = string.Join(' ', Enumerable.Repeat("word", 120)),
            DurationSeconds = 60,
            CreatedAt = today
        });
        stats.Record(new RecentResult
        {
            Text = string.Join(' ', Enumerable.Repeat("word", 80)),
            DurationSeconds = 40,
            CreatedAt = today.AddDays(-1)
        });

        Assert.Equal(2, stats.LifetimeSessions);
        Assert.Equal(200, stats.LifetimeWords);
        Assert.Equal(120, stats.AverageWpm);
        // 200 words at 40 WPM = 300s typing; minus 100s speaking = 200s saved
        Assert.Equal(200, (int)Math.Round(stats.TimeSaved.TotalSeconds));
        Assert.Equal(2, stats.CurrentStreakDays(DateOnly.FromDateTime(today.LocalDateTime)));

        var series = stats.DailyWordCounts(14, DateOnly.FromDateTime(today.LocalDateTime));
        Assert.Equal(14, series.Count);
        Assert.Equal(120, series[^1].Words);
        Assert.Equal(80, series[^2].Words);
    }

    [Fact]
    public void EditLearning_ExtractsPhoneticallySimilarProperNouns()
    {
        var learned = EditLearningService.ExtractLearnedTerms(
            insertedText: "Let's deploy the soot server using sherpa",
            editedText: "Let's deploy the Sout server using SherpaOnnx",
            existingVocabulary: Array.Empty<string>());

        Assert.Contains("Sout", learned);
    }

    [Fact]
    public void MeetingEchoFilter_AndMarkdownExport_WorkEndToEnd()
    {
        var segments = new List<MeetingSegment>
        {
            new(Guid.NewGuid(), MeetingTrack.Them, 0, 16000, "Can we ship the release tomorrow"),
            new(Guid.NewGuid(), MeetingTrack.You, 4000, 18000, "can we ship the release tomorrow"), // Echo
            new(Guid.NewGuid(), MeetingTrack.You, 32000, 48000, "Yes, the Windows build is ready.")
        };

        var filtered = MeetingTranscriptFormatter.FilterEcho(segments, callPlayedOnSpeakers: true);
        Assert.Equal(2, filtered.Count);

        var rec = new MeetingRecord { Title = "Release Sync", HasCallTrack = true };
        var md = MeetingTranscriptFormatter.ExportMarkdown(rec, "## Overview\nShipped.", "Check installers.", filtered);
        Assert.Contains("# Release Sync", md);
        Assert.Contains("[00:00] Them: Can we ship the release tomorrow", md);
        Assert.Contains("[00:02] You: Yes, the Windows build is ready.", md);
        Assert.Contains("## Notes", md);
    }

    [Fact]
    public async Task AppState_FullDictationFlow_AndControlRouter_WorkEndToEnd()
    {
        var fakeAudio = new FakeAudioCapture();
        var fakeAsr = new FakeTranscription("Hello from Windows Sout");
        var fakeHotkeys = new FakeHotkeys();
        var fakeInsert = new FakeTextInsertion();
        var fakeSounds = new FakeSounds();

        using var state = new AppState(
            paths: _paths,
            vault: new InMemoryCredentialVault(),
            audioCapture: fakeAudio,
            transcription: fakeAsr,
            hotkeys: fakeHotkeys,
            textInsertion: fakeInsert,
            sounds: fakeSounds);

        // Simulate model already loaded
        await fakeAsr.LoadModelAsync(AsrModelCatalog.Default, _tempDir);
        state.StartHotkeys();

        // Trigger manual dictation flow: start -> stop & transcribe -> insert -> history & stats updated
        // Force phase to Ready by bootstrapping with a fake installed model or calling ToggleManualDictation after Load
        var modelDir = state.Models.GetModelDirectory(AsrModelCatalog.Default);
        Directory.CreateDirectory(modelDir);
        foreach (var req in AsrModelCatalog.Default.Manifest.RequiredFiles)
            File.WriteAllText(Path.Combine(modelDir, req), "stub");

        await state.BootstrapAsync();
        Assert.Equal(AppPhase.Ready, state.Phase);

        state.StartDictation(DictationDestination.SystemInsertion, IndicatorKind.Listening);
        Assert.Equal(AppPhase.Recording, state.Phase);
        Assert.True(fakeHotkeys.IsCancelShortcutEnabled);

        await state.StopAndTranscribeAsync();

        Assert.Equal(AppPhase.Ready, state.Phase);
        Assert.False(fakeHotkeys.IsCancelShortcutEnabled);
        Assert.Equal("Hello from Windows Sout", fakeInsert.LastInsertedText);
        Assert.Single(state.History.Items);
        Assert.Equal(1, state.Stats.LifetimeSessions);
        Assert.Contains(SoundFeedbackEvent.TranscriptionSucceeded, fakeSounds.Played);

        // Verify ControlRouter access gate + methods
        var router = new ControlRouter(state);
        var blocked = JsonNode.Parse(router.HandleJsonRpcLine("""{"jsonrpc":"2.0","id":1,"method":"history.list"}"""))!;
        Assert.Equal("access_off", blocked["error"]!["code"]!.GetValue<string>());

        state.GeneralSettings.CommandLineAccessEnabled = true;
        var allowed = JsonNode.Parse(router.HandleJsonRpcLine("""{"jsonrpc":"2.0","id":2,"method":"history.list"}"""))!;
        Assert.Equal("Hello from Windows Sout", allowed["result"]!["items"]![0]!["text"]!.GetValue<string>());

        var vocabAdd = JsonNode.Parse(router.HandleJsonRpcLine("""{"jsonrpc":"2.0","id":3,"method":"vocabulary.add","params":{"term":"Parakeet"}}"""))!;
        Assert.True(vocabAdd["result"]!["added"]!.GetValue<bool>());
    }

    // -------------------------------------------------------------------------
    // Outside-world test seams
    // -------------------------------------------------------------------------

    [Fact]
    public void Win32SendInputStruct_HasExactPlatformSize()
    {
        int expected = Environment.Is64BitProcess ? 40 : 28;
        Assert.Equal(expected, Win32TextInsertionService.NativeInputStructSize);
    }

    [Fact]
    public void MagicFormat_CustomModelAndEndpointNormalization_Work()
    {
        var s = new LlmSettings
        {
            ModelPreset = LlmModelPreset.Gemini25Flash,
            CustomModelId = "qwen/qwen3-32b",
            EndpointUrl = "https://generativelanguage.googleapis.com/v1beta/openai"
        };

        Assert.Equal("qwen/qwen3-32b", s.ResolvedApiModelId);
        Assert.Equal("https://generativelanguage.googleapis.com/v1beta/openai/chat/completions", s.NormalizedEndpointUrl);

        s.EndpointUrl = "https://api.groq.com/openai/v1";
        Assert.Equal("https://api.groq.com/openai/v1/chat/completions", s.NormalizedEndpointUrl);
    }

    [Fact]
    public void SpeechModelCatalog_LoadsCuratedModelsWithAccurateGradesAndRanking()
    {
        Assert.True(AsrModelCatalog.Entries.Count >= 30);

        var cohere2 = AsrModelCatalog.FindById("cohereTranscribe2Gguf");
        Assert.NotNull(cohere2);
        Assert.Equal("cohere-transcribe-2.0", cohere2!.Id);
        Assert.Equal("A", cohere2.GetGradeForLanguage("en").Label);
        Assert.Equal("A", cohere2.GetGradeForLanguage("fr").Label);
        Assert.Equal("B−", cohere2.GetGradeForLanguage("ar").Label);

        var ranked = AsrModelCatalog.RankForLanguages(new[] { "en", "fr", "ar" });
        Assert.NotEmpty(ranked);
        Assert.Equal("cohere-transcribe-2.0", ranked[0].Model.Id);
        Assert.Contains(ranked, r => r.Model.Id == "cohere-transcribe-2.0-nano" && r.Badge == "Recommended");
    }

    [Fact]
    public void SeparateHoldAndToggleShortcuts_AndUnloadDelays_Work()
    {
        var bindings = HotkeyBindings.CreateDefault();
        var f9 = new HotkeyConfiguration(0x78, HotkeyModifiers.None);
        Assert.True(bindings.TrySetToggleDictation(f9, out var err));
        Assert.Null(err);
        Assert.Equal(f9, bindings.ToggleDictation);

        // Collision with Dictation key is rejected
        Assert.False(bindings.TrySetToggleDictation(bindings.Dictation, out var collisionErr));
        Assert.False(string.IsNullOrWhiteSpace(collisionErr));

        Assert.Null(AppState.GetUnloadDelay(Sout.Core.Settings.ModelUnloadTimeout.Never));
        Assert.Equal(TimeSpan.Zero, AppState.GetUnloadDelay(Sout.Core.Settings.ModelUnloadTimeout.Immediately));
        Assert.Equal(TimeSpan.FromHours(1), AppState.GetUnloadDelay(Sout.Core.Settings.ModelUnloadTimeout.After1Hour));
        Assert.Equal(Sout.Core.Settings.ModelUnloadTimeout.After5Minutes, new Sout.Core.Settings.GeneralSettings().ModelUnloadTimeout);
    }

    [Fact]
    public void VoiceSnippets_AndPronunciationDictionary_WorkDeterministically()
    {
        var snippets = new List<VoiceSnippet>
        {
            new() { Trigger = "my calendar link", Expansion = "https://cal.com/zanda/30min" }
        };

        Assert.True(VoiceSnippetMatcher.TryExpand("  My Calendar Link. ", snippets, out var expanded));
        Assert.Equal("https://cal.com/zanda/30min", expanded);
        Assert.False(VoiceSnippetMatcher.TryExpand("send my calendar link tomorrow", snippets, out _));
        Assert.Equal("Send it to https://cal.com/zanda/30min tomorrow.", VoiceSnippetMatcher.ApplyInline("Send it to my calendar link tomorrow.", snippets));

        var dict = new List<PronunciationEntry>
        {
            new() { Term = "Sout", SoundsLikeRaw = "sowt, south" },
            new() { Term = "kubectl", SoundsLikeRaw = "cube control, cube ctl" }
        };
        var fixedText = PronunciationReplacer.Apply("Run cube control with sowt on southbridge.", dict);
        Assert.Equal("Run kubectl with Sout on southbridge.", fixedText);

        var settings = new LlmSettings { KeywordsRaw = "PostgreSQL", PronunciationDictionary = dict };
        var terms = settings.AllVocabularyTerms();
        Assert.Contains("Sout", terms);
        Assert.Contains("kubectl", terms);
        Assert.Contains("PostgreSQL", terms);
    }

    [Fact]
    public async Task AutoDuck_DucksAndRestores_AndCopyOnlySkipsInsertion()
    {
        var fakeAudio = new FakeAudioCapture();
        var fakeAsr = new FakeTranscription("Copy only test");
        var fakeInsert = new FakeTextInsertion();
        var fakeDucker = new NoOpSystemAudioDucker();

        using var state = new AppState(
            paths: _paths,
            vault: new InMemoryCredentialVault(),
            audioCapture: fakeAudio,
            transcription: fakeAsr,
            hotkeys: new FakeHotkeys(),
            textInsertion: fakeInsert,
            sounds: new FakeSounds(),
            audioDucker: fakeDucker);

        var modelDir = state.Models.GetModelDirectory(AsrModelCatalog.Default);
        Directory.CreateDirectory(modelDir);
        foreach (var req in AsrModelCatalog.Default.Manifest.RequiredFiles)
            File.WriteAllText(Path.Combine(modelDir, req), "stub");

        await state.BootstrapAsync();
        state.GeneralSettings.AutoDuckSystemAudio = true;
        state.GeneralSettings.AutoDuckVolumePercent = 15;

        state.StartDictation(DictationDestination.SystemInsertion, IndicatorKind.ListeningManual);
        await Task.Delay(30);
        Assert.True(fakeDucker.IsDucked);

        await state.StopAndCopyOnlyAsync();
        Assert.False(fakeDucker.IsDucked);
        Assert.Equal("Copy only test", fakeInsert.ClipboardText);
        Assert.Null(fakeInsert.LastInsertedText);
    }

    [Fact]
    public async Task LazyBootstrap_LoadsOnDemand_AndUnloadsOnTrayMinimize()
    {
        var fakeAudio = new FakeAudioCapture();
        var fakeAsr = new FakeTranscription("Lazy loaded speech");
        using var state = new AppState(
            paths: _paths,
            vault: new InMemoryCredentialVault(),
            audioCapture: fakeAudio,
            transcription: fakeAsr,
            hotkeys: new FakeHotkeys(),
            textInsertion: new FakeTextInsertion(),
            sounds: new FakeSounds());

        var modelDir = state.Models.GetModelDirectory(AsrModelCatalog.Default);
        Directory.CreateDirectory(modelDir);
        foreach (var req in AsrModelCatalog.Default.Manifest.RequiredFiles)
            File.WriteAllText(Path.Combine(modelDir, req), "stub");

        await state.BootstrapAsync();
        Assert.Equal(AppPhase.Ready, state.Phase);
        Assert.Null(fakeAsr.LoadedModel); // Lazy: not loaded at startup
        Assert.True(state.IsModelUnloadedForIdle);

        state.StartDictation(DictationDestination.SystemInsertion, IndicatorKind.Listening);
        await state.StopAndTranscribeAsync();
        Assert.NotNull(fakeAsr.LoadedModel); // Loaded on demand
        Assert.False(state.IsModelUnloadedForIdle);

        state.GeneralSettings.UnloadModelOnTrayMinimize = true;
        await state.UnloadModelForTrayAsync();
        Assert.Null(fakeAsr.LoadedModel); // Unloaded on tray minimize
        Assert.True(state.IsModelUnloadedForIdle);
    }

    [Fact]
    public void HistoryStore_ReturnsCachedSnapshot_AndRecoversFromCorruptJournalLine()
    {
        var store = new HistoryStore(_paths.HistoryPath);
        store.Add(new RecentResult { Text = "First entry", DurationSeconds = 1.2 });
        store.Add(new RecentResult { Text = "Second entry", DurationSeconds = 2.4 });

        var snap1 = store.Items;
        var snap2 = store.Items;
        Assert.Same(snap1, snap2); // O(1) cached snapshot, zero copy
        Assert.Equal(2, snap1.Count);

        // Append a corrupt journal line and reload
        File.AppendAllText(_paths.HistoryPath + ".ndjson", "{not valid json\n");
        var reloaded = new HistoryStore(_paths.HistoryPath);
        Assert.Equal(2, reloaded.Items.Count);
        Assert.Equal("Second entry", reloaded.Latest?.Text);
    }

    [Fact]
    public async Task ControlServer_HandlesMultipleRequestsOnSinglePipeConnection()
    {
        using var state = new AppState(
            paths: _paths,
            vault: new InMemoryCredentialVault(),
            audioCapture: new FakeAudioCapture(),
            transcription: new FakeTranscription("ok"),
            hotkeys: new FakeHotkeys(),
            textInsertion: new FakeTextInsertion(),
            sounds: new FakeSounds());

        using var server = new ControlServer(state);
        server.Start();

        using var client = new System.IO.Pipes.NamedPipeClientStream(".", _paths.PipeName, System.IO.Pipes.PipeDirection.InOut);
        await client.ConnectAsync(3000);
        using var writer = new StreamWriter(client, new System.Text.UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        using var reader = new StreamReader(client, System.Text.Encoding.UTF8, leaveOpen: true);

        await writer.WriteLineAsync("""{"jsonrpc":"2.0","id":1,"method":"app.version"}""");
        var r1 = JsonNode.Parse((await reader.ReadLineAsync())!)!;
        Assert.Equal(1, r1["id"]!.GetValue<int>());

        await writer.WriteLineAsync("""{"jsonrpc":"2.0","id":2,"method":"app.status"}""");
        var r2 = JsonNode.Parse((await reader.ReadLineAsync())!)!;
        Assert.Equal(2, r2["id"]!.GetValue<int>());
    }

    [Fact]
    public async Task MagicFormat_BreakerSkipsRepeatedConfigFailures()
    {
        using var logger = new AppLogger(_paths);
        var vault = new InMemoryCredentialVault();
        vault.SetSecret(LlmSettings.ApiKeyVaultKey, "test-key");

        var handler = new CountingHandler(
            System.Net.HttpStatusCode.NotFound,
            """{"error":{"message":"model_not_found"}}""");
        var settings = new LlmSettings
        {
            Enabled = true,
            Provider = MagicFormatProvider.OpenAiCompatible,
            EndpointUrl = "https://api.groq.com/openai/v1",
            CustomModelId = "qwen/qwen3.8-27b"
        };

        var coordinator = new MagicFormatCoordinator(
            new ChatCompletionClient(new System.Net.Http.HttpClient(handler)),
            new LocalLlmModelManager(_paths, logger),
            new LlamaServerHost(logger),
            vault,
            logger);

        var first = await coordinator.PolishAsync("hello world", settings);
        Assert.False(first.WasPolished);
        Assert.Equal(1, handler.Requests);
        Assert.False(coordinator.IsReady(settings));

        // The breaker must return the raw transcript without another doomed HTTP call.
        var second = await coordinator.PolishAsync("hello again", settings);
        Assert.False(second.WasPolished);
        Assert.Equal(1, handler.Requests);
        Assert.Contains("misconfigured", second.FallbackReason);
    }

    [Fact]
    public async Task MagicFormat_CloudPolish_TokenizesSensitiveValues_AndRestoresBeforeReturning()
    {
        using var logger = new AppLogger(_paths);
        var vault = new InMemoryCredentialVault();
        vault.SetSecret(LlmSettings.ApiKeyVaultKey, "test-key");

        var handler = new CapturingHandler(
            """{"choices":[{"message":{"content":"Paid with [[SOUT_CARD_1]] by [[SOUT_EMAIL_1]]."}}]}""");
        var settings = new LlmSettings
        {
            Enabled = true,
            Provider = MagicFormatProvider.OpenAiCompatible,
            EndpointUrl = "https://api.example.com/openai/v1",
            CustomModelId = "test-model"
        };

        var coordinator = new MagicFormatCoordinator(
            new ChatCompletionClient(new System.Net.Http.HttpClient(handler)),
            new LocalLlmModelManager(_paths, logger),
            new LlamaServerHost(logger),
            vault,
            logger);
        coordinator.CloudRedactionTargets = () => RedactionTargets.All;

        var outcome = await coordinator.PolishAsync(
            "Paid with 4111 1111 1111 1111 by ada@example.com.",
            settings,
            surroundingContext: "Previous line had 4111 1111 1111 1111");

        Assert.True(outcome.WasPolished);
        Assert.Equal("Paid with 4111 1111 1111 1111 by ada@example.com.", outcome.Text);

        var sent = handler.LastRequestBody ?? "";
        Assert.DoesNotContain("4111 1111 1111 1111", sent);
        Assert.DoesNotContain("ada@example.com", sent);
        Assert.Contains("[[SOUT_CARD_1]]", sent);
        Assert.Contains("[[SOUT_EMAIL_1]]", sent);
    }

    [Fact]
    public void PerAppProfile_MatchesCommaSeparatedAndExeSuffix()
    {
        var settings = new LlmSettings();
        settings.AppPrompts.Add(new AppPromptBinding
        {
            ProcessName = "slack, discord.exe, ms-teams",
            AppDisplayName = "Chat",
            Prompt = "Keep it casual."
        });

        var match1 = settings.FindAppProfile("Discord");
        Assert.NotNull(match1);
        Assert.Equal("Chat", match1!.AppDisplayName);

        var match2 = settings.FindAppProfile("SLACK.EXE");
        Assert.NotNull(match2);
        Assert.Equal("Keep it casual.", settings.FindAppPrompt("ms-teams"));
        Assert.Null(settings.FindAppProfile("notepad"));
    }

    [Fact]
    public void AudioPreRollBuffer_WrapsAndDrainsInChronologicalOrder()
    {
        var ring = new AudioPreRollBuffer(capacitySamples: 5);
        ring.Write(new float[] { 1, 2, 3 });
        ring.Write(new float[] { 4, 5, 6, 7 });

        Assert.Equal(5, ring.Count);
        var drained = ring.Drain();
        Assert.Equal(new float[] { 3, 4, 5, 6, 7 }, drained);
        Assert.Equal(0, ring.Count);
        Assert.Empty(ring.Drain());

        // Writing larger than capacity keeps only the trailing capacity samples
        ring.Write(new float[] { 10, 11, 12, 13, 14, 15, 16 });
        Assert.Equal(new float[] { 12, 13, 14, 15, 16 }, ring.Drain());
    }

    [Fact]
    public void LanguageAndTranslateSwitchers_UpdateSettingsAndShowNotice()
    {
        using var state = new AppState(
            _paths,
            audioCapture: new FakeAudioCapture(),
            transcription: new FakeTranscription("hi"),
            hotkeys: new FakeHotkeys(),
            textInsertion: new FakeTextInsertion());
        state.SetActiveDictationLanguage("es");
        Assert.Equal("es", state.GeneralSettings.ActiveDictationLanguage);
        Assert.Equal(IndicatorKind.Notice, state.Indicator.Kind);
        Assert.Contains("ES", state.Indicator.Message);

        state.SetTranslateToLanguage("Japanese");
        Assert.Equal("Japanese", state.GeneralSettings.TranslateToLanguage);
        Assert.Contains("Japanese", state.Indicator.Message);

        state.SetTranslateToLanguage("");
        Assert.Equal("", state.GeneralSettings.TranslateToLanguage);
        Assert.Contains("off", state.Indicator.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MeetingMarkdownExport_IncludesYamlFrontmatterAndActionItemsTemplate()
    {
        Assert.Contains(MeetingTemplate.BuiltIns, t => t.Id == "action-items");

        var rec = new MeetingRecord
        {
            Title = "Q4 Planning: Sync",
            HasCallTrack = true,
            CallAppName = "Zoom",
            StartedAt = new DateTimeOffset(2026, 12, 11, 10, 0, 0, TimeSpan.Zero),
            EndedAt = new DateTimeOffset(2026, 12, 11, 10, 15, 0, TimeSpan.Zero)
        };
        var md = MeetingTranscriptFormatter.ExportMarkdown(rec, "## Decisions\n- Ship v1", "My note", Array.Empty<MeetingSegment>());
        Assert.StartsWith("---", md);
        Assert.Contains("tags: [meeting, sout]", md);
        Assert.Contains("app: \"Zoom\"", md);
        Assert.Contains("## Decisions", md);

        var fileName = MeetingTranscriptFormatter.BuildSafeExportFileName(rec);
        Assert.EndsWith(".md", fileName);
        Assert.DoesNotContain(":", fileName);
    }

    [Fact]
    public void TranscriptBrowser_FiltersByAppAndUpdatesHistoryItem()
    {
        var store = new HistoryStore(_paths.HistoryPath);
        var a = new RecentResult { Text = "ship it", AppDisplayName = "Slack", AppProcessName = "slack", ModelId = "Cohere" };
        var b = new RecentResult { Text = "ship it", AppDisplayName = "VS Code", AppProcessName = "Code", ModelId = "Cohere" };
        store.Add(a);
        store.Add(b);

        var onlySlack = TranscriptBrowser.Filter(store.Items, "ship", "Slack");
        Assert.Single(onlySlack);
        Assert.Equal(a.Id, onlySlack[0].Id);

        Assert.True(store.Update(a.Id, "Ship it!", wasPolished: true));
        var updated = store.Items.First(i => i.Id == a.Id);
        Assert.Equal("Ship it!", updated.Text);
        Assert.Equal("ship it", updated.RawText);
        Assert.True(updated.WasLlmPolished);
    }

    [Fact]
    public void HardwareAccelerationDetector_SelectsDiscreteGpuOverIntegrated()
    {
        var picked = HardwareAccelerationDetector.SelectPrimaryAdapter(new[]
        {
            "Microsoft Basic Display Adapter",
            "Intel(R) UHD Graphics",
            "NVIDIA GeForce RTX 4070"
        });
        Assert.Equal("NVIDIA GeForce RTX 4070", picked);
        Assert.Equal("NVIDIA", HardwareAccelerationDetector.ClassifyVendor(picked));
        Assert.Equal("AMD", HardwareAccelerationDetector.ClassifyVendor("AMD Radeon RX 7800 XT"));
    }

    [Fact]
    public async Task UpdateService_ParsesSemVerAndDetectsNewerRelease()
    {
        Assert.True(UpdateService.IsNewerVersion("1.0.0", "v1.2.0"));
        Assert.False(UpdateService.IsNewerVersion("1.2.0", "v1.2.0"));
        Assert.False(UpdateService.IsNewerVersion("2.0.0", "v1.9.9"));

        var json = "{\"tag_name\":\"v1.3.0\",\"html_url\":\"https://github.com/test/sout/releases/tag/v1.3.0\",\"assets\":[{\"name\":\"Sout-Setup-1.3.0.exe\",\"browser_download_url\":\"https://github.com/test/sout/releases/download/v1.3.0/Sout-Setup-1.3.0.exe\"}]}";
        using var handler = new CountingHandler(System.Net.HttpStatusCode.OK, json);
        using var svc = new UpdateService(new System.Net.Http.HttpClient(handler));
        var res = await svc.CheckForUpdatesAsync("1.0.0", "test/sout");

        Assert.True(res.IsUpdateAvailable);
        Assert.Equal("v1.3.0", res.LatestRelease?.VersionTag);
        Assert.EndsWith("Sout-Setup-1.3.0.exe", res.LatestRelease?.InstallerDownloadUrl);
    }

    [Fact]
    public async Task MagicFormat_SpeakToTranslate_DoesNotShortCircuitWhenMagicFormatDisabled()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"sout-bug01-{Guid.NewGuid():N}");
        try
        {
            var paths = new AppPaths(tempRoot);
            paths.EnsureDirectories();
            using var logger = new AppLogger(paths);
            var vault = new InMemoryCredentialVault();
            vault.SetSecret(LlmSettings.ApiKeyVaultKey, "test-key");
            var llmModels = new LocalLlmModelManager(paths, logger);
            var server = new LlamaServerHost(logger);

            var okJson = "{\"choices\":[{\"message\":{\"content\":\"Bonjour le monde\"}}]}";
            using var handler = new CountingHandler(System.Net.HttpStatusCode.OK, okJson);
            var client = new ChatCompletionClient(new System.Net.Http.HttpClient(handler));
            var coordinator = new MagicFormatCoordinator(client, llmModels, server, vault, logger);

            var settings = new LlmSettings
            {
                Enabled = false, // Magic Format disabled, but Speak-to-Translate active
                Provider = MagicFormatProvider.OpenAiCompatible,
                EndpointUrl = "http://127.0.0.1:11434/v1",
                CustomModelId = "test-model"
            };

            var translated = await coordinator.PolishAsync("Hello world", settings, translateToLanguage: "French");
            Assert.True(translated.WasPolished);
            Assert.Equal("Bonjour le monde", translated.Text);
            Assert.Equal(1, handler.Requests);

            // Without translateToLanguage and Enabled == false, it must still short-circuit with 0 requests
            var skipped = await coordinator.PolishAsync("Hello world", settings, translateToLanguage: null);
            Assert.False(skipped.WasPolished);
            Assert.Equal("Hello world", skipped.Text);
            Assert.Equal(1, handler.Requests);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public void AudioResampler_Decodes24BitPcmMonoAndStereo()
    {
        // 24-bit little-endian signed PCM at 16 kHz mono:
        // Frame 0: +0.5  (0x400000 = 4194304 -> bytes 00, 00, 40)
        // Frame 1: -1.0  (0x800000 = -8388608 -> bytes 00, 00, 80)
        // Frame 2:  0.0  (0x000000 -> bytes 00, 00, 00)
        byte[] monoBytes =
        {
            0x00, 0x00, 0x40,
            0x00, 0x00, 0x80,
            0x00, 0x00, 0x00
        };
        var monoFmt = new NAudio.Wave.WaveFormat(16000, 24, 1);
        var monoOut = AudioResampler.ToMono16kFloat(monoBytes, monoBytes.Length, monoFmt);
        Assert.Equal(3, monoOut.Length);
        Assert.InRange(monoOut[0], 0.499f, 0.501f);
        Assert.InRange(monoOut[1], -1.001f, -0.999f);
        Assert.InRange(monoOut[2], -0.001f, 0.001f);

        // Stereo 24-bit PCM: Left = +0.5, Right = -0.5 -> average = 0.0
        byte[] stereoBytes =
        {
            0x00, 0x00, 0x40,
            0x00, 0x00, 0xC0
        };
        var stereoFmt = new NAudio.Wave.WaveFormat(16000, 24, 2);
        var stereoOut = AudioResampler.ToMono16kFloat(stereoBytes, stereoBytes.Length, stereoFmt);
        Assert.Single(stereoOut);
        Assert.InRange(stereoOut[0], -0.001f, 0.001f);
    }

    [Fact]
    public void MeetingRecorder_ComputeSilencePaddingSamples_AlignsSilentLoopbackGaps()
    {
        // Normal continuous arrival within 40ms jitter -> 0 padding
        Assert.Equal(0, MeetingRecorder.ComputeSilencePaddingSamples(
            activeElapsedSeconds: 1.02,
            samplesAlreadyWritten: 15800,
            incomingSampleCount: 320));

        // 5 seconds of total silence on loopback, then a 20ms (320-sample) packet arrives at t = 6.0s
        // Expected start = 6.0 * 16000 - 320 = 95680; already written = 16000 -> gap = 79680 samples
        int pad = MeetingRecorder.ComputeSilencePaddingSamples(
            activeElapsedSeconds: 6.0,
            samplesAlreadyWritten: 16000,
            incomingSampleCount: 320);
        Assert.Equal(79680, pad);
    }

    [Fact]
    public void SherpaTranscriptionService_ResolvesLanguageForWhisperAndSenseVoice()
    {
        var whisperMulti = AsrModelCatalog.Default with { Id = "whisper-large-v3-turbo", Family = AsrModelFamily.Whisper };
        var whisperEn = whisperMulti with { Id = "whisperSmallEnglish" };

        Assert.Equal("en", SherpaTranscriptionService.ResolveWhisperLanguage(whisperEn, "fr"));
        Assert.Equal("", SherpaTranscriptionService.ResolveWhisperLanguage(whisperMulti, "auto"));
        Assert.Equal("es", SherpaTranscriptionService.ResolveWhisperLanguage(whisperMulti, "es-MX"));

        Assert.Equal("auto", SherpaTranscriptionService.ResolveSenseVoiceLanguage("auto"));
        Assert.Equal("ja", SherpaTranscriptionService.ResolveSenseVoiceLanguage("ja-JP"));
        Assert.Equal("auto", SherpaTranscriptionService.ResolveSenseVoiceLanguage("fr")); // unsupported -> auto
    }

    [Fact]
    public async Task AppState_EditModeQuickTapRace_DoesNotLeaveRecordingStuck()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"sout-bug04-{Guid.NewGuid():N}");
        try
        {
            var paths = new AppPaths(tempRoot);
            var captureGate = new TaskCompletionSource<string?>();
            var hotkeys = new FakeHotkeys();
            var insertion = new FakeTextInsertion { CaptureOverride = () => captureGate.Task };
            var transcription = new FakeTranscription("rewrite");
            var vault = new InMemoryCredentialVault();
            vault.SetSecret(LlmSettings.ApiKeyVaultKey, "test-key");

            using var state = new AppState(
                paths: paths,
                vault: vault,
                audioCapture: new FakeAudioCapture(),
                transcription: transcription,
                hotkeys: hotkeys,
                textInsertion: insertion,
                sounds: new FakeSounds());

            // Configure Magic Format so Edit Mode passes readiness check
            state.LlmSettings.Enabled = true;
            state.LlmSettings.Provider = MagicFormatProvider.OpenAiCompatible;
            state.LlmSettings.EndpointUrl = "http://127.0.0.1:11434/v1";
            state.LlmSettings.CustomModelId = "test-model";
            await transcription.LoadModelAsync(AsrModelCatalog.Entries[0], tempRoot);
            // Move state to Ready
            typeof(AppState).GetMethod("SetPhase", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .Invoke(state, new object[] { AppPhase.Ready });

            // Press Edit Mode hotkey, then release BEFORE clipboard capture completes
            hotkeys.RaiseEditModeDown();
            hotkeys.RaiseEditModeUp();

            // Now complete the slow clipboard capture
            captureGate.SetResult("selected text");
            await Task.Delay(80);

            Assert.Equal(AppPhase.Ready, state.Phase);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public async Task AppState_WiresCaretFormatting_LanguageForwarding_AndEditLearning()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"sout-bug09-{Guid.NewGuid():N}");
        try
        {
            var paths = new AppPaths(tempRoot);
            var transcription = new FakeTranscription("World.");
            var insertion = new FakeTextInsertion { CaretNeighbors = ('o', 'n') };
            using var state = new AppState(
                paths: paths,
                vault: new InMemoryCredentialVault(),
                audioCapture: new FakeAudioCapture(),
                transcription: transcription,
                hotkeys: new FakeHotkeys(),
                textInsertion: insertion,
                sounds: new FakeSounds());

            // BUG-05: SetActiveDictationLanguage forwards language to ITranscriptionService
            state.SetActiveDictationLanguage("de-DE");
            Assert.Equal("de-de", transcription.LastLanguage);

            // BUG-09a: DictationInsertionTextFormatter adjusts spacing & casing from caret neighbors
            await transcription.LoadModelAsync(AsrModelCatalog.Entries[0], tempRoot);
            typeof(AppState).GetMethod("SetPhase", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .Invoke(state, new object[] { AppPhase.Ready });

            state.StartDictation(DictationDestination.SystemInsertion, IndicatorKind.ListeningManual);
            await state.StopAndTranscribeAsync();

            // prevChar='o' lowercases "World" & adds leading space; nextChar='n' strips trailing '.' & adds trailing space
            Assert.Equal(" world ", insertion.LastInsertedText);

            // BUG-09b: EditLearningService learns proper nouns when transcript is edited
            var latest = state.History.Latest;
            Assert.NotNull(latest);
            var originalId = latest!.Id;
            state.History.Update(originalId, "We deployed to kuber netes using open ai.", false);
            var learned = state.UpdateTranscriptText(originalId, "We deployed to Kubernetes using OpenAI.");
            Assert.Contains("OpenAI", learned);
            Assert.Contains("OpenAI", state.LlmSettings.AllVocabularyTerms());
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public void SherpaTranscriptionService_SelectsGpuProvidersAndScalesCpuThreads()
    {
        var nvidia = new HardwareAccelerationInfo("NVIDIA RTX 4080", "NVIDIA", HasCuda: true, HasVulkan: true, HasLocalGgufRuntime: false, RuntimeDllPath: null);
        var amd = new HardwareAccelerationInfo("AMD Radeon RX 7800", "AMD", HasCuda: false, HasVulkan: true, HasLocalGgufRuntime: false, RuntimeDllPath: null);
        var cpuOnly = new HardwareAccelerationInfo("CPU", "CPU", HasCuda: false, HasVulkan: false, HasLocalGgufRuntime: false, RuntimeDllPath: null);

        Assert.Equal(new[] { "cuda", "directml", "cpu" }, SherpaTranscriptionService.BuildProviderCandidates(nvidia));
        Assert.Equal(new[] { "directml", "cpu" }, SherpaTranscriptionService.BuildProviderCandidates(amd));
        Assert.Equal(new[] { "cpu" }, SherpaTranscriptionService.BuildProviderCandidates(cpuOnly));

        Assert.Equal(2, SherpaTranscriptionService.ComputeCpuThreadCount(2));
        Assert.Equal(6, SherpaTranscriptionService.ComputeCpuThreadCount(8));
        Assert.Equal(8, SherpaTranscriptionService.ComputeCpuThreadCount(16));
    }

    [Fact]
    public void SpeechDetector_ExtractSpeechRegion_TrimsLeadingAndTrailingSilence()
    {
        using var detector = new SpeechDetector(Path.Combine(Path.GetTempPath(), $"missing_vad_{Guid.NewGuid():N}.onnx"));

        // 5 seconds @ 16 kHz: 2s silence + 0.5s tone + 2.5s silence
        var samples = new float[16000 * 5];
        for (int i = 16000 * 2; i < 16000 * 2 + 8000; i++)
        {
            samples[i] = 0.25f * MathF.Sin(2f * MathF.PI * 440f * i / 16000f);
        }

        var trimmed = detector.ExtractSpeechRegion(samples, padMs: 250f);
        Assert.NotNull(trimmed);
        // Expected ~1.0s (0.5s speech + 0.25s lead + 0.25s tail = 16000 samples), far shorter than 80000
        Assert.InRange(trimmed!.Length, 14000, 19000);

        // Pure silence returns null
        Assert.Null(detector.ExtractSpeechRegion(new float[16000 * 2]));
    }

    [Fact]
    public void LlamaServerHost_SelectsDynamicContextAndGpuOffloadArgs()
    {
        Assert.Equal(LlamaServerHost.DefaultDictationContextSize, LlamaServerHost.SelectContextSize(1200, 256));
        Assert.Equal(LlamaServerHost.LargeSummaryContextSize, LlamaServerHost.SelectContextSize(15000, 1024));

        var gpuArgs = LlamaServerHost.BuildServerArguments("C:\\models\\gemma.gguf", 8080, "key1", 4096, enableGpuOffload: true);
        Assert.Contains("--ctx-size 4096", gpuArgs);
        Assert.Contains("--ngl 99", gpuArgs);

        var cpuArgs = LlamaServerHost.BuildServerArguments("C:\\models\\gemma.gguf", 8080, "key1", 16384, enableGpuOffload: false);
        Assert.Contains("--ctx-size 16384", cpuArgs);
        Assert.DoesNotContain("--ngl", cpuArgs);
    }

    [Fact]
    public void AudioResampler_AntiAliasingFilter_AttenuatesUltrasonicToneWhilePreservingSpeech()
    {
        var fmt48k = NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(48000, 1);
        int frames = 4800; // 100ms at 48 kHz

        // 1 kHz speech-band sine wave -> should pass through near full amplitude
        var speechBuf = new byte[frames * 4];
        var speechFloats = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(speechBuf);
        for (int i = 0; i < frames; i++)
            speechFloats[i] = MathF.Sin(2f * MathF.PI * 1000f * i / 48000f);

        var speechOut = AudioResampler.ToMono16kFloat(speechBuf, speechBuf.Length, fmt48k);
        float speechRms = MathF.Sqrt(speechOut.Skip(20).Take(speechOut.Length - 40).Average(s => s * s));
        Assert.InRange(speechRms, 0.65f, 0.75f); // Ideal sine RMS = 0.707

        // 16 kHz alias-band sine wave (above 8 kHz Nyquist!) -> linear interpolation would alias to DC/0 Hz;
        // 15-tap Blackman-sinc low-pass filter should strongly attenuate it
        var aliasBuf = new byte[frames * 4];
        var aliasFloats = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(aliasBuf);
        for (int i = 0; i < frames; i++)
            aliasFloats[i] = MathF.Sin(2f * MathF.PI * 16000f * i / 48000f);

        var aliasOut = AudioResampler.ToMono16kFloat(aliasBuf, aliasBuf.Length, fmt48k);
        float aliasRms = MathF.Sqrt(aliasOut.Skip(20).Take(aliasOut.Length - 40).Average(s => s * s));
        Assert.True(aliasRms < 0.02f, $"Expected strong attenuation of 16 kHz alias tone, got RMS={aliasRms:F4}");
    }

    [Fact]
    public void MeetingSegmenter_EnumerateSegments_StreamsWavFromDiskMatchingInMemory()
    {
        var tempWav = Path.Combine(Path.GetTempPath(), $"sout-perf07-{Guid.NewGuid():N}.wav");
        try
        {
            // Write 8 seconds of 16 kHz mono 16-bit PCM: 2s tone + 1.5s silence + 2s tone + 2.5s silence
            var fmt = new NAudio.Wave.WaveFormat(16000, 16, 1);
            using (var writer = new NAudio.Wave.WaveFileWriter(tempWav, fmt))
            {
                var samples = new float[16000 * 8];
                for (int i = 0; i < 16000 * 2; i++)
                    samples[i] = 0.3f * MathF.Sin(2f * MathF.PI * 440f * i / 16000f);
                for (int i = (int)(16000 * 3.5); i < (int)(16000 * 5.5); i++)
                    samples[i] = 0.3f * MathF.Sin(2f * MathF.PI * 660f * i / 16000f);

                var pcm = new byte[samples.Length * 2];
                for (int i = 0; i < samples.Length; i++)
                {
                    short val = (short)Math.Round(samples[i] * 32767f);
                    pcm[i * 2] = (byte)(val & 0xFF);
                    pcm[i * 2 + 1] = (byte)((val >> 8) & 0xFF);
                }
                writer.Write(pcm, 0, pcm.Length);
            }

            var inMemory = MeetingSegmenter.Segment(MeetingSegmenter.ReadPcm16Wav(tempWav));
            var streamed = MeetingSegmenter.EnumerateSegments(tempWav).ToList();

            Assert.NotEmpty(streamed);
            Assert.Equal(inMemory.Count, streamed.Count);
            for (int i = 0; i < inMemory.Count; i++)
            {
                Assert.Equal(inMemory[i].StartSample, streamed[i].StartSample);
                Assert.Equal(inMemory[i].EndSample, streamed[i].EndSample);
                Assert.Equal(inMemory[i].Samples.Length, streamed[i].Samples.Length);
            }
        }
        finally
        {
            if (File.Exists(tempWav)) File.Delete(tempWav);
        }
    }

    [Fact]
    public void TextInsertion_ResolvePasteStrategy_HandlesTerminalsAndElevation()
    {
        Assert.Equal(PasteStrategy.CtrlShiftV, Win32TextInsertionService.ResolvePasteStrategy("WindowsTerminal", false, false));
        Assert.Equal(PasteStrategy.CtrlShiftV, Win32TextInsertionService.ResolvePasteStrategy("wt.exe", false, false));
        Assert.Equal(PasteStrategy.DirectUnicode, Win32TextInsertionService.ResolvePasteStrategy("powershell", false, false));
        Assert.Equal(PasteStrategy.DirectUnicode, Win32TextInsertionService.ResolvePasteStrategy("cmd.exe", false, false));
        Assert.Equal(PasteStrategy.CtrlV, Win32TextInsertionService.ResolvePasteStrategy("Code", false, false));
        Assert.Equal(PasteStrategy.ElevatedBlocked, Win32TextInsertionService.ResolvePasteStrategy("Taskmgr", isForegroundElevated: true, isCurrentProcessElevated: false));
        Assert.Equal(PasteStrategy.CtrlV, Win32TextInsertionService.ResolvePasteStrategy("Taskmgr", isForegroundElevated: true, isCurrentProcessElevated: true));
    }

    [Fact]
    public void SherpaTranscriptionService_Hotwords_EnablesModifiedBeamSearchForNemoTransducer()
    {
        var tempHotwords = Path.Combine(Path.GetTempPath(), $"sout-hotwords-{Guid.NewGuid():N}.txt");
        try
        {
            int count = SherpaTranscriptionService.WriteHotwordsFile(new[] { "Sout", "Parakeet", "sout", "  ", "Kubernetes" }, tempHotwords, 1.8f);
            Assert.Equal(3, count);
            var lines = File.ReadAllLines(tempHotwords);
            Assert.Equal(3, lines.Length);
            Assert.Contains("Sout :1.8", lines);

            var parakeet = AsrModelCatalog.Entries.First(e => e.Family == AsrModelFamily.NemoTransducer);
            var cfgWithHotwords = SherpaTranscriptionService.BuildConfig(parakeet, "C:\\models\\parakeet", "en", "cpu", tempHotwords, 1.8f);
            Assert.Equal("modified_beam_search", cfgWithHotwords.DecodingMethod);
            Assert.Equal(tempHotwords, cfgWithHotwords.HotwordsFile);
            Assert.Equal(1.8f, cfgWithHotwords.HotwordsScore);

            var cfgWithoutHotwords = SherpaTranscriptionService.BuildConfig(parakeet, "C:\\models\\parakeet", "en", "cpu", null);
            Assert.Equal("greedy_search", cfgWithoutHotwords.DecodingMethod);
        }
        finally
        {
            if (File.Exists(tempHotwords)) File.Delete(tempHotwords);
        }
    }

    [Fact]
    public void VoiceCommandProcessor_HandlesStandaloneCommandsAndSpokenPunctuation()
    {
        var undo = VoiceCommandProcessor.Process("Scratch that.");
        Assert.True(undo.IsActionOnly);
        Assert.Equal("undo", undo.ActionCommand);

        var selAll = VoiceCommandProcessor.Process("select all");
        Assert.True(selAll.IsActionOnly);
        Assert.Equal("select_all", selAll.ActionCommand);

        var formatted = VoiceCommandProcessor.Process("hello comma world period new line next sentence question mark press enter");
        Assert.False(formatted.IsActionOnly);
        Assert.True(formatted.PressEnterAfter);
        Assert.Equal("hello, world.\nNext sentence?", formatted.Text);
    }

    [Fact]
    public void TranscriptPostProcessor_FiltersHallucinationsAndOptionalFillers()
    {
        Assert.Equal(string.Empty, TranscriptPostProcessor.Process("Thank you for watching.", filterHallucinations: true));
        Assert.Equal(string.Empty, TranscriptPostProcessor.Process("[Music]", filterHallucinations: true));
        Assert.Equal(string.Empty, TranscriptPostProcessor.Process("Subtitles by the Amara.org community", filterHallucinations: true));
        Assert.Equal("Deploy the build", TranscriptPostProcessor.Process("[BLANK_AUDIO] Deploy the build [Music]", filterHallucinations: true));

        var cleaned = TranscriptPostProcessor.Process("Um, I think, uh, we need an umbrella for this error.", filterHallucinations: true, removeFillers: true);
        Assert.DoesNotContain("Um", cleaned);
        Assert.DoesNotContain("uh", cleaned);
        Assert.Contains("umbrella", cleaned);
        Assert.Contains("error", cleaned);
    }

    [Fact]
    public async Task LiveMeetingTranscriber_StreamsAndPersistsSegmentsIncrementally()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sout-live-{Guid.NewGuid():N}");
        try
        {
            var store = new MeetingStore(tempDir);
            using var logger = new AppLogger(new AppPaths(tempDir));
            using var asr = new FakeTranscription("Live meeting update");
            await asr.LoadModelAsync(AsrModelCatalog.Default, tempDir);
            using var recorder = new MeetingRecorder(new AudioDeviceService(), logger);
            using var live = new LiveMeetingTranscriber(asr, store, logger);

            var meetingId = Guid.NewGuid();
            var emitted = new List<MeetingSegment>();
            live.SegmentTranscribed += seg => emitted.Add(seg);
            live.Start(meetingId, recorder);

            // Feed 6.5s of speech + 1.2s of silence to trigger an early pause flush
            var speech = new float[16000 * 7];
            for (int i = 0; i < speech.Length; i++) speech[i] = 0.25f * MathF.Sin(2f * MathF.PI * 300f * i / 16000f);
            live.FeedAudioChunk(MeetingTrack.You, 0, speech);
            live.FeedAudioChunk(MeetingTrack.You, speech.Length, new float[16000 * 2]);

            var finalSegs = await live.FlushAndStopAsync(callPlayedOnSpeakers: false);
            Assert.NotEmpty(finalSegs);
            Assert.NotEmpty(emitted);
            Assert.Equal("Live meeting update", finalSegs[0].Text);
            Assert.NotEmpty(store.LoadSegments(meetingId));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task MeetingTranscriber_TranscribeExternalFileAsync_StreamsWavFile()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sout-ext-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var wavPath = Path.Combine(tempDir, "interview.wav");
        try
        {
            var fmt = new NAudio.Wave.WaveFormat(44100, 16, 1);
            using (var writer = new NAudio.Wave.WaveFileWriter(wavPath, fmt))
            {
                int frames = 44100 * 3;
                var pcm = new byte[frames * 2];
                for (int i = 0; i < frames; i++)
                {
                    short val = (short)Math.Round(0.3f * MathF.Sin(2f * MathF.PI * 440f * i / 44100f) * 32767f);
                    pcm[i * 2] = (byte)(val & 0xFF);
                    pcm[i * 2 + 1] = (byte)((val >> 8) & 0xFF);
                }
                writer.Write(pcm, 0, pcm.Length);
            }

            var store = new MeetingStore(tempDir);
            using var logger = new AppLogger(new AppPaths(tempDir));
            using var asr = new FakeTranscription("External interview transcript");
            await asr.LoadModelAsync(AsrModelCatalog.Default, tempDir);
            var transcriber = new MeetingTranscriber(asr, store, logger);

            var record = new MeetingRecord { Title = "interview", HasCallTrack = true, CallAppName = "Imported File" };
            store.SaveRecord(record);

            var segments = await transcriber.TranscribeExternalFileAsync(record, wavPath);
            Assert.NotEmpty(segments);
            Assert.Equal("External interview transcript", segments[0].Text);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void MeetingSpeakerDiarizer_SeparatesDistinctVoicesAndSupportsSpeakerRename()
    {
        var diarizer = new MeetingSpeakerDiarizer();

        // Low-pitched voice (~160 Hz + 320 Hz) vs. high-pitched voice (~1450 Hz + 3400 Hz)
        var voiceA = new float[16000 * 2];
        var voiceB = new float[16000 * 2];
        for (int i = 0; i < voiceA.Length; i++)
        {
            voiceA[i] = 0.3f * MathF.Sin(2f * MathF.PI * 160f * i / 16000f) + 0.15f * MathF.Sin(2f * MathF.PI * 320f * i / 16000f);
            voiceB[i] = 0.3f * MathF.Sin(2f * MathF.PI * 1450f * i / 16000f) + 0.15f * MathF.Sin(2f * MathF.PI * 3400f * i / 16000f);
        }

        int c1 = diarizer.AssignSpeakerCluster(voiceA);
        int c2 = diarizer.AssignSpeakerCluster(voiceB);
        int c3 = diarizer.AssignSpeakerCluster(voiceA);

        Assert.Equal(1, c1);
        Assert.Equal(2, c2);
        Assert.Equal(1, c3);
        Assert.Equal(2, diarizer.ClusterCount);

        var tempDir = Path.Combine(Path.GetTempPath(), $"sout-spk-{Guid.NewGuid():N}");
        try
        {
            var store = new MeetingStore(tempDir);
            var meetingId = Guid.NewGuid();
            store.SaveSegments(meetingId, new[]
            {
                new MeetingSegment(Guid.NewGuid(), MeetingTrack.Them, 0, 16000, "Hello everyone", "Speaker 1"),
                new MeetingSegment(Guid.NewGuid(), MeetingTrack.Them, 16000, 32000, "Hi there", "Speaker 2")
            });

            int renamed = store.RenameSpeaker(meetingId, "Speaker 1", "Alice");
            Assert.Equal(1, renamed);

            var formatted = MeetingTranscriptFormatter.FormatTurns(store.LoadSegments(meetingId), hasCallTrack: true);
            Assert.Contains("Alice: Hello everyone", formatted);
            Assert.Contains("Speaker 2: Hi there", formatted);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void ControlRouter_ContractTests_AccessGateActivateBypassAndRpcs()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"sout-rpc-{Guid.NewGuid():N}");
        try
        {
            using var state = new AppState(
                paths: new AppPaths(tempRoot),
                vault: new InMemoryCredentialVault(),
                audioCapture: new FakeAudioCapture(),
                transcription: new FakeTranscription("test"),
                hotkeys: new FakeHotkeys(),
                textInsertion: new FakeTextInsertion(),
                sounds: new FakeSounds());

            var router = new ControlRouter(state);

            // CLI access defaults to false: app.version allowed, history.list blocked
            state.GeneralSettings.CommandLineAccessEnabled = false;
            var verResp = System.Text.Json.Nodes.JsonNode.Parse(
                router.HandleJsonRpcLine("{\"id\":1,\"method\":\"app.version\",\"params\":{}}"))!.AsObject();
            Assert.NotNull(verResp["result"]?["version"]);

            var blockedResp = System.Text.Json.Nodes.JsonNode.Parse(
                router.HandleJsonRpcLine("{\"id\":2,\"method\":\"history.list\",\"params\":{}}"))!.AsObject();
            Assert.Equal("access_off", blockedResp["error"]?["code"]?.GetValue<string>());

            // UX-01: Single-instance local activation (id: "activate") bypasses CLI access gate
            string? openedPage = null;
            state.OpenPageRequested += page => openedPage = page;
            var actResp = System.Text.Json.Nodes.JsonNode.Parse(
                router.HandleJsonRpcLine("{\"id\":\"activate\",\"method\":\"app.open\",\"params\":{\"page\":\"dashboard\"}}"))!.AsObject();
            Assert.Null(actResp["error"]);
            Assert.Equal("dashboard", openedPage);

            // Enable CLI access and verify core RPCs + Phase 4 dictate/meeting RPCs
            state.GeneralSettings.CommandLineAccessEnabled = true;

            var setResp = System.Text.Json.Nodes.JsonNode.Parse(
                router.HandleJsonRpcLine("{\"id\":3,\"method\":\"settings.set\",\"params\":{\"key\":\"sound_feedback\",\"value\":\"false\"}}"))!.AsObject();
            Assert.Null(setResp["error"]);
            Assert.False(state.GeneralSettings.SoundFeedbackEnabled);

            var vocabAdd = System.Text.Json.Nodes.JsonNode.Parse(
                router.HandleJsonRpcLine("{\"id\":4,\"method\":\"vocabulary.add\",\"params\":{\"term\":\"SoutCLI\"}}"))!.AsObject();
            Assert.True(vocabAdd["result"]?["added"]?.GetValue<bool>());

            var dictateStop = System.Text.Json.Nodes.JsonNode.Parse(
                router.HandleJsonRpcLine("{\"id\":5,\"method\":\"dictate.stop\",\"params\":{}}"))!.AsObject();
            Assert.Equal("not_recording", dictateStop["result"]?["status"]?.GetValue<string>());

            var meetingStop = System.Text.Json.Nodes.JsonNode.Parse(
                router.HandleJsonRpcLine("{\"id\":6,\"method\":\"meeting.stop\",\"params\":{}}"))!.AsObject();
            Assert.Equal("no_active_meeting", meetingStop["result"]?["status"]?.GetValue<string>());

            var unknownResp = System.Text.Json.Nodes.JsonNode.Parse(
                router.HandleJsonRpcLine("{\"id\":7,\"method\":\"does.not.exist\",\"params\":{}}"))!.AsObject();
            Assert.Equal("method_not_found", unknownResp["error"]?["code"]?.GetValue<string>());
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public async Task UpdateService_Sha256Checksums_VerifiesValidAndRejectsTamperedInstaller()
    {
        byte[] fakeExeBytes = System.Text.Encoding.UTF8.GetBytes("MZ-FAKE-SOUT-INSTALLER-PAYLOAD");
        string expectedHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(fakeExeBytes)).ToLowerInvariant();
        string validChecksums = $"{expectedHash}  Sout-Setup-2.0.0.exe\n";
        string badChecksums = $"{new string('0', 64)}  Sout-Setup-2.0.0.exe\n";

        Assert.Equal(expectedHash, UpdateService.ParseSha256FromChecksums(validChecksums, "Sout-Setup-2.0.0.exe"));

        var map = new Dictionary<string, byte[]>
        {
            ["https://example.test/Sout-Setup-2.0.0.exe"] = fakeExeBytes,
            ["https://example.test/checksums-ok.txt"] = System.Text.Encoding.UTF8.GetBytes(validChecksums),
            ["https://example.test/checksums-bad.txt"] = System.Text.Encoding.UTF8.GetBytes(badChecksums)
        };

        using var handler = new MapHttpHandler(map);
        using var svc = new UpdateService(new System.Net.Http.HttpClient(handler));

        var okRelease = new UpdateReleaseInfo("v2.0.0", "https://example.test/rel", "https://example.test/Sout-Setup-2.0.0.exe", null, "https://example.test/checksums-ok.txt");
        var okResult = await svc.DownloadAndLaunchInstallerAsync(okRelease, launchInstaller: false);
        try
        {
            Assert.True(okResult.Succeeded);
            Assert.True(okResult.ChecksumVerified);
            Assert.NotNull(okResult.InstallerPath);
            Assert.True(File.Exists(okResult.InstallerPath!));
        }
        finally
        {
            if (okResult.InstallerPath is not null && File.Exists(okResult.InstallerPath))
                File.Delete(okResult.InstallerPath);
        }

        var badRelease = new UpdateReleaseInfo("v2.0.0", "https://example.test/rel", "https://example.test/Sout-Setup-2.0.0.exe", null, "https://example.test/checksums-bad.txt");
        var badResult = await svc.DownloadAndLaunchInstallerAsync(badRelease, launchInstaller: false);
        Assert.False(badResult.Succeeded);
        Assert.False(badResult.ChecksumVerified);
        Assert.Contains("SHA-256", badResult.Message);
    }

    [Fact]
    public void DiagnosticsExporter_ExportsRedactedZipExcludingSecretsAndTranscripts()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"sout-diag-{Guid.NewGuid():N}");
        var zipPath = Path.Combine(tempRoot, "diag.zip");
        try
        {
            var paths = new AppPaths(tempRoot);
            paths.EnsureDirectories();
            File.WriteAllText(Path.Combine(paths.RootDirectory, "secrets.dat"), "TOP_SECRET_VAULT_CONTENT");
            File.WriteAllText(Path.Combine(paths.RootDirectory, "history.json"), "[{\"text\":\"Private personal transcript\"}]");
            File.WriteAllText(
                Path.Combine(paths.LogsDirectory, "sout.log"),
                "2026-01-01 [INFO] Authorization: Bearer abcdef1234567890 sk-1234567890abcdef1234 api_key=my_secret_value_99\n");

            using var state = new AppState(
                paths: paths,
                vault: new InMemoryCredentialVault(),
                audioCapture: new FakeAudioCapture(),
                transcription: new FakeTranscription("test"),
                hotkeys: new FakeHotkeys(),
                textInsertion: new FakeTextInsertion(),
                sounds: new FakeSounds());

            var exported = DiagnosticsExporter.ExportZip(state, zipPath);
            Assert.True(File.Exists(exported));

            using var archive = System.IO.Compression.ZipFile.OpenRead(exported);
            var entryNames = archive.Entries.Select(e => e.FullName).ToList();
            Assert.Contains("system-info.json", entryNames);
            Assert.Contains("audio-devices.json", entryNames);
            Assert.Contains("logs/sout.log", entryNames);
            Assert.DoesNotContain(entryNames, n => n.Contains("secrets", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(entryNames, n => n.Contains("history", StringComparison.OrdinalIgnoreCase));

            using var reader = new StreamReader(archive.GetEntry("logs/sout.log")!.Open());
            var logText = reader.ReadToEnd();
            Assert.DoesNotContain("abcdef1234567890", logText);
            Assert.DoesNotContain("sk-1234567890abcdef1234", logText);
            Assert.DoesNotContain("my_secret_value_99", logText);
            Assert.Contains("[REDACTED", logText);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public void AppState_SaturateKeepAlive_ClampsAndTreatsZeroAsForever()
    {
        Assert.Equal(TimeSpan.Zero, AppState.SaturateKeepAlive(0));
        Assert.Equal(TimeSpan.Zero, AppState.SaturateKeepAlive(-15));
        Assert.Equal(TimeSpan.FromSeconds(1), AppState.SaturateKeepAlive(1));
        Assert.Equal(TimeSpan.FromSeconds(600), AppState.SaturateKeepAlive(600));
        Assert.Equal(TimeSpan.FromDays(1), AppState.SaturateKeepAlive(999_999));
    }

    [Fact]
    public void AppState_LearnVocabularyFromEdit_RespectsSetting()
    {
        using var state = new AppState(
            paths: _paths,
            vault: new InMemoryCredentialVault(),
            audioCapture: new FakeAudioCapture(),
            transcription: new FakeTranscription("test"),
            hotkeys: new FakeHotkeys(),
            textInsertion: new FakeTextInsertion(),
            sounds: new FakeSounds());

        state.LlmSettings.LearnFromEditsEnabled = false;
        var blocked = state.LearnVocabularyFromEdit("I use sowt daily.", "I use Sout daily.");
        Assert.Empty(blocked);
        Assert.DoesNotContain("Sout", state.LlmSettings.AllVocabularyTerms());

        state.LlmSettings.LearnFromEditsEnabled = true;
        var learned = state.LearnVocabularyFromEdit("I use sowt daily.", "I use Sout daily.");
        Assert.Contains("Sout", learned);
        Assert.Contains("Sout", state.LlmSettings.AllVocabularyTerms());
    }

    [Fact]
    public void MeetingSummaryWriter_ChunkTranscript_SplitsOnTurnsAndHardSplitsOversizeTurns()
    {
        var transcript = string.Join("\n", Enumerable.Range(0, 200)
            .Select(i => $"Speaker {i % 2}: this is turn {i} with a few words of content"));

        var chunks = MeetingSummaryWriter.ChunkTranscript(transcript, 500);
        Assert.True(chunks.Count > 1);
        Assert.All(chunks, c => Assert.True(c.Length <= 500, $"chunk too large: {c.Length}"));
        Assert.Equal(200, chunks.Sum(c => c.Split('\n').Length));

        var oversizeTurn = new string('x', 1200);
        var hardChunks = MeetingSummaryWriter.ChunkTranscript(oversizeTurn, 500);
        Assert.Equal(3, hardChunks.Count);
        Assert.All(hardChunks, c => Assert.True(c.Length <= 500));

        Assert.Empty(MeetingSummaryWriter.ChunkTranscript("", 500));
        Assert.Single(MeetingSummaryWriter.ChunkTranscript("short", 500));
    }

    [Fact]
    public async Task UpdateService_TipChannelReadsNewestNonDraftFromReleaseList()
    {
        var listJson =
            "[{\"draft\":true,\"tag_name\":\"v9.9.9\",\"html_url\":\"https://example.test/draft\",\"assets\":[]}," +
            "{\"tag_name\":\"v1.4.0-beta.1\",\"html_url\":\"https://example.test/tip\"," +
            "\"assets\":[{\"name\":\"Sout-Setup-1.4.0-beta.1.exe\",\"browser_download_url\":\"https://example.test/tip/Sout-Setup.exe\"}]}]";
        var stableJson =
            "{\"tag_name\":\"v1.2.0\",\"html_url\":\"https://example.test/stable\",\"assets\":[]}";

        var map = new Dictionary<string, byte[]>
        {
            ["https://api.github.com/repos/test/sout/releases?per_page=10"] = System.Text.Encoding.UTF8.GetBytes(listJson),
            ["https://api.github.com/repos/test/sout/releases/latest"] = System.Text.Encoding.UTF8.GetBytes(stableJson)
        };
        using var handler = new MapHttpHandler(map);
        using var svc = new UpdateService(new System.Net.Http.HttpClient(handler));

        var tip = await svc.CheckForUpdatesAsync("1.3.0", "test/sout", includePrereleases: true);
        Assert.True(tip.IsUpdateAvailable);
        Assert.Equal("v1.4.0-beta.1", tip.LatestRelease?.VersionTag);

        var stable = await svc.CheckForUpdatesAsync("1.1.0", "test/sout");
        Assert.Equal("v1.2.0", stable.LatestRelease?.VersionTag);
    }

    private sealed class MapHttpHandler : System.Net.Http.HttpMessageHandler
    {
        private readonly Dictionary<string, byte[]> _map;
        public MapHttpHandler(Dictionary<string, byte[]> map) => _map = map;

        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(
            System.Net.Http.HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var url = request.RequestUri?.ToString() ?? "";
            if (_map.TryGetValue(url, out var bytes))
            {
                return Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new System.Net.Http.ByteArrayContent(bytes)
                });
            }
            return Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
        }
    }

    private sealed class CountingHandler : System.Net.Http.HttpMessageHandler
    {
        private readonly System.Net.HttpStatusCode _status;
        private readonly string _body;
        public int Requests { get; private set; }

        public CountingHandler(System.Net.HttpStatusCode status, string body)
        {
            _status = status;
            _body = body;
        }

        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(
            System.Net.Http.HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests++;
            return Task.FromResult(new System.Net.Http.HttpResponseMessage(_status)
            {
                Content = new System.Net.Http.StringContent(_body, System.Text.Encoding.UTF8, "application/json")
            });
        }
    }

    [Fact]
    public void SensitiveDataRedactor_MasksValidCard_AndLeavesOrderIdAlone()
    {
        var card = SensitiveDataRedactor.Redact("Pay with 4111 1111 1111 1111 today.");
        Assert.Equal("Pay with [card ending 1111] today.", card.Text);
        Assert.Equal(1, card.Count);
        Assert.Equal(RedactionTargets.CardNumbers, card.Kinds);

        var orderId = SensitiveDataRedactor.Redact("Order 1234 5678 9012 3457 shipped.");
        Assert.Equal("Order 1234 5678 9012 3457 shipped.", orderId.Text);
        Assert.Equal(0, orderId.Count);
    }

    [Fact]
    public void SensitiveDataRedactor_MasksEmailsAndPhones()
    {
        var result = SensitiveDataRedactor.Redact("Mail ada@example.com or call +1 (555) 123-4567.");
        Assert.Contains("[email hidden]", result.Text);
        Assert.Contains("[phone ending 4567]", result.Text);
        Assert.DoesNotContain("ada@example.com", result.Text);
        Assert.Equal(2, result.Count);

        Assert.Equal("Call [phone ending 4567] now.", SensitiveDataRedactor.Redact("Call 555-123-4567 now.").Text);
    }

    [Fact]
    public void SensitiveDataRedactor_Tokenize_RestoresRoundTrip()
    {
        const string original = "Card 4111 1111 1111 1111 and mail ada@example.com";
        var tokenized = SensitiveDataRedactor.Tokenize(original);

        Assert.DoesNotContain("4111", tokenized.Text);
        Assert.DoesNotContain("ada@example.com", tokenized.Text);
        Assert.Contains("[[SOUT_CARD_1]]", tokenized.Text);
        Assert.Contains("[[SOUT_EMAIL_1]]", tokenized.Text);

        var restored = SensitiveDataRedactor.Restore(tokenized.Text, tokenized.Map);
        Assert.True(restored.AllTokensRestored);
        Assert.Equal(original, restored.Text);
    }

    [Fact]
    public void SensitiveDataRedactor_Restore_ReportsMissingPlaceholder()
    {
        var tokenized = SensitiveDataRedactor.Tokenize("mail ada@example.com");
        var restored = SensitiveDataRedactor.Restore("Mail hidden.", tokenized.Map);

        Assert.False(restored.AllTokensRestored);
        Assert.Equal(0, restored.RestoredCount);
    }

    [Fact]
    public void PrivacySettings_DetectsExcludedApps_AndPrivateWindows()
    {
        var privacy = new PrivacySettings();

        Assert.True(privacy.IsIncognito("1Password", "1Password"));
        Assert.True(privacy.IsIncognito("chrome", "New Incognito Tab - Google Chrome"));
        Assert.True(privacy.IsIncognito("msedge", "New tab - InPrivate - Microsoft Edge"));
        Assert.True(privacy.IsIncognito("firefox", "New Private Window — Mozilla Firefox"));
        Assert.False(privacy.IsIncognito("Code", "SoutFlowTests.cs - Visual Studio Code"));
    }

    [Fact]
    public async Task AppState_IncognitoApp_SkipsHistoryAndStats()
    {
        var fakeInsert = new FakeTextInsertion
        {
            ForegroundApp = new ForegroundAppInfo("1Password", "1Password", IntPtr.Zero, "1Password")
        };

        using var state = new AppState(
            paths: _paths,
            vault: new InMemoryCredentialVault(),
            audioCapture: new FakeAudioCapture(),
            transcription: new FakeTranscription("my secret note"),
            hotkeys: new FakeHotkeys(),
            textInsertion: fakeInsert,
            sounds: new FakeSounds());

        var modelDir = state.Models.GetModelDirectory(AsrModelCatalog.Default);
        Directory.CreateDirectory(modelDir);
        foreach (var req in AsrModelCatalog.Default.Manifest.RequiredFiles)
            File.WriteAllText(Path.Combine(modelDir, req), "stub");
        await state.BootstrapAsync();

        state.StartDictation(DictationDestination.SystemInsertion, IndicatorKind.Listening);
        Assert.True(state.IsIncognito);
        await state.StopAndTranscribeAsync();

        Assert.Equal("my secret note", fakeInsert.LastInsertedText);
        Assert.Empty(state.History.Items);
        Assert.Equal(0, state.Stats.LifetimeSessions);
        Assert.Equal(0, state.Stats.LifetimeWords);
    }

    [Fact]
    public async Task AppState_RedactsSensitiveValuesInHistory_ButInsertsOriginalText()
    {
        const string spoken = "Pay 4111 1111 1111 1111 or mail ada@example.com";
        var fakeInsert = new FakeTextInsertion();

        using var state = new AppState(
            paths: _paths,
            vault: new InMemoryCredentialVault(),
            audioCapture: new FakeAudioCapture(),
            transcription: new FakeTranscription(spoken),
            hotkeys: new FakeHotkeys(),
            textInsertion: fakeInsert,
            sounds: new FakeSounds());

        var modelDir = state.Models.GetModelDirectory(AsrModelCatalog.Default);
        Directory.CreateDirectory(modelDir);
        foreach (var req in AsrModelCatalog.Default.Manifest.RequiredFiles)
            File.WriteAllText(Path.Combine(modelDir, req), "stub");
        await state.BootstrapAsync();

        state.StartDictation(DictationDestination.SystemInsertion, IndicatorKind.Listening);
        await state.StopAndTranscribeAsync();

        var latest = state.History.Latest;
        Assert.NotNull(latest);
        Assert.Contains("[card ending 1111]", latest!.Text);
        Assert.Contains("[email hidden]", latest.Text);
        Assert.DoesNotContain("4111 1111 1111 1111", latest.Text);
        Assert.Equal(1, state.Stats.LifetimeSessions);
        Assert.Contains("4111 1111 1111 1111", fakeInsert.LastInsertedText);
        Assert.Contains("ada@example", fakeInsert.LastInsertedText);
    }

    private sealed class CapturingHandler : System.Net.Http.HttpMessageHandler
    {
        private readonly string _body;
        public string? LastRequestBody { get; private set; }

        public CapturingHandler(string body) => _body = body;

        protected override async Task<System.Net.Http.HttpResponseMessage> SendAsync(
            System.Net.Http.HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            LastRequestBody = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new System.Net.Http.StringContent(_body, System.Text.Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class FakeAudioCapture : IAudioCaptureService
    {
        public event Action<float>? LevelUpdated;
        public bool IsCapturing { get; private set; }
        public void Start(string? preferredDeviceId = null) { IsCapturing = true; LevelUpdated?.Invoke(0.2f); }
        public float[] SnapshotSamples(double? maxTrailingSeconds = null) => new float[16000];
        public float[] Stop() { IsCapturing = false; return new float[16000]; }
        public void Dispose() { }
    }

    private sealed class FakeTranscription : ITranscriptionService
    {
        private readonly string _output;
        public FakeTranscription(string output) => _output = output;
        public AsrModelEntry? LoadedModel { get; private set; }
        public string? LastLanguage { get; private set; }
        public Task LoadModelAsync(AsrModelEntry entry, string modelDirectory, CancellationToken ct = default)
        {
            LoadedModel = entry;
            return Task.CompletedTask;
        }
        public void Unload() => LoadedModel = null;
        public void SetLanguage(string? languageCode) => LastLanguage = languageCode;
        public Task<string> TranscribeAsync(float[] samples, DecodeMode mode = DecodeMode.Final, CancellationToken ct = default) =>
            Task.FromResult(_output);
        public void Dispose() { }
    }

    private sealed class FakeHotkeys : IGlobalHotkeyService
    {
        public event Action? DictationKeyDown;
        public event Action? DictationKeyUp;
        public event Action? DictationChordDetected;
        public event Action? ToggleDictationTriggered;
        public event Action? EditModeKeyDown;
        public event Action? EditModeKeyUp;
        public event Action? PasteLastTranscriptTriggered;
        public event Action? CancelKeyPressed;
        public HotkeyBindings Bindings { get; set; } = HotkeyBindings.CreateDefault();
        public bool IsCancelShortcutEnabled { get; set; }
        public void Start() { }
        public void Stop() { }
        public void RaiseEditModeDown() => EditModeKeyDown?.Invoke();
        public void RaiseEditModeUp() => EditModeKeyUp?.Invoke();
        public void Dispose() { }
    }

    private sealed class FakeTextInsertion : ITextInsertionService
    {
        public string? LastInsertedText { get; private set; }
        public string? ClipboardText { get; private set; }
        public (char? PreviousChar, char? NextChar) CaretNeighbors { get; set; } = (null, null);
        public Func<Task<string?>>? CaptureOverride { get; set; }
        public ForegroundAppInfo? ForegroundApp { get; set; } = new("Code", "Visual Studio Code", IntPtr.Zero);
        public ForegroundAppInfo? CaptureForegroundApp() => ForegroundApp;
        public Task<bool> InsertTextAsync(string text, bool autoSubmit, CancellationToken ct = default)
        {
            LastInsertedText = text;
            return Task.FromResult(true);
        }
        public Task<string?> CaptureSelectedTextAsync(CancellationToken ct = default) =>
            CaptureOverride is not null ? CaptureOverride() : Task.FromResult<string?>("selected");
        public void CopyToClipboard(string text) => ClipboardText = text;
        public (char? PreviousChar, char? NextChar) TryReadCaretNeighbors() => CaretNeighbors;
    }

    private sealed class FakeSounds : ISoundFeedbackService
    {
        public List<SoundFeedbackEvent> Played { get; } = new();
        public void Play(SoundFeedbackEvent evt, bool enabled) { if (enabled) Played.Add(evt); }
    }
}
