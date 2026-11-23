using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Odysee.Configuration;
using Jellyfin.Plugin.Odysee.Diagnostics;
using Jellyfin.Plugin.Odysee.Security;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.Playback;

/// <summary>Mode d'orientation des clients vers le relais (ADR-003 §1).</summary>
public enum PlaybackPathMode
{
    /// <summary>Drapeaux (défaut, VÉRIFIÉ sur le Web) : <c>Path</c> nul, <c>SupportsDirectStream=true</c>.</summary>
    Flags,

    /// <summary>Repli (essai H8) : <c>Path</c> = relais natif avec le jeton du demandeur, sur la copie de la réponse.</summary>
    PathApiKey,
}

/// <summary>
/// Filtre de <c>Items/{itemId}/PlaybackInfo</c> (GET et POST) pour les éléments Odysee (ADR-003 §1, §7, §8 ; RS-M2,
/// RS-M5).
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Avant l'action : réservation du budget pour l'utilisateur du principal (jamais pour une clé API, un
/// anonyme ou un <c>userId</c> désignant quelqu'un d'autre) ; l'action n'est jamais court-circuitée.</item>
/// <item>Après l'action (même si un autre filtre a court-circuité) : chaque source Odysee de la réponse est
/// remplacée par sa copie, puis <c>Path</c>, <c>RequiredHttpHeaders</c> et <c>TranscodingUrl</c> sont effacés, erreurs
/// comprises ; l'éligibilité est lue dans le <c>SupportsDirectPlay</c> calculé par le serveur avant réécriture.</item>
/// <item>Erreurs : <c>NotAllowed</c> (indisponible ou garde), <c>RateLimitExceeded</c> (budget),
/// <c>NoCompatibleStream</c> (profil incompatible, sans <c>TranscodingUrl</c>).</item>
/// </list>
/// </remarks>
public sealed class PlaybackInfoFilter : IAsyncActionFilter, IAsyncAlwaysRunResultFilter
{
    /// <summary>Clé de <c>HttpContext.Items</c> portant la décision prise avant l'action.</summary>
    public const string StateItemKey = "Odysee.PlaybackInfo.State";

    private static readonly HashSet<string> _actions = new(StringComparer.Ordinal) { "GetPlaybackInfo", "GetPostedPlaybackInfo" };

    private readonly IUserManager _userManager;
    private readonly Func<BaseItem, User, bool> _isVisible;
    private readonly PlaybackGate _gate;
    private readonly RateLimiter _limiter;
    private readonly IPluginConfigurationAccessor _configuration;
    private readonly PluginMetrics? _metrics;
    private readonly ILogger<PlaybackInfoFilter> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="PlaybackInfoFilter"/> class.
    /// </summary>
    /// <param name="gate">Identification des éléments.</param>
    /// <param name="limiter">Budget.</param>
    /// <param name="configuration">Configuration (mode d'orientation).</param>
    /// <param name="logger">Journal.</param>
    /// <param name="metrics">Compteurs (optionnel).</param>
    /// <param name="userManager">Utilisateurs (visibilité de l'élément).</param>
    public PlaybackInfoFilter(PlaybackGate gate, RateLimiter limiter, IPluginConfigurationAccessor configuration, ILogger<PlaybackInfoFilter> logger, IUserManager userManager, PluginMetrics? metrics = null)
        : this(gate, limiter, configuration, logger, userManager, metrics, null)
    {
    }

    internal PlaybackInfoFilter(
        PlaybackGate gate,
        RateLimiter limiter,
        IPluginConfigurationAccessor configuration,
        ILogger<PlaybackInfoFilter> logger,
        IUserManager userManager,
        PluginMetrics? metrics,
        Func<BaseItem, User, bool>? isVisible)
    {
        _userManager = userManager;
        _isVisible = isVisible ?? ((item, user) => item.IsVisibleStandalone(user));
        _gate = gate;
        _limiter = limiter;
        _configuration = configuration;
        _logger = logger;
        _metrics = metrics;
    }

    /// <inheritdoc />
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        if (IsPlaybackInfo(context.ActionDescriptor)
            && context.ActionArguments.TryGetValue("itemId", out var raw) && raw is Guid itemId
            && _gate.FromItemId(itemId) is { } target)
        {
            context.HttpContext.Items[StateItemKey] = Decide(context, target);
        }

        await next().ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task OnResultExecutionAsync(ResultExecutingContext context, ResultExecutionDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        if (context.Result is ObjectResult { Value: PlaybackInfoResponse response })
        {
            var state = context.HttpContext.Items.TryGetValue(StateItemKey, out var s) ? s as PlaybackInfoState : null;
            if (state is null
                && IsPlaybackInfo(context.ActionDescriptor)
                && Guid.TryParse(context.RouteData.Values["itemId"]?.ToString(), out var itemId)
                && _gate.FromItemId(itemId) is { } target)
            {
                state = new PlaybackInfoState(target, null);
            }

            if (state is not null)
            {
                var outcome = context.HttpContext.Items.TryGetValue(PlaybackGate.OutcomeItemKey, out var o) && o is PlaybackOutcome po ? po : PlaybackOutcome.None;
                var error = state.Error
                    ?? (state.Target.Unavailable || outcome == PlaybackOutcome.GuardRefused || _gate.WasRefusedByGuard(state.Target.ClaimId) ? PlaybackErrorCode.NotAllowed : (PlaybackErrorCode?)null)
                    ?? (outcome == PlaybackOutcome.RateLimited ? PlaybackErrorCode.RateLimitExceeded : (PlaybackErrorCode?)null);
                var token = context.HttpContext.User.FindFirst("Jellyfin-Token")?.Value;
                var publicBase = context.HttpContext.Request.Scheme + "://" + context.HttpContext.Request.Host.Value + context.HttpContext.Request.PathBase.Value;
                Rewrite(response, error, Mode(), state.Target.Item.Id, publicBase, state.UserId is null ? null : token);
                if (response.ErrorCode is { } code)
                {
                    if (code == PlaybackErrorCode.RateLimitExceeded)
                    {
                        _metrics?.Increment(PluginCounter.PlaybackRateLimited);
                    }

                    _logger.LogInformation("PlaybackInfo Odysee {ItemId} : {Error}", state.Target.Item.Id, code);
                }
            }
            else if (response.MediaSources?.Any(IsOdyseeSource) == true)
            {
                // Défense en profondeur : une source Odysee ne sort jamais avec son adresse loopback ni son marqueur.
                response.MediaSources = response.MediaSources.Select(m => IsOdyseeSource(m) ? Clean(Copy(m)) : m).ToList();
            }
        }
        else if (context.Result is ObjectResult { Value: LiveStreamResponse live } objectResult && live.MediaSource is { } source && IsOdyseeSource(source))
        {
            objectResult.Value = new LiveStreamResponse(Clean(Copy(source)));
        }

        await next().ConfigureAwait(false);
    }

    /// <summary>
    /// Réécriture pure (testable). Ne modifie jamais une instance reçue : chaque source est remplacée par sa copie.
    /// </summary>
    /// <param name="response">Réponse.</param>
    /// <param name="error">Erreur imposée par le plugin (null : décision d'après les sources).</param>
    /// <param name="mode">Mode d'orientation.</param>
    /// <param name="itemId">Élément.</param>
    /// <param name="publicBase">Adresse publique vue par le client (mode <see cref="PlaybackPathMode.PathApiKey"/>).</param>
    /// <param name="token">Jeton du demandeur (mode <see cref="PlaybackPathMode.PathApiKey"/>), null si aucun utilisateur.</param>
    public static void Rewrite(PlaybackInfoResponse response, PlaybackErrorCode? error, PlaybackPathMode mode, Guid itemId, string publicBase, string? token)
    {
        ArgumentNullException.ThrowIfNull(response);
        var sources = (response.MediaSources ?? Array.Empty<MediaSourceInfo>()).Select(Copy).ToList();
        var anyEligible = false;
        foreach (var source in sources)
        {
            // Valeur calculée par le serveur (profil du client) AVANT toute réécriture (L0.2).
            var eligible = source.SupportsDirectPlay && error is null;
            Clean(source);
            if (eligible && mode == PlaybackPathMode.PathApiKey)
            {
                if (string.IsNullOrEmpty(token))
                {
                    eligible = false;
                }
                else
                {
                    source.IsRemote = true;
                    source.SupportsDirectPlay = true;
                    source.Path = publicBase + "/Videos/" + itemId.ToString("N", CultureInfo.InvariantCulture)
                        + "/stream.mp4?static=true&mediaSourceId=" + Uri.EscapeDataString(source.Id ?? string.Empty)
                        + "&ApiKey=" + Uri.EscapeDataString(token);
                }
            }
            else
            {
                source.SupportsDirectStream = eligible;
            }

            anyEligible |= eligible;
        }

        if (error is PlaybackErrorCode.NotAllowed or PlaybackErrorCode.RateLimitExceeded)
        {
            response.MediaSources = Array.Empty<MediaSourceInfo>();
            response.ErrorCode = error;
            return;
        }

        response.MediaSources = sources;
        response.ErrorCode ??= error ?? (anyEligible ? null : PlaybackErrorCode.NoCompatibleStream);
    }

    /// <summary>Copie profonde d'une source (sérialisation puis désérialisation, comme l'hôte).</summary>
    /// <param name="source">Source.</param>
    /// <returns>La copie.</returns>
    public static MediaSourceInfo Copy(MediaSourceInfo source)
        => JsonSerializer.Deserialize<MediaSourceInfo>(JsonSerializer.SerializeToUtf8Bytes(source)) ?? new MediaSourceInfo();

    private static MediaSourceInfo Clean(MediaSourceInfo source)
    {
        source.Path = null;
        source.RequiredHttpHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        source.TranscodingUrl = null;
        source.TranscodingContainer = null;
        source.TranscodingSubProtocol = MediaStreamProtocol.http;
        source.SupportsTranscoding = false;
        source.SupportsDirectPlay = false;
        source.SupportsDirectStream = false;
        source.IsRemote = false;
        return source;
    }

    private static bool IsOdyseeSource(MediaSourceInfo source)
        => (source.Path?.Contains(RelayAddress.RelayRoute, StringComparison.OrdinalIgnoreCase) ?? false)
           || (source.RequiredHttpHeaders?.Values.Any(v => v.StartsWith(RelayMarker.Prefix, StringComparison.Ordinal)) ?? false);

    private static bool IsPlaybackInfo(Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor descriptor)
        => descriptor is ControllerActionDescriptor action
           && string.Equals(action.ControllerName, "MediaInfo", StringComparison.Ordinal)
           && _actions.Contains(action.ActionName);

    private PlaybackPathMode Mode()
        => Enum.TryParse<PlaybackPathMode>(_configuration.Current.PlaybackPathMode, true, out var mode) ? mode : PlaybackPathMode.Flags;

    private PlaybackInfoState Decide(ActionExecutingContext context, OdyseeTarget target)
    {
        var principal = PlaybackGate.PrincipalUserId(context.HttpContext.User);
        var requested = context.ActionArguments.TryGetValue("userId", out var u) && u is Guid g && !g.Equals(Guid.Empty) ? g : (Guid?)null;
        if (requested is null && context.ActionArguments.TryGetValue("playbackInfoDto", out var dto)
            && dto?.GetType().GetProperty("UserId")?.GetValue(dto) is Guid bodyUser && !bodyUser.Equals(Guid.Empty))
        {
            // PlaybackInfoDto est dans Jellyfin.Api (non publié sur NuGet) : lecture par réflexion.
            requested = bodyUser;
        }

        // RS-M5 : identité du seul principal ; un userId désignant quelqu'un d'autre est traité en anonyme.
        var userId = principal is { } p && (requested is null || requested.Value.Equals(p)) ? p : (Guid?)null;
        if (target.Unavailable)
        {
            return new PlaybackInfoState(target, userId) { Error = PlaybackErrorCode.NotAllowed };
        }

        // Revue L7, F4 : l'élément doit être visible de l'utilisateur AVANT toute réservation de budget.
        var user = userId is { } uid ? _userManager.GetUserById(uid) : null;
        if (userId is null || user is null || !_isVisible(target.Item, user))
        {
            // Clé API, autre utilisateur ou élément invisible : aucun budget par utilisateur, mais un compteur global.
            return _limiter.TryCountAnonymousPlaybackInfo()
                ? new PlaybackInfoState(target, null)
                : new PlaybackInfoState(target, null) { Error = PlaybackErrorCode.RateLimitExceeded };
        }

        var userKey = _gate.UserKey(userId.Value);
        if (!_limiter.TryCountPlaybackInfo(userKey))
        {
            return new PlaybackInfoState(target, userId) { Error = PlaybackErrorCode.RateLimitExceeded };
        }

        var admission = _limiter.TryReserve(userKey, target.ClaimId);
        if (admission is Admission.Admitted or Admission.AlreadyActive)
        {
            return new PlaybackInfoState(target, userId);
        }

        _logger.LogWarning("Lecture Odysee limitée pour l'utilisateur {User} : {Admission}", userKey, admission);
        return new PlaybackInfoState(target, userId) { Error = PlaybackErrorCode.RateLimitExceeded };
    }

    private sealed record PlaybackInfoState(OdyseeTarget Target, Guid? UserId)
    {
        public PlaybackErrorCode? Error { get; init; }
    }
}
