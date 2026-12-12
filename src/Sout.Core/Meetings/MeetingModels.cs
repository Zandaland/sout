using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Sout.Core.Settings;

namespace Sout.Core.Meetings;

public enum MeetingStatus
{
    Recording,
    Paused,
    Finishing,
    Summarizing,
    Done,
    SummaryFailed,
    NoSpeech,
    Interrupted,
    NotTranscribed
}

public enum MeetingTrack
{
    Them,
    You
}

public sealed record MeetingPause(double StartSeconds, double EndSeconds);

public sealed record MeetingSegment(
    Guid Id,
    MeetingTrack Track,
    long AudioStartSample,
    long AudioEndSample,
    string Text,
    string? SpeakerLabel = null
)
{
    public string EffectiveSpeakerLabel(bool hasCallTrack)
    {
        if (!string.IsNullOrWhiteSpace(SpeakerLabel)) return SpeakerLabel!;
        if (!hasCallTrack) return string.Empty;
        return Track == MeetingTrack.You ? "You" : "Them";
    }
}

public sealed class MeetingRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Title { get; set; } = "New Meeting";
    public string TitleSource { get; set; } = "placeholder"; // placeholder | generated | user
    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset? EndedAt { get; set; }
    public bool HasCallTrack { get; set; }
    public string? CallAppName { get; set; }
    public MeetingStatus Status { get; set; } = MeetingStatus.Recording;
    public string TemplateId { get; set; } = "general";
    public List<MeetingPause> Pauses { get; set; } = new();
    public bool CallPlayedOnSpeakers { get; set; }
    public string? TranscriptFailure { get; set; }
    public string? SummaryFailure { get; set; }
    public string? SummaryEngine { get; set; }
    public DateTimeOffset? TranscriptEditedAt { get; set; }
    public DateTimeOffset? SummaryEditedAt { get; set; }

    public TimeSpan Duration => (EndedAt ?? DateTimeOffset.Now) - StartedAt;
}

public sealed class MeetingTemplate
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Instructions { get; set; } = "";
    public bool IsBuiltIn { get; set; }

    public static IReadOnlyList<MeetingTemplate> BuiltIns { get; } = new List<MeetingTemplate>
    {
        new()
        {
            Id = "general",
            Name = "General",
            IsBuiltIn = true,
            Instructions = "Produce a concise markdown summary with these exact headings:\n## Overview\n## Decisions\n## Action items\n## Dates and numbers\n## Open questions"
        },
        new()
        {
            Id = "one-on-one",
            Name = "1:1",
            IsBuiltIn = true,
            Instructions = "Produce a concise markdown summary for a 1:1 with these exact headings:\n## Overview\n## Updates\n## Feedback\n## Action items\n## Dates and numbers"
        },
        new()
        {
            Id = "stand-up",
            Name = "Stand-up",
            IsBuiltIn = true,
            Instructions = "Produce a crisp stand-up summary (each bullet under 15 words) with these exact headings:\n## Done\n## Next\n## Blockers\n## Dates and numbers"
        },
        new()
        {
            Id = "action-items",
            Name = "Decisions & Actions",
            IsBuiltIn = true,
            Instructions = "Extract concrete outcomes from the meeting with these exact headings:\n## Decisions\n## Action items\nFormat every action item as a markdown checkbox: `- [ ] Owner — Task (due date if mentioned)`.\n## Key quotes\n## Open questions"
        },
        new()
        {
            Id = "interview",
            Name = "Interview",
            IsBuiltIn = true,
            Instructions = "Produce a structured interview summary with these exact headings:\n## Overview\n## Questions and answers\n## Strengths\n## Concerns\n## Next steps\n## Dates and numbers"
        }
    };
}

public sealed class MeetingTemplateStore
{
    private readonly JsonFileStore<List<MeetingTemplate>> _store;

    public MeetingTemplateStore(string path)
    {
        _store = new JsonFileStore<List<MeetingTemplate>>(path);
    }

    public IReadOnlyList<MeetingTemplate> List()
    {
        var custom = _store.Load();
        var merged = new Dictionary<string, MeetingTemplate>(StringComparer.OrdinalIgnoreCase);
        foreach (var b in MeetingTemplate.BuiltIns) merged[b.Id] = b;
        foreach (var c in custom) merged[c.Id] = c;
        return merged.Values.ToList();
    }

