using System.Globalization;
using System.Text.Json;

namespace Jellyfin.Plugin.Odysee.Odysee.Abstractions.Models;

/// <summary>État d'un horodatage Unix lu dans une réponse Odysee.</summary>
public enum TimestampState
{
    /// <summary>Champ absent.</summary>
    Absent = 0,

    /// <summary>Entier lisible, positif ou nul, dans les bornes de <see cref="System.DateTimeOffset"/>.</summary>
    Valid,

    /// <summary>Champ présent mais illisible (null JSON, chaîne vide, décimal, texte, hors bornes) : à refuser.</summary>
    Unreadable,
}

/// <summary>
/// Lecture stricte d'un horodatage Unix en secondes, donné en chaîne (forme observée, api-inventory §3) ou en entier.
/// </summary>
public static class UnixTimestamp
{
    /// <summary>Plus grande valeur acceptée (9999-12-31T23:59:59Z).</summary>
    public const long MaxSeconds = 253402300799;

    /// <summary>
    /// Lit la valeur brute.
    /// </summary>
    /// <param name="raw">Valeur brute.</param>
    /// <param name="seconds">Secondes Unix.</param>
    /// <returns>Vrai si la valeur est présente et lisible.</returns>
    public static bool TryRead(JsonElement raw, out long seconds)
    {
        seconds = 0;
        string? text = raw.ValueKind switch
        {
            JsonValueKind.String => raw.GetString(),
            JsonValueKind.Number => raw.GetRawText(),
            _ => null,
        };

        if (string.IsNullOrEmpty(text) || text.Length > 19)
        {
            return false;
        }

        foreach (var c in text)
        {
            if (c is < '0' or > '9')
            {
                return false;
            }
        }

        return long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out seconds) && seconds <= MaxSeconds;
    }

    /// <summary>
    /// Donne l'état de la valeur brute.
    /// </summary>
    /// <param name="raw">Valeur brute.</param>
    /// <returns>L'état.</returns>
    public static TimestampState GetState(JsonElement raw)
    {
        if (raw.ValueKind == JsonValueKind.Undefined)
        {
            return TimestampState.Absent;
        }

        return TryRead(raw, out _) ? TimestampState.Valid : TimestampState.Unreadable;
    }
}
