using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace Sout.Core.Dictation;

/// <summary>
/// Filters known ASR silence hallucinations (Whisper / Parakeet / SenseVoice artifacts)
/// and optionally strips hesitation filler words before Magic Format or direct insertion.
/// </summary>
public static class TranscriptPostProcessor
{
    private static readonly HashSet<string> ExactHallucinations = new(StringComparer.OrdinalIgnoreCase)
    {
        "thank you",
        "thank you.",
        "thank you!",
        "thank you for watching",
        "thank you for watching.",
        "thank you for watching!",
        "thanks for watching",
        "thanks for watching.",
        "thanks for watching!",
        "thank you very much",
        "thank you very much.",
        "please subscribe",
        "please subscribe.",
        "subscribe",
        "like and subscribe",
        "see you next time",
        "see you next time.",
        "bye",
        "bye.",
        "you",
        "you.",
        "the end",
        "the end.",
        "amara.org",
        "subtitles by the amara.org community",
        "mbc 뉴스 이덕영입니다",
        "ご視聴ありがとうございました",
        "ありがとうございました",
        "sous-titres réalisés para la communauté d'amara.org",
        "untertitel der amara.org-community"
    };

    private static readonly Regex HallucinationPrefixRegex = new(
        @"^(subtitles\s+by|captions\s+by|transcribed\s+by|translated\s+by)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex NonSpeechTagRegex = new(
        @"\s*[\[\(]\s*(music|applause|laughter|silence|blank_audio|inaudible|no\s+speech|noise|sigh|cough|upbeat\s+music|background\s+music|foreign|speaking\s+\w+)\s*[\]\)]\s*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex FillerWordRegex = new(
        @"(?<!\w)(?:u+m+|u+h+|e+r+m*|a+h+|h+m+)(?!\w)([,.;:!?]*)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MultiSpaceRegex = new(@"[ \t]{2,}", RegexOptions.Compiled);
    private static readonly Regex SpaceBeforePunctRegex = new(@"[ \t]+([,.;:!?])", RegexOptions.Compiled);
    private static readonly Regex LeadingPunctRegex = new(@"^[\s,;]+", RegexOptions.Compiled);
    private static readonly Regex DoubleCommaRegex = new(@",\s*,+", RegexOptions.Compiled);

    public static bool IsHallucination(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;
        var trimmed = text.Trim();
        if (ExactHallucinations.Contains(trimmed)) return true;
        if (HallucinationPrefixRegex.IsMatch(trimmed)) return true;

        var stripped = NonSpeechTagRegex.Replace(trimmed, " ").Trim();
        if (string.IsNullOrWhiteSpace(stripped)) return true;
        if (ExactHallucinations.Contains(stripped)) return true;
        return false;
    }

    public static string FilterHallucinations(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        if (IsHallucination(text)) return string.Empty;

        var cleaned = NonSpeechTagRegex.Replace(text, " ");
        cleaned = MultiSpaceRegex.Replace(cleaned, " ").Trim();
        return ExactHallucinations.Contains(cleaned) ? string.Empty : cleaned;
    }

    public static string RemoveFillerWords(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;

        var cleaned = FillerWordRegex.Replace(text, match =>
        {
            // Keep terminal punctuation if a filler was followed by a period/question/exclamation
            var punct = match.Groups[1].Value;
            if (punct.Contains('.') || punct.Contains('!') || punct.Contains('?'))
                return punct[0].ToString();
            return " ";
        });

        cleaned = DoubleCommaRegex.Replace(cleaned, ",");
        cleaned = SpaceBeforePunctRegex.Replace(cleaned, "$1");
        cleaned = MultiSpaceRegex.Replace(cleaned, " ");
        cleaned = LeadingPunctRegex.Replace(cleaned, "").Trim();
        return cleaned;
    }

    public static string Process(string? text, bool filterHallucinations = true, bool removeFillers = false)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var current = text.Trim();
        if (filterHallucinations)
        {
            current = FilterHallucinations(current);
            if (string.IsNullOrEmpty(current)) return string.Empty;
        }
        if (removeFillers)
        {
            current = RemoveFillerWords(current);
        }
        return current;
    }
}

public sealed record VoiceCommandResult(
    string Text,
    string? ActionCommand = null,
    bool PressEnterAfter = false)
{
    public bool IsActionOnly => !string.IsNullOrEmpty(ActionCommand) && string.IsNullOrEmpty(Text);
}

