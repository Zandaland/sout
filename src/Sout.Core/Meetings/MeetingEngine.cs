using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Sout.Core.Audio;
using Sout.Core.Dictation;
using Sout.Core.Library;
using Sout.Core.MagicFormat;
using Sout.Core.Settings;
using Sout.Core.Shared;
using Sout.Core.SpeechModels;

namespace Sout.Core.Meetings;

/// <summary>
/// Dual-track Windows meeting recorder: captures microphone ("You") via WASAPI Capture
/// AND system/call audio ("Them") via WASAPI Loopback into synchronized 16 kHz mono 16-bit PCM WAV files.
/// </summary>
public sealed class MeetingRecorder : IDisposable
{
    private readonly AudioDeviceService _deviceService;
    private readonly AppLogger _logger;
    private readonly object _gate = new();

    private WasapiCapture? _micCapture;
    private WasapiLoopbackCapture? _loopbackCapture;
    private MMDevice? _micDevice;
    private WaveFileWriter? _youWriter;
    private WaveFileWriter? _themWriter;
    private Channel<(bool IsYou, byte[] Pcm, int SilenceSamplesBefore)>? _writeChannel;
    private Task? _writerTask;

    private volatile bool _isRecording;
    private volatile bool _isPaused;
    private volatile bool _muteMicForDictation;
    private DateTimeOffset _startedAt;
    private DateTimeOffset? _pauseStartedAt;
    private readonly Stopwatch _activeClock = new();
    private long _youSamplesWritten;
    private long _themSamplesWritten;
    private readonly List<MeetingPause> _pauses = new();

    public event Action<float, float>? LevelsUpdated;
    public event Action<MeetingTrack, long, float[]>? AudioChunkCaptured; // (youRms, themRms)
    public bool IsRecording => _isRecording;
    public bool IsPaused => _isPaused;
    public bool HasCallTrack { get; private set; }
    public bool MuteMicForDictation { get => _muteMicForDictation; set => _muteMicForDictation = value; }

    private volatile float _lastYouRms;
    private volatile float _lastThemRms;

    public MeetingRecorder(AudioDeviceService deviceService, AppLogger logger)
    {
        _deviceService = deviceService;
        _logger = logger;
    }

