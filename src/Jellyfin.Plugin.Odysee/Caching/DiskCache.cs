using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.Caching;

/// <summary>Espaces fixes du cache disque (ADR-005 §3). Aucun nom de dossier n'est dérivé d'une donnée externe.</summary>
public enum CacheNamespace
{
    /// <summary>Miniatures (<c>images/</c>).</summary>
    Images = 0,

    /// <summary>Résultats de sonde de codec (<c>codecs/</c>).</summary>
    Codecs = 1,
}

/// <summary>Réglages du cache disque.</summary>
public sealed class DiskCacheOptions
{
    /// <summary>Plafond strict : 500 Mo, en octets décimaux (500 000 000), donc inférieur à 500 Mio (ADR-005 §3).</summary>
    public const long CeilingBytes = 500_000_000;

    /// <summary>Plancher du réglage administrateur : 50 Mo.</summary>
    public const long FloorBytes = 50_000_000;

    /// <summary>Gets or sets la limite demandée en Mo (défaut 500, ramenée dans 50 à 500).</summary>
    public int MaxMegabytes { get; set; } = 500;

    /// <summary>Plafond du nombre d'entrées (revue de sécurité L6, F3) : borne le coût des parcours et l'occupation en inodes.</summary>
    public const int DefaultMaxEntries = 20_000;

    /// <summary>Gets or sets le nombre maximal d'entrées (éviction LRU au-delà ; défaut 20 000).</summary>
    public int MaxEntries { get; set; } = DefaultMaxEntries;

    /// <summary>Gets la limite effective en octets, toujours dans [50 Mo, 500 Mo].</summary>
    public long EffectiveMaxBytes => Math.Clamp(MaxMegabytes * 1_000_000L, FloorBytes, CeilingBytes);
}

/// <summary>Entrée lue dans le cache disque.</summary>
/// <param name="Content">Octets.</param>
/// <param name="ContentType">Type de contenu enregistré avec l'entrée.</param>
public sealed record DiskCacheEntry(ReadOnlyMemory<byte> Content, string ContentType);

/// <summary>Statistiques du cache disque (ADR-006 §3).</summary>
/// <param name="Bytes">Octets occupés (entrées validées).</param>
/// <param name="ReservedBytes">Octets réservés par des écritures en cours.</param>
/// <param name="MaxBytes">Limite stricte.</param>
/// <param name="PeakBytes">Plus haute valeur de (validé + réservé) observée : ne dépasse jamais la limite.</param>
/// <param name="Entries">Nombre d'entrées.</param>
/// <param name="ImageEntries">Miniatures.</param>
/// <param name="CodecEntries">Résultats de codec.</param>
/// <param name="Hits">Succès.</param>
/// <param name="Misses">Défauts.</param>
/// <param name="Evictions">Entrées évincées (LRU ou expiration).</param>
/// <param name="TemporaryFilesCleaned">Fichiers <c>.tmp</c> supprimés.</param>
/// <param name="RejectedTooLarge">Écritures refusées car l'entrée dépasse un dixième de la limite.</param>
/// <param name="WriteFailures">Écritures échouées.</param>
public sealed record DiskCacheStats(
    long Bytes,
    long ReservedBytes,
    long MaxBytes,
    long PeakBytes,
    int Entries,
    int ImageEntries,
    int CodecEntries,
    long Hits,
    long Misses,
    long Evictions,
    long TemporaryFilesCleaned,
    long RejectedTooLarge,
    long WriteFailures)
{
    /// <summary>Gets le taux de succès (0 à 1 ; 0 si aucune demande).</summary>
    public double HitRate => Hits + Misses == 0 ? 0 : (double)Hits / (Hits + Misses);
}

