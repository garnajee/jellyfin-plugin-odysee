using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Admin;
using Jellyfin.Plugin.Odysee.Caching;
using Jellyfin.Plugin.Odysee.Configuration;
using Jellyfin.Plugin.Odysee.Security;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Admin;

/// <summary>Les réglages d'administration atteignent réellement le limiteur et le cache disque (ADR-006 §2).</summary>
public sealed class RuntimeSettingsServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "odysee-rss-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    [Fact]
    public void ApplyTo_CopiesTheBudgetAndRelaySettings_WithinBounds()
    {
        var options = new RateLimiterOptions();
        RuntimeSettingsService.ApplyTo(
            new PluginConfiguration { GlobalNewClaimsPerWindow = 4, RateWindowSeconds = 300, MaxRelaysGlobal = 8, GlobalRssResolutionsPerWindow = 12, RelayLeaseMaxMinutes = 90 },
            options);
        Assert.Equal(4, options.GlobalNewClaimsPerWindow);
        Assert.Equal(3, options.UserBucket);
        Assert.Equal(TimeSpan.FromSeconds(300), options.Window);
        Assert.Equal(8, options.MaxRelaysGlobal);
        Assert.Equal(12, options.GlobalRssResolutionsPerWindow);
        Assert.Equal(TimeSpan.FromMinutes(90), options.RelayLeaseMaxAge);
        Assert.Equal(2, options.MaxRelaysPerUser); // fixe : jamais exposé

        // Même une configuration non normalisée ne sort pas des bornes.
        RuntimeSettingsService.ApplyTo(new PluginConfiguration { GlobalNewClaimsPerWindow = 500, RateWindowSeconds = 0, MaxRelaysGlobal = 99, RelayLeaseMaxMinutes = 0 }, options);
        Assert.Equal(10, options.GlobalNewClaimsPerWindow);
        Assert.Equal(TimeSpan.FromSeconds(30), options.Window);
        Assert.Equal(16, options.MaxRelaysGlobal);
        Assert.Equal(TimeSpan.FromMinutes(15), options.RelayLeaseMaxAge);
    }

    [Fact]
    public async Task StartAndConfigurationApplied_UpdateTheSingletons_LiveAndStopDetaches()
    {
        var accessor = new FakeConfigurationAccessor();
        var limiter = new RateLimiter();
        using var disk = new DiskCache(_root, 500_000_000, NullLogger<DiskCache>.Instance, null);
        var service = new RuntimeSettingsService(accessor, limiter, disk);

        accessor.Current.MaxRelaysGlobal = 7;
        accessor.Current.DiskCacheMaxMegabytes = 120;
        await service.StartAsync(CancellationToken.None);
        Assert.Equal(7, limiter.Options.MaxRelaysGlobal);
        Assert.Equal(120_000_000, disk.MaxBytes);

        accessor.Current.MaxRelaysGlobal = 3;
        accessor.Current.DiskCacheMaxMegabytes = 50;
        service.Apply();
        Assert.Equal(3, limiter.Options.MaxRelaysGlobal);
        Assert.Equal(50_000_000, disk.MaxBytes);
        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task ShrinkingTheDiskCache_EvictsUntilItFits()
    {
        using var disk = new DiskCache(_root, 500_000_000, NullLogger<DiskCache>.Instance, null);
        var chunk = new byte[4_500_000];
        for (var i = 0; i < 12; i++)
        {
            Assert.True(await disk.SetAsync(CacheNamespace.Images, "k" + i, chunk, "image/png", TimeSpan.FromHours(1), CancellationToken.None));
        }

        Assert.True(disk.Stats().Bytes > 50_000_000);
        disk.SetMaxMegabytes(50);
        var stats = disk.Stats();
        Assert.Equal(50_000_000, stats.MaxBytes);
        Assert.True(stats.Bytes <= 50_000_000);
        Assert.True(stats.Evictions >= 1);
        disk.SetMaxMegabytes(10_000); // jamais au-delà de 500 Mo
        Assert.Equal(500_000_000, disk.MaxBytes);
    }
}
