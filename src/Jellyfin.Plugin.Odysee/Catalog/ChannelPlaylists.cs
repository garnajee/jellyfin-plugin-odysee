using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Security;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.Catalog;

/// <summary>
/// Channel found by a channel-only search (<c>ody-chan:</c>), to be shown as a playlist.
/// </summary>
/// <param name="ClaimId">Channel claim_id.</param>
/// <param name="Name">Cleaned display name.</param>
/// <param name="FolderExternalId">External Id of the channel folder (<see cref="CreatorFolders.CreatorFolderId"/>).</param>
public readonly record struct ChannelPlaylistRequest(string ClaimId, string Name, string FolderExternalId);

/// <summary>State of a channel playlist in the host.</summary>
public enum ChannelPlaylistState
{
    /// <summary>Deleted (or another owner).</summary>
    Missing = 0,

    /// <summary>Only Odysee videos of the slot (or empty): still the plugin's.</summary>
    Owned,

    /// <summary>The user added something else: it is now the user's playlist, never deleted by the plugin.</summary>
    Changed,
}

/// <summary>
/// Channel playlist created by the plugin (persisted so that a restart never leaves it behind).
/// </summary>
public sealed class ChannelPlaylist
{
    /// <summary>Gets or sets the playlist Id.</summary>
    public Guid PlaylistId { get; set; }

    /// <summary>Gets or sets the slot.</summary>
    public int Slot { get; set; }

    /// <summary>Gets or sets the owner.</summary>
    public Guid Owner { get; set; }

    /// <summary>Gets or sets the channel claim_id.</summary>
    public string ClaimId { get; set; } = string.Empty;

    /// <summary>Gets or sets the external Id of the channel folder.</summary>
    public string FolderExternalId { get; set; } = string.Empty;

    /// <summary>Gets or sets the external Id of "Found channels".</summary>
    public string FoundFolderExternalId { get; set; } = string.Empty;

    /// <summary>Gets or sets the last use (creation, search, opening).</summary>
    public DateTimeOffset LastUsed { get; set; }

    /// <summary>Gets or sets a value indicating whether the channel's videos were added.</summary>
    public bool Filled { get; set; }

    /// <summary>Copy.</summary>
    /// <returns>The copy.</returns>
    public ChannelPlaylist Clone() => (ChannelPlaylist)MemberwiseClone();
}

/// <summary>Host operations of the channel playlists, all through official APIs.</summary>
public interface IChannelPlaylistHost
{
    /// <summary>
    /// Creates an empty PRIVATE playlist in an opaque folder (v0.4.3, <see cref="OpaquePlaylist"/>): its Id cannot be
    /// computed from the channel name.
    /// </summary>
    /// <param name="owner">Owner.</param>
    /// <param name="slot">Slot of the owner.</param>
    /// <param name="claimId">Channel claim_id (part of the opaque folder name).</param>
    /// <param name="name">Displayed name.</param>
    /// <returns>The playlist Id.</returns>
    Task<Guid> CreateAsync(Guid owner, int slot, string claimId, string name);

    /// <summary>State of a playlist.</summary>
    /// <param name="playlistId">Playlist.</param>
    /// <param name="owner">Expected owner.</param>
    /// <param name="slot">Slot of its videos.</param>
    /// <returns>The state.</returns>
    ChannelPlaylistState GetState(Guid playlistId, Guid owner, int slot);

    /// <summary>Deletes a playlist (with its own folder).</summary>
    /// <param name="playlistId">Playlist.</param>
    /// <returns>True if deleted.</returns>
    bool Delete(Guid playlistId);

    /// <summary>Lists the videos of the channel (creates them in the private channel; one Odysee call at most).</summary>
    /// <param name="slot">Slot.</param>
    /// <param name="foundFolderExternalId">External Id of "Found channels".</param>
    /// <param name="folderExternalId">External Id of the channel folder.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The video Ids.</returns>
    Task<IReadOnlyList<Guid>> ListChannelVideosAsync(int slot, string foundFolderExternalId, string folderExternalId, CancellationToken cancellationToken);

    /// <summary>Adds videos of the slot's channel to a playlist (any other item is ignored).</summary>
    /// <param name="playlistId">Playlist.</param>
    /// <param name="owner">Owner.</param>
    /// <param name="slot">Slot.</param>
    /// <param name="items">Video Ids.</param>
    /// <returns>A task.</returns>
    Task AddAsync(Guid playlistId, Guid owner, int slot, IReadOnlyList<Guid> items);
}

