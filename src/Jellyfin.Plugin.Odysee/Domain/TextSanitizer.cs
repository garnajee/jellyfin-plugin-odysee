using System;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Odysee.Domain;

/// <summary>
/// Neutralization of publisher-supplied texts before they reach a <c>ChannelItemInfo</c> field
/// (ADR-002 §6 bis, RS-F1 and RS-F7): no field carries a publisher URL, except the description (plain text, where
/// the URL is only text).
/// </summary>
public static partial class TextSanitizer
{
    /// <summary>Replacement for <c>&lt;</c> in a description (no HTML can be reconstituted).</summary>
    public const char LessThanReplacement = '‹';

    /// <summary>
    /// Cleans a single-line text (title, tag, channel name): tags removed, entities decoded,
    /// scheme URLs and <c>www.</c> addresses removed, control characters and spaces compacted, length bounded.
    /// </summary>
    /// <param name="raw">Raw text (null accepted).</param>
    /// <param name="maxLength">Maximum length in characters (UTF-16 units).</param>
    /// <returns>The cleaned text, possibly empty.</returns>
    public static string SanitizeLine(string? raw, int maxLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxLength);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var text = HtmlTagRegex().Replace(raw, " ");
        text = WebUtility.HtmlDecode(text);
        text = HtmlTagRegex().Replace(text, " ");
        text = UrlRegex().Replace(text, string.Empty);
        text = text.Replace('<', LessThanReplacement).Replace('>', ' ');
        return Truncate(CollapseWhitespace(text), maxLength);
    }

    /// <summary>
    /// Converts a description (publisher Markdown or HTML) into plain text that cannot be interpreted: tags removed,
    /// entities decoded, <c>&lt;</c> replaced, inline Markdown links <c>[text](url)</c> reduced to <c>text (url)</c>, Markdown
    /// image <c>![</c> neutralized (it would cause the browser to GET from a publisher host).
    /// </summary>
    /// <param name="raw">Raw description (null accepted).</param>
    /// <param name="maxLength">Maximum length in characters (UTF-16 units).</param>
    /// <returns>The plain text, possibly empty.</returns>
    public static string ToPlainText(string? raw, int maxLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxLength);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var text = HtmlTagRegex().Replace(raw, string.Empty);
        text = WebUtility.HtmlDecode(text);
        text = HtmlTagRegex().Replace(text, string.Empty);
        text = text.Replace('<', LessThanReplacement);

        // Inline Markdown links and images: "[t](u)" becomes "t (u)"; the "!" of an image stays, harmless.
        text = MarkdownLinkRegex().Replace(text, "$1 ($2)");

        // Reference images and links ("![alt][ref]"): no image must remain interpretable.
        text = text.Replace("![", "! [", StringComparison.Ordinal);

        text = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var builder = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (rune.Value == '\n' || rune.Value == '\t' || (category is not (UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.Surrogate or UnicodeCategory.OtherNotAssigned) && !TagNormalizer.IsDefaultIgnorable(rune)))
            {
                builder.Append(rune.ToString());
            }
        }

        var cleaned = BlankLinesRegex().Replace(builder.ToString(), "\n\n").Trim();
        return Truncate(cleaned, maxLength);
    }

    /// <summary>
    /// Truncates to at most <paramref name="maxLength"/> UTF-16 units (never in the middle of a surrogate pair).
    /// </summary>
    /// <param name="text">Text.</param>
    /// <param name="maxLength">Maximum length in characters (UTF-16 units).</param>
    /// <returns>The truncated text.</returns>
    public static string Truncate(string text, int maxLength)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentOutOfRangeException.ThrowIfNegative(maxLength);
        if (text.Length <= maxLength)
        {
            return text;
        }

        var end = maxLength;
        if (end > 0 && char.IsHighSurrogate(text[end - 1]))
        {
            end--;
        }

        return text[..end].TrimEnd();
    }

    private static string CollapseWhitespace(string text)
    {
        var builder = new StringBuilder(text.Length);
        var pendingSpace = false;
        foreach (var rune in text.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (Rune.IsWhiteSpace(rune) || category is UnicodeCategory.SpaceSeparator or UnicodeCategory.LineSeparator
                or UnicodeCategory.ParagraphSeparator)
            {
                pendingSpace = builder.Length > 0;
                continue;
            }

            if (category is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.Surrogate
                or UnicodeCategory.OtherNotAssigned || TagNormalizer.IsDefaultIgnorable(rune))
            {
                continue;
            }

            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }

            builder.Append(rune.ToString());
        }

        return builder.ToString();
    }

    [GeneratedRegex(@"<[^<>]*>", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 500)]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex(@"(?:[A-Za-z][A-Za-z0-9+.\-]*:/{2}|www\.)[^\s<>""']*", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 500)]
    private static partial Regex UrlRegex();

    [GeneratedRegex(@"\[([^\[\]\n]*)\]\(([^()\s]*)\)", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 500)]
    private static partial Regex MarkdownLinkRegex();

    [GeneratedRegex(@"\n{3,}", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 500)]
    private static partial Regex BlankLinesRegex();
}
