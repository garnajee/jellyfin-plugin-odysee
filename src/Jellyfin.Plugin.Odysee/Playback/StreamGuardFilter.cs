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

/// <summary>Kind of a host action for an Odysee item.</summary>
public enum GuardedActionKind
{
    /// <summary>Action not concerned.</summary>
    None,

    /// <summary><c>Videos.*Stream*</c>: byte relay allowed with <c>static=true</c>.</summary>
    Stream,

    /// <summary>Transcoding, remux, HLS, audio, subtitles, attachments, trickplay, file: refused.</summary>
    Denied,
}

/// <summary>
/// Global action filter (ADR-003 §3a and §6) on stream actions and the deny list, for Odysee items
/// only (item identified by the bound action argument, RS-F6). In order:
/// <list type="number">
/// <item>anonymous or API key (empty user Guid), unknown user, invisible or non-authentic item:
/// the action runs with a random Id, hence exactly the host's response for an unknown Id (RS-M3);</item>
/// <item>host default authorization policy (<see cref="IAuthorizationService"/>): 403, reason recomputed
/// for the log;</item>
/// <item>deny-listed action, <c>static</c> absent, unavailable item: 403;</item>
/// <item>budget (requests per user and claim, reservation, simultaneous relays): 429;</item>
/// <item>single-use ticket deposited just before the action (RS-M1).</item>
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
    /// <param name="gate">Item identification.</param>
    /// <param name="limiter">Budget.</param>
    /// <param name="tickets">Loopback endpoint tickets.</param>
    /// <param name="userManager">Users.</param>
    /// <param name="authorization">Host authorization service.</param>
    /// <param name="policies">Host policies (default policy).</param>
    /// <param name="network">Network (reason for a refusal, log only).</param>
    /// <param name="logger">Logger.</param>
    /// <param name="metrics">Counters (optional).</param>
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
    /// Classifies an action by its descriptor (controller and action, file attributes read by type name, because
    /// <c>Jellyfin.Api</c> is not published on NuGet).
    /// </summary>
    /// <param name="descriptor">Action descriptor.</param>
    /// <returns>The kind of action.</returns>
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
    /// Item Id bound to the action (<c>itemId</c>, <c>routeItemId</c> or <c>videoId</c>, Guid or string).
    /// </summary>
    /// <param name="arguments">Bound arguments.</param>
    /// <returns>The Id, or null.</returns>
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
            // Unknown Id response, before any other check (RS-M3): the host action runs with a random Id,
            // so that status, type and body are exactly those of this action for an unknown Id (404
            // text/plain from the ExceptionMiddleware, ProblemDetails from NotFound(), 400...). No ticket is deposited.
            _metrics?.Increment(PluginCounter.AccessDenied);
            _logger.LogDebug(
                "Odysee stream refused (unknown Id): {Reason}",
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
            // The policy gives no reason (VERIFIED L0.3): recomputed for the log only.
            var remote = http.GetNormalizedRemoteIP();
            var reason = user.HasPermission(PermissionKind.IsDisabled) ? "disabled" :
                         !_network.IsInLocalNetwork(remote) && !user.HasPermission(PermissionKind.EnableRemoteAccess) ? "remote-access" :
                         !user.IsParentalScheduleAllowed() ? "parental-schedule" :
                         "default-policy";
            _logger.LogWarning("Odysee stream refused (403) for user {User}: {Reason}", userKey, reason);
            Deny(context, StatusCodes.Status403Forbidden, "Access denied by the user's policy.");
            return;
        }

        if (kind == GuardedActionKind.Denied || !IsStatic(context))
        {
            _metrics?.Increment(PluginCounter.TranscodeRoutesRefused);
            _logger.LogWarning(
                "Route refused for Odysee item {ItemId}: {Controller}.{Action} (transcoding, remux, HLS, subtitles, attachments, trickplay forbidden)",
                id,
                (context.ActionDescriptor as ControllerActionDescriptor)?.ControllerName,
                (context.ActionDescriptor as ControllerActionDescriptor)?.ActionName);
            Deny(context, StatusCodes.Status403Forbidden, "Transcoding and remux are forbidden for Odysee content: only direct playback is allowed.");
            return;
        }

        if (target.Unavailable)
        {
            Deny(context, StatusCodes.Status403Forbidden, "Odysee content unavailable (paid, members-only or rental).");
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

#pragma warning disable CA2000 // The lease is released by the host at the end of the response (RegisterForDispose).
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
        _logger.LogDebug("Odysee stream allowed: item {ItemId}, user {User}, ticket deposited", id, userKey);
        await next().ConfigureAwait(false);
    }

    /// <summary>
    /// Replaces the item Id with a random Id in the bound arguments (the host's "unknown Id" response).
    /// </summary>
    /// <param name="arguments">Bound arguments.</param>
    /// <param name="itemId">Odysee item Id.</param>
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
        _logger.LogWarning("Odysee stream limited (429) for user {User}: {Reason}", userKey, reason);
        context.HttpContext.Response.Headers[HeaderNames.RetryAfter] = "30";
        Deny(context, StatusCodes.Status429TooManyRequests, "Odysee rate limit reached: try again later.");
    }
}
