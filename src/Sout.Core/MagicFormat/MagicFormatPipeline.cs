using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Sout.Core.Dictation;
using Sout.Core.Privacy;
using Sout.Core.Shared;

namespace Sout.Core.MagicFormat;

public sealed record PolishOutcome(string Text, bool WasPolished, string? FallbackReason = null);

public static class MagicFormatOutputPolicy
{
    public static string Sanitize(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return string.Empty;
        var s = raw.Trim();

        // Strip Gemma 4 channel / reasoning tokens if present
        var finalIdx = s.LastIndexOf("<|channel>final", StringComparison.Ordinal);
        if (finalIdx >= 0)
        {
            s = s[(finalIdx + "<|channel>final".Length)..].Trim();
        }
        s = s.Replace("<channel|>", "").Replace("<end_of_turn>", "").Replace("<eos>", "").Trim();

        // Strip accidental <transcript> wrapper
        if (s.StartsWith("<transcript>", StringComparison.OrdinalIgnoreCase) &&
            s.EndsWith("</transcript>", StringComparison.OrdinalIgnoreCase))
        {
            s = s["<transcript>".Length..^"</transcript>".Length].Trim();
        }

        return s;
    }

    public static bool IsValidPlainText(string input, string output)
    {
        if (string.IsNullOrWhiteSpace(output)) return false;
        if (output.Contains("```", StringComparison.Ordinal)) return false;
        if (output.Contains("<transcript", StringComparison.OrdinalIgnoreCase)) return false;
        int maxAllowed = Math.Max(input.Length * 3, input.Length + 240);
        if (output.Length > maxAllowed) return false;
        return true;
    }
}

public sealed class ChatCompletionClient
{
    private readonly HttpClient _http;

    public ChatCompletionClient(HttpClient? httpClient = null)
    {
        _http = httpClient ?? new HttpClient();
    }

    public async Task<string> CompleteAsync(
        string endpointUrl,
        string? apiKey,
        string model,
        string systemPrompt,
        string userPrompt,
        double timeoutSeconds,
        int? maxTokens = null,
        CancellationToken cancellationToken = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 2.0, 180.0)));

        var payload = new Dictionary<string, object>
        {
            ["model"] = model,
            ["temperature"] = 0.0,
            ["messages"] = new object[]
            {
                new Dictionary<string, string> { ["role"] = "system", ["content"] = systemPrompt },
                new Dictionary<string, string> { ["role"] = "user", ["content"] = userPrompt }
            }
        };
        if (maxTokens.HasValue) payload["max_tokens"] = maxTokens.Value;

        using var req = new HttpRequestMessage(HttpMethod.Post, endpointUrl)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());
        }

        using var res = await _http.SendAsync(req, cts.Token);
        var body = await res.Content.ReadAsStringAsync(cts.Token);
        if (!res.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                $"LLM endpoint returned {(int)res.StatusCode}: {body}",
                inner: null,
                statusCode: res.StatusCode);
        }

        using var doc = JsonDocument.Parse(body);
        var content = doc.RootElement
            .GetProperty("choices")[0]
            .GetProperty("message")
            .GetProperty("content")
            .GetString();

        return content ?? string.Empty;
    }
}

/// <summary>
/// Manages downloading and validating Sout's Local Gemma 4 E2B Q4_K_M GGUF model.
/// </summary>
public sealed class LocalLlmModelManager
{
    public const string DisplayName = "Gemma 4 E2B Instruct Q4_K_M";
    public const string FileName = "gemma-4-e2b-Q4_K_M.gguf";
    public const string DownloadUrl = "https://huggingface.co/dahus/gemma-4-e2b-it-Q4_K_M-GGUF/resolve/4f3551c3ccd2cb0c06bd09ac57ad539392a0d5c/gemma-4-e2b-Q4_K_M.gguf";
    public const long ExpectedSizeBytes = 3_427_873_408L;
    public const string ExpectedSha256 = "d075ddeea9b056b6488af98e4c3776604c7c3196f1e55155c88a085027ab6d31";

