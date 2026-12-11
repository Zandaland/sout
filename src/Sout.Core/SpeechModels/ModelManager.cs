using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Sout.Core.Shared;

namespace Sout.Core.SpeechModels;

public sealed record ModelDownloadProgress(
    string ModelId,
    double Fraction,
    long DownloadedBytes,
    long TotalBytes,
    string Stage
);

public sealed class ModelManager
{
    private readonly AppPaths _paths;
    private readonly AppLogger _logger;
    private readonly HttpClient _http;
    private readonly Dictionary<string, string> _linkedModelPaths = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>
    /// Memoised ResolveModelPath results. GGUF resolution walks Sout's models directory and
    /// the local HuggingFace cache, so caching avoids redundant disk scans per catalog entry.
    /// Invalidated whenever installs/links change.
    /// </summary>
    private readonly Dictionary<string, string?> _resolvedCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _resolvedGate = new();

    public ModelManager(AppPaths paths, AppLogger logger, HttpClient? httpClient = null)
    {
        _paths = paths;
        _logger = logger;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        LoadLinkedPaths();
    }

    private void InvalidateResolvedCache()
    {
        lock (_resolvedGate)
        {
            _resolvedCache.Clear();
        }
    }

    private string LinkedPathsFile => Path.Combine(_paths.ModelsDirectory, "linked-models.json");

    private void LoadLinkedPaths()
    {
        try
        {
            if (!File.Exists(LinkedPathsFile)) return;
            var json = File.ReadAllText(LinkedPathsFile);
            var map = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            if (map is null) return;
            foreach (var (k, v) in map)
            {
                if (!string.IsNullOrWhiteSpace(v)) _linkedModelPaths[k] = v;
            }
        }
        catch { }
    }

