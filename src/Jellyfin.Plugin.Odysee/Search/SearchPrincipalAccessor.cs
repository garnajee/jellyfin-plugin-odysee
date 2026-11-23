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
    public Guid? GetPrincipalUserId()
    {
        var value = _accessor?.HttpContext?.User?.FindFirst(OdyseeConstants.UserIdClaimType)?.Value;
        return Guid.TryParse(value, CultureInfo.InvariantCulture, out var id) && id != Guid.Empty ? id : null;
    }
}
