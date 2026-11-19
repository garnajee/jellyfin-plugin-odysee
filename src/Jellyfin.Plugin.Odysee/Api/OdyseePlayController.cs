// PROTOTYPE phase 0
using System;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Odysee.Odysee;
using Jellyfin.Plugin.Odysee.Playback;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;

namespace Jellyfin.Plugin.Odysee.Api;

/// <summary>
/// Point de redirection stable : renvoie une 302 vers une URL Odysee fraîchement signée à chaque requête.
/// </summary>
/// <remarks>
/// Deux routes :
/// <list type="bullet">
/// <item><c>/Odysee/Play/{claimId}</c> : <c>[Authorize]</c> (politique par défaut de Jellyfin) pour les clients qui
/// envoient l'en-tête d'authentification.</item>
/// <item><c>/Odysee/Stream/{claimId}</c> : anonyme mais protégée par jeton HMAC, car (1) la balise &lt;video&gt; du
/// web lit <c>MediaSource.Path</c> sans en-tête (jellyfin-web v12.4 playbackmanager.js L2876-2878), et (2) le relais
/// <c>static=true</c> ne transmet que User-Agent et Range (FileStreamResponseHelpers.cs v12.4 L35-53).</item>
/// </list>
/// </remarks>
[ApiController]
[Route("Odysee")]
public class OdyseePlayController : ControllerBase
{
    private readonly IOdyseeStreamResolver _resolver;
    private readonly PlayTokenService _tokens;
    private readonly IUserManager _userManager;
    private readonly ILogger<OdyseePlayController> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="OdyseePlayController"/> class.
    /// </summary>
    /// <param name="resolver">Résolveur d'URL signée.</param>
    /// <param name="tokens">Service de jetons.</param>
    /// <param name="userManager">Gestion des utilisateurs.</param>
    /// <param name="logger">Journal.</param>
    public OdyseePlayController(IOdyseeStreamResolver resolver, PlayTokenService tokens, IUserManager userManager, ILogger<OdyseePlayController> logger)
    {
        _resolver = resolver;
        _tokens = tokens;
        _userManager = userManager;
        _logger = logger;
    }

