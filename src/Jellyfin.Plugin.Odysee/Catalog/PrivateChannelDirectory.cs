using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.Odysee.Domain;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.Odysee.Catalog;

/// <summary>Dossiers fixes de la racine d'un canal privé (clé logique : entre dans leur Id externe, ne jamais la changer).</summary>
public enum PrivateFolder
{
    /// <summary>Abonnements (chaînes favorites, étape B).</summary>
    Subscriptions = 0,

    /// <summary>Chaînes rencontrées (étape B).</summary>
    Creators,

    /// <summary>Tendances.</summary>
    Trending,

    /// <summary>Récents.</summary>
    Recent,

    /// <summary>Résultats des recherches récentes de l'utilisateur.</summary>
    Search,

    /// <summary>Vidéos regardées sorties de leur liste d'origine (conservation, ADR-002 §3).</summary>
    Kept,
}

/// <summary>
/// Correspondance entre emplacements, canaux privés et Id Jellyfin (ADR-002 §9). Id du canal :
/// <c>GetNewItemId("Channel " + nom, typeof(Channel))</c> (<c>ChannelManager.cs</c> L604-609) ; Id d'un élément :
/// <c>GetNewItemId(externalId + nom + "16", type)</c> (L941-951), calculés par <see cref="ILibraryManager"/> pour
/// respecter <c>EnableCaseSensitiveItemIds</c>. Ne dépend pas de l'identité des éléments (le recensement de la clé
/// d'identité en dépend).
/// </summary>
public sealed class PrivateChannelDirectory
{
    private readonly UserSlotStore _slots;
    private readonly ILibraryManager _libraryManager;
    private readonly object _lock = new();
    private Guid[]? _channelIds;
    private Dictionary<Guid, int>? _slotByChannel;
    private Guid? _legacyChannelId;

    /// <summary>
    /// Initializes a new instance of the <see cref="PrivateChannelDirectory"/> class.
    /// </summary>
    /// <param name="slots">Emplacements.</param>
    /// <param name="libraryManager">Bibliothèque (formule d'Id).</param>
    public PrivateChannelDirectory(UserSlotStore slots, ILibraryManager libraryManager)
    {
        _slots = slots;
        _libraryManager = libraryManager;
    }

    /// <summary>Gets le magasin des emplacements.</summary>
    public UserSlotStore Slots => _slots;

    /// <summary>Gets l'Id du canal partagé de v0.1.0 (« Odysee »), à migrer.</summary>
    public Guid LegacyChannelId => _legacyChannelId ??= _libraryManager.GetNewItemId("Channel " + ItemIdentity.ChannelName, typeof(Channel));

    /// <summary>
    /// Gets les Id de tous les canaux privés enregistrés. Clé des emplacements illisible : Id déduits des noms de
    /// fournisseur enregistrés dans <c>slots.json</c> (échec FERMÉ : leurs éléments restent reconnus, donc interdits à
    /// tous) ; vide seulement si ni la clé ni les noms enregistrés ne sont disponibles.
    /// </summary>
    public IReadOnlyList<Guid> ChannelIds => Ensure() ? _channelIds! : Array.Empty<Guid>();

    /// <summary>
    /// Id du canal d'un emplacement.
    /// </summary>
    /// <param name="slot">Emplacement.</param>
    /// <returns>L'Id.</returns>
    public Guid ChannelId(int slot) => Ensure() ? _channelIds![slot] : Guid.Empty;

    /// <summary>
    /// Emplacement d'un canal privé.
    /// </summary>
    /// <param name="channelId">Id d'un canal.</param>
    /// <returns>L'emplacement, ou null si ce n'est pas un canal privé du plugin.</returns>
    public int? SlotOfChannel(Guid channelId)
        => channelId != Guid.Empty && Ensure() && _slotByChannel!.TryGetValue(channelId, out var slot) ? slot : null;

    /// <summary>
    /// Emplacement d'un élément : celui de son canal (ou de lui-même s'il est le canal).
    /// </summary>
    /// <param name="item">Élément.</param>
    /// <returns>L'emplacement, ou null.</returns>
    public int? SlotOfItem(BaseItem? item)
        => item is null ? null : SlotOfChannel(item.ChannelId) ?? SlotOfChannel(item.Id) ?? _slots.SlotOfPlaylist(item.Id);

    /// <summary>
    /// Id Jellyfin d'une vidéo d'un emplacement.
    /// </summary>
    /// <param name="slot">Emplacement.</param>
    /// <param name="externalId">Id externe.</param>
    /// <returns>L'Id.</returns>
    public Guid VideoId(int slot, string externalId)
        => _libraryManager.GetNewItemId(externalId + _slots.ProviderName(slot) + ItemIdentity.ChannelIdSuffix, typeof(Video));

    /// <summary>
    /// Id Jellyfin d'un dossier d'un emplacement.
    /// </summary>
    /// <param name="slot">Emplacement.</param>
    /// <param name="externalId">Id externe du dossier.</param>
    /// <returns>L'Id.</returns>
    public Guid FolderId(int slot, string externalId)
        => _libraryManager.GetNewItemId(externalId + _slots.ProviderName(slot) + ItemIdentity.ChannelIdSuffix, typeof(Folder));

    /// <summary>
    /// Indique si un élément (ou canal) d'un canal privé est interdit à un utilisateur : il appartient à un canal privé
    /// dont l'utilisateur n'est pas le propriétaire (utilisateur absent : clé API ou anonyme, toujours interdit ; clé des
    /// emplacements illisible : interdit à tous).
    /// </summary>
    /// <param name="slot">Emplacement de l'élément (null : pas un élément privé).</param>
    /// <param name="userId">Utilisateur du principal, ou null.</param>
    /// <returns>Vrai si interdit.</returns>
    public bool IsForeign(int? slot, Guid? userId)
        => slot is { } s && (userId is not { } uid || !_slots.IsAvailable || !_slots.IsOwner(s, uid));

    private bool Ensure()
    {
        if (_channelIds is not null)
        {
            return true;
        }

        lock (_lock)
        {
            // Clé illisible : ProviderName renvoie les noms enregistrés, identiques à ceux de la clé (ils en sont dérivés).
            if (_channelIds is null && (_slots.IsAvailable || _slots.HasStoredProviderNames))
            {
                var ids = Enumerable.Range(0, ItemIdentity.MaxSlots)
                    .Select(s => _libraryManager.GetNewItemId("Channel " + _slots.ProviderName(s), typeof(Channel)))
                    .ToArray();
                var bySlot = new Dictionary<Guid, int>();
                for (var s = 0; s < ids.Length; s++)
                {
                    bySlot.TryAdd(ids[s], s);
                }

                _slotByChannel = bySlot;
                _channelIds = ids;
            }

            return _channelIds is not null;
        }
    }
}
