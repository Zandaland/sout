using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;

namespace Sout.Core.Library;

public sealed class RecentResult
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Text { get; set; } = "";
    public string? RawText { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    public double DurationSeconds { get; set; }
    public bool WasLlmPolished { get; set; }
    public string? AppProcessName { get; set; }
    public string? AppDisplayName { get; set; }
    public string? ModelId { get; set; }

    public int WordCount => CountWords(Text);

    public static int CountWords(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        int count = 0;
        bool inLatinWord = false;
        foreach (var rune in text.EnumerateRunes())
        {
            if (IsCjkRune(rune))
            {
                if (inLatinWord)
                {
                    count++;
                    inLatinWord = false;
                }
                count++;
            }
            else if (Rune.IsLetterOrDigit(rune) || rune.Value == '\'' || rune.Value == '-')
            {
                inLatinWord = true;
            }
            else
            {
                if (inLatinWord)
                {
                    count++;
                    inLatinWord = false;
                }
            }
        }
        if (inLatinWord) count++;
        return count;
    }

    private static bool IsCjkRune(Rune r)
    {
        int v = r.Value;
        return (v >= 0x4E00 && v <= 0x9FFF) ||
               (v >= 0x3400 && v <= 0x4DBF) ||
               (v >= 0x3040 && v <= 0x30FF) ||
               (v >= 0xAC00 && v <= 0xD7AF);
    }
}

public sealed class HistoryStore
{
    public const int MaxRetainedItems = 10_000;
    private const int JournalCompactionThreshold = 200;

    private readonly string _path;
    private readonly string _journalPath;
    private readonly object _gate = new();
    private List<RecentResult> _items = new();
    private volatile IReadOnlyList<RecentResult> _snapshot = Array.Empty<RecentResult>();
    private int _journalEntries;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly JsonSerializerOptions CompactJsonOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public HistoryStore(string path)
    {
        _path = path;
        _journalPath = path + ".ndjson";
        Load();
    }

    public IReadOnlyList<RecentResult> Items => _snapshot;

    public RecentResult? Latest
    {
        get
        {
            var snap = _snapshot;
            return snap.Count > 0 ? snap[0] : null;
        }
    }

    public void Add(RecentResult item)
    {
        lock (_gate)
        {
            _items.Insert(0, item);
            bool trimmed = false;
            if (_items.Count > MaxRetainedItems)
            {
                _items.RemoveRange(MaxRetainedItems, _items.Count - MaxRetainedItems);
                trimmed = true;
            }
            RebuildSnapshotLocked();

            if (trimmed || _journalEntries >= JournalCompactionThreshold)
            {
                SaveFullLocked();
            }
            else
            {
                AppendJournalLocked(item);
            }
        }
    }

    public bool Update(Guid id, string newText, bool wasPolished)
    {
        lock (_gate)
        {
            var idx = _items.FindIndex(r => r.Id == id);
            if (idx < 0) return false;
            var current = _items[idx];
            current.RawText ??= current.Text;
            current.Text = newText;
            current.WasLlmPolished = wasPolished;
            RebuildSnapshotLocked();
            SaveFullLocked();
            return true;
        }
    }

    public bool Delete(Guid id)
    {
        lock (_gate)
        {
            var removed = _items.RemoveAll(r => r.Id == id) > 0;
            if (removed)
            {
                RebuildSnapshotLocked();
                SaveFullLocked();
            }
            return removed;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _items.Clear();
            RebuildSnapshotLocked();
            SaveFullLocked();
        }
    }

    public RecentResult? FindByPrefix(string idOrPrefix)
    {
        if (string.IsNullOrWhiteSpace(idOrPrefix)) return null;
        if (idOrPrefix.Equals("last", StringComparison.OrdinalIgnoreCase) ||
            idOrPrefix.Equals("latest", StringComparison.OrdinalIgnoreCase))
        {
            return Latest;
        }

        var snap = _snapshot;
        for (int i = 0; i < snap.Count; i++)
        {
            if (snap[i].Id.ToString("D").StartsWith(idOrPrefix, StringComparison.OrdinalIgnoreCase))
                return snap[i];
        }
        return null;
    }