    private readonly AppPaths _paths;
    private readonly AppLogger _logger;
    private readonly HttpClient _http;

    public LocalLlmModelManager(AppPaths paths, AppLogger logger, HttpClient? httpClient = null)
    {
        _paths = paths;
        _logger = logger;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromMinutes(60) };
    }

    public string ModelFilePath => Path.Combine(_paths.LlmDirectory, FileName);
    public bool IsInstalled => File.Exists(ModelFilePath) && new FileInfo(ModelFilePath).Length > 100_000_000;

    public async Task DownloadAsync(IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(_paths.LlmDirectory);
        var tempFile = ModelFilePath + $".tmp-{Guid.NewGuid():N}";
        try
        {
            _logger.Info("LocalLLM", $"Downloading {DisplayName} from {DownloadUrl}");
            using var res = await _http.GetAsync(DownloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            res.EnsureSuccessStatusCode();
            var total = res.Content.Headers.ContentLength ?? ExpectedSizeBytes;

            await using var net = await res.Content.ReadAsStreamAsync(cancellationToken);
            await using var fs = File.Create(tempFile);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

            var buffer = new byte[256 * 1024];
            long received = 0;
            int read;
            var last = DateTime.UtcNow;

            while ((read = await net.ReadAsync(buffer, cancellationToken)) > 0)
            {
                await fs.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                sha.AppendData(buffer, 0, read);
                received += read;
                if ((DateTime.UtcNow - last).TotalMilliseconds >= 150)
                {
                    progress?.Report(Math.Clamp((double)received / total, 0, 0.99));
                    last = DateTime.UtcNow;
                }
            }

            await fs.FlushAsync(cancellationToken);
            fs.Close();

            var hash = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
            if (!hash.Equals(ExpectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"SHA-256 mismatch for {FileName}. Expected {ExpectedSha256}, got {hash}.");
            }

            File.Move(tempFile, ModelFilePath, overwrite: true);
            progress?.Report(1.0);
            _logger.Info("LocalLLM", $"Installed {DisplayName}");
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                try { File.Delete(tempFile); } catch { }
            }
        }
    }

    public void Delete()
    {
        if (File.Exists(ModelFilePath)) File.Delete(ModelFilePath);
    }
}

/// <summary>
/// Manages a local llama-server.exe process bound to 127.0.0.1 with an ephemeral port and bearer token.
/// </summary>
public sealed class LlamaServerHost : IDisposable
{
    private readonly AppLogger _logger;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _idleLock = new();
    private CancellationTokenSource? _idleCts;
    private Process? _process;
    private int _port;
    private string _apiKey = "";
    private string? _loadedModelPath;
    private int _loadedCtxSize;

    public const int DefaultDictationContextSize = 4096;
    public const int LargeSummaryContextSize = 16384;
    public TimeSpan IdleShutdownTimeout { get; set; } = TimeSpan.FromMinutes(10);

    public LlamaServerHost(AppLogger logger)
    {
        _logger = logger;
    }

    public static int SelectContextSize(int estimatedPromptChars, int maxOutputTokens = 0)
    {
        int estTokens = estimatedPromptChars / 3 + Math.Max(0, maxOutputTokens);
        return estTokens > 3000 ? LargeSummaryContextSize : DefaultDictationContextSize;
    }

    public static string BuildServerArguments(
        string modelPath,
        int port,
        string apiKey,
        int contextSize,
        bool enableGpuOffload)
    {
        var gpuFlag = enableGpuOffload ? " --ngl 99" : "";
        return $"--model \"{modelPath}\" --ctx-size {contextSize}{gpuFlag} --parallel 1 --host 127.0.0.1 --port {port} --api-key {apiKey} --no-webui";
    }

