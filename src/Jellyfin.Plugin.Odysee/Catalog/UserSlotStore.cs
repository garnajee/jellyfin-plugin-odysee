using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using Jellyfin.Plugin.Odysee.Configuration;
using Jellyfin.Plugin.Odysee.Diagnostics;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Security;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.Catalog;

/// <summary>State of a private channel slot.</summary>
public enum SlotState
{
    /// <summary>Free: can be assigned.</summary>
    Free = 0,

    /// <summary>Assigned to a user.</summary>
    Assigned,

    /// <summary>Released, awaiting the purge of its database rows: never reassigned before the purge.</summary>
    Purging,
}

/// <summary>Snapshot of a slot (no plain user Id).</summary>
/// <param name="Slot">Slot.</param>
/// <param name="State">State.</param>
/// <param name="Generation">Assignment generation (0: never assigned).</param>
/// <param name="PlaylistId">"Odysee history" playlist of the owner, if created.</param>
public sealed record SlotInfo(int Slot, SlotState State, int Generation, Guid? PlaylistId);

/// <summary>Result of a sweep for departed owners.</summary>
/// <param name="Released">Released slots.</param>
/// <param name="Withheld">Releases held back (suspected mass departure), 0 otherwise.</param>
public sealed record SlotSweep(IReadOnlyList<int> Released, int Withheld);

/// <summary>Release of a slot (it now awaits its purge).</summary>
/// <param name="slot">Released slot.</param>
public sealed class SlotReleasedEventArgs(int slot) : EventArgs
{
    /// <summary>Gets the released slot.</summary>
    public int Slot { get; } = slot;
}

/// <summary>Assignment of a slot.</summary>
/// <param name="slot">Assigned slot.</param>
public sealed class SlotAssignedEventArgs(int slot) : EventArgs
{
    /// <summary>Gets the assigned slot.</summary>
    public int Slot { get; } = slot;
}

/// <summary>
/// Persistent store of the private channel slots (ADR-002 §9): <c>DataPath/odysee/slots.json</c> with mode 0600,
/// atomic write. Owners are HMAC fingerprints there (<c>slots</c> key of the key store), never
/// plain Ids. Each assignment randomly draws a new generation for the slot, which enters all external Ids
/// (<see cref="ItemIdentity.SlotScope"/>): a new occupant inherits no row from the former one, even if the purge
/// failed. A released slot goes through the <see cref="SlotState.Purging"/> state and is only reassigned after the purge.
/// </summary>
public sealed class UserSlotStore : IPrivateChannelStatus
{
    /// <summary>Name of the slots key (provider names and fingerprints).</summary>
    public const string KeyName = "slots";

    private const string FileName = "slots.json";

    private const int MaxHistory = 16;

    private readonly IPluginKeyStore _keys;
    private readonly string _directory;
    private readonly string _path;
    private readonly Func<int> _capacity;
    private readonly ILogger<UserSlotStore> _logger;
    private readonly Func<Guid, bool> _isDisabled;
    private readonly object _lock = new();
    private readonly ConcurrentDictionary<Guid, string> _fingerprints = new();
    private readonly ConcurrentDictionary<Guid, int> _channelPlaylists = new();
    private readonly long[] _epochs = new long[ItemIdentity.MaxSlots];
    private Entry[]? _slots;
    private byte[]? _key;
    private string[]? _names;
    private List<string>? _storedNames;
    private bool _keyChecked;

    /// <summary>
    /// Initializes a new instance of the <see cref="UserSlotStore"/> class.
    /// </summary>
    /// <param name="keys">Key store.</param>
    /// <param name="paths">Server paths.</param>
    /// <param name="configuration">Configuration (capacity).</param>
    /// <param name="logger">Logger.</param>
    /// <param name="disabled">Users for whom the plugin is disabled (v0.3.0).</param>
    public UserSlotStore(IPluginKeyStore keys, IApplicationPaths paths, IPluginConfigurationAccessor configuration, ILogger<UserSlotStore> logger, DisabledUsers disabled)
        : this(
            keys,
            Path.Combine((paths ?? throw new ArgumentNullException(nameof(paths))).DataPath, "odysee"),
            () => configuration.Current.UserChannelSlots,
            logger,
            (disabled ?? throw new ArgumentNullException(nameof(disabled))).Contains)
    {
    }

