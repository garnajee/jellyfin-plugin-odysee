using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Configuration;
using Jellyfin.Plugin.Odysee.Diagnostics;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;

namespace Jellyfin.Plugin.Odysee.Playback;

/// <summary>
/// Point loopback <c>GET /Odysee/Relay/{claimId}</c> (ADR-003 §3b) appelé par le relais natif <c>static=true</c> de
/// l'hôte, qui ne transmet que User-Agent et Range. Il répond 302 vers l'URL signée fraîche si et seulement si :
/// claim bien formé ; connexion locale sans en-tête de transfert et <c>Host</c> = adresse d'écoute
/// (<see cref="LoopbackGuard"/>, filet) ; marqueur du claim valide (heure courante ou précédente) ; ticket à usage unique
/// consommé (<see cref="RelayTicketStore"/>) ; garde financière sur un claim de moins de 60 s ; cible validée (DNS
/// « toutes adresses publiques », réserve M1). Tout échec : 404 sans détail.
/// </summary>
[ApiController]
[Route("Odysee")]
public sealed class RelayController : ControllerBase
{
    private readonly RelayAddress _address;
    private readonly RelayMarker _marker;
    private readonly RelayTicketStore _tickets;
    private readonly SignedUrlResolver _resolver;
    private readonly CodecStore _codecs;
    private readonly PluginMetrics? _metrics;
    private readonly ILogger<RelayController> _logger;
    private readonly IOdyseeSettings? _settings;

    /// <summary>
    /// Initializes a new instance of the <see cref="RelayController"/> class.
    /// </summary>
    /// <param name="address">Adresse du point loopback.</param>
    /// <param name="marker">Marqueur de relais.</param>
    /// <param name="tickets">Tickets à usage unique.</param>
    /// <param name="resolver">URL signée.</param>
    /// <param name="codecs">Codecs connus (invalidés si le fichier a changé).</param>
    /// <param name="logger">Journal.</param>
    /// <param name="metrics">Compteurs (optionnel).</param>
    /// <param name="settings">Réglages (interrupteur général).</param>
    public RelayController(
        RelayAddress address,
        RelayMarker marker,
        RelayTicketStore tickets,
        SignedUrlResolver resolver,
        CodecStore codecs,
        ILogger<RelayController> logger,
        PluginMetrics? metrics = null,
        IOdyseeSettings? settings = null)
    {
        _settings = settings;
        _address = address;
        _marker = marker;
        _tickets = tickets;
        _resolver = resolver;
        _codecs = codecs;
        _logger = logger;
        _metrics = metrics;
    }

    /// <summary>
    /// Redirection vers l'URL signée fraîche.
    /// </summary>
    /// <param name="claimId">Claim (40 hexadécimaux minuscules).</param>
    /// <param name="cancellationToken">Annulation.</param>
    /// <returns>302 ou 404.</returns>
    [HttpGet("Relay/{claimId}")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status302Found)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> Relay([FromRoute] string claimId, CancellationToken cancellationToken)
    {
        Response.Headers[HeaderNames.CacheControl] = "no-store";
        if (_settings is { Enabled: false })
        {
            return Refuse("disabled");
        }

        if (!ClaimAccessGuard.IsClaimId(claimId))
        {
            return Refuse("claim");
        }

        var loopback = LoopbackGuard.Check(HttpContext, _address.Current().Host);
        if (loopback != LoopbackRefusal.None)
        {
            return Refuse(loopback.ToString());
        }

        if (!_marker.IsValid(claimId, Request.Headers[HeaderNames.UserAgent].ToString()))
        {
            return Refuse("marker");
        }

        // Le ticket n'est consommé qu'après le marqueur : une requête sans marqueur ne brûle pas le crédit légitime.
        if (!_tickets.TryConsume(claimId))
        {
            return Refuse("ticket");
        }

        var result = await _resolver.ResolveAsync(claimId, commit: true, cancellationToken).ConfigureAwait(false);
        if (result.Status != SignedUrlStatus.Ok || result.Url is null)
        {
            _logger.LogWarning("Point loopback Odysee : résolution de {ClaimId} en échec ({Status})", claimId, result.Status);
            return Refuse("resolve:" + result.Status);
        }

        if (!result.FromCache && result.SdHash is not null)
        {
            // Fichier remplacé sous le même claim : les codecs connus seront oubliés (mémoire seulement ici).
            _codecs.NoteCurrentSdHash(claimId, result.SdHash);
        }

        _metrics?.Increment(PluginCounter.RelayRedirects);
        _logger.LogDebug("Point loopback Odysee : 302 pour {ClaimId} (cache {FromCache})", claimId, result.FromCache);
        return new RedirectResult(result.Url.AbsoluteUri, permanent: false, preserveMethod: false);
    }

    private NotFoundResult Refuse(string reason)
    {
        _metrics?.Increment(PluginCounter.RelayRefused);
        _logger.LogInformation("Point loopback Odysee : refus ({Reason})", reason);
        return NotFound();
    }
}
