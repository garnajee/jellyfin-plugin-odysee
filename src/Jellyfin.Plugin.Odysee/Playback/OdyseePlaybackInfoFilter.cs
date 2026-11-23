using System;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Odysee.Catalog;
using Jellyfin.Plugin.Odysee.Domain;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Jellyfin.Plugin.Odysee.Playback;

/// <summary>
/// Réécrit la réponse <c>Items/{id}/PlaybackInfo</c> des éléments Odysee :
/// supprime toute URL de transcodage, pose <c>NoCompatibleStream</c> si aucune source n'est en lecture directe,
/// et remplace <c>Path</c> par l'URL client à jeton (jamais stockée en base).
/// </summary>
public sealed class OdyseePlaybackInfoFilter : IAsyncResultFilter
{
    /// <summary>
    /// Type de claim portant l'Id utilisateur : <c>InternalClaimTypes.UserId = "Jellyfin-UserId"</c>
    /// (Jellyfin.Api/Constants/InternalClaimTypes.cs v12.4 L11 ; Jellyfin.Api n'est pas publié sur NuGet).
    /// </summary>
    internal const string UserIdClaimType = "Jellyfin-UserId";

    private readonly OdyseeItemLookup _lookup;
    private readonly PlayPathBuilder _pathBuilder;

    /// <summary>
    /// Initializes a new instance of the <see cref="OdyseePlaybackInfoFilter"/> class.
    /// </summary>
    /// <param name="lookup">Recherche d'éléments Odysee.</param>
    /// <param name="pathBuilder">Constructeur d'URL.</param>
    public OdyseePlaybackInfoFilter(OdyseeItemLookup lookup, PlayPathBuilder pathBuilder)
    {
        _lookup = lookup;
        _pathBuilder = pathBuilder;
    }

    /// <inheritdoc />
    public async Task OnResultExecutionAsync(ResultExecutingContext context, ResultExecutionDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        // ActionResult<PlaybackInfoResponse> est converti en ObjectResult avant les filtres de résultat.
        if (context.Result is ObjectResult { Value: PlaybackInfoResponse response })
        {
            var request = context.HttpContext.Request;
            var match = StreamRouteMatcher.Match(request.Path.Value, null);
            if (match.Kind == StreamRouteKind.PlaybackInfo
                && _lookup.GetOdyseeItem(match.ItemId) is { } item
                && item.ProviderIds.TryGetValue(ItemIdentity.ProviderKey, out var claimId)
                && ClaimAccessGuard.IsClaimId(claimId))
            {
                if (item.Tags.Contains(ContentPolicy.UnavailableTag, StringComparer.Ordinal))
                {
                    // Payant, membres, location : élément affiché mais jamais lisible (A5, ADR-002 §6, ADR-003 §7).
                    MarkUnavailable(response);
                    await next().ConfigureAwait(false);
                    return;
                }

                // ExternalId est désormais un Id à clé secrète (constat M3) : le claim_id vient de ProviderIds.
                Guid? userId = Guid.TryParse(context.HttpContext.User.FindFirst(UserIdClaimType)?.Value, out var uid) ? uid : null;
                Rewrite(response, claimId, userId, BuildPublicBaseUrl(request), _pathBuilder);
            }
        }

        await next().ConfigureAwait(false);
    }

    /// <summary>
    /// Réponse d'un élément indisponible : aucune source, erreur <c>NotAllowed</c> (message explicite côté client).
    /// </summary>
    /// <param name="response">Réponse à modifier.</param>
    public static void MarkUnavailable(PlaybackInfoResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        response.MediaSources = Array.Empty<MediaBrowser.Model.Dto.MediaSourceInfo>();
        response.ErrorCode = PlaybackErrorCode.NotAllowed;
    }

    /// <summary>
    /// Réécriture pure (testable).
    /// </summary>
    /// <param name="response">Réponse à modifier.</param>
    /// <param name="claimId">Claim.</param>
    /// <param name="userId">Utilisateur (null : pas de jeton client, Path inchangé).</param>
    /// <param name="publicBaseUrl">Adresse publique vue par le client.</param>
    /// <param name="pathBuilder">Constructeur d'URL.</param>
    public static void Rewrite(PlaybackInfoResponse response, string claimId, Guid? userId, string publicBaseUrl, PlayPathBuilder pathBuilder)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(pathBuilder);

        foreach (var source in response.MediaSources ?? Array.Empty<MediaBrowser.Model.Dto.MediaSourceInfo>())
        {
            source.TranscodingUrl = null;
            source.TranscodingContainer = null;
            source.TranscodingSubProtocol = MediaStreamProtocol.http;
            source.SupportsTranscoding = false;
            source.SupportsDirectStream = false;
            if (userId is Guid id && !id.Equals(Guid.Empty))
            {
                source.Path = pathBuilder.BuildClientPath(publicBaseUrl, claimId, id);
            }
        }

        if (response.ErrorCode is null && !(response.MediaSources ?? Array.Empty<MediaBrowser.Model.Dto.MediaSourceInfo>()).Any(s => s.SupportsDirectPlay))
        {
            response.ErrorCode = PlaybackErrorCode.NoCompatibleStream;
        }
    }

    /// <summary>
    /// Adresse publique telle que vue par le client (schéma + hôte + PathBase, qui contient la BaseUrl de Jellyfin).
    /// </summary>
    /// <param name="request">Requête.</param>
    /// <returns>L'adresse.</returns>
    internal static string BuildPublicBaseUrl(HttpRequest request)
        => request.Scheme + "://" + request.Host.Value + request.PathBase.Value;
}
