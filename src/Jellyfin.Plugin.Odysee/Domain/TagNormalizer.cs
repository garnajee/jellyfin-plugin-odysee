using System;
using System.Globalization;
using System.Text;

namespace Jellyfin.Plugin.Odysee.Domain;

/// <summary>
/// Normalization of the Odysee tags before any comparison (ADR-003 §9, audit F1).
/// </summary>
/// <remarks>
/// Steps: NFKC, removal of default-ignorable characters (<see cref="IsDefaultIgnorable"/>) and of
/// format characters (category <c>Cf</c>, including U+200B and the "tag" characters
/// U+E0020-E007F, which are outside the basic plane and must therefore be examined per code point, not per
/// <see cref="char"/>) and of control characters (<c>Cc</c>), Unicode spaces reduced to a single space,
/// trimming of leading and trailing spaces, invariant lowercase, then NFKC again (the removal can
/// bring combinable characters together). Known limit: homoglyphs (Cyrillic "a") are not mapped back to
/// the Latin alphabet.
/// </remarks>
public static class TagNormalizer
{
    /// <summary>
    /// Normalizes a tag.
    /// </summary>
    /// <param name="raw">Raw tag (null accepted: empty tag).</param>
    /// <param name="normalized">Normalized tag (empty if the tag contains nothing useful).</param>
    /// <returns>False if the tag is unreadable (for example a lone half of a surrogate pair): the guard refuses.</returns>
    public static bool TryNormalize(string? raw, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrEmpty(raw))
        {
            return true;
        }

        if (!TryNfkc(raw, out var composed))
        {
            return false;
        }

        var builder = new StringBuilder(composed.Length);
        var pendingSpace = false;
        foreach (var rune in composed.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (category is UnicodeCategory.Surrogate || rune == Rune.ReplacementChar)
            {
                // EnumerateRunes replaces a lone half of a pair with U+FFFD: unreadable tag.
                return false;
            }

            // Control spaces (tab, line feed) are separators, not characters to erase.
            if (Rune.IsWhiteSpace(rune) || category is UnicodeCategory.SpaceSeparator
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
            {
                pendingSpace = builder.Length > 0;
                continue;
            }

            if (category is UnicodeCategory.Format or UnicodeCategory.Control || IsDefaultIgnorable(rune))
            {
                continue;
            }

            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }

            builder.Append(Rune.ToLowerInvariant(rune).ToString());
        }

        if (!TryNfkc(builder.ToString(), out normalized))
        {
            normalized = string.Empty;
            return false;
        }

        return true;
    }

    /// <summary>
    /// Normalizes a tag, or returns null if it is unreadable.
    /// </summary>
    /// <param name="raw">Raw tag.</param>
    /// <returns>Normalized tag, or null.</returns>
    public static string? Normalize(string? raw) => TryNormalize(raw, out var normalized) ? normalized : null;

    /// <summary>
    /// True for a "default-ignorable" code point (invisible), including outside the <c>Cf</c> category:
    /// grapheme joiner, variation selectors (<c>Mn</c>), Hangul fillers (<c>Lo</c>)...
    /// Ranges copied from <c>Default_Ignorable_Code_Point</c>, Unicode 16.0.0 <c>DerivedCoreProperties.txt</c>
    /// (https://www.unicode.org/Public/16.0.0/ucd/DerivedCoreProperties.txt, read on 2026-11-22).
    /// </summary>
    /// <param name="rune">Code point.</param>
    /// <returns>True if default-ignorable.</returns>
    public static bool IsDefaultIgnorable(Rune rune)
    {
        var v = rune.Value;
        return v is 0x00AD or 0x034F or 0x061C
            or (>= 0x115F and <= 0x1160)
            or (>= 0x17B4 and <= 0x17B5)
            or (>= 0x180B and <= 0x180F)
            or (>= 0x200B and <= 0x200F)
            or (>= 0x202A and <= 0x202E)
            or (>= 0x2060 and <= 0x206F)
            or 0x3164
            or (>= 0xFE00 and <= 0xFE0F)
            or 0xFEFF or 0xFFA0
            or (>= 0xFFF0 and <= 0xFFF8)
            or (>= 0x1BCA0 and <= 0x1BCA3)
            or (>= 0x1D173 and <= 0x1D17A)
            or (>= 0xE0000 and <= 0xE0FFF);
    }

    private static bool TryNfkc(string value, out string result)
    {
        try
        {
            result = value.Normalize(NormalizationForm.FormKC);
            return true;
        }
        catch (ArgumentException)
        {
            // string.Normalize throws on a malformed string (lone half of a surrogate pair).
            result = string.Empty;
            return false;
        }
    }
}
