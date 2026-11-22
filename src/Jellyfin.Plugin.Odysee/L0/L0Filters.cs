// L0 EXPERIMENT (phase 3) — throwaway code. L0.2 (PlaybackInfo flags) and L0.3 (IAuthorizationService from a filter).
#pragma warning disable CS1591, SA1600, CA1812, CA1848, CA2254, CA1031
using System;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Filters;
using Jellyfin.Plugin.Odysee.Odysee;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.L0;

/// <summary>ADR-003 §1: steer every client to the native relay through response flags.</summary>
public sealed class L0PlaybackInfoFilter : IAsyncResultFilter
{
    private readonly OdyseeItemLookup _lookup;
    private readonly ILogger<L0PlaybackInfoFilter> _logger;

    public L0PlaybackInfoFilter(OdyseeItemLookup lookup, ILogger<L0PlaybackInfoFilter> logger)
    {
        _lookup = lookup;
        _logger = logger;
    }

    public async Task OnResultExecutionAsync(ResultExecutingContext context, ResultExecutionDelegate next)
    {
        if (context.Result is ObjectResult { Value: PlaybackInfoResponse response })
        {
            var request = context.HttpContext.Request;
            var match = StreamRouteMatcher.Match(request.Path.Value, null);
            if (match.Kind == StreamRouteKind.PlaybackInfo
                && _lookup.GetOdyseeItem(match.ItemId) is { } item
                && ClaimAccessGuard.IsClaimId(item.ExternalId))
            {
                var client = context.HttpContext.User.FindFirst("Jellyfin-Client")?.Value;
                var before = Describe(response);
                var mode = Plugin.Instance?.Configuration.L0PlaybackMode ?? "Flags";
                if (L0Runtime.ForcedError(item.ExternalId) is { } forced)
                {
                    response.MediaSources = Array.Empty<MediaSourceInfo>();
                    response.ErrorCode = forced;
                }
                else if (string.Equals(mode, "PathApiKey", StringComparison.OrdinalIgnoreCase))
                {
                    var token = context.HttpContext.User.FindFirst("Jellyfin-Token")?.Value;
                    RewritePathApiKey(response, item.Id, OdyseePlaybackInfoFilter.BuildPublicBaseUrl(request), token);
                }
                else
                {
                    RewriteFlags(response);
                }

                _logger.LogInformation(
                    "L0-PLAYBACKINFO {Method} item={ItemId} client={Client} mode={Mode} before=[{Before}] after=[{After}]",
                    request.Method,
                    item.Id,
                    client,
                    mode,
                    before,
                    Describe(response));
            }
        }

        await next().ConfigureAwait(false);
    }

    /// <summary>Eligibility is decided from the SERVER values (StreamBuilder + profile), before rewriting.</summary>
    public static void RewriteFlags(PlaybackInfoResponse response)
    {
        var sources = response.MediaSources ?? Array.Empty<MediaSourceInfo>();
        var anyEligible = false;
        foreach (var s in sources)
        {
            var eligible = s.SupportsDirectPlay;
            anyEligible |= eligible;
            s.TranscodingUrl = null;
            s.TranscodingContainer = null;
            s.SupportsTranscoding = false;
            s.Path = null;
            s.IsRemote = false;
            s.RequiredHttpHeaders.Clear();
            s.SupportsDirectPlay = false;
            s.SupportsDirectStream = eligible;
        }

        if (response.ErrorCode is null && !anyEligible)
        {
            response.ErrorCode = PlaybackErrorCode.NoCompatibleStream;
        }
    }

    /// <summary>ADR-003 §1 fallback: Path = public native relay URL with the caller's own token.</summary>
    public static void RewritePathApiKey(PlaybackInfoResponse response, Guid itemId, string publicBase, string? token)
    {
        var sources = response.MediaSources ?? Array.Empty<MediaSourceInfo>();
        var anyEligible = false;
        foreach (var s in sources)
        {
            var eligible = s.SupportsDirectPlay && !string.IsNullOrEmpty(token);
            anyEligible |= eligible;
            s.TranscodingUrl = null;
            s.TranscodingContainer = null;
            s.SupportsTranscoding = false;
            s.SupportsDirectStream = false;
            s.RequiredHttpHeaders.Clear();
            s.IsRemote = true;
            s.SupportsDirectPlay = eligible;
            s.Path = eligible
                ? publicBase + "/Videos/" + itemId.ToString("N") + "/stream.mp4?static=true&mediaSourceId=" + s.Id + "&ApiKey=" + token
                : null;
        }

        if (response.ErrorCode is null && !anyEligible)
        {
            response.ErrorCode = PlaybackErrorCode.NoCompatibleStream;
        }
    }