/// <summary>
/// Deterministic offline voice-command processor for spoken punctuation, newlines,
/// and quick editing commands ("scratch that", "select all", "press enter").
/// </summary>
public static class VoiceCommandProcessor
{
    private static readonly Dictionary<string, string> StandaloneActions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["scratch that"] = "undo",
        ["undo that"] = "undo",
        ["undo last"] = "undo",
        ["select all"] = "select_all",
        ["press enter"] = "enter",
        ["hit enter"] = "enter",
        ["send message"] = "enter"
    };

    private static readonly Regex TrailingEnterRegex = new(
        @"(?:^|\s+)(?:press|hit)\s+enter[.!?]*\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly (Regex Pattern, string Replacement)[] InlineReplacements =
    {
        (new Regex(@"\bnew\s+paragraph\b[.,]?", RegexOptions.IgnoreCase | RegexOptions.Compiled), "\n\n"),
        (new Regex(@"\b(?:new|next)\s+line\b[.,]?", RegexOptions.IgnoreCase | RegexOptions.Compiled), "\n"),
        (new Regex(@"\bquestion\s+mark\b[.,]?", RegexOptions.IgnoreCase | RegexOptions.Compiled), "?"),
        (new Regex(@"\bexclamation\s+(?:mark|point)\b[.,]?", RegexOptions.IgnoreCase | RegexOptions.Compiled), "!"),
        (new Regex(@"\bsemicolon\b[.,]?", RegexOptions.IgnoreCase | RegexOptions.Compiled), ";"),
        (new Regex(@"\bcolon\b[.,]?", RegexOptions.IgnoreCase | RegexOptions.Compiled), ":"),
        (new Regex(@"\bcomma\b[.,]?", RegexOptions.IgnoreCase | RegexOptions.Compiled), ","),
        (new Regex(@"\bfull\s+stop\b[.,]?", RegexOptions.IgnoreCase | RegexOptions.Compiled), "."),
        (new Regex(@"\bperiod\b[.,]?", RegexOptions.IgnoreCase | RegexOptions.Compiled), "."),
        (new Regex(@"\bopen\s+quote\b", RegexOptions.IgnoreCase | RegexOptions.Compiled), "\""),
        (new Regex(@"\bclose\s+quote\b", RegexOptions.IgnoreCase | RegexOptions.Compiled), "\"")
    };

    private static readonly Regex SpaceBeforePunctRegex = new(@"[ \t]+([,.;:!?])", RegexOptions.Compiled);
    private static readonly Regex DuplicatePunctRegex = new(@"([.!?])\1+", RegexOptions.Compiled);
    private static readonly Regex SpacesAroundNewlineRegex = new(@"[ \t]*\n[ \t]*", RegexOptions.Compiled);
    private static readonly Regex MultiSpaceRegex = new(@"[ \t]{2,}", RegexOptions.Compiled);

    public static VoiceCommandResult Process(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return new VoiceCommandResult(string.Empty);

        var trimmed = text.Trim();
        var normalizedCommand = trimmed.TrimEnd('.', '!', '?', ',', ';', ':').Trim();
        if (StandaloneActions.TryGetValue(normalizedCommand, out var action))
        {
            return new VoiceCommandResult(string.Empty, ActionCommand: action);
        }

        bool pressEnter = false;
        var current = trimmed;
        if (TrailingEnterRegex.IsMatch(current))
        {
            pressEnter = true;
            current = TrailingEnterRegex.Replace(current, "").TrimEnd();
        }

        foreach (var (pattern, replacement) in InlineReplacements)
        {
            current = pattern.Replace(current, replacement);
        }

        current = SpaceBeforePunctRegex.Replace(current, "$1");
        current = DuplicatePunctRegex.Replace(current, "$1");
        current = SpacesAroundNewlineRegex.Replace(current, "\n");
        current = MultiSpaceRegex.Replace(current, " ");
        current = CapitalizeAfterBreaks(current).Trim(' ', '\t');

        return new VoiceCommandResult(current, ActionCommand: null, PressEnterAfter: pressEnter);
    }

    private static string CapitalizeAfterBreaks(string input)
    {
        if (string.IsNullOrEmpty(input)) return input;
        var sb = new StringBuilder(input.Length);
        bool capitalizeNext = false;

        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            if (capitalizeNext && char.IsLetter(c))
            {
                sb.Append(char.ToUpperInvariant(c));
                capitalizeNext = false;
            }
            else
            {
                sb.Append(c);
                if (c is '.' or '!' or '?' or '\n')
                {
                    capitalizeNext = true;
                }
                else if (!char.IsWhiteSpace(c) && c != '"')
                {
                    capitalizeNext = false;
                }
            }
        }
        return sb.ToString();
    }
}
