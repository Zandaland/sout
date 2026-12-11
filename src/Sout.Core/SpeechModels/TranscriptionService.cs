using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SherpaOnnx;
using Sout.Core.Audio;
using Sout.Core.Shared;

namespace Sout.Core.SpeechModels;

public enum DecodeMode
{
    Final,
    Partial,
    Meeting,
    Probe
}

public sealed class NoSpeechDetectedException : Exception
{
    public NoSpeechDetectedException() : base("No speech detected.") { }
}

public interface ITranscriptionService : IDisposable
{
    AsrModelEntry? LoadedModel { get; }
    Task LoadModelAsync(AsrModelEntry entry, string modelDirectory, CancellationToken cancellationToken = default);
    void Unload();
    Task UnloadAsync(CancellationToken cancellationToken = default)
    {
        Unload();
        return Task.CompletedTask;
    }
    void SetLanguage(string? languageCode) { }
    void SetHotwords(IReadOnlyList<string> terms, float boostScore = 1.5f) { }
    Task<string> TranscribeAsync(float[] samples, DecodeMode mode = DecodeMode.Final, CancellationToken cancellationToken = default);
}

/// <summary>
/// Silero VAD v5 wrapper via sherpa-onnx to reject silence/noise hallucinations.
/// </summary>
public sealed class SpeechDetector : IDisposable
{
    private readonly string _vadModelPath;
    private readonly object _gate = new();
    private VoiceActivityDetector? _vad;
    private float _threshold = 0.5f;

    public SpeechDetector(string vadModelPath)
    {
        _vadModelPath = vadModelPath;
    }

    public void SetSensitivity(Settings.VadSensitivity sensitivity)
    {
        float next = sensitivity switch
        {
            Settings.VadSensitivity.High => 0.35f,
            Settings.VadSensitivity.Low => 0.68f,
            _ => 0.50f
        };

        lock (_gate)
        {
            if (Math.Abs(_threshold - next) < 0.01f) return;
            _threshold = next;
            _vad?.Dispose();
            _vad = null;
        }
    }

    public bool IsAvailable => File.Exists(_vadModelPath);

    public bool ContainsSpeech(float[] samples) => ExtractSpeechRegion(samples) is not null;

    /// <summary>
    /// Detects speech boundaries using Silero VAD (or energy fallback when VAD model is unavailable)
    /// and returns only the active speech slice with leading/trailing padding, or null if no speech is found.
    /// </summary>
    public float[]? ExtractSpeechRegion(float[] samples, float padMs = 250f)
    {
        if (samples.Length < 1600) return null;
        int padSamples = Math.Max(0, (int)Math.Round(padMs * 16.0)); // 16 samples per ms at 16 kHz

        if (!IsAvailable)
        {
            // Fallback frame-energy speech boundary detection when VAD file is absent in unit tests
            const int frameSize = 512;
            int firstSpeech = -1;
            int lastSpeech = -1;
            for (int offset = 0; offset < samples.Length; offset += frameSize)
            {
                int count = Math.Min(frameSize, samples.Length - offset);
                double sumSq = 0;
                for (int i = 0; i < count; i++)
                {
                    float s = samples[offset + i];
                    sumSq += s * (double)s;
                }
                if (Math.Sqrt(sumSq / count) >= 0.004)
                {
                    if (firstSpeech < 0) firstSpeech = offset;
                    lastSpeech = offset + count;
                }
            }
            if (firstSpeech < 0) return null;
            return SliceWithPadding(samples, firstSpeech, lastSpeech, padSamples);
        }

        lock (_gate)
        {
            _vad ??= CreateVad();
            _vad.Reset();

            const int windowSize = 512;
            var chunk = new float[windowSize];
            int firstStart = -1;
            int lastEnd = -1;

            void DrainSegments()
            {
                while (!_vad.IsEmpty())
                {
                    var seg = _vad.Front();
                    int segStart = Math.Max(0, seg.Start);
                    int segEnd = Math.Min(samples.Length, segStart + (seg.Samples?.Length ?? 0));
                    if (segEnd > segStart)
                    {
                        if (firstStart < 0 || segStart < firstStart) firstStart = segStart;
                        if (segEnd > lastEnd) lastEnd = segEnd;
                    }
                    _vad.Pop();
                }
            }

            for (int offset = 0; offset + windowSize <= samples.Length; offset += windowSize)
            {
                Array.Copy(samples, offset, chunk, 0, windowSize);
                _vad.AcceptWaveform(chunk);
                DrainSegments();
            }
            _vad.Flush();
            DrainSegments();
            _vad.Clear();

            if (firstStart < 0 || lastEnd <= firstStart) return null;
            return SliceWithPadding(samples, firstStart, lastEnd, padSamples);
        }
    }

