using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;

namespace Jellyfin.Plugin.Odysee.Playback;

/// <summary>Adresse du point loopback : base d'URL et valeur <c>Host</c> attendue.</summary>
/// <param name="BaseUrl">Base, ex. <c>http://127.0.0.1:8096</c> + BaseUrl de Jellyfin.</param>
/// <param name="Host">Hôte avec port, ex. <c>127.0.0.1:8096</c>.</param>
/// <param name="Rule">Règle appliquée (journal).</param>
public sealed record RelayEndpoint(string BaseUrl, string Host, string Rule);

/// <summary>
/// Calcule à l'exécution l'adresse du point loopback (ADR-003 §4, VÉRIFIÉ L0.10) : interfaces d'écoute de Kestrel
/// (<c>INetworkManager.GetAllBindInterfaces(false)</c>, <c>MediaBrowser.Common/Net/INetworkManager.cs</c> L38, v12.4) ;
/// « toutes les interfaces » ou liste vide → 127.0.0.1 (ou [::1] si IPv4 est désactivé) ; une adresse de boucle locale
/// liée → celle-ci ; sinon la première interface. Port HTTP de l'hôte et BaseUrl de la configuration réseau.
/// HTTPS seul : NON VÉRIFIÉ (Kestrel écoute toujours le port HTTP d'après le code, non testé).
/// </summary>
public sealed class RelayAddress
{
    /// <summary>Route du point loopback, relative à la base.</summary>
    public const string RelayRoute = "/Odysee/Relay/";

    private readonly INetworkManager _network;
    private readonly IServerApplicationHost _appHost;
    private readonly IServerConfigurationManager _config;

    /// <summary>
    /// Initializes a new instance of the <see cref="RelayAddress"/> class.
    /// </summary>
    /// <param name="network">Réseau de l'hôte.</param>
    /// <param name="appHost">Hôte (port HTTP).</param>
    /// <param name="config">Configuration (IPv4, BaseUrl).</param>
    public RelayAddress(INetworkManager network, IServerApplicationHost appHost, IServerConfigurationManager config)
    {
        _network = network;
        _appHost = appHost;
        _config = config;
    }

    /// <summary>
    /// Adresse courante (recalculée à chaque appel : suit la configuration réseau).
    /// </summary>
    /// <returns>L'adresse.</returns>
    public RelayEndpoint Current()
    {
        var network = _config.GetNetworkConfiguration();
        var binds = _network.GetAllBindInterfaces(false).Select(b => b.Address).ToList();
        return Compute(binds, network.EnableIPv4, _appHost.HttpPort, network.BaseUrl);
    }

    /// <summary>
    /// Algorithme pur (testable).
    /// </summary>
    /// <param name="binds">Adresses d'écoute.</param>
    /// <param name="enableIPv4">IPv4 activé.</param>
    /// <param name="port">Port HTTP.</param>
    /// <param name="baseUrl">BaseUrl de Jellyfin (ex. <c>/jellyfin</c>).</param>
    /// <returns>L'adresse.</returns>
    public static RelayEndpoint Compute(IReadOnlyList<IPAddress> binds, bool enableIPv4, int port, string? baseUrl)
    {
        ArgumentNullException.ThrowIfNull(binds);
        IPAddress chosen;
        string rule;
        if (binds.Count == 0 || binds.Any(b => b.Equals(IPAddress.Any) || b.Equals(IPAddress.IPv6Any)))
        {
            chosen = enableIPv4 ? IPAddress.Loopback : IPAddress.IPv6Loopback;
            rule = "any-interface";
        }
        else if (binds.FirstOrDefault(IPAddress.IsLoopback) is { } loopback)
        {
            chosen = loopback;
            rule = "loopback-bound";
        }
        else
        {
            chosen = binds[0];
            rule = "first-bind";
        }

        if (chosen.IsIPv4MappedToIPv6)
        {
            chosen = chosen.MapToIPv4();
        }

        var hostPart = chosen.AddressFamily == AddressFamily.InterNetworkV6
            ? "[" + new IPAddress(chosen.GetAddressBytes()) + "]"
            : chosen.ToString();
        var host = hostPart + ":" + port.ToString(CultureInfo.InvariantCulture);
        var normalizedBase = string.IsNullOrWhiteSpace(baseUrl) ? string.Empty : "/" + baseUrl.Trim().Trim('/');
        return new RelayEndpoint("http://" + host + normalizedBase, host, rule);
    }
}
