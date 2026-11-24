using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Catalog;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.Odysee.Search;

/// <summary>Implémentation de <see cref="ISearchHost"/> sur les gestionnaires de l'hôte.</summary>
public sealed class SearchHost : ISearchHost
{
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly IFileSystem _fileSystem;
    private readonly PrivateChannelDirectory _directory;
    private readonly PrivateChannelLister _lister;
    private readonly SlotAssignment? _assignment;

    // Résolu à la demande : IChannelManager construit les IChannel, dont OdyseeChannel dépend de la recherche.
    private readonly Lazy<IProviderManager> _providerManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="SearchHost"/> class.
    /// </summary>
    /// <param name="libraryManager">Bibliothèque.</param>
    /// <param name="services">Fournisseur de services (résolution à la demande).</param>
    /// <param name="userManager">Utilisateurs.</param>
    /// <param name="fileSystem">Système de fichiers de l'hôte (service de répertoire du rafraîchissement).</param>
    /// <param name="directory">Canaux privés.</param>
    /// <param name="lister">Listage des dossiers des canaux privés.</param>
    /// <param name="assignment">Affectation des emplacements (null : aucune affectation).</param>
    public SearchHost(ILibraryManager libraryManager, IServiceProvider services, IUserManager userManager, IFileSystem fileSystem, PrivateChannelDirectory directory, PrivateChannelLister lister, SlotAssignment? assignment = null)
    {
        _assignment = assignment;
        ArgumentNullException.ThrowIfNull(services);
        _libraryManager = libraryManager;
        _userManager = userManager;
        _fileSystem = fileSystem;
        _directory = directory;
        _lister = lister;
        _providerManager = new Lazy<IProviderManager>(services.GetRequiredService<IProviderManager>, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <inheritdoc />
    public int? SlotOf(Guid userId)
        => _assignment is not null ? _assignment.SlotFor(userId) : _directory.Slots.FindSlot(userId);

    /// <inheritdoc />
    public string? ScopeOf(int slot) => _directory.Slots.Scope(slot);

    /// <inheritdoc />
    public Guid GetVideoId(int slot, string externalId) => _directory.VideoId(slot, externalId);

    /// <inheritdoc />
    public Guid GetSearchFolderId(int slot) => _lister.FolderId(slot, PrivateFolder.Search);

    /// <inheritdoc />
    public ItemPresence GetPresence(Guid itemId)
        => _libraryManager.GetItemById(itemId) is { } item ? new ItemPresence(true, item.ParentId) : new ItemPresence(false, Guid.Empty);

    /// <inheritdoc />
    public Task<IReadOnlyList<Guid>> ListSearchFolderAsync(int slot, CancellationToken cancellationToken)
        => _lister.ListFolderAsync(slot, PrivateFolder.Search, cancellationToken);

    /// <inheritdoc />
    public async Task RefreshAsync(Guid itemId, CancellationToken cancellationToken)
    {
        if (_libraryManager.GetItemById(itemId) is { } item)
        {
            await _providerManager.Value.RefreshFullItem(item, new MetadataRefreshOptions(new DirectoryService(_fileSystem)), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public bool IsVisibleTo(Guid userId)
    {
        var user = _userManager.GetUserById(userId);
        if (user is null || _directory.Slots.FindSlot(userId) is not { } slot)
        {
            return false;
        }

        var channel = _lister.ChannelManager.GetChannel(_directory.ChannelId(slot).ToString("N", CultureInfo.InvariantCulture));
        return channel is not null && channel.IsVisible(user) && channel.IsParentalAllowed(user, false);
    }
}
