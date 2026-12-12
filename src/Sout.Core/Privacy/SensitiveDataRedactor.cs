using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Sout.Core.Privacy;

/// <summary>Which kinds of sensitive values the redactor looks for.</summary>
[Flags]
public enum RedactionTargets
{
    None = 0,
    CardNumbers = 1,
    EmailAddresses = 2,
    PhoneNumbers = 4,
    All = CardNumbers | EmailAddresses | PhoneNumbers
}

public enum RedactionKind
{
    CardNumber,
    EmailAddress,
    PhoneNumber
}

/// <summary>Result of a destructive redaction (masks replace the sensitive values).</summary>
public sealed record RedactionResult(string Text, int Count, RedactionTargets Kinds)
{
    public static readonly RedactionResult Empty = new(string.Empty, 0, RedactionTargets.None);
    public bool Changed => Count > 0;
}

/// <summary>
/// Reversible placeholder map produced by <see cref="SensitiveDataRedactor.Tokenize"/>.
/// Tokens can be swapped back for the original values after a round-trip to a language model.
/// </summary>
public sealed class RedactionMap
{
    private readonly Dictionary<string, string> _entries = new(StringComparer.Ordinal);
    private readonly List<RedactionKind> _kinds = new();

    public IReadOnlyDictionary<string, string> Entries => _entries;
    public int Count => _entries.Count;
    public IReadOnlyList<RedactionKind> Kinds => _kinds;
    public bool HasEntries => _entries.Count > 0;

    internal void Add(string token, string original, RedactionKind kind)
    {
        _entries[token] = original;
        _kinds.Add(kind);
    }
}

public sealed record TokenizedText(string Text, RedactionMap Map);

public sealed record RestoreResult(string Text, bool AllTokensRestored, int RestoredCount);

/// <summary>
/// Detects and masks credit-card numbers, e-mail addresses, and phone numbers.
/// Two modes are supported:
/// <list type="bullet">
/// <item><b>Redact</b> replaces values with readable masks ("[card ending 1234]") for storage.</item>
/// <item><b>Tokenize</b> replaces values with stable placeholders so text can be sent to a cloud
/// model and restored verbatim afterwards.</item>
/// </list>
/// Card numbers are Luhn-validated to avoid masking order ids and timestamps.
/// </summary>
public static class SensitiveDataRedactor
{
    private const string MaskEmail = "[email hidden]";