/// <summary>Channel thumbnail of the channel playlists (v0.4.2), through the host's image API.</summary>
public interface IChannelPlaylistImages
{
    /// <summary>
    /// Sets the channel's thumbnail as the playlist's primary image when it has none. Never calls the Odysee API: the
    /// thumbnail URL must be known from the channel search (no URL known: no image).
    /// </summary>
    /// <param name="playlistId">Playlist.</param>
    /// <param name="claimId">Channel claim_id.</param>
    /// <param name="cancellationToken">Cancellation (bounds the image download only).</param>
    /// <returns>True if an image was set now.</returns>
    Task<bool> EnsureImageAsync(Guid playlistId, string claimId, CancellationToken cancellationToken);
}

/// <summary>
/// Channel playlists (v0.4.1, spike <c>docs/phase3/v041-spike-results.md</c>): each channel found by a channel-only
/// search (<c>ody-chan:</c>) becomes a PRIVATE Jellyfin playlist of the searching user, named after the channel, which
/// the global search returns (Jellyfin Web 12.4 shows playlists, never channel folders) and which lists the channel's
/// latest videos when opened. Created EMPTY at search time (no Odysee call); filled on the first opening by its owner
/// (<c>ChannelPlaylistFillFilter</c>, one Odysee call, the same as opening the channel folder). A heart on it is
/// copied onto the channel folder (<see cref="CreatorFavoritesWatcher"/>), so it feeds "Subscriptions" and outlives the
/// playlist. A playlist the user changed (an item that is not an Odysee video of the slot) is handed over to the user, never
/// deleted. Deleted 1 h after its last use, when the slot changes owner, and after a restart (only those created
/// before it). Since v0.4.2 each playlist gets the channel's thumbnail before the search answers
/// (<see cref="IChannelPlaylistImages"/>): one resizer request per channel at most, no Odysee API call.
/// </summary>
public sealed class ChannelPlaylists : IDisposable
{
    /// <summary>Maximum number of channel playlists per slot (least recently used deleted first).</summary>
    public const int MaxPerSlot = 30;

    /// <summary>Thumbnails downloaded at the same time for one search.</summary>
    public const int MaxParallelImages = 4;

    /// <summary>Lifetime after the last use (same as a search folder, <c>SearchFolderStore.FolderLifetime</c>).</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(1);

    /// <summary>
    /// Time allowed for the thumbnails of one search: well under the search wait (12 s,
    /// <c>OdyseeSearchProvider.DefaultWait</c>), since a playlist without its image is still published.
    /// </summary>
    public static readonly TimeSpan ImageBudget = TimeSpan.FromSeconds(4);

    private readonly UserSlotStore _slots;
    private readonly Lazy<IChannelPlaylistHost> _host;
    private readonly Lazy<IChannelPlaylistImages?> _images;
    private readonly ILogger<ChannelPlaylists> _logger;
    private readonly TimeProvider _time;
    private readonly string? _path;
    private readonly object _lock = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HashSet<Guid> _previousRun = new();
    private Dictionary<Guid, ChannelPlaylist>? _byId;

