namespace Jellyfin.Plugin.Odysee.Security;

/// <summary>Issue d'une demande de réinitialisation de la clé d'identité.</summary>
public enum IdentityResetOutcome
{
    /// <summary>Nouvelle clé acceptée, canal réactivé.</summary>
    Accepted,

    /// <summary>La clé courante est saine : rien à réinitialiser.</summary>
    NotNeeded,

    /// <summary>Les contrôles de la clé n'ont pas encore pu s'exécuter (base illisible ou pas prête).</summary>
    NotReady,

    /// <summary>La nouvelle clé n'a pas pu être écrite.</summary>
    Failed,
}

/// <summary>État de la clé d'identité, sans aucune donnée secrète.</summary>
/// <param name="Available">Vrai si la clé est chargée et cohérente.</param>
/// <param name="Pending">Vrai si les contrôles n'ont pas encore pu s'exécuter.</param>
/// <param name="Reason">Raison de la désactivation (sans secret), sinon null.</param>
public sealed record IdentityKeyStatus(bool Available, bool Pending, string? Reason);

/// <summary>
/// Administration de la clé d'identité des éléments (ADR-002 §1 a, ADR-006 §2) : état et réinitialisation explicite.
/// </summary>
public interface IIdentityKeyAdministration
{
    /// <summary>Donne l'état courant de la clé.</summary>
    /// <returns>L'état.</returns>
    IdentityKeyStatus GetStatus();

    /// <summary>
    /// Accepte une nouvelle clé d'identité. Refusé si la clé courante est saine. Les éléments créés avec l'ancienne clé
    /// deviennent orphelins (reprises perdues) et sont purgés au listage suivant.
    /// </summary>
    /// <returns>L'issue.</returns>
    IdentityResetOutcome AcceptNewKey();
}
