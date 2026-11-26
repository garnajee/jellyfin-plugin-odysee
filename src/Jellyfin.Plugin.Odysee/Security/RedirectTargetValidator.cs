using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.Odysee.Security;

/// <summary>Resolves a host name to addresses (injectable for tests).</summary>
/// <param name="host">Host name.</param>
/// <param name="cancellationToken">Cancellation.</param>
/// <returns>The addresses.</returns>
public delegate Task<IPAddress[]> DnsResolver(string host, CancellationToken cancellationToken);

/// <summary>Reason for a refusal of the redirect target.</summary>
public enum RedirectRefusal
{
    /// <summary>Target accepted.</summary>
    None,

    /// <summary>Shape refused (scheme, port, credentials, literal IP, control character, fragment).</summary>
    Form,

    /// <summary>Host outside the closed list.</summary>
    Host,

    /// <summary>DNS resolution failed or empty.</summary>
    Unresolved,

    /// <summary>At least one resolved address is not public (ADR-005 §2).</summary>
    NonPublicAddress,
}

/// <summary>
/// Validation of the signed <c>Location</c> before issuing the 302 of the loopback endpoint (ADR-003 §3c, RS-M9, caveat M1):
/// absolute <c>https</c> URL on port 443, DNS host of the closed list, without credentials, literal IP or control
/// character; DNS resolution of which <b>all</b> addresses are public according to <see cref="IpAddressPolicy"/>.
/// Accepted limit (ADR-003 §3c): the host's client does its own resolution again, with no possible pinning.
/// </summary>
public sealed class RedirectTargetValidator
{
    private readonly DnsResolver _resolver;
    private readonly HashSet<string> _allowedHosts;

    /// <summary>
    /// Initializes a new instance of the <see cref="RedirectTargetValidator"/> class.
    /// </summary>
    /// <param name="resolver">DNS resolver.</param>
    /// <param name="allowedHosts">Accepted hosts (case-insensitive comparison).</param>
    public RedirectTargetValidator(DnsResolver resolver, IEnumerable<string> allowedHosts)
    {
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        ArgumentNullException.ThrowIfNull(allowedHosts);
        _allowedHosts = new HashSet<string>(allowedHosts, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Validates the target.
    /// </summary>
    /// <param name="target">URL obtained through the RSS path.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns><see cref="RedirectRefusal.None"/> if the target is acceptable.</returns>
    public async Task<RedirectRefusal> ValidateAsync(Uri? target, CancellationToken cancellationToken)
    {
        if (target is null || !target.IsAbsoluteUri
            || !string.Equals(target.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)
            || target.Port != 443
            || !string.IsNullOrEmpty(target.UserInfo)
            || target.HostNameType != UriHostNameType.Dns
            || IPAddress.TryParse(target.DnsSafeHost, out _)
            || !string.IsNullOrEmpty(target.Fragment)
            || target.OriginalString.Any(char.IsControl))
        {
            return RedirectRefusal.Form;
        }

        if (!_allowedHosts.Contains(target.Host))
        {
            return RedirectRefusal.Host;
        }

        IPAddress[] addresses;
        try
        {
            addresses = await _resolver(target.DnsSafeHost, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException)
        {
            return RedirectRefusal.Unresolved;
        }

        if (addresses is null || addresses.Length == 0)
        {
            return RedirectRefusal.Unresolved;
        }

        // The whole set is refused if ONE address is not public (same rule as the image fetcher).
        return addresses.All(IpAddressPolicy.IsAllowed) ? RedirectRefusal.None : RedirectRefusal.NonPublicAddress;
    }
}
