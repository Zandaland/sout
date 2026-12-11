using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sout.Core.SpeechModels;

public enum AsrModelFamily
{
    NemoTransducer,
    Moonshine,
    SenseVoice,
    Whisper,
    TranscribeCppGguf
}

public sealed record SpeechLanguage(string Code, string ShortCode, string Name);

public static class SpeechLanguages
{
    public static IReadOnlyList<SpeechLanguage> Common { get; } = new List<SpeechLanguage>
    {
        new("en", "EN", "English"),
        new("fr", "FR", "French"),
        new("ar", "AR", "Arabic"),
        new("es", "ES", "Spanish"),
        new("de", "DE", "German"),
        new("it", "IT", "Italian"),
        new("pt", "PT", "Portuguese"),
        new("nl", "NL", "Dutch"),
        new("ja", "JA", "Japanese"),
        new("zh", "ZH", "Chinese"),
        new("ko", "KO", "Korean"),
        new("ru", "RU", "Russian"),
        new("pl", "PL", "Polish"),
        new("hi", "HI", "Hindi"),
        new("tr", "TR", "Turkish"),
        new("uk", "UK", "Ukrainian"),
        new("vi", "VI", "Vietnamese"),
        new("sv", "SV", "Swedish"),
        new("cs", "CS", "Czech"),
        new("el", "EL", "Greek"),
        new("id", "ID", "Indonesian"),
        new("th", "TH", "Thai")
    };

    public static string NormalizeCode(string code)
    {
        if (string.IsNullOrWhiteSpace(code)) return "en";
        var c = code.Trim().ToLowerInvariant();
        var dash = c.IndexOf('-');
        if (dash > 0) c = c[..dash];
        return c;
    }

    public static string GetShortCode(string code)
    {
        var norm = NormalizeCode(code);
        var match = Common.FirstOrDefault(l => l.Code == norm);
        return match?.ShortCode ?? norm.ToUpperInvariant();
    }

    public static string GetDisplayName(string code)
    {
        var norm = NormalizeCode(code);
        var match = Common.FirstOrDefault(l => l.Code == norm);
        return match?.Name ?? norm.ToUpperInvariant();
    }
}

public sealed record LanguageGrade(string Label, int Tier, double? ErrorPercent)
{
    public bool IsSupported => Tier > 0;
}

public static class AccuracyGrading
{
    public static LanguageGrade FromErrorPercent(double? errorPercent, bool isLanguageSupported)
    {
        if (errorPercent is double err)
        {
            return err switch
            {
                <= 3.8 => new("A", 5, err),
                <= 5.0 => new("A−", 5, err),
                <= 6.5 => new("B+", 4, err),
                <= 8.5 => new("B", 4, err),
                <= 10.0 => new("B−", 4, err),
                <= 13.0 => new("C+", 3, err),
                <= 16.0 => new("C", 3, err),
                <= 20.0 => new("C−", 3, err),
                <= 30.0 => new("D", 2, err),
                _ => new("F", 1, err)
            };
        }

        return isLanguageSupported
            ? new("•", 2, null)
            : new("—", 0, null);
    }

    public static int SpeedBars(double speedAccelerated, double speedCpu)
    {
        double s = speedAccelerated > 0 ? speedAccelerated : speedCpu;
        if (s <= 0) return 3;
        return s switch
        {
            >= 15.0 => 4,
            >= 7.5 => 3,
            >= 3.0 => 2,
            _ => 1
        };
    }
}

public sealed record AsrModelManifest(
    string TokensFile,
    string? EncoderFile = null,
    string? DecoderFile = null,
    string? JoinerFile = null,
    string? PreprocessorFile = null,
    string? UncachedDecoderFile = null,
    string? CachedDecoderFile = null,
    string? SingleModelFile = null
)
{
    public IReadOnlyList<string> RequiredFiles =>
        new[]
        {
            TokensFile, EncoderFile, DecoderFile, JoinerFile,
            PreprocessorFile, UncachedDecoderFile, CachedDecoderFile, SingleModelFile
        }
        .Where(f => !string.IsNullOrWhiteSpace(f))
        .Cast<string>()
        .ToList();
}

