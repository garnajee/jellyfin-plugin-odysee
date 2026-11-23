using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Caching;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Caching;

/// <summary>ADR-005 V6 et V7 : cache disque (limite stricte, LRU, expiration, atomicité, concurrence).</summary>
public sealed class DiskCacheTests : IDisposable
{
    private static readonly byte[] _png = [0x89, 0x50, 0x4E, 0x47, 1, 2, 3];

    private readonly string _root = Path.Combine(Path.GetTempPath(), "odysee-cache-" + Guid.NewGuid().ToString("N"));
    private readonly FixedTimeProvider _time = new(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));
    private readonly List<DiskCache> _caches = [];

    public void Dispose()
    {
        foreach (var cache in _caches)
        {
            cache.Dispose();
        }

        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void Options_AreClampedBetween50And500Mb_AndDefaultIs500()
    {
        Assert.Equal(500_000_000, new DiskCacheOptions().EffectiveMaxBytes);
        Assert.Equal(500_000_000, new DiskCacheOptions { MaxMegabytes = 600 }.EffectiveMaxBytes); // V7
        Assert.Equal(500_000_000, new DiskCacheOptions { MaxMegabytes = int.MaxValue }.EffectiveMaxBytes);
        Assert.Equal(50_000_000, new DiskCacheOptions { MaxMegabytes = 10 }.EffectiveMaxBytes);
        Assert.Equal(50_000_000, new DiskCacheOptions { MaxMegabytes = -5 }.EffectiveMaxBytes);
        Assert.Equal(200_000_000, new DiskCacheOptions { MaxMegabytes = 200 }.EffectiveMaxBytes);
    }

    [Fact]
    public void InternalLimit_IsCappedAt500Mb()
        => Assert.Equal(500_000_000, Create(maxBytes: 5_000_000_000).MaxBytes);

    [Fact]
    public void PublicConstructor_UsesCachePathSlashOdysee_ResolvedAtRuntime()
    {
        var paths = DispatchProxy.Create<IApplicationPaths, PathsProxy>();
        ((PathsProxy)(object)paths).CachePath = _root;
        using var cache = new DiskCache(paths, new DiskCacheOptions { MaxMegabytes = 600 }, NullLogger<DiskCache>.Instance, _time);
        Assert.Equal(500_000_000, cache.MaxBytes);
        Assert.True(Directory.Exists(Path.Combine(_root, "odysee", "images")));
        Assert.True(Directory.Exists(Path.Combine(_root, "odysee", "codecs")));
    }

    [Fact]
    public async Task RoundTrip_KeepsContentAndContentType_AndSurvivesRestart()
    {
        var cache = Create();
        Assert.True(await cache.SetAsync(CacheNamespace.Images, "k", _png, "image/png", DiskCache.ThumbnailTtl, default));
        var hit = await cache.TryGetAsync(CacheNamespace.Images, "k", default);
        Assert.NotNull(hit);
        Assert.Equal(_png, hit.Content.ToArray());
        Assert.Equal("image/png", hit.ContentType);

        var restarted = Create();
        var again = await restarted.TryGetAsync(CacheNamespace.Images, "k", default);
        Assert.NotNull(again);
        Assert.Equal("image/png", again.ContentType);
        Assert.Equal(1, restarted.Stats().Entries);
        Assert.Null(await restarted.TryGetAsync(CacheNamespace.Codecs, "k", default)); // espaces distincts
    }

    [Fact]
    public async Task FileNames_AndContents_NeverContainTheKey()
    {
        var cache = Create();
        const string Key = "https://cdn.example.com/thumb.png?token=SECRET-rss_sig-hash77";
        await cache.SetAsync(CacheNamespace.Images, Key, _png, "image/png", null, default);
        var files = Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).ToList();
        Assert.Single(files);
        Assert.Matches("^[0-9a-f]{64}\\.bin$", Path.GetFileName(files[0]));
        Assert.DoesNotContain("SECRET", files[0], StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET", System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(files[0])), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Thumbnail_Expires_After15Minutes()
    {
        var cache = Create();
        await cache.SetAsync(CacheNamespace.Images, "k", _png, "image/png", DiskCache.ThumbnailTtl, default);
        _time.Now += TimeSpan.FromMinutes(14) + TimeSpan.FromSeconds(59);
        Assert.NotNull(await cache.TryGetAsync(CacheNamespace.Images, "k", default));
        _time.Now += TimeSpan.FromSeconds(1);
        Assert.Null(await cache.TryGetAsync(CacheNamespace.Images, "k", default));
        Assert.Equal(0, cache.Stats().Entries);
        Assert.Equal(0, cache.Stats().Bytes);
        Assert.Empty(Directory.EnumerateFiles(_root, "*.bin", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task EntryWithoutTtl_NeverExpires_AndExpiryIsKeptAcrossRestart()
    {
        var cache = Create();
        await cache.SetAsync(CacheNamespace.Codecs, "forever", _png, "application/octet-stream", null, default);
        await cache.SetAsync(CacheNamespace.Images, "short", _png, "image/png", TimeSpan.FromMinutes(1), default);
        _time.Now += TimeSpan.FromDays(365);
        var restarted = Create();
        Assert.NotNull(await restarted.TryGetAsync(CacheNamespace.Codecs, "forever", default));
        Assert.Null(await restarted.TryGetAsync(CacheNamespace.Images, "short", default));
    }

    [Fact]
    public async Task Eviction_IsLeastRecentlyUsed()
    {
        var cache = Create(maxBytes: 40_960); // 10 entrées de 4 096 octets (taille arrondie, F3)
        var payload = new byte[900];
        for (var i = 0; i < 10; i++)
        {
            Assert.True(await cache.SetAsync(CacheNamespace.Images, "k" + i, payload, "image/png", null, default));
        }

        Assert.Equal(10, cache.Stats().Entries);
        Assert.NotNull(await cache.TryGetAsync(CacheNamespace.Images, "k0", default)); // k0 devient le plus récent
        Assert.True(await cache.SetAsync(CacheNamespace.Images, "k10", payload, "image/png", null, default));

        Assert.NotNull(await cache.TryGetAsync(CacheNamespace.Images, "k0", default));
        Assert.Null(await cache.TryGetAsync(CacheNamespace.Images, "k1", default)); // le plus ancien non consulté
        Assert.NotNull(await cache.TryGetAsync(CacheNamespace.Images, "k2", default));
        Assert.NotNull(await cache.TryGetAsync(CacheNamespace.Images, "k10", default));
        Assert.True(cache.Stats().Bytes <= 40_960);
        Assert.Equal(1, cache.Stats().Evictions);
    }

    [Fact]
    public async Task ExpiredEntries_AreEvictedBeforeLiveOnes()
    {
        var cache = Create(maxBytes: 40_960);
        var payload = new byte[900];
        await cache.SetAsync(CacheNamespace.Images, "old-but-live", payload, "image/png", null, default);
        for (var i = 0; i < 8; i++)
        {
            await cache.SetAsync(CacheNamespace.Images, "short" + i, payload, "image/png", TimeSpan.FromMinutes(1), default);
        }

        _time.Now += TimeSpan.FromMinutes(2);
        await cache.SetAsync(CacheNamespace.Images, "new1", payload, "image/png", null, default);
        await cache.SetAsync(CacheNamespace.Images, "new2", payload, "image/png", null, default);
        Assert.NotNull(await cache.TryGetAsync(CacheNamespace.Images, "old-but-live", default));
    }

    [Fact]
    public async Task EntryLargerThanATenthOfTheLimit_IsNotCached()
    {
        var cache = Create(maxBytes: 100_000);
        Assert.False(await cache.SetAsync(CacheNamespace.Images, "big", new byte[10_001], "image/png", null, default));
        Assert.Equal(0, cache.Stats().Entries);
        Assert.Equal(1, cache.Stats().RejectedTooLarge);
        Assert.Empty(Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Overwrite_ReplacesEntry_AndKeepsAccountingExact()
    {
        var cache = Create(maxBytes: 100_000);
        await cache.SetAsync(CacheNamespace.Images, "k", new byte[500], "image/png", null, default);
        await cache.SetAsync(CacheNamespace.Images, "k", new byte[800], "image/webp", null, default);
        var stats = cache.Stats();
        Assert.Equal(1, stats.Entries);
        Assert.Equal(DiskSize(), stats.Bytes);
        Assert.Equal("image/webp", (await cache.TryGetAsync(CacheNamespace.Images, "k", default))!.ContentType);
    }

    [Fact]
    public async Task ParallelWriters_NeverExceedTheStrictLimit()
    {
        const long Limit = 200_000;
        var cache = Create(maxBytes: Limit);
        long maxObserved = 0;
        using var stop = new CancellationTokenSource();
        var monitor = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                // Taille réelle sur le disque, fichiers temporaires compris.
                var onDisk = Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).Sum(SafeLength);
                Interlocked.Exchange(ref maxObserved, Math.Max(Interlocked.Read(ref maxObserved), onDisk));
                await Task.Delay(1);
            }
        });

        var writers = Enumerable.Range(0, 16).Select(w => Task.Run(async () =>
        {
            var payload = new byte[9_000];
            for (var i = 0; i < 60; i++)
            {
                await cache.SetAsync(CacheNamespace.Images, "w" + w + "-" + (i % 20), payload, "image/png", null, default);
                await cache.TryGetAsync(CacheNamespace.Images, "w" + ((w + 1) % 16) + "-" + (i % 20), default);
            }
        })).ToList();
        await Task.WhenAll(writers);
        await stop.CancelAsync();
        await monitor;

        var stats = cache.Stats();
        Assert.True(stats.PeakBytes <= Limit, "peak " + stats.PeakBytes);
        Assert.True(Interlocked.Read(ref maxObserved) <= Limit, "observed on disk " + maxObserved);
        Assert.True(stats.Bytes <= Limit);
        Assert.Equal(0, stats.ReservedBytes);
        Assert.Equal(DiskSize(), stats.Bytes); // comptabilité exacte
        Assert.Empty(Directory.EnumerateFiles(_root, "*.tmp", SearchOption.AllDirectories));
        Assert.True(stats.Evictions > 0);
    }

    [Fact]
    public async Task SameKeyConcurrentWrites_LeaveOneConsistentEntry()
    {
        var cache = Create(maxBytes: 100_000);
        await Task.WhenAll(Enumerable.Range(0, 12).Select(i => cache.SetAsync(CacheNamespace.Images, "same", new byte[100 + i], "image/png", null, default)));
        Assert.Equal(1, cache.Stats().Entries);
        Assert.Equal(DiskSize(), cache.Stats().Bytes);
        Assert.NotNull(await cache.TryGetAsync(CacheNamespace.Images, "same", default));
    }

    [Fact]
    public async Task GetOrAdd_RunsTheFactoryOnceForConcurrentRequests()
    {
        var cache = Create();
        var calls = 0;
        async Task<DiskCacheEntry?> Factory(CancellationToken ct)
        {
            Interlocked.Increment(ref calls);
            await Task.Delay(50, ct);
            return new DiskCacheEntry(_png, "image/png");
        }

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => cache.GetOrAddAsync(CacheNamespace.Images, "k", Factory, DiskCache.ThumbnailTtl, default)));
        Assert.Equal(1, calls);
        Assert.All(results, r => Assert.Equal(_png, r!.Content.ToArray()));
        Assert.Null(await cache.GetOrAddAsync(CacheNamespace.Images, "none", _ => Task.FromResult<DiskCacheEntry?>(null), null, default));
    }

    [Fact]
    public async Task IncompleteAndForeignFiles_AreCleanedAtStartup()
    {
        var cache = Create();
        await cache.SetAsync(CacheNamespace.Images, "keep", _png, "image/png", null, default);
        var images = Path.Combine(_root, "images");
        File.WriteAllBytes(Path.Combine(images, "abc.1234.tmp"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(_root, "codecs", "def.5678.tmp"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(images, "corrupt.bin"), [1, 2, 3]); // en-tête illisible

        var restarted = Create();
        Assert.Empty(Directory.EnumerateFiles(_root, "*.tmp", SearchOption.AllDirectories));
        Assert.False(File.Exists(Path.Combine(images, "corrupt.bin")));
        Assert.Equal(2, restarted.Stats().TemporaryFilesCleaned);
        Assert.Equal(1, restarted.Stats().Entries);
        Assert.NotNull(await restarted.TryGetAsync(CacheNamespace.Images, "keep", default));
    }

    [Fact]
    public void Sweep_RemovesStaleTemporaryFilesOnly()
    {
        var cache = Create();
        var stale = Path.Combine(_root, "images", "stale.1.tmp");
        var fresh = Path.Combine(_root, "images", "fresh.2.tmp");
        File.WriteAllBytes(stale, [1]);
        File.WriteAllBytes(fresh, [1]);
        File.SetLastWriteTimeUtc(stale, _time.Now.UtcDateTime - TimeSpan.FromMinutes(11));
        File.SetLastWriteTimeUtc(fresh, _time.Now.UtcDateTime - TimeSpan.FromMinutes(1));
        cache.Sweep();
        Assert.False(File.Exists(stale));
        Assert.True(File.Exists(fresh));
    }

    [Fact]
    public async Task Sweep_RemovesExpiredEntries_AndResyncsSizeAfterExternalDeletion()
    {
        var cache = Create(maxBytes: 100_000);
        await cache.SetAsync(CacheNamespace.Images, "short", new byte[500], "image/png", TimeSpan.FromMinutes(1), default);
        await cache.SetAsync(CacheNamespace.Images, "long", new byte[500], "image/png", null, default);
        _time.Now += TimeSpan.FromMinutes(2);
        cache.Sweep();
        Assert.Equal(1, cache.Stats().Entries);

        // Suppression externe (DeleteCacheFileTask de Jellyfin) : traitée comme un défaut de cache.
        foreach (var file in Directory.EnumerateFiles(_root, "*.bin", SearchOption.AllDirectories))
        {
            File.Delete(file);
        }

        Assert.Null(await cache.TryGetAsync(CacheNamespace.Images, "long", default));
        Assert.Equal(0, cache.Stats().Entries);
        Assert.Equal(0, cache.Stats().Bytes);
    }

    [Fact]
    public async Task StartupWithLowerLimit_EvictsDownToTheLimit()
    {
        var big = Create(maxBytes: 100_000);
        for (var i = 0; i < 8; i++)
        {
            await big.SetAsync(CacheNamespace.Images, "k" + i, new byte[9_000], "image/png", null, default);
        }

        var small = Create(maxBytes: 30_000);
        Assert.True(small.Stats().Bytes <= 30_000);
        Assert.Equal(DiskSize(), small.Stats().Bytes);
    }

    [Fact]
    public async Task Clear_EmptiesTheCache()
    {
        var cache = Create();
        await cache.SetAsync(CacheNamespace.Images, "a", _png, "image/png", null, default);
        await cache.SetAsync(CacheNamespace.Codecs, "b", _png, "x/y", null, default);
        cache.Clear();
        Assert.Equal(0, cache.Stats().Entries);
        Assert.Empty(Directory.EnumerateFiles(_root, "*.bin", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Stats_CountHitsMissesAndPerNamespaceEntries()
    {
        var cache = Create();
        await cache.SetAsync(CacheNamespace.Images, "a", _png, "image/png", null, default);
        await cache.SetAsync(CacheNamespace.Codecs, "b", _png, "x/y", null, default);
        await cache.TryGetAsync(CacheNamespace.Images, "a", default);
        await cache.TryGetAsync(CacheNamespace.Images, "a", default);
        await cache.TryGetAsync(CacheNamespace.Images, "absent", default);
        var stats = cache.Stats();
        Assert.Equal(2, stats.Hits);
        Assert.Equal(1, stats.Misses);
        Assert.Equal(2.0 / 3.0, stats.HitRate, 5);
        Assert.Equal(1, stats.ImageEntries);
        Assert.Equal(1, stats.CodecEntries);
        Assert.Equal(DiskSize(), stats.Bytes);
    }

    [Fact]
    public async Task SizeIsRoundedUpToTheNext4096Multiple_SoRealDiskUsageStaysUnderTheLimit()
    {
        var cache = Create();
        await cache.SetAsync(CacheNamespace.Images, "tiny", _png, "image/png", null, default);
        await cache.SetAsync(CacheNamespace.Images, "mid", new byte[4090], "image/png", null, default); // + en-tête > 4 096
        Assert.Equal(4096 + 8192, cache.Stats().Bytes);
        Assert.Equal(DiskSize(), cache.Stats().Bytes);
    }

    [Fact]
    public async Task DefaultEntryCap_Is20000()
    {
        Assert.Equal(20_000, new DiskCacheOptions().MaxEntries);
        Assert.Equal(20_000, Create().MaxEntries);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task EntryCap_EvictsTheLeastRecentlyUsedBeyondTheCap()
    {
        var cache = Create(maxEntries: 5);
        for (var i = 0; i < 5; i++)
        {
            await cache.SetAsync(CacheNamespace.Images, "k" + i, _png, "image/png", null, default);
        }

        Assert.NotNull(await cache.TryGetAsync(CacheNamespace.Images, "k0", default));
        for (var i = 5; i < 8; i++)
        {
            await cache.SetAsync(CacheNamespace.Images, "k" + i, _png, "image/png", null, default);
        }

        Assert.Equal(5, cache.Stats().Entries);
        Assert.NotNull(await cache.TryGetAsync(CacheNamespace.Images, "k0", default));
        Assert.Null(await cache.TryGetAsync(CacheNamespace.Images, "k1", default));
        Assert.Null(await cache.TryGetAsync(CacheNamespace.Images, "k3", default));
        Assert.NotNull(await cache.TryGetAsync(CacheNamespace.Images, "k7", default));
        Assert.Equal(3, cache.Stats().Evictions);
    }

    [Fact]
    public async Task EntryCap_AppliesAtStartup_WhenLoweredBetweenRuns()
    {
        var first = Create();
        for (var i = 0; i < 6; i++)
        {
            await first.SetAsync(CacheNamespace.Images, "k" + i, _png, "image/png", null, default);
        }

        Assert.Equal(3, Create(maxEntries: 3).Stats().Entries);
    }

    [Fact]
    public async Task FullCache_StaysCorrect_AfterManyWrites_WithLruOrderMaintained()
    {
        var cache = Create(maxEntries: 50);
        for (var i = 0; i < 500; i++)
        {
            await cache.SetAsync(CacheNamespace.Images, "k" + i, _png, "image/png", i % 2 == 0 ? TimeSpan.FromMinutes(5) : null, default);
        }

        Assert.Equal(50, cache.Stats().Entries);
        Assert.Equal(DiskSize(), cache.Stats().Bytes);
        Assert.NotNull(await cache.TryGetAsync(CacheNamespace.Images, "k499", default));
        Assert.Null(await cache.TryGetAsync(CacheNamespace.Images, "k0", default));
    }

    [Fact]
    public async Task SymlinkedRoot_DisablesTheCache_WithoutFollowingIt()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var target = Path.Combine(Path.GetTempPath(), "odysee-link-target-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(target);
        try
        {
            Directory.CreateSymbolicLink(_root, target);
            var cache = Create();
            Assert.True(cache.IsDisabled);
            Assert.False(await cache.SetAsync(CacheNamespace.Images, "k", _png, "image/png", null, default));
            Assert.Null(await cache.TryGetAsync(CacheNamespace.Images, "k", default));
            var calls = 0;
            Task<DiskCacheEntry?> Factory(CancellationToken ct)
            {
                calls++;
                return Task.FromResult<DiskCacheEntry?>(new DiskCacheEntry(_png, "image/png"));
            }

            var produced = await cache.GetOrAddAsync(CacheNamespace.Images, "k", Factory, null, default);
            Assert.NotNull(produced);
            Assert.Equal(1, calls);
            cache.Sweep();
            Assert.Empty(Directory.EnumerateFileSystemEntries(target, "*", SearchOption.AllDirectories));
        }
        finally
        {
            File.Delete(_root); // supprime le lien, pas la cible
            Directory.Delete(target, recursive: true);
        }
    }

    [Fact]
    public void SymlinkedSubdirectory_DisablesTheCache()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var target = Path.Combine(Path.GetTempPath(), "odysee-link-target-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(target);
        Directory.CreateDirectory(_root);
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(_root, "images"), target);
            var cache = Create();
            Assert.True(cache.IsDisabled);
            Assert.Contains("sous-dossier", cache.DisabledReason, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(target, recursive: true);
        }
    }

    [Fact]
    public async Task SymlinkedFiles_AreIgnoredAtStartupAndBySweep_AndNeverDeletedOrCounted()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var first = Create();
        await first.SetAsync(CacheNamespace.Images, "real", _png, "image/png", null, default);
        var outside = Path.Combine(Path.GetTempPath(), "odysee-outside-" + Guid.NewGuid().ToString("N") + ".bin");
        File.WriteAllBytes(outside, [1, 2, 3]);
        var linkBin = Path.Combine(_root, "images", new string('a', 64) + ".bin");
        var linkTmp = Path.Combine(_root, "images", "x.1.tmp");
        File.CreateSymbolicLink(linkBin, outside);
        File.CreateSymbolicLink(linkTmp, outside);
        File.SetLastWriteTimeUtc(linkTmp, _time.Now.UtcDateTime - TimeSpan.FromHours(1));
        try
        {
            var restarted = Create();
            Assert.False(restarted.IsDisabled);
            Assert.Equal(1, restarted.Stats().Entries);
            restarted.Sweep();
            Assert.Equal(1, restarted.Stats().Entries);
            Assert.True(File.Exists(outside));
            Assert.True(File.Exists(linkBin) || new FileInfo(linkBin).LinkTarget is not null);
            Assert.NotNull(new FileInfo(linkTmp).LinkTarget);
        }
        finally
        {
            File.Delete(outside);
        }
    }

    private static long AlignedLength(string path) => (SafeLength(path) + 4095) / 4096 * 4096;

    private static long SafeLength(string path)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch (IOException)
        {
            return 0;
        }
    }

    private long DiskSize() => Directory.EnumerateFiles(_root, "*.bin", SearchOption.AllDirectories).Sum(AlignedLength);

    private DiskCache Create(long maxBytes = 100_000_000, int maxEntries = DiskCacheOptions.DefaultMaxEntries)
    {
        var cache = new DiskCache(_root, maxBytes, NullLogger<DiskCache>.Instance, _time, maxEntries);
        _caches.Add(cache);
        return cache;
    }
}

/// <summary>Faux <see cref="IApplicationPaths"/> : seul <c>CachePath</c> est utilisé.</summary>
#pragma warning disable CA1852 // DispatchProxy génère un sous-type : la classe ne peut pas être scellée.
internal class PathsProxy : DispatchProxy
{
    public string CachePath { get; set; } = string.Empty;

    public string DataPath { get; set; } = string.Empty;

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        => targetMethod?.Name switch
        {
            "get_CachePath" => CachePath,
            "get_DataPath" => DataPath,
            _ => null,
        };
}
#pragma warning restore CA1852
