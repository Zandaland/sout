using System;
using System.IO;

namespace Sout.Core.Shared;

public sealed class AppPaths
{
    public string RootDirectory { get; }
    public string ModelsDirectory => Path.Combine(RootDirectory, "models");
    public string LlmDirectory => Path.Combine(RootDirectory, "llm");
    public string MeetingsDirectory => Path.Combine(RootDirectory, "meetings");
    public string PromptsDirectory => Path.Combine(RootDirectory, "prompts");
    public string AppPromptsDirectory => Path.Combine(PromptsDirectory, "apps");
    public string LogsDirectory => Path.Combine(RootDirectory, "logs");
    public string SecretsDirectory => Path.Combine(RootDirectory, "secrets");
    public string LogFilePath => Path.Combine(LogsDirectory, "app.log");
    public string GeneralSettingsPath => Path.Combine(RootDirectory, "settings.json");
    public string LlmSettingsPath => Path.Combine(RootDirectory, "llm-settings.json");
    public string MeetingSettingsPath => Path.Combine(RootDirectory, "meeting-settings.json");
    public string MeetingTemplatesPath => Path.Combine(RootDirectory, "meeting-templates.json");
    public string HistoryPath => Path.Combine(RootDirectory, "history.json");
    public string StatsPath => Path.Combine(RootDirectory, "stats.json");
    public string PipeName { get; }

    public AppPaths(string? customRoot = null, string? pipeName = null)
    {
        RootDirectory = string.IsNullOrWhiteSpace(customRoot)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Sout")
            : customRoot;
        PipeName = string.IsNullOrWhiteSpace(pipeName) ? "sout-control-v1" : pipeName;
    }

    public void EnsureDirectories()
    {
        Directory.CreateDirectory(RootDirectory);
        Directory.CreateDirectory(ModelsDirectory);
        Directory.CreateDirectory(LlmDirectory);
        Directory.CreateDirectory(MeetingsDirectory);
        Directory.CreateDirectory(PromptsDirectory);
        Directory.CreateDirectory(AppPromptsDirectory);
        Directory.CreateDirectory(LogsDirectory);
        Directory.CreateDirectory(SecretsDirectory);
    }

    public static string FindBundledAsset(string relativePath)
    {
        var baseDir = AppContext.BaseDirectory;
        var direct = Path.Combine(baseDir, "Assets", relativePath);
        if (File.Exists(direct)) return direct;
        var flat = Path.Combine(baseDir, relativePath);
        if (File.Exists(flat)) return flat;
        return direct;
    }
}
