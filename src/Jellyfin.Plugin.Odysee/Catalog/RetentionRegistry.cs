using System;
using System.Collections.Generic;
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

/// <summary>
/// Retention registry of a slot (ADR-002 §3, §9): <c>claim_id</c>s watched by the owner and date of last
/// activity. File <c>DataPath/odysee/retention-sNN.json</c> with mode 0600, atomic write. <b>No user
/// Id.</b> Cap of 2,000 claims, the oldest removed first. (v0.1.0: a single shared registry,
/// <c>retention.json</c>, deleted by the migration.)
/// </summary>
public sealed class RetentionRegistry : IDisposable
{
    /// <summary>Cap of retained claims (ADR-002 §3 point 5).</summary>
    public const int MaxClaims = 2_000;

    private const string FileName = "retention.json";

    private readonly object _lock = new();
    private readonly SemaphoreSlim _flushGate = new(1, 1);
    private readonly Func<string?>? _currentScope;
    private readonly string _directory;
    private readonly string _path;
    private readonly ILogger<RetentionRegistry> _logger;
    private Dictionary<string, long> _claims = new(StringComparer.Ordinal);
    private int _generation;
    private bool _dirty;
    private string? _scope;

    /// <summary>
    /// Initializes a new instance of the <see cref="RetentionRegistry"/> class.
    /// </summary>
    /// <param name="applicationPaths">Server paths (<c>DataPath</c>, resolved at runtime).</param>
    /// <param name="logger">Logger.</param>
    public RetentionRegistry(IApplicationPaths applicationPaths, ILogger<RetentionRegistry> logger)
        : this(Path.Combine((applicationPaths ?? throw new ArgumentNullException(nameof(applicationPaths))).DataPath, "odysee"), logger)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="RetentionRegistry"/> class (tests).
    /// </summary>
    /// <param name="pluginDirectory">Plugin data folder.</param>
    /// <param name="logger">Logger.</param>
    internal RetentionRegistry(string pluginDirectory, ILogger<RetentionRegistry> logger)
        : this(pluginDirectory, FileName, logger)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="RetentionRegistry"/> class (registre d'un emplacement).
    /// </summary>
    /// <param name="pluginDirectory">Plugin data folder.</param>
    /// <param name="fileName">File name.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="currentScope">Current scope of the slot (null: unbound registry, tests).</param>
    internal RetentionRegistry(string pluginDirectory, string fileName, ILogger<RetentionRegistry> logger, Func<string?>? currentScope = null)
    {
        _currentScope = currentScope;
        _directory = pluginDirectory;
        _path = Path.Combine(pluginDirectory, fileName);
        _logger = logger;
        Load();
    }

    /// <summary>Gets the current generation of the retention folder.</summary>
    public int Generation
    {
        get
        {
            lock (_lock)
            {
                return _generation;
            }
        }
    }

    /// <summary>Gets the retained claims, from the most recently active to the oldest.</summary>
    public IReadOnlyList<string> Claims
    {
        get
        {
            lock (_lock)
            {
                return _claims.OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key).ToList();
            }
        }
    }

    /// <summary>
    /// Indicates whether a claim is retained.
    /// </summary>
    /// <param name="claimId">Claim.</param>
    /// <returns>True if it is in the registry.</returns>
    public bool Contains(string claimId)
    {
        lock (_lock)
        {
            return _claims.ContainsKey(claimId);
        }
    }

    /// <summary>
    /// Adds a claim or refreshes its activity date (memory only; <see cref="FlushAsync"/> persists).
    /// </summary>
    /// <param name="claimId">Claim (40 hexadecimal characters).</param>
    /// <param name="nowUtc">Instant.</param>
    /// <returns>True if the claim is new in the registry.</returns>
    public bool Touch(string claimId, DateTimeOffset nowUtc)
    {
        if (!ClaimAccessGuard.IsClaimId(claimId))
        {
            return false;
        }

        lock (_lock)
        {
            var isNew = !_claims.ContainsKey(claimId);
            _claims[claimId] = nowUtc.ToUnixTimeSeconds();
            if (_claims.Count > MaxClaims)
            {
                foreach (var oldest in _claims.OrderBy(p => p.Value).ThenBy(p => p.Key, StringComparer.Ordinal).Take(_claims.Count - MaxClaims).ToList())
                {
                    _claims.Remove(oldest.Key);
                }
            }

            _dirty = true;
            return isNew;
        }
    }

    /// <summary>
    /// Removes a claim.
    /// </summary>
    /// <param name="claimId">Claim.</param>
    /// <returns>True if it was present.</returns>
    public bool Remove(string claimId)
    {
        lock (_lock)
        {
            var removed = _claims.Remove(claimId);
            _dirty |= removed;
            return removed;
        }
    }

    /// <summary>
    /// Date of last activity of a claim.
    /// </summary>
    /// <param name="claimId">Claim.</param>
    /// <returns>The date, or null.</returns>
    public DateTimeOffset? LastActivity(string claimId)
    {
        lock (_lock)
        {
            return _claims.TryGetValue(claimId, out var seconds) ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null;
        }
    }

