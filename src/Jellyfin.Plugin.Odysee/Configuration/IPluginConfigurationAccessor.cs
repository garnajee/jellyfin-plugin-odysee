using System.Collections.Generic;

namespace Jellyfin.Plugin.Odysee.Configuration;

/// <summary>
/// Injectable access to the current configuration (ADR-001 §3: no more <c>Plugin.Instance</c> in business code).
/// </summary>
public interface IPluginConfigurationAccessor
{
    /// <summary>Gets the current configuration (default values if the plugin is not yet instantiated).</summary>
    PluginConfiguration Current { get; }

    /// <summary>
    /// Stores the identity key check value (the plugin's only write to its configuration outside the
    /// administration page).
    /// </summary>
    /// <param name="value">Check value (not secret).</param>
    void SetIdentityCheckValue(string value);

    /// <summary>
    /// Stores the check value of a key accepted by an explicit reset: it becomes the current check value
    /// AND the "accepted" value (not secret).
    /// </summary>
    /// <param name="value">Check value of the new key.</param>
    void AcceptIdentityReset(string value);

    /// <summary>
    /// Records the migration to private channels (a write by the plugin itself, never from a request).
    /// </summary>
    /// <param name="version">Applied version.</param>
    void SetUserChannelMigrationVersion(int version);

    /// <summary>Records the stored item rating cleanup version.</summary>
    /// <param name="version">Applied version.</param>
    void SetItemRatingVersion(int version);

    /// <summary>Records the language of the texts already rewritten on stored videos.</summary>
    /// <param name="language">Applied language.</param>
    void SetItemTextLanguage(string language);

    /// <summary>Replaces the users for whom the plugin is disabled (dedicated admin endpoint only).</summary>
    /// <param name="userIds">Validated Ids.</param>
    void SetDisabledUserIds(IReadOnlyCollection<System.Guid> userIds);
}
