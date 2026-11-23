using System;
using Microsoft.Extensions.Caching.Memory;

namespace Jellyfin.Plugin.Odysee.Caching;

/// <summary>Statistiques du cache mémoire (ADR-006 §3 : entrées, taille estimée, succès).</summary>
/// <param name="Entries">Nombre d'entrées.</param>
/// <param name="EstimatedBytes">Taille estimée (somme des tailles déclarées).</param>
/// <param name="MaxBytes">Limite de taille.</param>
/// <param name="Hits">Succès.</param>
/// <param name="Misses">Défauts.</param>
public sealed record MemoryCacheStats(long Entries, long EstimatedBytes, long MaxBytes, long Hits, long Misses)
{
    /// <summary>Gets le taux de succès (0 à 1 ; 0 si aucune demande).</summary>
    public double HitRate => Hits + Misses == 0 ? 0 : (double)Hits / (Hits + Misses);
}

/// <summary>
/// Cache mémoire PROPRE au plugin, à taille bornée (audit F11, ADR-005 §4) : le cache partagé de l'hôte n'est pas
/// utilisé. Chaque entrée déclare sa taille approximative et une durée de vie obligatoire. Aucune donnée
/// d'authentification ne doit y être placée (ADR-004 : elles restent dans le magasin de secrets).
/// </summary>
public sealed class BoundedMemoryCache : IDisposable
{
    /// <summary>Taille minimale comptée par entrée (surcoût de l'entrée et de la clé ; revue de sécurité L6).</summary>
    public const long MinEntryBytes = 64;

    /// <summary>Plafond de taille : 16 Mio (ADR-005 §4).</summary>
    public const long DefaultMaxBytes = 16L * 1024 * 1024;

    private readonly MemoryCache _cache;
    private readonly TimeProvider _timeProvider;
    private readonly long _maxBytes;

    /// <summary>
    /// Initializes a new instance of the <see cref="BoundedMemoryCache"/> class.
    /// </summary>
    /// <param name="maxBytes">Limite de taille (plafonnée à 16 Mio).</param>
    /// <param name="timeProvider">Horloge (null = système).</param>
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
    /// Lit une valeur.
    /// </summary>
    /// <typeparam name="T">Type de la valeur.</typeparam>
    /// <param name="key">Clé.</param>
    /// <param name="value">Valeur si présente et non expirée.</param>
    /// <returns>Vrai si la valeur est présente.</returns>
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
    /// Écrit une valeur. Une entrée plus grande que la limite est ignorée.
    /// </summary>
    /// <typeparam name="T">Type de la valeur.</typeparam>
    /// <param name="key">Clé.</param>
    /// <param name="value">Valeur.</param>
    /// <param name="sizeBytes">Taille approximative en octets (plancher de 64 octets : surcoût d'une entrée).</param>
    /// <param name="timeToLive">Durée de vie (strictement positive).</param>
    /// <returns>Vrai si la valeur est conservée.</returns>
    public bool Set<T>(string key, T value, long sizeBytes, TimeSpan timeToLive)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeToLive, TimeSpan.Zero);
        var size = Math.Max(MinEntryBytes, sizeBytes);
        if (size > _maxBytes)
        {
            return false;
        }

        // Expiration vérifiée à la lecture (horloge injectable) ; l'expiration native borne aussi la durée de vie réelle.
        var entry = new Entry<T>(value, _timeProvider.GetUtcNow() + timeToLive);
        using var cacheEntry = _cache.CreateEntry(key);
        cacheEntry.Value = entry;
        cacheEntry.Size = size;
        cacheEntry.AbsoluteExpirationRelativeToNow = timeToLive;
        return true;
    }

    /// <summary>
    /// Supprime une entrée.
    /// </summary>
    /// <param name="key">Clé.</param>
    public void Remove(string key)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        _cache.Remove(key);
    }

    /// <summary>Vide le cache (action administrateur « Vider le cache », ADR-006).</summary>
    public void Clear() => _cache.Clear();

    /// <summary>
    /// Prend un instantané des statistiques.
    /// </summary>
    /// <returns>Les statistiques.</returns>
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