    /// <summary>
    /// Initializes a new instance of the <see cref="ChannelPlaylists"/> class.
    /// </summary>
    /// <param name="slots">Slots.</param>
    /// <param name="services">Services (the host, which uses <c>IPlaylistManager</c>, is resolved on demand).</param>
    /// <param name="applicationPaths">Application paths (state file under <c>DataPath/odysee</c>).</param>
    /// <param name="logger">Logger.</param>
    /// <param name="time">Clock.</param>
    [ActivatorUtilitiesConstructor]
    public ChannelPlaylists(UserSlotStore slots, IServiceProvider services, IApplicationPaths applicationPaths, ILogger<ChannelPlaylists> logger, TimeProvider time)
        : this(
            slots,
            new Lazy<IChannelPlaylistHost>(() => services.GetRequiredService<IChannelPlaylistHost>(), LazyThreadSafetyMode.ExecutionAndPublication),
            Path.Combine((applicationPaths ?? throw new ArgumentNullException(nameof(applicationPaths))).DataPath, "odysee", "channel-playlists.json"),
            logger,
            time,
            new Lazy<IChannelPlaylistImages?>(() => services.GetService<IChannelPlaylistImages>(), LazyThreadSafetyMode.ExecutionAndPublication))
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ChannelPlaylists"/> class (tests).
    /// </summary>
    /// <param name="slots">Slots.</param>
    /// <param name="host">Host.</param>
    /// <param name="path">State file (null: memory only).</param>
    /// <param name="logger">Logger.</param>
    /// <param name="time">Clock.</param>
    /// <param name="images">Channel thumbnails (null: none).</param>
    internal ChannelPlaylists(UserSlotStore slots, Lazy<IChannelPlaylistHost> host, string? path, ILogger<ChannelPlaylists> logger, TimeProvider time, Lazy<IChannelPlaylistImages?>? images = null)
    {
        _slots = slots;
        _host = host;
        _images = images ?? new Lazy<IChannelPlaylistImages?>(() => null);
        _path = path;
        _logger = logger;
        _time = time;
    }

    /// <inheritdoc />
    public void Dispose() => _gate.Dispose();

    /// <summary>Gets the time allowed for the thumbnails of one search (<see cref="ImageBudget"/>; shorter in tests).</summary>
    internal TimeSpan ImageTimeout { get; init; } = ImageBudget;

    /// <summary>Gets the number of tracked playlists.</summary>
    public int Count
    {
        get
        {
            lock (_lock)
            {
                return Table().Count;
            }
        }
    }

    /// <summary>
    /// Finds a tracked channel playlist.
    /// </summary>
    /// <param name="playlistId">Playlist.</param>
    /// <returns>A copy, or null.</returns>
    public ChannelPlaylist? Find(Guid playlistId)
    {
        lock (_lock)
        {
            return Table().TryGetValue(playlistId, out var entry) ? entry.Clone() : null;
        }
    }

    /// <summary>
    /// Finds the channel playlist of a channel folder in a slot.
    /// </summary>
    /// <param name="slot">Slot.</param>
    /// <param name="folderExternalId">External Id of the channel folder.</param>
    /// <returns>A copy, or null.</returns>
    public ChannelPlaylist? FindByFolder(int slot, string folderExternalId)
    {
        lock (_lock)
        {
            return Table().Values.FirstOrDefault(p => p.Slot == slot && string.Equals(p.FolderExternalId, folderExternalId, StringComparison.Ordinal))?.Clone();
        }
    }

    /// <summary>
    /// Indicates whether a playlist still has to be filled (fast check for the request filter).
    /// </summary>
    /// <param name="playlistId">Playlist.</param>
    /// <returns>True if tracked and not filled.</returns>
    public bool NeedsFill(Guid playlistId)
    {
        lock (_lock)
        {
            return _byId is { } table && table.TryGetValue(playlistId, out var entry) && !entry.Filled;
        }
    }

    /// <summary>
    /// Returns the playlists of the channels found by a search, creating the missing ones (empty, private, no Odysee
    /// call), in the order of the channels.
    /// </summary>
    /// <param name="slot">Slot.</param>
    /// <param name="owner">Owner (the searching user).</param>
    /// <param name="foundFolderExternalId">External Id of "Found channels".</param>
    /// <param name="channels">Channels found.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The playlist Ids.</returns>
    public async Task<IReadOnlyList<Guid>> EnsureAsync(int slot, Guid owner, string foundFolderExternalId, IReadOnlyList<ChannelPlaylistRequest> channels, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(channels);
        if (channels.Count == 0 || !_slots.IsOwner(slot, owner))
        {
            return Array.Empty<Guid>();
        }

        var ids = new List<Guid>(channels.Count);
        var thumbnails = new List<(Guid PlaylistId, string ClaimId)>(channels.Count);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = _time.GetUtcNow();
            foreach (var channel in channels)
            {
                try
                {
                    var id = await EnsureOneAsync(slot, owner, foundFolderExternalId, channel, now).ConfigureAwait(false);
                    ids.Add(id);
                    thumbnails.Add((id, channel.ClaimId));
                }
                catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
                {
                    // One channel left out, never the whole result list.
                    _logger.LogWarning("Creating a channel playlist failed ({Type})", ex.GetType().Name);
                }
            }

            List<ChannelPlaylist> surplus;
            lock (_lock)
            {
                surplus = Table().Values.Where(p => p.Slot == slot && !ids.Contains(p.PlaylistId))
                    .OrderByDescending(p => p.LastUsed)
                    .Skip(Math.Max(0, MaxPerSlot - ids.Count))
                    .Select(p => p.Clone())
                    .ToList();
            }

            foreach (var old in surplus)
            {
                Remove(old);
            }

            await SaveAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        // Outside the gate (network): a playlist deleted meanwhile is simply skipped by the host.
        await PlaceImagesAsync(thumbnails, cancellationToken).ConfigureAwait(false);
        return ids;
    }

