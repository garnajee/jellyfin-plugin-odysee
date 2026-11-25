using Jellyfin.Plugin.Odysee.Configuration;

namespace Jellyfin.Plugin.Odysee;

/// <summary>
/// Reads the plugin configuration. The only place, with <see cref="Plugin"/>, that touches <c>Plugin.Instance</c>:
/// the plugin is instantiated by <c>PluginManager</c>, outside the service container (ADR-001 §3).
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
