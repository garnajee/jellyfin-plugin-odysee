// L0 EXPERIMENT (phase 3) — throwaway code, compiled with TreatWarningsAsErrors=false. Never shipped.
#pragma warning disable CS1591, SA1600, CA1812, CA1848, CA2254
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Threading;
using Jellyfin.Plugin.Odysee.Odysee;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Model.Dlna;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.L0;

/// <summary>Process-wide L0 state: relay marker, permits, claim cache, counters.</summary>
public sealed class L0Runtime
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> _permits = new(StringComparer.Ordinal);
    private int _callbackCount;

    /// <summary>Gets the relay marker: 32 random bytes drawn at each start, memory only (ADR-003 §3b).</summary>
    public string Marker { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

    /// <summary>Gets claims seen while listing (avoid any network call in the media-info callback).</summary>
    public ConcurrentDictionary<string, OdyseeClaim> Claims { get; } = new(StringComparer.Ordinal);

    public int NextCallback() => Interlocked.Increment(ref _callbackCount);

    public void GrantPermit(string claimId) => _permits[claimId] = DateTimeOffset.UtcNow.AddSeconds(60);

    public bool HasPermit(string claimId) => _permits.TryGetValue(claimId, out var exp) && exp > DateTimeOffset.UtcNow;

    /// <summary>Parses L0ForceErrors ("claim=Code;claim=Code").</summary>
    public static PlaybackErrorCode? ForcedError(string claimId)
    {
        var raw = Plugin.Instance?.Configuration.L0ForceErrors;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        foreach (var part in raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var kv = part.Split('=', 2, StringSplitOptions.TrimEntries);
            if (kv.Length == 2 && string.Equals(kv[0], claimId, StringComparison.Ordinal)
                && Enum.TryParse<PlaybackErrorCode>(kv[1], true, out var code))
            {
                return code;
            }
        }

        return null;
    }

    public static ISet<string> ExcludedClaims()
        => (Plugin.Instance?.Configuration.L0ExcludeClaimIds ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.Ordinal);
}

/// <summary>ADR-003 §4: loopback relay address computed at runtime from the bind interfaces (L0.10).</summary>
public sealed class L0RelayAddress
{
    private readonly INetworkManager _network;
    private readonly IServerApplicationHost _appHost;
    private readonly IServerConfigurationManager _config;
    private readonly ILogger<L0RelayAddress> _logger;

    public L0RelayAddress(INetworkManager network, IServerApplicationHost appHost, IServerConfigurationManager config, ILogger<L0RelayAddress> logger)
    {
        _network = network;
        _appHost = appHost;
        _config = config;
        _logger = logger;
    }

    /// <summary>Returns e.g. "http://127.0.0.1:8096" (+BaseUrl).</summary>
    public string Compute()
    {
        var binds = _network.GetAllBindInterfaces(false);
        IPAddress chosen;
        string rule;
        if (binds.Count == 0 || binds.Any(b => b.Address.Equals(IPAddress.Any) || b.Address.Equals(IPAddress.IPv6Any)))
        {
            var ipv4 = _config.GetNetworkConfiguration().EnableIPv4;
            chosen = ipv4 ? IPAddress.Loopback : IPAddress.IPv6Loopback;
            rule = "any-interface";
        }
        else if (binds.FirstOrDefault(b => IPAddress.IsLoopback(b.Address)) is { } lo)
        {
            chosen = lo.Address;
            rule = "loopback-bound";
        }
        else
        {
            chosen = binds[0].Address;
            rule = "first-bind";
        }

        var host = chosen.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? "[" + chosen + "]" : chosen.ToString();
        var baseUrl = _config.GetNetworkConfiguration().BaseUrl ?? string.Empty;
        var result = "http://" + host + ":" + _appHost.HttpPort.ToString(CultureInfo.InvariantCulture) + baseUrl;
        _logger.LogInformation(
            "L0-RELAYADDR binds=[{Binds}] rule={Rule} -> {Result}",
            string.Join(",", binds.Select(b => b.Address.ToString())),
            rule,
            result);
        return result;
    }
}