    /// <summary>
    /// Gives each playlist the channel's thumbnail before the search answers (the web client reads the image tag from
    /// the search result, never later), in parallel and within <see cref="ImageBudget"/>. A failure or a timeout only
    /// leaves that playlist without an image.
    /// </summary>
    /// <param name="thumbnails">Playlists and their channel.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>A task.</returns>
    private async Task PlaceImagesAsync(List<(Guid PlaylistId, string ClaimId)> thumbnails, CancellationToken cancellationToken)
    {
        if (thumbnails.Count == 0 || _images.Value is not { } images)
        {
            return;
        }

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(ImageTimeout);
        using var throttle = new SemaphoreSlim(MaxParallelImages, MaxParallelImages);
        var placed = await Task.WhenAll(thumbnails.Select(async t =>
        {
            var entered = false;
            try
            {
                await throttle.WaitAsync(budget.Token).ConfigureAwait(false);
                entered = true;
                return await images.EnsureImageAsync(t.PlaylistId, t.ClaimId, budget.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (ex is not OperationCanceledException)
                {
                    _logger.LogDebug("Channel playlist image not set ({Type})", ex.GetType().Name);
                }

                return false;
            }
            finally
            {
                if (entered)
                {
                    throttle.Release();
                }
            }
        })).ConfigureAwait(false);
        _logger.LogDebug("Channel playlist images set: {Placed} of {Count}", placed.Count(p => p), thumbnails.Count);
    }

    private async Task<Guid> EnsureOneAsync(int slot, Guid owner, string foundFolderExternalId, ChannelPlaylistRequest channel, DateTimeOffset now)
    {
        ChannelPlaylist? existing;
        lock (_lock)
        {
            existing = Table().Values.FirstOrDefault(p => p.Slot == slot && p.Owner == owner
                && string.Equals(p.FolderExternalId, channel.FolderExternalId, StringComparison.Ordinal));
        }

        if (existing is not null && !IsFromPreviousRun(existing.PlaylistId) && _host.Value.GetState(existing.PlaylistId, owner, slot) == ChannelPlaylistState.Owned)
        {
            lock (_lock)
            {
                existing.LastUsed = now;
            }

            return existing.PlaylistId;
        }

        if (existing is not null)
        {
            Remove(existing.Clone());
        }

        var id = await _host.Value.CreateAsync(owner, slot, channel.ClaimId, channel.Name).ConfigureAwait(false);
        lock (_lock)
        {
            Table()[id] = new ChannelPlaylist
            {
                PlaylistId = id,
                Slot = slot,
                Owner = owner,
                ClaimId = channel.ClaimId,
                FolderExternalId = channel.FolderExternalId,
                FoundFolderExternalId = foundFolderExternalId,
                LastUsed = now,
            };
        }

        _slots.TrackChannelPlaylist(id, slot);
        return id;
    }

    /// <summary>
    /// Fills a channel playlist with the channel's latest videos, once, on behalf of its owner only.
    /// </summary>
    /// <param name="playlistId">Playlist.</param>
    /// <param name="requester">User of the request.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>True if filled now.</returns>
    public async Task<bool> FillAsync(Guid playlistId, Guid requester, CancellationToken cancellationToken)
    {
        var entry = Find(playlistId);
        if (entry is null || entry.Filled || entry.Owner != requester || !_slots.IsOwner(entry.Slot, requester))
        {
            return false;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Find(playlistId) is not { Filled: false } current || _host.Value.GetState(playlistId, current.Owner, current.Slot) != ChannelPlaylistState.Owned)
            {
                return false;
            }

            var videos = await _host.Value.ListChannelVideosAsync(current.Slot, current.FoundFolderExternalId, current.FolderExternalId, cancellationToken).ConfigureAwait(false);
            await _host.Value.AddAsync(playlistId, current.Owner, current.Slot, videos).ConfigureAwait(false);
            lock (_lock)
            {
                if (Table().TryGetValue(playlistId, out var stored))
                {
                    stored.Filled = true;
                    stored.LastUsed = _time.GetUtcNow();
                }
            }

            await SaveAsync(cancellationToken).ConfigureAwait(false);
            _logger.LogDebug("Channel playlist of slot {Slot} filled: {Count} videos", current.Slot, videos.Count);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Marks a playlist as used (opened): it lives 1 h more.
    /// </summary>
    /// <param name="playlistId">Playlist.</param>
    public void Touch(Guid playlistId)
    {
        lock (_lock)
        {
            if (_byId is { } table && table.TryGetValue(playlistId, out var entry))
            {
                entry.LastUsed = _time.GetUtcNow();
            }
        }
    }

    /// <summary>
    /// Deletes the expired playlists (1 h after their last use), those of a slot that changed owner, and those created
    /// before the last startup (their searches, memory-only, are gone; never those created since).
    /// </summary>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The number of playlists forgotten.</returns>
    public async Task<int> SweepAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = _time.GetUtcNow();
            List<ChannelPlaylist> expired;
            lock (_lock)
            {
                expired = Table().Values
                    .Where(p => _previousRun.Contains(p.PlaylistId) || now - p.LastUsed >= Lifetime || !_slots.IsOwner(p.Slot, p.Owner))
                    .Select(p => p.Clone())
                    .ToList();
            }

            foreach (var entry in expired)
            {
                Remove(entry);
            }

            if (expired.Count > 0)
            {
                await SaveAsync(cancellationToken).ConfigureAwait(false);
                _logger.LogDebug("Channel playlists removed: {Count}", expired.Count);
            }

            return expired.Count;
        }
        finally
        {
            _gate.Release();
        }
    }

