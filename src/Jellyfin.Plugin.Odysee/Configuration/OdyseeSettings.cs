using System;

namespace Jellyfin.Plugin.Odysee.Configuration;

/// <summary>
/// Réglages dérivés de la configuration, abstraits pour les tests. Aucun secret ici (audit F6).
/// </summary>
public interface IOdyseeSettings
{
    /// <summary>Gets la classification appliquée (A4).</summary>
    string OfficialRating { get; }

    /// <summary>Gets a value indicating whether les contenus payants et membres sont affichés comme indisponibles (A5).</summary>
    bool ShowRestrictedAsUnavailable { get; }
}

/// <summary>
/// Réglages lus dans la configuration du plugin.
/// </summary>
public sealed class PluginOdyseeSettings : IOdyseeSettings
{
    private readonly IPluginConfigurationAccessor _configuration;

    /// <summary>
    /// Initializes a new instance of the <see cref="PluginOdyseeSettings"/> class.
    /// </summary>
    /// <param name="configuration">Accès à la configuration.</param>
    public PluginOdyseeSettings(IPluginConfigurationAccessor configuration)
    {
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
    }

    /// <inheritdoc />
    public string OfficialRating => string.IsNullOrWhiteSpace(_configuration.Current.OfficialRating)
        ? PluginConfiguration.DefaultOfficialRating
        : _configuration.Current.OfficialRating.Trim();

    /// <inheritdoc />
    public bool ShowRestrictedAsUnavailable => _configuration.Current.ShowRestrictedAsUnavailable;
}
