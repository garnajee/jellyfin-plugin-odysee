using System;
using System.Collections.Generic;
using System.Net;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.Odysee.Security;

/// <summary>Reason for a refusal at the loopback endpoint (log and statistics; never returned to the client).</summary>
public enum LoopbackRefusal
{
    /// <summary>No refusal.</summary>
    None,

    /// <summary>Connection neither loopback nor from the server to itself.</summary>
    NotLocal,

    /// <summary>Forwarding header present (reverse proxy).</summary>
    ForwardingHeader,

    /// <summary><c>Host</c> different from the computed listening address.</summary>
    ForeignHost,
}

/// <summary>
/// Safety net of the loopback endpoint (ADR-003 §3b, RS-F5): local connection, no forwarding header, <c>Host</c> equal to
/// the actual listening address. It does not protect alone: a proxy on the same host in its default configuration passes
/// these checks; the real protection is the marker + single-use ticket pair.
/// </summary>
public static class LoopbackGuard
{
    /// <summary>Refused forwarding headers (ADR-003 §3b).</summary>
    public static readonly IReadOnlyList<string> ForwardingHeaders =
    [
        "X-Forwarded-For", "X-Forwarded-Host", "X-Forwarded-Proto", "X-Forwarded-Port", "X-Forwarded-Prefix",
        "X-Original-For", "X-Original-Host", "X-Original-Proto", "X-Original-Prefix",
        "X-Real-IP", "Forwarded", "Via", "X-Client-IP", "True-Client-IP", "CF-Connecting-IP",
    ];

    /// <summary>
    /// Checks the request.
    /// </summary>
    /// <param name="context">HTTP context.</param>
    /// <param name="expectedHost">Expected host (listening address and port, e.g. <c>127.0.0.1:8096</c> or <c>[::1]:8096</c>).</param>
    /// <returns>The reason for the refusal, or <see cref="LoopbackRefusal.None"/>.</returns>
    public static LoopbackRefusal Check(HttpContext context, string expectedHost)
    {
        ArgumentNullException.ThrowIfNull(context);
        var remote = Normalize(context.Connection.RemoteIpAddress);
        var local = Normalize(context.Connection.LocalIpAddress);
        var isLocal = remote is not null && (IPAddress.IsLoopback(remote) || (local is not null && remote.Equals(local)));
        if (!isLocal)
        {
            return LoopbackRefusal.NotLocal;
        }

        foreach (var header in ForwardingHeaders)
        {
            if (context.Request.Headers.ContainsKey(header))
            {
                return LoopbackRefusal.ForwardingHeader;
            }
        }

        return IsExpectedHost(context.Request.Host.Value, expectedHost) ? LoopbackRefusal.None : LoopbackRefusal.ForeignHost;
    }

    /// <summary>
    /// Compares the received host with the expected host (case-insensitive; implicit port 80 accepted).
    /// </summary>
    /// <param name="actual">Value of <c>Host</c>.</param>
    /// <param name="expected">Expected host with port.</param>
    /// <returns>True if identical.</returns>
    public static bool IsExpectedHost(string? actual, string expected)
    {
        ArgumentException.ThrowIfNullOrEmpty(expected);
        if (string.IsNullOrEmpty(actual))
        {
            return false;
        }

        if (string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return expected.EndsWith(":80", StringComparison.Ordinal)
               && string.Equals(actual, expected[..^3], StringComparison.OrdinalIgnoreCase);
    }

    private static IPAddress? Normalize(IPAddress? address)
        => address is { IsIPv4MappedToIPv6: true } ? address.MapToIPv4() : address;
}
