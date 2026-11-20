// PROTOTYPE phase 0
// Garde-fou transcodage, enregistré comme filtre MVC global (Configure<MvcOptions>) plutôt que comme IStartupFilter :
// un IStartupFilter s'insère AVANT app.UseBaseUrlRedirection()/app.Map(BaseUrl) (Jellyfin.Server/Startup.cs v12.4
// L173-177), donc avant le routage et l'authentification ; un filtre MVC s'exécute après le routage, voit le chemin
// sans BaseUrl, et peut modifier l'objet PlaybackInfoResponse avant sérialisation (aucune réécriture de JSON brut).
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Catalog;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.Playback;

/// <summary>
/// Refuse (403) les routes de transcodage, remux et HLS pour les éléments du canal Odysee.
/// </summary>
public sealed class OdyseeTranscodeGuardFilter : IAsyncActionFilter
{
    private readonly OdyseeItemLookup _lookup;
    private readonly ILogger<OdyseeTranscodeGuardFilter> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="OdyseeTranscodeGuardFilter"/> class.
    /// </summary>
    /// <param name="lookup">Recherche d'éléments Odysee.</param>
    /// <param name="logger">Journal.</param>
    public OdyseeTranscodeGuardFilter(OdyseeItemLookup lookup, ILogger<OdyseeTranscodeGuardFilter> logger)
    {
        _lookup = lookup;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        System.ArgumentNullException.ThrowIfNull(context);
        System.ArgumentNullException.ThrowIfNull(next);

        var request = context.HttpContext.Request;
        var match = StreamRouteMatcher.Match(request.Path.Value, request.Query["static"].ToString());
        if (match.Kind == StreamRouteKind.Blocked && _lookup.GetOdyseeItem(match.ItemId) is not null)
        {
            _logger.LogWarning("Route de transcodage/remux/HLS refusée pour l'élément Odysee {ItemId} : {Path}", match.ItemId, request.Path.Value);
            context.Result = new ContentResult
            {
                StatusCode = StatusCodes.Status403Forbidden,
                Content = "Transcodage et remux interdits pour les contenus Odysee : seule la lecture directe est autorisée.",
                ContentType = "text/plain; charset=utf-8",
            };
            return;
        }

        await next().ConfigureAwait(false);
    }
}
