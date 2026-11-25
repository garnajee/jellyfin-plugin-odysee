using System;
using System.Collections.Generic;
using System.Linq;

namespace Jellyfin.Plugin.Odysee.Configuration;

/// <summary>
/// Validation et bornage de la configuration (ADR-006 §2 : une valeur invalide est ramenée dans ses bornes).
/// </summary>
public static class ConfigurationValidator
{
    /// <summary>Taille de cache disque par défaut (Mo).</summary>
    public const int DefaultDiskCacheMegabytes = 500;

    /// <summary>Durée de cache des miniatures par défaut (minutes).</summary>
    public const int DefaultThumbnailMinutes = 15;

    /// <summary>Budget de claims distincts par fenêtre, par défaut.</summary>
    public const int DefaultGlobalNewClaims = 2;

    /// <summary>Fenêtre du budget par défaut (secondes).</summary>
    public const int DefaultWindowSeconds = 120;

    /// <summary>Plafond global de relais par défaut.</summary>
    public const int DefaultMaxRelays = 4;

    /// <summary>Plafond global de résolutions RSS par défaut.</summary>
    public const int DefaultRssResolutions = 6;

    /// <summary>Durée de vie maximale d'un relais par défaut (minutes).</summary>
    public const int DefaultRelayLeaseMinutes = 240;

    /// <summary>Nombre d'emplacements de canaux privés par défaut.</summary>
    public const int DefaultUserChannelSlots = 12;

    /// <summary>Nombre minimal d'emplacements de canaux privés.</summary>
    public const int MinUserChannelSlots = 2;

    /// <summary>Préfixe de recherche Odysee par défaut.</summary>
    public const string DefaultSearchPrefix = "ody:";

    /// <summary>Maximum number of users for whom the plugin can be disabled.</summary>
    public const int MaxDisabledUsers = 256;

    /// <summary>Default language of the plugin texts and admin page.</summary>
    public const string DefaultLanguage = "en";

    /// <summary>Gets the supported languages (equal to <c>Domain.PluginText.Languages</c>, checked by a test: the
    /// Configuration layer depends on no other layer).</summary>
    public static IReadOnlyList<string> SupportedLanguages { get; } = new[] { "en", "fr" };

    /// <summary>
    /// Supported language for a configured value (case-insensitive; unknown or empty: English).
    /// </summary>
    /// <param name="language">Configured value.</param>
    /// <returns>A supported language.</returns>
    public static string NormalizeLanguage(string? language)
    {
        var value = language?.Trim().ToLowerInvariant();
        return value is not null && SupportedLanguages.Contains(value, StringComparer.Ordinal) ? value : DefaultLanguage;
    }

    /// <summary>
    /// Indique si un préfixe de recherche est valide : 2 à 8 caractères parmi lettres ASCII, chiffres et <c>:</c>, au
    /// moins une lettre ou un chiffre.
    /// </summary>
    /// <param name="prefix">Préfixe.</param>
    /// <returns>Vrai si valide.</returns>
    public static bool IsValidSearchPrefix(string? prefix)
        => prefix is { Length: >= 2 and <= 8 }
           && prefix.All(c => char.IsAsciiLetterOrDigit(c) || c == ':')
           && prefix.Any(char.IsAsciiLetterOrDigit);

    /// <summary>
    /// Ramène chaque valeur dans ses bornes et fixe la version du schéma.
    /// </summary>
    /// <param name="configuration">Configuration à corriger sur place.</param>
    /// <returns>Noms des réglages corrigés (pour un avertissement sans valeur).</returns>
    public static IReadOnlyList<string> Normalize(PluginConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var corrected = new List<string>();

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

        Bound(configuration.DiskCacheMaxMegabytes, 50, 500, v => configuration.DiskCacheMaxMegabytes = v, nameof(PluginConfiguration.DiskCacheMaxMegabytes), corrected);
        Bound(configuration.ThumbnailCacheMinutes, 1, 60, v => configuration.ThumbnailCacheMinutes = v, nameof(PluginConfiguration.ThumbnailCacheMinutes), corrected);
        Bound(configuration.GlobalNewClaimsPerWindow, 1, 10, v => configuration.GlobalNewClaimsPerWindow = v, nameof(PluginConfiguration.GlobalNewClaimsPerWindow), corrected);
        Bound(configuration.RateWindowSeconds, 30, 600, v => configuration.RateWindowSeconds = v, nameof(PluginConfiguration.RateWindowSeconds), corrected);
        Bound(configuration.MaxRelaysGlobal, 1, 16, v => configuration.MaxRelaysGlobal = v, nameof(PluginConfiguration.MaxRelaysGlobal), corrected);
        Bound(configuration.GlobalRssResolutionsPerWindow, 2, 30, v => configuration.GlobalRssResolutionsPerWindow = v, nameof(PluginConfiguration.GlobalRssResolutionsPerWindow), corrected);
        Bound(configuration.RelayLeaseMaxMinutes, 15, 720, v => configuration.RelayLeaseMaxMinutes = v, nameof(PluginConfiguration.RelayLeaseMaxMinutes), corrected);
        Bound(configuration.UserChannelSlots, MinUserChannelSlots, Domain.ItemIdentity.MaxSlots, v => configuration.UserChannelSlots = v, nameof(PluginConfiguration.UserChannelSlots), corrected);

        var prefix = configuration.SearchPrefix?.Trim();
        if (IsValidSearchPrefix(prefix))
        {
            configuration.SearchPrefix = prefix!;
        }
        else
        {
            configuration.SearchPrefix = DefaultSearchPrefix;
            corrected.Add(nameof(PluginConfiguration.SearchPrefix));
        }

        var language = NormalizeLanguage(configuration.Language);
        if (!string.Equals(language, configuration.Language, StringComparison.Ordinal))
        {
            if (!string.Equals(language, configuration.Language?.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                corrected.Add(nameof(PluginConfiguration.Language));
            }

            configuration.Language = language;
        }

        var disabled = (configuration.DisabledUserIds ?? Array.Empty<Guid>()).Where(id => id != Guid.Empty).Distinct().Take(MaxDisabledUsers).ToArray();
        if (configuration.DisabledUserIds is null || disabled.Length != configuration.DisabledUserIds.Length)
        {
            configuration.DisabledUserIds = disabled;
            corrected.Add(nameof(PluginConfiguration.DisabledUserIds));
        }

        // Le plafond de résolutions RSS (claims engagés compris) ne peut pas être inférieur au budget de nouveaux claims.
        if (configuration.GlobalRssResolutionsPerWindow < configuration.GlobalNewClaimsPerWindow)
        {
            configuration.GlobalRssResolutionsPerWindow = configuration.GlobalNewClaimsPerWindow;
            corrected.Add(nameof(PluginConfiguration.GlobalRssResolutionsPerWindow));
        }

        if (configuration.SourceModelVersion < 0)
        {
            configuration.SourceModelVersion = 0;
        }

        configuration.ConfigVersion = PluginConfiguration.CurrentConfigVersion;
        return corrected;
    }

    private static void Bound(int value, int min, int max, Action<int> set, string name, List<string> corrected)
    {
        // Hors bornes : ramené à la borne la plus proche (600 Mo -> 500, 0 min -> 1).
        var bounded = Math.Clamp(value, min, max);
        if (bounded != value)
        {
            set(bounded);
            corrected.Add(name);
        }
    }
}
