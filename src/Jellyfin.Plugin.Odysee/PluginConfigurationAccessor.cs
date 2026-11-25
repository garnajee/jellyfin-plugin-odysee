using Jellyfin.Plugin.Odysee.Configuration;

namespace Jellyfin.Plugin.Odysee;

/// <summary>
/// Lit la configuration du plugin. Seul endroit, avec <see cref="Plugin"/>, qui touche <c>Plugin.Instance</c> :
/// le plugin est instancié par <c>PluginManager</c>, hors du conteneur de services (ADR-001 §3).
/// </summary>
public sealed class PluginConfigurationAccessor : IPluginConfigurationAccessor
{
    private static readonly PluginConfiguration _defaults = new();

    /// <inheritdoc />
    public PluginConfiguration Current => Plugin.Instance?.Configuration ?? _defaults;

    /// <inheritdoc />
    public void AcceptIdentityReset(string value)
    {
        if (Plugin.Instance is { } plugin)
        {
            plugin.AcceptIdentityReset(value);
        }
    }

    /// <inheritdoc />
    public void SetUserChannelMigrationVersion(int version) => Plugin.Instance?.SetUserChannelMigrationVersion(version);

    /// <inheritdoc />
    public void SetItemRatingVersion(int version) => Plugin.Instance?.SetItemRatingVersion(version);

    /// <inheritdoc />
    public void SetItemTextLanguage(string language) => Plugin.Instance?.SetItemTextLanguage(language);

    /// <inheritdoc />
    public void SetDisabledUserIds(System.Collections.Generic.IReadOnlyCollection<System.Guid> userIds) => Plugin.Instance?.SetDisabledUserIds(userIds);

    /// <inheritdoc />
    public void SetIdentityCheckValue(string value)
    {
        if (Plugin.Instance is { } plugin)
        {
            plugin.SetIdentityCheckValue(value);
        }
    }
}
