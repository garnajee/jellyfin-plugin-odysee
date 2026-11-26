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
/// Entry point of the Odysee plugin.
/// </summary>
/// <remarks>
/// Constructor unchanged since the prototype (the only signature proven in a 12.4 container). No secret is created or
/// stored here: see <see cref="Security.IPluginKeyStore"/>.
/// </remarks>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    /// <summary>
    /// Initializes a new instance of the <see cref="Plugin"/> class.
    /// </summary>
    /// <param name="applicationPaths">Application paths.</param>
    /// <param name="xmlSerializer">XML serializer.</param>
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
        MigrateConfiguration();
    }

    /// <summary>
    /// Gets the current instance (null outside the server, for example in tests). Read only by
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
    /// Static administration page (the resource is served without authentication: no embedded data).
    /// </summary>
    /// <returns>The page.</returns>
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
    /// Writes the identity key check value (called by the plugin itself, never by a request).
    /// </summary>
    /// <param name="value">Check value (not secret).</param>
    public void SetIdentityCheckValue(string value)
    {
        Configuration.IdentityCheckValue = value ?? string.Empty;
        SaveConfiguration();
    }

    /// <summary>
    /// Records a new identity key accepted by the administrator (never called by a configuration request).
    /// </summary>
    /// <param name="value">Check value of the new key (not secret).</param>
    public void AcceptIdentityReset(string value)
    {
        Configuration.IdentityCheckValue = value ?? string.Empty;
        Configuration.IdentityResetAcceptedValue = value ?? string.Empty;
        SaveConfiguration();
    }

    /// <summary>
    /// Records the source model migration (called by the plugin itself, never by a request).
    /// </summary>
    /// <param name="version">Applied version.</param>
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

        // The identity key check value is never modifiable by a request (neither erased nor forged).
        incoming.IdentityCheckValue = current.IdentityCheckValue;
        incoming.IdentityResetAcceptedValue = current.IdentityResetAcceptedValue;

        // The source model migration state is never modifiable by a request.
        incoming.SourceModelVersion = current.SourceModelVersion;
        incoming.UserChannelMigrationVersion = current.UserChannelMigrationVersion;
        incoming.ItemRatingVersion = current.ItemRatingVersion;
        incoming.ItemTextLanguage = current.ItemTextLanguage;

        // Language epoch: copied, never taken from the request; one more when the (normalized) language changes.
        incoming.LanguageEpoch = current.LanguageEpoch;
        if (!string.Equals(
            ConfigurationValidator.NormalizeLanguage(incoming.Language),
            ConfigurationValidator.NormalizeLanguage(current.Language),
            StringComparison.Ordinal))
        {
            incoming.LanguageEpoch = current.LanguageEpoch == int.MaxValue ? 1 : Math.Max(0, current.LanguageEpoch) + 1;
        }

        // Folder epoch (v0.4.0): copied, never taken from the request; one more when Trending or Recent is shown or hidden.
        incoming.FolderEpoch = current.FolderEpoch;
        if (incoming.ShowTrending != current.ShowTrending || incoming.ShowRecent != current.ShowRecent)
        {
            incoming.FolderEpoch = current.FolderEpoch == int.MaxValue ? 1 : Math.Max(0, current.FolderEpoch) + 1;
        }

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
    /// Records the migration to private channels (called by the plugin itself, never by a request).
    /// </summary>
    /// <param name="version">Applied version.</param>
    public void SetUserChannelMigrationVersion(int version)
    {
        Configuration.UserChannelMigrationVersion = version;
        SaveConfiguration();
    }

    /// <summary>
    /// Schema migration: a prototype configuration (version 0) is normalized then saved once,
    /// which erases the former HMAC secret <c>PlayTokenSecret</c> (audit F6), ignored on read, from the XML file.
    /// </summary>
    private void MigrateConfiguration()
    {
        // Normalized on EVERY load (hand-edited XML file); saved only if something changed.
        var needsSave = Configuration.ConfigVersion < PluginConfiguration.CurrentConfigVersion;
        var corrected = ConfigurationValidator.Normalize(Configuration);
        if (needsSave || corrected.Count > 0)
        {
            SaveConfiguration();
        }
    }
}
