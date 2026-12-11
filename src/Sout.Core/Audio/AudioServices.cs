using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Sout.Core.Audio;

public sealed record AudioInputDevice(string Id, string Name, bool IsDefault);

public sealed class AudioDeviceService
{
    public IReadOnlyList<AudioInputDevice> ListInputDevices()
    {
        var devices = new List<AudioInputDevice>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            string? defaultId = null;
            try
            {
                using var def = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
                defaultId = def.ID;
            }
            catch
            {
                try
                {
                    using var def = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia);
                    defaultId = def.ID;
                }
                catch { }
            }

            foreach (var dev in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                devices.Add(new AudioInputDevice(dev.ID, dev.FriendlyName, dev.ID == defaultId));
                dev.Dispose();
            }
        }
        catch
        {
            // Fallback to WaveIn enumeration if WASAPI is unavailable.
            for (int i = 0; i < WaveInEvent.DeviceCount; i++)
            {
                var caps = WaveInEvent.GetCapabilities(i);
                devices.Add(new AudioInputDevice($"wavein:{i}", caps.ProductName, i == 0));
            }
        }
        return devices;
    }

    public MMDevice? ResolveCaptureDevice(string? preferredId)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            if (!string.IsNullOrWhiteSpace(preferredId) && !preferredId.StartsWith("wavein:", StringComparison.Ordinal))
            {
                try
                {
                    var dev = enumerator.GetDevice(preferredId);
                    if (dev.State == DeviceState.Active) return dev;
                    dev.Dispose();
                }
                catch { }
            }
            return enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia);
        }
        catch
        {
            return null;
        }
    }
}

public interface IAudioCaptureService : IDisposable
{
    event Action<float>? LevelUpdated;
    bool IsCapturing { get; }
    bool IsPreRollActive => false;
    void SetPreRollEnabled(bool enabled, string? preferredDeviceId = null) { }
    void Start(string? preferredDeviceId = null);
    float[] SnapshotSamples(double? maxTrailingSeconds = null);
    float[] Stop();
    Task<float[]> StopAndFlushAsync(int maxWaitMs = 80, CancellationToken cancellationToken = default)
        => Task.FromResult(Stop());
}

/// <summary>
/// Fixed-capacity circular buffer that holds the most recent N audio samples (default 300ms at 16kHz)
/// so the first syllable spoken before/during a hotkey press is never clipped.
/// </summary>
public sealed class AudioPreRollBuffer
{
    private readonly float[] _buffer;
    private int _writePos;
    private int _count;

    public AudioPreRollBuffer(int capacitySamples = WasapiAudioCaptureService.PreRollSamples)
    {
        if (capacitySamples <= 0) throw new ArgumentOutOfRangeException(nameof(capacitySamples));
        _buffer = new float[capacitySamples];
    }

    public int Capacity => _buffer.Length;
    public int Count => _count;

    public void Write(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty) return;
        int cap = _buffer.Length;
        if (samples.Length >= cap)
        {
            samples.Slice(samples.Length - cap, cap).CopyTo(_buffer);
            _writePos = 0;
            _count = cap;
            return;
        }

        int offset = 0;
        int remaining = samples.Length;
        while (remaining > 0)
        {
            int chunk = Math.Min(remaining, cap - _writePos);
            samples.Slice(offset, chunk).CopyTo(_buffer.AsSpan(_writePos, chunk));
            _writePos = (_writePos + chunk) % cap;
            offset += chunk;
            remaining -= chunk;
        }
        _count = Math.Min(cap, _count + samples.Length);
    }

    public float[] Drain()
    {
        if (_count == 0) return Array.Empty<float>();
        var output = new float[_count];
        int cap = _buffer.Length;
        int start = (_writePos - _count + cap) % cap;
        int first = Math.Min(_count, cap - start);
        Array.Copy(_buffer, start, output, 0, first);
        int remainder = _count - first;
        if (remainder > 0)
        {
            Array.Copy(_buffer, 0, output, first, remainder);
        }
        _writePos = 0;
        _count = 0;
        return output;
    }

    public void Clear()
    {
        _writePos = 0;
        _count = 0;
    }
}

