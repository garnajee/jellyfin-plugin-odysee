// PROTOTYPE phase 0
using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.AspNetCore.WebUtilities;

namespace Jellyfin.Plugin.Odysee.Playback;

/// <summary>
/// Construit les URL du point de redirection du plugin.
/// </summary>
public sealed class PlayPathBuilder
{
    /// <summary>Route authentifiée (en-tête Jellyfin) : <c>/Odysee/Play/{claimId}</c>.</summary>
    public const string AuthenticatedRoute = "/Odysee/Play/";

    /// <summary>Route anonyme à jeton : <c>/Odysee/Stream/{claimId}</c>.</summary>
    public const string TokenRoute = "/Odysee/Stream/";

    private readonly PlayTokenService _tokens;

    /// <summary>
    /// Initializes a new instance of the <see cref="PlayPathBuilder"/> class.
    /// </summary>
    /// <param name="tokens">Service de jetons.</param>
    public PlayPathBuilder(PlayTokenService tokens)
    {
        _tokens = tokens;
    }

    /// <summary>
    /// URL stockée en base (<c>MediaSourceInfo.Path</c>) : boucle locale + jeton relais, stable dans le temps.
    /// Utilisée par le relais <c>/Videos/{id}/stream?static=true</c> du serveur.
    /// </summary>
    /// <param name="localBaseUrl">Ex. <c>http://127.0.0.1:8096</c> (+ BaseUrl).</param>
    /// <param name="claimId">Claim.</param>
    /// <returns>L'URL.</returns>
    public string BuildRelayPath(string localBaseUrl, string claimId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(localBaseUrl);
        return QueryHelpers.AddQueryString(
            localBaseUrl.TrimEnd('/') + TokenRoute + claimId,
            "r",
            _tokens.CreateRelayToken(claimId));
    }

    /// <summary>
    /// URL client (réécrite dans la réponse PlaybackInfo) : adresse publique vue par le client + jeton client.
    /// </summary>
    /// <param name="publicBaseUrl">Ex. <c>https://jellyfin.example</c> (+ BaseUrl).</param>
    /// <param name="claimId">Claim.</param>
    /// <param name="userId">Utilisateur.</param>
    /// <returns>L'URL.</returns>
    public string BuildClientPath(string publicBaseUrl, string claimId, Guid userId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(publicBaseUrl);
        var (exp, sig) = _tokens.CreateUserToken(claimId, userId);
        return QueryHelpers.AddQueryString(
            publicBaseUrl.TrimEnd('/') + TokenRoute + claimId,
            new Dictionary<string, string?>
            {
                ["u"] = userId.ToString("N", CultureInfo.InvariantCulture),
                ["e"] = exp.ToString(CultureInfo.InvariantCulture),
                ["s"] = sig,
            });
    }
}
