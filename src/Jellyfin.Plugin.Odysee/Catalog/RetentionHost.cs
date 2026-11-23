using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.Catalog;

/// <summary>Présence d'un élément en base.</summary>
/// <param name="Exists">L'élément existe.</param>
/// <param name="ParentId">Parent de l'élément (vide s'il n'en a pas).</param>
public readonly record struct ItemPresence(bool Exists, Guid ParentId);

/// <summary>Activité des utilisateurs sur un élément (lue, jamais écrite).</summary>
/// <param name="Resumable">Au moins un utilisateur a une reprise en cours.</param>
/// <param name="PlayedRecently">Au moins un utilisateur l'a vu récemment.</param>
/// <param name="Favorite">Au moins un utilisateur l'a en favori Jellyfin.</param>
public readonly record struct ItemActivity(bool Resumable, bool PlayedRecently, bool Favorite)
{
    /// <summary>Gets a value indicating whether l'élément doit être conservé.</summary>
    public bool Keep => Resumable || PlayedRecently || Favorite;
}

/// <summary>
/// Opérations de l'hôte nécessaires à la conservation, toutes par les API officielles (jamais d'écriture directe en
/// base) : lecture de présence, activité des utilisateurs, création ou mise à jour du dossier sans parent puis
/// listage par <c>IChannelManager</c>.
/// </summary>
public interface IRetentionHost
{
    /// <summary>
    /// Id Jellyfin d'une vidéo du canal pour un Id externe (<c>GetNewItemId(externalId + "Odysee" + "16", Video)</c>).
    /// </summary>
    /// <param name="externalId">Id externe.</param>
    /// <returns>L'Id.</returns>
    Guid GetVideoId(string externalId);

    /// <summary>
    /// Présence d'un élément en base.
    /// </summary>
    /// <param name="itemId">Id Jellyfin.</param>
    /// <returns>La présence.</returns>
    ItemPresence GetPresence(Guid itemId);

    /// <summary>
    /// Activité des utilisateurs sur un élément.
    /// </summary>
    /// <param name="itemId">Id Jellyfin.</param>
    /// <param name="playedSince">Les « vu » plus anciens sont ignorés.</param>
    /// <returns>L'activité, ou null si l'élément est absent de la base.</returns>
    ItemActivity? GetActivity(Guid itemId, DateTimeOffset playedSince);

    /// <summary>
    /// Crée le dossier de conservation (sans parent) ou met à jour son <c>ExternalId</c>, puis le liste.
    /// </summary>
    /// <param name="folderId">Id Jellyfin du dossier.</param>
    /// <param name="externalId">Nouvel <c>ExternalId</c> (<c>retention:&lt;n&gt;</c>).</param>
    /// <param name="cancellationToken">Annulation.</param>
    /// <returns>Le nombre d'enfants listés.</returns>
    Task<int> RefreshFolderAsync(Guid folderId, string externalId, CancellationToken cancellationToken);
}

/// <summary>Implémentation sur <see cref="ILibraryManager"/>, <see cref="IChannelManager"/> et les données utilisateur.</summary>
public sealed class RetentionHost : IRetentionHost
{
    private readonly ILibraryManager _libraryManager;
    // Résolu à la demande : IChannelManager construit les IChannel, dont OdyseeChannel dépend
    // (indirectement) de cette classe. Une injection par constructeur crée une dépendance circulaire.
    private readonly Lazy<IChannelManager> _channelManager;
    private readonly IUserManager _userManager;
    private readonly IUserDataManager _userDataManager;
    private readonly OdyseeItemLookup _lookup;
    private readonly ILogger<RetentionHost> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="RetentionHost"/> class.
    /// </summary>
    /// <param name="libraryManager">Bibliothèque.</param>
    /// <param name="services">Fournisseur de services, pour résoudre <see cref="IChannelManager"/> à la demande.</param>
    /// <param name="userManager">Utilisateurs.</param>
    /// <param name="userDataManager">Données utilisateur.</param>
    /// <param name="lookup">Id du canal.</param>
    /// <param name="logger">Journal.</param>
    public RetentionHost(
        ILibraryManager libraryManager,
        IServiceProvider services,
        IUserManager userManager,
        IUserDataManager userDataManager,
        OdyseeItemLookup lookup,
        ILogger<RetentionHost> logger)
    {
        _libraryManager = libraryManager;
        ArgumentNullException.ThrowIfNull(services);
        _channelManager = new Lazy<IChannelManager>(services.GetRequiredService<IChannelManager>, LazyThreadSafetyMode.ExecutionAndPublication);
        _userManager = userManager;
        _userDataManager = userDataManager;
        _lookup = lookup;
        _logger = logger;
    }

    /// <inheritdoc />
    public Guid GetVideoId(string externalId)
        => _libraryManager.GetNewItemId(externalId + OdyseeConstants.ChannelName + Domain.ItemIdentity.ChannelIdSuffix, typeof(Video));

    /// <inheritdoc />
    public ItemPresence GetPresence(Guid itemId)
        => _libraryManager.GetItemById(itemId) is { } item ? new ItemPresence(true, item.ParentId) : new ItemPresence(false, Guid.Empty);

    /// <inheritdoc />
    public ItemActivity? GetActivity(Guid itemId, DateTimeOffset playedSince)
    {
        if (_libraryManager.GetItemById(itemId) is not { } item)
        {
            return null;
        }

        bool resumable = false, played = false, favorite = false;
        foreach (var user in _userManager.GetUsers())
        {
            var data = _userDataManager.GetUserData(user, item);
            if (data is null)
            {
                continue;
            }

            resumable |= data.PlaybackPositionTicks > 0 && !data.Played;
            played |= data.Played && (data.LastPlayedDate is null || new DateTimeOffset(data.LastPlayedDate.Value, TimeSpan.Zero) >= playedSince);
            favorite |= data.IsFavorite;
        }

        return new ItemActivity(resumable, played, favorite);
    }

    /// <inheritdoc />
    public async Task<int> RefreshFolderAsync(Guid folderId, string externalId, CancellationToken cancellationToken)
    {
        var channel = _channelManager.Value.GetChannel(_lookup.ChannelId.ToString("N", System.Globalization.CultureInfo.InvariantCulture));
        if (_libraryManager.GetItemById(folderId) is not Folder folder)
        {
            // Dossier sans parent (comme le dossier de recherche du prototype) : jamais purgé par la tâche de nettoyage.
            folder = new Folder
            {
                Id = folderId,
                Name = "Odysee retention",
                ChannelId = channel.Id,
                ExternalId = externalId,
                DateCreated = DateTime.UtcNow,
                DateModified = DateTime.UtcNow,
            };
            _libraryManager.CreateItem(folder, null);
        }
        else
        {
            // Nouveau suffixe de génération : change le nom du fichier de cache de 3 h de ChannelManager (§3 bis).
            folder.ExternalId = externalId;
            await folder.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, cancellationToken).ConfigureAwait(false);
        }

        var result = await _channelManager.Value.GetChannelItemsInternal(
            new InternalItemsQuery { ChannelIds = new[] { channel.Id }, ParentId = folder.Id },
            new Progress<double>(),
            cancellationToken).ConfigureAwait(false);
        _logger.LogDebug("Dossier de conservation rafraîchi : {Count} éléments", result.Items.Count(i => !i.IsFolder));
        return result.TotalRecordCount;
    }
}
