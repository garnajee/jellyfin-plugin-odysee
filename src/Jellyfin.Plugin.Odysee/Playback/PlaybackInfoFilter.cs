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

/// <summary>Mode for steering clients to the relay (ADR-003 §1).</summary>
public enum PlaybackPathMode
{
    /// <summary>Flags (default, VERIFIED on Web): null <c>Path</c>, <c>SupportsDirectStream=true</c>.</summary>
    Flags,

    /// <summary>Fallback (trial H8): <c>Path</c> = native relay with the requester's token, on the response copy.</summary>
    PathApiKey,
}

/// <summary>
/// Filter for <c>Items/{itemId}/PlaybackInfo</c> (GET and POST) for Odysee items (ADR-003 §1, §7, §8; RS-M2,
/// RS-M5).
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Before the action: budget reservation for the principal's user (never for an API key, an
/// anonymous caller or a <c>userId</c> designating someone else); the action is never short-circuited.</item>
/// <item>After the action (even if another filter short-circuited): each Odysee source of the response is
/// replaced by its copy, then <c>Path</c>, <c>RequiredHttpHeaders</c> and <c>TranscodingUrl</c> are cleared, errors
/// included; eligibility is read from the <c>SupportsDirectPlay</c> computed by the server before rewriting.</item>
/// <item>Errors: <c>NotAllowed</c> (unavailable or guard), <c>RateLimitExceeded</c> (budget),
/// <c>NoCompatibleStream</c> (incompatible profile, without <c>TranscodingUrl</c>).</item>
/// </list>
/// </remarks>
public sealed class PlaybackInfoFilter : IAsyncActionFilter, IAsyncAlwaysRunResultFilter
{
    /// <summary>Key of <c>HttpContext.Items</c> carrying the decision made before the action.</summary>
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
    /// <param name="gate">Item identification.</param>
    /// <param name="limiter">Budget.</param>
    /// <param name="configuration">Configuration (steering mode).</param>
    /// <param name="logger">Logger.</param>
    /// <param name="metrics">Counters (optional).</param>
    /// <param name="userManager">Users (item visibility).</param>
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

                    _logger.LogInformation("Odysee PlaybackInfo {ItemId}: {Error}", state.Target.Item.Id, code);
                }
            }
            else if (response.MediaSources?.Any(IsOdyseeSource) == true)
            {
                // Defense in depth: an Odysee source never leaves with its loopback address or its marker.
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
    /// Pure rewrite (testable). Never modifies a received instance: each source is replaced by its copy.
    /// </summary>
    /// <param name="response">Response.</param>
    /// <param name="error">Error imposed by the plugin (null: decision based on the sources).</param>
    /// <param name="mode">Steering mode.</param>
    /// <param name="itemId">Item.</param>
    /// <param name="publicBase">Public address seen by the client (<see cref="PlaybackPathMode.PathApiKey"/> mode).</param>
    /// <param name="token">Requester's token (<see cref="PlaybackPathMode.PathApiKey"/> mode), null if no user.</param>
    public static void Rewrite(PlaybackInfoResponse response, PlaybackErrorCode? error, PlaybackPathMode mode, Guid itemId, string publicBase, string? token)
    {
        ArgumentNullException.ThrowIfNull(response);
        var sources = (response.MediaSources ?? Array.Empty<MediaSourceInfo>()).Select(Copy).ToList();
        var anyEligible = false;
        foreach (var source in sources)
        {
            // Value computed by the server (client profile) BEFORE any rewriting (L0.2).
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

    /// <summary>Deep copy of a source (serialization then deserialization, like the host).</summary>
    /// <param name="source">Source.</param>
    /// <returns>The copy.</returns>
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
            // PlaybackInfoDto is in Jellyfin.Api (not published on NuGet): read by reflection.
            requested = bodyUser;
        }

        // RS-M5: identity of the principal only; a userId designating someone else is treated as anonymous.
        var userId = principal is { } p && (requested is null || requested.Value.Equals(p)) ? p : (Guid?)null;
        if (target.Unavailable)
        {
            return new PlaybackInfoState(target, userId) { Error = PlaybackErrorCode.NotAllowed };
        }

        // Review L7, F4: the item must be visible to the user BEFORE any budget reservation.
        var user = userId is { } uid ? _userManager.GetUserById(uid) : null;
        if (userId is null || user is null || !_isVisible(target.Item, user))
        {
            // API key, other user or invisible item: no per-user budget, but a global counter.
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

        _logger.LogWarning("Odysee playback limited for user {User}: {Admission}", userKey, admission);
        return new PlaybackInfoState(target, userId) { Error = PlaybackErrorCode.RateLimitExceeded };
    }

    private sealed record PlaybackInfoState(OdyseeTarget Target, Guid? UserId)
    {
        public PlaybackErrorCode? Error { get; init; }
    }
}