public sealed record AsrModelEntry(
    string Id,
    string DisplayName,
    string Summary,
    string Languages,
    string SpeedLabel,
    string QualityLabel,
    AsrModelFamily Family,
    long EstimatedSizeBytes,
    string DirectoryName,
    string ArchiveUrl,
    AsrModelManifest Manifest,
    bool IsRecommended = false,
    string? HuggingFaceRepo = null,
    bool SupportsStreaming = false,
    IReadOnlyList<string>? SupportedLanguageCodes = null,
    IReadOnlyDictionary<string, double>? LanguageErrors = null,
    double SpeedAccelerated = 0,
    double SpeedCpu = 0
)
{
    public bool SupportsLivePreview =>
        SupportsStreaming || Family is AsrModelFamily.NemoTransducer or AsrModelFamily.Moonshine or AsrModelFamily.SenseVoice;

    public int SpeedBarCount => AccuracyGrading.SpeedBars(SpeedAccelerated, SpeedCpu);

    public bool SupportsLanguage(string code)
    {
        var norm = SpeechLanguages.NormalizeCode(code);
        if (SupportedLanguageCodes is { Count: > 0 })
            return SupportedLanguageCodes.Any(c => SpeechLanguages.NormalizeCode(c) == norm);
        if (LanguageErrors is not null && LanguageErrors.ContainsKey(norm))
            return true;
        return false;
    }

    public LanguageGrade GetGradeForLanguage(string code)
    {
        var norm = SpeechLanguages.NormalizeCode(code);
        double? err = null;
        if (LanguageErrors is not null)
        {
            if (LanguageErrors.TryGetValue(norm, out var exact))
                err = exact;
            else
            {
                var prefixed = LanguageErrors.FirstOrDefault(kv => SpeechLanguages.NormalizeCode(kv.Key) == norm);
                if (!string.IsNullOrEmpty(prefixed.Key)) err = prefixed.Value;
            }
        }
        return AccuracyGrading.FromErrorPercent(err, SupportsLanguage(norm));
    }

    public double? AverageErrorForLanguages(IReadOnlyList<string> codes)
    {
        if (codes.Count == 0) return null;
        var vals = new List<double>();
        foreach (var c in codes)
        {
            var g = GetGradeForLanguage(c);
            if (!g.IsSupported) return null;
            vals.Add(g.ErrorPercent ?? 18.0);
        }
        return vals.Count > 0 ? vals.Average() : null;
    }

    public string FormattedSize
    {
        get
        {
            double mb = EstimatedSizeBytes / (1024.0 * 1024.0);
            if (mb >= 1024.0) return $"{mb / 1024.0:0.0} GB";
            return $"{mb:0} MB";
        }
    }
}

public static class AsrModelCatalog
{
    private const string SherpaBase = "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/";

    public const string DefaultModelId = "cohere-transcribe-2.0-nano";

