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

        var mode = configuration.PlaybackPathMode?.Trim();
        if (string.Equals(mode, "Flags", StringComparison.OrdinalIgnoreCase) || string.Equals(mode, "PathApiKey", StringComparison.OrdinalIgnoreCase))
        {
            configuration.PlaybackPathMode = string.Equals(mode, "Flags", StringComparison.OrdinalIgnoreCase) ? "Flags" : "PathApiKey";
        }
        else
        {
            configuration.PlaybackPathMode = PluginConfiguration.DefaultPlaybackPathMode;
            corrected.Add(nameof(PluginConfiguration.PlaybackPathMode));
        }

        if (configuration.SourceModelVersion < 0)
        {
            configuration.SourceModelVersion = 0;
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