    public MeetingTemplate Find(string? id)
    {
        var list = List();
        return list.FirstOrDefault(t => t.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
            ?? MeetingTemplate.BuiltIns[0];
    }

    public void SaveOverride(MeetingTemplate template)
    {
        var custom = _store.Load();
        custom.RemoveAll(t => t.Id.Equals(template.Id, StringComparison.OrdinalIgnoreCase));
        custom.Add(template);
        _store.Save(custom);
    }
}

public sealed class MeetingStore
{
    private readonly string _meetingsDir;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };
    private static readonly JsonSerializerOptions LineJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    public MeetingStore(string meetingsDir)
    {
        _meetingsDir = meetingsDir;
        Directory.CreateDirectory(_meetingsDir);
    }

    public string GetMeetingFolder(Guid id) => Path.Combine(_meetingsDir, id.ToString("D").ToLowerInvariant());
    public string GetYouWavPath(Guid id) => Path.Combine(GetMeetingFolder(id), "you.wav");
    public string GetThemWavPath(Guid id) => Path.Combine(GetMeetingFolder(id), "them.wav");

    public HashSet<Guid> LoadHighlights(Guid id)
    {
        var path = Path.Combine(GetMeetingFolder(id), "highlights.json");
        if (!File.Exists(path)) return new();
        try { return JsonSerializer.Deserialize<HashSet<Guid>>(File.ReadAllText(path)) ?? new(); }
        catch (JsonException) { return new(); }
    }