    public void Start(string youWavPath, string themWavPath, string? preferredMicId = null)
    {
        lock (_gate)
        {
            StopInternalLocked();
            Directory.CreateDirectory(Path.GetDirectoryName(youWavPath)!);

            var pcm16k = new WaveFormat(16000, 16, 1);
            _youWriter = new WaveFileWriter(youWavPath, pcm16k);
            _pauses.Clear();
            _startedAt = DateTimeOffset.Now;
            _pauseStartedAt = null;
            _isPaused = false;
            HasCallTrack = false;
            Interlocked.Exchange(ref _youSamplesWritten, 0);
            Interlocked.Exchange(ref _themSamplesWritten, 0);
            _activeClock.Restart();

            // 1. System / Call Audio ("Them") via WASAPI Loopback (open writer before starting drain task)
            try
            {
                _loopbackCapture = new WasapiLoopbackCapture();
                _themWriter = new WaveFileWriter(themWavPath, pcm16k);
                HasCallTrack = true;
            }
            catch (Exception ex)
            {
                _logger.Warn("MeetingRecorder", $"WASAPI loopback unavailable; recording mic only: {ex.Message}");
                _themWriter?.Dispose();
                _themWriter = null;
                _loopbackCapture?.Dispose();
                _loopbackCapture = null;
                HasCallTrack = false;
            }

            // Single background writer task drains PCM chunks without holding _gate during disk I/O
            var channel = Channel.CreateBounded<(bool IsYou, byte[] Pcm, int SilenceSamplesBefore)>(
                new BoundedChannelOptions(256)
                {
                    SingleReader = true,
                    SingleWriter = false,
                    FullMode = BoundedChannelFullMode.DropOldest
                });
            _writeChannel = channel;
            var youW = _youWriter;
            var themW = _themWriter;
            _writerTask = Task.Run(async () =>
            {
                var silenceChunk = new byte[32000]; // 1 second of 16 kHz 16-bit mono silence
                try
                {
                    await foreach (var item in channel.Reader.ReadAllAsync().ConfigureAwait(false))
                    {
                        var writer = item.IsYou ? youW : themW;
                        if (writer is null) continue;

                        if (item.SilenceSamplesBefore > 0)
                        {
                            long remainingBytes = (long)item.SilenceSamplesBefore * 2;
                            while (remainingBytes > 0)
                            {
                                int toWrite = (int)Math.Min(remainingBytes, silenceChunk.Length);
                                writer.Write(silenceChunk, 0, toWrite);
                                remainingBytes -= toWrite;
                            }
                        }

                        if (item.Pcm.Length > 0)
                        {
                            writer.Write(item.Pcm, 0, item.Pcm.Length);
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.Error("MeetingRecorder", "Background WAV writer failed", ex);
                }
            });

            // 2. Microphone ("You")
            _micDevice = _deviceService.ResolveCaptureDevice(preferredMicId);
            if (_micDevice is not null)
            {
                _micCapture = new WasapiCapture(_micDevice);
                var micFmt = _micCapture.WaveFormat;
                _micCapture.DataAvailable += (_, e) => OnTrackData(e.Buffer, e.BytesRecorded, micFmt, isYou: true);
                _micCapture.StartRecording();
            }

            if (_loopbackCapture is not null)
            {
                var loopFmt = _loopbackCapture.WaveFormat;
                _loopbackCapture.DataAvailable += (_, e) => OnTrackData(e.Buffer, e.BytesRecorded, loopFmt, isYou: false);
                _loopbackCapture.StartRecording();
            }

            _isRecording = true;
        }
    }

    public void Pause()
    {
        lock (_gate)
        {
            if (!_isRecording || _isPaused) return;
            _isPaused = true;
            _activeClock.Stop();
            _pauseStartedAt = DateTimeOffset.Now;
        }
    }

    public void Resume()
    {
        lock (_gate)
        {
            if (!_isRecording || !_isPaused) return;
            if (_pauseStartedAt.HasValue)
            {
                _pauses.Add(new MeetingPause(
                    (_pauseStartedAt.Value - _startedAt).TotalSeconds,
                    (DateTimeOffset.Now - _startedAt).TotalSeconds));
                _pauseStartedAt = null;
            }
            _isPaused = false;
            _activeClock.Start();
        }
    }

    public IReadOnlyList<MeetingPause> Stop()
    {
        lock (_gate)
        {
            if (_isPaused && _pauseStartedAt.HasValue)
            {
                _pauses.Add(new MeetingPause(
                    (_pauseStartedAt.Value - _startedAt).TotalSeconds,
                    (DateTimeOffset.Now - _startedAt).TotalSeconds));
                _pauseStartedAt = null;
            }
            StopInternalLocked();
            return _pauses.ToList();
        }
    }

    /// <summary>
    /// Computes how many silence samples should be padded before writing an incoming chunk so that
    /// sparse WASAPI Loopback streams (which emit zero packets during silence) stay time-aligned
    /// with the microphone track.
    /// </summary>
    public static int ComputeSilencePaddingSamples(
        double activeElapsedSeconds,
        long samplesAlreadyWritten,
        int incomingSampleCount,
        int sampleRate = 16000,
        int driftThresholdSamples = 640)
    {
        if (activeElapsedSeconds <= 0 || sampleRate <= 0) return 0;
        long expectedEndSamples = (long)Math.Round(activeElapsedSeconds * sampleRate);
        long expectedStartSamples = expectedEndSamples - Math.Max(0, incomingSampleCount);
        long gap = expectedStartSamples - samplesAlreadyWritten;
        if (gap <= driftThresholdSamples) return 0;
        return (int)Math.Min(gap, int.MaxValue);
    }

    private void OnTrackData(byte[] buffer, int bytesRecorded, WaveFormat fmt, bool isYou)
    {
        if (!_isRecording || _isPaused || bytesRecorded <= 0) return;
        var samples = AudioResampler.ToMono16kFloat(buffer, bytesRecorded, fmt);
        if (samples.Length == 0) return;

        if (isYou && _muteMicForDictation)
        {
            Array.Clear(samples);
        }

        double elapsedSec = _activeClock.Elapsed.TotalSeconds;
        long alreadyWritten = isYou
            ? Interlocked.Read(ref _youSamplesWritten)
            : Interlocked.Read(ref _themSamplesWritten);
        int silencePadSamples = ComputeSilencePaddingSamples(elapsedSec, alreadyWritten, samples.Length);

        if (isYou)
            Interlocked.Add(ref _youSamplesWritten, (long)silencePadSamples + samples.Length);
        else
            Interlocked.Add(ref _themSamplesWritten, (long)silencePadSamples + samples.Length);

        double sumSq = 0;
        var pcm = new byte[samples.Length * 2];
        for (int i = 0; i < samples.Length; i++)
        {
            float s = Math.Clamp(samples[i], -1f, 1f);
            sumSq += s * (double)s;
            short val = (short)Math.Round(s * 32767f);
            pcm[i * 2] = (byte)(val & 0xFF);
            pcm[i * 2 + 1] = (byte)((val >> 8) & 0xFF);
        }

        float rms = (float)Math.Sqrt(sumSq / samples.Length);
        if (isYou) _lastYouRms = rms;
        else _lastThemRms = rms;

        _writeChannel?.Writer.TryWrite((isYou, pcm, silencePadSamples));
        var chunkHandler = AudioChunkCaptured;
        if (chunkHandler is not null)
        {
            long chunkStart = alreadyWritten + silencePadSamples;
            chunkHandler.Invoke(isYou ? MeetingTrack.You : MeetingTrack.Them, chunkStart, samples);
        }
        LevelsUpdated?.Invoke(_lastYouRms, _lastThemRms);
    }

    private void StopInternalLocked()
    {
        _isRecording = false;
        _isPaused = false;
        _activeClock.Stop();
        if (_micCapture is not null) { try { _micCapture.StopRecording(); } catch { } _micCapture.Dispose(); _micCapture = null; }
        if (_loopbackCapture is not null) { try { _loopbackCapture.StopRecording(); } catch { } _loopbackCapture.Dispose(); _loopbackCapture = null; }
        if (_writeChannel is not null)
        {
            _writeChannel.Writer.TryComplete();
            _writeChannel = null;
        }
        if (_writerTask is not null)
        {
            try { _writerTask.Wait(TimeSpan.FromSeconds(5)); } catch { }
            _writerTask = null;
        }
        if (_youWriter is not null) { try { _youWriter.Dispose(); } catch { } _youWriter = null; }
        if (_themWriter is not null) { try { _themWriter.Dispose(); } catch { } _themWriter = null; }
        if (_micDevice is not null) { _micDevice.Dispose(); _micDevice = null; }
    }

    public void Dispose()
    {
        lock (_gate) StopInternalLocked();
    }
}

public sealed record AudioChunkSlice(long StartSample, long EndSample, float[] Samples);

/// <summary>
/// Port of Sout's MeetingSegmenter: splits 16 kHz audio into 2s-12s speech chunks using 100ms quiet windows.
/// </summary>
public static class MeetingSegmenter
{
    public const int SampleRate = 16000;
    private const int WindowSamples = 1600;     // 100ms
    private const int MinChunkSamples = 32000;  // 2s
    private const int MaxChunkSamples = 192000; // 12s
    private const int CutSearchSamples = 80000; // 5s
    private const float SilenceRmsFloor = 0.001f;

    public static IReadOnlyList<AudioChunkSlice> Segment(float[] samples)
    {
        var result = new List<AudioChunkSlice>();
        if (samples.Length < WindowSamples) return result;

        int start = 0;
        while (start < samples.Length)
        {
            int pos = start;
            float loudest = 0f;
            int quietStreak = 0;
            bool hasSound = false;
            int cut = samples.Length;

            while (pos + WindowSamples <= samples.Length)
            {
                float rms = ComputeRms(samples, pos, WindowSamples);
                if (rms > loudest) loudest = rms;
                if (rms >= SilenceRmsFloor) hasSound = true;

                float quietThreshold = Math.Max(SilenceRmsFloor, loudest * 0.1f);
                if (rms < quietThreshold) quietStreak++;
                else quietStreak = 0;

                pos += WindowSamples;
                int chunkLen = pos - start;

                if (chunkLen >= MinChunkSamples && quietStreak >= 3)
                {
                    cut = pos;
                    break;
                }

                if (chunkLen >= MaxChunkSamples)
                {
                    cut = FindQuietestCut(samples, Math.Max(start + MinChunkSamples, pos - CutSearchSamples), pos);
                    break;
                }
            }

            if (cut <= start) cut = Math.Min(samples.Length, start + MaxChunkSamples);

            if (hasSound && cut - start >= WindowSamples)
            {
                var slice = new float[cut - start];
                Array.Copy(samples, start, slice, 0, slice.Length);
                result.Add(new AudioChunkSlice(start, cut, slice));
            }

            start = cut;
        }

        return result;
    }

    private static int FindQuietestCut(float[] samples, int searchStart, int searchEnd)
    {
        int bestCut = searchEnd;
        float lowest = float.MaxValue;
        for (int p = searchStart; p + WindowSamples <= searchEnd; p += WindowSamples)
        {
            float rms = ComputeRms(samples, p, WindowSamples);
            if (rms < lowest)
            {
                lowest = rms;
                bestCut = p + WindowSamples / 2;
            }
        }
        return bestCut;
    }

    private static float ComputeRms(float[] samples, int offset, int count)
    {
        double sumSq = 0;
        int end = Math.Min(samples.Length, offset + count);
        for (int i = offset; i < end; i++) sumSq += samples[i] * (double)samples[i];
        return (float)Math.Sqrt(sumSq / Math.Max(1, end - offset));
    }

    public static long EstimateTotalSamples(string wavPath)
    {
        if (!File.Exists(wavPath)) return 0;
        try
        {
            using var reader = new WaveFileReader(wavPath);
            int blockAlign = Math.Max(1, reader.WaveFormat.BlockAlign);
            return reader.Length / blockAlign;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    /// Streams a WAV file from disk in bounded windows and yields speech chunks incrementally
    /// without allocating a single contiguous LOH buffer for multi-hour recordings.
    /// </summary>
    public static IEnumerable<AudioChunkSlice> EnumerateSegments(string wavPath)
    {
        if (!File.Exists(wavPath)) yield break;

        using var reader = new WaveFileReader(wavPath);
        var fmt = reader.WaveFormat;
        bool isFastPcm16Mono = fmt.Encoding == WaveFormatEncoding.Pcm && fmt.BitsPerSample == 16 && fmt.Channels == 1;
        ISampleProvider? sampleProvider = isFastPcm16Mono ? null : reader.ToSampleProvider();

        // Keep at most 2 * MaxChunkSamples in memory (~3.8 MB) regardless of meeting duration
        var ring = new float[MaxChunkSamples * 2];
        byte[]? pcmBuf = isFastPcm16Mono ? ArrayPool<byte>.Shared.Rent(65536) : null;
        int buffered = 0;
        long bufferBaseSample = 0;
        bool eof = false;

        int FillBuffer()
        {
            int addedTotal = 0;
            while (!eof && buffered < ring.Length)
            {
                int space = ring.Length - buffered;
                if (isFastPcm16Mono)
                {
                    int maxBytes = Math.Min(pcmBuf!.Length, space * 2);
                    maxBytes -= maxBytes % 2;
                    if (maxBytes <= 0) break;
                    int bytesRead = reader.Read(pcmBuf, 0, maxBytes);
                    if (bytesRead <= 0) { eof = true; break; }
                    int samplesRead = bytesRead / 2;
                    ReadOnlySpan<byte> span = pcmBuf.AsSpan(0, samplesRead * 2);
                    for (int i = 0; i < samplesRead; i++)
                    {
                        short s = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(i * 2, 2));
                        ring[buffered++] = s / 32768f;
                    }
                    addedTotal += samplesRead;
                }
                else
                {
                    int toRead = Math.Min(16000, space);
                    int read = sampleProvider!.Read(ring, buffered, toRead);
                    if (read <= 0) { eof = true; break; }
                    buffered += read;
                    addedTotal += read;
                }
            }
            return addedTotal;
        }

        try
        {
            FillBuffer();
            while (buffered > 0)
            {
                // Top up when remaining buffered samples drop below MaxChunkSamples and file has more data
                if (!eof && buffered < MaxChunkSamples)
                {
                    FillBuffer();
                }

                int available = buffered;
                int pos = 0;
                float loudest = 0f;
                int quietStreak = 0;
                bool hasSound = false;
                int cut = available;

                while (pos < available)
                {
                    int winEnd = Math.Min(available, pos + WindowSamples);
                    float rms = ComputeRms(ring, pos, winEnd - pos);
                    if (rms > loudest) loudest = rms;
                    if (rms >= SilenceRmsFloor) hasSound = true;

                    float quietThreshold = Math.Max(SilenceRmsFloor, loudest * 0.1f);
                    if (rms < quietThreshold) quietStreak++;
                    else quietStreak = 0;

                    pos += WindowSamples;

                    if (pos >= MinChunkSamples && quietStreak >= 3)
                    {
                        cut = Math.Min(available, pos);
                        break;
                    }

                    if (pos >= MaxChunkSamples)
                    {
                        cut = FindQuietestCut(ring, Math.Max(MinChunkSamples, pos - CutSearchSamples), Math.Min(available, pos));
                        break;
                    }
                }

                if (cut <= 0) cut = Math.Min(available, MaxChunkSamples);

                if (hasSound && cut >= WindowSamples)
                {
                    var slice = new float[cut];
                    Array.Copy(ring, 0, slice, 0, cut);
                    yield return new AudioChunkSlice((int)bufferBaseSample, (int)(bufferBaseSample + cut), slice);
                }

                int remaining = buffered - cut;
                if (remaining > 0)
                {
                    Array.Copy(ring, cut, ring, 0, remaining);
                }
                buffered = remaining;
                bufferBaseSample += cut;
            }
        }
        finally
        {
            if (pcmBuf is not null) ArrayPool<byte>.Shared.Return(pcmBuf);
        }
    }

    public static float[] ReadPcm16Wav(string path)
    {
        if (!File.Exists(path)) return Array.Empty<float>();
        using var reader = new WaveFileReader(path);
        var fmt = reader.WaveFormat;

        // Fast zero-double-buffer path for 16-bit PCM mono WAVs (our standard recording format)
        if (fmt.Encoding == WaveFormatEncoding.Pcm && fmt.BitsPerSample == 16 && fmt.Channels == 1)
        {
            int totalSamples = (int)(reader.Length / 2);
            if (totalSamples <= 0) return Array.Empty<float>();

            var output = GC.AllocateUninitializedArray<float>(totalSamples);
            byte[] buf = ArrayPool<byte>.Shared.Rent(65536);
            try
            {
                int written = 0;
                int bytesRead;
                while (written < totalSamples && (bytesRead = reader.Read(buf, 0, buf.Length)) > 0)
                {
                    int samplesInChunk = Math.Min(bytesRead / 2, totalSamples - written);
                    ReadOnlySpan<byte> span = buf.AsSpan(0, samplesInChunk * 2);
                    for (int i = 0; i < samplesInChunk; i++)
                    {
                        short s = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(i * 2, 2));
                        output[written++] = s / 32768f;
                    }
                }
                if (written == totalSamples) return output;
                Array.Resize(ref output, written);
                return output;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
        }

        // Fallback for non-standard WAV formats
        var provider = reader.ToSampleProvider();
        int est = Math.Max(0, (int)(reader.Length / Math.Max(1, fmt.BlockAlign)));
        var list = new List<float>(est);
        float[] fbuf = ArrayPool<float>.Shared.Rent(16000);
        try
        {
            int read;
            while ((read = provider.Read(fbuf, 0, 16000)) > 0)
            {
                for (int i = 0; i < read; i++) list.Add(fbuf[i]);
            }
            return list.ToArray();
        }
        finally
        {
            ArrayPool<float>.Shared.Return(fbuf);
        }
    }
}

public sealed class MeetingTranscriber
{
    private readonly ITranscriptionService _transcription;
    private readonly MeetingStore _store;
    private readonly AppLogger _logger;

    public MeetingTranscriber(ITranscriptionService transcription, MeetingStore store, AppLogger logger)
    {
        _transcription = transcription;
        _store = store;
        _logger = logger;
    }

    public async Task<List<MeetingSegment>> TranscribeMeetingAsync(
        MeetingRecord record,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var allSegments = new List<MeetingSegment>();
        var tracks = new List<(MeetingTrack Track, string Path)>
        {
            (MeetingTrack.You, _store.GetYouWavPath(record.Id))
        };
        if (record.HasCallTrack && File.Exists(_store.GetThemWavPath(record.Id)))
        {
            tracks.Add((MeetingTrack.Them, _store.GetThemWavPath(record.Id)));
        }

        long totalSamples = 0;
        var trackTotals = new List<(MeetingTrack Track, string Path, long Samples)>(tracks.Count);
        foreach (var (track, path) in tracks)
        {
            if (!File.Exists(path)) continue;
            long count = MeetingSegmenter.EstimateTotalSamples(path);
            trackTotals.Add((track, path, count));
            totalSamples += count;
        }
        totalSamples = Math.Max(1, totalSamples);

        var diarizer = new MeetingSpeakerDiarizer();
        var rawThemEntries = new List<(int Index, int ClusterId)>();

        long completedTrackSamples = 0;
        foreach (var (track, path, trackSampleCount) in trackTotals)
        {
            foreach (var slice in MeetingSegmenter.EnumerateSegments(path))
            {
                cancellationToken.ThrowIfCancellationRequested();
                string text = "";
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    try
                    {
                        text = await _transcription.TranscribeAsync(slice.Samples, DecodeMode.Meeting, cancellationToken);
                        break;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        _logger.Warn("MeetingTranscriber", $"Chunk decode attempt {attempt + 1} failed: {ex.Message}");
                        await Task.Delay(500, cancellationToken);
                    }
                }

                text = TranscriptPostProcessor.FilterHallucinations(text);
                if (!string.IsNullOrWhiteSpace(text))
                {
                    int idx = allSegments.Count;
                    allSegments.Add(new MeetingSegment(Guid.NewGuid(), track, slice.StartSample, slice.EndSample, text.Trim()));
                    if (track == MeetingTrack.Them)
                    {
                        int clusterId = diarizer.AssignSpeakerCluster(slice.Samples);
                        if (clusterId > 0) rawThemEntries.Add((idx, clusterId));
                    }
                }

                double pct = Math.Clamp((double)(completedTrackSamples + slice.EndSample) / totalSamples, 0.0, 1.0);
                progress?.Report(pct);
            }

            completedTrackSamples += trackSampleCount;
            progress?.Report(Math.Clamp((double)completedTrackSamples / totalSamples, 0.0, 1.0));
        }

        // Only attach "Speaker 1" / "Speaker 2" labels when 2+ distinct remote voices are detected
        if (diarizer.ClusterCount >= 2)
        {
            foreach (var (idx, clusterId) in rawThemEntries)
            {
                allSegments[idx] = allSegments[idx] with { SpeakerLabel = $"Speaker {clusterId}" };
            }
        }

        var cleaned = MeetingTranscriptFormatter.FilterEcho(allSegments, record.CallPlayedOnSpeakers);
        _store.SaveSegments(record.Id, cleaned);
        return cleaned;
    }

    public static readonly string[] SupportedExternalExtensions =
        { ".wav", ".mp3", ".m4a", ".mp4", ".aac", ".wma", ".flac" };

    /// <summary>
    /// Decodes an external audio/video file (MP3, M4A, MP4, WAV, AAC, WMA, FLAC) via NAudio MediaFoundationReader,
    /// streams 16 kHz mono chunks through the ASR engine with optional speaker clustering, and saves segments.
    /// </summary>
    public async Task<List<MeetingSegment>> TranscribeExternalFileAsync(
        MeetingRecord record,
        string sourceFilePath,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceFilePath) || !File.Exists(sourceFilePath))
            throw new FileNotFoundException("Audio or video file not found.", sourceFilePath);

        var allSegments = new List<MeetingSegment>();
        var diarizer = new MeetingSpeakerDiarizer();
        var clusterAssignments = new List<(int Index, int ClusterId)>();

        bool isWav = string.Equals(Path.GetExtension(sourceFilePath), ".wav", StringComparison.OrdinalIgnoreCase);
        using WaveStream reader = isWav
            ? new WaveFileReader(sourceFilePath)
            : new MediaFoundationReader(sourceFilePath);

        var fmt = reader.WaveFormat;
        long estTotal16kSamples = Math.Max(1, (long)Math.Round(reader.TotalTime.TotalSeconds * MeetingSegmenter.SampleRate));

        foreach (var slice in EnumerateWaveStreamSegments(reader, fmt))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string text = "";
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    text = await _transcription.TranscribeAsync(slice.Samples, DecodeMode.Meeting, cancellationToken);
                    break;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    _logger.Warn("MeetingTranscriber", $"External file chunk attempt {attempt + 1} failed: {ex.Message}");
                    await Task.Delay(500, cancellationToken);
                }
            }

            text = TranscriptPostProcessor.FilterHallucinations(text);
            if (!string.IsNullOrWhiteSpace(text))
            {
                int idx = allSegments.Count;
                allSegments.Add(new MeetingSegment(Guid.NewGuid(), MeetingTrack.Them, slice.StartSample, slice.EndSample, text.Trim()));
                int clusterId = diarizer.AssignSpeakerCluster(slice.Samples);
                if (clusterId > 0) clusterAssignments.Add((idx, clusterId));
            }

            progress?.Report(Math.Clamp((double)slice.EndSample / estTotal16kSamples, 0.0, 1.0));
        }

        if (diarizer.ClusterCount >= 2)
        {
            foreach (var (idx, clusterId) in clusterAssignments)
            {
                allSegments[idx] = allSegments[idx] with { SpeakerLabel = $"Speaker {clusterId}" };
            }
        }

        progress?.Report(1.0);
        _store.SaveSegments(record.Id, allSegments);
        return allSegments;
    }

    private static IEnumerable<AudioChunkSlice> EnumerateWaveStreamSegments(WaveStream reader, WaveFormat fmt)
    {
        const int maxChunk = MeetingSegmenter.SampleRate * 60;
        const int minChunk = MeetingSegmenter.SampleRate * 10;
        const int winSamples = 3200; // 200ms
        const int cutSearch = MeetingSegmenter.SampleRate * 5;
        const float silenceFloor = 0.008f;

        var ring = new float[maxChunk * 2];
        byte[] rawBuf = ArrayPool<byte>.Shared.Rent(65536);
        int maxOutPerRead = Math.Max(16384, AudioResampler.EstimateOutputLength(rawBuf.Length, fmt));
        float[] resampledBuf = ArrayPool<float>.Shared.Rent(maxOutPerRead);
        int buffered = 0;
        long baseSample = 0;
        bool eof = false;

        int Fill()
        {
            int added = 0;
            int blockAlign = Math.Max(1, fmt.BlockAlign);
            while (!eof && buffered < ring.Length)
            {
                int maxRaw = rawBuf.Length - (rawBuf.Length % blockAlign);
                int bytesRead = reader.Read(rawBuf, 0, maxRaw);
                if (bytesRead <= 0) { eof = true; break; }

                int count = AudioResampler.ToMono16kFloat(rawBuf.AsSpan(0, bytesRead), fmt, resampledBuf.AsSpan());
                if (count <= 0) continue;

                int copy = Math.Min(count, ring.Length - buffered);
                Array.Copy(resampledBuf, 0, ring, buffered, copy);
                buffered += copy;
                added += copy;
                if (buffered >= ring.Length - maxOutPerRead) break;
            }
            return added;
        }

        try
        {
            Fill();
            while (buffered > 0)
            {
                if (!eof && buffered < maxChunk) Fill();
                int available = buffered;
                int pos = 0;
                float loudest = 0f;
                int quietStreak = 0;
                bool hasSound = false;
                int cut = available;

                while (pos < available)
                {
                    int winEnd = Math.Min(available, pos + winSamples);
                    double sumSq = 0;
                    for (int i = pos; i < winEnd; i++) sumSq += ring[i] * (double)ring[i];
                    float rms = (float)Math.Sqrt(sumSq / Math.Max(1, winEnd - pos));
                    if (rms > loudest) loudest = rms;
                    if (rms >= silenceFloor) hasSound = true;

                    float quietThreshold = Math.Max(silenceFloor, loudest * 0.1f);
                    if (rms < quietThreshold) quietStreak++;
                    else quietStreak = 0;

                    pos += winSamples;
                    if (pos >= minChunk && quietStreak >= 3) { cut = Math.Min(available, pos); break; }
                    if (pos >= maxChunk)
                    {
                        int searchStart = Math.Max(minChunk, pos - cutSearch);
                        int searchEnd = Math.Min(available, pos);
                        int bestCut = searchEnd;
                        float bestRms = float.MaxValue;
                        for (int p = searchStart; p + winSamples <= searchEnd; p += winSamples)
                        {
                            double sq = 0;
                            for (int i = p; i < p + winSamples; i++) sq += ring[i] * (double)ring[i];
                            float r = (float)Math.Sqrt(sq / winSamples);
                            if (r < bestRms) { bestRms = r; bestCut = p + winSamples / 2; }
                        }
                        cut = bestCut;
                        break;
                    }
                }

                if (cut <= 0) cut = Math.Min(available, maxChunk);
                if (hasSound && cut >= winSamples)
                {
                    var slice = new float[cut];
                    Array.Copy(ring, 0, slice, 0, cut);
                    yield return new AudioChunkSlice((int)baseSample, (int)(baseSample + cut), slice);
                }

                int remaining = buffered - cut;
                if (remaining > 0) Array.Copy(ring, cut, ring, 0, remaining);
                buffered = remaining;
                baseSample += cut;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rawBuf);
            ArrayPool<float>.Shared.Return(resampledBuf);
        }
    }
}