/// <summary>
/// Captures microphone audio and resamples to 16 kHz mono float32 PCM for sherpa-onnx.
/// Uses a bounded ring buffer (capped at 10 minutes) that releases memory when idle.
/// Supports an opt-in 300ms pre-roll ring buffer for instant start and zero clipped first syllables.
/// </summary>
public sealed class WasapiAudioCaptureService : IAudioCaptureService
{
    public const int TargetSampleRate = 16000;
    public const int PreRollSamples = (TargetSampleRate * 300) / 1000; // 300 ms = 4,800 samples (~19 KB)
    public const int MaxCaptureSamples = TargetSampleRate * 600; // 10 min hard cap (~38.4 MB)
    private const int InitialBufferSamples = TargetSampleRate * 15; // 15 s initial (~960 KB)

    private readonly AudioDeviceService _deviceService;
    private readonly object _gate = new();
    private readonly AudioPreRollBuffer _preRollBuffer = new(PreRollSamples);
    private float[]? _ring;
    private int _writePos;
    private int _count;
    private WasapiCapture? _wasapi;
    private WaveInEvent? _waveIn;
    private MMDevice? _device;
    private TaskCompletionSource? _stoppedTcs;
    private volatile bool _isCapturing;
    private volatile bool _preRollEnabled;
    private bool _isStreamOpen;
    private string? _activeDeviceId;

    public event Action<float>? LevelUpdated;
    public bool IsCapturing => _isCapturing;
    public bool IsPreRollActive => _preRollEnabled && _isStreamOpen;

    public WasapiAudioCaptureService(AudioDeviceService deviceService)
    {
        _deviceService = deviceService;
    }

    public void SetPreRollEnabled(bool enabled, string? preferredDeviceId = null)
    {
        lock (_gate)
        {
            if (!enabled)
            {
                _preRollEnabled = false;
                _preRollBuffer.Clear();
                if (!_isCapturing)
                {
                    StopStreamLocked();
                }
                return;
            }

            if (_preRollEnabled && _isStreamOpen &&
                string.Equals(_activeDeviceId, preferredDeviceId, StringComparison.Ordinal))
            {
                return;
            }

            _preRollEnabled = true;
            if (!_isCapturing)
            {
                StopStreamLocked();
                _preRollBuffer.Clear();
                try
                {
                    OpenStreamLocked(preferredDeviceId);
                }
                catch
                {
                    // If the microphone isn't available right now, pre-roll will remain dormant until next Start.
                    StopStreamLocked();
                }
            }
        }
    }

    public void Start(string? preferredDeviceId = null)
    {
        lock (_gate)
        {
            _ring = new float[InitialBufferSamples];
            _writePos = 0;
            _count = 0;

            if (_preRollEnabled && _isStreamOpen &&
                string.Equals(_activeDeviceId, preferredDeviceId, StringComparison.Ordinal))
            {
                var preRoll = _preRollBuffer.Drain();
                if (preRoll.Length > 0)
                {
                    AppendLocked(preRoll);
                }
                _isCapturing = true;
                return;
            }

            StopStreamLocked();
            _preRollBuffer.Clear();
            OpenStreamLocked(preferredDeviceId);
            _isCapturing = true;
        }
    }

    private void OpenStreamLocked(string? preferredDeviceId)
    {
        _stoppedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _activeDeviceId = preferredDeviceId;

        var device = _deviceService.ResolveCaptureDevice(preferredDeviceId);
        if (device is not null)
        {
            try
            {
                _device = device;
                _wasapi = new WasapiCapture(device);
                var fmt = _wasapi.WaveFormat;
                _wasapi.DataAvailable += (_, e) => OnRawAudio(e.Buffer, e.BytesRecorded, fmt);
                _wasapi.RecordingStopped += (_, _) => _stoppedTcs?.TrySetResult();
                _wasapi.StartRecording();
                _isStreamOpen = true;
                return;
            }
            catch
            {
                _wasapi?.Dispose();
                _wasapi = null;
                _device?.Dispose();
                _device = null;
            }
        }

        // Fallback to WaveInEvent directly at 16kHz 16-bit mono
        _waveIn = new WaveInEvent
        {
            WaveFormat = new WaveFormat(TargetSampleRate, 16, 1),
            BufferMilliseconds = 40
        };
        var wFmt = _waveIn.WaveFormat;
        _waveIn.DataAvailable += (_, e) => OnRawAudio(e.Buffer, e.BytesRecorded, wFmt);
        _waveIn.RecordingStopped += (_, _) => _stoppedTcs?.TrySetResult();
        _waveIn.StartRecording();
        _isStreamOpen = true;
    }

