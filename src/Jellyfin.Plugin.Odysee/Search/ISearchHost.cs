using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Catalog;

namespace Jellyfin.Plugin.Odysee.Search;

/// <summary>
/// Opérations de l'hôte nécessaires à la recherche, toutes par les API officielles. Les résultats vivent dans le
/// dossier « Recherche » du canal privé de l'utilisateur (ADR-002 §7, §9) : plus aucun dossier sans parent.
/// </summary>
public interface ISearchHost
{
    /// <summary>Emplacement de canal privé d'un utilisateur (affecté au besoin).</summary>
    /// <param name="userId">Utilisateur authentifié.</param>
    /// <returns>L'emplacement, ou null (pool plein).</returns>
    int? SlotOf(Guid userId);

    /// <summary>Portée courante d'un emplacement.</summary>
    /// <param name="slot">Emplacement.</param>
    /// <returns>La portée, ou null s'il n'est pas affecté.</returns>
    string? ScopeOf(int slot);

    /// <summary>Id Jellyfin d'une vidéo d'un emplacement pour un Id externe.</summary>
    /// <param name="slot">Emplacement.</param>
    /// <param name="externalId">Id externe.</param>
    /// <returns>L'Id.</returns>
    Guid GetVideoId(int slot, string externalId);

    /// <summary>Id Jellyfin du dossier « Recherche » d'un emplacement affecté (vide sinon).</summary>
    /// <param name="slot">Emplacement.</param>
    /// <returns>L'Id.</returns>
    Guid GetSearchFolderId(int slot);

    /// <summary>Présence d'un élément en base.</summary>
    /// <param name="itemId">Id Jellyfin.</param>
    /// <returns>La présence.</returns>
    ItemPresence GetPresence(Guid itemId);

    /// <summary>Liste le dossier « Recherche » d'un emplacement par le gestionnaire de canaux.</summary>
    /// <param name="slot">Emplacement.</param>
    /// <param name="cancellationToken">Annulation.</param>
    /// <returns>Les Id des vidéos du dossier.</returns>
    Task<IReadOnlyList<Guid>> ListSearchFolderAsync(int slot, CancellationToken cancellationToken);

    /// <summary>Rafraîchit un élément créé (fournisseurs de métadonnées et d'images), pour qu'il soit visible.</summary>
    /// <param name="itemId">Id Jellyfin.</param>
    /// <param name="cancellationToken">Annulation.</param>
    /// <returns>Une tâche.</returns>
    Task RefreshAsync(Guid itemId, CancellationToken cancellationToken);

    /// <summary>L'utilisateur a un canal privé visible et la classification est autorisée.</summary>
    /// <param name="userId">Utilisateur.</param>
    /// <returns>Vrai si accès.</returns>
    bool IsVisibleTo(Guid userId);
}