/// <summary>
/// Lightweight, zero-dependency acoustic speaker diarizer for the "Them" meeting track.
/// Extracts a normalized 8-band spectral/timbre embedding per speech chunk and groups voices
/// via online cosine-similarity clustering into Speaker 1..N.
/// </summary>
public sealed class MeetingSpeakerDiarizer
{
    private const int FeatureDim = 9; // 8 log-band DFT energies + zero-crossing rate
    private static readonly float[] BandCentersHz = { 160f, 320f, 550f, 900f, 1450f, 2200f, 3400f, 5200f };
    private readonly List<(float[] Centroid, int Count)> _clusters = new();
    private readonly float _similarityThreshold;
    private readonly int _maxSpeakers;

    public int ClusterCount => _clusters.Count;

    public MeetingSpeakerDiarizer(float similarityThreshold = 0.88f, int maxSpeakers = 6)
    {
        _similarityThreshold = similarityThreshold;
        _maxSpeakers = Math.Max(2, maxSpeakers);
    }

    /// <summary>
    /// Returns a 1-based speaker cluster ID (1..maxSpeakers), or 0 if the chunk has insufficient speech energy.
    /// </summary>
    public int AssignSpeakerCluster(float[] samples, int sampleRate = 16000)
    {
        var vec = ExtractTimbreVector(samples, sampleRate);
        if (vec is null) return 0;

        int bestIdx = -1;
        float bestSim = -1f;
        for (int i = 0; i < _clusters.Count; i++)
        {
            float sim = CosineSimilarity(vec, _clusters[i].Centroid);
            if (sim > bestSim)
            {
                bestSim = sim;
                bestIdx = i;
            }
        }

        if (bestIdx >= 0 && (bestSim >= _similarityThreshold || _clusters.Count >= _maxSpeakers))
        {
            var (centroid, count) = _clusters[bestIdx];
            float inv = 1f / (count + 1);
            for (int d = 0; d < FeatureDim; d++)
            {
                centroid[d] = (centroid[d] * count + vec[d]) * inv;
            }
            NormalizeInPlace(centroid);
            _clusters[bestIdx] = (centroid, count + 1);
            return bestIdx + 1;
        }

        _clusters.Add((vec, 1));
        return _clusters.Count;
    }

