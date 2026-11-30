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

/// <summary>Fixed namespaces of the disk cache (ADR-005 §3). No folder name is derived from external data.</summary>
public enum CacheNamespace
{
    /// <summary>Thumbnails (<c>images/</c>).</summary>
    Images = 0,

    /// <summary>Codec probe results (<c>codecs/</c>).</summary>
    Codecs = 1,
}

/// <summary>Disk cache settings.</summary>
public sealed class DiskCacheOptions
{
    /// <summary>Strict cap: 500 MB, in decimal bytes (500,000,000), hence below 500 MiB (ADR-005 §3).</summary>
    public const long CeilingBytes = 500_000_000;

    /// <summary>Floor of the administrator setting: 50 MB.</summary>
    public const long FloorBytes = 50_000_000;

    /// <summary>Gets or sets the requested limit in MB (default 500, clamped to 50 to 500).</summary>
    public int MaxMegabytes { get; set; } = 500;

    /// <summary>Cap on the number of entries (security review L6, F3): bounds the cost of traversals and inode usage.</summary>
    public const int DefaultMaxEntries = 20_000;

    /// <summary>Gets or sets the maximum number of entries (LRU eviction beyond; default 20,000).</summary>
    public int MaxEntries { get; set; } = DefaultMaxEntries;

    /// <summary>Gets the effective limit in bytes, always within [50 MB, 500 MB].</summary>
    public long EffectiveMaxBytes => Math.Clamp(MaxMegabytes * 1_000_000L, FloorBytes, CeilingBytes);
}

/// <summary>Entry read from the disk cache.</summary>
/// <param name="Content">Bytes.</param>
/// <param name="ContentType">Content type stored with the entry.</param>
public sealed record DiskCacheEntry(ReadOnlyMemory<byte> Content, string ContentType);

/// <summary>Disk cache statistics (ADR-006 §3).</summary>
/// <param name="Bytes">Bytes used (committed entries).</param>
/// <param name="ReservedBytes">Bytes reserved by in-progress writes.</param>
/// <param name="MaxBytes">Strict limit.</param>
/// <param name="PeakBytes">Highest observed value of (committed + reserved): never exceeds the limit.</param>
/// <param name="Entries">Number of entries.</param>
/// <param name="ImageEntries">Thumbnails.</param>
/// <param name="CodecEntries">Codec results.</param>
/// <param name="Hits">Hits.</param>
/// <param name="Misses">Misses.</param>
/// <param name="Evictions">Evicted entries (LRU or expiration).</param>
/// <param name="TemporaryFilesCleaned"><c>.tmp</c> files deleted.</param>
/// <param name="RejectedTooLarge">Writes refused because the entry exceeds a tenth of the limit.</param>
/// <param name="WriteFailures">Failed writes.</param>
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
    /// <summary>Gets the hit rate (0 to 1; 0 if there were no requests).</summary>
    public double HitRate => Hits + Misses == 0 ? 0 : (double)Hits / (Hits + Misses);
}