    private static readonly Regex CardCandidateRegex = new(
        @"(?<![\p{L}\p{N}])(?:\d[ \t-]?){12,18}\d(?![\p{L}\p{N}])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex EmailRegex = new(
        @"(?<![\p{L}\p{N}._%+-])[\p{L}\p{N}._%+'-]+@[\p{L}\p{N}](?:[\p{L}\p{N}-]{0,61}[\p{L}\p{N}])?(?:\.[\p{L}\p{N}](?:[\p{L}\p{N}-]{0,61}[\p{L}\p{N}])?)+(?![\p{L}\p{N}])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // Grouped digit runs. A leading + or parentheses are treated as strong phone signals.
    private static readonly Regex PhoneCandidateRegex = new(
        @"(?<![\p{L}\p{N}])(?:\+\d{1,3}[ .-]?)?(?:\(\d{2,4}\)[ .-]?|\d{2,4}[ .-])\d{2,4}(?:[ .-]\d{2,4}){0,3}(?![\p{L}\p{N}])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private sealed record Span(int Start, int Length, RedactionKind Kind, string Digits);

    /// <summary>Masks sensitive values with human-readable placeholders.</summary>
    public static RedactionResult Redact(string? text, RedactionTargets targets = RedactionTargets.All)
    {
        if (string.IsNullOrEmpty(text) || targets == RedactionTargets.None)
            return new RedactionResult(text ?? string.Empty, 0, RedactionTargets.None);

        var spans = FindSpans(text, targets);
        if (spans.Count == 0)
            return new RedactionResult(text, 0, RedactionTargets.None);

        var sb = new StringBuilder(text.Length + 16);
        int cursor = 0;
        RedactionTargets kinds = RedactionTargets.None;

        foreach (var span in spans)
        {
            sb.Append(text, cursor, span.Start - cursor);
            sb.Append(Mask(span));
            cursor = span.Start + span.Length;
            kinds |= ToTarget(span.Kind);
        }

        sb.Append(text, cursor, text.Length - cursor);
        return new RedactionResult(sb.ToString(), spans.Count, kinds);
    }

    /// <summary>
    /// Replaces sensitive values with stable ASCII placeholders so the text can be sent to a
    /// cloud provider, then restored with <see cref="Restore"/>.
    /// </summary>
    public static TokenizedText Tokenize(string? text, RedactionTargets targets = RedactionTargets.All)
    {
        var map = new RedactionMap();
        if (string.IsNullOrEmpty(text) || targets == RedactionTargets.None)
            return new TokenizedText(text ?? string.Empty, map);

        var spans = FindSpans(text, targets);
        if (spans.Count == 0)
            return new TokenizedText(text, map);

        var sb = new StringBuilder(text.Length + 32);
        int cursor = 0;
        int card = 0, phone = 0, email = 0;

        foreach (var span in spans)
        {
            sb.Append(text, cursor, span.Start - cursor);
            string token = span.Kind switch
            {
                RedactionKind.CardNumber => $"[[SOUT_CARD_{++card}]]",
                RedactionKind.PhoneNumber => $"[[SOUT_PHONE_{++phone}]]",
                _ => $"[[SOUT_EMAIL_{++email}]]"
            };
            sb.Append(token);
            map.Add(token, text.Substring(span.Start, span.Length), span.Kind);
            cursor = span.Start + span.Length;
        }

        sb.Append(text, cursor, text.Length - cursor);
        return new TokenizedText(sb.ToString(), map);
    }

    /// <summary>
    /// Restores placeholders from <see cref="Tokenize"/>. When a placeholder is missing from the
    /// model output (it rewrote or dropped it) the caller should fall back to the raw text so a
    /// half-redacted transcript never reaches the user.
    /// </summary>
    public static RestoreResult Restore(string? text, RedactionMap? map)
    {
        if (string.IsNullOrEmpty(text) || map is null || !map.HasEntries)
            return new RestoreResult(text ?? string.Empty, true, 0);

        var result = text;
        int restored = 0;
        bool allRestored = true;

        foreach (var (token, original) in map.Entries)
        {
            if (result.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                result = result.Replace(token, original, StringComparison.OrdinalIgnoreCase);
                restored++;
            }
            else
            {
                allRestored = false;
            }
        }

        return new RestoreResult(result, allRestored, restored);
    }

    private static string Mask(Span span) => span.Kind switch
    {
        RedactionKind.EmailAddress => MaskEmail,
        RedactionKind.CardNumber => $"[card ending {LastFour(span.Digits)}]",
        _ => $"[phone ending {LastFour(span.Digits)}]"
    };

    private static string LastFour(string digits) =>
        digits.Length <= 4 ? digits : digits[^4..];

    private static RedactionTargets ToTarget(RedactionKind kind) => kind switch
    {
        RedactionKind.CardNumber => RedactionTargets.CardNumbers,
        RedactionKind.EmailAddress => RedactionTargets.EmailAddresses,
        _ => RedactionTargets.PhoneNumbers
    };

    private static List<Span> FindSpans(string text, RedactionTargets targets)
    {
        var spans = new List<Span>();

        if ((targets & RedactionTargets.CardNumbers) != 0)
        {
            foreach (Match m in CardCandidateRegex.Matches(text))
            {
                var digits = DigitsOf(m.Value);
                if (digits.Length is < 13 or > 19) continue;
                if (!PassesLuhn(digits)) continue;
                spans.Add(new Span(m.Index, m.Length, RedactionKind.CardNumber, digits));
            }
        }

        if ((targets & RedactionTargets.EmailAddresses) != 0)
        {
            foreach (Match m in EmailRegex.Matches(text))
            {
                spans.Add(new Span(m.Index, m.Length, RedactionKind.EmailAddress, ""));
            }
        }

        if ((targets & RedactionTargets.PhoneNumbers) != 0)
        {
            foreach (Match m in PhoneCandidateRegex.Matches(text))
            {
                if (!LooksLikePhone(m.Value)) continue;
                spans.Add(new Span(m.Index, m.Length, RedactionKind.PhoneNumber, DigitsOf(m.Value)));
            }
        }

        if (spans.Count <= 1) return spans;

        // Resolve overlaps in one pass: prefer the earliest span, and the longer one when two
        // detectors claim the same characters (a card number inside a phone-shaped run, etc.).
        // Ties go to the more specific detector so a Luhn-valid card is never masked as a phone.
        spans.Sort((a, b) =>
        {
            int byStart = a.Start.CompareTo(b.Start);
            if (byStart != 0) return byStart;
            int byLength = b.Length.CompareTo(a.Length);
            if (byLength != 0) return byLength;
            return Priority(a.Kind).CompareTo(Priority(b.Kind));
        });
        var resolved = new List<Span>(spans.Count);
        int end = -1;
        foreach (var span in spans)
        {
            if (span.Start < end) continue;
            resolved.Add(span);
            end = span.Start + span.Length;
        }
        return resolved;
    }

    private static int Priority(RedactionKind kind) => kind switch
    {
        RedactionKind.EmailAddress => 0,
        RedactionKind.CardNumber => 1,
        _ => 2
    };

    private static string DigitsOf(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (char c in value)
        {
            if (char.IsAsciiDigit(c)) sb.Append(c);
        }
        return sb.ToString();
    }

    private static bool LooksLikePhone(string candidate)
    {
        var digits = DigitsOf(candidate);
        if (digits.Length is < 7 or > 15) return false;

        bool strong = candidate.Contains('+') || candidate.Contains('(') || candidate.Contains(')');
        if (!strong)
        {
            // Without an international prefix or parentheses, require a phone-length run:
            // 10-12 digits, and unbroken runs only when they are exactly 10 digits. This keeps
            // card-shaped order ids and timestamps out while still catching local numbers.
            if (digits.Length is < 10 or > 12) return false;
            bool hasSeparator = candidate.Contains(' ') || candidate.Contains('-') || candidate.Contains('.');
            if (!hasSeparator && digits.Length != 10) return false;
            if (LooksLikeGroupedNumber(candidate)) return false;
        }
        return true;
    }

    /// <summary>Rejects thousands-grouped numbers such as "1 000 000 000".</summary>
    private static bool LooksLikeGroupedNumber(string candidate)
    {
        var groups = candidate.Split(new[] { ' ', '.', '-' }, StringSplitOptions.RemoveEmptyEntries);
        if (groups.Length < 3) return false;
        for (int i = 1; i < groups.Length; i++)
        {
            if (groups[i].Length != 3) return false;
        }
        return groups[0].Length <= 3;
    }

    /// <summary>Luhn checksum; card numbers are validated so order ids are not masked.</summary>
    public static bool PassesLuhn(string digits)
    {
        if (digits.Length is < 13 or > 19) return false;
        int sum = 0;
        bool doubleDigit = false;
        for (int i = digits.Length - 1; i >= 0; i--)
        {
            if (!char.IsAsciiDigit(digits[i])) return false;
            int d = digits[i] - '0';
            if (doubleDigit)
            {
                d *= 2;
                if (d > 9) d -= 9;
            }
            sum += d;
            doubleDigit = !doubleDigit;
        }
        return sum % 10 == 0;
    }

    /// <summary>Builds a short, user-facing summary of what was removed.</summary>
    public static string Describe(RedactionTargets kinds)
    {
        var parts = new List<string>(3);
        if ((kinds & RedactionTargets.CardNumbers) != 0) parts.Add("card number");
        if ((kinds & RedactionTargets.EmailAddresses) != 0) parts.Add("email");
        if ((kinds & RedactionTargets.PhoneNumbers) != 0) parts.Add("phone number");
        if (parts.Count == 0) return string.Empty;
        if (parts.Count == 1) return parts[0];
        return string.Join(", ", parts.Take(parts.Count - 1)) + " and " + parts[^1];
    }
}
