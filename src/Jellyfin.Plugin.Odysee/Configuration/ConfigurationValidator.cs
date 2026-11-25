using System;
using System.Collections.Generic;
using System.Linq;

namespace Jellyfin.Plugin.Odysee.Configuration;

/// <summary>
/// Validation and bounding of the configuration (ADR-006 §2: an invalid value is clamped back into its bounds).
/// </summary>
public static class ConfigurationValidator
{
    /// <summary>Default disk cache size (MB).</summary>
    public const int DefaultDiskCacheMegabytes = 500;

    /// <summary>Default thumbnail cache duration (minutes).</summary>
    public const int DefaultThumbnailMinutes = 15;

    /// <summary>Default budget of distinct claims per window.</summary>
    public const int DefaultGlobalNewClaims = 2;

    /// <summary>Default budget window (seconds).</summary>
    public const int DefaultWindowSeconds = 120;

    /// <summary>Default global relay cap.</summary>
    public const int DefaultMaxRelays = 4;

    /// <summary>Default global RSS resolution cap.</summary>
    public const int DefaultRssResolutions = 6;

    /// <summary>Default maximum lifetime of a relay (minutes).</summary>
    public const int DefaultRelayLeaseMinutes = 240;

    /// <summary>Default number of private channel slots.</summary>
    public const int DefaultUserChannelSlots = 12;

    /// <summary>Minimum number of private channel slots.</summary>
    public const int MinUserChannelSlots = 2;

    /// <summary>Default Odysee search prefix.</summary>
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
    /// Indicates whether a search prefix is valid: 2 to 8 characters among ASCII letters, digits and <c>:</c>, with at
    /// least one letter or digit.
    /// </summary>
    /// <param name="prefix">Prefix.</param>
    /// <returns>True if valid.</returns>
    public static bool IsValidSearchPrefix(string? prefix)
        => prefix is { Length: >= 2 and <= 8 }
           && prefix.All(c => char.IsAsciiLetterOrDigit(c) || c == ':')
           && prefix.Any(char.IsAsciiLetterOrDigit);

    /// <summary>
    /// Clamps each value into its bounds and sets the schema version.
    /// </summary>
    /// <param name="configuration">Configuration to correct in place.</param>
    /// <returns>Names of the corrected settings (for a warning without values).</returns>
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

        // The RSS resolution cap (committed claims included) cannot be lower than the new claims budget.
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
        // Out of bounds: clamped to the nearest bound (600 MB -> 500, 0 min -> 1).
        var bounded = Math.Clamp(value, min, max);
        if (bounded != value)
        {
            set(bounded);
            corrected.Add(name);
        }
    }
}
