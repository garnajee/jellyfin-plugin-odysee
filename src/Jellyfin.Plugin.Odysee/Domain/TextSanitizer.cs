using System;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Odysee.Domain;

/// <summary>
/// Neutralisation des textes fournis par les éditeurs avant qu'ils n'atteignent un champ de <c>ChannelItemInfo</c>
/// (ADR-002 §6 bis, RS-F1 et RS-F7) : aucun champ ne porte d'URL d'éditeur, sauf la description (texte brut, où
/// l'URL n'est qu'un texte).
/// </summary>
public static partial class TextSanitizer
{
    /// <summary>Remplacement de <c>&lt;</c> dans une description (aucun HTML ne peut être reconstitué).</summary>
    public const char LessThanReplacement = '‹';

    /// <summary>
    /// Nettoie un texte d'une seule ligne (titre, tag, nom de chaîne) : balises supprimées, entités décodées,
    /// URL à schéma et adresses <c>www.</c> supprimées, caractères de contrôle et espaces compactés, longueur bornée.
    /// </summary>
    /// <param name="raw">Texte brut (null accepté).</param>
    /// <param name="maxLength">Longueur maximale en caractères (unités UTF-16).</param>
    /// <returns>Le texte nettoyé, éventuellement vide.</returns>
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
    /// Convertit une description (Markdown ou HTML d'éditeur) en texte brut non interprétable : balises supprimées,
    /// entités décodées, <c>&lt;</c> remplacé, liens Markdown <c>[texte](url)</c> réduits à <c>texte (url)</c>, image
    /// Markdown <c>![</c> neutralisée (elle provoquerait un GET du navigateur vers un hôte d'éditeur).
    /// </summary>
    /// <param name="raw">Description brute (null accepté).</param>
    /// <param name="maxLength">Longueur maximale en caractères (unités UTF-16).</param>
    /// <returns>Le texte brut, éventuellement vide.</returns>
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

        // Liens et images Markdown en ligne : « [t](u) » devient « t (u) » ; le « ! » d'une image reste, inoffensif.
        text = MarkdownLinkRegex().Replace(text, "$1 ($2)");

        // Images et liens par référence (« ![alt][ref] ») : aucune image ne doit rester interprétable.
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
    /// Tronque à <paramref name="maxLength"/> unités UTF-16 au plus (jamais au milieu d'une paire de substitution).
    /// </summary>
    /// <param name="text">Texte.</param>
    /// <param name="maxLength">Longueur maximale en caractères (unités UTF-16).</param>
    /// <returns>Le texte tronqué.</returns>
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