    internal UserSlotStore(IPluginKeyStore keys, string directory, Func<int> capacity, ILogger<UserSlotStore> logger, Func<Guid, bool>? isDisabled = null)
    {
        _isDisabled = isDisabled ?? (_ => false);
        _keys = keys;
        _directory = directory;
        _path = Path.Combine(directory, FileName);
        _capacity = capacity;
        _logger = logger;

        // Initial cache epoch drawn from the clock: an epoch already seen before a restart (3 h cache file still
        // fresh) is never reused.
        var start = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Array.Fill(_epochs, start);
    }

    /// <summary>Raised when a slot has just been assigned (outside the lock).</summary>
    public event EventHandler<SlotAssignedEventArgs>? SlotAssigned;

    /// <summary>Raised when a slot has just been released by an explicit action (user disabled, deleted, or admin release),
    /// outside the lock: the maintenance purges it without waiting for its period.</summary>
    public event EventHandler<SlotReleasedEventArgs>? SlotReleased;

    /// <summary>Gets a value indicating whether the slots key is loaded.</summary>
    public bool IsAvailable => EnsureKey() is not null;

    /// <summary>
    /// Gets a value indicating whether the provider names recorded in the store are complete (fallback when the
    /// key is unreadable: the channels and their items stay recognized, forbidden to everyone).
    /// </summary>
    public bool HasStoredProviderNames
    {
        get
        {
            lock (_lock)
            {
                Slots();
                return _storedNames is { Count: ItemIdentity.MaxSlots };
            }
        }
    }

    /// <summary>Gets the current capacity (assignable slots), bounded to [2, 32].</summary>
    public int Capacity => Math.Clamp(_capacity(), ConfigurationValidator.MinUserChannelSlots, ItemIdentity.MaxSlots);

    /// <summary>
    /// Provider name of a slot. Key unavailable: fixed fallback name, never "Odysee" (the channel is then
    /// disabled for everyone).
    /// </summary>
    /// <param name="slot">Slot.</param>
    /// <returns>The name.</returns>
    public string ProviderName(int slot)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(slot);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(slot, ItemIdentity.MaxSlots);
        if (_names is { } names)
        {
            return names[slot];
        }