    private void ScheduleIdleShutdown()
    {
        var timeout = IdleShutdownTimeout;
        CancellationToken token;
        lock (_idleLock)
        {
            _idleCts?.Cancel();
            _idleCts?.Dispose();
            _idleCts = null;
            if (timeout <= TimeSpan.Zero) return;
            _idleCts = new CancellationTokenSource();
            token = _idleCts.Token;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(timeout, token).ConfigureAwait(false);
                if (token.IsCancellationRequested) return;
                await _gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (_process is { HasExited: false })
                    {
                        StopLocked();
                        _logger.Info("LlamaServer", $"Stopped idle llama-server after {timeout.TotalMinutes:0.#} min to reclaim memory.");
                    }
                }
                finally
                {
                    _gate.Release();
                }
            }
            catch (OperationCanceledException) { }
            catch { }
        });
    }

    public static string? FindLlamaServerBinary(string? customPath = null)
    {
        if (!string.IsNullOrWhiteSpace(customPath) && File.Exists(customPath)) return customPath;
        var env = Environment.GetEnvironmentVariable("SOUT_LLAMA_SERVER_PATH");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env)) return env;
        var bundled = Path.Combine(AppContext.BaseDirectory, "llama-server.exe");
        if (File.Exists(bundled)) return bundled;
        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir.Trim(), "llama-server.exe");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    public async Task<(string EndpointUrl, string ApiKey)> EnsureRunningAsync(
        string modelPath,
        string? customBinaryPath = null,
        CancellationToken cancellationToken = default,
        int requiredContextSize = DefaultDictationContextSize)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_process is { HasExited: false } &&
                _loadedModelPath == modelPath &&
                _loadedCtxSize >= requiredContextSize)
            {
                ScheduleIdleShutdown();
                return ($"http://127.0.0.1:{_port}/v1/chat/completions", _apiKey);
            }

            StopLocked();

            var bin = FindLlamaServerBinary(customBinaryPath)
                ?? throw new FileNotFoundException("llama-server.exe not found. Place llama-server.exe in the app folder or PATH to run Local Gemma.");

            _port = GetFreePort();
            _apiKey = $"sout-{Guid.NewGuid():N}";
            _loadedModelPath = modelPath;
            _loadedCtxSize = Math.Max(DefaultDictationContextSize, requiredContextSize);

            bool hasGpu = SpeechModels.HardwareAccelerationDetector.Detect().IsGpuAccelerated;
            var args = BuildServerArguments(modelPath, _port, _apiKey, _loadedCtxSize, hasGpu);
            var listeningSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var recentStderr = new Queue<string>(32);
            var logGate = new object();

            var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = bin,
                    Arguments = args,
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                },
                EnableRaisingEvents = true
            };

            void HandleLine(string? line)
            {
                if (string.IsNullOrEmpty(line)) return;
                lock (logGate)
                {
                    if (recentStderr.Count >= 32) recentStderr.Dequeue();
                    recentStderr.Enqueue(line);
                }
                if (line.Contains("server is listening", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("HTTP server listening", StringComparison.OrdinalIgnoreCase))
                {
                    listeningSignal.TrySetResult();
                }
            }

            proc.OutputDataReceived += (_, e) => HandleLine(e.Data);
            proc.ErrorDataReceived += (_, e) => HandleLine(e.Data);
            proc.Exited += (_, _) => listeningSignal.TrySetResult();

            if (!proc.Start())
            {
                proc.Dispose();
                throw new InvalidOperationException("Failed to start llama-server.exe");
            }
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            _process = proc;

            var deadline = DateTime.UtcNow.AddSeconds(90);
            while (DateTime.UtcNow < deadline)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_process.HasExited)
                {
                    string tail;
                    lock (logGate) tail = string.Join(" | ", recentStderr);
                    throw new InvalidOperationException($"llama-server exited early with code {_process.ExitCode}. {tail}");
                }
                try
                {
                    using var res = await _http.GetAsync($"http://127.0.0.1:{_port}/health", cancellationToken).ConfigureAwait(false);
                    if (res.IsSuccessStatusCode)
                    {
                        _logger.Info("LlamaServer", $"Started on 127.0.0.1:{_port} (ctx={_loadedCtxSize}, gpu={hasGpu})");
                        ScheduleIdleShutdown();
                        return ($"http://127.0.0.1:{_port}/v1/chat/completions", _apiKey);
                    }
                }
                catch { }

                var waitTask = Task.Delay(300, cancellationToken);
                await Task.WhenAny(waitTask, listeningSignal.Task).ConfigureAwait(false);
                if (listeningSignal.Task.IsCompleted && !_process.HasExited)
                {
                    // Reset signal so we don't spin tightly if /health is still warming up
                    listeningSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                }
            }

            StopLocked();
            throw new TimeoutException("Timed out waiting for llama-server /health.");
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Stop()
    {
        _gate.Wait();
        try { StopLocked(); }
        finally { _gate.Release(); }
    }

    private void StopLocked()
    {
        lock (_idleLock)
        {
            _idleCts?.Cancel();
            _idleCts?.Dispose();
            _idleCts = null;
        }
        if (_process is not null)
        {
            try
            {
                if (!_process.HasExited) _process.Kill(entireProcessTree: true);
            }
            catch { }
            _process.Dispose();
            _process = null;
        }
        _loadedModelPath = null;
        _loadedCtxSize = 0;
    }

    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    public void Dispose()
    {
        Stop();
        _http.Dispose();
        _gate.Dispose();
    }
}