    private static string Describe(PlaybackInfoResponse r)
    {
        var sources = r.MediaSources ?? Array.Empty<MediaSourceInfo>();
        return "err=" + (r.ErrorCode?.ToString() ?? "-") + " n=" + sources.Count + " "
            + string.Join(" | ", sources.Select(s =>
                $"id={s.Id} DP={s.SupportsDirectPlay} DS={s.SupportsDirectStream} TC={s.SupportsTranscoding} remote={s.IsRemote} "
                + $"path={(s.Path is null ? "null" : (s.Path.Contains("ApiKey=", StringComparison.Ordinal) ? s.Path[..s.Path.IndexOf("ApiKey=", StringComparison.Ordinal)] + "ApiKey=***" : s.Path))} "
                + $"hdrs={s.RequiredHttpHeaders.Count} turl={(s.TranscodingUrl is null ? "null" : "SET")} "
                + $"codecs={string.Join("/", s.MediaStreams.Select(m => m.Codec))}"));
    }
}

/// <summary>ADR-003 §3a + §6 (simplified): static only, authenticated user, default policy re-check, visibility, permit.</summary>
public sealed class L0StreamGuardFilter : IAsyncActionFilter
{
    private readonly OdyseeItemLookup _lookup;
    private readonly IAuthorizationService _authz;
    private readonly IAuthorizationPolicyProvider _policies;
    private readonly IUserManager _userManager;
    private readonly INetworkManager _network;
    private readonly L0Runtime _runtime;
    private readonly ILogger<L0StreamGuardFilter> _logger;

    public L0StreamGuardFilter(OdyseeItemLookup lookup, IAuthorizationService authz, IAuthorizationPolicyProvider policies, IUserManager userManager, INetworkManager network, L0Runtime runtime, ILogger<L0StreamGuardFilter> logger)
    {
        _lookup = lookup;
        _authz = authz;
        _policies = policies;
        _userManager = userManager;
        _network = network;
        _runtime = runtime;
        _logger = logger;
    }

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var http = context.HttpContext;
        var request = http.Request;
        var match = StreamRouteMatcher.Match(request.Path.Value, request.Query["static"].ToString());
        if (match.Kind is StreamRouteKind.None or StreamRouteKind.PlaybackInfo || _lookup.GetOdyseeItem(match.ItemId) is not { } item)
        {
            await next().ConfigureAwait(false);
            return;
        }

        if (match.Kind == StreamRouteKind.Blocked)
        {
            Deny(context, StatusCodes.Status403Forbidden, "blocked-route", item.Id);
            return;
        }

        // StaticStream from here on.
        var user = http.User;
        var userIdRaw = user.FindFirst("Jellyfin-UserId")?.Value;
        var isApiKey = user.FindFirst("Jellyfin-IsApiKey")?.Value;
        var remoteIp = http.GetNormalizedRemoteIP();
        var inLan = _network.IsInLocalNetwork(remoteIp);
        _logger.LogInformation(
            "L0-GUARD {Method} item={ItemId} authenticated={Auth} userId={UserId} isApiKey={IsApiKey} client={Client} remoteIp={Ip} inLocalNetwork={Lan} range={Range} ua={Ua}",
            request.Method,
            item.Id,
            user.Identity?.IsAuthenticated,
            userIdRaw,
            isApiKey,
            user.FindFirst("Jellyfin-Client")?.Value,
            remoteIp,
            inLan,
            request.Headers.Range.ToString(),
            request.Headers.UserAgent.ToString());

        if (!Guid.TryParse(userIdRaw, out var userId) || userId.Equals(Guid.Empty))
        {
            Deny(context, StatusCodes.Status401Unauthorized, "no-user", item.Id);
            return;
        }

        AuthorizationResult result;
        try
        {
            var policy = await _policies.GetDefaultPolicyAsync().ConfigureAwait(false);
            result = await _authz.AuthorizeAsync(user, policy).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "L0-GUARD AuthorizeAsync threw");
            Deny(context, StatusCodes.Status403Forbidden, "authz-exception:" + ex.GetType().Name, item.Id);
            return;
        }

        _logger.LogInformation(
            "L0-GUARD AuthorizeAsync(DefaultPolicy) succeeded={Ok} failedRequirements=[{Failed}]",
            result.Succeeded,
            result.Failure is null ? string.Empty : string.Join(",", result.Failure.FailedRequirements.Select(r => r.GetType().Name)));
        if (!result.Succeeded)
        {
            Deny(context, StatusCodes.Status403Forbidden, "default-policy", item.Id);
            return;
        }

        var jfUser = _userManager.GetUserById(userId);
        if (jfUser is null || !item.IsVisibleStandalone(jfUser))
        {
            Deny(context, StatusCodes.Status403Forbidden, "not-visible", item.Id);
            return;
        }

        _runtime.GrantPermit(item.ExternalId);
        await next().ConfigureAwait(false);
        _logger.LogInformation("L0-GUARD done item={ItemId} status={Status}", item.Id, http.Response.StatusCode);
    }

    private void Deny(ActionExecutingContext context, int status, string reason, Guid itemId)
    {
        _logger.LogWarning("L0-GUARD DENY {Status} reason={Reason} item={ItemId} path={Path}", status, reason, itemId, context.HttpContext.Request.Path.Value);
        context.Result = new ContentResult { StatusCode = status, Content = "Odysee: " + reason, ContentType = "text/plain; charset=utf-8" };
    }
}