    private void RebuildSnapshotLocked()
    {
        _snapshot = _items.Count == 0 ? Array.Empty<RecentResult>() : _items.ToArray();
    }

    private void Load()
    {
        lock (_gate)
        {
            var loaded = new List<RecentResult>();
            if (File.Exists(_path))
            {
                try
                {
                    var json = File.ReadAllText(_path);
                    var baseItems = JsonSerializer.Deserialize<List<RecentResult>>(json, JsonOptions);
                    if (baseItems is not null) loaded.AddRange(baseItems);
                }
                catch { }
            }

            bool hasJournal = false;
            if (File.Exists(_journalPath))
            {
                hasJournal = true;
                var seen = new HashSet<Guid>(loaded.Select(r => r.Id));
                try
                {
                    foreach (var line in File.ReadLines(_journalPath, Encoding.UTF8))
                    {
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        try
                        {
                            var entry = JsonSerializer.Deserialize<RecentResult>(line, CompactJsonOptions);
                            if (entry is not null && seen.Add(entry.Id))
                            {
                                loaded.Add(entry);
                                _journalEntries++;
                            }
                        }
                        catch
                        {
                            // Skip corrupt journal lines rather than failing startup
                        }
                    }
                }
                catch { }
            }

            loaded.Sort((a, b) => b.CreatedAt.CompareTo(a.CreatedAt));
            if (loaded.Count > MaxRetainedItems)
            {
                loaded.RemoveRange(MaxRetainedItems, loaded.Count - MaxRetainedItems);
            }
            _items = loaded;
            RebuildSnapshotLocked();

            if (hasJournal && _journalEntries >= JournalCompactionThreshold)
            {
                try { SaveFullLocked(); } catch { }
            }
        }
    }

    private void AppendJournalLocked(RecentResult item)
    {
        var dir = Path.GetDirectoryName(_journalPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var line = JsonSerializer.Serialize(item, CompactJsonOptions) + Environment.NewLine;
        File.AppendAllText(_journalPath, line, Encoding.UTF8);
        _journalEntries++;
    }

    private void SaveFullLocked()
    {
        var dir = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var json = JsonSerializer.Serialize(_items, JsonOptions);
        var temp = _path + ".tmp";
        File.WriteAllText(temp, json, Encoding.UTF8);
        File.Move(temp, _path, overwrite: true);

        if (File.Exists(_journalPath))
        {
            try { File.Delete(_journalPath); } catch { }
        }
        _journalEntries = 0;
    }
}

public sealed class DictationDayStats
{
    public int Sessions { get; set; }
    public int Words { get; set; }
    public double Seconds { get; set; }
}

public sealed class DictationStatsData
{
    public int Version { get; set; } = 1;
    public int LifetimeSessions { get; set; }
    public int LifetimeWords { get; set; }
    public double LifetimeSeconds { get; set; }
    public Dictionary<string, DictationDayStats> Days { get; set; } = new();
    public bool DidSeedFromHistory { get; set; }
}

public sealed record DailyWordCount(DateOnly Date, int Words);
public sealed record TopAppUsage(string ProcessName, string DisplayName, int Count);

public sealed class DictationStatsStore : IDisposable
{
    private const int RetainedDays = 400;
    private const double BaselineTypingWpm = 40.0;
    private readonly string _path;
    private readonly object _gate = new();
    private readonly System.Threading.Timer _saveTimer;
    private bool _dirty;
    private bool _disposed;
    private DictationStatsData _data = new();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public DictationStatsStore(string path)
    {
        _path = path;
        _saveTimer = new System.Threading.Timer(_ => Flush(), null, Timeout.Infinite, Timeout.Infinite);
        Load();
    }

    public int LifetimeSessions { get { lock (_gate) return _data.LifetimeSessions; } }
    public int LifetimeWords { get { lock (_gate) return _data.LifetimeWords; } }
    public double LifetimeSeconds { get { lock (_gate) return _data.LifetimeSeconds; } }

