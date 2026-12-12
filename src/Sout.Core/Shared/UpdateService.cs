using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Sout.Core.Shared;

public sealed record UpdateReleaseInfo(
    string VersionTag,
    string ReleaseUrl,
    string? InstallerDownloadUrl,
    string? ReleaseNotes,
    string? ChecksumsDownloadUrl = null);

public sealed record UpdateInstallResult(
    bool Succeeded,
    string? InstallerPath,
    bool ChecksumVerified,
    string Message);

public sealed record UpdateCheckResult(
    bool IsUpdateAvailable,
    string CurrentVersion,
    UpdateReleaseInfo? LatestRelease,
    string StatusMessage);

/// <summary>Architecture a release asset was built for, as hinted by its file name.</summary>
public enum UpdateAssetArchitecture
{
    Unknown,
    X86,
    X64,
    Arm64
}

public sealed record UpdateAsset(string Name, string Url);

/// <summary>
/// Lightweight GitHub Releases update checker for Sout.
/// </summary>
public sealed class UpdateService : IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public UpdateService(HttpClient? httpClient = null)
    {
        if (httpClient is not null)
        {
            _http = httpClient;
            _ownsHttp = false;
        }
        else
        {
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Sout", "1.0"));
            _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            _ownsHttp = true;
        }
    }

    /// <summary>Architecture this process runs as; releases ship a separate installer per architecture.</summary>
    public static Architecture CurrentArchitecture => RuntimeInformation.ProcessArchitecture;

    /// <summary>
    /// Reads the architecture out of a release asset name such as
    /// "Sout-Setup-0.1.4-beta-arm64.exe" or "Sout-Setup-0.1.4-beta.exe".
    /// </summary>
    public static UpdateAssetArchitecture DetectAssetArchitecture(string? assetName)
    {
        var name = (assetName ?? "").ToLowerInvariant();
        if (name.Length == 0) return UpdateAssetArchitecture.Unknown;
        if (name.Contains("arm64") || name.Contains("aarch64") || name.Contains("win-arm") || name.Contains("winarm"))
            return UpdateAssetArchitecture.Arm64;
        if (name.Contains("x64") || name.Contains("amd64") || name.Contains("x86_64") || name.Contains("win64"))
            return UpdateAssetArchitecture.X64;
        if (name.Contains("win32") || name.Contains("i386") || name.Contains("i686") || name.Contains("x86"))
            return UpdateAssetArchitecture.X86;
        return UpdateAssetArchitecture.Unknown;
    }

    public static UpdateAssetArchitecture ToAssetArchitecture(Architecture architecture) => architecture switch
    {
        Architecture.X86 => UpdateAssetArchitecture.X86,
        Architecture.X64 => UpdateAssetArchitecture.X64,
        Architecture.Arm64 => UpdateAssetArchitecture.Arm64,
        _ => UpdateAssetArchitecture.Unknown
    };

    public static string DescribeArchitecture(Architecture architecture) => architecture switch
    {
        Architecture.X86 => "32-bit (x86) Windows",
        Architecture.X64 => "64-bit (x64) Windows",
        Architecture.Arm64 => "Windows on ARM64",
        _ => "this PC's architecture"
    };

    /// <summary>
    /// Picks the installer matching <paramref name="architecture"/>. GitHub lists release
    /// assets sorted by name, so "Sout-Setup-&lt;version&gt;-arm64.exe" comes before the plain
    /// x64 setup; taking the first .exe hands an x64 PC the ARM64 installer, which aborts
    /// with "does not support the version of Windows your computer is running".
    /// Assets without an architecture hint are only used when nothing matches.
    /// </summary>
    public static string? SelectInstallerUrl(IEnumerable<UpdateAsset> assets, UpdateAssetArchitecture architecture)
    {
        string? exactMatch = null;
        string? unlabelled = null;

        foreach (var asset in assets)
        {
            if (string.IsNullOrWhiteSpace(asset.Url)) continue;
            if (!asset.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;

            var assetArch = DetectAssetArchitecture(asset.Name);
            if (assetArch == UpdateAssetArchitecture.Unknown)
            {
                unlabelled ??= asset.Url;
                continue;
            }

            if (architecture != UpdateAssetArchitecture.Unknown && assetArch == architecture)
                exactMatch ??= asset.Url;
        }

        return exactMatch ?? unlabelled;
    }

    public static bool IsNewerVersion(string currentVersion, string latestVersionTag)
    {
        if (!TryParseSemVer(currentVersion, out var cur) || !TryParseSemVer(latestVersionTag, out var lat))
            return false;
        return lat > cur;
    }

    public static bool TryParseSemVer(string? raw, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(raw)) return false;

        var clean = raw.Trim();
        if (clean.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            clean = clean[1..];

        var dashIdx = clean.IndexOf('-');
        if (dashIdx >= 0) clean = clean[..dashIdx];
        var plusIdx = clean.IndexOf('+');
        if (plusIdx >= 0) clean = clean[..plusIdx];

        var parts = clean.Split('.');
        if (parts.Length == 2 && int.TryParse(parts[0], out int maj) && int.TryParse(parts[1], out int min))
        {
            version = new Version(maj, min, 0);
            return true;
        }
        return Version.TryParse(clean, out version!);
    }

    public async Task<UpdateCheckResult> CheckForUpdatesAsync(
        string currentVersion,
        string? repoSlug,
        bool includePrereleases = false,
        CancellationToken cancellationToken = default)
    {
        var slug = (repoSlug ?? "").Trim().Trim('/');
        if (string.IsNullOrWhiteSpace(slug) || !slug.Contains('/'))
        {
            return new UpdateCheckResult(
                IsUpdateAvailable: false,
                CurrentVersion: currentVersion,
                LatestRelease: null,
                StatusMessage: "Set a GitHub repo (owner/repo) in Settings to check for releases.");
        }

        try
        {
            // Stable channel: /releases/latest (never a prerelease). Tip channel: scan the
            // release list newest-first and take the first stable-or-prerelease entry.
            var url = includePrereleases
                ? $"https://api.github.com/repos/{slug}/releases?per_page=10"
                : $"https://api.github.com/repos/{slug}/releases/latest";
            using var resp = await _http.GetAsync(url, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return new UpdateCheckResult(
                    IsUpdateAvailable: false,
                    CurrentVersion: currentVersion,
                    LatestRelease: null,
                    StatusMessage: $"Could not reach releases ({(int)resp.StatusCode}).");
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            var root = doc.RootElement;
            if (includePrereleases && root.ValueKind == JsonValueKind.Array)
            {
                foreach (var candidate in root.EnumerateArray())
                {
                    if (candidate.ValueKind != JsonValueKind.Object) continue;
                    if (candidate.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True) continue;
                    root = candidate.Clone();
                    break;
                }
            }

            var tag = root.TryGetProperty("tag_name", out var tProp) ? tProp.GetString() ?? "" : "";
            var htmlUrl = root.TryGetProperty("html_url", out var uProp) ? uProp.GetString() ?? "" : "";
            var body = root.TryGetProperty("body", out var bProp) ? bProp.GetString() : null;

            string? installerUrl = null;
            string? checksumsUrl = null;
            var assets = new List<UpdateAsset>();
            if (root.TryGetProperty("assets", out var assetsProp) && assetsProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assetsProp.EnumerateArray())
                {
                    var name = asset.TryGetProperty("name", out var nProp) ? nProp.GetString() ?? "" : "";
                    var dl = asset.TryGetProperty("browser_download_url", out var dProp) ? dProp.GetString() : null;
                    if (string.IsNullOrEmpty(dl)) continue;

                    assets.Add(new UpdateAsset(name, dl));
                    if (checksumsUrl is null &&
                        (name.Equals("checksums.txt", StringComparison.OrdinalIgnoreCase) ||
                         name.Contains("sha256", StringComparison.OrdinalIgnoreCase)))
                    {
                        checksumsUrl = dl;
                    }
                }
            }

            installerUrl = SelectInstallerUrl(assets, ToAssetArchitecture(CurrentArchitecture));

            var release = new UpdateReleaseInfo(tag, htmlUrl, installerUrl, body, checksumsUrl);
            bool newer = IsNewerVersion(currentVersion, tag);

            return new UpdateCheckResult(
                IsUpdateAvailable: newer,
                CurrentVersion: currentVersion,
                LatestRelease: release,
                StatusMessage: newer
                    ? $"Sout {tag} is available (you have v{currentVersion})."
                    : $"You're up to date (v{currentVersion}).");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult(
                IsUpdateAvailable: false,
                CurrentVersion: currentVersion,
                LatestRelease: null,
                StatusMessage: $"Update check failed: {ex.Message}");
        }
    }

    public static string? ParseSha256FromChecksums(string checksumsContent, string fileName)
    {
        if (string.IsNullOrWhiteSpace(checksumsContent) || string.IsNullOrWhiteSpace(fileName))
            return null;

        foreach (var rawLine in checksumsContent.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.Length < 64 || line.StartsWith('#')) continue;

            // Standard sha256sum format: "<64-hex>  <filename>" or "<64-hex> *<filename>"
            var parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;

            var hash = parts[0].Trim();
            if (hash.Length != 64 || !hash.All(Uri.IsHexDigit)) continue;

            var targetName = parts[^1].TrimStart('*');
            var targetFileName = Path.GetFileName(targetName);
            if (targetFileName.Equals(fileName, StringComparison.OrdinalIgnoreCase))
            {
                return hash.ToLowerInvariant();
            }
        }
        return null;
    }

    public static async Task<string> ComputeFileSha256Async(string filePath, CancellationToken cancellationToken = default)
    {
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        var hashBytes = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hashBytes).ToLowerInvariant();
    }

    public async Task<UpdateInstallResult> DownloadAndLaunchInstallerAsync(
        UpdateReleaseInfo release,
        IProgress<double>? progress = null,
        bool launchInstaller = true,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(release.InstallerDownloadUrl))
        {
            return new UpdateInstallResult(false, null, false,
                $"No Windows installer for {DescribeArchitecture(CurrentArchitecture)} was attached to this release.");
        }

        string fileName = "Sout-Setup.exe";
        if (Uri.TryCreate(release.InstallerDownloadUrl, UriKind.Absolute, out var uri))
        {
            var seg = Path.GetFileName(uri.LocalPath);
            if (!string.IsNullOrWhiteSpace(seg) && seg.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                fileName = seg;
        }

        var tempDir = Path.Combine(Path.GetTempPath(), "Sout-Update");
        Directory.CreateDirectory(tempDir);
        var destPath = Path.Combine(tempDir, fileName);
        var partPath = destPath + ".part";

        HttpClient? ownedDownloadClient = null;
        try
        {
            HttpClient downloadClient;
            if (_ownsHttp)
            {
                ownedDownloadClient = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
                ownedDownloadClient.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Sout", "1.0"));
                downloadClient = ownedDownloadClient;
            }
            else
            {
                downloadClient = _http;
            }

            using (var resp = await downloadClient.GetAsync(release.InstallerDownloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
            {
                if (!resp.IsSuccessStatusCode)
                {
                    return new UpdateInstallResult(false, null, false, $"Download failed ({(int)resp.StatusCode}).");
                }

                long? totalBytes = resp.Content.Headers.ContentLength;
                await using var input = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                await using var output = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

                var buffer = new byte[81920];
                long totalRead = 0;
                int read;
                while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    totalRead += read;
                    if (totalBytes is > 0)
                        progress?.Report(Math.Clamp((double)totalRead / totalBytes.Value, 0.0, 1.0));
                }
            }

            bool verified = false;
            if (!string.IsNullOrWhiteSpace(release.ChecksumsDownloadUrl))
            {
                var checksumsText = await downloadClient.GetStringAsync(release.ChecksumsDownloadUrl, cancellationToken).ConfigureAwait(false);
                var expected = ParseSha256FromChecksums(checksumsText, fileName);
                if (expected is not null)
                {
                    var actual = await ComputeFileSha256Async(partPath, cancellationToken).ConfigureAwait(false);
                    if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
                    {
                        try { File.Delete(partPath); } catch { }
                        return new UpdateInstallResult(false, null, false, "Installer SHA-256 verification failed. Update aborted.");
                    }
                    verified = true;
                }
            }

            File.Move(partPath, destPath, overwrite: true);
            progress?.Report(1.0);

            if (launchInstaller)
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = destPath,
                    Arguments = "/SILENT /CLOSEAPPLICATIONS /RESTARTAPPLICATIONS",
                    UseShellExecute = true
                });
            }

            return new UpdateInstallResult(
                true,
                destPath,
                verified,
                verified
                    ? "Update downloaded and verified. Setup is starting — Sout restarts when it finishes."
                    : "Update downloaded. Setup is starting — Sout restarts when it finishes.");
        }
        catch (OperationCanceledException)
        {
            try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
            throw;
        }
        catch (Exception ex)
        {
            try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
            return new UpdateInstallResult(false, null, false, $"Update failed: {ex.Message}");
        }
        finally
        {
            ownedDownloadClient?.Dispose();
        }
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}
