using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.Odysee.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.Odysee;

/// <summary>
/// Point d'entrée du plugin Odysee.
/// </summary>
/// <remarks>
/// Constructeur inchangé depuis le prototype (seule signature prouvée en conteneur 12.4). Aucun secret n'est créé ni
/// stocké ici : voir <see cref="Security.IPluginKeyStore"/>.
/// </remarks>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    /// <summary>
    /// Initializes a new instance of the <see cref="Plugin"/> class.
    /// </summary>
    /// <param name="applicationPaths">Chemins de l'application.</param>
    /// <param name="xmlSerializer">Sérialiseur XML.</param>
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
        MigrateConfiguration();
    }

    /// <summary>
    /// Gets l'instance courante (null hors serveur, par exemple dans les tests). Lue uniquement par
    /// <see cref="PluginConfigurationAccessor"/>.
    /// </summary>
    public static Plugin? Instance { get; private set; }

    /// <inheritdoc />
    public override string Name => OdyseeConstants.ChannelName;

    /// <inheritdoc />
    public override Guid Id => Guid.Parse(OdyseeConstants.PluginGuid);

    /// <inheritdoc />
    public override string Description => "Free Odysee videos in Jellyfin, direct play without transcoding.";

    /// <summary>
    /// Page d'administration, statique (la ressource est servie sans authentification : aucune donnée intégrée).
    /// </summary>
    /// <returns>La page.</returns>
    public IEnumerable<PluginPageInfo> GetPages()
    {
        yield return new PluginPageInfo
        {
            Name = "Odysee",
            DisplayName = "Odysee",
            EmbeddedResourcePath = GetType().Namespace + ".Configuration.configPage.html",
            EnableInMainMenu = true,
            MenuSection = "server",
            MenuIcon = "ondemand_video",
        };
    }

    /// <inheritdoc />
    public override void UpdateConfiguration(BasePluginConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (configuration is PluginConfiguration incoming)
        {
            KeepPluginManagedFields(incoming, Configuration);
            ConfigurationValidator.Normalize(incoming);
        }

        base.UpdateConfiguration(configuration);
        ConfigurationEvents.NotifyApplied();
    }

    /// <summary>
    /// Écrit la valeur de contrôle de la clé d'identité (appelé par le plugin lui-même, jamais par une requête).
    /// </summary>
    /// <param name="value">Valeur de contrôle (non secrète).</param>
    public void SetIdentityCheckValue(string value)
    {
        Configuration.IdentityCheckValue = value ?? string.Empty;
        SaveConfiguration();
    }

    /// <summary>
    /// Enregistre une nouvelle clé d'identité acceptée par l'administrateur (jamais appelé par une requête de configuration).
    /// </summary>
    /// <param name="value">Valeur de contrôle de la nouvelle clé (non secrète).</param>
    public void AcceptIdentityReset(string value)
    {
        Configuration.IdentityCheckValue = value ?? string.Empty;
        Configuration.IdentityResetAcceptedValue = value ?? string.Empty;
        SaveConfiguration();
    }

    /// <summary>
    /// Note la migration du modèle de source (appelé par le plugin lui-même, jamais par une requête).
    /// </summary>
    /// <param name="version">Version appliquée.</param>
    public void SetSourceModelVersion(int version)
    {
        Configuration.SourceModelVersion = version;
        SaveConfiguration();
    }

    /// <summary>
    /// Records the stored item rating cleanup version (plugin only, never a request).
    /// </summary>
    /// <param name="version">Applied version.</param>
    public void SetItemRatingVersion(int version)
    {
        Configuration.ItemRatingVersion = version;
        SaveConfiguration();
    }

    /// <summary>
    /// Copies onto a configuration received from a request the fields that only the plugin (or a dedicated endpoint) may
    /// change.
    /// </summary>
    /// <param name="incoming">Configuration received.</param>
    /// <param name="current">Current configuration.</param>
    internal static void KeepPluginManagedFields(PluginConfiguration incoming, PluginConfiguration current)
    {
        ArgumentNullException.ThrowIfNull(incoming);
        ArgumentNullException.ThrowIfNull(current);

        // La valeur de contrôle de la clé d'identité n'est jamais modifiable par une requête (ni effacée, ni forgée).
        incoming.IdentityCheckValue = current.IdentityCheckValue;
        incoming.IdentityResetAcceptedValue = current.IdentityResetAcceptedValue;

        // L'état de migration du modèle de source n'est jamais modifiable par une requête.
        incoming.SourceModelVersion = current.SourceModelVersion;
        incoming.UserChannelMigrationVersion = current.UserChannelMigrationVersion;
        incoming.ItemRatingVersion = current.ItemRatingVersion;
        incoming.ItemTextLanguage = current.ItemTextLanguage;

        // Disabled users change only through POST Odysee/Admin/Users/Disabled (purge confirmation): a generic save, or a
        // page holding a stale copy, never re-enables nor disables anyone.
        incoming.DisabledUserIds = current.DisabledUserIds;
    }

    /// <summary>
    /// Replaces the users for whom the plugin is disabled (dedicated admin endpoint only), then notifies the change.
    /// </summary>
    /// <param name="userIds">Validated Ids.</param>
    public void SetDisabledUserIds(IReadOnlyCollection<Guid> userIds)
    {
        ArgumentNullException.ThrowIfNull(userIds);
        Configuration.DisabledUserIds = userIds.ToArray();
        ConfigurationValidator.Normalize(Configuration);
        SaveConfiguration();
        ConfigurationEvents.NotifyApplied();
    }

    /// <summary>
    /// Records the language of the texts rewritten on stored videos (plugin only, never a request).
    /// </summary>
    /// <param name="language">Applied language.</param>
    public void SetItemTextLanguage(string language)
    {
        Configuration.ItemTextLanguage = language ?? string.Empty;
        SaveConfiguration();
    }

    /// <summary>
    /// Note la migration vers les canaux privés (appelé par le plugin lui-même, jamais par une requête).
    /// </summary>
    /// <param name="version">Version appliquée.</param>
    public void SetUserChannelMigrationVersion(int version)
    {
        Configuration.UserChannelMigrationVersion = version;
        SaveConfiguration();
    }

    /// <summary>
    /// Migration du schéma : une configuration du prototype (version 0) est normalisée puis sauvegardée une fois,
    /// ce qui efface du fichier XML l'ancien secret HMAC <c>PlayTokenSecret</c> (audit F6), ignoré à la lecture.
    /// </summary>
    private void MigrateConfiguration()
    {
        // Normalisé à CHAQUE chargement (fichier XML édité à la main) ; sauvegardé seulement si quelque chose a changé.
        var needsSave = Configuration.ConfigVersion < PluginConfiguration.CurrentConfigVersion;
        var corrected = ConfigurationValidator.Normalize(Configuration);
        if (needsSave || corrected.Count > 0)
        {
            SaveConfiguration();
        }
    }
}
