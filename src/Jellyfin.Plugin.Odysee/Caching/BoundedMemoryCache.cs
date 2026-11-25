using System;
using Microsoft.Extensions.Caching.Memory;

namespace Jellyfin.Plugin.Odysee.Caching;

/// <summary>Memory cache statistics (ADR-006 §3: entries, estimated size, hits).</summary>
/// <param name="Entries">Number of entries.</param>
/// <param name="EstimatedBytes">Estimated size (sum of declared sizes).</param>
/// <param name="MaxBytes">Size limit.</param>
/// <param name="Hits">Hits.</param>
/// <param name="Misses">Misses.</param>
public sealed record MemoryCacheStats(long Entries, long EstimatedBytes, long MaxBytes, long Hits, long Misses)
{
    /// <summary>Gets the hit rate (0 to 1; 0 if there were no requests).</summary>
    public double HitRate => Hits + Misses == 0 ? 0 : (double)Hits / (Hits + Misses);
}

/// <summary>
/// Memory cache OWNED by the plugin, with a bounded size (audit F11, ADR-005 §4): the host's shared cache is not
/// used. Each entry declares its approximate size and a mandatory lifetime. No authentication data
/// must be placed in it (ADR-004: it stays in the secret store).
/// </summary>
public sealed class BoundedMemoryCache : IDisposable
{
    /// <summary>Minimum size counted per entry (overhead of the entry and its key; security review L6).</summary>
    public const long MinEntryBytes = 64;

    /// <summary>Size cap: 16 MiB (ADR-005 §4).</summary>
    public const long DefaultMaxBytes = 16L * 1024 * 1024;

    private readonly MemoryCache _cache;
    private readonly TimeProvider _timeProvider;
    private readonly long _maxBytes;

    /// <summary>
    /// Initializes a new instance of the <see cref="BoundedMemoryCache"/> class.
    /// </summary>
    /// <param name="maxBytes">Size limit (capped at 16 MiB).</param>
    /// <param name="timeProvider">Clock (null = system).</param>
    public BoundedMemoryCache(long maxBytes = DefaultMaxBytes, TimeProvider? timeProvider = null)
    {
        _maxBytes = Math.Clamp(maxBytes, 1, DefaultMaxBytes);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _cache = new MemoryCache(new MemoryCacheOptions
        {
            SizeLimit = _maxBytes,
            TrackStatistics = true,
            CompactionPercentage = 0.25,
        });
    }

    /// <summary>
    /// Reads a value.
    /// </summary>
    /// <typeparam name="T">Value type.</typeparam>
    /// <param name="key">Key.</param>
    /// <param name="value">Value if present and not expired.</param>
    /// <returns>True if the value is present.</returns>
    public bool TryGet<T>(string key, out T? value)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        if (_cache.TryGetValue(key, out var raw) && raw is Entry<T> entry && entry.ExpiresAt > _timeProvider.GetUtcNow())
        {
            value = entry.Value;
            return true;
        }

        value = default;
        return false;
    }

    /// <summary>
    /// Writes a value. An entry larger than the limit is ignored.
    /// </summary>
    /// <typeparam name="T">Value type.</typeparam>
    /// <param name="key">Key.</param>
    /// <param name="value">Value.</param>
    /// <param name="sizeBytes">Approximate size in bytes (floor of 64 bytes: per-entry overhead).</param>
    /// <param name="timeToLive">Lifetime (strictly positive).</param>
    /// <returns>True if the value is kept.</returns>
    public bool Set<T>(string key, T value, long sizeBytes, TimeSpan timeToLive)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeToLive, TimeSpan.Zero);
        var size = Math.Max(MinEntryBytes, sizeBytes);
        if (size > _maxBytes)
        {
            return false;
        }

        // Expiration checked on read (injectable clock); the native expiration also bounds the real lifetime.
        var entry = new Entry<T>(value, _timeProvider.GetUtcNow() + timeToLive);
        using var cacheEntry = _cache.CreateEntry(key);
        cacheEntry.Value = entry;
        cacheEntry.Size = size;
        cacheEntry.AbsoluteExpirationRelativeToNow = timeToLive;
        return true;
    }

    /// <summary>
    /// Removes an entry.
    /// </summary>
    /// <param name="key">Key.</param>
    public void Remove(string key)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        _cache.Remove(key);
    }

    /// <summary>Clears the cache (administrator "Clear cache" action, ADR-006).</summary>
    public void Clear() => _cache.Clear();

    /// <summary>
    /// Takes a snapshot of the statistics.
    /// </summary>
    /// <returns>The statistics.</returns>
    public MemoryCacheStats Stats()
    {
        var stats = _cache.GetCurrentStatistics();
        return stats is null
            ? new MemoryCacheStats(0, 0, _maxBytes, 0, 0)
            : new MemoryCacheStats(stats.CurrentEntryCount, stats.CurrentEstimatedSize ?? 0, _maxBytes, stats.TotalHits, stats.TotalMisses);
    }

    /// <inheritdoc />
    public void Dispose() => _cache.Dispose();

    private sealed record Entry<T>(T? Value, DateTimeOffset ExpiresAt);
}