    private static float[] SliceWithPadding(float[] samples, int startSample, int endSample, int padSamples)
    {
        int sliceStart = Math.Max(0, startSample - padSamples);
        int sliceEnd = Math.Min(samples.Length, endSample + padSamples);
        int len = sliceEnd - sliceStart;
        if (len <= 0) return samples;
        if (sliceStart == 0 && sliceEnd == samples.Length) return samples;

        var trimmed = new float[len];
        Array.Copy(samples, sliceStart, trimmed, 0, len);
        return trimmed;
    }

    private VoiceActivityDetector CreateVad()
    {
        var config = new VadModelConfig
        {
            SampleRate = 16000,
            NumThreads = 1,
            Provider = "cpu",
            Debug = 0,
            SileroVad = new SileroVadModelConfig
            {
                Model = _vadModelPath,
                Threshold = _threshold,
                MinSilenceDuration = 0.25f,
                MinSpeechDuration = 0.16f,
                WindowSize = 512,
                MaxSpeechDuration = 20.0f
            }
        };
        return new VoiceActivityDetector(config, 30.0f);
    }

    public void Unload()
    {
        lock (_gate)
        {
            _vad?.Dispose();
            _vad = null;
        }
    }

    public void Dispose() => Unload();
}

/// <summary>
/// Thread-safe local speech recognizer powered by sherpa-onnx.
/// </summary>
public sealed class SherpaTranscriptionService : ITranscriptionService
{
    private readonly SpeechDetector _vad;
    private readonly AppLogger _logger;
    private readonly SemaphoreSlim _semaphore = new(1, 1);
    private readonly object _partialGate = new();
    private CancellationTokenSource? _activePartialCts;
    private int _finalDecodePending;
    private OfflineRecognizer? _recognizer;
    private TranscribeCppEngine? _ggufEngine;
    private AsrModelEntry? _loadedModel;
    private volatile string _language = "auto";
    private volatile string? _hotwordsFilePath;
    private float _hotwordsScore = 1.5f;
    private int _hotwordCount;

    public AsrModelEntry? LoadedModel => _loadedModel;
    public string Language => _language;
    public string ActiveProvider { get; private set; } = "cpu";
    public int ActiveHotwordCount => _hotwordCount;

    public static IReadOnlyList<string> BuildProviderCandidates(HardwareAccelerationInfo? hw = null)
    {
        hw ??= HardwareAccelerationDetector.Detect();
        var list = new System.Collections.Generic.List<string>(3);
        if (hw.HasCuda) list.Add("cuda");
        if (hw.Vendor is "NVIDIA" or "AMD" or "Intel") list.Add("directml");
        list.Add("cpu");
        return list;
    }

    public static int ComputeCpuThreadCount(int processorCount = 0)
    {
        int cores = processorCount > 0 ? processorCount : Environment.ProcessorCount;
        return Math.Clamp(cores - 2, 2, 8);
    }

    public SpeechDetector SpeechDetector => _vad;

    public SherpaTranscriptionService(SpeechDetector vad, AppLogger logger)
    {
        _vad = vad;
        _logger = logger;
    }