/// <summary>
/// Cache disque borné sous <c>IApplicationPaths.CachePath/odysee</c> (ADR-005 §3). Limite stricte (≤ 500 Mo),
/// éviction LRU, expiration, écriture atomique (fichier temporaire puis renommage), purge des fichiers incomplets,
/// verrou par clé et verrou global de comptabilité.
/// </summary>
/// <remarks>
/// Les octets sont RÉSERVÉS sous le verrou global avant l'écriture du fichier temporaire : la somme (validé +
/// réservé) ne dépasse donc jamais la limite, même avec des écritures parallèles. Les noms de fichiers sont des
/// empreintes SHA-256 de l'espace et de la clé : aucune URL ni identifiant n'apparaît sur le disque, et le fichier ne
/// contient que l'en-tête (expiration, type) et les octets fournis. L'appelant ne doit jamais fournir de vidéo, d'URL
/// signée ni de donnée d'authentification.
/// </remarks>
public sealed class DiskCache : IDisposable
{
    /// <summary>Durée de conservation des miniatures par défaut (ADR-005 §3).</summary>
    public static readonly TimeSpan ThumbnailTtl = TimeSpan.FromMinutes(15);

    private const string FileExtension = ".bin";
    private const string TempExtension = ".tmp";
    private const int HeaderFixedSize = 4 + 1 + 8 + 2;
    private const int StripeCount = 64;
    private static readonly byte[] _magic = "ODYC"u8.ToArray();
    private static readonly TimeSpan _staleTemporaryAge = TimeSpan.FromMinutes(10);

    private readonly string _root;
    private readonly TimeProvider _time;
    private readonly ILogger? _logger;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Item> _index = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _lru = new();
    private readonly SortedSet<(long Expiry, string Name)> _expiries = new(new ExpiryComparer());
    private readonly int _maxEntries;
    private readonly HashSet<string> _activeTemporaries = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim[] _keyLocks = Enumerable.Range(0, StripeCount).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private long _maxBytes;
    private long _committed;
    private long _reserved;
    private long _peak;
    private int _inFlight;
    private long _hits;
    private long _misses;
    private long _evictions;
    private long _tempCleaned;
    private long _rejected;
    private long _writeFailures;

