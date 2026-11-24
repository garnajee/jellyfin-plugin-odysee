using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Odysee.Diagnostics;
using Jellyfin.Plugin.Odysee.Security;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;

namespace Jellyfin.Plugin.Odysee.Playback;

/// <summary>Nature d'une action de l'hôte pour un élément Odysee.</summary>
public enum GuardedActionKind
{
    /// <summary>Action non concernée.</summary>
    None,

    /// <summary><c>Videos.*Stream*</c> : relais d'octets autorisé avec <c>static=true</c>.</summary>
    Stream,

    /// <summary>Transcodage, remux, HLS, audio, sous-titres, pièces jointes, trickplay, fichier : refusé.</summary>
    Denied,
}

/// <summary>
/// Filtre d'action global (ADR-003 §3a et §6) sur les actions de flux et la liste de refus, pour les éléments
/// Odysee uniquement (élément identifié par l'argument d'action lié, RS-F6). Dans l'ordre :
/// <list type="number">
/// <item>anonyme ou clé API (Guid utilisateur vide), utilisateur inconnu, élément non visible ou non authentique :
/// l'action s'exécute avec un Id aléatoire, d'où exactement la réponse de l'hôte pour un Id inconnu (RS-M3) ;</item>
/// <item>politique d'autorisation par défaut de l'hôte (<see cref="IAuthorizationService"/>) : 403, raison recalculée
/// pour le journal ;</item>
/// <item>action de la liste de refus, <c>static</c> absent, élément indisponible : 403 ;</item>
/// <item>budget (requêtes par utilisateur et claim, réservation, relais simultanés) : 429 ;</item>
/// <item>ticket à usage unique déposé juste avant l'action (RS-M1).</item>
/// </list>
/// </summary>
public sealed class StreamGuardFilter : IAsyncActionFilter
{
    private static readonly HashSet<string> _streamActions = new(StringComparer.Ordinal)
    {
        "GetVideoStream", "HeadVideoStream", "GetVideoStreamByContainer", "HeadVideoStreamByContainer",
    };

    private static readonly HashSet<string> _deniedControllers = new(StringComparer.Ordinal)
    {
        "DynamicHls", "HlsSegment", "Audio", "UniversalAudio", "Subtitle", "VideoAttachments", "Trickplay",
    };

    private static readonly HashSet<string> _deniedLibraryActions = new(StringComparer.Ordinal) { "GetFile", "GetDownload" };

    private static readonly HashSet<string> _fileAttributes = new(StringComparer.Ordinal)
    {
        "ProducesVideoFileAttribute", "ProducesAudioFileAttribute", "ProducesFileAttribute", "ProducesPlaylistFileAttribute",
    };

    private static readonly string[] _itemArguments = ["itemId", "routeItemId", "videoId"];

    private readonly PlaybackGate _gate;
    private readonly RateLimiter _limiter;
    private readonly RelayTicketStore _tickets;
    private readonly IUserManager _userManager;
    private readonly IAuthorizationService _authorization;
    private readonly IAuthorizationPolicyProvider _policies;
    private readonly INetworkManager _network;
    private readonly PluginMetrics? _metrics;
    private readonly ILogger<StreamGuardFilter> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="StreamGuardFilter"/> class.
    /// </summary>
    /// <param name="gate">Identification des éléments.</param>
    /// <param name="limiter">Budget.</param>
    /// <param name="tickets">Tickets du point loopback.</param>
    /// <param name="userManager">Utilisateurs.</param>
    /// <param name="authorization">Service d'autorisation de l'hôte.</param>
    /// <param name="policies">Politiques de l'hôte (politique par défaut).</param>
    /// <param name="network">Réseau (raison d'un refus, journal seulement).</param>
    /// <param name="logger">Journal.</param>
    /// <param name="metrics">Compteurs (optionnel).</param>
    public StreamGuardFilter(
        PlaybackGate gate,
        RateLimiter limiter,
        RelayTicketStore tickets,
        IUserManager userManager,
        IAuthorizationService authorization,
        IAuthorizationPolicyProvider policies,
        INetworkManager network,
        ILogger<StreamGuardFilter> logger,
        PluginMetrics? metrics = null)
    {
        _gate = gate;
        _limiter = limiter;
        _tickets = tickets;
        _userManager = userManager;
        _authorization = authorization;
        _policies = policies;
        _network = network;
        _logger = logger;
        _metrics = metrics;
    }

