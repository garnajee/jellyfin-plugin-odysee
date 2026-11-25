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

/// <summary>État d'un emplacement de canal privé.</summary>
public enum SlotState
{
    /// <summary>Libre : peut être affecté.</summary>
    Free = 0,

    /// <summary>Affecté à un utilisateur.</summary>
    Assigned,

    /// <summary>Libéré, en attente de purge de ses lignes en base : jamais réaffecté avant la purge.</summary>
    Purging,
}

/// <summary>Instantané d'un emplacement (aucun Id utilisateur en clair).</summary>
/// <param name="Slot">Emplacement.</param>
/// <param name="State">État.</param>
/// <param name="Generation">Génération d'affectation (0 : jamais affecté).</param>
/// <param name="PlaylistId">Playlist « Historique Odysee » du propriétaire, si créée.</param>
public sealed record SlotInfo(int Slot, SlotState State, int Generation, Guid? PlaylistId);

/// <summary>Résultat d'un balayage des propriétaires disparus.</summary>
/// <param name="Released">Emplacements libérés.</param>
/// <param name="Withheld">Libérations retenues (départ massif suspect), 0 sinon.</param>
public sealed record SlotSweep(IReadOnlyList<int> Released, int Withheld);

/// <summary>Release of a slot (it now awaits its purge).</summary>
/// <param name="slot">Released slot.</param>
public sealed class SlotReleasedEventArgs(int slot) : EventArgs
{
    /// <summary>Gets the released slot.</summary>
    public int Slot { get; } = slot;
}

/// <summary>Affectation d'un emplacement.</summary>
/// <param name="slot">Emplacement affecté.</param>
public sealed class SlotAssignedEventArgs(int slot) : EventArgs
{
    /// <summary>Gets l'emplacement affecté.</summary>
    public int Slot { get; } = slot;
}

/// <summary>
/// Magasin persistant des emplacements de canaux privés (ADR-002 §9) : <c>DataPath/odysee/slots.json</c> en 0600,
/// écriture atomique. Les propriétaires y sont des empreintes HMAC (clé <c>slots</c> du magasin de clés), jamais
/// des Id en clair. Chaque affectation tire au hasard une nouvelle génération de l'emplacement, qui entre dans tous les Id externes
/// (<see cref="ItemIdentity.SlotScope"/>) : un nouvel occupant n'hérite d'aucune ligne de l'ancien, même si la purge a
/// échoué. Un emplacement libéré passe par l'état <see cref="SlotState.Purging"/> et n'est réaffecté qu'après la purge.
/// </summary>
public sealed class UserSlotStore : IPrivateChannelStatus
{
    /// <summary>Nom de la clé des emplacements (noms de fournisseur et empreintes).</summary>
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
    private readonly long[] _epochs = new long[ItemIdentity.MaxSlots];
    private Entry[]? _slots;
    private byte[]? _key;
    private string[]? _names;
    private List<string>? _storedNames;
    private bool _keyChecked;

    /// <summary>
    /// Initializes a new instance of the <see cref="UserSlotStore"/> class.
    /// </summary>
    /// <param name="keys">Magasin de clés.</param>
    /// <param name="paths">Chemins du serveur.</param>
    /// <param name="configuration">Configuration (capacité).</param>
    /// <param name="logger">Journal.</param>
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

