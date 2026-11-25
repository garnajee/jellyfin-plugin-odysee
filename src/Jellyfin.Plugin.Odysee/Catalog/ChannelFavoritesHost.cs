using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.Catalog;

/// <summary>
/// <see cref="IChannelFavoritesHost"/> sur les gestionnaires de l'hôte : le cœur est lu par
/// <c>IUserDataManager.GetUserData(User, BaseItem)</c> (Jellyfin.Controller 12.4.0) sur le dossier de la chaîne, dont
/// l'Id Jellyfin est celui calculé par <see cref="PrivateChannelDirectory.FolderId"/>.
/// </summary>
public sealed class ChannelFavoritesHost : IChannelFavoritesHost
{
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly IUserDataManager _userDataManager;
    private readonly PrivateChannelDirectory _directory;

    /// <summary>
    /// Initializes a new instance of the <see cref="ChannelFavoritesHost"/> class.
    /// </summary>
    /// <param name="libraryManager">Bibliothèque.</param>
    /// <param name="userManager">Utilisateurs.</param>
    /// <param name="userDataManager">Données utilisateur (cœur).</param>
    /// <param name="directory">Canaux privés.</param>
    public ChannelFavoritesHost(ILibraryManager libraryManager, IUserManager userManager, IUserDataManager userDataManager, PrivateChannelDirectory directory)
    {
        _libraryManager = libraryManager;
        _userManager = userManager;
        _userDataManager = userDataManager;
        _directory = directory;
    }

    /// <inheritdoc />
    public Guid? OwnerOf(int slot)
        => _userManager.GetUsers().Select(u => u.Id).Where(id => _directory.Slots.IsOwner(slot, id)).Cast<Guid?>().FirstOrDefault();

    /// <inheritdoc />
    public bool? IsFavorite(int slot, Guid owner, string folderExternalId)
    {
        if (!_directory.Slots.IsOwner(slot, owner) || _userManager.GetUserById(owner) is not { } user)
        {
            return null;
        }

        var item = _libraryManager.GetItemById(_directory.FolderId(slot, folderExternalId));
        if (item is not Folder folder || _directory.SlotOfChannel(folder.ChannelId) != slot
            || !string.Equals(folder.ExternalId, folderExternalId, StringComparison.Ordinal))
        {
            return null;
        }

        return _userDataManager.GetUserData(user, folder)?.IsFavorite ?? false;
    }
}

/// <summary>
/// Suit les cœurs posés sur les dossiers de chaînes (<c>IUserDataManager.UserDataSaved</c>) : reflet dans le registre
/// et nouvelle époque de cache de l'emplacement, pour que « Abonnements » soit relu au prochain affichage (sinon le
/// cache de listage de 3 h de l'hôte le figerait).
/// </summary>
public sealed class CreatorFavoritesWatcher : IHostedService
{
    private readonly IUserDataManager _userDataManager;
    private readonly PrivateChannelDirectory _directory;
    private readonly CreatorFolders _creators;
    private readonly ILogger<CreatorFavoritesWatcher> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="CreatorFavoritesWatcher"/> class.
    /// </summary>
    /// <param name="userDataManager">Données utilisateur.</param>
    /// <param name="directory">Canaux privés.</param>
    /// <param name="creators">Dossiers de chaînes.</param>
    /// <param name="logger">Journal.</param>
    public CreatorFavoritesWatcher(IUserDataManager userDataManager, PrivateChannelDirectory directory, CreatorFolders creators, ILogger<CreatorFavoritesWatcher> logger)
    {
        _userDataManager = userDataManager;
        _directory = directory;
        _creators = creators;
        _logger = logger;
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _userDataManager.UserDataSaved += OnUserDataSaved;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _userDataManager.UserDataSaved -= OnUserDataSaved;
        return Task.CompletedTask;
    }

    /// <summary>
    /// Traite un enregistrement de données utilisateur.
    /// </summary>
    /// <param name="userId">Utilisateur.</param>
    /// <param name="item">Élément.</param>
    /// <param name="favorite">Cœur enregistré.</param>
    /// <returns>Vrai si le reflet a changé.</returns>
    internal bool Handle(Guid userId, BaseItem? item, bool favorite)
    {
        if (item is not { IsFolder: true } folder
            || !folder.ProviderIds.TryGetValue(OdyseeConstants.ChannelProviderKey, out var channelClaimId)
            || _directory.SlotOfChannel(folder.ChannelId) is not { } slot
            || !_directory.Slots.IsOwner(slot, userId)
            || _directory.Slots.Scope(slot) is not { } scope
            || !_creators.OnFavoriteSaved(slot, scope, channelClaimId, folder.ExternalId, folder.Name, favorite))
        {
            return false;
        }

        _directory.Slots.BumpCacheEpoch(slot);
        _ = Task.Run(() => _creators.FlushAsync(slot, CancellationToken.None));
        _logger.LogDebug("Canal Odysee privé {Slot} : favori d'une chaîne modifié, « Abonnements » à relire", slot);
        return true;
    }

    private void OnUserDataSaved(object? sender, UserDataSaveEventArgs e)
    {
        try
        {
            Handle(e.UserId, e.Item, e.UserData?.IsFavorite ?? false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning("Suivi des favoris de chaînes en échec ({ErrorType})", ex.GetType().Name);
        }
    }
}
