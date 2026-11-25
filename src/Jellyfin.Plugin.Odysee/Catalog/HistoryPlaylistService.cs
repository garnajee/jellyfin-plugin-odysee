using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Odysee.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Playlists;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.Catalog;

/// <summary>
/// Historique Odysee d'un utilisateur (ADR-002 §9) : playlist Jellyfin PRIVÉE « Historique Odysee » tenue par le plugin
/// par <see cref="IPlaylistManager"/> (VÉRIFIÉ spike v0.2 S6 : visible du seul propriétaire, persistante). Elle
/// référence, la plus récente d'abord, toutes les vidéos du canal privé de l'utilisateur qu'il a commencées ou vues,
/// quelle que soit leur origine (Tendances, Récents, Recherche, Conservées). Mise à jour après
/// <c>UserDataSaved</c> (anti-rebond par emplacement) et reconstruite au démarrage puis toutes les 6 h.
/// <para>
/// <c>AddItemToPlaylistAsync</c> accepte l'élément du canal d'un autre utilisateur (spike S6) : seuls des éléments du
/// canal de l'emplacement, authentiques pour sa portée, sont ajoutés.
/// </para>
/// </summary>
public sealed class HistoryPlaylistService : BackgroundService
{
    /// <summary>Nombre maximal de vidéos dans la playlist.</summary>
    public const int MaxEntries = 200;

    /// <summary>Anti-rebond après un enregistrement de données utilisateur.</summary>
    public static readonly TimeSpan Debounce = TimeSpan.FromSeconds(10);

    /// <summary>Période de reconstruction complète.</summary>
    public static readonly TimeSpan Period = TimeSpan.FromHours(6);

    private readonly IHistoryHost _host;
    private readonly PrivateChannelDirectory _directory;
    private readonly IUserDataManager _userDataManager;
    private readonly ILibraryManager? _libraryManager;
    private readonly ILogger<HistoryPlaylistService> _logger;
    private readonly TimeProvider _time;
    private readonly IOdyseeSettings? _settings;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _stopping = new();
    private readonly int[] _pending = new int[Domain.ItemIdentity.MaxSlots];
    private string? _language;

    /// <summary>
    /// Initializes a new instance of the <see cref="HistoryPlaylistService"/> class.
    /// </summary>
    /// <param name="host">Opérations de l'hôte.</param>
    /// <param name="directory">Canaux privés.</param>
    /// <param name="userDataManager">Données utilisateur (événement).</param>
    /// <param name="logger">Journal.</param>
    /// <param name="time">Horloge.</param>
    /// <param name="settings">Réglages.</param>
    /// <param name="libraryManager">Bibliothèque : une vidéo recréée (Conservées) ou rafraîchie (UserData rattachées)
    /// redéclenche la mise à jour, car la suppression d'un élément le retire des playlists.</param>
    public HistoryPlaylistService(IHistoryHost host, PrivateChannelDirectory directory, IUserDataManager userDataManager, ILogger<HistoryPlaylistService> logger, TimeProvider time, IOdyseeSettings? settings = null, ILibraryManager? libraryManager = null)
    {
        _libraryManager = libraryManager;
        _host = host;
        _directory = directory;
        _userDataManager = userDataManager;
        _logger = logger;
        _time = time;
        _settings = settings;
    }

    /// <summary>Gets la dernière mise à jour planifiée (tests).</summary>
    internal Task? LastScheduled { get; private set; }

    /// <summary>
    /// Name of the playlist in the configured language (neutral: it appears in clear on disk).
    /// </summary>
    /// <param name="language">Language (null: English).</param>
    /// <returns>The name.</returns>
    public static string PlaylistName(string? language) => Domain.PluginText.Get(language, Domain.TextKey.HistoryPlaylist);

    /// <summary>
    /// Indicates whether a name is one the plugin gave to the playlist (any language): a name chosen by the user is never
    /// replaced.
    /// </summary>
    /// <param name="name">Current name.</param>
    /// <returns>True if the plugin may rename it.</returns>
    internal static bool IsPluginName(string? name)
        => name is not null && Domain.PluginText.Languages.Any(l => string.Equals(name, PlaylistName(l), StringComparison.Ordinal));

    /// <inheritdoc />
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _userDataManager.UserDataSaved += OnUserDataSaved;
        if (_libraryManager is not null)
        {
            _libraryManager.ItemAdded += OnItemChanged;
            _libraryManager.ItemUpdated += OnItemChanged;
        }

