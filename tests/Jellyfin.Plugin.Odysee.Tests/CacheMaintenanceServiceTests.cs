using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Caching;
using Jellyfin.Plugin.Odysee.Diagnostics;
using Jellyfin.Plugin.Odysee.Tests.Caching;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests;

public sealed class CacheMaintenanceServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "odysee-maint-" + Guid.NewGuid().ToString("N"));
    private readonly FixedTimeProvider _time = new(Claims.Now);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task SweepOnce_RemovesExpiredEntries()
    {
        using var cache = new DiskCache(_root, 100_000_000, NullLogger<DiskCache>.Instance, _time);
        await cache.SetAsync(CacheNamespace.Images, "k", new byte[] { 1 }, "image/png", DiskCache.ThumbnailTtl, default);
        using var service = new CacheMaintenanceService(cache, new RecentErrors(), NullLogger<CacheMaintenanceService>.Instance, _time);
        _time.Now += TimeSpan.FromMinutes(16);
        service.SweepOnce();
        Assert.Equal(0, cache.Stats().Entries);
    }

    [Fact]
    public async Task Start_ReportsADisabledCacheToTheAdministrator_AndStops()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var target = Path.Combine(Path.GetTempPath(), "odysee-maint-target-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(target);
        Directory.CreateSymbolicLink(_root, target);
        try
        {
            using var cache = new DiskCache(_root, 100_000_000, NullLogger<DiskCache>.Instance, _time);
            var errors = new RecentErrors();
            using var service = new CacheMaintenanceService(cache, errors, NullLogger<CacheMaintenanceService>.Instance, TimeProvider.System);
            await service.StartAsync(CancellationToken.None);
            await service.StopAsync(CancellationToken.None);
            Assert.Equal("cache-disabled", Assert.Single(errors.Snapshot()).Kind);
        }
        finally
        {
            File.Delete(_root);
            Directory.Delete(target, recursive: true);
        }
    }

    [Fact]
    public void Registrator_AddsTheSweepService_AndResolvingItCreatesTheCache()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMemoryCache();
        var paths = DispatchProxy.Create<IApplicationPaths, PathsProxy>();
        ((PathsProxy)(object)paths).CachePath = _root;
        ((PathsProxy)(object)paths).DataPath = Path.Combine(_root, "data");
        services.AddSingleton(paths);
        services.AddSingleton(DispatchProxy.Create<MediaBrowser.Controller.Library.ILibraryManager, LibraryProxy>());
        services.AddSingleton(DispatchProxy.Create<MediaBrowser.Controller.Channels.IChannelManager, LibraryProxy>());
        services.AddSingleton(DispatchProxy.Create<MediaBrowser.Controller.Library.IUserManager, LibraryProxy>());
        services.AddSingleton(DispatchProxy.Create<MediaBrowser.Controller.Library.IUserDataManager, LibraryProxy>());
        services.AddSingleton(DispatchProxy.Create<MediaBrowser.Model.IO.IFileSystem, LibraryProxy>());
        services.AddSingleton(DispatchProxy.Create<MediaBrowser.Controller.Playlists.IPlaylistManager, LibraryProxy>());
        new PluginServiceRegistrator().RegisterServices(services, null!);
        using var provider = services.BuildServiceProvider();

        Assert.Contains(provider.GetServices<IHostedService>(), h => h is Jellyfin.Plugin.Odysee.Catalog.RetentionService);
        Assert.Contains(provider.GetServices<IHostedService>(), h => h is Jellyfin.Plugin.Odysee.Search.SearchPurgeService);
        var hosted = provider.GetServices<IHostedService>().OfType<CacheMaintenanceService>().ToList();

        Assert.Single(hosted);
        Assert.True(Directory.Exists(Path.Combine(_root, "odysee", "images")));
    }

    [Fact]
    public void ImageProvider_CanBeCreatedFromTheContainer_LikeGetExportsDoes()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMemoryCache();
        var paths = DispatchProxy.Create<IApplicationPaths, PathsProxy>();
        ((PathsProxy)(object)paths).CachePath = _root;
        ((PathsProxy)(object)paths).DataPath = Path.Combine(_root, "data");
        services.AddSingleton(paths);
        services.AddSingleton(DispatchProxy.Create<MediaBrowser.Controller.Library.ILibraryManager, LibraryProxy>());
        new PluginServiceRegistrator().RegisterServices(services, null!);
        using var provider = services.BuildServiceProvider();

        var created = ActivatorUtilities.CreateInstance<Jellyfin.Plugin.Odysee.Images.OdyseeImageProvider>(provider);

        Assert.Equal("Odysee", created.Name);
    }
}