    /// <summary>
    /// Initializes a new instance of the <see cref="DiskCache"/> class.
    /// </summary>
    /// <param name="applicationPaths">Chemins de l'application (<c>CachePath</c> résolu à l'exécution).</param>
    /// <param name="options">Réglages.</param>
    /// <param name="logger">Journal.</param>
    /// <param name="timeProvider">Horloge (null = système).</param>
    public DiskCache(IApplicationPaths applicationPaths, DiskCacheOptions options, ILogger<DiskCache> logger, TimeProvider? timeProvider = null)
        : this(RootOf(applicationPaths), ArgumentNullGuard(options).EffectiveMaxBytes, logger, timeProvider, options.MaxEntries)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="DiskCache"/> class (racine et limite explicites ; la limite est
    /// seulement plafonnée à 500 Mo).
    /// </summary>
    /// <param name="root">Dossier racine du cache.</param>
    /// <param name="maxBytes">Limite en octets.</param>
    /// <param name="logger">Journal (facultatif).</param>
    /// <param name="timeProvider">Horloge (null = système).</param>
    /// <param name="maxEntries">Plafond du nombre d'entrées.</param>
    internal DiskCache(string root, long maxBytes, ILogger? logger, TimeProvider? timeProvider, int maxEntries = DiskCacheOptions.DefaultMaxEntries)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxBytes, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxEntries, 0);
        _maxEntries = maxEntries;
        _root = root;
        _maxBytes = Math.Min(maxBytes, DiskCacheOptions.CeilingBytes);
        _logger = logger;
        _time = timeProvider ?? TimeProvider.System;
        Initialize();
    }

    /// <summary>Gets la limite stricte en octets.</summary>
    public long MaxBytes => _maxBytes;

    /// <summary>
    /// Change la limite à chaud (réglage d'administration) : bornée à [50 Mo, 500 Mo], puis éviction (expirées d'abord,
    /// LRU ensuite) jusqu'à ce que le contenu tienne. Les écritures déjà réservées se terminent.
    /// </summary>
    /// <param name="maxMegabytes">Limite demandée en Mo (ramenée dans les bornes).</param>
    public void SetMaxMegabytes(int maxMegabytes)
    {
        var bytes = Math.Clamp(maxMegabytes * 1_000_000L, DiskCacheOptions.FloorBytes, DiskCacheOptions.CeilingBytes);
        lock (_gate)
        {
            _maxBytes = bytes;
            if (!IsDisabled)
            {
                MakeRoomLocked(0);
            }
        }
    }

    /// <summary>Gets le plafond du nombre d'entrées.</summary>
    public int MaxEntries => _maxEntries;

    /// <summary>Gets a value indicating whether gets une valeur indiquant si le cache est désactivé (racine ou sous-dossier lien symbolique, revue de sécurité L6, F5).</summary>
    public bool IsDisabled => DisabledReason is not null;

    /// <summary>Gets la raison de la désactivation (sans chemin complet), ou null.</summary>
    public string? DisabledReason { get; private set; }

    /// <summary>
    /// Lit une entrée. Une entrée absente, expirée ou illisible est un défaut de cache.
    /// </summary>
    /// <param name="ns">Espace.</param>
    /// <param name="key">Clé logique (hachée, jamais écrite telle quelle sur le disque).</param>
    /// <param name="cancellationToken">Annulation.</param>
    /// <returns>L'entrée, ou null.</returns>
    public async Task<DiskCacheEntry?> TryGetAsync(CacheNamespace ns, string key, CancellationToken cancellationToken)
    {
        var name = NameOf(ns, key);
        if (IsDisabled)
        {
            return null;
        }

        lock (_gate)
        {
            if (!_index.TryGetValue(name, out var item))
            {
                _misses++;
                return null;
            }

            if (IsExpired(item))
            {
                RemoveLocked(name, item);
                _evictions++;
                _misses++;
                return null;
            }

            Touch(item); // LRU
        }

        var entry = await ReadAsync(PathOf(ns, name), cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            if (entry is null)
            {
                // Fichier disparu (éviction, DeleteCacheFileTask de Jellyfin) ou illisible : défaut de cache.
                if (_index.TryGetValue(name, out var stale))
                {
                    RemoveLocked(name, stale);
                }

                _misses++;
                return null;
            }

            _hits++;
            return entry;
        }
    }

    /// <summary>
    /// Écrit une entrée de façon atomique. Une entrée de plus d'un dixième de la limite n'est pas conservée.
    /// </summary>
    /// <param name="ns">Espace.</param>
    /// <param name="key">Clé logique.</param>
    /// <param name="content">Octets (jamais de vidéo ni de donnée d'authentification).</param>
    /// <param name="contentType">Type de contenu (≤ 255 caractères).</param>
    /// <param name="timeToLive">Durée de vie ; null = sans expiration (LRU seulement).</param>
    /// <param name="cancellationToken">Annulation.</param>
    /// <returns>Vrai si l'entrée est conservée.</returns>
    public async Task<bool> SetAsync(CacheNamespace ns, string key, ReadOnlyMemory<byte> content, string contentType, TimeSpan? timeToLive, CancellationToken cancellationToken)
    {
        var name = NameOf(ns, key);
        if (IsDisabled)
        {
            return false;
        }

        var gate = _keyLocks[StripeOf(name)];
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await SetCoreAsync(ns, name, content, contentType, timeToLive, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Lit l'entrée, ou la produit UNE seule fois pour des demandes simultanées de la même clé (verrou par clé).
    /// </summary>
    /// <param name="ns">Espace.</param>
    /// <param name="key">Clé logique.</param>
    /// <param name="factory">Production de (octets, type) ; null = rien à mettre en cache.</param>
    /// <param name="timeToLive">Durée de vie ; null = sans expiration.</param>
    /// <param name="cancellationToken">Annulation.</param>
    /// <returns>L'entrée (servie même si elle n'a pas pu être conservée), ou null.</returns>
    public async Task<DiskCacheEntry?> GetOrAddAsync(
        CacheNamespace ns,
        string key,
        Func<CancellationToken, Task<DiskCacheEntry?>> factory,
        TimeSpan? timeToLive,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(factory);
        if (IsDisabled)
        {
            return await factory(cancellationToken).ConfigureAwait(false);
        }

        var cached = await TryGetAsync(ns, key, cancellationToken).ConfigureAwait(false);
        if (cached is not null)
        {
            return cached;
        }

        var name = NameOf(ns, key);
        var gate = _keyLocks[StripeOf(name)];
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Une demande concurrente a pu produire l'entrée pendant l'attente (sans fausser les statistiques).
            var raced = await PeekAsync(ns, name, cancellationToken).ConfigureAwait(false);
            if (raced is not null)
            {
                return raced;
            }

            var produced = await factory(cancellationToken).ConfigureAwait(false);
            if (produced is not null)
            {
                await SetCoreAsync(ns, name, produced.Content, produced.ContentType, timeToLive, cancellationToken).ConfigureAwait(false);
            }

            return produced;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Supprime une entrée.
    /// </summary>
    /// <param name="ns">Espace.</param>
    /// <param name="key">Clé logique.</param>
    public void Remove(CacheNamespace ns, string key)
    {
        var name = NameOf(ns, key);
        lock (_gate)
        {
            if (_index.TryGetValue(name, out var item))
            {
                RemoveLocked(name, item);
            }
        }
    }

    /// <summary>Vide le cache disque (action « Vider le cache », ADR-006). Les écritures en cours se terminent.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            foreach (var (name, item) in _index.ToList())
            {
                RemoveLocked(name, item);
            }
        }
    }

    /// <summary>
    /// Balayage périodique (toutes les 5 min, ADR-005 §3) : expiration, fichiers <c>.tmp</c> abandonnés (plus de
    /// 10 min), recalcul de la taille réelle si l'écart dépasse 1 %.
    /// </summary>
    public void Sweep()
    {
        if (IsDisabled)
        {
            return;
        }

        lock (_gate)
        {
            foreach (var (name, item) in _index.ToList())
            {
                if (IsExpired(item))
                {
                    RemoveLocked(name, item);
                    _evictions++;
                }
            }

            DeleteTemporaries(onlyStale: true);
            if (_inFlight == 0)
            {
                long onDisk = 0;
                foreach (var ns in Enum.GetValues<CacheNamespace>())
                {
                    var dir = DirectoryOf(ns);
                    if (Directory.Exists(dir))
                    {
                        onDisk += new DirectoryInfo(dir).EnumerateFiles("*" + FileExtension).Where(f => f.LinkTarget is null).Sum(f => Align(f.Length));
                    }
                }

                if (Math.Abs(onDisk - _committed) * 100 > Math.Max(_committed, 1))
                {
                    _logger?.LogDebug("Disk cache size drift detected; rebuilding the index");
                    ScanLocked();
                }
            }
        }
    }

    /// <summary>
    /// Prend un instantané des statistiques.
    /// </summary>
    /// <returns>Les statistiques.</returns>
    public DiskCacheStats Stats()
    {
        lock (_gate)
        {
            return new DiskCacheStats(
                _committed,
                _reserved,
                _maxBytes,
                _peak,
                _index.Count,
                _index.Values.Count(i => i.Namespace == CacheNamespace.Images),
                _index.Values.Count(i => i.Namespace == CacheNamespace.Codecs),
                _hits,
                _misses,
                _evictions,
                _tempCleaned,
                _rejected,
                _writeFailures);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        foreach (var keyLock in _keyLocks)
        {
            keyLock.Dispose();
        }
    }

    private static string RootOf(IApplicationPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        return Path.Combine(paths.CachePath, "odysee");
    }

    private static DiskCacheOptions ArgumentNullGuard(DiskCacheOptions options)
        => options ?? throw new ArgumentNullException(nameof(options));

    private static string NamespaceDirectory(CacheNamespace ns) => ns switch
    {
        CacheNamespace.Images => "images",
        CacheNamespace.Codecs => "codecs",
        _ => throw new ArgumentOutOfRangeException(nameof(ns)),
    };

    private static int StripeOf(string name) => (int)(Convert.ToUInt32(name[..8], 16) % StripeCount);

    private static async Task<DiskCacheEntry?> ReadAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            if (new FileInfo(path).LinkTarget is not null)
            {
                return null; // lien symbolique : jamais suivi (F5)
            }

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 4096, useAsync: true);
            var bytes = new byte[stream.Length];
            await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
            return TryParse(bytes, out _, out var type, out var offset)
                ? new DiskCacheEntry(bytes.AsMemory(offset), type)
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool TryParse(ReadOnlySpan<byte> bytes, out long expiryUnixMs, out string contentType, out int payloadOffset)
    {
        expiryUnixMs = 0;
        contentType = string.Empty;
        payloadOffset = 0;
        if (bytes.Length < HeaderFixedSize || !bytes[..4].SequenceEqual(_magic) || bytes[4] != 1)
        {
            return false;
        }

        expiryUnixMs = BinaryPrimitives.ReadInt64LittleEndian(bytes[5..]);
        var typeLength = BinaryPrimitives.ReadUInt16LittleEndian(bytes[13..]);
        if (bytes.Length < HeaderFixedSize + typeLength)
        {
            return false;
        }

        contentType = Encoding.UTF8.GetString(bytes.Slice(HeaderFixedSize, typeLength));
        payloadOffset = HeaderFixedSize + typeLength;
        return true;
    }

    private string DirectoryOf(CacheNamespace ns) => Path.Combine(_root, NamespaceDirectory(ns));

    private string PathOf(CacheNamespace ns, string name) => Path.Combine(DirectoryOf(ns), name + FileExtension);

    private static string NameOf(CacheNamespace ns, string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        _ = NamespaceDirectory(ns);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(NamespaceDirectory(ns) + "\0" + key));
        return Convert.ToHexStringLower(hash);
    }

    private bool IsExpired(Item item)
        => item.ExpiryUnixMs >= 0 && item.ExpiryUnixMs <= _time.GetUtcNow().ToUnixTimeMilliseconds();

    private async Task<DiskCacheEntry?> PeekAsync(CacheNamespace ns, string name, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (!_index.TryGetValue(name, out var item) || IsExpired(item))
            {
                return null;
            }

            Touch(item);
        }

        return await ReadAsync(PathOf(ns, name), cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> SetCoreAsync(CacheNamespace ns, string name, ReadOnlyMemory<byte> content, string contentType, TimeSpan? ttl, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(contentType);
        var typeBytes = Encoding.UTF8.GetBytes(contentType);
        if (typeBytes.Length > 255)
        {
            throw new ArgumentException("content type too long", nameof(contentType));
        }

        var size = Align(HeaderFixedSize + typeBytes.Length + content.Length);
        var expiry = ttl is null ? -1L : _time.GetUtcNow().Add(ttl.Value).ToUnixTimeMilliseconds();
        string? temporary = null;
        var final = PathOf(ns, name);

        lock (_gate)
        {
            if (size > _maxBytes / 10)
            {
                _rejected++;
                return false;
            }

            if (!MakeRoomLocked(size))
            {
                _writeFailures++;
                return false;
            }

            // Réservation AVANT l'écriture : la somme validé + réservé ne dépasse jamais la limite.
            _reserved += size;
            _peak = Math.Max(_peak, _committed + _reserved);
            _inFlight++;
            temporary = final + "." + Guid.NewGuid().ToString("N") + TempExtension;
            _activeTemporaries.Add(temporary);
        }

        var committed = false;
        try
        {
            Directory.CreateDirectory(DirectoryOf(ns));
            var header = new byte[HeaderFixedSize + typeBytes.Length];
            _magic.CopyTo(header, 0);
            header[4] = 1;
            BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(5), expiry);
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(13), (ushort)typeBytes.Length);
            typeBytes.CopyTo(header, HeaderFixedSize);

            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
            {
                await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
                await stream.WriteAsync(content, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
#pragma warning disable CA1849 // Pas d'équivalent asynchrone de Flush(flushToDisk: true) (fsync).
                stream.Flush(flushToDisk: true);
#pragma warning restore CA1849
            }

            // Renommage atomique sur le même système de fichiers.
            File.Move(temporary, final, overwrite: true);
            committed = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.LogWarning("Disk cache write failed ({ExceptionType})", ex.GetType().Name);
        }
        finally
        {
            lock (_gate)
            {
                _reserved -= size;
                _inFlight--;
                _activeTemporaries.Remove(temporary);
                if (committed)
                {
                    if (_index.TryGetValue(name, out var previous))
                    {
                        UnlinkLocked(name, previous); // l'ancien fichier vient d'être remplacé par le renommage
                    }

                    AddLocked(name, new Item(ns, size, expiry));
                }
                else
                {
                    _writeFailures++;
                }
            }

            if (!committed)
            {
                TryDelete(temporary);
            }
        }

        return committed;
    }

    /// <summary>
    /// Évince (expirées d'abord, puis LRU) jusqu'à ce que <paramref name="needed"/> octets et une entrée tiennent. Liste
    /// chaînée (ordre LRU) et ensemble trié (expirations) : aucun tri de l'index sous le verrou global (F3).
    /// </summary>
    private bool MakeRoomLocked(long needed)
    {
        if (Fits(needed))
        {
            return true;
        }

        var nowMs = _time.GetUtcNow().ToUnixTimeMilliseconds();
        while (_expiries.Min is { Name: not null } oldest && oldest.Expiry <= nowMs)
        {
            if (_index.TryGetValue(oldest.Name, out var item) && RemoveLocked(oldest.Name, item))
            {
                _evictions++;
            }
            else
            {
                _expiries.Remove(oldest); // entrée orpheline ou fichier verrouillé : ne pas boucler
            }
        }

        var node = _lru.First;
        while (node is not null && !Fits(needed))
        {
            var next = node.Next;
            if (_index.TryGetValue(node.Value, out var item) && RemoveLocked(node.Value, item))
            {
                _evictions++;
            }

            node = next;
        }

        return Fits(needed);
    }

    private bool Fits(long needed)
        => _committed + _reserved + needed <= _maxBytes
           && (needed == 0 ? _index.Count <= _maxEntries : _index.Count + _inFlight + 1 <= _maxEntries);

    private void AddLocked(string name, Item item)
    {
        item.Node = _lru.AddLast(name);
        _index[name] = item;
        _committed += item.Size;
        if (item.ExpiryUnixMs >= 0)
        {
            _expiries.Add((item.ExpiryUnixMs, name));
        }
    }

    private void UnlinkLocked(string name, Item item)
    {
        if (item.Node?.List is not null)
        {
            _lru.Remove(item.Node);
        }

        if (item.ExpiryUnixMs >= 0)
        {
            _expiries.Remove((item.ExpiryUnixMs, name));
        }

        _index.Remove(name);
        _committed -= item.Size;
    }

    private void Touch(Item item)
    {
        if (item.Node?.List is not null)
        {
            _lru.Remove(item.Node);
            _lru.AddLast(item.Node);
        }
    }

    /// <summary>Taille occupée sur disque : multiple de 4 096 octets supérieur (blocs du système de fichiers, F3).</summary>
    private static long Align(long size) => (size + 4095) / 4096 * 4096;

    private bool RemoveLocked(string name, Item item)
    {
        var path = PathOf(item.Namespace, name);
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Fichier verrouillé : l'entrée reste comptabilisée, la taille réelle ne sera pas sous-estimée.
            return false;
        }

        UnlinkLocked(name, item);
        return true;
    }

    private void Initialize()
    {
        if (IsLink(_root))
        {
            Disable("la racine du cache est un lien symbolique");
            return;
        }

        foreach (var ns in Enum.GetValues<CacheNamespace>())
        {
            var dir = DirectoryOf(ns);
            if (IsLink(dir))
            {
                Disable("un sous-dossier du cache est un lien symbolique");
                return;
            }

            Directory.CreateDirectory(dir);
            if (IsLink(dir))
            {
                Disable("un sous-dossier du cache est un lien symbolique");
                return;
            }
        }

        lock (_gate)
        {
            DeleteTemporaries(onlyStale: false); // purge des fichiers incomplets au démarrage
            ScanLocked();
            // Limite abaissée depuis la dernière exécution : ramener l'occupation sous la limite.
            MakeRoomLocked(0);
        }
    }

    private static bool IsLink(string path)
    {
        try
        {
            return (Directory.Exists(path) || File.Exists(path)) && new FileInfo(path).LinkTarget is not null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true; // illisible : par prudence, traité comme refusé
        }
    }

    private void Disable(string reason)
    {
        DisabledReason = reason;
        _logger?.LogError("Disk cache disabled: {Reason}. Intervention de l'administrateur requise (dossier odysee du cache).", reason);
    }

    private void ScanLocked()
    {
        _index.Clear();
        _lru.Clear();
        _expiries.Clear();
        _committed = 0;
        var found = new List<(string Name, Item Item, DateTime Written)>();
        foreach (var ns in Enum.GetValues<CacheNamespace>())
        {
            var dir = DirectoryOf(ns);
            if (!Directory.Exists(dir))
            {
                continue;
            }

            foreach (var file in new DirectoryInfo(dir).EnumerateFiles("*" + FileExtension))
            {
                if (file.LinkTarget is not null)
                {
                    continue; // lien symbolique : ni lu, ni compté, ni supprimé (F5)
                }

                var name = Path.GetFileNameWithoutExtension(file.Name);
                var expiry = ReadExpiry(file.FullName);
                if (expiry is null)
                {
                    TryDelete(file.FullName); // en-tête illisible : fichier étranger ou corrompu
                    continue;
                }

                found.Add((name, new Item(ns, Align(file.Length), expiry.Value), file.LastWriteTimeUtc));
            }
        }

        foreach (var (name, item, _) in found.OrderBy(f => f.Written))
        {
            AddLocked(name, item);
        }

        _peak = Math.Max(_peak, _committed + _reserved);
    }

    private long? ReadExpiry(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            Span<byte> head = stackalloc byte[HeaderFixedSize];
            return stream.ReadAtLeast(head, HeaderFixedSize, throwOnEndOfStream: false) == HeaderFixedSize
                   && head[..4].SequenceEqual(_magic)
                   && head[4] == 1
                ? BinaryPrimitives.ReadInt64LittleEndian(head[5..])
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void DeleteTemporaries(bool onlyStale)
    {
        var now = _time.GetUtcNow();
        foreach (var ns in Enum.GetValues<CacheNamespace>())
        {
            var dir = DirectoryOf(ns);
            if (!Directory.Exists(dir))
            {
                continue;
            }

            foreach (var file in new DirectoryInfo(dir).EnumerateFiles("*" + TempExtension))
            {
                if (file.LinkTarget is not null)
                {
                    continue;
                }

                if (_activeTemporaries.Contains(file.FullName))
                {
                    continue;
                }

                if (onlyStale && now - new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero) < _staleTemporaryAge)
                {
                    continue;
                }

                if (TryDelete(file.FullName))
                {
                    _tempCleaned++;
                }
            }
        }
    }

    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private sealed class Item
    {
        public Item(CacheNamespace ns, long size, long expiryUnixMs)
        {
            Namespace = ns;
            Size = size;
            ExpiryUnixMs = expiryUnixMs;
        }

        public CacheNamespace Namespace { get; }

        public long Size { get; }

        public long ExpiryUnixMs { get; }

        public LinkedListNode<string>? Node { get; set; }
    }

    private sealed class ExpiryComparer : IComparer<(long Expiry, string Name)>
    {
        public int Compare((long Expiry, string Name) x, (long Expiry, string Name) y)
        {
            var byExpiry = x.Expiry.CompareTo(y.Expiry);
            return byExpiry != 0 ? byExpiry : string.CompareOrdinal(x.Name, y.Name);
        }
    }
}
