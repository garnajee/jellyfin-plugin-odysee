using System;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.Catalog;

/// <summary>Présence d'un élément en base.</summary>
/// <param name="Exists">L'élément existe.</param>
/// <param name="ParentId">Parent de l'élément (vide s'il n'en a pas).</param>
public readonly record struct ItemPresence(bool Exists, Guid ParentId);

/// <summary>Activité du propriétaire sur un élément (lue, jamais écrite).</summary>
/// <param name="Resumable">Reprise en cours.</param>
/// <param name="PlayedRecently">Vu récemment.</param>
/// <param name="Favorite">Favori Jellyfin.</param>
public readonly record struct ItemActivity(bool Resumable, bool PlayedRecently, bool Favorite)
{
    /// <summary>Gets a value indicating whether l'élément doit être conservé.</summary>
    public bool Keep => Resumable || PlayedRecently || Favorite;
}

/// <summary>
/// Opérations de l'hôte nécessaires à la conservation par emplacement, toutes par les API officielles (jamais
/// d'écriture directe en base) : présence, activité du propriétaire, listage du dossier « Conservées » du canal privé.
/// </summary>
public interface IRetentionHost
{
    /// <summary>Id Jellyfin d'une vidéo d'un emplacement pour un Id externe.</summary>
    /// <param name="slot">Emplacement.</param>
    /// <param name="externalId">Id externe.</param>
    /// <returns>L'Id.</returns>
    Guid GetVideoId(int slot, string externalId);

    /// <summary>Id Jellyfin du dossier « Conservées » d'un emplacement affecté (vide sinon).</summary>
    /// <param name="slot">Emplacement.</param>
    /// <returns>L'Id.</returns>
    Guid GetKeptFolderId(int slot);

    /// <summary>Présence d'un élément en base.</summary>
    /// <param name="itemId">Id Jellyfin.</param>
    /// <returns>La présence.</returns>
    ItemPresence GetPresence(Guid itemId);

    /// <summary>Activité du propriétaire de l'emplacement sur un élément (lue, jamais écrite).</summary>
    /// <param name="itemId">Id Jellyfin.</param>
    /// <param name="ownerId">Propriétaire.</param>
    /// <param name="playedSince">Les « vu » plus anciens sont ignorés.</param>
    /// <returns>L'activité, ou null si l'élément ou l'utilisateur est absent.</returns>
    ItemActivity? GetActivity(Guid itemId, Guid ownerId, DateTimeOffset playedSince);

    /// <summary>Propriétaire d'un emplacement parmi les utilisateurs existants.</summary>
    /// <param name="slot">Emplacement.</param>
    /// <returns>L'Id, ou null.</returns>
    Guid? FindOwner(int slot);

    /// <summary>Liste le dossier « Conservées » d'un emplacement (crée les éléments manquants, purge les autres).</summary>
    /// <param name="slot">Emplacement.</param>
    /// <param name="cancellationToken">Annulation.</param>
    /// <returns>Le nombre de vidéos listées.</returns>
    Task<int> RefreshKeptAsync(int slot, CancellationToken cancellationToken);
}

/// <summary>Implémentation sur <see cref="ILibraryManager"/>, <see cref="PrivateChannelLister"/> et les données utilisateur.</summary>
public sealed class RetentionHost : IRetentionHost
{
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly IUserDataManager _userDataManager;
    private readonly PrivateChannelDirectory _directory;
    private readonly PrivateChannelLister _lister;
    private readonly ILogger<RetentionHost> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="RetentionHost"/> class.
    /// </summary>
    /// <param name="libraryManager">Bibliothèque.</param>
    /// <param name="userManager">Utilisateurs.</param>
    /// <param name="userDataManager">Données utilisateur.</param>
    /// <param name="directory">Canaux privés.</param>
    /// <param name="lister">Listage des dossiers des canaux privés.</param>
    /// <param name="logger">Journal.</param>
    public RetentionHost(
        ILibraryManager libraryManager,
        IUserManager userManager,
        IUserDataManager userDataManager,
        PrivateChannelDirectory directory,
        PrivateChannelLister lister,
        ILogger<RetentionHost> logger)
    {
        _libraryManager = libraryManager;
        _userManager = userManager;
        _userDataManager = userDataManager;
        _directory = directory;
        _lister = lister;
        _logger = logger;
    }

    /// <inheritdoc />
    public Guid GetVideoId(int slot, string externalId) => _directory.VideoId(slot, externalId);

    /// <inheritdoc />
    public Guid GetKeptFolderId(int slot) => _lister.FolderId(slot, PrivateFolder.Kept);

    /// <inheritdoc />
    public ItemPresence GetPresence(Guid itemId)
        => _libraryManager.GetItemById(itemId) is { } item ? new ItemPresence(true, item.ParentId) : new ItemPresence(false, Guid.Empty);

    /// <inheritdoc />
    public ItemActivity? GetActivity(Guid itemId, Guid ownerId, DateTimeOffset playedSince)
    {
        if (_libraryManager.GetItemById(itemId) is not { } item || _userManager.GetUserById(ownerId) is not { } user)
        {
            return null;
        }

        var data = _userDataManager.GetUserData(user, item);
        if (data is null)
        {
            return new ItemActivity(false, false, false);
        }

        var resumable = data.PlaybackPositionTicks > 0 && !data.Played;
        var played = data.Played && (data.LastPlayedDate is null || new DateTimeOffset(data.LastPlayedDate.Value, TimeSpan.Zero) >= playedSince);
        return new ItemActivity(resumable, played, data.IsFavorite);
    }

    /// <inheritdoc />
    public Guid? FindOwner(int slot) => _lister.FindOwner(slot);

    /// <inheritdoc />
    public async Task<int> RefreshKeptAsync(int slot, CancellationToken cancellationToken)
    {
        var ids = await _lister.ListFolderAsync(slot, PrivateFolder.Kept, cancellationToken).ConfigureAwait(false);
        _logger.LogDebug("Dossier Conservées de l'emplacement {Slot} rafraîchi : {Count} éléments", slot, ids.Count);
        return ids.Count;
    }
}