    public int AverageWpm
    {
        get
        {
            lock (_gate)
            {
                if (_data.LifetimeSeconds < 1.0 || _data.LifetimeWords <= 0) return 0;
                return (int)Math.Round(_data.LifetimeWords / (_data.LifetimeSeconds / 60.0));
            }
        }
    }

    public TimeSpan TimeSaved
    {
        get
        {
            lock (_gate)
            {
                var typingSeconds = (_data.LifetimeWords / BaselineTypingWpm) * 60.0;
                var saved = Math.Max(0.0, typingSeconds - _data.LifetimeSeconds);
                return TimeSpan.FromSeconds(saved);
            }
        }
    }

    public void Record(RecentResult result)
    {
        lock (_gate)
        {
            var words = result.WordCount;
            var secs = Math.Max(0.0, result.DurationSeconds);
            _data.LifetimeSessions++;
            _data.LifetimeWords += words;
            _data.LifetimeSeconds += secs;

            var key = DayKey(result.CreatedAt.LocalDateTime);
            if (!_data.Days.TryGetValue(key, out var day))
            {
                day = new DictationDayStats();
                _data.Days[key] = day;
            }
            day.Sessions++;
            day.Words += words;
            day.Seconds += secs;

            PruneOldDaysLocked();
            ScheduleSaveLocked();
        }
    }

    public void SeedFromHistoryIfNeeded(IEnumerable<RecentResult> history)
    {
        lock (_gate)
        {
            if (_data.DidSeedFromHistory) return;
            if (_data.LifetimeSessions == 0)
            {
                foreach (var item in history)
                {
                    var words = item.WordCount;
                    var secs = Math.Max(0.0, item.DurationSeconds);
                    _data.LifetimeSessions++;
                    _data.LifetimeWords += words;
                    _data.LifetimeSeconds += secs;
                    var key = DayKey(item.CreatedAt.LocalDateTime);
                    if (!_data.Days.TryGetValue(key, out var day))
                    {
                        day = new DictationDayStats();
                        _data.Days[key] = day;
                    }
                    day.Sessions++;
                    day.Words += words;
                    day.Seconds += secs;
                }
            }
            _data.DidSeedFromHistory = true;
            PruneOldDaysLocked();
            ScheduleSaveLocked();
        }
    }

    public int CurrentStreakDays(DateOnly? todayOverride = null)
    {
        lock (_gate)
        {
            var today = todayOverride ?? DateOnly.FromDateTime(DateTime.Now);
            var cursor = HasSessionsLocked(today) ? today : today.AddDays(-1);
            int streak = 0;
            while (HasSessionsLocked(cursor))
            {
                streak++;
                cursor = cursor.AddDays(-1);
            }
            return streak;
        }
    }

    public IReadOnlyList<DailyWordCount> DailyWordCounts(int days = 14, DateOnly? todayOverride = null)
    {
        lock (_gate)
        {
            var today = todayOverride ?? DateOnly.FromDateTime(DateTime.Now);
            var list = new List<DailyWordCount>(days);
            for (int i = days - 1; i >= 0; i--)
            {
                var date = today.AddDays(-i);
                var key = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                var words = _data.Days.TryGetValue(key, out var d) ? d.Words : 0;
                list.Add(new DailyWordCount(date, words));
            }
            return list;
        }
    }

    public static IReadOnlyList<TopAppUsage> ComputeTopApps(IEnumerable<RecentResult> results, int maxCount = 3)
    {
        return results
            .Where(r => !string.IsNullOrWhiteSpace(r.AppProcessName))
            .GroupBy(r => r.AppProcessName!.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(g => new TopAppUsage(
                g.Key,
                g.Select(x => x.AppDisplayName).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)) ?? g.Key,
                g.Count()))
            .OrderByDescending(x => x.Count)
            .ThenBy(x => x.ProcessName, StringComparer.OrdinalIgnoreCase)
            .Take(maxCount)
            .ToList();
    }

    private bool HasSessionsLocked(DateOnly date)
    {
        var key = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return _data.Days.TryGetValue(key, out var d) && d.Sessions > 0;
    }

