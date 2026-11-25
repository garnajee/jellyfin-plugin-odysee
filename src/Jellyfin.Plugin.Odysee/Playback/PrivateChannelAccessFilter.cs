using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Catalog;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Search;
using MediaBrowser.Model.Session;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.Playback;

/// <summary>
/// Private channel isolation, layer (d) of ADR-002 §9 (spike v0.2 S2: <c>IsEnabledFor</c> does not isolate direct
/// access by Id, <c>/Items/{id}</c>, <c>/Items?ids=</c>, <c>/Items?parentId=</c>, <c>/Channels/{id}/Items</c>
/// answer 200 to another user). Global MVC filter, run before the plugin's other filters:
/// <list type="bullet">
/// <item>action: any bound argument carrying an Id (channel, folder or item) of a private channel whose owner is not the
/// principal is replaced by a random Id. The host action therefore answers EXACTLY as for an unknown
/// Id (same principle as <see cref="StreamGuardFilter"/>, RS-M3). API key and anonymous callers own
/// nothing;</item>
/// <item>result: items of a foreign private channel are removed from any <c>BaseItemDto</c>,
/// <c>QueryResult&lt;BaseItemDto&gt;</c> or <c>SearchHintResult</c> response (defense in depth, "on behalf of"
/// requests for another user by an administrator).</item>
/// </list>
/// Exception: anonymous rendering of images by the <c>Image</c> controller (GET/HEAD, non-computable Ids, ADR-002 §1).
/// </summary>
public sealed class PrivateChannelAccessFilter : IAsyncActionFilter, IAsyncResultFilter
{
    /// <summary>Filter order (before the plugin's playback filters, of order 0).</summary>
    public const int FilterOrder = -1000;

    /// <summary>Maximum depth when walking a request body.</summary>
    public const int MaxBodyDepth = 3;

    private static readonly string[] _ignoredArgumentFragments = ["user", "session", "device", "livestream", "tuner", "provider"];
    private static readonly string[] _settingsBodySuffixes = ["Policy", "Configuration", "Options"];