    /// <summary>
    /// Classe une action par son descripteur (contrôleur et action, attributs de fichier lus par nom de type, car
    /// <c>Jellyfin.Api</c> n'est pas publié sur NuGet).
    /// </summary>
    /// <param name="descriptor">Descripteur d'action.</param>
    /// <returns>La nature de l'action.</returns>
    public static GuardedActionKind Classify(ActionDescriptor descriptor)
    {
        if (descriptor is not ControllerActionDescriptor action)
        {
            return GuardedActionKind.None;
        }

        if (string.Equals(action.ControllerName, "Videos", StringComparison.Ordinal) && _streamActions.Contains(action.ActionName))
        {
            return GuardedActionKind.Stream;
        }

        if (_deniedControllers.Contains(action.ControllerName)
            || (string.Equals(action.ControllerName, "Library", StringComparison.Ordinal) && _deniedLibraryActions.Contains(action.ActionName)))
        {
            return GuardedActionKind.Denied;
        }

        var produces = action.MethodInfo.GetCustomAttributes(true).Any(a => _fileAttributes.Contains(a.GetType().Name));
        return produces ? GuardedActionKind.Denied : GuardedActionKind.None;
    }

    /// <summary>
    /// Id d'élément lié à l'action (<c>itemId</c>, <c>routeItemId</c> ou <c>videoId</c>, Guid ou chaîne).
    /// </summary>
    /// <param name="arguments">Arguments liés.</param>
    /// <returns>L'Id, ou null.</returns>
    public static Guid? ItemIdOf(IDictionary<string, object?> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        foreach (var name in _itemArguments)
        {
            foreach (var (key, value) in arguments)
            {
                if (!string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (value is Guid guid && !guid.Equals(Guid.Empty))
                {
                    return guid;
                }

                if (value is string text && Guid.TryParse(text, out var parsed) && !parsed.Equals(Guid.Empty))
                {
                    return parsed;
                }
            }
        }

        return null;
    }

    /// <inheritdoc />
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        var kind = Classify(context.ActionDescriptor);
        var itemId = kind == GuardedActionKind.None ? null : ItemIdOf(context.ActionArguments);
        if (itemId is not { } id || !_gate.IsChannelItem(id))
        {
            await next().ConfigureAwait(false);
            return;
        }

        var http = context.HttpContext;
        var target = _gate.FromItemId(id);
        var userId = PlaybackGate.PrincipalUserId(http.User);
        var user = userId is { } uid ? _userManager.GetUserById(uid) : null;
        if (userId is null || user is null || target is null || _gate.IsForeign(target.Item, userId) || !target.Item.IsVisibleStandalone(user))
        {
            // Réponse d'un Id inconnu, avant tout autre contrôle (RS-M3) : l'action de l'hôte s'exécute avec un Id
            // aléatoire, si bien que statut, type et corps sont exactement ceux de cette action pour un Id inconnu (404
            // text/plain de l'ExceptionMiddleware, ProblemDetails de NotFound(), 400…). Aucun ticket n'est déposé.
            _metrics?.Increment(PluginCounter.AccessDenied);
            _logger.LogDebug(
                "Flux Odysee refusé (Id inconnu) : {Reason}",
                userId is null ? "anonymous-or-api-key" : user is null ? "unknown-user" : target is null ? "not-authentic" : _gate.IsForeign(target.Item, userId) ? "not-owner" : "not-visible");
            ReplaceItemId(context.ActionArguments, id);
            await next().ConfigureAwait(false);
            return;
        }

        var userKey = _gate.UserKey(userId.Value);
        var policy = await _policies.GetDefaultPolicyAsync().ConfigureAwait(false);
        var authorization = await _authorization.AuthorizeAsync(http.User, policy).ConfigureAwait(false);
        if (!authorization.Succeeded)
        {
            // La politique ne renseigne aucune raison (VÉRIFIÉ L0.3) : recalcul pour le journal seulement.
            var remote = http.GetNormalizedRemoteIP();
            var reason = user.HasPermission(PermissionKind.IsDisabled) ? "disabled"
                : !_network.IsInLocalNetwork(remote) && !user.HasPermission(PermissionKind.EnableRemoteAccess) ? "remote-access"
                : !user.IsParentalScheduleAllowed() ? "parental-schedule"
                : "default-policy";
            _logger.LogWarning("Flux Odysee refusé (403) pour l'utilisateur {User} : {Reason}", userKey, reason);
            Deny(context, StatusCodes.Status403Forbidden, "Accès refusé par la politique de l'utilisateur.");
            return;
        }

        if (kind == GuardedActionKind.Denied || !IsStatic(context))
        {
            _metrics?.Increment(PluginCounter.TranscodeRoutesRefused);
            _logger.LogWarning(
                "Route refusée pour l'élément Odysee {ItemId} : {Controller}.{Action} (transcodage, remux, HLS, sous-titres, pièces jointes, trickplay interdits)",
                id,
                (context.ActionDescriptor as ControllerActionDescriptor)?.ControllerName,
                (context.ActionDescriptor as ControllerActionDescriptor)?.ActionName);
            Deny(context, StatusCodes.Status403Forbidden, "Transcodage et remux interdits pour les contenus Odysee : seule la lecture directe est autorisée.");
            return;
        }

        if (target.Unavailable)
        {
            Deny(context, StatusCodes.Status403Forbidden, "Contenu Odysee indisponible (payant, réservé aux membres ou en location).");
            return;
        }

        var claimId = target.ClaimId;
        if (!_limiter.TryCountStreamRequest(userKey, claimId))
        {
            RateLimited(context, userKey, "stream-requests");
            return;
        }

        var admission = _limiter.TryReserve(userKey, claimId);
        if (admission is not (Admission.Admitted or Admission.AlreadyActive))
        {
            RateLimited(context, userKey, admission.ToString());
            return;
        }

#pragma warning disable CA2000 // Le bail est libéré par l'hôte à la fin de la réponse (RegisterForDispose).
        var lease = _limiter.TryAcquireRelay(userKey);
        if (lease is null)
        {
            RateLimited(context, userKey, "relays");
            return;
        }

        http.Response.RegisterForDispose(lease);
#pragma warning restore CA2000
        _limiter.Confirm(userKey, claimId);
        _tickets.Issue(claimId, userKey);
        _logger.LogDebug("Flux Odysee autorisé : élément {ItemId}, utilisateur {User}, ticket déposé", id, userKey);
        await next().ConfigureAwait(false);
    }

