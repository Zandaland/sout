using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Sout.Core.SpeechModels;

/// <summary>
/// Stabilizes partial transcripts so already-shown prefix words don't flicker while speaking.
/// </summary>
public sealed class PartialTranscriptStabilizer
{
    private string[] _previousWords = Array.Empty<string>();
    private string[] _previousNormalized = Array.Empty<string>();

    public void Reset()
    {
        _previousWords = Array.Empty<string>();
        _previousNormalized = Array.Empty<string>();
    }

    public string Update(string rawPartial)
    {
        var trimmed = rawPartial?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(trimmed)) return string.Empty;

        var incomingWords = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var incomingNorm = incomingWords.Select(NormalizeWord).ToArray();

        if (_previousWords.Length == 0)
        {
            _previousWords = incomingWords;
            _previousNormalized = incomingNorm;
            return trimmed;
        }

        int common = 0;
        int minLen = Math.Min(_previousNormalized.Length, incomingNorm.Length);
        while (common < minLen && _previousNormalized[common] == incomingNorm[common])
        {
            common++;
        }

        if (common > _previousWords.Length / 2)
        {
            var merged = _previousWords.Take(common).Concat(incomingWords.Skip(common)).ToArray();
            _previousWords = merged;
            _previousNormalized = merged.Select(NormalizeWord).ToArray();
            return string.Join(' ', merged);
        }

        _previousWords = incomingWords;
        _previousNormalized = incomingNorm;
        return trimmed;
    }

    private static string NormalizeWord(string w) =>
        w.Trim().Trim('.', ',', '!', '?', ';', ':', '"', '\'', '(', ')').ToLowerInvariant();
}

/// <summary>
/// Periodically snapshots an adaptive 10s audio window every 700ms and emits stabilized live preview text,
/// skipping redundant decodes when no new speech arrived.
/// </summary>
public sealed class PartialTranscriptionScheduler : IDisposable
{
    private const int TickIntervalMs = 700;
    private const double MaxWindowSeconds = 10.0;
    private const int PreviewTailMaxChars = 160;
    private const int MinNewSamplesForTick = 1600; // 100ms at 16 kHz
    private const float SpeechEnergyThreshold = 0.004f;

    private readonly PartialTranscriptStabilizer _stabilizer = new();
    private CancellationTokenSource? _cts;
    private Task? _loopTask;

    public void Start(
        Func<double, float[]> sampleSnapshotter,
        Func<float[], CancellationToken, Task<string>> decoder,
        Action<string> onPreview)
    {
        Stop();
        _stabilizer.Reset();
        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        _loopTask = Task.Run(async () =>
        {
            int lastDecodedLength = 0;
            double lastTailFingerprint = double.NaN;

            while (!token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TickIntervalMs, token);
                    var samples = sampleSnapshotter(MaxWindowSeconds);
                    if (samples.Length < 4800) continue; // Wait for at least 0.3s

                    // Skip decode when no new audio arrived or the newest tail is pure silence
                    double tailFingerprint = ComputeTailFingerprint(samples, out float tailRms);
                    bool grewEnough = samples.Length - lastDecodedLength >= MinNewSamplesForTick;
                    bool windowSlid = samples.Length == lastDecodedLength && Math.Abs(tailFingerprint - lastTailFingerprint) > 1e-6;
                    if (!grewEnough && !windowSlid) continue;
                    if (tailRms < SpeechEnergyThreshold && lastDecodedLength > 0) continue;

                    lastDecodedLength = samples.Length;
                    lastTailFingerprint = tailFingerprint;

                    var text = await decoder(samples, token);
                    if (token.IsCancellationRequested || string.IsNullOrWhiteSpace(text)) continue;

                    var stabilized = _stabilizer.Update(text);
                    if (stabilized.Length > PreviewTailMaxChars)
                    {
                        stabilized = "…" + stabilized[^PreviewTailMaxChars..].TrimStart();
                    }
                    onPreview(stabilized);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    // Never fail dictation due to a preview tick error.
                }
            }
        }, token);
    }

    private static double ComputeTailFingerprint(float[] samples, out float tailRms)
    {
        // Inspect the trailing ~0.75s (12000 samples) for speech energy + content change
        int tailLen = Math.Min(samples.Length, 12000);
        int start = samples.Length - tailLen;
        double sumSq = 0;
        double weighted = 0;
        for (int i = 0; i < tailLen; i++)
        {
            float s = samples[start + i];
            sumSq += s * (double)s;
            if ((i & 31) == 0) weighted += s * (i + 1);
        }
        tailRms = (float)Math.Sqrt(sumSq / tailLen);
        return weighted;
    }

    public void Stop()
    {
        if (_cts is not null)
        {
            _cts.Cancel();
            _cts.Dispose();
            _cts = null;
        }
        _loopTask = null;
    }

    public void Dispose() => Stop();
}