    public void SaveHighlights(Guid id, HashSet<Guid> highlights)
    {
        var path = Path.Combine(GetMeetingFolder(id), "highlights.json");
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(highlights));
        File.Move(path + ".tmp", path, overwrite: true);
    }

    public void SaveRecord(MeetingRecord record)
    {
        var dir = GetMeetingFolder(record.Id);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "meeting.json");
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(record, JsonOptions), Encoding.UTF8);
        File.Move(temp, path, overwrite: true);
    }

    public MeetingRecord? LoadRecord(Guid id)
    {
        var path = Path.Combine(GetMeetingFolder(id), "meeting.json");
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<MeetingRecord>(File.ReadAllText(path, Encoding.UTF8), JsonOptions);
        }
        catch { return null; }
    }

    public IReadOnlyList<MeetingRecord> ListRecords()
    {
        if (!Directory.Exists(_meetingsDir)) return Array.Empty<MeetingRecord>();
        var list = new List<MeetingRecord>();
        foreach (var dir in Directory.GetDirectories(_meetingsDir))
        {
            var meta = Path.Combine(dir, "meeting.json");
            if (!File.Exists(meta)) continue;
            try
            {
                var rec = JsonSerializer.Deserialize<MeetingRecord>(File.ReadAllText(meta, Encoding.UTF8), JsonOptions);
                if (rec is not null) list.Add(rec);
            }
            catch { }
        }
        return list.OrderByDescending(m => m.StartedAt).ToList();
    }

    public MeetingRecord? FindByPrefix(string idOrPrefix)
    {
        var records = ListRecords();
        if (idOrPrefix.Equals("latest", StringComparison.OrdinalIgnoreCase) ||
            idOrPrefix.Equals("last", StringComparison.OrdinalIgnoreCase))
        {
            return records.FirstOrDefault();
        }
        return records.FirstOrDefault(r => r.Id.ToString("D").StartsWith(idOrPrefix, StringComparison.OrdinalIgnoreCase));
    }

    public void SaveSegments(Guid id, IEnumerable<MeetingSegment> segments)
    {
        var dir = GetMeetingFolder(id);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "segments.jsonl");
        var sb = new StringBuilder();
        foreach (var seg in segments)
        {
            sb.AppendLine(JsonSerializer.Serialize(seg, LineJsonOptions));
        }
        var temp = path + ".tmp";
        File.WriteAllText(temp, sb.ToString(), Encoding.UTF8);
        File.Move(temp, path, overwrite: true);
    }

    public int RenameSpeaker(Guid id, string oldLabel, string newLabel)
    {
        if (string.IsNullOrWhiteSpace(oldLabel) || string.IsNullOrWhiteSpace(newLabel)) return 0;
        var trimmedOld = oldLabel.Trim();
        var trimmedNew = newLabel.Trim();
        var segments = LoadSegments(id);
        int updated = 0;
        var next = new List<MeetingSegment>(segments.Count);
        foreach (var seg in segments)
        {
            var current = seg.EffectiveSpeakerLabel(hasCallTrack: true);
            if (string.Equals(current, trimmedOld, StringComparison.OrdinalIgnoreCase))
            {
                next.Add(seg with { SpeakerLabel = trimmedNew });
                updated++;
            }
            else
            {
                next.Add(seg);
            }
        }
        if (updated > 0)
        {
            SaveSegments(id, next);
        }
        return updated;
    }

    public List<MeetingSegment> LoadSegments(Guid id)
    {
        var path = Path.Combine(GetMeetingFolder(id), "segments.jsonl");
        if (!File.Exists(path)) return new();
        var list = new List<MeetingSegment>();
        foreach (var line in File.ReadLines(path, Encoding.UTF8))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                var seg = JsonSerializer.Deserialize<MeetingSegment>(line, LineJsonOptions);
                if (seg is not null) list.Add(seg);
            }
            catch { }
        }
        return list;
    }

    public string LoadNotes(Guid id)
    {
        var path = Path.Combine(GetMeetingFolder(id), "notes.txt");
        return File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : "";
    }

    public void SaveNotes(Guid id, string notes)
    {
        var dir = GetMeetingFolder(id);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "notes.txt"), notes ?? "", Encoding.UTF8);
    }

    public string LoadSummary(Guid id)
    {
        var path = Path.Combine(GetMeetingFolder(id), "summary.md");
        return File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : "";
    }

    public void SaveSummary(Guid id, string summary)
    {
        var dir = GetMeetingFolder(id);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "summary.md"), summary ?? "", Encoding.UTF8);
    }

    public void DeleteMeeting(Guid id)
    {
        var dir = GetMeetingFolder(id);
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
    }

    public void ApplyAudioRetention(MeetingRecord record, MeetingAudioRetention retention)
    {
        if (record.Status is MeetingStatus.Recording or MeetingStatus.Paused or MeetingStatus.Finishing) return;
        bool shouldDelete = retention switch
        {
            MeetingAudioRetention.UntilTranscript => record.Status is MeetingStatus.Done or MeetingStatus.SummaryFailed or MeetingStatus.NoSpeech,
            MeetingAudioRetention.SevenDays => record.EndedAt.HasValue && (DateTimeOffset.Now - record.EndedAt.Value).TotalDays >= 7,
            MeetingAudioRetention.ThirtyDays => record.EndedAt.HasValue && (DateTimeOffset.Now - record.EndedAt.Value).TotalDays >= 30,
            _ => false
        };
        if (!shouldDelete) return;
        foreach (var wav in new[] { GetYouWavPath(record.Id), GetThemWavPath(record.Id) })
        {
            if (File.Exists(wav))
            {
                try { File.Delete(wav); } catch { }
            }
        }
    }
}

public static class MeetingTranscriptFormatter
{
    public const int SampleRate = 16000;
    private const long EchoWindowSamples = 24000; // +-1.5s
    private const double EchoShareThreshold = 0.6;

    public static List<MeetingSegment> FilterEcho(IReadOnlyList<MeetingSegment> segments, bool callPlayedOnSpeakers)
    {
        var sorted = segments.OrderBy(s => s.AudioStartSample).ThenBy(s => s.Track).ToList();
        if (!callPlayedOnSpeakers) return sorted;

        var themSegments = sorted.Where(s => s.Track == MeetingTrack.Them).ToList();
        var filtered = new List<MeetingSegment>(sorted.Count);

        foreach (var seg in sorted)
        {
            if (seg.Track == MeetingTrack.You)
            {
                var youWords = ExtractLowerWords(seg.Text);
                if (youWords.Count > 0)
                {
                    var nearbyThemWords = new HashSet<string>(
                        themSegments
                            .Where(t => t.AudioEndSample >= seg.AudioStartSample - EchoWindowSamples &&
                                        t.AudioStartSample <= seg.AudioEndSample + EchoWindowSamples)
                            .SelectMany(t => ExtractLowerWords(t.Text)));

                    int matched = youWords.Count(w => nearbyThemWords.Contains(w));
                    if ((double)matched / youWords.Count >= EchoShareThreshold)
                    {
                        continue; // Drop speaker echo
                    }
                }
            }
            filtered.Add(seg);
        }
        return filtered;
    }