    public static float[]? ExtractTimbreVector(float[] samples, int sampleRate = 16000)
    {
        if (samples is null || samples.Length < 1600) return null;

        // Analyze up to 3s of active speech frames via Goertzel band energy + zero-crossing rate
        const int frameLen = 512;
        int stride = Math.Max(frameLen, samples.Length / 48);
        var bandAccum = new double[BandCentersHz.Length];
        double zcrAccum = 0;
        int activeFrames = 0;

        for (int start = 0; start + frameLen <= samples.Length && activeFrames < 48; start += stride)
        {
            double energy = 0;
            int crossings = 0;
            for (int i = 0; i < frameLen; i++)
            {
                float s = samples[start + i];
                energy += s * (double)s;
                if (i > 0 && ((s >= 0) != (samples[start + i - 1] >= 0))) crossings++;
            }
            if (Math.Sqrt(energy / frameLen) < 0.006) continue;

            activeFrames++;
            zcrAccum += crossings / (double)frameLen;

            for (int b = 0; b < BandCentersHz.Length; b++)
            {
                double omega = 2.0 * Math.PI * BandCentersHz[b] / sampleRate;
                double coeff = 2.0 * Math.Cos(omega);
                double sPrev = 0, sPrev2 = 0;
                for (int i = 0; i < frameLen; i++)
                {
                    double s = samples[start + i] + coeff * sPrev - sPrev2;
                    sPrev2 = sPrev;
                    sPrev = s;
                }
                double power = Math.Max(1e-12, sPrev2 * sPrev2 + sPrev * sPrev - coeff * sPrev * sPrev2);
                bandAccum[b] += Math.Log(1.0 + power);
            }
        }

        if (activeFrames == 0) return null;

        var vec = new float[FeatureDim];
        for (int b = 0; b < BandCentersHz.Length; b++)
            vec[b] = (float)(bandAccum[b] / activeFrames);
        vec[BandCentersHz.Length] = (float)(zcrAccum / activeFrames * 4.0);
        NormalizeInPlace(vec);
        return vec;
    }