        lock (_lock)
        {
            if (_names is null && EnsureKey() is { } key)
            {
                _names = Enumerable.Range(0, ItemIdentity.MaxSlots).Select(s => ItemIdentity.ComputeProviderName(key, s)).ToArray();
                Slots();
                if (_storedNames is null || !_storedNames.SequenceEqual(_names, StringComparer.Ordinal))
                {
                    Save();
                }
            }

            if (_names is null)
            {
                // Unreadable key: recorded names (never a fallback name as long as they exist: a channel without a
                // provider is deleted by the host task after the library scan).
                Slots();
                if (_storedNames is { Count: ItemIdentity.MaxSlots } stored)
                {
                    return stored[slot];
                }
            }

            return _names?[slot] ?? "odysee-unavailable-" + slot.ToString("D2", CultureInfo.InvariantCulture);
        }
    }

    /// <summary>
    /// Slot of a user, without assignment.
    /// </summary>
    /// <param name="userId">User.</param>
    /// <returns>The slot, or null.</returns>
    /// <remarks>
    /// A user for whom the plugin is disabled (v0.3.0) has no usable slot: null here, so <see cref="IsOwner"/>, every
    /// access filter, the search and the channel visibility refuse them like a stranger (404 identical to an unknown Id).
    /// </remarks>
    public int? FindSlot(Guid userId) => _isDisabled(userId) ? null : FindAssignedSlot(userId);

    /// <summary>
    /// Indicates whether the plugin is disabled for a user (v0.3.0).
    /// </summary>
    /// <param name="userId">User.</param>
    /// <returns>True if disabled.</returns>
    public bool IsDisabled(Guid userId) => _isDisabled(userId);

    /// <summary>
    /// Slot assigned to a user, even if the plugin is disabled for them (release and administration only, never access).
    /// </summary>
    /// <param name="userId">User.</param>
    /// <returns>The slot, or null.</returns>
    public int? FindAssignedSlot(Guid userId)
    {
        if (userId == Guid.Empty || Fingerprint(userId) is not { } fingerprint)
        {
            return null;
        }

        lock (_lock)
        {
            var slots = Slots();
            for (var i = 0; i < slots.Length; i++)
            {
                if (slots[i].State == SlotState.Assigned && FixedEquals(slots[i].Owner, fingerprint))
                {
                    return i;
                }
            }

            return null;
        }
    }

    /// <summary>
    /// Slot of a user; assigns the first free slot (under the capacity) if they have none.
    /// </summary>
    /// <param name="userId">Existing user.</param>
    /// <returns>The slot, or null (pool full, key unavailable, store not saved).</returns>
    public int? GetOrAssign(Guid userId) => GetOrAssign(userId, null);

    /// <summary>
    /// Slot of a user; if they have none, assigns the first free slot (under the capacity) accepted
    /// by <paramref name="allowed"/>. Fail closed (security review v0.2, M1): generation drawn at random at each
    /// assignment; a slot whose channel still contains rows (<see cref="LeftoverProbe"/>) goes back to purge
    /// instead of being assigned; store not saved: assignment cancelled (otherwise, after a restart, the next
    /// user would receive the same scope and inherit the rows).
    /// </summary>
    /// <param name="userId">Existing user.</param>
    /// <param name="allowed">Acceptable slots (channel policy of the user), null: all.</param>
    /// <returns>The slot, or null.</returns>
    public int? GetOrAssign(Guid userId, Func<int, bool>? allowed)
    {
        if (_isDisabled(userId))
        {
            // Plugin disabled for this user (v0.3.0): never a slot.
            return null;
        }

        if (FindSlot(userId) is { } existing)
        {
            return existing;
        }

        if (userId == Guid.Empty || Fingerprint(userId) is not { } fingerprint)
        {
            return null;
        }

        for (var attempt = 0; attempt < ItemIdentity.MaxSlots; attempt++)
        {
            int candidate;
            lock (_lock)
            {
                if (OwnedLocked(fingerprint) is { } owned)
                {
                    return owned;
                }

                candidate = FreeLocked(allowed);
                if (candidate < 0)
                {
                    return null;
                }
            }

            // Probe outside the lock (database query): rows of a previous occupant (missed purge, restored store)
            // send the slot back to purge. Probe failed (database not ready): no assignment, retry on the
            // next request.
            bool leftovers;
            try
            {
                leftovers = LeftoverProbe?.Invoke(candidate) ?? false;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogWarning("Private Odysee channel: check of the rows of slot {Slot} failed ({ErrorType}); no assignment", candidate, ex.GetType().Name);
                return null;
            }

            lock (_lock)
            {
                if (OwnedLocked(fingerprint) is { } owned)
                {
                    return owned;
                }

                var entry = Slots()[candidate];
                if (entry.State != SlotState.Free)
                {
                    continue;
                }

                if (leftovers)
                {
                    _logger.LogWarning("Private Odysee channel: free slot {Slot} still contains rows; purge before any assignment", candidate);
                    MarkPurgingLocked(candidate);
                    continue;
                }

                var previous = (entry.State, entry.Owner, entry.Generation, entry.Playlist, History: entry.History.ToList());
                if (entry.Generation > 0)
                {
                    RememberGeneration(entry, entry.Generation);
                }

                entry.State = SlotState.Assigned;
                entry.Owner = fingerprint;
                entry.Generation = NewGeneration(entry);
                entry.Playlist = null;
                Interlocked.Increment(ref _epochs[candidate]);
                if (!Save())
                {
                    entry.State = previous.State;
                    entry.Owner = previous.Owner;
                    entry.Generation = previous.Generation;
                    entry.Playlist = previous.Playlist;
                    entry.History = previous.History;
                    _logger.LogError("Private Odysee channel: assignment of slot {Slot} cancelled (store not saved)", candidate);
                    return null;
                }
            }

            _logger.LogInformation("Private Odysee channel: slot {Slot} assigned", candidate);
            SlotAssigned?.Invoke(this, new SlotAssignedEventArgs(candidate));
            return candidate;
        }

        return null;
    }

    /// <summary>
    /// Gets or sets the probe for the remaining rows of a slot (true: its channel still contains items in the
    /// database). Wired by the private channel maintenance; null: no probe (tests).
    /// </summary>
    internal Func<int, bool>? LeftoverProbe { get; set; }

    /// <summary>
    /// Known generations of a slot: the current one, then the previous ones (at most 16), for the census of the
    /// identity key (a missed purge leaves rows of an earlier generation).
    /// </summary>
    /// <param name="slot">Slot.</param>
    /// <returns>The generations, the current one first (empty if never assigned).</returns>
    public IReadOnlyList<int> KnownGenerations(int slot)
    {
        lock (_lock)
        {
            var entry = Slots()[slot];
            return entry.Generation > 0
                ? new[] { entry.Generation }.Concat(entry.History.Where(g => g != entry.Generation)).ToList()
                : Array.Empty<int>();
        }
    }

    /// <summary>
    /// Indicates whether the user is the owner of the slot.
    /// </summary>
    /// <param name="slot">Slot.</param>
    /// <param name="userId">User.</param>
    /// <returns>True if owner.</returns>
    public bool IsOwner(int slot, Guid userId) => userId != Guid.Empty && FindSlot(userId) == slot;

    /// <summary>
    /// Assignment generation of a slot (0 if it was never assigned).
    /// </summary>
    /// <param name="slot">Slot.</param>
    /// <returns>The generation.</returns>
    public int Generation(int slot)
    {
        lock (_lock)
        {
            return Slots()[slot].Generation;
        }
    }

    /// <summary>
    /// Identity scope of an assigned slot (null if it is not, or if the slots key is unreadable).
    /// </summary>
    /// <param name="slot">Slot.</param>
    /// <returns>The scope.</returns>
    public string? Scope(int slot)
    {
        if (!IsAvailable)
        {
            // Unreadable key: no scope, hence no authentic item (read refused, fail closed).
            return null;
        }

        lock (_lock)
        {
            var entry = Slots()[slot];
            return entry.State == SlotState.Assigned ? ItemIdentity.SlotScope(slot, entry.Generation) : null;
        }
    }

    /// <summary>
    /// Cache epoch of a slot (<c>IHasCacheKey</c> key): incrementing it forces a fresh listing of all its
    /// folders at the next access.
    /// </summary>
    /// <param name="slot">Slot.</param>
    /// <returns>The epoch.</returns>
    public long CacheEpoch(int slot) => Interlocked.Read(ref _epochs[slot]);

    /// <summary>
    /// Increments the cache epoch of a slot.
    /// </summary>
    /// <param name="slot">Slot.</param>
    public void BumpCacheEpoch(int slot) => Interlocked.Increment(ref _epochs[slot]);

    /// <summary>Snapshot of all the slots.</summary>
    /// <returns>The slots.</returns>
    public IReadOnlyList<SlotInfo> Snapshot()
    {
        lock (_lock)
        {
            return Slots().Select((e, i) => new SlotInfo(i, e.State, e.Generation, e.Playlist)).ToList();
        }
    }

    /// <summary>
    /// Slot whose history playlist, or one of whose channel playlists (v0.4.1, <see cref="ChannelPlaylists"/>),
    /// has this Id. Used by the private channel isolation, like the channel's own items.
    /// </summary>
    /// <param name="playlistId">Id of an item.</param>
    /// <returns>The slot, or null.</returns>
    public int? SlotOfPlaylist(Guid playlistId)
    {
        if (playlistId == Guid.Empty)
        {
            return null;
        }

        lock (_lock)
        {
            var index = Array.FindIndex(Slots(), e => e.Playlist == playlistId);
            if (index >= 0)
            {
                return index;
            }
        }

        return _channelPlaylists.TryGetValue(playlistId, out var slot) ? slot : null;
    }

    /// <summary>
    /// Remembers (memory only) the slot of a channel playlist created by the plugin (v0.4.1).
    /// </summary>
    /// <param name="playlistId">Playlist.</param>
    /// <param name="slot">Slot.</param>
    public void TrackChannelPlaylist(Guid playlistId, int slot)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(slot);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(slot, ItemIdentity.MaxSlots);
        if (playlistId != Guid.Empty)
        {
            _channelPlaylists[playlistId] = slot;
        }
    }

    /// <summary>
    /// Forgets a channel playlist (deleted, or handed over to the user).
    /// </summary>
    /// <param name="playlistId">Playlist.</param>
    public void ForgetChannelPlaylist(Guid playlistId) => _channelPlaylists.TryRemove(playlistId, out _);

    /// <summary>
    /// Remembers the history playlist of an assigned slot.
    /// </summary>
    /// <param name="slot">Slot.</param>
    /// <param name="playlistId">Playlist (null: forgotten).</param>
    public void SetPlaylist(int slot, Guid? playlistId)
    {
        lock (_lock)
        {
            var entry = Slots()[slot];
            if (entry.State == SlotState.Assigned && entry.Playlist != playlistId)
            {
                entry.Playlist = playlistId;
                Save();
            }
        }
    }

    /// <summary>
    /// Releases the slot of a user (user deletion): it goes to awaiting purge.
    /// </summary>
    /// <param name="userId">User.</param>
    /// <returns>The released slot, or null.</returns>
    public int? Release(Guid userId)
    {
        if (FindAssignedSlot(userId) is not { } slot)
        {
            return null;
        }

        lock (_lock)
        {
            if (Slots()[slot].State != SlotState.Assigned)
            {
                return null;
            }

            MarkPurgingLocked(slot);
        }

        _fingerprints.TryRemove(userId, out _);
        SlotReleased?.Invoke(this, new SlotReleasedEventArgs(slot));
        return slot;
    }

    /// <summary>
    /// Releases the slots whose owner is no longer an existing user (periodic sweep, in case
    /// the deletion event was missed). Fail closed (review v0.2, F3): the user list is read
    /// UNDER the lock (no concurrent assignment can precede it); empty list (host not ready), key
    /// unavailable or mass departure (more than max(2, 25%) of the assigned slots): nothing is released.
    /// </summary>
    /// <param name="existingUsers">Read of the existing users (called under the lock).</param>
    /// <returns>The released slots and the number of releases held back.</returns>
    public SlotSweep ReleaseMissing(Func<IReadOnlyCollection<Guid>> existingUsers)
    {
        ArgumentNullException.ThrowIfNull(existingUsers);
        lock (_lock)
        {
            if (EnsureKey() is null)
            {
                return new SlotSweep(Array.Empty<int>(), 0);
            }

            var users = existingUsers();
            if (users.Count == 0)
            {
                return new SlotSweep(Array.Empty<int>(), 0);
            }

            var live = users.Where(u => u != Guid.Empty).Select(Fingerprint).Where(f => f is not null).ToHashSet(StringComparer.Ordinal);
            var slots = Slots();
            var assigned = slots.Count(s => s.State == SlotState.Assigned);
            var missing = Enumerable.Range(0, slots.Length)
                .Where(i => slots[i].State == SlotState.Assigned && !live.Contains(slots[i].Owner!))
                .ToList();
            if (missing.Count > Math.Max(2, assigned / 4))
            {
                return new SlotSweep(Array.Empty<int>(), missing.Count);
            }

            foreach (var slot in missing)
            {
                MarkPurgingLocked(slot);
            }

            return new SlotSweep(missing, 0);
        }
    }

    /// <summary>
    /// Completes the purge of a slot: it becomes free again.
    /// </summary>
    /// <param name="slot">Slot.</param>
    public void CompletePurge(int slot)
    {
        lock (_lock)
        {
            var entry = Slots()[slot];
            if (entry.State == SlotState.Purging)
            {
                entry.State = SlotState.Free;
                entry.Playlist = null;
                Save();
            }
        }
    }

    /// <inheritdoc />
    public PrivateChannelStatus GetStatus()
    {
        var slots = Snapshot();
        return new PrivateChannelStatus(
            Capacity,
            slots.Count,
            slots.Count(s => s.State == SlotState.Assigned),
            slots.Count(s => s.State == SlotState.Purging),
            IsAvailable,
            slots.Where(s => s.State == SlotState.Assigned).Select(s => s.Slot).ToList());
    }

    /// <inheritdoc />
    public bool ReleaseSlot(int slot)
    {
        if (slot is < 0 or >= ItemIdentity.MaxSlots)
        {
            return false;
        }

        lock (_lock)
        {
            if (Slots()[slot].State != SlotState.Assigned)
            {
                return false;
            }

            MarkPurgingLocked(slot);
        }

        _logger.LogInformation("Private Odysee channel: slot {Slot} released by an administrator", slot);
        SlotReleased?.Invoke(this, new SlotReleasedEventArgs(slot));
        return true;
    }

    /// <inheritdoc />
    public bool HasSlot(Guid userId) => FindAssignedSlot(userId) is not null;

    /// <inheritdoc />
    public bool ReleaseUser(Guid userId) => Release(userId) is not null;

    private static bool FixedEquals(string? left, string right)
        => left is not null && CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.ASCII.GetBytes(left),
            System.Text.Encoding.ASCII.GetBytes(right));

    private static void RememberGeneration(Entry entry, int generation)
    {
        entry.History.Remove(generation);
        entry.History.Insert(0, generation);
        if (entry.History.Count > MaxHistory)
        {
            entry.History.RemoveRange(MaxHistory, entry.History.Count - MaxHistory);
        }
    }

    // Generation drawn at random (never +1): a lost or restored store does not hand back the scope of a previous
    // occupant. Distinct from the current one and the known previous ones.
    private static int NewGeneration(Entry entry)
    {
        int generation;
        do
        {
            generation = RandomNumberGenerator.GetInt32(1, int.MaxValue);
        }
        while (generation == entry.Generation || entry.History.Contains(generation));

        return generation;
    }

    private int? OwnedLocked(string fingerprint)
    {
        var slots = Slots();
        for (var i = 0; i < slots.Length; i++)
        {
            if (slots[i].State == SlotState.Assigned && FixedEquals(slots[i].Owner, fingerprint))
            {
                return i;
            }
        }

        return null;
    }

    private int FreeLocked(Func<int, bool>? allowed)
    {
        var slots = Slots();
        for (var i = 0; i < Capacity; i++)
        {
            if (slots[i].State == SlotState.Free && (allowed is null || allowed(i)))
            {
                return i;
            }
        }

        return -1;
    }

    private void MarkPurgingLocked(int slot)
    {
        var entry = Slots()[slot];
        entry.State = SlotState.Purging;
        entry.Owner = null;

        // The history playlist is kept until the purge deletes it (v0.3.0: a disabled user still exists, the host would
        // not delete it); meanwhile it maps to a purging slot, hence foreign to everyone.
        Interlocked.Increment(ref _epochs[slot]);
        Save();
        _logger.LogInformation("Private Odysee channel: slot {Slot} released, purge pending", slot);
    }

    private string? Fingerprint(Guid userId)
    {
        if (_fingerprints.TryGetValue(userId, out var cached))
        {
            return cached;
        }

        if (EnsureKey() is not { } key)
        {
            return null;
        }

        var value = ItemIdentity.ComputeOwnerFingerprint(key, userId);
        if (_fingerprints.Count > 4096)
        {
            _fingerprints.Clear();
        }

        _fingerprints[userId] = value;
        return value;
    }

    private byte[]? EnsureKey()
    {
        if (_keyChecked)
        {
            return _key;
        }

        lock (_lock)
        {
            if (!_keyChecked)
            {
                var existed = _keys.KeyFileExists(KeyName);
                var result = _keys.GetOrCreateKey(KeyName, CorruptKeyPolicy.Fail);
                _key = result.Key?.ToArray();
                if (_key is null)
                {
                    _logger.LogError("Private Odysee channels key unreadable ({Status}): channels disabled", result.Status);
                }
                else if (!existed && File.Exists(_path))
                {
                    // Key lost while slots exist: the fingerprints no longer match. All
                    // slots go to purge, with a new generation (never inheriting rows).
                    _logger.LogWarning("Private Odysee channels key recreated: all slots are reset");
                    ResetAllLocked();
                }
                else if (existed && !File.Exists(_path))
                {
                    // Store gone (deletion, partial restore) while the key exists: generations
                    // would restart from 1, hence the same Ids as the first occupant, whose rows may be in the database.
                    _logger.LogWarning("Private Odysee channels store missing: all slots are reset");
                    Slots();
                    ResetAllLocked();
                }
                else if (!existed)
                {
                    // First key: empty store written right away, so that a restart before any assignment
                    // is not mistaken for a missing store.
                    Slots();
                    Save();
                }

                _keyChecked = true;
            }

            return _key;
        }
    }

    private Entry[] Slots()
    {
        if (_slots is not null)
        {
            return _slots;
        }

        _slots = Load();
        return _slots;
    }

    private Entry[] Load()
    {
        var slots = Enumerable.Range(0, ItemIdentity.MaxSlots).Select(_ => new Entry()).ToArray();
        try
        {
            if (!File.Exists(_path))
            {
                return slots;
            }

            var state = JsonSerializer.Deserialize<State>(File.ReadAllBytes(_path)) ?? throw new JsonException("empty");
            _storedNames = state.Names;
            foreach (var stored in state.Slots ?? new List<StoredSlot>())
            {
                if (stored.Slot is < 0 or >= ItemIdentity.MaxSlots || stored.Generation < 0)
                {
                    throw new JsonException("invalid slot");
                }

                var entry = slots[stored.Slot];
                entry.Generation = stored.Generation;
                entry.State = stored.State;
                entry.Owner = stored.State == SlotState.Assigned ? stored.Owner : null;
                entry.Playlist = stored.Playlist;
                entry.History = (stored.History ?? new List<int>()).Where(g => g > 0).Distinct().Take(MaxHistory).ToList();
                if (entry.State == SlotState.Assigned && (entry.Owner is not { Length: ItemIdentity.ExternalIdLength } || entry.Generation < 1))
                {
                    throw new JsonException("invalid owner");
                }
            }

            return slots;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // Never a silent redistribution (leak: a user would receive another's channel): the file
            // is set aside, all slots go to purge with a new generation.
            _logger.LogError("Private Odysee channels store unreadable ({ErrorType}): slots reset", ex.GetType().Name);
            try
            {
                File.Move(_path, _path + ".corrupt", overwrite: true);
            }
            catch (Exception moveEx) when (moveEx is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning("Unreadable store not moved ({ErrorType})", moveEx.GetType().Name);
            }

            _slots = slots;
            ResetAllLocked();
            return slots;
        }
    }

    private void ResetAllLocked()
    {
        var slots = Slots();
        var generation = RandomNumberGenerator.GetInt32(1_000_000, 1_000_000_000);
        foreach (var entry in slots)
        {
            if (entry.Generation > 0)
            {
                RememberGeneration(entry, entry.Generation);
            }

            entry.State = SlotState.Purging;
            entry.Owner = null;
            entry.Playlist = null;
            entry.Generation = Math.Max(entry.Generation, generation);
        }

        Save();
    }

    private bool Save()
    {
        var state = new State
        {
            Names = _names?.ToList() ?? _storedNames,
            Slots = (_slots ?? Array.Empty<Entry>())
                .Select((e, i) => new StoredSlot { Slot = i, State = e.State, Generation = e.Generation, Owner = e.Owner, Playlist = e.Playlist, History = e.History.Count > 0 ? e.History.ToList() : null })
                .Where(s => s.Generation > 0 || s.State != SlotState.Free)
                .ToList(),
        };

        try
        {
            AtomicFile.EnsurePrivateDirectory(_directory);
            AtomicFile.Write(_path, JsonSerializer.SerializeToUtf8Bytes(state), overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError("Private Odysee channels store not saved ({ErrorType})", ex.GetType().Name);
            return false;
        }
    }

    private sealed class Entry
    {
        public SlotState State { get; set; }

        public int Generation { get; set; }

        public string? Owner { get; set; }

        public Guid? Playlist { get; set; }

        public List<int> History { get; set; } = new();
    }

    private sealed class State
    {
        public List<string>? Names { get; set; }

        public List<StoredSlot>? Slots { get; set; }
    }

    private sealed class StoredSlot
    {
        public int Slot { get; set; }

        public SlotState State { get; set; }

        public int Generation { get; set; }

        public string? Owner { get; set; }

        public Guid? Playlist { get; set; }

        public List<int>? History { get; set; }
    }
}
