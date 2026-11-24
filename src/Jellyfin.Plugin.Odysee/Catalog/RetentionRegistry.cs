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
/// Registre de conservation d'un emplacement (ADR-002 §3, §9) : <c>claim_id</c> regardés par le propriétaire et date de
/// dernière activité. Fichier <c>DataPath/odysee/retention-sNN.json</c> en 0600, écriture atomique. <b>Aucun Id
/// utilisateur.</b> Plafond de 2 000 claims, les plus anciens retirés en premier. (v0.1.0 : un seul registre partagé,
/// <c>retention.json</c>, supprimé par la migration.)
/// </summary>
public sealed class RetentionRegistry : IDisposable
{
    /// <summary>Plafond de claims conservés (ADR-002 §3 point 5).</summary>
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
    /// <param name="applicationPaths">Chemins du serveur (<c>DataPath</c>, résolu à l'exécution).</param>
    /// <param name="logger">Journal.</param>
    public RetentionRegistry(IApplicationPaths applicationPaths, ILogger<RetentionRegistry> logger)
        : this(Path.Combine((applicationPaths ?? throw new ArgumentNullException(nameof(applicationPaths))).DataPath, "odysee"), logger)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="RetentionRegistry"/> class (tests).
    /// </summary>
    /// <param name="pluginDirectory">Dossier de données du plugin.</param>
    /// <param name="logger">Journal.</param>
    internal RetentionRegistry(string pluginDirectory, ILogger<RetentionRegistry> logger)
        : this(pluginDirectory, FileName, logger)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="RetentionRegistry"/> class (registre d'un emplacement).
    /// </summary>
    /// <param name="pluginDirectory">Dossier de données du plugin.</param>
    /// <param name="fileName">Nom du fichier.</param>
    /// <param name="logger">Journal.</param>
    /// <param name="currentScope">Portée courante de l'emplacement (null : registre non lié, tests).</param>
    internal RetentionRegistry(string pluginDirectory, string fileName, ILogger<RetentionRegistry> logger, Func<string?>? currentScope = null)
    {
        _currentScope = currentScope;
        _directory = pluginDirectory;
        _path = Path.Combine(pluginDirectory, fileName);
        _logger = logger;
        Load();
    }

    /// <summary>Gets la génération courante du dossier de conservation.</summary>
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

    /// <summary>Gets les claims conservés, du plus récemment actif au plus ancien.</summary>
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
    /// Indique si un claim est conservé.
    /// </summary>
    /// <param name="claimId">Claim.</param>
    /// <returns>Vrai s'il est dans le registre.</returns>
    public bool Contains(string claimId)
    {
        lock (_lock)
        {
            return _claims.ContainsKey(claimId);
        }
    }

    /// <summary>
    /// Ajoute un claim ou rafraîchit sa date d'activité (mémoire seulement ; <see cref="FlushAsync"/> persiste).
    /// </summary>
    /// <param name="claimId">Claim (40 hexadécimaux).</param>
    /// <param name="nowUtc">Instant.</param>
    /// <returns>Vrai si le claim est nouveau dans le registre.</returns>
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
    /// Retire un claim.
    /// </summary>
    /// <param name="claimId">Claim.</param>
    /// <returns>Vrai s'il était présent.</returns>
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
    /// Date de dernière activité d'un claim.
    /// </summary>
    /// <param name="claimId">Claim.</param>
    /// <returns>La date, ou null.</returns>
    public DateTimeOffset? LastActivity(string claimId)
    {
        lock (_lock)
        {
            return _claims.TryGetValue(claimId, out var seconds) ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null;
        }
    }

    /// <summary>
    /// Incrémente la génération (avant chaque rafraîchissement du dossier, §3 bis).
    /// </summary>
    /// <returns>La nouvelle génération.</returns>
    public int NextGeneration()
    {
        lock (_lock)
        {
            _dirty = true;
            return checked(++_generation);
        }
    }

    /// <summary>
    /// Persiste le registre s'il a changé (asynchrone, atomique, 0600).
    /// </summary>
    /// <param name="cancellationToken">Annulation.</param>
    /// <returns>Une tâche.</returns>
    public async Task FlushAsync(CancellationToken cancellationToken)
    {
        await _flushGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Portée relue sous la porte (revue v0.2, M1/F2) : emplacement libéré ou réaffecté depuis, écriture d'une
            // époque antérieure ignorée (jamais de fichier recréé après la purge).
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
                    _logger.LogDebug("Registre d'un emplacement libéré ou réaffecté : écriture ignorée");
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

                _logger.LogWarning("Registre de conservation non enregistré ({ErrorType})", ex.GetType().Name);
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
    /// Vide le registre et supprime son fichier (purge d'un emplacement libéré). Prend la porte des écritures : aucun
    /// vidage en cours ne peut recréer le fichier après la suppression.
    /// </summary>
    /// <param name="cancellationToken">Annulation.</param>
    /// <returns>Vrai si le fichier n'existe plus.</returns>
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
                _logger.LogWarning("Registre de conservation non supprimé ({ErrorType})", ex.GetType().Name);
                return false;
            }
        }
        finally
        {
            _flushGate.Release();
        }
    }

    /// <summary>
    /// Lie le registre à la portée courante de son emplacement (revue v0.2, M1) : un contenu d'une autre portée (ancien
    /// occupant, fichier restauré, fichier sans portée) est vidé, jamais hérité.
    /// </summary>
    /// <param name="scope">Portée courante (null : emplacement non affecté, rien à lier).</param>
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
                _logger.LogInformation("Registre de conservation d'une autre portée : vidé");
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
            // Jamais d'écrasement silencieux : le fichier illisible est mis de côté.
            _logger.LogError("Registre de conservation illisible ({ErrorType}) : mis de côté, registre vide.", ex.GetType().Name);
            try
            {
                File.Move(_path, _path + ".corrupt", overwrite: true);
            }
            catch (Exception moveEx) when (moveEx is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning("Registre illisible non déplacé ({ErrorType}).", moveEx.GetType().Name);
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

/// <summary>Registres de conservation, un par emplacement de canal privé (chargés à la demande).</summary>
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
    /// <param name="applicationPaths">Chemins du serveur.</param>
    /// <param name="logger">Journal.</param>
    /// <param name="slots">Emplacements (portée courante de chaque registre).</param>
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

    /// <summary>Gets a value indicating whether les registres sont liés à la portée de leur emplacement.</summary>
    internal bool IsScopeBound => _scopeOf is not null;

    /// <summary>Gets le nom du fichier de registre de v0.1.0 (partagé, supprimé par la migration).</summary>
    public static string LegacyFileName => "retention.json";

    /// <summary>Gets le dossier de données du plugin.</summary>
    public string Directory => _directory;

    /// <summary>
    /// Registre d'un emplacement.
    /// </summary>
    /// <param name="slot">Emplacement.</param>
    /// <returns>Le registre.</returns>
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
    /// Vide et supprime le registre d'un emplacement (purge).
    /// </summary>
    /// <param name="slot">Emplacement.</param>
    /// <param name="cancellationToken">Annulation.</param>
    /// <returns>Vrai si le fichier n'existe plus.</returns>
    public Task<bool> DeleteAsync(int slot, CancellationToken cancellationToken) => For(slot).DeleteFileAsync(cancellationToken);

    /// <summary>Persiste les registres chargés.</summary>
    /// <param name="cancellationToken">Annulation.</param>
    /// <returns>Une tâche.</returns>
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
