namespace Jellyfin.Plugin.Odysee.Security;

/// <summary>Outcome of a request to reset the identity key.</summary>
public enum IdentityResetOutcome
{
    /// <summary>New key accepted, channel re-enabled.</summary>
    Accepted,

    /// <summary>The current key is healthy: nothing to reset.</summary>
    NotNeeded,

    /// <summary>The key checks have not been able to run yet (database unreadable or not ready).</summary>
    NotReady,

    /// <summary>The new key could not be written.</summary>
    Failed,
}

/// <summary>State of the identity key, without any secret data.</summary>
/// <param name="Available">True if the key is loaded and consistent.</param>
/// <param name="Pending">True if the checks have not been able to run yet.</param>
/// <param name="Reason">Reason for the deactivation (without secret), otherwise null.</param>
public sealed record IdentityKeyStatus(bool Available, bool Pending, string? Reason);

/// <summary>
/// Administration of the items' identity key (ADR-002 §1 a, ADR-006 §2): state and explicit reset.
/// </summary>
public interface IIdentityKeyAdministration
{
    /// <summary>Gives the current state of the key.</summary>
    /// <returns>The state.</returns>
    IdentityKeyStatus GetStatus();

    /// <summary>
    /// Accepts a new identity key. Refused if the current key is healthy. The items created with the old key
    /// become orphans (resume positions lost) and are purged at the next listing.
    /// </summary>
    /// <returns>The outcome.</returns>
    IdentityResetOutcome AcceptNewKey();
}
