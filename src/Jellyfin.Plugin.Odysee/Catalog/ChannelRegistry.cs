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

/// <summary>Chaîne Odysee connue d'un emplacement (titre déjà nettoyé, jamais d'URL).</summary>
/// <param name="ClaimId">claim_id de la chaîne (40 hexadécimaux).</param>
/// <param name="Title">Titre nettoyé (<see cref="TextSanitizer.SanitizeLine"/>), éventuellement vide.</param>
/// <param name="IsFavorite">Reflet du cœur Jellyfin du propriétaire (<c>IUserDataManager</c>), jamais une source propre.</param>
public sealed record KnownChannel(string ClaimId, string Title, bool IsFavorite);

/// <summary>
/// Registre des chaînes rencontrées par le propriétaire d'un emplacement (dossier « Chaînes », v0.2.0 étape B) :
/// déduites des vidéos listées (<c>signing_channel</c>) et des recherches <c>ody:</c>. Fichier
/// <c>DataPath/odysee/channels-sNN.json</c> (0600, écriture atomique), au plus <see cref="MaxChannels"/> entrées.
/// L'indicateur « favori » ne fait que refléter le cœur Jellyfin (aucun système de favoris parallèle) : il protège
/// la chaîne de l'éviction et sert de mémoire quand son dossier n'existe pas (encore) en base.
/// </summary>
public sealed class ChannelRegistry : IDisposable
{
    /// <summary>Nombre maximal de chaînes par emplacement.</summary>
    public const int MaxChannels = 500;

    /// <summary>Longueur maximale d'un titre de chaîne.</summary>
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

    /// <summary>Gets the number of chaînes.</summary>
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

    /// <summary>Gets les chaînes, la plus récemment rencontrée d'abord.</summary>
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

    /// <summary>Gets les claim_id des chaînes marquées favorites, triés.</summary>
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
    /// Chaîne connue.
    /// </summary>
    /// <param name="claimId">claim_id.</param>
    /// <returns>La chaîne, ou null.</returns>
    public KnownChannel? Find(string claimId)
    {
        lock (_lock)
        {
            return _channels.TryGetValue(claimId, out var e) ? new KnownChannel(claimId, e.Title, e.Favorite) : null;
        }
    }

    /// <summary>
    /// Ajoute une chaîne ou rafraîchit sa date de rencontre (mémoire ; <see cref="FlushAsync"/> persiste). Le titre est
    /// nettoyé ici ; un titre vide ne remplace jamais un titre connu. Éviction : la plus anciennement rencontrée parmi
    /// les NON favorites ; registre plein de favorites : la nouvelle chaîne n'est pas ajoutée.
    /// </summary>
    /// <param name="claimId">claim_id (40 hexadécimaux).</param>
    /// <param name="rawTitle">Titre brut (Odysee).</param>
    /// <param name="nowUtc">Instant courant.</param>
    /// <returns>Vrai si la chaîne est nouvelle.</returns>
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
    /// Reflète le cœur Jellyfin d'une chaîne connue.
    /// </summary>
    /// <param name="claimId">claim_id.</param>
    /// <param name="favorite">Valeur du cœur.</param>
    /// <returns>Vrai si la valeur a changé.</returns>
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

    /// <summary>Persiste le registre s'il a changé (écriture atomique, 0600).</summary>
    /// <param name="cancellationToken">Jeton d'annulation.</param>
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

                _logger.LogWarning("Registre des chaînes non enregistré ({ErrorType})", ex.GetType().Name);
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
                _logger.LogWarning("Registre des chaînes non supprimé ({ErrorType})", ex.GetType().Name);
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

            if (_channels.Count > 0)
            {
                _logger.LogInformation("Registre des chaînes d'une autre portée : vidé");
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
            // Jamais d'écrasement silencieux : le fichier illisible est mis de côté.
            _logger.LogError("Registre des chaînes illisible ({ErrorType}) : mis de côté, registre vide.", ex.GetType().Name);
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

/// <summary>Registres des chaînes, un par emplacement (<c>channels-sNN.json</c>).</summary>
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
    /// <param name="applicationPaths">Chemins de l'application.</param>
    /// <param name="logger">Journal.</param>
    /// <param name="slots">Emplacements (portée courante de chaque registre).</param>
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

    /// <summary>Gets a value indicating whether les registres sont liés à la portée de leur emplacement.</summary>
    internal bool IsScopeBound => _scopeOf is not null;

    /// <summary>
    /// Registre d'un emplacement (chargé à la demande).
    /// </summary>
    /// <param name="slot">Emplacement.</param>
    /// <returns>Le registre.</returns>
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

    /// <summary>Supprime le registre d'un emplacement libéré (le prochain occupant n'hérite de rien).</summary>
    /// <param name="slot">Emplacement.</param>
    /// <param name="cancellationToken">Annulation.</param>
    /// <returns>Vrai si le fichier n'existe plus.</returns>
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