    public void SetLanguage(string? languageCode)
    {
        _language = NormalizeLanguageCode(languageCode);
    }

    public void SetHotwords(IReadOnlyList<string> terms, float boostScore = 1.5f)
    {
        _hotwordsScore = Math.Clamp(boostScore, 0.5f, 5.0f);
        var hotwordsPath = Path.Combine(new AppPaths().RootDirectory, "hotwords.txt");
        int count = WriteHotwordsFile(terms, hotwordsPath, _hotwordsScore);
        _hotwordCount = count;
        _hotwordsFilePath = count > 0 ? hotwordsPath : null;
    }

    public static int WriteHotwordsFile(IReadOnlyList<string>? terms, string outputPath, float boostScore = 1.5f)
    {
        if (terms is null || terms.Count == 0)
        {
            try { if (File.Exists(outputPath)) File.Delete(outputPath); } catch { }
            return 0;
        }

        var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var lines = new List<string>(terms.Count);
        foreach (var raw in terms)
        {
            var cleaned = raw?.Trim();
            if (string.IsNullOrWhiteSpace(cleaned)) continue;
            // Strip newlines/tabs that would break sherpa-onnx hotwords.txt parsing
            cleaned = cleaned.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ').Trim();
            if (cleaned.Length == 0 || !unique.Add(cleaned)) continue;
            lines.Add(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{cleaned} :{boostScore:0.0}"));
        }

        if (lines.Count == 0)
        {
            try { if (File.Exists(outputPath)) File.Delete(outputPath); } catch { }
            return 0;
        }

        var dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        File.WriteAllLines(outputPath, lines, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return lines.Count;
    }

    public static string NormalizeLanguageCode(string? languageCode)
    {
        if (string.IsNullOrWhiteSpace(languageCode)) return "auto";
        var trimmed = languageCode.Trim().ToLowerInvariant();
        if (trimmed is "auto" or "default") return "auto";
        // Strip regional subtag (e.g. "en-us" -> "en", "zh-cn" -> "zh")
        int dash = trimmed.IndexOfAny(new[] { '-', '_' });
        return dash > 0 ? trimmed[..dash] : trimmed;
    }

    public static string ResolveWhisperLanguage(AsrModelEntry entry, string? languageCode)
    {
        if (entry.Id.EndsWith("English", StringComparison.OrdinalIgnoreCase))
            return "en";
        var norm = NormalizeLanguageCode(languageCode);
        return norm == "auto" ? "" : norm;
    }

    public static string ResolveSenseVoiceLanguage(string? languageCode)
    {
        var norm = NormalizeLanguageCode(languageCode);
        return norm is "zh" or "en" or "ja" or "ko" or "yue" ? norm : "auto";
    }

    public async Task LoadModelAsync(AsrModelEntry entry, string modelPath, CancellationToken cancellationToken = default)
    {
        await _semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (entry.Family == AsrModelFamily.TranscribeCppGguf)
                {
                    var nextGguf = TranscribeCppEngine.Load(modelPath, _logger);
                    _recognizer?.Dispose();
                    _recognizer = null;
                    _ggufEngine?.Dispose();
                    _ggufEngine = nextGguf;
                    _loadedModel = entry;
                    _logger.Info("ASR", $"Loaded {entry.DisplayName} (TranscribeCppGguf) from {modelPath}");
                }
                else
                {
                    OfflineRecognizer? next = null;
                    string chosenProvider = "cpu";
                    Exception? lastEx = null;
                    foreach (var provider in BuildProviderCandidates())
                    {
                        try
                        {
                            var config = BuildConfig(entry, modelPath, _language, provider, _hotwordsFilePath, _hotwordsScore);
                            next = new OfflineRecognizer(config);
                            chosenProvider = provider;
                            break;
                        }
                        catch (Exception ex) when (provider != "cpu")
                        {
                            lastEx = ex;
                            _logger.Warn("ASR", $"ONNX provider '{provider}' unavailable for {entry.DisplayName} ({ex.Message}); falling back.");
                        }
                    }

                    if (next is null)
                    {
                        throw lastEx ?? new InvalidOperationException($"Failed to initialize recognizer for {entry.DisplayName}.");
                    }

                    _ggufEngine?.Dispose();
                    _ggufEngine = null;
                    _recognizer?.Dispose();
                    _recognizer = next;
                    _loadedModel = entry;
                    ActiveProvider = chosenProvider;
                    _logger.Info("ASR", $"Loaded {entry.DisplayName} ({entry.Family}, provider={chosenProvider}) from {modelPath}");
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _semaphore.Release();
        }
    }

    public void Unload()
    {
        _semaphore.Wait();
        try
        {
            UnloadCore();
        }
        finally
        {
            _semaphore.Release();
        }
    }

    public async Task UnloadAsync(CancellationToken cancellationToken = default)
    {
        await _semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await Task.Run(UnloadCore, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _semaphore.Release();
        }
    }

    private void UnloadCore()
    {
        _recognizer?.Dispose();
        _recognizer = null;
        _ggufEngine?.Dispose();
        _ggufEngine = null;
        _vad.Unload();
        _loadedModel = null;
    }

    public async Task<string> TranscribeAsync(float[] samples, DecodeMode mode = DecodeMode.Final, CancellationToken cancellationToken = default)
    {
        if (mode == DecodeMode.Partial)
        {
            if (Volatile.Read(ref _finalDecodePending) > 0)
                return string.Empty;

            // Never queue a live-preview tick behind an active decode
            if (!await _semaphore.WaitAsync(0, cancellationToken).ConfigureAwait(false))
                return string.Empty;
        }
        else
        {
            if (mode == DecodeMode.Final)
            {
                Interlocked.Increment(ref _finalDecodePending);
                CancelActivePartial();
            }

            try
            {
                await _semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                if (mode == DecodeMode.Final)
                    Interlocked.Decrement(ref _finalDecodePending);
                throw;
            }
        }

        CancellationTokenSource? partialLinkedCts = null;
        var effectiveCt = cancellationToken;
        if (mode == DecodeMode.Partial)
        {
            lock (_partialGate)
            {
                _activePartialCts?.Dispose();
                _activePartialCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                partialLinkedCts = _activePartialCts;
                effectiveCt = partialLinkedCts.Token;
            }
        }

        try
        {
            if ((_recognizer is null && _ggufEngine is null) || _loadedModel is null)
            {
                throw new InvalidOperationException("No speech model is currently loaded.");
            }

            var model = _loadedModel;
            var recognizer = _recognizer;
            var ggufEngine = _ggufEngine;

            return await Task.Run(() =>
            {
                effectiveCt.ThrowIfCancellationRequested();
                bool padParakeet = model.Family == AsrModelFamily.NemoTransducer && mode is DecodeMode.Final or DecodeMode.Meeting;
                var prepared = AudioRecognitionPreprocessor.Prepare(samples, appendTrailingSilenceForParakeet: padParakeet);

                float[] decodeInput = prepared;
                if (mode != DecodeMode.Probe)
                {
                    float padMs = padParakeet ? 400f : 250f;
                    var speechOnly = _vad.ExtractSpeechRegion(prepared, padMs);
                    if (speechOnly is null)
                    {
                        if (mode == DecodeMode.Final) throw new NoSpeechDetectedException();
                        return string.Empty;
                    }
                    decodeInput = speechOnly;
                }

                effectiveCt.ThrowIfCancellationRequested();

                if (ggufEngine is not null)
                {
                    return ggufEngine.Transcribe(decodeInput);
                }

                using var stream = recognizer!.CreateStream();
                stream.AcceptWaveform(AudioRecognitionPreprocessor.SampleRate, decodeInput);
                recognizer.Decode(stream);
                var text = stream.Result.Text?.Trim() ?? string.Empty;
                return text;
            }, effectiveCt);
        }
        catch (OperationCanceledException) when (mode == DecodeMode.Partial && !cancellationToken.IsCancellationRequested)
        {
            return string.Empty;
        }
        finally
        {
            if (partialLinkedCts is not null)
            {
                lock (_partialGate)
                {
                    if (ReferenceEquals(_activePartialCts, partialLinkedCts))
                        _activePartialCts = null;
                }
                partialLinkedCts.Dispose();
            }
            if (mode == DecodeMode.Final)
            {
                Interlocked.Decrement(ref _finalDecodePending);
            }
            _semaphore.Release();
        }
    }

    private void CancelActivePartial()
    {
        lock (_partialGate)
        {
            try { _activePartialCts?.Cancel(); } catch { }
        }
    }

    public static OfflineRecognizerConfig BuildConfig(
        AsrModelEntry entry,
        string dir,
        string? language = null,
        string provider = "cpu",
        string? hotwordsFilePath = null,
        float hotwordsScore = 1.5f)
    {
        var config = new OfflineRecognizerConfig();
        config.FeatConfig.SampleRate = 16000;
        config.FeatConfig.FeatureDim = 80;
        config.ModelConfig.Tokens = Path.Combine(dir, entry.Manifest.TokensFile);
        config.ModelConfig.NumThreads = ComputeCpuThreadCount();
        config.ModelConfig.Provider = provider;
        config.ModelConfig.Debug = 0;
        config.DecodingMethod = "greedy_search";
        config.MaxActivePaths = 4;

        switch (entry.Family)
        {
            case AsrModelFamily.NemoTransducer:
                config.ModelConfig.ModelType = "nemo_transducer";
                config.ModelConfig.Transducer.Encoder = Path.Combine(dir, entry.Manifest.EncoderFile!);
                config.ModelConfig.Transducer.Decoder = Path.Combine(dir, entry.Manifest.DecoderFile!);
                config.ModelConfig.Transducer.Joiner = Path.Combine(dir, entry.Manifest.JoinerFile!);
                if (!string.IsNullOrWhiteSpace(hotwordsFilePath) && File.Exists(hotwordsFilePath))
                {
                    config.DecodingMethod = "modified_beam_search";
                    config.HotwordsFile = hotwordsFilePath;
                    config.HotwordsScore = hotwordsScore;
                }
                break;

            case AsrModelFamily.Whisper:
                config.ModelConfig.Whisper.Encoder = Path.Combine(dir, entry.Manifest.EncoderFile!);
                config.ModelConfig.Whisper.Decoder = Path.Combine(dir, entry.Manifest.DecoderFile!);
                config.ModelConfig.Whisper.Task = "transcribe";
                config.ModelConfig.Whisper.Language = ResolveWhisperLanguage(entry, language);
                break;

            case AsrModelFamily.Moonshine:
                config.ModelConfig.Moonshine.Preprocessor = Path.Combine(dir, entry.Manifest.PreprocessorFile!);
                config.ModelConfig.Moonshine.Encoder = Path.Combine(dir, entry.Manifest.EncoderFile!);
                config.ModelConfig.Moonshine.UncachedDecoder = Path.Combine(dir, entry.Manifest.UncachedDecoderFile!);
                config.ModelConfig.Moonshine.CachedDecoder = Path.Combine(dir, entry.Manifest.CachedDecoderFile!);
                break;

            case AsrModelFamily.SenseVoice:
                config.ModelConfig.SenseVoice.Model = Path.Combine(dir, entry.Manifest.SingleModelFile!);
                config.ModelConfig.SenseVoice.Language = ResolveSenseVoiceLanguage(language);
                config.ModelConfig.SenseVoice.UseInverseTextNormalization = 1;
                break;
        }

        return config;
    }

    public void Dispose()
    {
        Unload();
        _vad.Dispose();
        _semaphore.Dispose();
    }
}