    private readonly OdyseeItemLookup _lookup;
    private readonly ILogger<PrivateChannelAccessFilter> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="PrivateChannelAccessFilter"/> class.
    /// </summary>
    /// <param name="lookup">Plugin's Odysee channels.</param>
    /// <param name="logger">Logger.</param>
    public PrivateChannelAccessFilter(OdyseeItemLookup lookup, ILogger<PrivateChannelAccessFilter> logger)
    {
        _lookup = lookup;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        if (!IsExempt(context.ActionDescriptor, context.HttpContext.Request.Method))
        {
            var replaced = Sanitize(context.ActionArguments, PlaybackGate.PrincipalUserId(context.HttpContext.User));
            if (replaced > 0)
            {
                _logger.LogDebug("Private Odysee channel: {Count} Id(s) of another user replaced (\"unknown Id\" response)", replaced);
            }
        }

        await next().ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task OnResultExecutionAsync(ResultExecutingContext context, ResultExecutionDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        if (!IsExempt(context.ActionDescriptor, context.HttpContext.Request.Method) && context.Result is ObjectResult { Value: { } value } result)
        {
            var userId = PlaybackGate.PrincipalUserId(context.HttpContext.User);
            switch (value)
            {
                case QueryResult<BaseItemDto> query:
                    var kept = query.Items.Where(d => !IsForeign(d, userId)).ToArray();
                    if (kept.Length != query.Items.Count)
                    {
                        query.TotalRecordCount = Math.Max(0, query.TotalRecordCount - (query.Items.Count - kept.Length));
                        query.Items = kept;
                    }

                    break;
                case BaseItemDto dto when IsForeign(dto, userId):
                    context.Result = new NotFoundResult();
                    break;
                case IEnumerable<BaseItemDto> list:
                    var all = list.ToList();
                    if (all.Any(d => IsForeign(d, userId)))
                    {
                        result.Value = all.Where(d => !IsForeign(d, userId)).ToArray();
                    }

                    break;
                case IEnumerable<SessionInfoDto> sessions:
                    foreach (var session in sessions)
                    {
                        ScrubSession(session, userId);
                    }

                    break;
                case SessionInfoDto session:
                    ScrubSession(session, userId);
                    break;
                case SearchHintResult hints:
                    var visible = hints.SearchHints.Where(h => !_lookup.IsForeignDto(h.Id, h.ChannelId, userId)).ToArray();
                    if (visible.Length != hints.SearchHints.Count)
                    {
                        result.Value = new SearchHintResult(visible, Math.Max(0, hints.TotalRecordCount - (hints.SearchHints.Count - visible.Length)));
                    }

                    break;
            }
        }

        await next().ConfigureAwait(false);
    }

    /// <summary>
    /// Replaces with random Ids the bound Ids that designate a foreign private channel or one of its items.
    /// Simple arguments (Guid, string, lists): name ignored if it designates a user, a session, a device...;
    /// host request bodies: walked to <see cref="MaxBodyDepth"/> levels (DTO collections included),
    /// any <c>Guid</c> property, list of <c>Guid</c> or <c>string[]</c> of Guid inspected whatever its name
    /// (review v0.2, F1: <c>PlayRequestDto.PlayingQueue</c>, <c>PlaybackProgressInfo.NowPlayingQueue[].Id</c>...),
    /// name-based exclusion applying only to leaf Guids.
    /// </summary>
    /// <param name="arguments">Bound arguments of the action.</param>
    /// <param name="userId">Principal's user.</param>
    /// <returns>The number of Ids replaced.</returns>
    internal int Sanitize(IDictionary<string, object?> arguments, Guid? userId)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        var replaced = 0;
        foreach (var key in arguments.Keys.ToList())
        {
            var value = arguments[key];
            if (value is null)
            {
                continue;
            }

            if (IsHostDto(value.GetType()))
            {
                replaced += SanitizeObject(value, userId, 1);
                continue;
            }

            var leafIgnored = IsIgnored(key);
            switch (value)
            {
                case Guid guid when !leafIgnored && _lookup.IsForeignId(guid, userId):
                    arguments[key] = Guid.NewGuid();
                    replaced++;
                    break;
                case string text when !leafIgnored && IsForeignText(text, userId):
                    arguments[key] = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
                    replaced++;
                    break;
                case string:
                    break;
                case Guid[] guids when !leafIgnored:
                    replaced += SanitizeList(guids, userId);
                    break;
                case IList<Guid> { IsReadOnly: false } guids when !leafIgnored:
                    replaced += SanitizeList(guids, userId);
                    break;
                case string[] texts when !leafIgnored:
                    replaced += SanitizeTexts(texts, userId);
                    break;
                case System.Collections.IEnumerable items:
                    replaced += SanitizeElements(items, userId, 1);
                    break;
            }
        }

        return replaced;
    }

    // Host request bodies (CreatePlaylistDto.Ids, PlaybackStartInfo.ItemId...), excluding admin settings
    // (UserPolicy.EnabledChannels..., which reveal nothing and must never be altered).
    private static bool IsHostDto(Type type)
        => type.IsClass && type != typeof(string) && type.Namespace is { } ns
           && (ns.StartsWith("Jellyfin.", StringComparison.Ordinal) || ns.StartsWith("MediaBrowser.", StringComparison.Ordinal))
           && !_settingsBodySuffixes.Any(suffix => type.Name.EndsWith(suffix, StringComparison.Ordinal));

    private bool IsForeignText(string text, Guid? userId)
        => Guid.TryParse(text, CultureInfo.InvariantCulture, out var parsed) && _lookup.IsForeignId(parsed, userId);

    private int SanitizeList(IList<Guid> guids, Guid? userId)
    {
        var replaced = 0;
        for (var i = 0; i < guids.Count; i++)
        {
            if (_lookup.IsForeignId(guids[i], userId))
            {
                guids[i] = Guid.NewGuid();
                replaced++;
            }
        }

        return replaced;
    }

    private int SanitizeTexts(string?[] texts, Guid? userId)
    {
        var replaced = 0;
        for (var i = 0; i < texts.Length; i++)
        {
            if (texts[i] is { } text && IsForeignText(text, userId))
            {
                texts[i] = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
                replaced++;
            }
        }

        return replaced;
    }

    private int SanitizeElements(System.Collections.IEnumerable items, Guid? userId, int depth)
    {
        if (depth > MaxBodyDepth)
        {
            return 0;
        }

        var replaced = 0;
        foreach (var element in items)
        {
            if (element is not null && IsHostDto(element.GetType()))
            {
                replaced += SanitizeObject(element, userId, depth);
            }
        }

        return replaced;
    }