    public static string FormatTurns(IReadOnlyList<MeetingSegment> segments, bool hasCallTrack)
    {
        if (segments.Count == 0) return string.Empty;
        var sorted = segments.OrderBy(s => s.AudioStartSample).ThenBy(s => s.Track).ToList();
        var sb = new StringBuilder();
        MeetingTrack? currentTrack = null;
        string? currentSpeaker = null;
        long turnStartSample = 0;
        var turnText = new StringBuilder();

        void Flush()
        {
            if (turnText.Length == 0 || currentTrack is null) return;
            var ts = FormatTimestamp(turnStartSample / (double)SampleRate);
            if (!string.IsNullOrWhiteSpace(currentSpeaker))
            {
                sb.AppendLine($"[{ts}] {currentSpeaker}: {turnText.ToString().Trim()}");
            }
            else
            {
                sb.AppendLine($"[{ts}] {turnText.ToString().Trim()}");
            }
            turnText.Clear();
        }

        foreach (var seg in sorted)
        {
            if (string.IsNullOrWhiteSpace(seg.Text)) continue;
            var speaker = seg.EffectiveSpeakerLabel(hasCallTrack);
            if (currentTrack != seg.Track || !string.Equals(currentSpeaker, speaker, StringComparison.Ordinal))
            {
                Flush();
                currentTrack = seg.Track;
                currentSpeaker = speaker;
                turnStartSample = seg.AudioStartSample;
            }
            if (turnText.Length > 0) turnText.Append(' ');
            turnText.Append(seg.Text.Trim());
        }
        Flush();
        return sb.ToString().TrimEnd();
    }

    public static string FormatTimestamp(double seconds)
    {
        var ts = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours}:{ts.Minutes:00}:{ts.Seconds:00}"
            : $"{ts.Minutes:00}:{ts.Seconds:00}";
    }

    public static string BuildSafeExportFileName(MeetingRecord record)
    {
        var datePrefix = record.StartedAt.LocalDateTime.ToString("yyyy-MM-dd");
        var safeTitle = string.Concat(record.Title.Where(c => !Path.GetInvalidFileNameChars().Contains(c))).Trim();
        if (string.IsNullOrWhiteSpace(safeTitle)) safeTitle = "Meeting";
        return $"{datePrefix} {safeTitle}.md";
    }

    public static string ExportMarkdown(MeetingRecord record, string summary, string notes, IReadOnlyList<MeetingSegment> segments)
    {
        var sb = new StringBuilder();
        sb.AppendLine("---");
        sb.AppendLine($"title: \"{record.Title.Replace("\"", "\\\"")}\"");
        sb.AppendLine($"date: {record.StartedAt.LocalDateTime:yyyy-MM-dd HH:mm}");
        sb.AppendLine($"duration: \"{FormatTimestamp(record.Duration.TotalSeconds)}\"");
        if (!string.IsNullOrWhiteSpace(record.CallAppName))
        {
            sb.AppendLine($"app: \"{record.CallAppName.Replace("\"", "\\\"")}\"");
        }
        sb.AppendLine("tags: [meeting, sout]");
        sb.AppendLine("---");
        sb.AppendLine();
        sb.AppendLine($"# {record.Title}");
        sb.AppendLine();
        if (!string.IsNullOrWhiteSpace(summary))
        {
            sb.AppendLine(summary.Trim());
            sb.AppendLine();
        }
        if (!string.IsNullOrWhiteSpace(notes))
        {
            sb.AppendLine("## Notes");
            sb.AppendLine(notes.Trim());
            sb.AppendLine();
        }
        var turns = FormatTurns(segments, record.HasCallTrack);
        if (!string.IsNullOrWhiteSpace(turns))
        {
            sb.AppendLine("## Transcript");
            sb.AppendLine(turns);
        }
        return sb.ToString().TrimEnd() + "\n";
    }

    private static List<string> ExtractLowerWords(string text) =>
        text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(w => w.Trim('.', ',', '!', '?', ';', ':', '"', '\'').ToLowerInvariant())
            .Where(w => w.Length > 0)
            .ToList();
}