        _language = _settings?.Language;
        ConfigurationEvents.Applied += OnConfigurationApplied;
        return base.StartAsync(cancellationToken);
    }

    /// <inheritdoc />
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _userDataManager.UserDataSaved -= OnUserDataSaved;
        if (_libraryManager is not null)
        {
            _libraryManager.ItemAdded -= OnItemChanged;
            _libraryManager.ItemUpdated -= OnItemChanged;
        }

        ConfigurationEvents.Applied -= OnConfigurationApplied;
        await _stopping.CancelAsync().ConfigureAwait(false);
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public override void Dispose()
    {
        _stopping.Dispose();
        _gate.Dispose();
        base.Dispose();
    }

    /// <summary>
    /// Planifie la mise à jour de l'historique d'un emplacement (anti-rebond).
    /// </summary>
    /// <param name="slot">Emplacement.</param>
    internal void Schedule(int slot)
    {
        if (Interlocked.Exchange(ref _pending[slot], 1) == 1)
        {
            return;
        }

        LastScheduled = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(Debounce, _time, _stopping.Token).ConfigureAwait(false);
                Interlocked.Exchange(ref _pending[slot], 0);
                await SyncAsync(slot, _stopping.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Arrêt du serveur.
            }
        });
    }

    /// <summary>
    /// Met la playlist d'un emplacement en accord avec l'activité de son propriétaire ; ne lève jamais.
    /// </summary>
    /// <param name="slot">Emplacement.</param>
    /// <param name="cancellationToken">Annulation.</param>
    /// <returns>Vrai si la playlist a été créée ou modifiée.</returns>
    public async Task<bool> SyncAsync(int slot, CancellationToken cancellationToken)
    {
        if (_settings is { Enabled: false })
        {
            return false;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_host.FindOwner(slot) is not { } owner)
            {
                return false;
            }

            var desired = _host.GetWatched(slot, owner).Take(MaxEntries).ToList();
            var known = _directory.Slots.Snapshot()[slot].PlaylistId;
            var current = known is { } id ? _host.GetPlaylistEntries(id, owner) : null;
            if (current is null)
            {
                if (desired.Count == 0)
                {
                    return false;
                }

                var created = await _host.CreatePlaylistAsync(owner, desired, PlaylistName(_settings?.Language)).ConfigureAwait(false);
                _directory.Slots.SetPlaylist(slot, created);
                _logger.LogInformation("Historique Odysee créé pour l'emplacement {Slot} : {Count} vidéos", slot, desired.Count);
                return true;
            }

            // Language change (v0.3.0): renamed in place (same playlist, same Id), only if the name is still one the plugin
            // gave; checked before the unchanged-entries shortcut.
            var renamed = false;
            var name = PlaylistName(_settings?.Language);
            if (_host.GetPlaylistName(known!.Value, owner) is { } currentName && IsPluginName(currentName)
                && !string.Equals(currentName, name, StringComparison.Ordinal))
            {
                await _host.RenamePlaylistAsync(known.Value, owner, name).ConfigureAwait(false);
                _logger.LogInformation("Odysee history of slot {Slot} renamed for the configured language", slot);
                renamed = true;
            }

            if (current.SequenceEqual(desired))
            {
                return renamed;
            }

            await _host.ReplaceEntriesAsync(known!.Value, owner, current, desired).ConfigureAwait(false);
            _logger.LogDebug("Historique Odysee de l'emplacement {Slot} mis à jour : {Count} vidéos", slot, desired.Count);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Historique Odysee non mis à jour ({ErrorType})", ex.GetType().Name);
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(2), _time, stoppingToken).ConfigureAwait(false);
            using var timer = new PeriodicTimer(Period, _time);
            do
            {
                foreach (var slot in _directory.Slots.Snapshot().Where(s => s.State == SlotState.Assigned).Select(s => s.Slot))
                {
                    await SyncAsync(slot, stoppingToken).ConfigureAwait(false);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            // Arrêt du serveur.
        }
    }

    private void OnConfigurationApplied(object? sender, EventArgs e)
    {
        try
        {
            var language = _settings?.Language;
            if (string.Equals(Interlocked.Exchange(ref _language, language), language, StringComparison.Ordinal))
            {
                return;
            }

            foreach (var slot in _directory.Slots.Snapshot().Where(s => s.State == SlotState.Assigned).Select(s => s.Slot))
            {
                Schedule(slot);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning("Odysee history: language change ignored ({ErrorType})", ex.GetType().Name);
        }
    }

    private void OnItemChanged(object? sender, ItemChangeEventArgs e)
    {
        try
        {
            if (e.Item is { IsFolder: false } item
                && _directory.SlotOfChannel(item.ChannelId) is { } slot
                && _directory.Slots.Scope(slot) is not null)
            {
                Schedule(slot);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning("Historique Odysee : événement ignoré ({ErrorType})", ex.GetType().Name);
        }
    }

    private void OnUserDataSaved(object? sender, UserDataSaveEventArgs e)
    {
        try
        {
            if (e.Item is { IsFolder: false } item
                && _directory.SlotOfChannel(item.ChannelId) is { } slot
                && _directory.Slots.IsOwner(slot, e.UserId))
            {
                Schedule(slot);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning("Historique Odysee : événement ignoré ({ErrorType})", ex.GetType().Name);
        }
    }
}

/// <summary>Opérations de l'hôte pour l'historique (API officielles seulement).</summary>
public interface IHistoryHost
{
    /// <summary>Propriétaire d'un emplacement parmi les utilisateurs existants.</summary>
    /// <param name="slot">Emplacement.</param>
    /// <returns>L'Id, ou null.</returns>
    Guid? FindOwner(int slot);

    /// <summary>Vidéos authentiques du canal de l'emplacement commencées ou vues par le propriétaire, la plus récente d'abord.</summary>
    /// <param name="slot">Emplacement.</param>
    /// <param name="owner">Propriétaire.</param>
    /// <returns>Les Id.</returns>
    IReadOnlyList<Guid> GetWatched(int slot, Guid owner);

    /// <summary>Entrées d'une playlist du propriétaire (null si elle n'existe plus ou ne lui appartient pas).</summary>
    /// <param name="playlistId">Playlist.</param>
    /// <param name="owner">Propriétaire.</param>
    /// <returns>Les Id des éléments, dans l'ordre.</returns>
    IReadOnlyList<Guid>? GetPlaylistEntries(Guid playlistId, Guid owner);

    /// <summary>Crée la playlist privée.</summary>
    /// <param name="owner">Propriétaire.</param>
    /// <param name="items">Éléments, dans l'ordre.</param>
    /// <param name="name">Name in the configured language.</param>
    /// <returns>L'Id de la playlist.</returns>
    Task<Guid> CreatePlaylistAsync(Guid owner, IReadOnlyList<Guid> items, string name);

    /// <summary>Name of a playlist of the owner (null if it no longer exists or is not theirs).</summary>
    /// <param name="playlistId">Playlist.</param>
    /// <param name="owner">Owner.</param>
    /// <returns>The name, or null.</returns>
    string? GetPlaylistName(Guid playlistId, Guid owner);

    /// <summary>Renames a playlist of the owner in place (same Id).</summary>
    /// <param name="playlistId">Playlist.</param>
    /// <param name="owner">Owner.</param>
    /// <param name="name">New name.</param>
    /// <returns>A task.</returns>
    Task RenamePlaylistAsync(Guid playlistId, Guid owner, string name);

    /// <summary>Remplace les entrées de la playlist.</summary>
    /// <param name="playlistId">Playlist.</param>
    /// <param name="owner">Propriétaire.</param>
    /// <param name="current">Entrées actuelles.</param>
    /// <param name="desired">Entrées voulues.</param>
    /// <returns>Une tâche.</returns>
    Task ReplaceEntriesAsync(Guid playlistId, Guid owner, IReadOnlyList<Guid> current, IReadOnlyList<Guid> desired);
}

/// <summary>Implémentation sur <see cref="IPlaylistManager"/>, <see cref="ILibraryManager"/> et les données utilisateur.</summary>
public sealed class HistoryHost : IHistoryHost
{
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly IUserDataManager _userDataManager;
    private readonly IPlaylistManager _playlists;
    private readonly PrivateChannelDirectory _directory;
    private readonly PrivateChannelLister _lister;
    private readonly OdyseeItemLookup _lookup;
    private readonly Security.IItemIdentityVerifier _verifier;

    /// <summary>
    /// Initializes a new instance of the <see cref="HistoryHost"/> class.
    /// </summary>
    /// <param name="libraryManager">Bibliothèque.</param>
    /// <param name="userManager">Utilisateurs.</param>
    /// <param name="userDataManager">Données utilisateur.</param>
    /// <param name="playlists">Playlists.</param>
    /// <param name="directory">Canaux privés.</param>
    /// <param name="lister">Propriétaires des emplacements.</param>
    /// <param name="lookup">Portée des éléments.</param>
    /// <param name="verifier">Authenticité des éléments.</param>
    public HistoryHost(
        ILibraryManager libraryManager,
        IUserManager userManager,
        IUserDataManager userDataManager,
        IPlaylistManager playlists,
        PrivateChannelDirectory directory,
        PrivateChannelLister lister,
        OdyseeItemLookup lookup,
        Security.IItemIdentityVerifier verifier)
    {
        _libraryManager = libraryManager;
        _userManager = userManager;
        _userDataManager = userDataManager;
        _playlists = playlists;
        _directory = directory;
        _lister = lister;
        _lookup = lookup;
        _verifier = verifier;
    }

    /// <inheritdoc />
    public Guid? FindOwner(int slot) => _lister.FindOwner(slot);

    /// <inheritdoc />
    public IReadOnlyList<Guid> GetWatched(int slot, Guid owner)
    {
        if (_userManager.GetUserById(owner) is not { } user || _directory.Slots.Scope(slot) is not { } scope)
        {
            return Array.Empty<Guid>();
        }

        var channelId = _directory.ChannelId(slot);
        var watched = new List<(Guid Id, DateTime When)>();
        foreach (var item in _libraryManager.GetItemList(new InternalItemsQuery
        {
            ChannelIds = new[] { channelId },
            IncludeItemTypes = new[] { BaseItemKind.Video },
            Recursive = true,
        }))
        {
            if (item.IsFolder || item.ChannelId != channelId
                || !item.ProviderIds.TryGetValue(Domain.ItemIdentity.ProviderKey, out var claimId)
                || !_verifier.IsAuthentic(item.ExternalId, claimId, scope))
            {
                continue;
            }

            var data = _userDataManager.GetUserData(user, item);
            if (data is not null && (data.PlaybackPositionTicks > 0 || data.Played))
            {
                watched.Add((item.Id, data.LastPlayedDate ?? DateTime.MinValue));
            }
        }

        return watched.OrderByDescending(w => w.When).ThenBy(w => w.Id).Select(w => w.Id).ToList();
    }

    /// <inheritdoc />
    public IReadOnlyList<Guid>? GetPlaylistEntries(Guid playlistId, Guid owner)
        => _libraryManager.GetItemById(playlistId) is Playlist playlist && playlist.OwnerUserId == owner
            ? playlist.LinkedChildren.Where(c => c.ItemId is not null).Select(c => c.ItemId!.Value).ToList()
            : null;

    /// <inheritdoc />
    public async Task<Guid> CreatePlaylistAsync(Guid owner, IReadOnlyList<Guid> items, string name)
    {
        var result = await _playlists.CreatePlaylist(new PlaylistCreationRequest
        {
            Name = name,
            ItemIdList = OwnItems(owner, items),
            MediaType = MediaType.Video,
            UserId = owner,
            Users = Array.Empty<PlaylistUserPermissions>(),
            Public = false,
        }).ConfigureAwait(false);
        return Guid.Parse(result.Id, CultureInfo.InvariantCulture);
    }

    /// <inheritdoc />
    public string? GetPlaylistName(Guid playlistId, Guid owner)
        => _libraryManager.GetItemById(playlistId) is Playlist playlist && playlist.OwnerUserId == owner ? playlist.Name : null;

    /// <inheritdoc />
    /// <remarks>
    /// <c>IPlaylistManager.UpdatePlaylist</c> with only <c>Name</c> set (<c>IPlaylistManager.cs</c> L34,
    /// <c>PlaylistManager.cs</c> L604-638, v12.4): entries, shares and visibility unchanged.
    /// </remarks>
    public Task RenamePlaylistAsync(Guid playlistId, Guid owner, string name)
        => _playlists.UpdatePlaylist(new PlaylistUpdateRequest { Id = playlistId, UserId = owner, Name = name });

    /// <inheritdoc />
    public async Task ReplaceEntriesAsync(Guid playlistId, Guid owner, IReadOnlyList<Guid> current, IReadOnlyList<Guid> desired)
    {
        var id = playlistId.ToString("N", CultureInfo.InvariantCulture);
        if (current.Count > 0)
        {
            await _playlists.RemoveItemFromPlaylistAsync(id, current.Select(c => c.ToString("N", CultureInfo.InvariantCulture)).ToList()).ConfigureAwait(false);
        }

        var own = OwnItems(owner, desired);
        if (own.Count > 0)
        {
            await _playlists.AddItemToPlaylistAsync(playlistId, own, null, owner).ConfigureAwait(false);
        }
    }

    // Défense en profondeur : seuls les éléments du canal privé du propriétaire (spike S6).
    private List<Guid> OwnItems(Guid owner, IReadOnlyList<Guid> items)
        => items.Where(id => _lookup.GetOdyseeItem(id) is { } item && !_directory.IsForeign(_directory.SlotOfItem(item), owner)).ToList();
}
