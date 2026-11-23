using System.Collections.Generic;

namespace Jellyfin.Plugin.Odysee.Catalog;

/// <summary>
/// Claims retenus pour un dossier de recherche, lus en mémoire (le terme n'existe que là, ADR-002 §7). Sans aucune
/// dépendance à l'hôte : le canal en dépend.
/// </summary>
public interface ISearchClaimSource
{
    /// <summary>Claims d'un dossier de recherche.</summary>
    /// <param name="folderSuffix">Id externe du dossier sans le préfixe <c>search:</c> (<c>empreinte:aléa</c>).</param>
    /// <returns>Les claims, ou null si le dossier est inconnu (redémarrage, purge, aléa périmé).</returns>
    IReadOnlyList<CatalogEntry>? ResolveClaims(string folderSuffix);
}