        // Époque de cache initiale tirée de l'horloge : une époque déjà vue avant un redémarrage (fichier de cache de
        // 3 h encore frais) n'est jamais réutilisée.
        var start = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Array.Fill(_epochs, start);
    }

    /// <summary>Raised when un emplacement vient d'être affecté (hors verrou).</summary>
    public event EventHandler<SlotAssignedEventArgs>? SlotAssigned;

    /// <summary>Raised when a slot has just been released by an explicit action (user disabled, deleted, or admin release),
    /// outside the lock: the maintenance purges it without waiting for its period.</summary>
    public event EventHandler<SlotReleasedEventArgs>? SlotReleased;

    /// <summary>Gets a value indicating whether la clé des emplacements est chargée.</summary>
    public bool IsAvailable => EnsureKey() is not null;

    /// <summary>
    /// Gets a value indicating whether les noms de fournisseur enregistrés dans le magasin sont complets (repli quand la
    /// clé est illisible : les canaux et leurs éléments restent reconnus, interdits à tous).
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

    /// <summary>Gets la capacité courante (emplacements affectables), bornée à [2, 32].</summary>
    public int Capacity => Math.Clamp(_capacity(), ConfigurationValidator.MinUserChannelSlots, ItemIdentity.MaxSlots);

    /// <summary>
    /// Nom de fournisseur d'un emplacement. Clé indisponible : nom de repli fixe, jamais « Odysee » (le canal est alors
    /// désactivé pour tous).
    /// </summary>
    /// <param name="slot">Emplacement.</param>
    /// <returns>Le nom.</returns>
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
                // Clé illisible : noms enregistrés (jamais de nom de repli tant qu'ils existent : un canal sans
                // fournisseur est effacé par la tâche de l'hôte après l'analyse de la médiathèque).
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
    /// Emplacement d'un utilisateur, sans affectation.
    /// </summary>
    /// <param name="userId">Utilisateur.</param>
    /// <returns>L'emplacement, ou null.</returns>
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
    /// Emplacement d'un utilisateur ; affecte le premier emplacement libre (sous la capacité) s'il n'en a pas.
    /// </summary>
    /// <param name="userId">Utilisateur existant.</param>
    /// <returns>L'emplacement, ou null (pool plein, clé indisponible, magasin non enregistré).</returns>
    public int? GetOrAssign(Guid userId) => GetOrAssign(userId, null);

    /// <summary>
    /// Emplacement d'un utilisateur ; s'il n'en a pas, affecte le premier emplacement libre (sous la capacité) accepté
    /// par <paramref name="allowed"/>. Échec fermé (revue sécurité v0.2, M1) : génération tirée au hasard à chaque
    /// affectation ; emplacement dont le canal contient encore des lignes (<see cref="LeftoverProbe"/>) repassé en purge
    /// au lieu d'être affecté ; magasin non enregistré : affectation annulée (sinon, après un redémarrage, l'utilisateur
    /// suivant recevrait la même portée et hériterait des lignes).
    /// </summary>
    /// <param name="userId">Utilisateur existant.</param>
    /// <param name="allowed">Emplacements acceptables (politique de canaux de l'utilisateur), null : tous.</param>
    /// <returns>L'emplacement, ou null.</returns>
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

            // Sonde hors verrou (requête en base) : des lignes d'un occupant précédent (purge manquée, magasin restauré)
            // font repasser l'emplacement en purge. Sonde en échec (base pas prête) : aucune affectation, nouvel essai à
            // la requête suivante.
            bool leftovers;
            try
            {
                leftovers = LeftoverProbe?.Invoke(candidate) ?? false;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogWarning("Canal Odysee privé : contrôle des lignes de l'emplacement {Slot} en échec ({ErrorType}) ; aucune affectation", candidate, ex.GetType().Name);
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
                    _logger.LogWarning("Canal Odysee privé : l'emplacement libre {Slot} contient encore des lignes ; purge avant toute affectation", candidate);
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
                    _logger.LogError("Canal Odysee privé : affectation de l'emplacement {Slot} annulée (magasin non enregistré)", candidate);
                    return null;
                }
            }

            _logger.LogInformation("Canal Odysee privé : emplacement {Slot} affecté", candidate);
            SlotAssigned?.Invoke(this, new SlotAssignedEventArgs(candidate));
            return candidate;
        }

        return null;
    }

    /// <summary>
    /// Gets or sets la sonde des lignes restantes d'un emplacement (vrai : son canal contient encore des éléments en
    /// base). Branchée par la maintenance des canaux privés ; null : aucune sonde (tests).
    /// </summary>
    internal Func<int, bool>? LeftoverProbe { get; set; }

    /// <summary>
    /// Générations connues d'un emplacement : la courante, puis les précédentes (au plus 16), pour le recensement de la
    /// clé d'identité (une purge manquée laisse des lignes d'une génération antérieure).
    /// </summary>
    /// <param name="slot">Emplacement.</param>
    /// <returns>Les générations, la courante d'abord (vide si jamais affecté).</returns>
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
    /// Indique si l'utilisateur est le propriétaire de l'emplacement.
    /// </summary>
    /// <param name="slot">Emplacement.</param>
    /// <param name="userId">Utilisateur.</param>
    /// <returns>Vrai si propriétaire.</returns>
    public bool IsOwner(int slot, Guid userId) => userId != Guid.Empty && FindSlot(userId) == slot;

    /// <summary>
    /// Génération d'affectation d'un emplacement (0 s'il n'a jamais été affecté).
    /// </summary>
    /// <param name="slot">Emplacement.</param>
    /// <returns>La génération.</returns>
    public int Generation(int slot)
    {
        lock (_lock)
        {
            return Slots()[slot].Generation;
        }
    }

    /// <summary>
    /// Portée d'identité d'un emplacement affecté (null s'il ne l'est pas ou si la clé des emplacements est illisible).
    /// </summary>
    /// <param name="slot">Emplacement.</param>
    /// <returns>La portée.</returns>
    public string? Scope(int slot)
    {
        if (!IsAvailable)
        {
            // Clé illisible : aucune portée, donc aucun élément authentique (lecture refusée, échec fermé).
            return null;
        }

        lock (_lock)
        {
            var entry = Slots()[slot];
            return entry.State == SlotState.Assigned ? ItemIdentity.SlotScope(slot, entry.Generation) : null;
        }
    }

    /// <summary>
    /// Époque de cache d'un emplacement (clé <c>IHasCacheKey</c>) : l'incrémenter force un listage frais de tous ses
    /// dossiers au prochain accès.
    /// </summary>
    /// <param name="slot">Emplacement.</param>
    /// <returns>L'époque.</returns>
    public long CacheEpoch(int slot) => Interlocked.Read(ref _epochs[slot]);

    /// <summary>
    /// Incrémente l'époque de cache d'un emplacement.
    /// </summary>
    /// <param name="slot">Emplacement.</param>
    public void BumpCacheEpoch(int slot) => Interlocked.Increment(ref _epochs[slot]);

    /// <summary>Instantané de tous les emplacements.</summary>
    /// <returns>Les emplacements.</returns>
    public IReadOnlyList<SlotInfo> Snapshot()
    {
        lock (_lock)
        {
            return Slots().Select((e, i) => new SlotInfo(i, e.State, e.Generation, e.Playlist)).ToList();
        }
    }

    /// <summary>
    /// Emplacement dont la playlist d'historique a cet Id.
    /// </summary>
    /// <param name="playlistId">Id d'un élément.</param>
    /// <returns>L'emplacement, ou null.</returns>
    public int? SlotOfPlaylist(Guid playlistId)
    {
        if (playlistId == Guid.Empty)
        {
            return null;
        }

        lock (_lock)
        {
            var index = Array.FindIndex(Slots(), e => e.Playlist == playlistId);
            return index < 0 ? null : index;
        }
    }

    /// <summary>
    /// Mémorise la playlist d'historique d'un emplacement affecté.
    /// </summary>
    /// <param name="slot">Emplacement.</param>
    /// <param name="playlistId">Playlist (null : oubliée).</param>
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
    /// Libère l'emplacement d'un utilisateur (suppression de l'utilisateur) : il passe en attente de purge.
    /// </summary>
    /// <param name="userId">Utilisateur.</param>
    /// <returns>L'emplacement libéré, ou null.</returns>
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
    /// Libère les emplacements dont le propriétaire n'est plus un utilisateur existant (balayage périodique, au cas où
    /// l'événement de suppression aurait été manqué). Échec fermé (revue v0.2, F3) : la liste des utilisateurs est lue
    /// SOUS le verrou (aucune affectation concurrente ne peut la précéder) ; liste vide (hôte pas prêt), clé
    /// indisponible ou départ massif (plus de max(2, 25 %) des emplacements affectés) : rien n'est libéré.
    /// </summary>
    /// <param name="existingUsers">Lecture des utilisateurs existants (appelée sous le verrou).</param>
    /// <returns>Les emplacements libérés et le nombre de libérations retenues.</returns>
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
    /// Termine la purge d'un emplacement : il redevient libre.
    /// </summary>
    /// <param name="slot">Emplacement.</param>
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

        _logger.LogInformation("Canal Odysee privé : emplacement {Slot} libéré par un administrateur", slot);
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

    // Génération tirée au hasard (jamais +1) : un magasin perdu ou restauré ne redonne pas la portée d'un occupant
    // précédent. Distincte de la courante et des précédentes connues.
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
        _logger.LogInformation("Canal Odysee privé : emplacement {Slot} libéré, purge en attente", slot);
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
                    _logger.LogError("Clé des canaux Odysee privés illisible ({Status}) : canaux désactivés", result.Status);
                }
                else if (!existed && File.Exists(_path))
                {
                    // Clé perdue alors que des emplacements existent : les empreintes ne correspondent plus. Tous les
                    // emplacements passent en purge, avec une génération neuve (jamais d'héritage de lignes).
                    _logger.LogWarning("Clé des canaux Odysee privés recréée : tous les emplacements sont réinitialisés");
                    ResetAllLocked();
                }
                else if (existed && !File.Exists(_path))
                {
                    // Magasin disparu (suppression, restauration partielle) alors que la clé existe : les générations
                    // repartiraient de 1, donc les mêmes Id que le premier occupant, dont les lignes peuvent être en base.
                    _logger.LogWarning("Magasin des canaux Odysee privés absent : tous les emplacements sont réinitialisés");
                    Slots();
                    ResetAllLocked();
                }
                else if (!existed)
                {
                    // Première clé : magasin vide écrit tout de suite, pour qu'un redémarrage avant toute affectation
                    // ne soit pas pris pour un magasin disparu.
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

            var state = JsonSerializer.Deserialize<State>(File.ReadAllBytes(_path)) ?? throw new JsonException("vide");
            _storedNames = state.Names;
            foreach (var stored in state.Slots ?? new List<StoredSlot>())
            {
                if (stored.Slot is < 0 or >= ItemIdentity.MaxSlots || stored.Generation < 0)
                {
                    throw new JsonException("emplacement invalide");
                }

                var entry = slots[stored.Slot];
                entry.Generation = stored.Generation;
                entry.State = stored.State;
                entry.Owner = stored.State == SlotState.Assigned ? stored.Owner : null;
                entry.Playlist = stored.Playlist;
                entry.History = (stored.History ?? new List<int>()).Where(g => g > 0).Distinct().Take(MaxHistory).ToList();
                if (entry.State == SlotState.Assigned && (entry.Owner is not { Length: ItemIdentity.ExternalIdLength } || entry.Generation < 1))
                {
                    throw new JsonException("propriétaire invalide");
                }
            }

            return slots;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // Jamais de redistribution silencieuse (fuite : un utilisateur recevrait le canal d'un autre) : le fichier
            // est mis de côté, tous les emplacements passent en purge avec une génération neuve.
            _logger.LogError("Magasin des canaux Odysee privés illisible ({ErrorType}) : emplacements réinitialisés", ex.GetType().Name);
            try
            {
                File.Move(_path, _path + ".corrupt", overwrite: true);
            }
            catch (Exception moveEx) when (moveEx is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning("Magasin illisible non déplacé ({ErrorType})", moveEx.GetType().Name);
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
            _logger.LogError("Magasin des canaux Odysee privés non enregistré ({ErrorType})", ex.GetType().Name);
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
