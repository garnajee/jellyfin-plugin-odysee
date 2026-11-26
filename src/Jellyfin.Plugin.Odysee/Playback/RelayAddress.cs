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

/// <summary>Loopback endpoint address: URL base and expected <c>Host</c> value.</summary>
/// <param name="BaseUrl">Base, e.g. <c>http://127.0.0.1:8096</c> + Jellyfin BaseUrl.</param>
/// <param name="Host">Host with port, e.g. <c>127.0.0.1:8096</c>.</param>
/// <param name="Rule">Rule applied (log).</param>
public sealed record RelayEndpoint(string BaseUrl, string Host, string Rule);

/// <summary>
/// Computes at runtime the loopback endpoint address (ADR-003 §4, VERIFIED L0.10): Kestrel listening interfaces
/// (<c>INetworkManager.GetAllBindInterfaces(false)</c>, <c>MediaBrowser.Common/Net/INetworkManager.cs</c> L38, v12.4);
/// "all interfaces" or empty list -> 127.0.0.1 (or [::1] if IPv4 is disabled); a bound loopback address
/// -> that one; otherwise the first interface. HTTP port of the host and BaseUrl of the network configuration.
/// HTTPS only: NOT VERIFIED (Kestrel always listens on the HTTP port according to the code, not tested).
/// </summary>
public sealed class RelayAddress
{
    /// <summary>Loopback endpoint route, relative to the base.</summary>
    public const string RelayRoute = "/Odysee/Relay/";

    private readonly INetworkManager _network;
    private readonly IServerApplicationHost _appHost;
    private readonly IServerConfigurationManager _config;

    /// <summary>
    /// Initializes a new instance of the <see cref="RelayAddress"/> class.
    /// </summary>
    /// <param name="network">Host network.</param>
    /// <param name="appHost">Host (HTTP port).</param>
    /// <param name="config">Configuration (IPv4, BaseUrl).</param>
    public RelayAddress(INetworkManager network, IServerApplicationHost appHost, IServerConfigurationManager config)
    {
        _network = network;
        _appHost = appHost;
        _config = config;
    }

    /// <summary>
    /// Current address (recomputed on each call: follows the network configuration).
    /// </summary>
    /// <returns>The address.</returns>
    public RelayEndpoint Current()
    {
        var network = _config.GetNetworkConfiguration();
        var binds = _network.GetAllBindInterfaces(false).Select(b => b.Address).ToList();
        return Compute(binds, network.EnableIPv4, _appHost.HttpPort, network.BaseUrl);
    }

    /// <summary>
    /// Pure algorithm (testable).
    /// </summary>
    /// <param name="binds">Listening addresses.</param>
    /// <param name="enableIPv4">IPv4 enabled.</param>
    /// <param name="port">HTTP port.</param>
    /// <param name="baseUrl">Jellyfin BaseUrl (e.g. <c>/jellyfin</c>).</param>
    /// <returns>The address.</returns>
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
