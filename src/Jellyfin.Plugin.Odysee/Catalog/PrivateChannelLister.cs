using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Channels;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.Odysee.Catalog;

/// <summary>
/// Liste un dossier fixe d'un canal privé en tâche de fond, par l'API officielle (<c>IChannelManager</c>), sans
/// utilisateur (la garde du canal l'accepte : tâches de l'hôte). L'époque de cache de l'emplacement est incrémentée
/// avant le listage : le cache de 3 h de <c>ChannelManager</c> (L805-850) ne masque jamais le rafraîchissement.
/// Jamais appelé depuis <c>IChannel.GetChannelItems</c> (verrou global des canaux, ADR-002).
/// </summary>
public sealed class PrivateChannelLister
{
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly PrivateChannelDirectory _directory;
    private readonly IItemIdentityProvider _identity;

    // Résolu à la demande : IChannelManager construit les IChannel, qui dépendent (indirectement) de cette classe.
    private readonly Lazy<IChannelManager> _channelManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="PrivateChannelLister"/> class.
    /// </summary>
    /// <param name="libraryManager">Bibliothèque.</param>
    /// <param name="userManager">Utilisateurs.</param>
    /// <param name="services">Fournisseur de services (gestionnaire de canaux résolu à la demande).</param>
    /// <param name="directory">Canaux privés.</param>
    /// <param name="identity">Identité.</param>
    public PrivateChannelLister(ILibraryManager libraryManager, IUserManager userManager, IServiceProvider services, PrivateChannelDirectory directory, IItemIdentityProvider identity)
    {
        ArgumentNullException.ThrowIfNull(services);
        _libraryManager = libraryManager;
        _userManager = userManager;
        _directory = directory;
        _identity = identity;
        _channelManager = new Lazy<IChannelManager>(services.GetRequiredService<IChannelManager>, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>Gets le gestionnaire de canaux (résolu à la demande).</summary>
    public IChannelManager ChannelManager => _channelManager.Value;

    /// <summary>
    /// Id Jellyfin d'un dossier fixe d'un emplacement affecté.
    /// </summary>
    /// <param name="slot">Emplacement.</param>
    /// <param name="folder">Dossier.</param>
    /// <returns>L'Id, ou <see cref="Guid.Empty"/> si l'emplacement n'est pas affecté.</returns>
    public Guid FolderId(int slot, PrivateFolder folder)
        => _directory.Slots.Scope(slot) is { } scope
            ? _directory.FolderId(slot, _identity.GetSlotFolderExternalId(scope, OdyseeChannel.FolderKey(folder)))
            : Guid.Empty;

    /// <summary>
    /// Propriétaire d'un emplacement parmi les utilisateurs existants.
    /// </summary>
    /// <param name="slot">Emplacement.</param>
    /// <returns>L'Id, ou null.</returns>
    public Guid? FindOwner(int slot)
        => _userManager.GetUsers().Select(u => u.Id).Where(id => _directory.Slots.IsOwner(slot, id)).Cast<Guid?>().FirstOrDefault();

    /// <summary>
    /// Crée les entités des canaux (sans utilisateur : tous les fournisseurs), comme le premier <c>/Channels</c>.
    /// </summary>
    /// <returns>Une tâche.</returns>
    public Task EnsureChannelEntitiesAsync()
        => ChannelManager.GetChannelsInternalAsync(new ChannelQuery());

    /// <summary>
    /// Liste un dossier fixe d'un emplacement affecté (crée la racine au besoin).
    /// </summary>
    /// <param name="slot">Emplacement.</param>
    /// <param name="folder">Dossier.</param>
    /// <param name="cancellationToken">Annulation.</param>
    /// <returns>Les Id des vidéos du dossier.</returns>
    public async Task<IReadOnlyList<Guid>> ListFolderAsync(int slot, PrivateFolder folder, CancellationToken cancellationToken)
    {
        var folderId = FolderId(slot, folder);
        if (folderId == Guid.Empty)
        {
            throw new InvalidOperationException("Emplacement non affecté.");
        }

        var channelId = _directory.ChannelId(slot);
        if (ChannelManager.GetChannel(channelId.ToString("N", CultureInfo.InvariantCulture)) is null)
        {
            await EnsureChannelEntitiesAsync().ConfigureAwait(false);
        }

        var channel = ChannelManager.GetChannel(channelId.ToString("N", CultureInfo.InvariantCulture))
            ?? throw new InvalidOperationException("Canal Odysee privé introuvable.");

        _directory.Slots.BumpCacheEpoch(slot);
        if (_libraryManager.GetItemById(folderId) is not Folder)
        {
            // Racine pas encore listée : elle crée les dossiers fixes de la génération courante.
            await ChannelManager.GetChannelItemsInternal(
                new InternalItemsQuery { ChannelIds = new[] { channel.Id } },
                new Progress<double>(),
                cancellationToken).ConfigureAwait(false);
        }

        if (_libraryManager.GetItemById(folderId) is not Folder target)
        {
            throw new InvalidOperationException("Dossier Odysee introuvable après le listage de la racine.");
        }

        var result = await ChannelManager.GetChannelItemsInternal(
            new InternalItemsQuery { ChannelIds = new[] { channel.Id }, ParentId = target.Id },
            new Progress<double>(),
            cancellationToken).ConfigureAwait(false);
        return result.Items.Where(i => !i.IsFolder).Select(i => i.Id).ToArray();
    }
}
