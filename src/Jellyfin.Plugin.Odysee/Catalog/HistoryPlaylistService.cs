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
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.Catalog;

/// <summary>
/// Odysee history of a user (ADR-002 §9): PRIVATE Jellyfin playlist "Odysee history" maintained by the plugin
/// through <see cref="IPlaylistManager"/> (VERIFIED spike v0.2 S6: visible only to the owner, persistent). It
/// references, most recent first, all the videos of the user's private channel that they started or watched,
/// whatever their origin (Trending, Recent, Search, Kept). Updated after
/// <c>UserDataSaved</c> (debounced per slot), after <see cref="HistoryResyncSignal"/> (a video recreated under "Kept":
/// right away, then once more after <see cref="LateResync"/>) and rebuilt at startup then every 6 h.
/// <para>
/// <c>AddItemToPlaylistAsync</c> accepts the item of another user's channel (spike S6): only items of the slot's
/// channel, authentic for its scope, are added.
/// </para>
/// </summary>
public sealed class HistoryPlaylistService : BackgroundService
{
    /// <summary>Maximum number of videos in the playlist.</summary>
    public const int MaxEntries = 200;

    /// <summary>Debounce after a user data save.</summary>
    public static readonly TimeSpan Debounce = TimeSpan.FromSeconds(10);

    /// <summary>Period of the full rebuild.</summary>
    public static readonly TimeSpan Period = TimeSpan.FromHours(6);

    /// <summary>
    /// Second resynchronization after a <see cref="HistoryResyncSignal"/>: the user data of a recreated video (same Id)
    /// is reattached by the metadata refresh the host queues after creating it (<c>ChannelManager.cs</c> L1187-1190,
    /// <c>MetadataService.SaveItemAsync</c> L312-318, v12.4), which may complete after the first, debounced pass.
    /// </summary>
    public static readonly TimeSpan LateResync = TimeSpan.FromMinutes(2);

    private readonly IHistoryHost _host;
    private readonly PrivateChannelDirectory _directory;
    private readonly IUserDataManager _userDataManager;
    private readonly HistoryResyncSignal? _resync;
    private readonly ILogger<HistoryPlaylistService> _logger;
    private readonly TimeProvider _time;
    private readonly IOdyseeSettings? _settings;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _stopping = new();
    private readonly int[] _pending = new int[Domain.ItemIdentity.MaxSlots];
    private readonly int[] _latePending = new int[Domain.ItemIdentity.MaxSlots];
    private string? _language;

    /// <summary>
    /// Initializes a new instance of the <see cref="HistoryPlaylistService"/> class.
    /// </summary>
    /// <param name="host">Host operations.</param>
    /// <param name="directory">Private channels.</param>
    /// <param name="userDataManager">User data (event).</param>
    /// <param name="logger">Logger.</param>
    /// <param name="time">Clock.</param>
    /// <param name="settings">Settings.</param>
    /// <param name="resync">Resynchronization requests: a video recreated under "Kept" triggers the update again, because
    /// deleting an item removes it from playlists (the host raises no library event for channel items).</param>
    public HistoryPlaylistService(IHistoryHost host, PrivateChannelDirectory directory, IUserDataManager userDataManager, ILogger<HistoryPlaylistService> logger, TimeProvider time, IOdyseeSettings? settings = null, HistoryResyncSignal? resync = null)
    {
        _resync = resync;
        _host = host;
        _directory = directory;
        _userDataManager = userDataManager;
        _logger = logger;
        _time = time;
        _settings = settings;
    }

    /// <summary>Gets the last scheduled update (tests).</summary>
    internal Task? LastScheduled { get; private set; }

    /// <summary>Gets the last scheduled late resynchronization (tests).</summary>
    internal Task? LastLateScheduled { get; private set; }

    /// <summary>
    /// Name of the playlist in the configured language (neutral: it appears in clear on disk).
    /// </summary>
    /// <param name="language">Language (null: English).</param>
    /// <returns>The name.</returns>
    public static string PlaylistName(string? language) => Domain.PluginText.Get(language, Domain.TextKey.HistoryPlaylist);

    /// <summary>
    /// Indicates whether a name is one the plugin gave to the playlist (any language), or its opaque folder name (v0.4.3:
    /// a playlist whose displayed name was not set, or was saved back by the host): a name chosen by the user is never
    /// replaced.
    /// </summary>
    /// <param name="name">Current name.</param>
    /// <returns>True if the plugin may rename it.</returns>
    internal static bool IsPluginName(string? name)
        => name is not null && (Domain.PluginText.Languages.Any(l => string.Equals(name, PlaylistName(l), StringComparison.Ordinal))
            || Domain.ItemIdentity.IsOpaquePlaylistFolderName(name));

