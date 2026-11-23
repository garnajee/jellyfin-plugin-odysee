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
/// Registre de conservation (ADR-002 §3) : <c>claim_id</c> à garder et date de dernière activité, plus le compteur de
/// génération du dossier de conservation (§3 bis). Fichier <c>DataPath/odysee/retention.json</c> en 0600, écriture
/// atomique. <b>Aucun Id utilisateur.</b> Plafond de 2 000 claims, les plus anciens retirés en premier.
/// </summary>
public sealed class RetentionRegistry : IDisposable
{
    /// <summary>Plafond de claims conservés (ADR-002 §3 point 5).</summary>
    public const int MaxClaims = 2_000;

    private const string FileName = "retention.json";

    private readonly object _lock = new();
    private readonly SemaphoreSlim _flushGate = new(1, 1);
    private readonly string _directory;
    private readonly string _path;
    private readonly ILogger<RetentionRegistry> _logger;
    private Dictionary<string, long> _claims = new(StringComparer.Ordinal);
    private int _generation;
    private bool _dirty;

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
    {
        _directory = pluginDirectory;
        _path = Path.Combine(pluginDirectory, FileName);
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
            byte[] content;
            lock (_lock)
            {
                if (!_dirty)
                {
                    return;
                }

                content = JsonSerializer.SerializeToUtf8Bytes(new State { Generation = _generation, Claims = new Dictionary<string, long>(_claims) });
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
        public int Generation { get; set; }

        public Dictionary<string, long> Claims { get; set; } = new();
    }
}
