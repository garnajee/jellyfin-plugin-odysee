using System;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Domain;

namespace Jellyfin.Plugin.Odysee.Odysee.Abstractions;

/// <summary>Signed stream URL. NEVER LOG IT IN CLEAR (<c>Security.LogRedactor</c>).</summary>
/// <param name="Url">Signed URL.</param>
/// <param name="ExpiresAt">Announced expiration (<c>rss_exp</c>), if known.</param>
public sealed record SignedStreamUrl(Uri Url, DateTimeOffset? ExpiresAt)
{
    /// <inheritdoc />
    public override string ToString() => "SignedStreamUrl(***)";
}

/// <summary>
/// Locates a claim's stream (RSS route in batch L3, api-inventory §4.3).
/// </summary>
/// <remarks>
/// Only accepts a <see cref="VerifiedFreeClaim"/>, which only <see cref="ClaimAccessGuard"/> produces: no stream call
/// without the guard, by construction (ADR-001 §2). This is the only dependency from <c>Odysee.Abstractions</c> to
/// <c>Domain</c>, a named exception verified by the architecture test.
/// </remarks>
public interface IOdyseeStreamLocator
{
    /// <summary>
    /// Obtains a fresh signed URL.
    /// </summary>
    /// <param name="claim">Claim verified as free.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The signed URL, or null if Odysee does not provide it.</returns>
    Task<SignedStreamUrl?> LocateAsync(VerifiedFreeClaim claim, CancellationToken cancellationToken);
}