    private bool IsFromPreviousRun(Guid playlistId)
    {
        lock (_lock)
        {
            return _previousRun.Contains(playlistId);
        }
    }

    private void Remove(ChannelPlaylist entry)
    {
        try
        {
            if (_host.Value.GetState(entry.PlaylistId, entry.Owner, entry.Slot) == ChannelPlaylistState.Owned)
            {
                _host.Value.Delete(entry.PlaylistId);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning("Deleting a channel playlist failed ({Type})", ex.GetType().Name);
        }

        Forget(entry.PlaylistId);
    }

    private void Forget(Guid playlistId)
    {
        lock (_lock)
        {
            Table().Remove(playlistId);
            _previousRun.Remove(playlistId);
        }

        _slots.ForgetChannelPlaylist(playlistId);
    }

    private Dictionary<Guid, ChannelPlaylist> Table()
    {
        if (_byId is not null)
        {
            return _byId;
        }

        _byId = new Dictionary<Guid, ChannelPlaylist>();
        try
        {
            if (_path is not null && File.Exists(_path))
            {
                foreach (var entry in JsonSerializer.Deserialize<List<ChannelPlaylist>>(File.ReadAllBytes(_path)) ?? new List<ChannelPlaylist>())
                {
                    if (entry.PlaylistId != Guid.Empty && entry.Slot >= 0 && entry.Slot < Domain.ItemIdentity.MaxSlots)
                    {
                        _byId[entry.PlaylistId] = entry;
                        _previousRun.Add(entry.PlaylistId);
                        _slots.TrackChannelPlaylist(entry.PlaylistId, entry.Slot);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Channel playlists state unreadable ({Type}): started empty", ex.GetType().Name);
        }

        return _byId;
    }

    private async Task SaveAsync(CancellationToken cancellationToken)
    {
        if (_path is null)
        {
            return;
        }

        byte[] content;
        lock (_lock)
        {
            content = JsonSerializer.SerializeToUtf8Bytes(Table().Values.Select(p => p.Clone()).ToList());
        }

        try
        {
            AtomicFile.EnsurePrivateDirectory(Path.GetDirectoryName(_path)!);
            await AtomicFile.WriteAsync(_path, content, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Channel playlists state not saved ({Type})", ex.GetType().Name);
        }
    }
}