/// <summary>
/// Bounded disk cache under <c>IApplicationPaths.CachePath/odysee</c> (ADR-005 §3). Strict limit (at most 500 MB),
/// LRU eviction, expiration, atomic write (temporary file then rename), purge of incomplete files,
/// per-key lock and global accounting lock.
/// </summary>
/// <remarks>
/// The bytes are RESERVED under the global lock before the temporary file is written: the sum (committed +
/// reserved) therefore never exceeds the limit, even with parallel writes. File names are SHA-256
/// fingerprints of the namespace and key: no URL or identifier appears on disk, and the file only
/// contains the header (expiration, type) and the supplied bytes. The caller must never supply a video, a signed
/// URL or authentication data.
/// </remarks>
public sealed class DiskCache : IDisposable
{
    /// <summary>Default retention time of thumbnails (ADR-005 §3).</summary>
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
    /// <param name="applicationPaths">Application paths (<c>CachePath</c> resolved at runtime).</param>
    /// <param name="options">Settings.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="timeProvider">Clock (null = system).</param>
    public DiskCache(IApplicationPaths applicationPaths, DiskCacheOptions options, ILogger<DiskCache> logger, TimeProvider? timeProvider = null)
        : this(RootOf(applicationPaths), ArgumentNullGuard(options).EffectiveMaxBytes, logger, timeProvider, options.MaxEntries)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="DiskCache"/> class (explicit root and limit; the limit is
    /// only capped at 500 MB).
    /// </summary>
    /// <param name="root">Cache root folder.</param>
    /// <param name="maxBytes">Limit in bytes.</param>
    /// <param name="logger">Logger (optional).</param>
    /// <param name="timeProvider">Clock (null = system).</param>
    /// <param name="maxEntries">Cap on the number of entries.</param>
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

    /// <summary>Gets the strict limit in bytes.</summary>
    public long MaxBytes => _maxBytes;

    /// <summary>
    /// Changes the limit live (administration setting): clamped to [50 MB, 500 MB], then eviction (expired first,
    /// LRU next) until the content fits. Writes already reserved complete.
    /// </summary>
    /// <param name="maxMegabytes">Requested limit in MB (clamped into the bounds).</param>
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

    /// <summary>Gets the cap on the number of entries.</summary>
    public int MaxEntries => _maxEntries;

    /// <summary>Gets a value indicating whether the cache is disabled (root or sub-folder is a symbolic link, security review L6, F5).</summary>
    public bool IsDisabled => DisabledReason is not null;

    /// <summary>Gets the reason for the deactivation (without full path), or null.</summary>
    public string? DisabledReason { get; private set; }

    /// <summary>
    /// Reads an entry. A missing, expired or unreadable entry is a cache miss.
    /// </summary>
    /// <param name="ns">Namespace.</param>
    /// <param name="key">Logical key (hashed, never written as is to disk).</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The entry, or null.</returns>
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
                // File gone (eviction, Jellyfin's DeleteCacheFileTask) or unreadable: cache miss.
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
    /// Writes an entry atomically. An entry larger than a tenth of the limit is not kept.
    /// </summary>
    /// <param name="ns">Namespace.</param>
    /// <param name="key">Logical key.</param>
    /// <param name="content">Bytes (never video or authentication data).</param>
    /// <param name="contentType">Content type (at most 255 characters).</param>
    /// <param name="timeToLive">Lifetime; null = no expiration (LRU only).</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>True if the entry is kept.</returns>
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
    /// Reads the entry, or produces it ONLY ONCE for simultaneous requests of the same key (per-key lock).
    /// </summary>
    /// <param name="ns">Namespace.</param>
    /// <param name="key">Logical key.</param>
    /// <param name="factory">Producer of (bytes, type); null = nothing to cache.</param>
    /// <param name="timeToLive">Lifetime; null = no expiration.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The entry (served even if it could not be kept), or null.</returns>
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
            // A concurrent request may have produced the entry during the wait (without skewing the statistics).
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
    /// Removes an entry.
    /// </summary>
    /// <param name="ns">Namespace.</param>
    /// <param name="key">Logical key.</param>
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

    /// <summary>Clears the disk cache ("Clear cache" action, ADR-006). In-progress writes complete.</summary>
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
    /// Periodic sweep (every 5 min, ADR-005 §3): expiration, abandoned <c>.tmp</c> files (older than
    /// 10 min), recomputation of the real size if the gap exceeds 1%.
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
    /// Takes a snapshot of the statistics.
    /// </summary>
    /// <returns>The statistics.</returns>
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
                return null; // symbolic link: never followed (F5)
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

            // Reservation BEFORE the write: the sum committed + reserved never exceeds the limit.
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
#pragma warning disable CA1849 // No asynchronous equivalent of Flush(flushToDisk: true) (fsync).
                stream.Flush(flushToDisk: true);
#pragma warning restore CA1849
            }

            // Atomic rename on the same file system.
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
                        UnlinkLocked(name, previous); // the old file has just been replaced by the rename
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
    /// Evicts (expired first, then LRU) until <paramref name="needed"/> bytes and one entry fit. Linked
    /// list (LRU order) and sorted set (expirations): no sorting of the index under the global lock (F3).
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
                _expiries.Remove(oldest); // orphan entry or locked file: do not loop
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

    /// <summary>Size occupied on disk: next multiple of 4,096 bytes (file system blocks, F3).</summary>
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
            // Locked file: the entry stays accounted for, the real size will not be underestimated.
            return false;
        }

        UnlinkLocked(name, item);
        return true;
    }

    private void Initialize()
    {
        if (IsLink(_root))
        {
            Disable("the cache root is a symbolic link");
            return;
        }

        foreach (var ns in Enum.GetValues<CacheNamespace>())
        {
            var dir = DirectoryOf(ns);
            if (IsLink(dir))
            {
                Disable("a cache sub-folder is a symbolic link");
                return;
            }

            Directory.CreateDirectory(dir);
            if (IsLink(dir))
            {
                Disable("a cache sub-folder is a symbolic link");
                return;
            }
        }

        lock (_gate)
        {
            DeleteTemporaries(onlyStale: false); // purge of incomplete files at startup
            ScanLocked();
            // Limit lowered since the last run: bring the occupancy back under the limit.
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
            return true; // unreadable: treated as refused, to be safe
        }
    }

    private void Disable(string reason)
    {
        DisabledReason = reason;
        _logger?.LogError("Disk cache disabled: {Reason}. Administrator intervention required (odysee folder of the cache).", reason);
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
                    continue; // symbolic link: neither read, nor counted, nor deleted (F5)
                }

                var name = Path.GetFileNameWithoutExtension(file.Name);
                var expiry = ReadExpiry(file.FullName);
                if (expiry is null)
                {
                    TryDelete(file.FullName); // unreadable header: foreign or corrupt file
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
