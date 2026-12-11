using System;
using System.Collections.Generic;
using System.Linq;
using System.Media;
using System.Text;

namespace Sout.Core.Dictation;

public static class EditModePromptBuilder
{
    public const string RewriteSystemPrompt =
        "You are a text editor. Rewrite the text inside <text>...</text> according to the user's spoken instruction inside <instruction>...</instruction>. " +
        "Preserve the original meaning, formatting, and line breaks unless the instruction asks to change them. " +
        "Return ONLY the resulting text with no tags, commentary, or markdown code fences.";

    public const string WriteSystemPrompt =
        "You are a helpful writing assistant. Follow the user's spoken instruction inside <instruction>...</instruction> and produce paste-ready text for the user's cursor. " +
        "Return ONLY the resulting text with no tags, commentary, or markdown code fences.";

    public static (string SystemPrompt, string UserPrompt) Build(string instruction, string? selectedText)
    {
        if (!string.IsNullOrWhiteSpace(selectedText))
        {
            return (RewriteSystemPrompt, $"<instruction>\n{instruction.Trim()}\n</instruction>\n\n<text>\n{selectedText}\n</text>");
        }
        return (WriteSystemPrompt, $"<instruction>\n{instruction.Trim()}\n</instruction>");
    }
}

/// <summary>
/// Port of Sout's EditLearningService: computes LCS word-level diff between inserted text
/// and edited text, and extracts up to 3 phonetically-similar proper-noun/jargon corrections.
/// </summary>
public static class EditLearningService
{
    private const int MaxWords = 800;
    private const int MaxLearnedPerSession = 3;
    private const double MinPhoneticSimilarity = 0.6;

    public static IReadOnlyList<string> ExtractLearnedTerms(
        string insertedText,
        string editedText,
        IEnumerable<string> existingVocabulary)
    {
        var origWords = Tokenize(insertedText);
        var editWords = Tokenize(editedText);
        if (origWords.Count == 0 || editWords.Count == 0 || origWords.Count > MaxWords || editWords.Count > MaxWords)
            return Array.Empty<string>();

        var existingSet = new HashSet<string>(existingVocabulary, StringComparer.OrdinalIgnoreCase);
        var replacements = FindSingleWordSubstitutions(origWords, editWords);
        var learned = new List<string>();

        foreach (var (before, after) in replacements)
        {
            if (learned.Count >= MaxLearnedPerSession) break;
            if (after.Length < 3) continue;
            if (existingSet.Contains(after)) continue;
            if (before.Equals(after, StringComparison.OrdinalIgnoreCase)) continue;
            if (!LooksLikeSpecialTerm(after)) continue;
            if (PhoneticSimilarity(before, after) < MinPhoneticSimilarity) continue;

            existingSet.Add(after);
            learned.Add(after);
        }

        return learned;
    }

    private static List<string> Tokenize(string text) =>
        text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(w => w.Trim('.', ',', '!', '?', ';', ':', '"', '\'', '(', ')', '[', ']'))
            .Where(w => w.Length > 0)
            .ToList();

    private static List<(string Before, string After)> FindSingleWordSubstitutions(List<string> a, List<string> b)
    {
        int n = a.Count, m = b.Count;
        var dp = new int[n + 1, m + 1];
        for (int i = n - 1; i >= 0; i--)
        {
            for (int j = m - 1; j >= 0; j--)
            {
                if (a[i].Equals(b[j], StringComparison.OrdinalIgnoreCase))
                    dp[i, j] = dp[i + 1, j + 1] + 1;
                else
                    dp[i, j] = Math.Max(dp[i + 1, j], dp[i, j + 1]);
            }
        }

        var pairs = new List<(string, string)>();
        int x = 0, y = 0;
        while (x < n && y < m)
        {
            if (a[x].Equals(b[y], StringComparison.OrdinalIgnoreCase))
            {
                x++; y++;
            }
            else if (dp[x + 1, y + 1] >= dp[x + 1, y] && dp[x + 1, y + 1] >= dp[x, y + 1])
            {
                pairs.Add((a[x], b[y]));
                x++; y++;
            }
            else if (dp[x + 1, y] >= dp[x, y + 1])
            {
                x++;
            }
            else
            {
                y++;
            }
        }
        return pairs;
    }

    private static bool LooksLikeSpecialTerm(string word)
    {
        if (word.Any(char.IsDigit)) return true;
        if (word.All(c => !char.IsLetter(c) || char.IsUpper(c))) return true; // Acronym
        if (word.Skip(1).Any(char.IsUpper)) return true; // Interior uppercase (e.g. OpenAI, SwiftUI)
        if (char.IsUpper(word[0])) return true; // Capitalized proper noun
        return false;
    }

    public static double PhoneticSimilarity(string a, string b)
    {
        var sa = ConsonantSkeleton(a);
        var sb = ConsonantSkeleton(b);
        int maxLen = Math.Max(sa.Length, sb.Length);
        if (maxLen == 0) return 0;
        int dist = Levenshtein(sa, sb);
        return 1.0 - (double)dist / maxLen;
    }

    private static string ConsonantSkeleton(string word)
    {
        var sb = new StringBuilder();
        foreach (var ch in word.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch) && ch is not ('a' or 'e' or 'i' or 'o' or 'u' or 'h' or 'w' or 'y'))
            {
                if (sb.Length == 0 || sb[^1] != ch) sb.Append(ch);
            }
        }
        return sb.Length > 0 ? sb.ToString() : word.ToLowerInvariant();
    }

    private static int Levenshtein(string a, string b)
    {
        var dp = new int[a.Length + 1, b.Length + 1];
        for (int i = 0; i <= a.Length; i++) dp[i, 0] = i;
        for (int j = 0; j <= b.Length; j++) dp[0, j] = j;
        for (int i = 1; i <= a.Length; i++)
        {
            for (int j = 1; j <= b.Length; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                dp[i, j] = Math.Min(Math.Min(dp[i - 1, j] + 1, dp[i, j - 1] + 1), dp[i - 1, j - 1] + cost);
            }
        }
        return dp[a.Length, b.Length];
    }
}

public enum SoundFeedbackEvent
{
    TranscriptionSucceeded,
    Error
}

public interface ISoundFeedbackService
{
    void Play(SoundFeedbackEvent evt, bool enabled);
}

public sealed class WindowsSoundFeedbackService : ISoundFeedbackService
{
    public void Play(SoundFeedbackEvent evt, bool enabled)
    {
        if (!enabled) return;
        try
        {
            switch (evt)
            {
                case SoundFeedbackEvent.TranscriptionSucceeded:
                    SystemSounds.Asterisk.Play();
                    break;
                case SoundFeedbackEvent.Error:
                    SystemSounds.Hand.Play();
                    break;
            }
        }
        catch { }
    }
}