    /// <summary>
    /// Redirection authentifiée par en-tête Jellyfin.
    /// </summary>
    /// <param name="claimId">Identifiant du claim (40 hex).</param>
    /// <param name="cancellationToken">Jeton d'annulation.</param>
    /// <returns>302, 403, 404 ou 502.</returns>
    [HttpGet("Play/{claimId}")]
    [HttpHead("Play/{claimId}")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status302Found)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status502BadGateway)]
    public Task<ActionResult> Play([FromRoute] string claimId, CancellationToken cancellationToken)
    {
        if (IsMediaProbe(Request))
        {
            return Task.FromResult<ActionResult>(Refuse(StatusCodes.Status403Forbidden, "Analyse ffmpeg refusée pour les éléments Odysee."));
        }

        return RedirectToSignedAsync(claimId, cancellationToken);
    }

    /// <summary>
    /// Redirection protégée par jeton (client <c>u</c>/<c>e</c>/<c>s</c>, ou relais local <c>r</c>).
    /// </summary>
    /// <param name="claimId">Identifiant du claim.</param>
    /// <param name="r">Jeton relais (boucle locale uniquement).</param>
    /// <param name="u">Utilisateur (Guid N).</param>
    /// <param name="e">Expiration Unix.</param>
    /// <param name="s">Signature.</param>
    /// <param name="cancellationToken">Jeton d'annulation.</param>
    /// <returns>302, 401, 403, 404 ou 502.</returns>
    [HttpGet("Stream/{claimId}")]
    [HttpHead("Stream/{claimId}")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status302Found)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status502BadGateway)]
    public async Task<ActionResult> Stream(
        [FromRoute] string claimId,
        [FromQuery] string? r,
        [FromQuery] string? u,
        [FromQuery] long? e,
        [FromQuery] string? s,
        CancellationToken cancellationToken)
    {
        if (!ClaimAccessGuard.IsClaimId(claimId))
        {
            return Refuse(StatusCodes.Status404NotFound, "Identifiant de claim invalide.");
        }

        if (IsMediaProbe(Request))
        {
            return Refuse(StatusCodes.Status403Forbidden, "Analyse ffmpeg refusée pour les éléments Odysee.");
        }

        bool authorized;
        if (!string.IsNullOrEmpty(r))
        {
            authorized = IsDirectLoopback(HttpContext) && _tokens.ValidateRelayToken(claimId, r);
        }
        else if (u is not null && e is not null
            && Guid.TryParseExact(u, "N", out var userId)
            && _tokens.ValidateUserToken(claimId, userId, e.Value, s))
        {
            var user = _userManager.GetUserById(userId);
            authorized = user is not null && !user.HasPermission(PermissionKind.IsDisabled);
        }
        else
        {
            authorized = false;
        }

        if (!authorized)
        {
            _logger.LogInformation("Accès refusé à /Odysee/Stream/{ClaimId} (jeton absent, invalide ou expiré)", claimId);
            return Refuse(StatusCodes.Status401Unauthorized, "Jeton de lecture absent, invalide ou expiré.");
        }

        return await RedirectToSignedAsync(claimId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Vrai si la requête vient directement de la boucle locale, sans aucun en-tête de proxy
    /// (UseForwardedHeaders s'exécute avant nous et peut avoir réécrit RemoteIpAddress).
    /// </summary>
    /// <param name="context">Contexte HTTP.</param>
    /// <returns>Vrai si boucle locale directe.</returns>
    internal static bool IsDirectLoopback(HttpContext context)
    {
        var remote = context.Connection.RemoteIpAddress;
        if (remote is not null && remote.IsIPv4MappedToIPv6)
        {
            // Kestrel en double pile : 127.0.0.1 apparaît comme ::ffff:127.0.0.1.
            remote = remote.MapToIPv4();
        }

        if (remote is null || !IPAddress.IsLoopback(remote))
        {
            return false;
        }

        var headers = context.Request.Headers;
        return !headers.ContainsKey("X-Forwarded-For")
               && !headers.ContainsKey("X-Original-For")
               && !headers.ContainsKey("X-Real-IP")
               && !headers.ContainsKey("Forwarded")
               && !headers.ContainsKey("X-Forwarded-Host");
    }

    /// <summary>
    /// Vrai si le client est ffmpeg/ffprobe (User-Agent « Lavf/… ») : une analyse serveur ne doit jamais toucher Odysee.
    /// </summary>
    /// <param name="request">Requête.</param>
    /// <returns>Vrai si sonde.</returns>
    internal static bool IsMediaProbe(HttpRequest request)
    {
        var ua = request.Headers[HeaderNames.UserAgent].ToString();
        return ua.StartsWith("Lavf", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<ActionResult> RedirectToSignedAsync(string claimId, CancellationToken cancellationToken)
    {
        var result = await _resolver.ResolveAsync(claimId, cancellationToken).ConfigureAwait(false);
        switch (result.Status)
        {
            case StreamResolveStatus.Ok when result.SignedUrl is not null:
                // 302 explicite (jamais 301/308, mis en cache par les navigateurs) et pas de cache.
                Response.Headers[HeaderNames.CacheControl] = "no-store";
                return new RedirectResult(result.SignedUrl.AbsoluteUri, permanent: false, preserveMethod: false);
            case StreamResolveStatus.Forbidden:
                return Refuse(
                    StatusCodes.Status403Forbidden,
                    "Contenu Odysee payant, réservé aux membres, en location, non répertorié ou programmé : lecture impossible via Jellyfin ("
                    + result.Reason.ToString() + ").");
            case StreamResolveStatus.Unplayable:
                return Refuse(StatusCodes.Status403Forbidden, "Contenu Odysee non lisible en direct (pas une vidéo MP4).");
            case StreamResolveStatus.NotFound:
                return Refuse(StatusCodes.Status404NotFound, "Contenu Odysee introuvable.");
            default:
                return Refuse(StatusCodes.Status502BadGateway, "Odysee n'a pas fourni d'URL de lecture valide.");
        }
    }

    private ContentResult Refuse(int status, string message)
    {
        Response.Headers[HeaderNames.CacheControl] = "no-store";
        return new ContentResult
        {
            StatusCode = status,
            Content = message,
            ContentType = "text/plain; charset=utf-8",
        };
    }
}