    public float[] SnapshotSamples(double? maxTrailingSeconds = null)
    {
        lock (_gate)
        {
            if (_ring is null || _count == 0) return Array.Empty<float>();
            int take = _count;
            if (maxTrailingSeconds is double maxSec && maxSec > 0)
            {
                int maxCount = (int)(maxSec * TargetSampleRate);
                if (take > maxCount) take = maxCount;
            }
            return CopyOrderedLocked(take);
        }
    }

    public float[] Stop()
    {
        lock (_gate)
        {
            _isCapturing = false;
            var result = (_ring is not null && _count > 0) ? CopyOrderedLocked(_count) : Array.Empty<float>();
            _ring = null; // Release capture buffer when idle
            _writePos = 0;
            _count = 0;

            if (_preRollEnabled && _isStreamOpen)
            {
                // Keep stream warm for instant next dictation, clearing stale audio
                _preRollBuffer.Clear();
            }
            else
            {
                StopStreamLocked();
            }
            return result;
        }
    }

    public async Task<float[]> StopAndFlushAsync(int maxWaitMs = 80, CancellationToken cancellationToken = default)
    {
        Task? stopTask = null;
        bool keepWarm = false;
        lock (_gate)
        {
            if (!_isCapturing)
            {
                return Stop();
            }
            if (_preRollEnabled && _isStreamOpen)
            {
                keepWarm = true;
            }
            else
            {
                stopTask = _stoppedTcs?.Task;
                try { _wasapi?.StopRecording(); } catch { }
                try { _waveIn?.StopRecording(); } catch { }
            }
        }

        if (keepWarm)
        {
            // Give the in-flight WASAPI packet (~10-20ms) a brief moment to land before slicing
            try { await Task.Delay(Math.Min(35, Math.Max(0, maxWaitMs)), cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
        else if (stopTask is not null && maxWaitMs > 0)
        {
            try
            {
                await Task.WhenAny(stopTask, Task.Delay(maxWaitMs, cancellationToken)).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
        }

        return Stop();
    }

    private float[] CopyOrderedLocked(int take)
    {
        var ring = _ring!;
        var output = new float[take];
        int cap = ring.Length;
        int start = (_writePos - take + cap) % cap;
        int firstPart = Math.Min(take, cap - start);
        Array.Copy(ring, start, output, 0, firstPart);
        int remainder = take - firstPart;
        if (remainder > 0)
        {
            Array.Copy(ring, 0, output, firstPart, remainder);
        }
        return output;
    }

    private void AppendLocked(ReadOnlySpan<float> samples)
    {
        if (_ring is null) return;

        // Grow linearly/exponentially up to MaxCaptureSamples before wrapping as a ring buffer
        if (_count + samples.Length > _ring.Length && _ring.Length < MaxCaptureSamples)
        {
            int nextCap = Math.Min(MaxCaptureSamples, Math.Max(_ring.Length * 2, _count + samples.Length));
            var ordered = CopyOrderedLocked(_count);
            var resized = new float[nextCap];
            Array.Copy(ordered, 0, resized, 0, _count);
            _ring = resized;
            _writePos = _count % nextCap;
        }

        int cap = _ring.Length;
        int srcOffset = 0;
        int remaining = samples.Length;

        if (remaining >= cap)
        {
            // Keep only the trailing `cap` samples
            samples.Slice(remaining - cap, cap).CopyTo(_ring.AsSpan(0, cap));
            _writePos = 0;
            _count = cap;
            return;
        }

        while (remaining > 0)
        {
            int chunk = Math.Min(remaining, cap - _writePos);
            samples.Slice(srcOffset, chunk).CopyTo(_ring.AsSpan(_writePos, chunk));
            _writePos = (_writePos + chunk) % cap;
            srcOffset += chunk;
            remaining -= chunk;
        }

        _count = Math.Min(cap, _count + samples.Length);
    }

    private void StopStreamLocked()
    {
        _isCapturing = false;
        _isStreamOpen = false;
        if (_wasapi is not null)
        {
            try { _wasapi.StopRecording(); } catch { }
            _wasapi.Dispose();
            _wasapi = null;
        }
        if (_waveIn is not null)
        {
            try { _waveIn.StopRecording(); } catch { }
            _waveIn.Dispose();
            _waveIn = null;
        }
        if (_device is not null)
        {
            _device.Dispose();
            _device = null;
        }
    }

    private void OnRawAudio(byte[] buffer, int bytesRecorded, WaveFormat format)
    {
        bool capturing = _isCapturing;
        if (bytesRecorded <= 0 || (!capturing && !_preRollEnabled)) return;

        int maxOut = AudioResampler.EstimateOutputLength(bytesRecorded, format);
        if (maxOut <= 0) return;

        var rented = System.Buffers.ArrayPool<float>.Shared.Rent(maxOut);
        try
        {
            int count = AudioResampler.ToMono16kFloat(buffer.AsSpan(0, bytesRecorded), format, rented.AsSpan());
            if (count == 0) return;

            var mono16k = rented.AsSpan(0, count);

            if (!capturing)
            {
                lock (_gate)
                {
                    if (!_isCapturing && _preRollEnabled)
                    {
                        _preRollBuffer.Write(mono16k);
                    }
                }
                return;
            }

            double sumSq = 0;
            for (int i = 0; i < mono16k.Length; i++)
            {
                double s = mono16k[i];
                sumSq += s * s;
            }
            float rms = (float)Math.Sqrt(sumSq / mono16k.Length);

            lock (_gate)
            {
                if (_isCapturing)
                {
                    AppendLocked(mono16k);
                }
                else if (_preRollEnabled)
                {
                    _preRollBuffer.Write(mono16k);
                }
            }

            LevelUpdated?.Invoke(rms);
        }
        finally
        {
            System.Buffers.ArrayPool<float>.Shared.Return(rented);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _preRollEnabled = false;
            _preRollBuffer.Clear();
            StopStreamLocked();
        }
    }
}

public interface ISystemAudioDucker : IDisposable
{
    bool IsDucked { get; }
    void Duck(int targetPercent);
    void Restore();
}

public sealed class NoOpSystemAudioDucker : ISystemAudioDucker
{
    public bool IsDucked { get; private set; }
    public void Duck(int targetPercent) => IsDucked = true;
    public void Restore() => IsDucked = false;
    public void Dispose() => IsDucked = false;
}

/// <summary>
/// Temporarily mutes or proportionally lowers all active Windows audio output endpoints
/// while dictation is active, then restores their exact original volume and mute state on release.
/// </summary>
public sealed class WasapiSystemAudioDucker : ISystemAudioDucker
{
    private readonly record struct SavedEndpointState(MMDevice Device, float OriginalVolume, bool OriginalMute);

    private readonly object _gate = new();
    private readonly List<SavedEndpointState> _duckedEndpoints = new();

    public bool IsDucked { get; private set; }

    public void Duck(int targetPercent)
    {
        lock (_gate)
        {
            if (IsDucked) return;

            try
            {
                using var enumerator = new MMDeviceEnumerator();
                float factor = Math.Clamp(targetPercent / 100f, 0f, 1f);

                foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
                {
                    bool kept = false;
                    try
                    {
                        var epVol = device.AudioEndpointVolume;
                        float origVol = epVol.MasterVolumeLevelScalar;
                        bool origMute = epVol.Mute;

                        if (targetPercent <= 0)
                        {
                            if (!origMute)
                            {
                                epVol.Mute = true;
                                _duckedEndpoints.Add(new SavedEndpointState(device, origVol, origMute));
                                kept = true;
                            }
                        }
                        else if (!origMute && origVol > 0.01f)
                        {
                            float duckedVol = Math.Clamp(origVol * factor, 0f, 1f);
                            if (duckedVol < origVol)
                            {
                                epVol.MasterVolumeLevelScalar = duckedVol;
                                _duckedEndpoints.Add(new SavedEndpointState(device, origVol, origMute));
                                kept = true;
                            }
                        }
                    }
                    catch
                    {
                        // Ignore inaccessible or disconnected endpoints
                    }
                    finally
                    {
                        if (!kept)
                        {
                            try { device.Dispose(); } catch { }
                        }
                    }
                }

                IsDucked = true;
            }
            catch
            {
                RestoreLocked();
            }
        }
    }

    public void Restore()
    {
        lock (_gate)
        {
            RestoreLocked();
        }
    }

    private void RestoreLocked()
    {
        foreach (var saved in _duckedEndpoints)
        {
            try
            {
                var epVol = saved.Device.AudioEndpointVolume;
                epVol.Mute = saved.OriginalMute;
                epVol.MasterVolumeLevelScalar = saved.OriginalVolume;
            }
            catch { }
            finally
            {
                try { saved.Device.Dispose(); } catch { }
            }
        }
        _duckedEndpoints.Clear();
        IsDucked = false;
    }

    public void Dispose() => Restore();
}

public static class AudioResampler
{
    public const int TargetRate = 16000;
    private const int FirHalfWidth = 7; // 15-tap Blackman-windowed sinc low-pass filter
    private const int FirTaps = FirHalfWidth * 2 + 1;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, float[]> LowPassKernelCache = new();

    public static int EstimateOutputLength(int bytesRecorded, WaveFormat format)
    {
        int bytesPerSample = format.BitsPerSample / 8;
        int channels = Math.Max(1, format.Channels);
        if (bytesPerSample <= 0 || bytesRecorded <= 0) return 0;
        int frameCount = bytesRecorded / (bytesPerSample * channels);
        if (frameCount <= 0) return 0;
        if (format.SampleRate == TargetRate) return frameCount;
        double ratio = (double)format.SampleRate / TargetRate;
        return Math.Max(1, (int)Math.Ceiling(frameCount / ratio) + 1);
    }

    public static float[] ToMono16kFloat(byte[] buffer, int bytesRecorded, WaveFormat format)
    {
        int maxOut = EstimateOutputLength(bytesRecorded, format);
        if (maxOut <= 0) return Array.Empty<float>();

        var rented = System.Buffers.ArrayPool<float>.Shared.Rent(maxOut);
        try
        {
            int count = ToMono16kFloat(buffer.AsSpan(0, Math.Min(bytesRecorded, buffer.Length)), format, rented.AsSpan());
            if (count == 0) return Array.Empty<float>();
            var result = new float[count];
            rented.AsSpan(0, count).CopyTo(result);
            return result;
        }
        finally
        {
            System.Buffers.ArrayPool<float>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// Zero-allocation mono downmix + anti-aliased 16 kHz resampling into a caller-supplied span.
    /// Uses MemoryMarshal casts and a cached 15-tap Blackman-sinc low-pass FIR filter before decimation.
    /// </summary>
    public static int ToMono16kFloat(ReadOnlySpan<byte> buffer, WaveFormat format, Span<float> destination)
    {
        int channels = Math.Max(1, format.Channels);
        int bytesPerSample = format.BitsPerSample / 8;
        if (bytesPerSample <= 0 || buffer.Length < bytesPerSample * channels) return 0;

        int frameCount = buffer.Length / (bytesPerSample * channels);
        if (frameCount <= 0) return 0;

        float[]? rentedMono = null;
        Span<float> mono = format.SampleRate == TargetRate && destination.Length >= frameCount
            ? destination[..frameCount]
            : (rentedMono = System.Buffers.ArrayPool<float>.Shared.Rent(frameCount)).AsSpan(0, frameCount);

        try
        {
            if (format.Encoding == WaveFormatEncoding.IeeeFloat && format.BitsPerSample == 32)
            {
                var floats = MemoryMarshal.Cast<byte, float>(buffer[..(frameCount * 4 * channels)]);
                if (channels == 1)
                {
                    floats.CopyTo(mono);
                }
                else
                {
                    float invCh = 1f / channels;
                    for (int f = 0; f < frameCount; f++)
                    {
                        float sum = 0;
                        int baseIdx = f * channels;
                        for (int c = 0; c < channels; c++) sum += floats[baseIdx + c];
                        mono[f] = sum * invCh;
                    }
                }
            }
            else if (format.BitsPerSample == 16)
            {
                var shorts = MemoryMarshal.Cast<byte, short>(buffer[..(frameCount * 2 * channels)]);
                float scale = 1f / (32768f * channels);
                for (int f = 0; f < frameCount; f++)
                {
                    int sum = 0;
                    int baseIdx = f * channels;
                    for (int c = 0; c < channels; c++) sum += shorts[baseIdx + c];
                    mono[f] = sum * scale;
                }
            }
            else if (format.BitsPerSample == 24)
            {
                float scale = 1f / (8388608f * channels);
                for (int f = 0; f < frameCount; f++)
                {
                    long sum = 0;
                    int baseOffset = f * 3 * channels;
                    for (int c = 0; c < channels; c++)
                    {
                        int offset = baseOffset + c * 3;
                        int sample = buffer[offset] | (buffer[offset + 1] << 8) | ((sbyte)buffer[offset + 2] << 16);
                        sum += sample;
                    }
                    mono[f] = sum * scale;
                }
            }
            else if (format.BitsPerSample == 32)
            {
                var ints = MemoryMarshal.Cast<byte, int>(buffer[..(frameCount * 4 * channels)]);
                double scale = 1.0 / (2147483648.0 * channels);
                for (int f = 0; f < frameCount; f++)
                {
                    double sum = 0;
                    int baseIdx = f * channels;
                    for (int c = 0; c < channels; c++) sum += ints[baseIdx + c];
                    mono[f] = (float)(sum * scale);
                }
            }
            else
            {
                return 0;
            }

            if (format.SampleRate == TargetRate)
            {
                if (rentedMono is not null)
                {
                    int copyLen = Math.Min(frameCount, destination.Length);
                    mono[..copyLen].CopyTo(destination);
                    return copyLen;
                }
                return frameCount;
            }

            double ratio = (double)format.SampleRate / TargetRate;
            int outLen = Math.Min(destination.Length, Math.Max(1, (int)Math.Round(frameCount / ratio)));

            if (format.SampleRate > TargetRate)
            {
                // Anti-aliased decimation with cached 15-tap Blackman-windowed sinc low-pass filter (~7.2 kHz cutoff)
                var kernel = GetLowPassKernel(format.SampleRate);
                if (format.SampleRate % TargetRate == 0)
                {
                    int step = format.SampleRate / TargetRate;
                    for (int i = 0; i < outLen; i++)
                    {
                        int center = Math.Min(i * step, frameCount - 1);
                        destination[i] = ApplyFirAt(mono, center, kernel);
                    }
                }
                else
                {
                    for (int i = 0; i < outLen; i++)
                    {
                        double srcPos = i * ratio;
                        int idx = Math.Min((int)srcPos, frameCount - 1);
                        double frac = srcPos - idx;
                        float s0 = ApplyFirAt(mono, idx, kernel);
                        if (idx + 1 < frameCount)
                        {
                            float s1 = ApplyFirAt(mono, idx + 1, kernel);
                            destination[i] = (float)(s0 * (1.0 - frac) + s1 * frac);
                        }
                        else
                        {
                            destination[i] = s0;
                        }
                    }
                }
            }
            else
            {
                // Upsampling (< 16 kHz -> 16 kHz): linear interpolation
                for (int i = 0; i < outLen; i++)
                {
                    double srcPos = i * ratio;
                    int idx = (int)srcPos;
                    double frac = srcPos - idx;
                    if (idx + 1 < frameCount)
                    {
                        destination[i] = (float)(mono[idx] * (1.0 - frac) + mono[idx + 1] * frac);
                    }
                    else
                    {
                        destination[i] = mono[Math.Min(idx, frameCount - 1)];
                    }
                }
            }

            return outLen;
        }
        finally
        {
            if (rentedMono is not null)
                System.Buffers.ArrayPool<float>.Shared.Return(rentedMono);
        }
    }

    private static float[] GetLowPassKernel(int sampleRate)
    {
        return LowPassKernelCache.GetOrAdd(sampleRate, static rate =>
        {
            // Cutoff at 7.0 kHz (safely below 8.0 kHz Nyquist for 16 kHz output)
            double fc = Math.Min(7000.0, TargetRate * 0.4375) / rate;
            var kernel = new float[FirTaps];
            double sum = 0;
            for (int n = 0; n < FirTaps; n++)
            {
                int k = n - FirHalfWidth;
                double sinc = k == 0
                    ? 2.0 * fc
                    : Math.Sin(2.0 * Math.PI * fc * k) / (Math.PI * k);
                // Blackman window for >58 dB stopband attenuation
                double w = 0.42 - 0.5 * Math.Cos(2.0 * Math.PI * n / (FirTaps - 1))
                                + 0.08 * Math.Cos(4.0 * Math.PI * n / (FirTaps - 1));
                double coeff = sinc * w;
                kernel[n] = (float)coeff;
                sum += coeff;
            }
            if (sum > 0)
            {
                for (int n = 0; n < FirTaps; n++) kernel[n] = (float)(kernel[n] / sum);
            }
            return kernel;
        });
    }

    private static float ApplyFirAt(ReadOnlySpan<float> mono, int center, float[] kernel)
    {
        int len = mono.Length;
        float acc = 0;
        for (int n = 0; n < FirTaps; n++)
        {
            int idx = center + n - FirHalfWidth;
            if (idx < 0) idx = 0;
            else if (idx >= len) idx = len - 1;
            acc += mono[idx] * kernel[n];
        }
        return acc;
    }
}

/// <summary>
/// Exact port of Sout's AudioRecognitionPreprocessor and AudioChunker.
/// </summary>
public static class AudioRecognitionPreprocessor
{
    public const int SampleRate = 16000;
    private const float MinPeakForGain = 0.003f;
    private const float TargetRms = 0.035f;
    private const float TargetPeak = 0.85f;
    private const float MaxGain = 32.0f;
    private const float MinGain = 1.2f;

    public static float[] Prepare(float[] samples, bool appendTrailingSilenceForParakeet = false)
    {
        if (samples.Length == 0) return samples;

        float peak = 0f;
        double sumSq = 0.0;
        for (int i = 0; i < samples.Length; i++)
        {
            float abs = Math.Abs(samples[i]);
            if (abs > peak) peak = abs;
            sumSq += samples[i] * (double)samples[i];
        }
        float rms = (float)Math.Sqrt(sumSq / samples.Length);

        float gain = 1.0f;
        if (peak >= MinPeakForGain && rms < TargetRms && rms > 1e-6f)
        {
            float rmsGain = TargetRms / rms;
            float peakGain = TargetPeak / peak;
            float candidate = Math.Min(Math.Min(rmsGain, peakGain), MaxGain);
            if (candidate >= MinGain)
            {
                gain = candidate;
            }
        }

        int trailing = appendTrailingSilenceForParakeet ? (int)(SampleRate * 0.4) : 0;
        if (Math.Abs(gain - 1.0f) < 1e-4f && trailing == 0)
        {
            return samples;
        }

        var output = new float[samples.Length + trailing];
        for (int i = 0; i < samples.Length; i++)
        {
            output[i] = Math.Clamp(samples[i] * gain, -1.0f, 1.0f);
        }
        return output;
    }
}

public static class AudioChunker
{
    private const int WindowSamples = 1600; // 100ms at 16 kHz
    private const int SearchWindowSamples = 80000; // 5s at 16 kHz

    public static IReadOnlyList<float[]> Split(float[] samples, int maxChunkSamples)
    {
        if (samples.Length <= maxChunkSamples || maxChunkSamples <= WindowSamples)
        {
            return new[] { samples };
        }

        var chunks = new List<float[]>();
        int start = 0;
        while (start < samples.Length)
        {
            int remaining = samples.Length - start;
            if (remaining <= maxChunkSamples)
            {
                var tail = new float[remaining];
                Array.Copy(samples, start, tail, 0, remaining);
                chunks.Add(tail);
                break;
            }

            int hardEnd = start + maxChunkSamples;
            int searchStart = Math.Max(start + WindowSamples, hardEnd - SearchWindowSamples);
            int bestCut = hardEnd;
            double lowestRms = double.MaxValue;

            for (int pos = searchStart; pos + WindowSamples <= hardEnd; pos += WindowSamples)
            {
                double sumSq = 0;
                for (int i = 0; i < WindowSamples; i++)
                {
                    double s = samples[pos + i];
                    sumSq += s * s;
                }
                double rms = Math.Sqrt(sumSq / WindowSamples);
                if (rms < lowestRms)
                {
                    lowestRms = rms;
                    bestCut = pos + WindowSamples / 2;
                }
            }

            int len = bestCut - start;
            var chunk = new float[len];
            Array.Copy(samples, start, chunk, 0, len);
            chunks.Add(chunk);
            start = bestCut;
        }

        return chunks;
    }
}
