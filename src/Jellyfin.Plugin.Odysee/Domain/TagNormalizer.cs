using System;
using System.Globalization;
using System.Text;

namespace Jellyfin.Plugin.Odysee.Domain;

/// <summary>
/// Normalisation des tags Odysee avant toute comparaison (ADR-003 §9, audit F1).
/// </summary>
/// <remarks>
/// Étapes : NFKC, suppression des caractères de format (catégorie <c>Cf</c>, dont U+200B et les caractères « tag »
/// U+E0020-E007F, qui sont hors du plan de base et doivent donc être examinés par point de code, pas par
/// <see cref="char"/>) et des caractères de contrôle (<c>Cc</c>), espaces Unicode ramenés à une seule espace,
/// suppression des espaces de début et de fin, minuscules invariantes, puis NFKC à nouveau (la suppression peut
/// rapprocher des caractères combinables). Limite connue : les homoglyphes (« а » cyrillique) ne sont pas ramenés à
/// l'alphabet latin.
/// </remarks>
public static class TagNormalizer
{
    /// <summary>
    /// Normalise un tag.
    /// </summary>
    /// <param name="raw">Tag brut (null accepté : tag vide).</param>
    /// <param name="normalized">Tag normalisé (vide si le tag ne contient rien d'utile).</param>
    /// <returns>Faux si le tag est illisible (par exemple une demi-paire de substitution isolée) : la garde refuse.</returns>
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
                // EnumerateRunes remplace une demi-paire isolée par U+FFFD : tag illisible.
                return false;
            }

            // Les espaces de contrôle (tabulation, saut de ligne) sont des séparateurs, pas des caractères à effacer.
            if (Rune.IsWhiteSpace(rune) || category is UnicodeCategory.SpaceSeparator
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
            {
                pendingSpace = builder.Length > 0;
                continue;
            }

            if (category is UnicodeCategory.Format or UnicodeCategory.Control)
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
    /// Normalise un tag, ou renvoie null s'il est illisible.
    /// </summary>
    /// <param name="raw">Tag brut.</param>
    /// <returns>Tag normalisé, ou null.</returns>
    public static string? Normalize(string? raw) => TryNormalize(raw, out var normalized) ? normalized : null;

    private static bool TryNfkc(string value, out string result)
    {
        try
        {
            result = value.Normalize(NormalizationForm.FormKC);
            return true;
        }
        catch (ArgumentException)
        {
            // string.Normalize lève sur une chaîne mal formée (demi-paire de substitution isolée).
            result = string.Empty;
            return false;
        }
    }
}
