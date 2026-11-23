using System;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Caching;

namespace Jellyfin.Plugin.Odysee.Playback;

/// <summary>Résultat de sonde conservé pour un claim.</summary>
/// <param name="SdHash">Empreinte du fichier sondé (un <c>sd_hash</c> est immuable).</param>
/// <param name="Codecs">Codecs lus.</param>
/// <param name="Size">Taille du fichier (octets), si connue.</param>
public sealed record CodecRecord(string SdHash, CodecInfo Codecs, long? Size);

/// <summary>
/// Codecs connus par claim (ADR-003 §5) : JSON de moins de 1 Kio sous <c>CachePath/odysee/codecs/</c>, compté dans
/// le cache disque borné (500 Mo, ADR-005), sans expiration fonctionnelle mais purgé par la politique LRU. Une entrée
/// par claim ; un <c>sd_hash</c> différent (fichier remplacé) l'invalide.
/// </summary>
public sealed class CodecStore
{
    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web);

    private readonly DiskCache _cache;
    private readonly ConcurrentDictionary<string, string> _currentSdHash = new(StringComparer.Ordinal);

    /// <summary>
    /// Initializes a new instance of the <see cref="CodecStore"/> class.
    /// </summary>
    /// <param name="cache">Cache disque du plugin.</param>
    public CodecStore(DiskCache cache)
    {
        _cache = cache;
    }

    /// <summary>
    /// Lit l'entrée d'un claim.
    /// </summary>
    /// <param name="claimId">Claim.</param>
    /// <param name="sdHash">Empreinte attendue (null : dernière connue, sans appel réseau).</param>
    /// <param name="cancellationToken">Annulation.</param>
    /// <returns>L'entrée, ou null.</returns>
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
    /// Enregistre le résultat d'une sonde réussie.
    /// </summary>
    /// <param name="claimId">Claim.</param>
    /// <param name="record">Entrée.</param>
    /// <param name="cancellationToken">Annulation.</param>
    /// <returns>Une tâche.</returns>
    public Task SetAsync(string claimId, CodecRecord record, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(record, _json);
        return _cache.SetAsync(CacheNamespace.Codecs, Key(claimId), bytes, "application/json", null, cancellationToken);
    }

    /// <summary>
    /// Note l'empreinte courante d'un claim (résolution fraîche) : une entrée d'une autre empreinte sera ignorée et
    /// supprimée à la prochaine lecture.
    /// </summary>
    /// <param name="claimId">Claim.</param>
    /// <param name="sdHash">Empreinte courante.</param>
    public void NoteCurrentSdHash(string claimId, string sdHash)
    {
        if (_currentSdHash.Count >= 1024)
        {
            _currentSdHash.Clear();
        }

        _currentSdHash[claimId] = sdHash;
    }

    /// <summary>
    /// Oublie l'entrée d'un claim (fichier remplacé).
    /// </summary>
    /// <param name="claimId">Claim.</param>
    public void Remove(string claimId) => _cache.Remove(CacheNamespace.Codecs, Key(claimId));

    private static string Key(string claimId) => "codec:" + claimId;
}