    private void SaveLinkedPaths()
    {
        try
        {
            Directory.CreateDirectory(_paths.ModelsDirectory);
            var json = System.Text.Json.JsonSerializer.Serialize(_linkedModelPaths, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(LinkedPathsFile, json);
        }
        catch { }
    }

    public void LinkLocalModel(string modelId, string path)
    {
        _linkedModelPaths[modelId] = path;
        SaveLinkedPaths();
        InvalidateResolvedCache();
        _logger.Info("ModelManager", $"Linked local model {modelId} -> {path}");
    }

    public void UnlinkLocalModel(string modelId)
    {
        if (_linkedModelPaths.Remove(modelId))
        {
            SaveLinkedPaths();
            InvalidateResolvedCache();
            _logger.Info("ModelManager", $"Unlinked local model {modelId}");
        }
    }

    public string GetModelDirectory(AsrModelEntry entry) =>
        Path.Combine(_paths.ModelsDirectory, entry.DirectoryName);

    public string? ResolveModelPath(AsrModelEntry entry)
    {
        lock (_resolvedGate)
        {
            if (_resolvedCache.TryGetValue(entry.Id, out var cached)) return cached;
        }

        var resolved = ResolveModelPathUncached(entry);
        lock (_resolvedGate)
        {
            _resolvedCache[entry.Id] = resolved;
        }
        return resolved;
    }

    private string? ResolveModelPathUncached(AsrModelEntry entry)
    {
        if (entry.Family == AsrModelFamily.TranscribeCppGguf)
        {
            if (_linkedModelPaths.TryGetValue(entry.Id, out var linked) && File.Exists(linked))
                return linked;

            var localFile = Path.Combine(GetModelDirectory(entry), entry.Manifest.TokensFile);
            if (File.Exists(localFile))
                return localFile;

            // Check any .gguf inside the model's local directory (e.g. different quant)
            var localDir = GetModelDirectory(entry);
            if (Directory.Exists(localDir))
            {
                var anyLocal = Directory.GetFiles(localDir, "*.gguf").FirstOrDefault();
                if (anyLocal is not null) return anyLocal;
            }

            // Reuse standard local HuggingFace hub cache when already downloaded
            if (!string.IsNullOrWhiteSpace(entry.HuggingFaceRepo))
            {
                var hfFolder = "models--" + entry.HuggingFaceRepo.Replace("/", "--");
                var cached = TranscribeCppEngine.FindCachedGgufModel("*.gguf", hfFolder);
                if (cached is not null) return cached;
            }

            return null;
        }

        if (_linkedModelPaths.TryGetValue(entry.Id, out var linkedDir) && Directory.Exists(linkedDir))
        {
            if (entry.Manifest.RequiredFiles.All(f => File.Exists(Path.Combine(linkedDir, f))))
                return linkedDir;
        }

        var dir = GetModelDirectory(entry);
        if (Directory.Exists(dir) && entry.Manifest.RequiredFiles.All(f => File.Exists(Path.Combine(dir, f))))
            return dir;

        return null;
    }

    public bool IsExternalModel(AsrModelEntry entry)
    {
        var resolved = ResolveModelPath(entry);
        if (resolved is null) return false;
        var root = Path.GetFullPath(_paths.ModelsDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return !Path.GetFullPath(resolved).StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }

    public bool IsInstalled(AsrModelEntry entry)
    {
        if (entry.Family == AsrModelFamily.TranscribeCppGguf)
        {
            return TranscribeCppEngine.IsRuntimeAvailable && ResolveModelPath(entry) is not null;
        }
        return ResolveModelPath(entry) is not null;
    }

    public IReadOnlyList<AsrModelEntry> ListInstalled() =>
        AsrModelCatalog.Entries.Where(IsInstalled).ToList();

    public long GetInstalledSizeBytes(AsrModelEntry entry)
    {
        var resolved = ResolveModelPath(entry);
        if (resolved is null) return 0;
        try
        {
            if (File.Exists(resolved)) return new FileInfo(resolved).Length;
            if (Directory.Exists(resolved))
                return Directory.EnumerateFiles(resolved, "*", SearchOption.AllDirectories)
                    .Sum(f => new FileInfo(f).Length);
        }
        catch { }
        return 0;
    }

    public bool HasSufficientDiskSpace(AsrModelEntry entry)
    {
        try
        {
            var root = Path.GetPathRoot(_paths.ModelsDirectory);
            if (string.IsNullOrEmpty(root)) return true;
            var drive = new DriveInfo(root);
            return drive.AvailableFreeSpace >= entry.EstimatedSizeBytes * 2;
        }
        catch
        {
            return true;
        }
    }

    public async Task DownloadAsync(
        AsrModelEntry entry,
        IProgress<ModelDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(_paths.ModelsDirectory);

        if (!HasSufficientDiskSpace(entry))
        {
            throw new IOException($"Not enough disk space to download {entry.DisplayName}. Need at least {entry.EstimatedSizeBytes * 2 / (1024 * 1024)} MB free.");
        }

        var stagingRoot = Path.Combine(_paths.ModelsDirectory, $".{entry.DirectoryName}-staging-{Guid.NewGuid():N}");
        bool isDirectGguf = entry.Family == AsrModelFamily.TranscribeCppGguf;
        var archiveFile = Path.Combine(stagingRoot, isDirectGguf ? entry.Manifest.TokensFile : "model.tar.bz2");
        Directory.CreateDirectory(stagingRoot);

        try
        {
            _logger.Info("ModelManager", $"Downloading {entry.Id} from {entry.ArchiveUrl}");
            progress?.Report(new ModelDownloadProgress(entry.Id, 0.0, 0, entry.EstimatedSizeBytes, "Downloading..."));

            using (var response = await _http.GetAsync(entry.ArchiveUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken))
            {
                response.EnsureSuccessStatusCode();
                var totalBytes = response.Content.Headers.ContentLength ?? entry.EstimatedSizeBytes;
                await using var netStream = await response.Content.ReadAsStreamAsync(cancellationToken);
                await using var fileStream = File.Create(archiveFile);

                var buffer = new byte[128 * 1024];
                long downloaded = 0;
                int read;
                var lastReport = DateTime.UtcNow;

                while ((read = await netStream.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    downloaded += read;
                    if ((DateTime.UtcNow - lastReport).TotalMilliseconds >= 120)
                    {
                        double maxFrac = isDirectGguf ? 0.98 : 0.85;
                        double frac = totalBytes > 0 ? Math.Clamp((double)downloaded / totalBytes * maxFrac, 0, maxFrac) : 0;
                        progress?.Report(new ModelDownloadProgress(entry.Id, frac, downloaded, totalBytes, "Downloading..."));
                        lastReport = DateTime.UtcNow;
                    }
                }
            }

            cancellationToken.ThrowIfCancellationRequested();

            string extractedDir;
            if (isDirectGguf)
            {
                extractedDir = Path.Combine(stagingRoot, entry.DirectoryName);
                Directory.CreateDirectory(extractedDir);
                File.Move(archiveFile, Path.Combine(extractedDir, entry.Manifest.TokensFile));
            }
            else
            {
                progress?.Report(new ModelDownloadProgress(entry.Id, 0.88, entry.EstimatedSizeBytes, entry.EstimatedSizeBytes, "Extracting..."));
                await ExtractTarBz2Async(archiveFile, stagingRoot, cancellationToken);

                extractedDir = Path.Combine(stagingRoot, entry.DirectoryName);
                if (!Directory.Exists(extractedDir))
                {
                    // Some archives might extract directly or under a single nested directory
                    var subDirs = Directory.GetDirectories(stagingRoot);
                    if (subDirs.Length == 1) extractedDir = subDirs[0];
                }
            }

            foreach (var required in entry.Manifest.RequiredFiles)
            {
                if (!File.Exists(Path.Combine(extractedDir, required)))
                {
                    throw new InvalidDataException($"Extracted model is missing required file: {required}");
                }
            }

            var liveDir = GetModelDirectory(entry);
            var backupDir = Path.Combine(_paths.ModelsDirectory, $".{entry.DirectoryName}-backup-{Guid.NewGuid():N}");

            try
            {
                if (Directory.Exists(liveDir))
                {
                    Directory.Move(liveDir, backupDir);
                }
                Directory.Move(extractedDir, liveDir);
                if (Directory.Exists(backupDir))
                {
                    TryDeleteDirectory(backupDir);
                }
            }
            catch
            {
                if (!Directory.Exists(liveDir) && Directory.Exists(backupDir))
                {
                    Directory.Move(backupDir, liveDir);
                }
                throw;
            }

            progress?.Report(new ModelDownloadProgress(entry.Id, 1.0, entry.EstimatedSizeBytes, entry.EstimatedSizeBytes, "Ready"));
            InvalidateResolvedCache();
            _logger.Info("ModelManager", $"Installed model {entry.Id} at {liveDir}");
        }
        finally
        {
            TryDeleteDirectory(stagingRoot);
        }
    }

    public void Delete(AsrModelEntry entry)
    {
        if (IsExternalModel(entry))
        {
            UnlinkLocalModel(entry.Id);
            return;
        }
        var dir = GetModelDirectory(entry);
        if (Directory.Exists(dir))
        {
            TryDeleteDirectory(dir);
            _logger.Info("ModelManager", $"Deleted model {entry.Id}");
        }
        InvalidateResolvedCache();
    }

    private static async Task ExtractTarBz2Async(string archivePath, string destinationDir, CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "tar.exe",
            Arguments = $"-xjf \"{archivePath}\" -C \"{destinationDir}\"",
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start Windows tar.exe");
        // Drain stdout and stderr concurrently with WaitForExitAsync to prevent OS pipe buffer deadlocks (>4 KB).
        var stdoutTask = proc.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = proc.StandardError.ReadToEndAsync(cancellationToken);
        await Task.WhenAll(proc.WaitForExitAsync(cancellationToken), stdoutTask, stderrTask).ConfigureAwait(false);
        if (proc.ExitCode != 0)
        {
            var err = await stderrTask.ConfigureAwait(false);
            throw new IOException($"tar.exe extraction failed (exit {proc.ExitCode}): {err}");
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch { }
    }
}
