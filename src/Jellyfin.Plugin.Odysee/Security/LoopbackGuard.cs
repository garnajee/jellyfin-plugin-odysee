using System;
using System.Collections.Generic;
using System.Net;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.Odysee.Security;

/// <summary>Raison d'un refus du point loopback (journal et statistiques ; jamais renvoyée au client).</summary>
public enum LoopbackRefusal
{
    /// <summary>Aucun refus.</summary>
    None,

    /// <summary>Connexion ni de boucle locale ni du serveur à lui-même.</summary>
    NotLocal,

    /// <summary>En-tête de transfert présent (proxy inverse).</summary>
    ForwardingHeader,

    /// <summary><c>Host</c> différent de l'adresse d'écoute calculée.</summary>
    ForeignHost,
}

/// <summary>
/// Filet du point loopback (ADR-003 §3b, RS-F5) : connexion locale, aucun en-tête de transfert, <c>Host</c> égal à
/// l'adresse d'écoute réelle. Il ne protège pas seul : un proxy du même hôte en configuration par défaut passe ces
/// contrôles ; la vraie protection est le couple marqueur + ticket à usage unique.
/// </summary>
public static class LoopbackGuard
{
    /// <summary>En-têtes de transfert refusés (ADR-003 §3b).</summary>
    public static readonly IReadOnlyList<string> ForwardingHeaders =
    [
        "X-Forwarded-For", "X-Forwarded-Host", "X-Forwarded-Proto", "X-Forwarded-Port", "X-Forwarded-Prefix",
        "X-Original-For", "X-Original-Host", "X-Original-Proto", "X-Original-Prefix",
        "X-Real-IP", "Forwarded", "Via", "X-Client-IP", "True-Client-IP", "CF-Connecting-IP",
    ];

    /// <summary>
    /// Vérifie la requête.
    /// </summary>
    /// <param name="context">Contexte HTTP.</param>
    /// <param name="expectedHost">Hôte attendu (adresse et port d'écoute, ex. <c>127.0.0.1:8096</c> ou <c>[::1]:8096</c>).</param>
    /// <returns>La raison du refus, ou <see cref="LoopbackRefusal.None"/>.</returns>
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
    /// Compare l'hôte reçu à l'hôte attendu (insensible à la casse ; port 80 implicite accepté).
    /// </summary>
    /// <param name="actual">Valeur de <c>Host</c>.</param>
    /// <param name="expected">Hôte attendu avec port.</param>
    /// <returns>Vrai si identiques.</returns>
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