    private static void NormalizeInPlace(float[] vec)
    {
        double normSq = 0;
        for (int i = 0; i < vec.Length; i++) normSq += vec[i] * (double)vec[i];
        float norm = (float)Math.Sqrt(normSq);
        if (norm > 1e-6f)
        {
            for (int i = 0; i < vec.Length; i++) vec[i] /= norm;
        }
    }

    private static float CosineSimilarity(float[] a, float[] b)
    {
        double dot = 0;
        for (int i = 0; i < a.Length; i++) dot += a[i] * (double)b[i];
        return (float)dot;
    }
}

/// <summary>
/// Real-time incremental meeting transcriber (FEAT-04): subscribes to MeetingRecorder.AudioChunkCaptured,
/// flushes 6s–14s speech chunks per track to a bounded background worker, emits live segments,
/// and saves progress so ending a long meeting finishes almost instantaneously.
/// </summary>
public sealed class LiveMeetingTranscriber : IDisposable
{
    private const int SampleRate = 16000;
    private const int MinSpeechFlushSamples = SampleRate * 6;   // 6s minimum before silence-triggered flush
    private const int MaxChunkSamples = SampleRate * 14;        // 14s hard flush cap
    private const int SilenceHoldSamples = SampleRate;          // 1s of quiet triggers early flush
    private const float SpeechRmsThreshold = 0.008f;