    private void PruneOldDaysLocked()
    {
        var cutoff = DateOnly.FromDateTime(DateTime.Now).AddDays(-RetainedDays);
        var toRemove = new List<string>();
        foreach (var k in _data.Days.Keys)
        {
            if (DateOnly.TryParseExact(k, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) && d < cutoff)
            {
                toRemove.Add(k);
            }
        }
        foreach (var k in toRemove) _data.Days.Remove(k);
    }

    private static string DayKey(DateTime dt) => dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private void Load()
    {
        lock (_gate)
        {
            if (!File.Exists(_path)) return;
            try
            {
                var json = File.ReadAllText(_path);
                _data = JsonSerializer.Deserialize<DictationStatsData>(json, JsonOptions) ?? new();
            }
            catch
            {
                _data = new();
            }
        }
    }

    private void ScheduleSaveLocked()
    {
        _dirty = true;
        if (!_disposed)
        {
            _saveTimer.Change(750, Timeout.Infinite);
        }
    }

    public void Flush()
    {
        lock (_gate)
        {
            if (!_dirty) return;
            _dirty = false;
            try { SaveLocked(); } catch { }
        }
    }

    private void SaveLocked()
    {
        var dir = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var json = JsonSerializer.Serialize(_data, JsonOptions);
        var temp = _path + ".tmp";
        File.WriteAllText(temp, json, Encoding.UTF8);
        File.Move(temp, _path, overwrite: true);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _saveTimer.Change(Timeout.Infinite, Timeout.Infinite);
            if (_dirty)
            {
                _dirty = false;
                try { SaveLocked(); } catch { }
            }
        }
        _saveTimer.Dispose();
    }
}

public sealed record TranscriptDateGroup(string Header, DateOnly Date, IReadOnlyList<RecentResult> Items);

public static class TranscriptBrowser
{
    public static IReadOnlyList<RecentResult> Filter(IEnumerable<RecentResult> items, string? query, string? appFilter = null)
    {
        var result = items;
        if (!string.IsNullOrWhiteSpace(appFilter))
        {
            var app = appFilter.Trim();
            result = result.Where(r =>
                string.Equals(r.AppDisplayName, app, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(r.AppProcessName, app, StringComparison.OrdinalIgnoreCase));
        }

        if (string.IsNullOrWhiteSpace(query)) return result.ToList();
        var compare = CultureInfo.CurrentCulture.CompareInfo;
        var q = query.Trim();
        return result.Where(r =>
            compare.IndexOf(r.Text ?? "", q, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0 ||
            compare.IndexOf(r.AppDisplayName ?? "", q, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0)
            .ToList();
    }

    public static IReadOnlyList<TranscriptDateGroup> Group(IEnumerable<RecentResult> items, DateOnly? todayOverride = null)
    {
        var today = todayOverride ?? DateOnly.FromDateTime(DateTime.Now);
        var yesterday = today.AddDays(-1);
        var groups = new List<TranscriptDateGroup>();
        var bucket = new Dictionary<DateOnly, List<RecentResult>>();
        var order = new List<DateOnly>();

        foreach (var item in items)
        {
            var date = DateOnly.FromDateTime(item.CreatedAt.LocalDateTime);
            if (!bucket.TryGetValue(date, out var list))
            {
                list = new List<RecentResult>();
                bucket[date] = list;
                order.Add(date);
            }
            list.Add(item);
        }

        foreach (var date in order)
        {
            string header;
            if (date == today) header = "TODAY";
            else if (date == yesterday) header = "YESTERDAY";
            else if (date.Year == today.Year) header = date.ToString("ddd, d MMMM", CultureInfo.CurrentCulture).ToUpperInvariant();
            else header = date.ToString("d MMMM yyyy", CultureInfo.CurrentCulture).ToUpperInvariant();

            groups.Add(new TranscriptDateGroup(header, date, bucket[date]));
        }

        return groups;
    }

    public static string FormatTimeSaved(TimeSpan ts)
    {
        if (ts.TotalSeconds < 60) return $"{(int)Math.Round(ts.TotalSeconds)}s saved";
        if (ts.TotalHours < 1) return $"{ts.Minutes}m {ts.Seconds}s saved";
        return $"{(int)ts.TotalHours}h {ts.Minutes}m saved";
    }
}
