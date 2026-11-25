using System.Collections.Generic;

namespace Jellyfin.Plugin.Odysee.Configuration;

/// <summary>
/// Accès injectable à la configuration courante (ADR-001 §3 : plus de <c>Plugin.Instance</c> dans le code métier).
/// </summary>
public interface IPluginConfigurationAccessor
{
    /// <summary>Gets la configuration courante (valeurs par défaut si le plugin n'est pas encore instancié).</summary>
    PluginConfiguration Current { get; }

    /// <summary>
    /// Enregistre la valeur de contrôle de la clé d'identité (seule écriture du plugin dans sa configuration hors page
    /// d'administration).
    /// </summary>
    /// <param name="value">Valeur de contrôle (non secrète).</param>
    void SetIdentityCheckValue(string value);

    /// <summary>
    /// Enregistre la valeur de contrôle d'une clé acceptée par une réinitialisation explicite : elle devient la valeur
    /// de contrôle courante ET la valeur « acceptée » (non secrète).
    /// </summary>
    /// <param name="value">Valeur de contrôle de la nouvelle clé.</param>
    void AcceptIdentityReset(string value);

    /// <summary>
    /// Note la migration vers les canaux privés (écriture du plugin lui-même, jamais d'une requête).
    /// </summary>
    /// <param name="version">Version appliquée.</param>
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