    private sealed class TrackBuffer
    {
        public readonly List<float> Samples = new(MaxChunkSamples);
        public long StartSample = -1;
        public long LastEndSample;
        public bool HasSpeech;
        public int TrailingSilenceSamples;
    }

    private readonly ITranscriptionService _transcription;
    private readonly MeetingStore _store;
    private readonly AppLogger _logger;
    private readonly object _bufGate = new();
    private readonly object _segGate = new();
    private readonly TrackBuffer _youBuf = new();
    private readonly TrackBuffer _themBuf = new();
    private readonly List<MeetingSegment> _segments = new();
    private readonly List<(int Index, int ClusterId)> _themClusters = new();
    private readonly MeetingSpeakerDiarizer _diarizer = new();

    private Channel<(MeetingTrack Track, long StartSample, long EndSample, float[] Samples)>? _channel;
    private Task? _workerTask;
    private CancellationTokenSource? _cts;
    private MeetingRecorder? _recorder;
    private Guid _activeMeetingId;
    private volatile bool _isRunning;

    public bool IsRunning => _isRunning;
    public event Action<MeetingSegment>? SegmentTranscribed;

    public LiveMeetingTranscriber(ITranscriptionService transcription, MeetingStore store, AppLogger logger)
    {
        _transcription = transcription;
        _store = store;
        _logger = logger;
    }