    /// <inheritdoc />
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _userDataManager.UserDataSaved += OnUserDataSaved;
        if (_resync is not null)
        {
            _resync.Requested += OnResyncRequested;
        }

        _language = _settings?.Language;
        ConfigurationEvents.Applied += OnConfigurationApplied;
        return base.StartAsync(cancellationToken);
    }

    /// <inheritdoc />
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _userDataManager.UserDataSaved -= OnUserDataSaved;
        if (_resync is not null)
        {
            _resync.Requested -= OnResyncRequested;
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
    /// Schedules the history update of a slot (debounced).
    /// </summary>
    /// <param name="slot">Slot.</param>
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
                // Server shutdown.
            }
        });
    }

    /// <summary>
    /// Resynchronizes a slot after its stored videos changed: debounced pass now, then a single later pass
    /// (<see cref="LateResync"/>) once the host has reattached the user data of recreated videos.
    /// </summary>
    /// <param name="slot">Slot.</param>
    internal void RequestResync(int slot)
    {
        if (slot < 0 || slot >= _pending.Length || _directory.Slots.Scope(slot) is null)
        {
            return;
        }

        _logger.LogDebug("Odysee history of slot {Slot}: resynchronization requested", slot);
        Schedule(slot);
        if (Interlocked.Exchange(ref _latePending[slot], 1) == 1)
        {
            return;
        }

        LastLateScheduled = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(LateResync, _time, _stopping.Token).ConfigureAwait(false);
                Interlocked.Exchange(ref _latePending[slot], 0);
                Schedule(slot);
            }
            catch (OperationCanceledException)
            {
                // Server shutdown.
            }
        });
    }

    /// <summary>
    /// Brings the playlist of a slot in line with the activity of its owner; never throws.
    /// </summary>
    /// <param name="slot">Slot.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>True if the playlist was created or modified.</returns>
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
            _logger.LogDebug("Odysee history of slot {Slot}: {Count} watched videos", slot, desired.Count);
            var known = _directory.Slots.Snapshot()[slot].PlaylistId;
            var current = known is { } id ? _host.GetPlaylistEntries(id, owner) : null;
            if (current is null)
            {
                if (desired.Count == 0)
                {
                    return false;
                }

                var created = await _host.CreatePlaylistAsync(slot, owner, desired, PlaylistName(_settings?.Language)).ConfigureAwait(false);
                _directory.Slots.SetPlaylist(slot, created);
                _logger.LogInformation("Odysee history created for slot {Slot}: {Count} videos", slot, desired.Count);
                return true;
            }

            // v0.4.3: a history created before lives in a folder named "Odysee history[N]", its Id computable from that
            // name. It is recreated in an opaque folder from the user data (the same entries the sync would write),
            // under its current name if the user renamed it, then the old one is deleted (only after the creation
            // succeeded: nothing is lost on failure).
            if (_host.IsLegacyPlaylist(known!.Value))
            {
                var legacyName = _host.GetPlaylistName(known.Value, owner);
                var keptName = legacyName is null || IsPluginName(legacyName) ? PlaylistName(_settings?.Language) : legacyName;
                Guid? replacement = desired.Count == 0 ? null : await _host.CreatePlaylistAsync(slot, owner, desired, keptName).ConfigureAwait(false);
                _directory.Slots.SetPlaylist(slot, replacement);
                _host.DeletePlaylist(known.Value);
                if (replacement is null)
                {
                    _logger.LogInformation("Odysee history of slot {Slot}: legacy playlist deleted, no watched video to recreate", slot);
                }
                else
                {
                    _logger.LogInformation("Odysee history of slot {Slot} moved to an opaque folder: {Count} videos", slot, desired.Count);
                }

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
            _logger.LogDebug("Odysee history of slot {Slot} updated: {Count} videos", slot, desired.Count);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Odysee history not updated ({ErrorType})", ex.GetType().Name);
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
            // Server shutdown.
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

    private void OnResyncRequested(object? sender, HistoryResyncEventArgs e)
    {
        try
        {
            RequestResync(e.Slot);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning("Odysee history: resynchronization request ignored ({ErrorType})", ex.GetType().Name);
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
            _logger.LogWarning("Odysee history: event ignored ({ErrorType})", ex.GetType().Name);
        }
    }
}

/// <summary>Host operations for the history (official APIs only).</summary>
public interface IHistoryHost
{
    /// <summary>Owner of a slot among the existing users.</summary>
    /// <param name="slot">Slot.</param>
    /// <returns>The Id, or null.</returns>
    Guid? FindOwner(int slot);

