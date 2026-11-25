using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Security;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.Catalog;

/// <summary>Odysee channel known to a slot (title already cleaned, never a URL).</summary>
/// <param name="ClaimId">claim_id of the channel (40 hexadecimal characters).</param>
/// <param name="Title">Cleaned title (<see cref="TextSanitizer.SanitizeLine"/>), possibly empty.</param>
/// <param name="IsFavorite">Mirror of the owner's Jellyfin heart (<c>IUserDataManager</c>), never a source of its own.</param>
public sealed record KnownChannel(string ClaimId, string Title, bool IsFavorite);

/// <summary>
/// Registry of the channels encountered by the owner of a slot ("Channels" folder, v0.2.0 step B):
/// deduced from the listed videos (<c>signing_channel</c>) and from <c>ody:</c> searches. File
/// <c>DataPath/odysee/channels-sNN.json</c> (0600, atomic write), at most <see cref="MaxChannels"/> entries.
/// The "favorite" flag only mirrors the Jellyfin heart (no parallel favorites system): it protects
/// the channel from eviction and serves as memory when its folder does not (yet) exist in the database.
/// </summary>
public sealed class ChannelRegistry : IDisposable
{
    /// <summary>Maximum number of channels per slot.</summary>
    public const int MaxChannels = 500;

    /// <summary>Maximum length of a channel title.</summary>
    public const int MaxTitleLength = 200;

    private readonly object _lock = new();
    private readonly SemaphoreSlim _flushGate = new(1, 1);
    private readonly Func<string?>? _currentScope;
    private readonly string _directory;
    private readonly string _path;
    private readonly ILogger _logger;
    private Dictionary<string, Entry> _channels = new(StringComparer.Ordinal);
    private bool _dirty;
    private string? _scope;

    internal ChannelRegistry(string pluginDirectory, string fileName, ILogger logger, Func<string?>? currentScope = null)
    {
        _currentScope = currentScope;
        _directory = pluginDirectory;
        _path = Path.Combine(pluginDirectory, fileName);
        _logger = logger;
        Load();
    }