    public void Start(Guid meetingId, MeetingRecorder recorder)
    {
        StopImmediate();
        lock (_bufGate)
        {
            ResetBuffer(_youBuf);
            ResetBuffer(_themBuf);
        }
        lock (_segGate)
        {
            _segments.Clear();
            _themClusters.Clear();
        }

        _activeMeetingId = meetingId;
        _recorder = recorder;
        _cts = new CancellationTokenSource();
        _channel = Channel.CreateBounded<(MeetingTrack, long, long, float[])>(
            new BoundedChannelOptions(32) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
        _isRunning = true;
        _workerTask = Task.Run(() => WorkerLoopAsync(_channel.Reader, _cts.Token));
        _recorder.AudioChunkCaptured += OnAudioChunk;
    }

    public IReadOnlyList<MeetingSegment> SnapshotSegments()
    {
        lock (_segGate)
        {
            return _segments.ToList();
        }
    }

    public void FeedAudioChunk(MeetingTrack track, long startSample, float[] samples) =>
        OnAudioChunk(track, startSample, samples);

    private void OnAudioChunk(MeetingTrack track, long startSample, float[] samples)
    {
        if (!_isRunning || samples.Length == 0) return;

        double sumSq = 0;
        for (int i = 0; i < samples.Length; i++) sumSq += samples[i] * (double)samples[i];
        float rms = (float)Math.Sqrt(sumSq / samples.Length);

        (MeetingTrack Track, long Start, long End, float[] Slice)? toEnqueue = null;
        lock (_bufGate)
        {
            var buf = track == MeetingTrack.You ? _youBuf : _themBuf;
            if (buf.StartSample < 0) buf.StartSample = startSample;
            buf.Samples.AddRange(samples);
            buf.LastEndSample = startSample + samples.Length;

            if (rms >= SpeechRmsThreshold)
            {
                buf.HasSpeech = true;
                buf.TrailingSilenceSamples = 0;
            }
            else
            {
                buf.TrailingSilenceSamples += samples.Length;
            }

            bool readyOnPause = buf.HasSpeech && buf.Samples.Count >= MinSpeechFlushSamples && buf.TrailingSilenceSamples >= SilenceHoldSamples;
            bool readyOnCap = buf.Samples.Count >= MaxChunkSamples;

            if (readyOnPause || readyOnCap)
            {
                if (buf.HasSpeech)
                {
                    toEnqueue = (track, buf.StartSample, buf.LastEndSample, buf.Samples.ToArray());
                }
                ResetBuffer(buf);
            }
        }

        if (toEnqueue is { } item)
        {
            _channel?.Writer.TryWrite(item);
        }
    }

    public async Task<List<MeetingSegment>> FlushAndStopAsync(bool callPlayedOnSpeakers, CancellationToken cancellationToken = default)
    {
        if (_recorder is not null)
        {
            _recorder.AudioChunkCaptured -= OnAudioChunk;
            _recorder = null;
        }
        _isRunning = false;

        // Flush any remaining buffered speech from both tracks
        var trailing = new List<(MeetingTrack, long, long, float[])>(2);
        lock (_bufGate)
        {
            if (_youBuf.HasSpeech && _youBuf.Samples.Count >= 3200)
                trailing.Add((MeetingTrack.You, _youBuf.StartSample, _youBuf.LastEndSample, _youBuf.Samples.ToArray()));
            if (_themBuf.HasSpeech && _themBuf.Samples.Count >= 3200)
                trailing.Add((MeetingTrack.Them, _themBuf.StartSample, _themBuf.LastEndSample, _themBuf.Samples.ToArray()));
            ResetBuffer(_youBuf);
            ResetBuffer(_themBuf);
        }

        var ch = _channel;
        if (ch is not null)
        {
            foreach (var item in trailing) ch.Writer.TryWrite(item);
            ch.Writer.TryComplete();
        }

        if (_workerTask is not null)
        {
            try
            {
                await _workerTask.WaitAsync(TimeSpan.FromSeconds(45), cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                _logger.Warn("LiveMeetingTranscriber", "Timed out waiting for trailing live meeting chunks.");
            }
            catch (OperationCanceledException) { }
        }

        _cts?.Dispose();
        _cts = null;
        _workerTask = null;
        _channel = null;

        List<MeetingSegment> finalSegments;
        lock (_segGate)
        {
            if (_diarizer.ClusterCount >= 2)
            {
                foreach (var (idx, clusterId) in _themClusters)
                {
                    if (idx < _segments.Count)
                        _segments[idx] = _segments[idx] with { SpeakerLabel = $"Speaker {clusterId}" };
                }
            }
            finalSegments = MeetingTranscriptFormatter.FilterEcho(_segments, callPlayedOnSpeakers);
        }

        if (finalSegments.Count > 0 && _activeMeetingId != Guid.Empty)
        {
            _store.SaveSegments(_activeMeetingId, finalSegments);
        }
        return finalSegments;
    }

    private async Task WorkerLoopAsync(
        ChannelReader<(MeetingTrack Track, long StartSample, long EndSample, float[] Samples)> reader,
        CancellationToken ct)
    {
        await foreach (var (track, startSample, endSample, samples) in reader.ReadAllAsync(ct))
        {
            if (_transcription.LoadedModel is null) continue;
            try
            {
                var raw = await _transcription.TranscribeAsync(samples, DecodeMode.Meeting, ct).ConfigureAwait(false);
                var cleaned = TranscriptPostProcessor.FilterHallucinations(raw);
                if (string.IsNullOrWhiteSpace(cleaned)) continue;

                MeetingSegment seg;
                lock (_segGate)
                {
                    int clusterId = track == MeetingTrack.Them ? _diarizer.AssignSpeakerCluster(samples) : 0;
                    string? label = track == MeetingTrack.Them && _diarizer.ClusterCount >= 2 && clusterId > 0
                        ? $"Speaker {clusterId}"
                        : null;
                    seg = new MeetingSegment(Guid.NewGuid(), track, startSample, endSample, cleaned, label);
                    int idx = _segments.Count;
                    _segments.Add(seg);
                    if (track == MeetingTrack.Them && clusterId > 0)
                        _themClusters.Add((idx, clusterId));
                    if (_activeMeetingId != Guid.Empty)
                        _store.SaveSegments(_activeMeetingId, _segments);
                }

                SegmentTranscribed?.Invoke(seg);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _logger.Warn("LiveMeetingTranscriber", $"Incremental chunk decode skipped: {ex.Message}");
            }
        }
    }

    private static void ResetBuffer(TrackBuffer buf)
    {
        buf.Samples.Clear();
        buf.StartSample = -1;
        buf.LastEndSample = 0;
        buf.HasSpeech = false;
        buf.TrailingSilenceSamples = 0;
    }

    private void StopImmediate()
    {
        if (_recorder is not null)
        {
            _recorder.AudioChunkCaptured -= OnAudioChunk;
            _recorder = null;
        }
        _isRunning = false;
        _channel?.Writer.TryComplete();
        try { _cts?.Cancel(); } catch { }
        _cts?.Dispose();
        _cts = null;
        _workerTask = null;
        _channel = null;
    }

    public void Dispose() => StopImmediate();
}

public sealed class MeetingSummaryWriter
{
    private readonly MagicFormatCoordinator _llm;

    public MeetingSummaryWriter(MagicFormatCoordinator llm)
    {
        _llm = llm;
    }

    /// <summary>Max transcript chars per LLM call; longer meetings are chunked (map-reduce).</summary>
    public const int MaxTranscriptCharsPerCall = 48_000;
    /// <summary>Summary model override (API model id); empty = use AI Polish settings as-is.</summary>
    public string? SummaryModelOverride { get; set; }

    public async Task<(string Title, string Summary)> SummarizeAsync(
        MeetingRecord record,
        IReadOnlyList<MeetingSegment> segments,
        string notes,
        MeetingTemplate template,
        LlmSettings llmSettings,
        CancellationToken cancellationToken = default)
    {
        var transcript = MeetingTranscriptFormatter.FormatTurns(segments, record.HasCallTrack);
        int words = RecentResult.CountWords(transcript);
        if (words < 25 && string.IsNullOrWhiteSpace(notes))
        {
            return (record.Title, "");
        }

        var settings = CloneWithSummaryModel(llmSettings);

        var chunks = ChunkTranscript(transcript, MaxTranscriptCharsPerCall);
        string bodyText;
        if (chunks.Count == 1)
        {
            var systemPrompt =
                "You are a precise meeting summarizer. Return ONLY markdown.\n" +
                "First line must be: Title: <short descriptive title, max 8 words>\n" +
                "Followed by a blank line and the summary following this template:\n" +
                template.Instructions;

            var userSb = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(notes))
            {
                userSb.AppendLine("USER NOTES:");
                userSb.AppendLine(notes.Trim());
                userSb.AppendLine();
            }
            userSb.AppendLine("TRANSCRIPT:");
            userSb.AppendLine(chunks[0]);

            bodyText = await _llm.CompleteRawAsync(systemPrompt, userSb.ToString(), settings, preferLocal: true, maxTokens: 1200, cancellationToken: cancellationToken);
        }
        else
        {
            // Map: distill each chunk, preserving decisions/action items/dates verbatim-ish.
            var distillates = new List<string>(chunks.Count);
            for (int i = 0; i < chunks.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var mapSystem =
                    "You distill one part of a meeting transcript into dense notes. Return ONLY markdown bullets.\n" +
                    "Preserve every decision, action item (owner + task + due date), date, number, and open question exactly. Drop filler and small talk.";
                var mapUser = $"PART {i + 1} OF {chunks.Count}:\n" + chunks[i];
                var mapRaw = await _llm.CompleteRawAsync(mapSystem, mapUser, settings, preferLocal: true, maxTokens: 1200, cancellationToken: cancellationToken);
                distillates.Add(MagicFormatOutputPolicy.Sanitize(mapRaw).Trim());
            }

            // Reduce: summarize the distilled notes (re-chunk if still oversized).
            var combined = string.Join("\n\n", distillates);
            var reduceChunks = ChunkTranscript(combined, MaxTranscriptCharsPerCall);
            string reduceInput = reduceChunks.Count == 1
                ? combined
                : string.Join("\n\n[new part]\n\n", reduceChunks);

            var systemPrompt =
                "You are a precise meeting summarizer. Return ONLY markdown.\n" +
                "First line must be: Title: <short descriptive title, max 8 words>\n" +
                "Followed by a blank line and the summary following this template:\n" +
                template.Instructions;

            var userSb = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(notes))
            {
                userSb.AppendLine("USER NOTES:");
                userSb.AppendLine(notes.Trim());
                userSb.AppendLine();
            }
            userSb.AppendLine("DISTILLED NOTES (derived from the full transcript):");
            userSb.AppendLine(reduceInput);

            bodyText = await _llm.CompleteRawAsync(systemPrompt, userSb.ToString(), settings, preferLocal: true, maxTokens: 1200, cancellationToken: cancellationToken);
        }

        var cleaned = MagicFormatOutputPolicy.Sanitize(bodyText);

        string generatedTitle = record.Title;
        string body = cleaned;

        var lines = cleaned.Split('\n');
        if (lines.Length > 0 && lines[0].StartsWith("Title:", StringComparison.OrdinalIgnoreCase))
        {
            var candidate = lines[0]["Title:".Length..].Trim().Trim('#', '*', '"');
            if (!string.IsNullOrWhiteSpace(candidate)) generatedTitle = candidate;
            body = string.Join('\n', lines.Skip(1)).Trim();
        }

        return (generatedTitle, body);
    }