    /// <summary>Authentic videos of the slot's channel started or watched by the owner, most recent first.</summary>
    /// <param name="slot">Slot.</param>
    /// <param name="owner">Owner.</param>
    /// <returns>The Ids.</returns>
    IReadOnlyList<Guid> GetWatched(int slot, Guid owner);

    /// <summary>Entries of a playlist of the owner (null if it no longer exists or is not theirs).</summary>
    /// <param name="playlistId">Playlist.</param>
    /// <param name="owner">Owner.</param>
    /// <returns>The Ids of the items, in order.</returns>
    IReadOnlyList<Guid>? GetPlaylistEntries(Guid playlistId, Guid owner);

    /// <summary>
    /// Creates the private playlist in an opaque folder (v0.4.3, <see cref="OpaquePlaylist"/>): its Id cannot be computed
    /// from "Odysee history".
    /// </summary>
    /// <param name="slot">Slot of the owner.</param>
    /// <param name="owner">Owner.</param>
    /// <param name="items">Items, in order.</param>
    /// <param name="name">Displayed name.</param>
    /// <returns>The Id of the playlist.</returns>
    Task<Guid> CreatePlaylistAsync(int slot, Guid owner, IReadOnlyList<Guid> items, string name);

    /// <summary>Indicates whether a playlist lives in a folder named before v0.4.3 (Id computable from its name).</summary>
    /// <param name="playlistId">Playlist.</param>
    /// <returns>True for a legacy folder name.</returns>
    bool IsLegacyPlaylist(Guid playlistId);

    /// <summary>Deletes a playlist of the plugin (with its own folder only).</summary>
    /// <param name="playlistId">Playlist.</param>
    /// <returns>True if deleted.</returns>
    bool DeletePlaylist(Guid playlistId);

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

    /// <summary>Replaces the entries of the playlist.</summary>
    /// <param name="playlistId">Playlist.</param>
    /// <param name="owner">Owner.</param>
    /// <param name="current">Current entries.</param>
    /// <param name="desired">Desired entries.</param>
    /// <returns>A task.</returns>
    Task ReplaceEntriesAsync(Guid playlistId, Guid owner, IReadOnlyList<Guid> current, IReadOnlyList<Guid> desired);
}