public sealed class MagicFormatCoordinator
{
    private readonly ChatCompletionClient _client;
    private readonly LocalLlmModelManager _localModels;
    private readonly LlamaServerHost _llamaServer;
    private readonly ICredentialVault _vault;
    private readonly AppLogger _logger;

    /// <summary>
    /// Supplies the redaction targets to use before text leaves for a cloud provider.
    /// Local Gemma never applies redaction because nothing leaves the machine.
    /// </summary>
    public Func<RedactionTargets>? CloudRedactionTargets { get; set; }

    // Circuit breaker: a rejected API configuration is not retried on every dictation.
    private static readonly TimeSpan MisconfigBackoff = TimeSpan.FromMinutes(10);
    private readonly object _breakerGate = new();
    private string? _brokenSignature;
    private DateTimeOffset _brokenAt;
    private string? _brokenReason;

    public MagicFormatCoordinator(
        ChatCompletionClient client,
        LocalLlmModelManager localModels,
        LlamaServerHost llamaServer,
        ICredentialVault vault,
        AppLogger logger)
    {
        _client = client;
        _localModels = localModels;
        _llamaServer = llamaServer;
        _vault = vault;
        _logger = logger;
    }

    private static string ConfigSignature(LlmSettings settings) =>
        $"{settings.Provider}|{settings.NormalizedEndpointUrl}|{settings.ResolvedApiModelId}|{settings.CustomLlamaServerPath}";

    /// <summary>True when the last configuration-level failure is still within its backoff window.</summary>
    public bool IsTemporarilyUnavailable(LlmSettings settings, out string? reason)
    {
        lock (_breakerGate)
        {
            if (_brokenSignature is null) { reason = null; return false; }
            if (_brokenSignature != ConfigSignature(settings) ||
                DateTimeOffset.UtcNow - _brokenAt > MisconfigBackoff)
            {
                _brokenSignature = null;
                _brokenReason = null;
                reason = null;
                return false;
            }
            reason = _brokenReason;
            return true;
        }
    }

    private void TripBreakerIfConfigError(LlmSettings settings, Exception ex, bool useLocal)
    {
        if (useLocal) return;

        int? status = null;
        if (ex is HttpRequestException http && http.StatusCode is { } code)
        {
            status = (int)code;
        }
        else if (ex.Message.Contains("returned 404", StringComparison.OrdinalIgnoreCase)) status = 404;
        else if (ex.Message.Contains("returned 401", StringComparison.OrdinalIgnoreCase)) status = 401;
        else if (ex.Message.Contains("returned 403", StringComparison.OrdinalIgnoreCase)) status = 403;
        else if (ex.Message.Contains("model_not_found", StringComparison.OrdinalIgnoreCase) ||
                 ex.Message.Contains("does not exist", StringComparison.OrdinalIgnoreCase)) status = 404;

        // 4xx means the request/config itself is wrong; retrying per dictation only adds latency.
        if (status is null || status < 400 || status >= 500)
        {
            return;
        }

        lock (_breakerGate)
        {
            _brokenSignature = ConfigSignature(settings);
            _brokenAt = DateTimeOffset.UtcNow;
            _brokenReason = $"AI Polish is misconfigured ({status}): {ex.Message}";
        }
        _logger.Warn("MagicFormat", $"Disabling polish for {MisconfigBackoff.TotalMinutes:0} min after configuration error: {ex.Message}");
    }

