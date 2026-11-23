using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.Odysee.Configuration;

/// <summary>
/// Validation et bornage de la configuration (ADR-006 §2 : une valeur invalide est ramenée dans ses bornes).
/// </summary>
public static class ConfigurationValidator
{
    /// <summary>Longueur maximale acceptée d'une classification.</summary>
    public const int MaxOfficialRatingLength = 32;

    /// <summary>
    /// Ramène chaque valeur dans ses bornes et fixe la version du schéma.
    /// </summary>
    /// <param name="configuration">Configuration à corriger sur place.</param>
    /// <returns>Noms des réglages corrigés (pour un avertissement sans valeur).</returns>
    public static IReadOnlyList<string> Normalize(PluginConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var corrected = new List<string>();

        var rating = configuration.OfficialRating?.Trim();
        if (string.IsNullOrEmpty(rating) || rating.Length > MaxOfficialRatingLength || ContainsControl(rating))
        {
            configuration.OfficialRating = PluginConfiguration.DefaultOfficialRating;
            corrected.Add(nameof(PluginConfiguration.OfficialRating));
        }
        else
        {
            configuration.OfficialRating = rating;
        }

        configuration.AssumedVideoCodec = (configuration.AssumedVideoCodec ?? string.Empty).Trim();
        configuration.AssumedAudioCodec = (configuration.AssumedAudioCodec ?? string.Empty).Trim();

        if (configuration.MediaSourceRevision < 0)
        {
            configuration.MediaSourceRevision = 0;
            corrected.Add(nameof(PluginConfiguration.MediaSourceRevision));
        }

        configuration.ConfigVersion = PluginConfiguration.CurrentConfigVersion;
        return corrected;
    }

    private static bool ContainsControl(string value)
    {
        foreach (var c in value)
        {
            if (char.IsControl(c))
            {
                return true;
            }
        }

        return false;
    }
}