    /// <summary>
    /// Increments the generation (before each refresh of the folder, §3 bis).
    /// </summary>
    /// <returns>The new generation.</returns>
    public int NextGeneration()
    {
        lock (_lock)
        {
            _dirty = true;
            return checked(++_generation);
        }
    }

    /// <summary>
    /// Persists the registry if it changed (asynchronous, atomic, 0600).
    /// </summary>
    /// <param name="cancellationToken">Cancellation.</param>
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

                content = JsonSerializer.SerializeToUtf8Bytes(new State { Scope = _scope, Generation = _generation, Claims = new Dictionary<string, long>(_claims) });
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

                _logger.LogWarning("Retention registry not saved ({ErrorType})", ex.GetType().Name);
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
                _claims.Clear();
                _generation = 0;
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
                _logger.LogWarning("Retention registry not deleted ({ErrorType})", ex.GetType().Name);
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

            if (_claims.Count > 0)
            {
                _logger.LogInformation("Retention registry from another scope: emptied");
            }

            _claims.Clear();
            _generation = 0;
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
            if (state is null)
            {
                return;
            }

            _scope = state.Scope;
            _generation = Math.Max(0, state.Generation);
            _claims = state.Claims
                .Where(p => ClaimAccessGuard.IsClaimId(p.Key))
                .ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // Never a silent overwrite: the unreadable file is set aside.
            _logger.LogError("Retention registry unreadable ({ErrorType}): set aside, empty registry.", ex.GetType().Name);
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

    private sealed class State
    {
        public string? Scope { get; set; }

        public int Generation { get; set; }

        public Dictionary<string, long> Claims { get; set; } = new();
    }
}

/// <summary>Retention registries, one per private channel slot (loaded on demand).</summary>
public sealed class RetentionRegistries : IDisposable
{
    private readonly string _directory;
    private readonly ILogger<RetentionRegistry> _logger;
    private readonly RetentionRegistry?[] _registries = new RetentionRegistry?[ItemIdentity.MaxSlots];
    private readonly object _lock = new();
    private readonly Func<int, string?>? _scopeOf;

    /// <summary>
    /// Initializes a new instance of the <see cref="RetentionRegistries"/> class.
    /// </summary>
    /// <param name="applicationPaths">Server paths.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="slots">Slots (current scope of each registry).</param>
    public RetentionRegistries(IApplicationPaths applicationPaths, ILogger<RetentionRegistry> logger, UserSlotStore slots)
        : this(
            Path.Combine((applicationPaths ?? throw new ArgumentNullException(nameof(applicationPaths))).DataPath, "odysee"),
            logger,
            (slots ?? throw new ArgumentNullException(nameof(slots))).Scope)
    {
    }

    internal RetentionRegistries(string pluginDirectory, ILogger<RetentionRegistry> logger, Func<int, string?>? scopeOf = null)
    {
        _directory = pluginDirectory;
        _logger = logger;
        _scopeOf = scopeOf;
    }

    /// <summary>Gets a value indicating whether the registries are bound to the scope of their slot.</summary>
    internal bool IsScopeBound => _scopeOf is not null;

    /// <summary>Gets the file name of the v0.1.0 registry (shared, deleted by the migration).</summary>
    public static string LegacyFileName => "retention.json";

    /// <summary>Gets the plugin data folder.</summary>
    public string Directory => _directory;

    /// <summary>
    /// Registry of a slot.
    /// </summary>
    /// <param name="slot">Slot.</param>
    /// <returns>The registry.</returns>
    public RetentionRegistry For(int slot)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(slot);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(slot, ItemIdentity.MaxSlots);
        RetentionRegistry registry;
        lock (_lock)
        {
            registry = _registries[slot] ??= new RetentionRegistry(_directory, FileNameOf(slot), _logger, _scopeOf is { } scopeOf ? () => scopeOf(slot) : null);
        }

        registry.Bind(_scopeOf?.Invoke(slot));
        return registry;
    }

    /// <summary>
    /// Empties and deletes the registry of a slot (purge).
    /// </summary>
    /// <param name="slot">Slot.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>True if the file no longer exists.</returns>
    public Task<bool> DeleteAsync(int slot, CancellationToken cancellationToken) => For(slot).DeleteFileAsync(cancellationToken);

    /// <summary>Persists the loaded registries.</summary>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>A task.</returns>
    public async Task FlushAllAsync(CancellationToken cancellationToken)
    {
        RetentionRegistry[] loaded;
        lock (_lock)
        {
            loaded = _registries.Where(r => r is not null).ToArray()!;
        }

        foreach (var registry in loaded)
        {
            await registry.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        foreach (var registry in _registries)
        {
            registry?.Dispose();
        }
    }

    private static string FileNameOf(int slot) => "retention-s" + slot.ToString("D2", System.Globalization.CultureInfo.InvariantCulture) + ".json";
}
