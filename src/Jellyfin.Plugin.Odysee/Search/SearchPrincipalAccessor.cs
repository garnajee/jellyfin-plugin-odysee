using System;
using System.Globalization;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.Odysee.Search;

/// <summary>Identité de la requête en cours, lue dans le principal seul (RS-M5).</summary>
public interface ISearchPrincipalAccessor
{
    /// <summary>
    /// Lit l'Id utilisateur du claim <c>Jellyfin-UserId</c> du principal.
    /// </summary>
    /// <returns>L'Id, ou null (aucun contexte HTTP, clé API, claim absent ou illisible).</returns>
    Guid? GetPrincipalUserId();

    /// <summary>Comme <see cref="GetPrincipalUserId"/>, avec la raison de l'absence (journal de diagnostic, sans donnée personnelle).</summary>
    /// <param name="reason">Raison : session, pas d'accessor, pas de contexte, claim absent, ou claim illisible.</param>
    /// <returns>L'Id, ou null.</returns>
    Guid? Resolve(out string reason);
}

/// <summary>Implémentation sur <see cref="IHttpContextAccessor"/> (L0.11 : visibilité depuis le fournisseur à vérifier en conteneur).</summary>
public sealed class SearchPrincipalAccessor : ISearchPrincipalAccessor
{
    private readonly IHttpContextAccessor? _accessor;

    /// <summary>
    /// Initializes a new instance of the <see cref="SearchPrincipalAccessor"/> class.
    /// </summary>
    /// <param name="accessor">Accès au contexte HTTP (enregistré par l'hôte) ; null : recherche anonyme.</param>
    public SearchPrincipalAccessor(IHttpContextAccessor? accessor = null) => _accessor = accessor;

    /// <inheritdoc />
    public Guid? GetPrincipalUserId() => Resolve(out _);

    /// <inheritdoc />
    public Guid? Resolve(out string reason)
    {
        if (_accessor is null)
        {
            reason = "pas d'accessor";
            return null;
        }

        if (_accessor.HttpContext is not { } context)
        {
            reason = "pas de contexte";
            return null;
        }

        var value = context.User?.FindFirst(OdyseeConstants.UserIdClaimType)?.Value;
        if (value is null)
        {
            reason = "claim absent";
            return null;
        }

        if (Guid.TryParse(value, CultureInfo.InvariantCulture, out var id) && id != Guid.Empty)
        {
            reason = "session";
            return id;
        }

        // Clé API : Jellyfin pose un Jellyfin-UserId vide (constaté en conteneur, L5) : anonyme.
        reason = Guid.TryParse(value, CultureInfo.InvariantCulture, out _) ? "clé API" : "claim illisible";
        return null;
    }
}