    /// <summary>Gets the number of channels.</summary>
    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _channels.Count;
            }
        }
    }

    /// <summary>Gets the channels, the most recently encountered first.</summary>
    public IReadOnlyList<KnownChannel> Channels
    {
        get
        {
            lock (_lock)
            {
                return _channels
                    .OrderByDescending(p => p.Value.LastSeen)
                    .ThenBy(p => p.Key, StringComparer.Ordinal)
                    .Select(p => new KnownChannel(p.Key, p.Value.Title, p.Value.Favorite))
                    .ToList();
            }
        }
    }

    /// <summary>Gets the claim_ids of the channels marked as favorites, sorted.</summary>
    public IReadOnlyList<string> Favorites
    {
        get
        {
            lock (_lock)
            {
                return _channels.Where(p => p.Value.Favorite).Select(p => p.Key).Order(StringComparer.Ordinal).ToList();
            }
        }
    }

    /// <summary>
    /// Known channel.
    /// </summary>
    /// <param name="claimId">claim_id.</param>
    /// <returns>The channel, or null.</returns>
    public KnownChannel? Find(string claimId)
    {
        lock (_lock)
        {
            return _channels.TryGetValue(claimId, out var e) ? new KnownChannel(claimId, e.Title, e.Favorite) : null;
        }
    }

    /// <summary>
    /// Adds a channel or refreshes its encounter date (memory; <see cref="FlushAsync"/> persists). The title is
    /// cleaned here; an empty title never replaces a known title. Eviction: the least recently encountered among
    /// the NON-favorites; registry full of favorites: the new channel is not added.
    /// </summary>
    /// <param name="claimId">claim_id (40 hexadecimal characters).</param>
    /// <param name="rawTitle">Raw title (Odysee).</param>
    /// <param name="nowUtc">Current instant.</param>
    /// <returns>True if the channel is new.</returns>
    public bool Touch(string claimId, string? rawTitle, DateTimeOffset nowUtc)
    {
        if (!ClaimAccessGuard.IsClaimId(claimId))
        {
            return false;
        }

        var title = TextSanitizer.SanitizeLine(rawTitle, MaxTitleLength);
        lock (_lock)
        {
            if (_channels.TryGetValue(claimId, out var existing))
            {
                existing.LastSeen = Math.Max(existing.LastSeen, nowUtc.ToUnixTimeSeconds());
                if (title.Length > 0 && !string.Equals(title, existing.Title, StringComparison.Ordinal))
                {
                    existing.Title = title;
                }

                _dirty = true;
                return false;
            }

            if (_channels.Count >= MaxChannels)
            {
                var victim = _channels.Where(p => !p.Value.Favorite).OrderBy(p => p.Value.LastSeen).ThenBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key).FirstOrDefault();
                if (victim is null)
                {
                    return false;
                }

                _channels.Remove(victim);
            }

            _channels[claimId] = new Entry { Title = title, LastSeen = nowUtc.ToUnixTimeSeconds() };
            _dirty = true;
            return true;
        }
    }

    /// <summary>
    /// Mirrors the Jellyfin heart of a known channel.
    /// </summary>
    /// <param name="claimId">claim_id.</param>
    /// <param name="favorite">Heart value.</param>
    /// <returns>True if the value changed.</returns>
    public bool SetFavorite(string claimId, bool favorite)
    {
        lock (_lock)
        {
            if (!_channels.TryGetValue(claimId, out var entry) || entry.Favorite == favorite)
            {
                return false;
            }

            entry.Favorite = favorite;
            _dirty = true;
            return true;
        }
    }

    /// <summary>Persists the registry if it changed (atomic write, 0600).</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task FlushAsync(CancellationToken cancellationToken)
    {
        await _flushGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Scope re-read under the gate (review v0.2, M1/F2): slot released or reassigned since, write from an
            // earlier epoch ignored (never a file recreated after the purge).
            var current = _currentScope?.Invoke();
            byte[] content;
            lock (_lock)
            {
                if (!_dirty)
                {
                    return;
                }

                if (_currentScope is not null && (current is null || !string.Equals(current, _scope, StringComparison.Ordinal)))
                {
                    _logger.LogDebug("Registry of a released or reassigned slot: write ignored");
                    return;
                }

                content = JsonSerializer.SerializeToUtf8Bytes(new State { Scope = _scope, Channels = _channels.ToDictionary(p => p.Key, p => p.Value.Clone(), StringComparer.Ordinal) });
                _dirty = false;
            }

            try
            {
                AtomicFile.EnsurePrivateDirectory(_directory);
                await AtomicFile.WriteAsync(_path, content, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                lock (_lock)
                {
                    _dirty = true;
                }

                _logger.LogWarning("Channel registry not saved ({ErrorType})", ex.GetType().Name);
            }
        }
        finally
        {
            _flushGate.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose() => _flushGate.Dispose();

    /// <summary>
    /// Empties the registry and deletes its file (purge of a released slot). Takes the write gate: no
    /// flush in progress can recreate the file after the deletion.
    /// </summary>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>True if the file no longer exists.</returns>
    internal async Task<bool> DeleteFileAsync(CancellationToken cancellationToken)
    {
        await _flushGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_lock)
            {
                _channels.Clear();
                _dirty = false;
                _scope = null;
            }

            try
            {
                File.Delete(_path);
                return !File.Exists(_path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning("Channel registry not deleted ({ErrorType})", ex.GetType().Name);
                return false;
            }
        }
        finally
        {
            _flushGate.Release();
        }
    }

    /// <summary>
    /// Binds the registry to the current scope of its slot (review v0.2, M1): content from another scope (former
    /// occupant, restored file, file without a scope) is emptied, never inherited.
    /// </summary>
    /// <param name="scope">Current scope (null: slot not assigned, nothing to bind).</param>
    internal void Bind(string? scope)
    {
        if (scope is null)
        {
            return;
        }

        lock (_lock)
        {
            if (string.Equals(_scope, scope, StringComparison.Ordinal))
            {
                return;
            }

            if (_channels.Count > 0)
            {
                _logger.LogInformation("Channel registry from another scope: emptied");
            }

            _channels.Clear();
            _scope = scope;
            _dirty = true;
        }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return;
            }

            var state = JsonSerializer.Deserialize<State>(File.ReadAllBytes(_path));
            if (state?.Channels is null)
            {
                return;
            }

            _scope = state.Scope;

            _channels = state.Channels
                .Where(p => ClaimAccessGuard.IsClaimId(p.Key) && p.Value is not null)
                .OrderByDescending(p => p.Value.Favorite)
                .ThenByDescending(p => p.Value.LastSeen)
                .Take(MaxChannels)
                .ToDictionary(
                    p => p.Key,
                    p => new Entry { Title = TextSanitizer.SanitizeLine(p.Value.Title, MaxTitleLength), LastSeen = p.Value.LastSeen, Favorite = p.Value.Favorite },
                    StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // Never a silent overwrite: the unreadable file is set aside.
            _logger.LogError("Channel registry unreadable ({ErrorType}): set aside, empty registry.", ex.GetType().Name);
            try
            {
                File.Move(_path, _path + ".corrupt", overwrite: true);
            }
            catch (Exception moveEx) when (moveEx is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning("Unreadable registry not moved ({ErrorType}).", moveEx.GetType().Name);
            }
        }
    }

    private sealed class Entry
    {
        public string Title { get; set; } = string.Empty;

        public long LastSeen { get; set; }

        public bool Favorite { get; set; }

        public Entry Clone() => new() { Title = Title, LastSeen = LastSeen, Favorite = Favorite };
    }

    private sealed class State
    {
        public string? Scope { get; set; }

        public Dictionary<string, Entry> Channels { get; set; } = new();
    }
}

