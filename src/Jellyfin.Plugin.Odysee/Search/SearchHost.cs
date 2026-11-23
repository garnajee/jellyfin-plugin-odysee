using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Odysee.Catalog;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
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
    private readonly OdyseeItemLookup _lookup;
    // Résolus à la demande : IChannelManager construit les IChannel, dont OdyseeChannel dépend de la recherche.
    private readonly Lazy<IChannelManager> _channelManager;
    private readonly Lazy<IProviderManager> _providerManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="SearchHost"/> class.
    /// </summary>
    /// <param name="libraryManager">Bibliothèque.</param>
    /// <param name="services">Fournisseur de services (résolution à la demande).</param>
    /// <param name="userManager">Utilisateurs.</param>
    /// <param name="fileSystem">Système de fichiers de l'hôte (service de répertoire du rafraîchissement).</param>
    /// <param name="lookup">Id du canal.</param>
    public SearchHost(ILibraryManager libraryManager, IServiceProvider services, IUserManager userManager, IFileSystem fileSystem, OdyseeItemLookup lookup)
    {
        ArgumentNullException.ThrowIfNull(services);
        _libraryManager = libraryManager;
        _userManager = userManager;
        _fileSystem = fileSystem;
        _lookup = lookup;
        _channelManager = new Lazy<IChannelManager>(services.GetRequiredService<IChannelManager>, LazyThreadSafetyMode.ExecutionAndPublication);
        _providerManager = new Lazy<IProviderManager>(services.GetRequiredService<IProviderManager>, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <inheritdoc />
    public Guid GetVideoId(string externalId)
        => _libraryManager.GetNewItemId(externalId + OdyseeConstants.ChannelName + Domain.ItemIdentity.ChannelIdSuffix, typeof(Video));

    /// <inheritdoc />
    public ItemPresence GetPresence(Guid itemId)
        => _libraryManager.GetItemById(itemId) is { } item ? new ItemPresence(true, item.ParentId) : new ItemPresence(false, Guid.Empty);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Guid>> ListFolderAsync(string externalId, CancellationToken cancellationToken)
    {
        var channel = _channelManager.Value.GetChannel(_lookup.ChannelId.ToString("N", System.Globalization.CultureInfo.InvariantCulture));
        var folderId = _libraryManager.GetNewItemId("odysee-" + externalId, typeof(Folder));
        if (_libraryManager.GetItemById(folderId) is not Folder folder)
        {
            // Dossier sans parent : jamais listé dans le canal ni purgé par les deadIds de la racine. Nom neutre : le
            // terme n'est jamais écrit en base.
            folder = new Folder
            {
                Id = folderId,
                Name = "Odysee search",
                ChannelId = channel.Id,
                ExternalId = externalId,
                DateCreated = DateTime.UtcNow,
                DateModified = DateTime.UtcNow,
            };
            _libraryManager.CreateItem(folder, null);
        }

        var result = await _channelManager.Value.GetChannelItemsInternal(
            new InternalItemsQuery { ChannelIds = new[] { channel.Id }, ParentId = folder.Id },
            new Progress<double>(),
            cancellationToken).ConfigureAwait(false);
        return result.Items.Where(i => !i.IsFolder).Select(i => i.Id).ToArray();
    }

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
        var channel = _channelManager.Value.GetChannel(_lookup.ChannelId.ToString("N", System.Globalization.CultureInfo.InvariantCulture));
        return user is not null && channel is not null && channel.IsVisible(user) && channel.IsParentalAllowed(user, false);
    }

    /// <inheritdoc />
    public IReadOnlyList<SearchFolderRef> ListSearchFolders()
        => _libraryManager.GetItemList(new InternalItemsQuery { ChannelIds = new[] { _lookup.ChannelId }, IncludeItemTypes = new[] { BaseItemKind.Folder } })
            .Where(i => i.ExternalId is { } e && e.StartsWith(Domain.ItemIdentity.SearchFolderPrefix, StringComparison.Ordinal))
            .Select(i => new SearchFolderRef(i.Id, i.ExternalId))
            .ToList();

    /// <inheritdoc />
    public void DeleteFolder(Guid folderId)
    {
        if (_libraryManager.GetItemById(folderId) is { } folder)
        {
            _libraryManager.DeleteItem(folder, new DeleteOptions { DeleteFileLocation = false });
        }
    }
}
