using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Catalog;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Search;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.Playback;

/// <summary>
/// Isolation des canaux privés, couche (d) de l'ADR-002 §9 (spike v0.2 S2 : <c>IsEnabledFor</c> n'isole pas l'accès
/// direct par Id, <c>/Items/{id}</c>, <c>/Items?ids=</c>, <c>/Items?parentId=</c>, <c>/Channels/{id}/Items</c>
/// répondent 200 à un autre utilisateur). Filtre MVC global, exécuté avant les autres filtres du plugin :
/// <list type="bullet">
/// <item>action : tout argument lié portant un Id (canal, dossier ou élément) d'un canal privé dont le principal n'est
/// pas le propriétaire est remplacé par un Id aléatoire. L'action de l'hôte répond donc EXACTEMENT comme pour un Id
/// inconnu (même principe que <see cref="StreamGuardFilter"/>, RS-M3). Clé API et anonyme ne sont propriétaires de
/// rien ;</item>
/// <item>résultat : les éléments d'un canal privé étranger sont retirés de toute réponse <c>BaseItemDto</c>,
/// <c>QueryResult&lt;BaseItemDto&gt;</c> ou <c>SearchHintResult</c> (défense en profondeur, requêtes « au nom de »
/// d'un autre utilisateur par un administrateur).</item>
/// </list>
/// Exception : le contrôleur <c>Image</c> (routes anonymes par conception, Id non calculables, ADR-002 §1).
/// </summary>
public sealed class PrivateChannelAccessFilter : IAsyncActionFilter, IAsyncResultFilter
{
    /// <summary>Ordre du filtre (avant les filtres de lecture du plugin, d'ordre 0).</summary>
    public const int FilterOrder = -1000;

    private static readonly string[] _ignoredArgumentFragments = ["user", "session", "device", "livestream", "tuner", "provider"];

    private readonly OdyseeItemLookup _lookup;
    private readonly ILogger<PrivateChannelAccessFilter> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="PrivateChannelAccessFilter"/> class.
    /// </summary>
    /// <param name="lookup">Canaux Odysee du plugin.</param>
    /// <param name="logger">Journal.</param>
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
        if (!IsExempt(context.ActionDescriptor))
        {
            var replaced = Sanitize(context.ActionArguments, PlaybackGate.PrincipalUserId(context.HttpContext.User));
            if (replaced > 0)
            {
                _logger.LogDebug("Canal Odysee privé : {Count} Id d'un autre utilisateur remplacés (réponse « Id inconnu »)", replaced);
            }
        }

        await next().ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task OnResultExecutionAsync(ResultExecutingContext context, ResultExecutionDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        if (!IsExempt(context.ActionDescriptor) && context.Result is ObjectResult { Value: { } value } result)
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
    /// Remplace par des Id aléatoires les Id liés qui désignent un canal privé étranger ou l'un de ses éléments.
    /// </summary>
    /// <param name="arguments">Arguments liés de l'action.</param>
    /// <param name="userId">Utilisateur du principal.</param>
    /// <returns>Le nombre d'Id remplacés.</returns>
    internal int Sanitize(IDictionary<string, object?> arguments, Guid? userId)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        var replaced = 0;
        foreach (var key in arguments.Keys.ToList())
        {
            if (IsIgnored(key))
            {
                continue;
            }

            switch (arguments[key])
            {
                case Guid guid when _lookup.IsForeignId(guid, userId):
                    arguments[key] = Guid.NewGuid();
                    replaced++;
                    break;
                case IList<Guid> { IsReadOnly: false } guids:
                    replaced += SanitizeList(guids, userId);
                    break;
                case Guid[] guids:
                    replaced += SanitizeList(guids, userId);
                    break;
                case string text when Guid.TryParse(text, CultureInfo.InvariantCulture, out var parsed) && _lookup.IsForeignId(parsed, userId):
                    arguments[key] = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
                    replaced++;
                    break;
                case { } body when IsHostDto(body.GetType()):
                    replaced += SanitizeBody(body, userId);
                    break;
            }
        }

        return replaced;
    }

    // Corps de requête de l'hôte (CreatePlaylistDto.Ids, PlaybackStartInfo.ItemId…) : propriétés publiques modifiables
    // nommées *Id ou *Ids, un seul niveau.
    private static bool IsHostDto(Type type)
        => type.IsClass && type != typeof(string) && type.Namespace is { } ns
           && (ns.StartsWith("Jellyfin.", StringComparison.Ordinal) || ns.StartsWith("MediaBrowser.", StringComparison.Ordinal));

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

    private int SanitizeBody(object body, Guid? userId)
    {
        var replaced = 0;
        foreach (var property in body.GetType().GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
        {
            if (!property.CanRead || !property.CanWrite || property.GetIndexParameters().Length > 0 || IsIgnored(property.Name)
                || !(property.Name.EndsWith("Id", StringComparison.Ordinal) || property.Name.EndsWith("Ids", StringComparison.Ordinal)))
            {
                continue;
            }

            switch (property.GetValue(body))
            {
                case Guid guid when _lookup.IsForeignId(guid, userId):
                    property.SetValue(body, Guid.NewGuid());
                    replaced++;
                    break;
                case IEnumerable<Guid> guids when property.PropertyType.IsAssignableFrom(typeof(Guid[])):
                    var copy = guids.ToArray();
                    var count = SanitizeList(copy, userId);
                    if (count > 0)
                    {
                        property.SetValue(body, copy);
                        replaced += count;
                    }

                    break;
                case string text when Guid.TryParse(text, CultureInfo.InvariantCulture, out var parsed) && _lookup.IsForeignId(parsed, userId):
                    property.SetValue(body, Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture));
                    replaced++;
                    break;
            }
        }

        return replaced;
    }

    private static bool IsIgnored(string argument)
        => _ignoredArgumentFragments.Any(f => argument.Contains(f, StringComparison.OrdinalIgnoreCase));

    private static bool IsExempt(Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor descriptor)
        => descriptor is ControllerActionDescriptor action && string.Equals(action.ControllerName, "Image", StringComparison.Ordinal);

    private bool IsForeign(BaseItemDto dto, Guid? userId) => dto is not null && _lookup.IsForeignDto(dto.Id, dto.ChannelId, userId);

    /// <summary>
    /// Sessions (<c>/Sessions</c> : administrateur, clé API ou contrôle à distance des autres utilisateurs, revue v0.2
    /// M2) : élément en cours de lecture ou affiché d'un canal privé étranger retiré, file de lecture filtrée. Les
    /// messages WebSocket « Sessions » et le journal d'activité ne passent pas par MVC (résidu, ADR-002 §9).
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
            if (session.PlayState is { } state)
            {
                state.MediaSourceId = null;
            }
        }

        if (session.NowViewingItem is { } viewing && IsForeign(viewing, userId))
        {
            session.NowViewingItem = null;
        }

        // Entrées de file : Id seul (sans canal), donc vérifiées par la base.
        if (session.NowPlayingQueue is { Count: > 0 } queue && queue.Any(q => _lookup.IsForeignId(q.Id, userId)))
        {
            session.NowPlayingQueue = queue.Where(q => !_lookup.IsForeignId(q.Id, userId)).ToArray();
        }
    }
}