    public bool IsReady(LlmSettings settings)
    {
        if (IsTemporarilyUnavailable(settings, out _)) return false;
        if (CanUseLocalGemma(settings)) return true;
        if (CanUseApi(settings)) return true;
        return false;
    }

    public bool CanUseLocalGemma(LlmSettings settings) =>
        (settings.Provider is MagicFormatProvider.Automatic or MagicFormatProvider.LocalGemma) &&
        _localModels.IsInstalled &&
        LlamaServerHost.FindLlamaServerBinary(settings.CustomLlamaServerPath) is not null;

    public bool CanUseApi(LlmSettings settings)
    {
        if (settings.Provider is not (MagicFormatProvider.Automatic or MagicFormatProvider.OpenAiCompatible))
            return false;

        if (!string.IsNullOrWhiteSpace(_vault.GetSecret(LlmSettings.ApiKeyVaultKey)))
            return true;

        var url = settings.EndpointUrl ?? "";
        return url.Contains("localhost", StringComparison.OrdinalIgnoreCase) ||
               url.Contains("127.0.0.1", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<PolishOutcome> PolishAsync(
        string rawTranscript,
        LlmSettings settings,
        string? foregroundProcessName = null,
        CancellationToken cancellationToken = default,
        string? translateToLanguage = null,
        string? dictationLanguageHint = null,
        string? surroundingContext = null)
    {
        if ((!settings.Enabled && string.IsNullOrWhiteSpace(translateToLanguage)) || string.IsNullOrWhiteSpace(rawTranscript))
        {
            return new PolishOutcome(rawTranscript, false);
        }

        try
        {
            bool useLocal = CanUseLocalGemma(settings);
            if (!useLocal && !CanUseApi(settings))
            {
                return new PolishOutcome(rawTranscript, false, "AI Polish is not configured.");
            }

            if (IsTemporarilyUnavailable(settings, out var breakerReason))
            {
                // Skip the doomed network round-trip entirely; return the transcript immediately.
                return new PolishOutcome(rawTranscript, false, breakerReason);
            }

            var targets = GetCloudTargets(useLocal);
            var tokenizedTranscript = SensitiveDataRedactor.Tokenize(rawTranscript, targets);
            var transcriptForPrompt = tokenizedTranscript.Text;

            string basePrompt = useLocal ? settings.LocalGemmaPrompt : settings.ApiSystemPrompt;
            string systemPrompt = ComposeSystemPrompt(basePrompt, settings, foregroundProcessName, translateToLanguage, dictationLanguageHint);
            var vocab = settings.AllVocabularyTerms();
            var promptBuilder = new System.Text.StringBuilder();
            if (vocab.Count > 0)
            {
                promptBuilder.Append("<boosted_terms>").Append(string.Join(", ", vocab)).AppendLine("</boosted_terms>");
            }
            if (!string.IsNullOrWhiteSpace(surroundingContext))
            {
                var trimmedCtx = surroundingContext.Trim();
                if (trimmedCtx.Length > 200) trimmedCtx = trimmedCtx[^200..];
                if (targets != RedactionTargets.None)
                    trimmedCtx = SensitiveDataRedactor.Tokenize(trimmedCtx, targets).Text;
                promptBuilder.Append("<caret_context>").Append(trimmedCtx).AppendLine("</caret_context>");
            }
            promptBuilder.AppendLine("<transcript>").AppendLine(transcriptForPrompt.Trim()).Append("</transcript>");
            string userPrompt = promptBuilder.ToString();

            string output = await RunCompletionAsync(useLocal, settings, systemPrompt, userPrompt, rawTranscript.Length, cancellationToken);
            var cleaned = RestoreOrNull(output, tokenizedTranscript);
            if (cleaned is null)
            {
                return new PolishOutcome(rawTranscript, false, "AI Polish dropped a redacted placeholder; used raw transcript.");
            }

            if (!MagicFormatOutputPolicy.IsValidPlainText(rawTranscript, cleaned))
            {
                // One retry with stricter plain-text directive
                var retryUser = userPrompt + "\n\nReturn ONLY the cleaned plain text without tags or code fences.";
                output = await RunCompletionAsync(useLocal, settings, systemPrompt, retryUser, rawTranscript.Length, cancellationToken);
                cleaned = RestoreOrNull(output, tokenizedTranscript);
                if (cleaned is null)
                {
                    return new PolishOutcome(rawTranscript, false, "AI Polish dropped a redacted placeholder; used raw transcript.");
                }
            }

            if (MagicFormatOutputPolicy.IsValidPlainText(rawTranscript, cleaned))
            {
                return new PolishOutcome(cleaned, true);
            }

            return new PolishOutcome(rawTranscript, false, "AI Polish output failed validation; used raw transcript.");
        }
        catch (Exception ex)
        {
            TripBreakerIfConfigError(settings, ex, useLocal: CanUseLocalGemma(settings));
            _logger.Warn("MagicFormat", $"Polish fell back to raw transcript: {ex.Message}");
            return new PolishOutcome(rawTranscript, false, ex.Message);
        }
    }

    public async Task<string> RewriteAsync(
        string instruction,
        string? selectedText,
        LlmSettings settings,
        CancellationToken cancellationToken = default)
    {
        bool useLocal = CanUseLocalGemma(settings);
        if (!useLocal && !CanUseApi(settings))
        {
            throw new InvalidOperationException("Set up AI Polish to use Edit Mode.");
        }

        var targets = GetCloudTargets(useLocal);
        var tokenizedInstruction = SensitiveDataRedactor.Tokenize(instruction, targets);
        var tokenizedSelection = SensitiveDataRedactor.Tokenize(selectedText, targets);

        var (systemPrompt, userPrompt) = EditModePromptBuilder.Build(tokenizedInstruction.Text, tokenizedSelection.Text);
        var vocab = settings.AllVocabularyTerms();
        if (vocab.Count > 0)
        {
            systemPrompt += "\n\nVocabulary terms to preserve when relevant: " + string.Join(", ", vocab);
        }

        var raw = await RunCompletionAsync(useLocal, settings, systemPrompt, userPrompt, (selectedText?.Length ?? 0) + instruction.Length, cancellationToken);
        var cleaned = MagicFormatOutputPolicy.Sanitize(raw);
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            throw new InvalidOperationException("AI Polish returned an empty rewrite.");
        }

        var restoredSelection = SensitiveDataRedactor.Restore(cleaned, tokenizedSelection.Map);
        if (!restoredSelection.AllTokensRestored)
        {
            throw new InvalidOperationException("AI Polish dropped a redacted value; nothing was changed.");
        }

        // Instruction placeholders are usually not echoed back; restore them only when present.
        return SensitiveDataRedactor.Restore(restoredSelection.Text, tokenizedInstruction.Map).Text;
    }

    public async Task<string> CompleteRawAsync(
        string systemPrompt,
        string userPrompt,
        LlmSettings settings,
        bool preferLocal = true,
        int? maxTokens = null,
        CancellationToken cancellationToken = default)
    {
        bool useLocal = preferLocal && CanUseLocalGemma(settings);
        if (!useLocal && !CanUseApi(settings))
        {
            if (CanUseLocalGemma(settings)) useLocal = true;
            else throw new InvalidOperationException("No AI Polish model or API key is configured.");
        }

        var targets = GetCloudTargets(useLocal);
        var tokenizedSystem = SensitiveDataRedactor.Tokenize(systemPrompt, targets);
        var tokenizedUser = SensitiveDataRedactor.Tokenize(userPrompt, targets);
        var output = await RunCompletionAsync(useLocal, settings, tokenizedSystem.Text, tokenizedUser.Text, tokenizedUser.Text.Length, cancellationToken, maxTokens);
        var restoredUser = SensitiveDataRedactor.Restore(output, tokenizedUser.Map);
        return SensitiveDataRedactor.Restore(restoredUser.Text, tokenizedSystem.Map).Text;
    }

    private RedactionTargets GetCloudTargets(bool useLocal) =>
        useLocal ? RedactionTargets.None : (CloudRedactionTargets?.Invoke() ?? RedactionTargets.None);

    private static string? RestoreOrNull(string rawOutput, TokenizedText tokenized)
    {
        var cleaned = MagicFormatOutputPolicy.Sanitize(rawOutput);
        var restored = SensitiveDataRedactor.Restore(cleaned, tokenized.Map);
        return restored.AllTokensRestored ? restored.Text : null;
    }

    private async Task<string> RunCompletionAsync(
        bool useLocal,
        LlmSettings settings,
        string systemPrompt,
        string userPrompt,
        int inputChars,
        CancellationToken cancellationToken,
        int? maxTokens = null)
    {
        if (useLocal)
        {
            int requiredCtx = LlamaServerHost.SelectContextSize(
                systemPrompt.Length + userPrompt.Length,
                maxTokens ?? Math.Clamp((int)(inputChars * 0.45) + 128, 128, 2048));
            var (endpoint, key) = await _llamaServer.EnsureRunningAsync(
                _localModels.ModelFilePath,
                settings.CustomLlamaServerPath,
                cancellationToken,
                requiredCtx);
            double timeout = 30.0 + inputChars / 80.0;
            return await _client.CompleteAsync(endpoint, key, "local-gemma", systemPrompt, userPrompt, timeout, maxTokens, cancellationToken);
        }
        else
        {
            var apiKey = _vault.GetSecret(LlmSettings.ApiKeyVaultKey);
            double floor = Math.Clamp(settings.TimeoutSeconds, 2.0, 30.0);
            double timeout = floor + inputChars / 80.0;
            return await _client.CompleteAsync(settings.NormalizedEndpointUrl, apiKey, settings.ResolvedApiModelId, systemPrompt, userPrompt, timeout, maxTokens, cancellationToken);
        }
    }

    private static string ComposeSystemPrompt(
        string basePrompt,
        LlmSettings settings,
        string? processName,
        string? translateToLanguage = null,
        string? dictationLanguageHint = null)
    {
        var sb = new StringBuilder(basePrompt.Trim());
        var vocab = settings.AllVocabularyTerms();
        if (vocab.Count > 0)
        {
            sb.Append("\n\nBoosted vocabulary terms (exact spelling): ");
            sb.Append(string.Join(", ", vocab));
            sb.Append("\nIf any word or name in the transcript sounds phonetically similar to or looks like a speech-to-text mishearing of one of these boosted terms, replace it with the exact boosted term spelling.");
        }

        var appPrompt = settings.FindAppPrompt(processName);
        if (!string.IsNullOrWhiteSpace(appPrompt))
        {
            sb.Append("\n\nApp-specific instructions:\n");
            sb.Append(appPrompt.Trim());
        }

        if (!string.IsNullOrWhiteSpace(translateToLanguage))
        {
            sb.Append($"\n\nTranslation mode: Translate the cleaned dictation naturally and accurately into {translateToLanguage.Trim()}. Return ONLY the translated text.");
        }
        else if (!string.IsNullOrWhiteSpace(dictationLanguageHint) &&
                 !dictationLanguageHint.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            sb.Append($"\n\nExpected spoken language: {dictationLanguageHint.Trim()}. Preserve that language.");
        }

        return sb.ToString();
    }
}