    private LlmSettings CloneWithSummaryModel(LlmSettings source)
    {
        var clone = new LlmSettings
        {
            Enabled = source.Enabled,
            Provider = source.Provider,
            EndpointUrl = source.EndpointUrl,
            ModelPreset = source.ModelPreset,
            CustomModelId = source.CustomModelId,
            TimeoutSeconds = source.TimeoutSeconds,
            CustomLlamaServerPath = source.CustomLlamaServerPath,
            LocalKeepAliveSeconds = source.LocalKeepAliveSeconds,
            ApiSystemPrompt = source.ApiSystemPrompt,
            LocalGemmaPrompt = source.LocalGemmaPrompt,
            AppPrompts = source.AppPrompts,
            KeywordsRaw = source.KeywordsRaw,
            AutoLearnedKeywordsRaw = source.AutoLearnedKeywordsRaw,
            LearnFromEditsEnabled = source.LearnFromEditsEnabled,
            VoiceSnippets = source.VoiceSnippets,
            PronunciationDictionary = source.PronunciationDictionary
        };
        if (!string.IsNullOrWhiteSpace(SummaryModelOverride))
        {
            // Force the API path with the override model (Local Gemma ignores model ids).
            clone.Provider = MagicFormatProvider.OpenAiCompatible;
            clone.CustomModelId = SummaryModelOverride.Trim();
            clone.ModelPreset = LlmModelPreset.Custom;
        }
        return clone;
    }

    /// <summary>Splits on turn boundaries so no chunk ends mid-sentence where avoidable.</summary>
    public static List<string> ChunkTranscript(string transcript, int maxChars)
    {
        var chunks = new List<string>();
        if (string.IsNullOrEmpty(transcript)) return chunks;
        if (transcript.Length <= maxChars)
        {
            chunks.Add(transcript);
            return chunks;
        }

        var sb = new StringBuilder();
        foreach (var line in transcript.Split('\n'))
        {
            if (line.Length == 0) continue;
            if (sb.Length + line.Length + 1 > maxChars && sb.Length > 0)
            {
                chunks.Add(sb.ToString().TrimEnd());
                sb.Clear();
            }
            // A single turn longer than the budget is hard-split.
            if (line.Length > maxChars)
            {
                if (sb.Length > 0) { chunks.Add(sb.ToString().TrimEnd()); sb.Clear(); }
                for (int i = 0; i < line.Length; i += maxChars)
                    chunks.Add(line.Substring(i, Math.Min(maxChars, line.Length - i)));
                continue;
            }
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(line);
        }
        if (sb.Length > 0) chunks.Add(sb.ToString().TrimEnd());
        return chunks;
    }
}

/// <summary>
/// Detects active call apps (Zoom, Teams, Discord, Slack, Webex, WhatsApp, Telegram, or browser Meet/Zoom/Teams tabs).
/// </summary>
public static class MeetingCallDetector
{
    private static readonly string[] KnownCallProcesses =
    {
        "Zoom", "Teams", "ms-teams", "Discord", "slack", "CiscoCollabHost", "WebexHost", "WhatsApp", "Telegram"
    };

    private static readonly string[] KnownBrowsers =
    {
        "chrome", "msedge", "firefox", "brave", "arc", "opera", "vivaldi"
    };

    private static readonly string[] CallBrowserKeywords =
    {
        "google meet", "meet –", "meet -", "zoom meeting", "zoom webinar",
        "microsoft teams", "| teams", "webex", "jitsi", "whereby"
    };

    public static string? DetectActiveCallApp()
    {
        // Targeted lookup by process name avoids enumerating 250+ system processes and leaks zero handles
        foreach (var name in KnownCallProcesses)
        {
            Process[] procs;
            try { procs = Process.GetProcessesByName(name); }
            catch { continue; }

            string? found = null;
            foreach (var p in procs)
            {
                try
                {
                    if (found is null && p.MainWindowHandle != IntPtr.Zero)
                        found = p.ProcessName;
                }
                catch { }
                finally { p.Dispose(); }
            }
            if (found is not null) return found;
        }

        foreach (var browser in KnownBrowsers)
        {
            Process[] procs;
            try { procs = Process.GetProcessesByName(browser); }
            catch { continue; }

            string? foundTitle = null;
            foreach (var p in procs)
            {
                try
                {
                    if (foundTitle is null && p.MainWindowHandle != IntPtr.Zero)
                    {
                        var title = p.MainWindowTitle;
                        if (!string.IsNullOrWhiteSpace(title))
                        {
                            var lower = title.ToLowerInvariant();
                            if (CallBrowserKeywords.Any(k => lower.Contains(k, StringComparison.Ordinal)))
                                foundTitle = title;
                        }
                    }
                }
                catch { }
                finally { p.Dispose(); }
            }
            if (foundTitle is not null) return foundTitle;
        }

        return null;
    }
}
