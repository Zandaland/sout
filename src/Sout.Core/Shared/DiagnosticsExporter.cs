using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Sout.Core.App;
using Sout.Core.SpeechModels;

namespace Sout.Core.Shared;

/// <summary>
/// Exports a privacy-safe, redacted diagnostics ZIP bundle containing system/GPU info,
/// audio input devices, active model metadata, and redacted logs — strictly excluding
/// secrets, API keys, transcripts, and recordings.
/// </summary>
public static partial class DiagnosticsExporter
{
    private static readonly JsonSerializerOptions PrettyJson = new() { WriteIndented = true };

    [GeneratedRegex(@"(?i)(Bearer\s+)[A-Za-z0-9._\-]{8,}", RegexOptions.Compiled)]
    private static partial Regex BearerRegex();

    [GeneratedRegex(@"\b(sk|gsk|pk|rk)-[A-Za-z0-9_\-]{12,}\b", RegexOptions.Compiled)]
    private static partial Regex PrefixKeyRegex();

    [GeneratedRegex(@"\bAIza[0-9A-Za-z\-_]{20,}\b", RegexOptions.Compiled)]
    private static partial Regex GoogleKeyRegex();

    [GeneratedRegex(@"(?i)((?:api[_-]?key|token|secret|password|authorization)\s*[:=]\s*[""']?)([^\s""',;}{]{6,})", RegexOptions.Compiled)]
    private static partial Regex KeyValueSecretRegex();

    public static string RedactSecrets(string input)
    {
        if (string.IsNullOrEmpty(input)) return input;
        var s = BearerRegex().Replace(input, "$1[REDACTED]");
        s = PrefixKeyRegex().Replace(s, "[REDACTED_KEY]");
        s = GoogleKeyRegex().Replace(s, "[REDACTED_KEY]");
        s = KeyValueSecretRegex().Replace(s, "$1[REDACTED]");
        return s;
    }

    public static string ExportZip(AppState state, string? outputZipPath = null)
    {
        var destPath = string.IsNullOrWhiteSpace(outputZipPath)
            ? Path.Combine(
                state.Paths.LogsDirectory,
                $"Sout-Diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.zip")
            : outputZipPath;

        var destDir = Path.GetDirectoryName(destPath);
        if (!string.IsNullOrWhiteSpace(destDir))
            Directory.CreateDirectory(destDir);

        if (File.Exists(destPath))
            File.Delete(destPath);

        using var archive = ZipFile.Open(destPath, ZipArchiveMode.Create);

        // 1. System, hardware, and non-secret app metadata
        HardwareAccelerationInfo? hw = null;
        try { hw = HardwareAccelerationDetector.Detect(); } catch { }

        var activeModel = AsrModelCatalog.FindById(state.GeneralSettings.SelectedAsrModelId) ?? AsrModelCatalog.Default;
        var systemInfo = new
        {
            exportedAtUtc = DateTimeOffset.UtcNow,
            appVersion = AppState.AppVersion,
            osDescription = RuntimeInformation.OSDescription,
            osArchitecture = RuntimeInformation.OSArchitecture.ToString(),
            processArchitecture = RuntimeInformation.ProcessArchitecture.ToString(),
            frameworkDescription = RuntimeInformation.FrameworkDescription,
            processorCount = Environment.ProcessorCount,
            hardwareAcceleration = hw is null ? null : new
            {
                hw.AdapterName,
                hw.Vendor,
                hw.HasCuda,
                hw.HasVulkan,
                hw.HasLocalGgufRuntime,
                hw.BackendLabel
            },
            activeModel = new
            {
                id = activeModel.Id,
                name = activeModel.DisplayName,
                family = activeModel.Family.ToString(),
                installed = state.Models.IsInstalled(activeModel),
                size = activeModel.FormattedSize
            },
            settingsSummary = new
            {
                appearance = state.GeneralSettings.Appearance.ToString(),
                accent = state.GeneralSettings.AccentColor.ToString(),
                micaEnabled = state.GeneralSettings.EnableWindowsMica,
                pillPosition = state.GeneralSettings.PillPosition.ToString(),
                hidePillWhenIdle = state.GeneralSettings.HideFloatingIndicatorWhenIdle,
                clickThroughWhenIdle = state.GeneralSettings.ClickThroughPillWhenIdle,
                hideInFullscreen = state.GeneralSettings.HidePillInFullscreenApps,
                livePreview = state.GeneralSettings.LiveTranscriptionPreviewEnabled,
                soundFeedback = state.GeneralSettings.SoundFeedbackEnabled,
                cliAccessEnabled = state.GeneralSettings.CommandLineAccessEnabled,
                magicFormatEnabled = state.LlmSettings.Enabled,
                magicFormatProvider = state.LlmSettings.Provider.ToString(),
                activeDictationLanguage = state.GeneralSettings.ActiveDictationLanguage
            }
        };

        WriteJsonEntry(archive, "system-info.json", systemInfo);

        // 2. WASAPI input devices
        var devices = new List<object>();
        try
        {
            foreach (var d in state.AudioDevices.ListInputDevices())
            {
                devices.Add(new { d.Id, d.Name, d.IsDefault });
            }
        }
        catch (Exception ex)
        {
            devices.Add(new { error = ex.Message });
        }
        WriteJsonEntry(archive, "audio-devices.json", devices);

        // 3. Redacted log files (strictly *.log, never secrets.dat, history.json, meetings.json, or audio)
        if (Directory.Exists(state.Paths.LogsDirectory))
        {
            foreach (var logFile in Directory.EnumerateFiles(state.Paths.LogsDirectory, "*.log")
                         .OrderByDescending(File.GetLastWriteTimeUtc)
                         .Take(5))
            {
                try
                {
                    using var fs = new FileStream(logFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using var sr = new StreamReader(fs, Encoding.UTF8);
                    var raw = sr.ReadToEnd();
                    var redacted = RedactSecrets(raw);

                    var entry = archive.CreateEntry($"logs/{Path.GetFileName(logFile)}", CompressionLevel.Optimal);
                    using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
                    writer.Write(redacted);
                }
                catch
                {
                    // Skip unreadable log files cleanly.
                }
            }
        }

        return destPath;
    }

    private static void WriteJsonEntry(ZipArchive archive, string entryName, object payload)
    {
        var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(JsonSerializer.Serialize(payload, PrettyJson));
    }
}
