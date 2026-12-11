using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Sout.Core.Shared;

namespace Sout.Core.SpeechModels;

/// <summary>
/// Dynamic P/Invoke wrapper around the bundled transcribe.dll (transcribe.cpp C ABI)
/// for running local GGUF speech models such as Cohere Transcribe 2.0.
/// </summary>
public sealed class TranscribeCppEngine : IDisposable
{
    private const uint LoadLibrarySearchDllLoadDir = 0x00000100;
    private const uint LoadLibrarySearchDefaultDirs = 0x00001000;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryExW(string lpLibFileName, IntPtr hFile, uint dwFlags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetDllDirectoryW(string? lpPathName);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int InitBackendsDelegate(IntPtr artifactDirUtf8);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int InitBackendsDefaultDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int OpenDelegate(IntPtr modelPathUtf8, IntPtr loadParams, IntPtr sessionParams, out IntPtr outSession);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int RunDelegate(IntPtr session, [In] float[] pcm, int nSamples, IntPtr runParams);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr FullTextDelegate(IntPtr session);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void SessionFreeDelegate(IntPtr session);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr StatusStringDelegate(int status);

    private static readonly object LibraryGate = new();
    private static IntPtr _libraryHandle;
    private static bool _backendsInitialized;
    private static string? _loadedDllPath;

    private static InitBackendsDelegate? _initBackends;
    private static InitBackendsDefaultDelegate? _initBackendsDefault;
    private static OpenDelegate? _open;
    private static RunDelegate? _run;
    private static FullTextDelegate? _fullText;
    private static SessionFreeDelegate? _sessionFree;
    private static StatusStringDelegate? _statusString;

    private IntPtr _session;

    /// <summary>
    /// Native RID folder that matches the running process. The GGUF runtime (transcribe.dll + ggml)
    /// is currently only bundled for x64, so ARM64 processes must never probe the x64 folder.
    /// </summary>
    public static string NativeRuntimeFolder => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.Arm64 => "win-arm64",
        Architecture.X86 => "win-x86",
        _ => "win-x64"
    };

