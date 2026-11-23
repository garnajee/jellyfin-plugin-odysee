using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.Odysee.Security;

/// <summary>Résout un nom d'hôte en adresses (injectable pour les tests).</summary>
/// <param name="host">Nom d'hôte.</param>
/// <param name="cancellationToken">Annulation.</param>
/// <returns>Les adresses.</returns>
public delegate Task<IPAddress[]> DnsResolver(string host, CancellationToken cancellationToken);

/// <summary>Raison d'un refus de la cible de redirection.</summary>
public enum RedirectRefusal
{
    /// <summary>Cible acceptée.</summary>
    None,

    /// <summary>Forme refusée (schéma, port, identifiants, IP littérale, caractère de contrôle, fragment).</summary>
    Form,

    /// <summary>Hôte hors de la liste fermée.</summary>
    Host,

    /// <summary>Résolution DNS en échec ou vide.</summary>
    Unresolved,

    /// <summary>Au moins une adresse résolue n'est pas publique (ADR-005 §2).</summary>
    NonPublicAddress,
}

/// <summary>
/// Validation du <c>Location</c> signé avant d'émettre la 302 du point loopback (ADR-003 §3c, RS-M9, réserve M1) :
/// URL absolue <c>https</c> sur le port 443, hôte DNS de la liste fermée, sans identifiants ni IP littérale ni caractère
/// de contrôle ; résolution DNS dont <b>toutes</b> les adresses sont publiques selon <see cref="IpAddressPolicy"/>.
/// Limite acceptée (ADR-003 §3c) : le client de l'hôte refait sa propre résolution, sans épinglage possible.
/// </summary>
public sealed class RedirectTargetValidator
{
    private readonly DnsResolver _resolver;
    private readonly HashSet<string> _allowedHosts;

    /// <summary>
    /// Initializes a new instance of the <see cref="RedirectTargetValidator"/> class.
    /// </summary>
    /// <param name="resolver">Résolveur DNS.</param>
    /// <param name="allowedHosts">Hôtes acceptés (comparaison insensible à la casse).</param>
    public RedirectTargetValidator(DnsResolver resolver, IEnumerable<string> allowedHosts)
    {
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        ArgumentNullException.ThrowIfNull(allowedHosts);
        _allowedHosts = new HashSet<string>(allowedHosts, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Valide la cible.
    /// </summary>
    /// <param name="target">URL obtenue par la voie RSS.</param>
    /// <param name="cancellationToken">Annulation.</param>
    /// <returns><see cref="RedirectRefusal.None"/> si la cible est acceptable.</returns>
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

        // Tout l'ensemble est refusé si UNE adresse n'est pas publique (même règle que le récupérateur d'images).
        return addresses.All(IpAddressPolicy.IsAllowed) ? RedirectRefusal.None : RedirectRefusal.NonPublicAddress;
    }
}
