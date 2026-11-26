using System;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Caching;

namespace Jellyfin.Plugin.Odysee.Playback;

/// <summary>Probe result kept for a claim.</summary>
/// <param name="SdHash">Fingerprint of the probed file (an <c>sd_hash</c> is immutable).</param>
/// <param name="Codecs">Codecs read.</param>
/// <param name="Size">File size (bytes), if known.</param>
public sealed record CodecRecord(string SdHash, CodecInfo Codecs, long? Size);

/// <summary>
/// Known codecs per claim (ADR-003 §5): JSON under 1 KiB in <c>CachePath/odysee/codecs/</c>, counted in
/// the bounded disk cache (500 MB, ADR-005), with no functional expiry but purged by the LRU policy. One entry
/// per claim; a different <c>sd_hash</c> (replaced file) invalidates it.
/// </summary>
public sealed class CodecStore
{
    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web);

    private readonly DiskCache _cache;
    private readonly ConcurrentDictionary<string, string> _currentSdHash = new(StringComparer.Ordinal);

    /// <summary>
    /// Initializes a new instance of the <see cref="CodecStore"/> class.
    /// </summary>
    /// <param name="cache">Plugin disk cache.</param>
    public CodecStore(DiskCache cache)
    {
        _cache = cache;
    }

    /// <summary>
    /// Reads a claim's entry.
    /// </summary>
    /// <param name="claimId">Claim.</param>
    /// <param name="sdHash">Expected fingerprint (null: last known, no network call).</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The entry, or null.</returns>
    public async Task<CodecRecord?> GetAsync(string claimId, string? sdHash, CancellationToken cancellationToken)
    {
        var entry = await _cache.TryGetAsync(CacheNamespace.Codecs, Key(claimId), cancellationToken).ConfigureAwait(false);
        if (entry is null)
        {
            return null;
        }

        CodecRecord? record;
        try
        {
            record = JsonSerializer.Deserialize<CodecRecord>(entry.Content.Span, _json);
        }
        catch (JsonException)
        {
            _cache.Remove(CacheNamespace.Codecs, Key(claimId));
            return null;
        }

        if (record?.Codecs is null || string.IsNullOrEmpty(record.Codecs.VideoCodec))
        {
            return null;
        }

        sdHash ??= _currentSdHash.TryGetValue(claimId, out var current) ? current : null;
        if (sdHash is not null && !string.Equals(record.SdHash, sdHash, StringComparison.OrdinalIgnoreCase))
        {
            _cache.Remove(CacheNamespace.Codecs, Key(claimId));
            return null;
        }

        return record;
    }

    /// <summary>
    /// Records the result of a successful probe.
    /// </summary>
    /// <param name="claimId">Claim.</param>
    /// <param name="record">Entry.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>A task.</returns>
    public Task SetAsync(string claimId, CodecRecord record, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(record, _json);
        return _cache.SetAsync(CacheNamespace.Codecs, Key(claimId), bytes, "application/json", null, cancellationToken);
    }

    /// <summary>
    /// Notes a claim's current fingerprint (fresh resolution): an entry with a different fingerprint will be ignored and
    /// deleted on the next read.
    /// </summary>
    /// <param name="claimId">Claim.</param>
    /// <param name="sdHash">Current fingerprint.</param>
    public void NoteCurrentSdHash(string claimId, string sdHash)
    {
        if (_currentSdHash.Count >= 1024)
        {
            _currentSdHash.Clear();
        }

        _currentSdHash[claimId] = sdHash;
    }

    /// <summary>
    /// Forgets a claim's entry (replaced file).
    /// </summary>
    /// <param name="claimId">Claim.</param>
    public void Remove(string claimId) => _cache.Remove(CacheNamespace.Codecs, Key(claimId));

    private static string Key(string claimId) => "codec:" + claimId;
}
