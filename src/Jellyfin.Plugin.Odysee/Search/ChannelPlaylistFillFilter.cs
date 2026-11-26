using System;
using System.Globalization;
using System.Security.Claims;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Catalog;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.Search;

/// <summary>
/// Fills a channel playlist (<see cref="ChannelPlaylists"/>) the first time its owner opens it (v0.4.1): before any
/// action whose argument <c>itemId</c>, <c>playlistId</c> or <c>parentId</c> is an unfilled channel playlist
/// (<c>GET /Users/{userId}/Items/{itemId}</c>, <c>GET /Items/{itemId}</c>, <c>GET /Playlists/{playlistId}/Items</c>,
/// <c>GET /Items?parentId=</c>: the calls made by Jellyfin Web 12.4 when it opens a playlist, recorded in the v0.4.1
/// spike). Requests of another user, or with an API key, never fill anything. One Odysee call per channel playlist
/// opened, never at search time; a failure leaves the playlist empty and the request goes on.
/// </summary>
public sealed class ChannelPlaylistFillFilter : IAsyncActionFilter
{
    private static readonly string[] _argumentNames = { "itemId", "playlistId", "parentId" };

    private readonly ChannelPlaylists _playlists;
    private readonly ILogger<ChannelPlaylistFillFilter> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="ChannelPlaylistFillFilter"/> class.
    /// </summary>
    /// <param name="playlists">Channel playlists.</param>
    /// <param name="logger">Logger.</param>
    public ChannelPlaylistFillFilter(ChannelPlaylists playlists, ILogger<ChannelPlaylistFillFilter> logger)
    {
        _playlists = playlists;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        if (FindTarget(context) is { } playlistId && PrincipalUserId(context.HttpContext.User) is { } userId)
        {
            try
            {
                await _playlists.FillAsync(playlistId, userId, context.HttpContext.RequestAborted).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Never the exception itself (an Odysee client error may carry a URL).
                _logger.LogWarning("Filling a channel playlist failed ({Type})", ex.GetType().Name);
            }
        }

        await next().ConfigureAwait(false);
    }

    /// <summary>User of the principal (session), as the other filters read it; null for an API key or anonymous.</summary>
    /// <param name="principal">Principal.</param>
    /// <returns>The user, or null.</returns>
    internal static Guid? PrincipalUserId(ClaimsPrincipal? principal)
        => Guid.TryParse(principal?.FindFirst(OdyseeConstants.UserIdClaimType)?.Value, CultureInfo.InvariantCulture, out var id) && id != Guid.Empty ? id : null;

    private Guid? FindTarget(ActionExecutingContext context)
    {
        foreach (var name in _argumentNames)
        {
            if (context.ActionArguments.TryGetValue(name, out var value) && value is Guid id)
            {
                // Opened: a tracked playlist lives 1 h more (no-op for any other item).
                _playlists.Touch(id);
                if (_playlists.NeedsFill(id))
                {
                    return id;
                }
            }
        }

        return null;
    }
}