    /// <summary>
    /// Remplace l'Id de l'élément par un Id aléatoire dans les arguments liés (réponse « Id inconnu » de l'hôte).
    /// </summary>
    /// <param name="arguments">Arguments liés.</param>
    /// <param name="itemId">Id de l'élément Odysee.</param>
    internal static void ReplaceItemId(IDictionary<string, object?> arguments, Guid itemId)
    {
        var unknown = Guid.NewGuid();
        foreach (var key in arguments.Keys.ToList())
        {
            if (!_itemArguments.Contains(key, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            switch (arguments[key])
            {
                case Guid guid when guid.Equals(itemId):
                    arguments[key] = unknown;
                    break;
                case string text when Guid.TryParse(text, out var parsed) && parsed.Equals(itemId):
                    arguments[key] = unknown.ToString("N", System.Globalization.CultureInfo.InvariantCulture);
                    break;
            }
        }
    }

    private static bool IsStatic(ActionExecutingContext context)
    {
        foreach (var (key, value) in context.ActionArguments)
        {
            if (string.Equals(key, "static", StringComparison.OrdinalIgnoreCase))
            {
                return value is true;
            }
        }

        return bool.TryParse(context.HttpContext.Request.Query["static"].ToString(), out var parsed) && parsed;
    }

    private static void Deny(ActionExecutingContext context, int status, string message)
    {
        context.HttpContext.Response.Headers[HeaderNames.CacheControl] = "no-store";
        context.Result = new ContentResult { StatusCode = status, Content = message, ContentType = "text/plain; charset=utf-8" };
    }

    private void RateLimited(ActionExecutingContext context, string userKey, string reason)
    {
        _metrics?.Increment(PluginCounter.PlaybackRateLimited);
        _logger.LogWarning("Flux Odysee limité (429) pour l'utilisateur {User} : {Reason}", userKey, reason);
        context.HttpContext.Response.Headers[HeaderNames.RetryAfter] = "30";
        Deny(context, StatusCodes.Status429TooManyRequests, "Limite de débit Odysee atteinte : réessayez plus tard.");
    }
}