    public static string? FindRuntimeDll()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "runtimes", NativeRuntimeFolder, "native", "transcribe.dll"),
            Path.Combine(AppContext.BaseDirectory, "transcribe.dll"),
            Path.Combine(localAppData, "Sout", "runtime", "transcribe.dll")
        };

        // Legacy layouts: only usable when the process architecture matches the payload.
        if (RuntimeInformation.ProcessArchitecture == Architecture.X64)
        {
            candidates.Add(Path.Combine(AppContext.BaseDirectory, "runtimes", "win-x64", "native", "transcribe.dll"));
        }

        return candidates.FirstOrDefault(File.Exists);
    }

    public static string? FindCachedGgufModel(string filePattern, string? huggingFaceRepoFolder = null)
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var roots = new List<string>();
        if (!string.IsNullOrWhiteSpace(huggingFaceRepoFolder))
        {
            roots.Add(Path.Combine(userProfile, ".cache", "huggingface", "hub", huggingFaceRepoFolder, "snapshots"));
        }
        else
        {
            roots.Add(Path.Combine(userProfile, ".cache", "huggingface", "hub"));
        }

        foreach (var root in roots)
        {
            if (!Directory.Exists(root)) continue;
            try
            {
                var gguf = Directory.EnumerateFiles(root, filePattern, SearchOption.AllDirectories)
                    .Select(p => new FileInfo(p))
                    .Where(fi => fi.Length > 10 * 1024 * 1024)
                    .OrderByDescending(fi => fi.Length)
                    .FirstOrDefault();

                if (gguf is not null) return gguf.FullName;
            }
            catch { }
        }

        return null;
    }

    public static bool IsRuntimeAvailable => FindRuntimeDll() is not null;

    private static void EnsureLibraryLoaded(AppLogger logger)
    {
        lock (LibraryGate)
        {
            if (_libraryHandle != IntPtr.Zero && _backendsInitialized)
                return;

            var dllPath = FindRuntimeDll()
                ?? throw new FileNotFoundException($"Sout's bundled transcribe.dll runtime was not found under runtimes\\{NativeRuntimeFolder}\\native\\.");

            var dllDir = Path.GetDirectoryName(dllPath)!;

            if (_libraryHandle == IntPtr.Zero)
            {
                // Add the bundled runtime directory so ggml.dll and Vulkan/CPU backend DLLs resolve cleanly
                SetDllDirectoryW(dllDir);
                _libraryHandle = LoadLibraryExW(dllPath, IntPtr.Zero, LoadLibrarySearchDllLoadDir | LoadLibrarySearchDefaultDirs);
                if (_libraryHandle == IntPtr.Zero)
                {
                    _libraryHandle = NativeLibrary.Load(dllPath);
                }

                _loadedDllPath = dllPath;
                _initBackends = GetExport<InitBackendsDelegate>("transcribe_init_backends");
                _initBackendsDefault = GetExport<InitBackendsDefaultDelegate>("transcribe_init_backends_default");
                _open = GetExport<OpenDelegate>("transcribe_open");
                _run = GetExport<RunDelegate>("transcribe_run");
                _fullText = GetExport<FullTextDelegate>("transcribe_full_text");
                _sessionFree = GetExport<SessionFreeDelegate>("transcribe_session_free");
                _statusString = GetExport<StatusStringDelegate>("transcribe_status_string");
            }

            if (!_backendsInitialized)
            {
                int status = _initBackendsDefault!();
                if (status != 0)
                {
                    using var dirPtr = Utf8Ptr.From(dllDir);
                    status = _initBackends!(dirPtr.Pointer);
                }
                if (status != 0)
                {
                    throw new InvalidOperationException($"transcribe_init_backends failed: {FormatStatus(status)}");
                }
                _backendsInitialized = true;
                logger.Info("TranscribeCpp", $"Initialized transcribe.dll backends from {_loadedDllPath}");
            }
        }
    }

    private static T GetExport<T>(string name) where T : Delegate
    {
        var ptr = NativeLibrary.GetExport(_libraryHandle, name);
        return Marshal.GetDelegateForFunctionPointer<T>(ptr);
    }

    private static string FormatStatus(int status)
    {
        try
        {
            if (_statusString is not null)
            {
                var ptr = _statusString(status);
                if (ptr != IntPtr.Zero)
                {
                    return $"{Marshal.PtrToStringUTF8(ptr)} ({status})";
                }
            }
        }
        catch { }
        return $"status={status}";
    }

    public static TranscribeCppEngine Load(string ggufModelPath, AppLogger logger)
    {
        if (!File.Exists(ggufModelPath))
            throw new FileNotFoundException($"GGUF model file not found: {ggufModelPath}");

        EnsureLibraryLoaded(logger);

        using var pathPtr = Utf8Ptr.From(ggufModelPath);
        int status = _open!(pathPtr.Pointer, IntPtr.Zero, IntPtr.Zero, out var session);
        if (status != 0 || session == IntPtr.Zero)
        {
            throw new InvalidOperationException($"Failed to load GGUF model '{Path.GetFileName(ggufModelPath)}': {FormatStatus(status)}");
        }

        logger.Info("TranscribeCpp", $"Loaded GGUF model {ggufModelPath}");
        return new TranscribeCppEngine { _session = session };
    }

    public string Transcribe(float[] pcm16kMono)
    {
        if (_session == IntPtr.Zero)
            throw new ObjectDisposedException(nameof(TranscribeCppEngine));
        if (pcm16kMono.Length == 0)
            return string.Empty;

        int status = _run!(_session, pcm16kMono, pcm16kMono.Length, IntPtr.Zero);
        if (status != 0)
        {
            throw new InvalidOperationException($"transcribe_run failed: {FormatStatus(status)}");
        }

        var textPtr = _fullText!(_session);
        return textPtr == IntPtr.Zero ? string.Empty : (Marshal.PtrToStringUTF8(textPtr)?.Trim() ?? string.Empty);
    }

    public void Dispose()
    {
        if (_session != IntPtr.Zero)
        {
            try { _sessionFree?.Invoke(_session); } catch { }
            _session = IntPtr.Zero;
        }
    }

    private readonly struct Utf8Ptr : IDisposable
    {
        public IntPtr Pointer { get; }

        private Utf8Ptr(IntPtr ptr) => Pointer = ptr;

        public static Utf8Ptr From(string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            var ptr = Marshal.AllocHGlobal(bytes.Length + 1);
            Marshal.Copy(bytes, 0, ptr, bytes.Length);
            Marshal.WriteByte(ptr, bytes.Length, 0);
            return new Utf8Ptr(ptr);
        }

        public void Dispose()
        {
            if (Pointer != IntPtr.Zero) Marshal.FreeHGlobal(Pointer);
        }
    }
}