    private static readonly Dictionary<string, string> LegacyAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["cohereTranscribe2Gguf"] = "cohere-transcribe-2.0",
        ["parakeetV3Gguf"] = "parakeet-tdt-0.6b-v3",
        ["whisperLargeV3TurboGguf"] = "whisper-large-v3-turbo",
        ["parakeetV2English"] = "parakeet-tdt-0.6b-v2",
        ["senseVoiceSmall"] = "SenseVoiceSmall",
        ["whisperSmall"] = "whisper-small",
        ["whisperMedium"] = "whisper-medium"
    };

    private sealed class CatalogItem
    {
        [JsonPropertyName("id")] public string Id { get; set; } = "";
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("description")] public string Description { get; set; } = "";
        [JsonPropertyName("repository")] public string Repository { get; set; } = "";
        [JsonPropertyName("quant")] public string Quant { get; set; } = "Q8_0";
        [JsonPropertyName("filename")] public string Filename { get; set; } = "";
        [JsonPropertyName("size")] public long Size { get; set; }
        [JsonPropertyName("streaming")] public bool Streaming { get; set; }
        [JsonPropertyName("languages")] public List<string> Languages { get; set; } = new();
        [JsonPropertyName("accuracy")] public Dictionary<string, double> Accuracy { get; set; } = new();
        [JsonPropertyName("speedAccelerated")] public double SpeedAccelerated { get; set; }
        [JsonPropertyName("speedCpu")] public double SpeedCpu { get; set; }
    }

    public static IReadOnlyList<AsrModelEntry> Entries { get; } = LoadCatalog();

    private static IReadOnlyList<AsrModelEntry> LoadCatalog()
    {
        var list = new List<AsrModelEntry>();
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            var resName = asm.GetManifestResourceNames()
                .FirstOrDefault(n => n.EndsWith("model-catalog.json", StringComparison.OrdinalIgnoreCase));

            if (resName is not null)
            {
                using var stream = asm.GetManifestResourceStream(resName)!;
                using var reader = new StreamReader(stream);
                var json = reader.ReadToEnd();
                var items = JsonSerializer.Deserialize<List<CatalogItem>>(json);
                if (items is not null)
                {
                    foreach (var item in items)
                    {
                        var normLangs = item.Languages
                            .Select(SpeechLanguages.NormalizeCode)
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .ToList();

                        var accDict = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                        foreach (var (k, v) in item.Accuracy)
                        {
                            var nk = SpeechLanguages.NormalizeCode(k);
                            if (!accDict.ContainsKey(nk)) accDict[nk] = v;
                        }

                        var langLabel = normLangs.Count == 1
                            ? SpeechLanguages.GetDisplayName(normLangs[0])
                            : $"{normLangs.Count} languages";

                        var bars = AccuracyGrading.SpeedBars(item.SpeedAccelerated, item.SpeedCpu);
                        var speedLabel = bars switch
                        {
                            >= 4 => "Very Fast",
                            3 => "Fast",
                            2 => "Moderate",
                            _ => "Slow"
                        };

                        var url = $"https://huggingface.co/{item.Repository}/resolve/main/{item.Filename}";
                        list.Add(new AsrModelEntry(
                            Id: item.Id,
                            DisplayName: item.Name,
                            Summary: item.Description,
                            Languages: langLabel,
                            SpeedLabel: speedLabel,
                            QualityLabel: item.Quant,
                            Family: AsrModelFamily.TranscribeCppGguf,
                            EstimatedSizeBytes: item.Size,
                            DirectoryName: item.Id.ToLowerInvariant(),
                            ArchiveUrl: url,
                            Manifest: new AsrModelManifest(item.Filename),
                            IsRecommended: item.Id is "cohere-transcribe-2.0-nano" or "cohere-transcribe-2.0",
                            HuggingFaceRepo: item.Repository,
                            SupportsStreaming: item.Streaming,
                            SupportedLanguageCodes: normLangs,
                            LanguageErrors: accDict,
                            SpeedAccelerated: item.SpeedAccelerated,
                            SpeedCpu: item.SpeedCpu
                        ));
                    }
                }
            }
        }
        catch
        {
            // Fallback below ensures catalog is never empty
        }

        // Keep CPU ONNX fallback for machines without transcribe.dll
        list.Add(new AsrModelEntry(
            Id: "parakeetV3",
            DisplayName: "Parakeet TDT 0.6B v3 (ONNX)",
            Summary: "Built-in CPU ONNX fallback. Works without transcribe.dll on any Windows PC",
            Languages: "25 European languages",
            SpeedLabel: "Fast",
            QualityLabel: "ONNX",
            Family: AsrModelFamily.NemoTransducer,
            EstimatedSizeBytes: 680L * 1024 * 1024,
            DirectoryName: "sherpa-onnx-nemo-parakeet-tdt-0.6b-v3-int8",
            ArchiveUrl: SherpaBase + "sherpa-onnx-nemo-parakeet-tdt-0.6b-v3-int8.tar.bz2",
            Manifest: new("tokens.txt", EncoderFile: "encoder.int8.onnx", DecoderFile: "decoder.int8.onnx", JoinerFile: "joiner.int8.onnx"),
            SupportedLanguageCodes: new[] { "en", "fr", "de", "es", "it", "pt", "nl", "pl", "ru", "uk", "sv", "cs", "el", "ro", "hu", "bg", "hr", "sk", "da", "fi", "et", "lt", "lv", "mt", "sl" },
            LanguageErrors: new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
            {
                ["en"] = 4.6, ["fr"] = 6.2, ["de"] = 5.4, ["es"] = 4.5, ["it"] = 4.8,
                ["pt"] = 5.9, ["nl"] = 6.7, ["pl"] = 7.4, ["ru"] = 7.1
            },
            SpeedAccelerated: 18.0,
            SpeedCpu: 11.0
        ));

        return list;
    }

    public static AsrModelEntry? FindById(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        var direct = Entries.FirstOrDefault(e => e.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (direct is not null) return direct;

        if (LegacyAliases.TryGetValue(id, out var mapped))
            return Entries.FirstOrDefault(e => e.Id.Equals(mapped, StringComparison.OrdinalIgnoreCase));

        return null;
    }

    public static AsrModelEntry DefaultModel =>
        FindById(DefaultModelId) ?? Entries[0];

    public static AsrModelEntry Default => DefaultModel;

    public static AsrModelEntry RecommendForLanguages(IReadOnlyList<string>? preferredLanguages)
    {
        var langs = NormalizeUserLanguages(preferredLanguages);
        var ranked = RankForLanguages(langs);
        var recommended = ranked.FirstOrDefault(r => r.Badge == "Recommended")?.Model;
        return recommended ?? ranked.FirstOrDefault()?.Model ?? DefaultModel;
    }

    public static IReadOnlyList<string> NormalizeUserLanguages(IReadOnlyList<string>? preferredLanguages)
    {
        if (preferredLanguages is null || preferredLanguages.Count == 0)
            return new[] { "en" };

        var norm = preferredLanguages
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(SpeechLanguages.NormalizeCode)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return norm.Count > 0 ? norm : new[] { "en" };
    }

    public sealed record RankedModel(AsrModelEntry Model, double AverageError, string? Badge);

    public static IReadOnlyList<RankedModel> RankForLanguages(IReadOnlyList<string> userLanguages, bool ggufAvailable = true)
    {
        var langs = NormalizeUserLanguages(userLanguages);

        var candidates = Entries
            .Where(m => ggufAvailable || m.Family != AsrModelFamily.TranscribeCppGguf)
            .Select(m => (Model: m, AvgErr: m.AverageErrorForLanguages(langs)))
            .Where(x => x.AvgErr.HasValue)
            .OrderBy(x => x.AvgErr!.Value)
            .ThenByDescending(x => x.Model.SpeedBarCount)
            .ToList();

        if (candidates.Count == 0)
        {
            return Entries
                .Where(m => ggufAvailable || m.Family != AsrModelFamily.TranscribeCppGguf)
                .Select(m => new RankedModel(m, 99.0, null))
                .ToList();
        }

        // Top balanced fast+accurate pick gets "Recommended", highest raw accuracy gets "More accurate"
        var mostAccurateId = candidates[0].Model.Id;
        var fastPick = candidates
            .Where(c => c.Model.SpeedBarCount >= 4 && c.AvgErr!.Value <= candidates[0].AvgErr!.Value + 3.0)
            .OrderBy(c => c.AvgErr!.Value + (c.Model.EstimatedSizeBytes / (1024.0 * 1024.0 * 1024.0)) * 0.8)
            .FirstOrDefault();
        var recommendedId = fastPick.Model?.Id ?? mostAccurateId;

        return candidates.Select(c =>
        {
            string? badge = null;
            if (c.Model.Id == recommendedId) badge = "Recommended";
            else if (c.Model.Id == mostAccurateId) badge = "More accurate";
            else if (c.AvgErr!.Value <= candidates[0].AvgErr!.Value + 0.6 && c.Model.EstimatedSizeBytes > 1_000_000_000) badge = "More accurate";
            return new RankedModel(c.Model, c.AvgErr!.Value, badge);
        }).ToList();
    }
}