    private int SanitizeObject(object body, Guid? userId, int depth)
    {
        if (depth > MaxBodyDepth)
        {
            return 0;
        }

        var replaced = 0;
        foreach (var property in body.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!property.CanRead || property.GetIndexParameters().Length > 0)
            {
                continue;
            }

            var leafIgnored = IsIgnored(property.Name);
            switch (property.GetValue(body))
            {
                case null:
                    break;
                case Guid guid when !leafIgnored && property.CanWrite && _lookup.IsForeignId(guid, userId):
                    property.SetValue(body, Guid.NewGuid());
                    replaced++;
                    break;
                case Guid:
                    break;
                case string text when !leafIgnored && property.CanWrite && IsIdName(property.Name) && IsForeignText(text, userId):
                    property.SetValue(body, Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture));
                    replaced++;
                    break;
                case string:
                    break;
                case Guid[] guids when !leafIgnored:
                    replaced += SanitizeList(guids, userId);
                    break;
                case IList<Guid> { IsReadOnly: false } guids when !leafIgnored:
                    replaced += SanitizeList(guids, userId);
                    break;
                case IEnumerable<Guid> guids when !leafIgnored && property.CanWrite && property.PropertyType.IsAssignableFrom(typeof(Guid[])):
                    var copy = guids.ToArray();
                    var count = SanitizeList(copy, userId);
                    if (count > 0)
                    {
                        property.SetValue(body, copy);
                        replaced += count;
                    }

                    break;
                case string[] texts when !leafIgnored:
                    replaced += SanitizeTexts(texts, userId);
                    break;
                case System.Collections.IEnumerable items:
                    replaced += SanitizeElements(items, userId, depth + 1);
                    break;
                case { } nested when IsHostDto(nested.GetType()):
                    replaced += SanitizeObject(nested, userId, depth + 1);
                    break;
            }
        }

        return replaced;
    }

    private static bool IsIdName(string name)
        => name.EndsWith("Id", StringComparison.Ordinal) || name.EndsWith("Ids", StringComparison.Ordinal);

    private static bool IsIgnored(string argument)
        => _ignoredArgumentFragments.Any(f => argument.Contains(f, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Exemption (review v0.2, F4): only the RENDERING of an image by the <c>Image</c> controller - GET or HEAD of a route
    /// carrying an image type (<c>{imageType}</c>), anonymous in the host (<c>ImageController.cs</c> L552-553, v12.4,
    /// ADR-002 §1) - because clients load images without a token. Everything else (POST, DELETE, and
    /// <c>GET /Items/{id}/Images</c> which exposes <c>ImageInfo.Path</c>, authenticated) goes through the filter.
    /// </summary>
    private static bool IsExempt(Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor descriptor, string? method)
        => descriptor is ControllerActionDescriptor action
           && string.Equals(action.ControllerName, "Image", StringComparison.Ordinal)
           && (HttpMethods.IsGet(method ?? string.Empty) || HttpMethods.IsHead(method ?? string.Empty))
           && action.AttributeRouteInfo?.Template?.Contains("{imageType}", StringComparison.OrdinalIgnoreCase) == true;

    private bool IsForeign(BaseItemDto dto, Guid? userId) => dto is not null && _lookup.IsForeignDto(dto.Id, dto.ChannelId, userId);

    /// <summary>
    /// Sessions (<c>/Sessions</c>: administrator, API key or remote control of other users, review v0.2
    /// M2): item being played or displayed from a foreign private channel removed, playback queue filtered. The
    /// "Sessions" WebSocket messages and the activity log do not go through MVC (residue, ADR-002 §9).
    /// </summary>
    private void ScrubSession(SessionInfoDto? session, Guid? userId)
    {
        if (session is null)
        {
            return;
        }

        if (session.NowPlayingItem is { } playing && IsForeign(playing, userId))
        {
            session.NowPlayingItem = null;
            session.PlaylistItemId = null;
            if (session.PlayState is not null)
            {
                // New object: the DTO's one may be the host's live session state (never modified).
                session.PlayState = new PlayerStateInfo();
            }
        }

        if (session.NowViewingItem is { } viewing && IsForeign(viewing, userId))
        {
            session.NowViewingItem = null;
        }

        // Queue entries: Id only (no channel), hence verified against the database.
        if (session.NowPlayingQueue is { Count: > 0 } queue && queue.Any(q => _lookup.IsForeignId(q.Id, userId)))
        {
            session.NowPlayingQueue = queue.Where(q => !_lookup.IsForeignId(q.Id, userId)).ToArray();
        }
    }
}