/// <summary>Channel registries, one per slot (<c>channels-sNN.json</c>).</summary>
public sealed class ChannelRegistries : IDisposable
{
    private readonly string _directory;
    private readonly ILogger<ChannelRegistry> _logger;
    private readonly ChannelRegistry?[] _registries = new ChannelRegistry?[ItemIdentity.MaxSlots];
    private readonly object _lock = new();
    private readonly Func<int, string?>? _scopeOf;

    /// <summary>
    /// Initializes a new instance of the <see cref="ChannelRegistries"/> class.
    /// </summary>
    /// <param name="applicationPaths">Application paths.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="slots">Slots (current scope of each registry).</param>
    public ChannelRegistries(IApplicationPaths applicationPaths, ILogger<ChannelRegistry> logger, UserSlotStore slots)
        : this(
            Path.Combine((applicationPaths ?? throw new ArgumentNullException(nameof(applicationPaths))).DataPath, "odysee"),
            logger,
            (slots ?? throw new ArgumentNullException(nameof(slots))).Scope)
    {
    }

    internal ChannelRegistries(string pluginDirectory, ILogger<ChannelRegistry> logger, Func<int, string?>? scopeOf = null)
    {
        _directory = pluginDirectory;
        _logger = logger;
        _scopeOf = scopeOf;
    }

    /// <summary>Gets a value indicating whether the registries are bound to the scope of their slot.</summary>
    internal bool IsScopeBound => _scopeOf is not null;

    /// <summary>
    /// Registry of a slot (loaded on demand).
    /// </summary>
    /// <param name="slot">Slot.</param>
    /// <returns>The registry.</returns>
    public ChannelRegistry For(int slot)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(slot);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(slot, ItemIdentity.MaxSlots);
        ChannelRegistry registry;
        lock (_lock)
        {
            registry = _registries[slot] ??= new ChannelRegistry(_directory, FileNameOf(slot), _logger, _scopeOf is { } scopeOf ? () => scopeOf(slot) : null);
        }

        registry.Bind(_scopeOf?.Invoke(slot));
        return registry;
    }

    /// <summary>Deletes the registry of a released slot (the next occupant inherits nothing).</summary>
    /// <param name="slot">Slot.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>True if the file no longer exists.</returns>
    public Task<bool> DeleteAsync(int slot, CancellationToken cancellationToken) => For(slot).DeleteFileAsync(cancellationToken);

    /// <inheritdoc />
    public void Dispose()
    {
        foreach (var registry in _registries)
        {
            registry?.Dispose();
        }
    }

    internal static string FileNameOf(int slot) => "channels-s" + slot.ToString("D2", CultureInfo.InvariantCulture) + ".json";
}