/// <summary>Implementation on <see cref="IPlaylistManager"/>, <see cref="ILibraryManager"/> and user data.</summary>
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
    private readonly IItemIdentityProvider _identity;
    private readonly IPrivateChannelMaintenanceHost _maintenance;

    /// <summary>
    /// Initializes a new instance of the <see cref="HistoryHost"/> class.
    /// </summary>
    /// <param name="libraryManager">Library.</param>
    /// <param name="userManager">Users.</param>
    /// <param name="userDataManager">User data.</param>
    /// <param name="playlists">Playlists.</param>
    /// <param name="directory">Private channels.</param>
    /// <param name="lister">Slot owners.</param>
    /// <param name="lookup">Item scope.</param>
    /// <param name="verifier">Item authenticity.</param>
    /// <param name="identity">Opaque playlist folder names.</param>
    /// <param name="maintenance">Playlist deletion (own folder only).</param>
    public HistoryHost(
        ILibraryManager libraryManager,
        IUserManager userManager,
        IUserDataManager userDataManager,
        IPlaylistManager playlists,
        PrivateChannelDirectory directory,
        PrivateChannelLister lister,
        OdyseeItemLookup lookup,
        Security.IItemIdentityVerifier verifier,
        IItemIdentityProvider identity,
        IPrivateChannelMaintenanceHost maintenance)
    {
        _identity = identity;
        _maintenance = maintenance;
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
        var candidates = _libraryManager.GetItemList(new InternalItemsQuery
        {
            ChannelIds = new[] { channelId },
            IncludeItemTypes = new[] { BaseItemKind.Video },
            Recursive = true,
        }).Where(item => !item.IsFolder && item.ChannelId == channelId
            && item.ProviderIds.TryGetValue(Domain.ItemIdentity.ProviderKey, out var claimId)
            && _verifier.IsAuthentic(item.ExternalId, claimId, scope)).ToList();

        // GetUserDataBatch, not GetUserData: GetUserData reads only the rows held by the item object
        // (UserDataManager.cs L369-375, v12.4), which are missing on a video the host recreated (same Id) until another
        // user data save; the batch reads its cache, then the database (L197-259), where the host reattached them (O2).
        var data = candidates.Count == 0 ? new Dictionary<Guid, UserItemData>() : _userDataManager.GetUserDataBatch(candidates, user);
        var watched = new List<(Guid Id, DateTime When)>();
        foreach (var item in candidates)
        {
            if (data.TryGetValue(item.Id, out var userData) && (userData.PlaybackPositionTicks > 0 || userData.Played))
            {
                watched.Add((item.Id, userData.LastPlayedDate ?? DateTime.MinValue));
            }
        }

        return watched.OrderByDescending(w => w.When).ThenBy(w => w.Id).Select(w => w.Id).ToList();
    }

    /// <inheritdoc />
    /// <remarks>
    /// Read like <c>GET /Playlists/{id}/Items</c> does (<c>IPlaylistManager.GetPlaylistForUser</c>, a database query,
    /// <c>PlaylistsController.cs</c> L525-541, v12.4), not through the cached object of <c>GetItemById</c>: deleting a
    /// video removes its link from the database but not from that cached object, so a video recreated with the same Id
    /// (Kept) looked still present and was never added back (container validation, O2).
    /// </remarks>
    public IReadOnlyList<Guid>? GetPlaylistEntries(Guid playlistId, Guid owner)
    {
        var playlist = _playlists.GetPlaylistForUser(playlistId, owner) as Playlist
            ?? _libraryManager.GetItemById(playlistId) as Playlist;
        return playlist is not null && playlist.OwnerUserId == owner ? LinkedIds(playlist) : null;
    }

    /// <inheritdoc />
    /// <remarks>Fails closed (no playlist) when the slot has no scope or the identity key is unavailable: never a
    /// readable folder name.</remarks>
    public Task<Guid> CreatePlaylistAsync(int slot, Guid owner, IReadOnlyList<Guid> items, string name)
    {
        var scope = _directory.Slots.Scope(slot) ?? throw new InvalidOperationException("Slot without scope.");
        var folder = _identity.GetPlaylistFolderName(scope, Domain.ItemIdentity.HistoryPlaylistKey);
        return OpaquePlaylist.CreateAsync(_playlists, _libraryManager, folder, name, owner, OwnItems(owner, items), _maintenance.DeletePlaylist);
    }

    /// <inheritdoc />
    public bool IsLegacyPlaylist(Guid playlistId)
        => _libraryManager.GetItemById(playlistId) is Playlist playlist && OpaquePlaylist.IsLegacyPath(playlist.Path);

    /// <inheritdoc />
    public bool DeletePlaylist(Guid playlistId) => _maintenance.DeletePlaylist(playlistId);

    /// <inheritdoc />
    public string? GetPlaylistName(Guid playlistId, Guid owner)
        => _libraryManager.GetItemById(playlistId) is Playlist playlist && playlist.OwnerUserId == owner ? playlist.Name : null;

    /// <inheritdoc />
    /// <remarks>
    /// On the cached object (<see cref="OpaquePlaylist.RenameAsync"/>): entries, shares and visibility unchanged, and no
    /// later metadata refresh saves the former name back.
    /// </remarks>
    public Task RenamePlaylistAsync(Guid playlistId, Guid owner, string name)
        => OpaquePlaylist.RenameAsync(_libraryManager, playlistId, owner, name);

    /// <inheritdoc />
    public async Task ReplaceEntriesAsync(Guid playlistId, Guid owner, IReadOnlyList<Guid> current, IReadOnlyList<Guid> desired)
    {
        var id = playlistId.ToString("N", CultureInfo.InvariantCulture);

        // RemoveItemFromPlaylistAsync edits the cached object of GetItemById (PlaylistManager.cs L276-293, v12.4), which may
        // still hold links the database no longer has (see GetPlaylistEntries): they are removed too, never duplicated.
        var cached = _libraryManager.GetItemById(playlistId) is Playlist playlist && playlist.OwnerUserId == owner
            ? LinkedIds(playlist)
            : new List<Guid>();
        var removals = current.Concat(cached).Distinct().ToList();
        if (removals.Count > 0)
        {
            await _playlists.RemoveItemFromPlaylistAsync(id, removals.Select(c => c.ToString("N", CultureInfo.InvariantCulture)).ToList()).ConfigureAwait(false);
        }

        var own = OwnItems(owner, desired);
        if (own.Count > 0)
        {
            await _playlists.AddItemToPlaylistAsync(playlistId, own, null, owner).ConfigureAwait(false);
        }
    }

    private static List<Guid> LinkedIds(Playlist playlist)
        => playlist.LinkedChildren.Where(c => c.ItemId is not null).Select(c => c.ItemId!.Value).ToList();

    // Defense in depth: only items of the owner's private channel (spike S6).
    private List<Guid> OwnItems(Guid owner, IReadOnlyList<Guid> items)
        => items.Where(id => _lookup.GetOdyseeItem(id) is { } item && !_directory.IsForeign(_directory.SlotOfItem(item), owner)).ToList();
}
