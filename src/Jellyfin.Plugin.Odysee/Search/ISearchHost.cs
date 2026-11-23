using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Catalog;

namespace Jellyfin.Plugin.Odysee.Search;

/// <summary>Dossier de recherche présent en base.</summary>
/// <param name="Id">Id Jellyfin.</param>
/// <param name="ExternalId">Id externe (<c>search:...</c>).</param>
public readonly record struct SearchFolderRef(Guid Id, string ExternalId);

/// <summary>
/// Opérations de l'hôte nécessaires à la recherche, toutes par les API officielles. <c>IChannelManager</c> est
/// résolu à la demande (jamais injecté : dépendance circulaire avec le canal, constatée en conteneur).
/// </summary>
public interface ISearchHost
{
    /// <summary>Id Jellyfin d'une vidéo du canal pour un Id externe.</summary>
    /// <param name="externalId">Id externe.</param>
    /// <returns>L'Id.</returns>
    Guid GetVideoId(string externalId);

    /// <summary>Présence d'un élément en base.</summary>
    /// <param name="itemId">Id Jellyfin.</param>
    /// <returns>La présence.</returns>
    ItemPresence GetPresence(Guid itemId);

    /// <summary>Crée le dossier caché sans parent s'il n'existe pas, puis le liste par le gestionnaire de canaux.</summary>
    /// <param name="externalId">Id externe <c>search:empreinte:aléa</c>.</param>
    /// <param name="cancellationToken">Annulation.</param>
    /// <returns>Les Id des éléments du dossier.</returns>
    Task<IReadOnlyList<Guid>> ListFolderAsync(string externalId, CancellationToken cancellationToken);

    /// <summary>Rafraîchit un élément créé (fournisseurs de métadonnées et d'images), pour qu'il soit visible.</summary>
    /// <param name="itemId">Id Jellyfin.</param>
    /// <param name="cancellationToken">Annulation.</param>
    /// <returns>Une tâche.</returns>
    Task RefreshAsync(Guid itemId, CancellationToken cancellationToken);

    /// <summary>Le canal est visible et la classification autorisée pour cet utilisateur.</summary>
    /// <param name="userId">Utilisateur.</param>
    /// <returns>Vrai si accès.</returns>
    bool IsVisibleTo(Guid userId);

    /// <summary>Dossiers cachés du canal dont l'Id externe commence par <c>search:</c>.</summary>
    /// <returns>Les dossiers.</returns>
    IReadOnlyList<SearchFolderRef> ListSearchFolders();

    /// <summary>Supprime un dossier (et ses enfants) par l'API officielle.</summary>
    /// <param name="folderId">Id du dossier.</param>
    void DeleteFolder(Guid folderId);
}
