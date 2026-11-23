using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Caching;
using Jellyfin.Plugin.Odysee.Catalog;
using Jellyfin.Plugin.Odysee.Diagnostics;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions.Models;
using Jellyfin.Plugin.Odysee.Security;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Catalog;

/// <summary>ADR-002 §3 et §3 bis : registre, contenu du dossier de conservation, recréation et élagage.</summary>
public sealed class RetentionTests : IDisposable
{
    private static readonly string _a = new('a', 40);
    private static readonly string _b = new('b', 40);
    private static readonly string _c = new('c', 40);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "odysee-ret-" + Guid.NewGuid().ToString("N"));
    private readonly FixedTimeProvider _time = new(Claims.Now);
    private readonly FakeHost _host = new();
    private readonly FakeIdentity _identity = new();
    private readonly RecentErrors _errors = new();
    private readonly List<RetentionRegistry> _registries = [];
    private readonly List<RetentionService> _services = [];

    public void Dispose()
    {
        foreach (var service in _services)
        {
            service.Dispose();
        }

        foreach (var registry in _registries)
        {
            registry.Dispose();
        }

        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private RetentionRegistry NewRegistry()
    {
        var registry = new RetentionRegistry(_dir, NullLogger<RetentionRegistry>.Instance);
        _registries.Add(registry);
        return registry;
    }

    private RetentionService NewService(RetentionRegistry registry, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        var service = new RetentionService(
            registry,
            _host,
            _identity,
            new FakeVerifier(),
            DispatchProxy.Create<ILibraryManager, LibraryProxy>(),
            DispatchProxy.Create<IUserDataManager, LibraryProxy>(),
            new OdyseeItemLookup(DispatchProxy.Create<ILibraryManager, LibraryProxy>()),
            _errors,
            NullLogger<RetentionService>.Instance,
            _time,
            delay ?? ((_, _) => Task.CompletedTask));
        _services.Add(service);
        return service;
    }

    // ----- registre -----
    [Fact]
    public async Task Registry_PersistsClaimsAndGeneration_In0600_WithNoUserId()
    {
        var registry = NewRegistry();
        Assert.True(registry.Touch(_a, _time.Now));
        Assert.False(registry.Touch(_a, _time.Now));
        Assert.Equal(1, registry.NextGeneration());
        await registry.FlushAsync(default);

        var path = Path.Combine(_dir, "retention.json");
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(_dir));
        }

        var reloaded = NewRegistry();
        Assert.Equal(new[] { _a }, reloaded.Claims);
        Assert.Equal(1, reloaded.Generation);
        var json = File.ReadAllText(path);
        Assert.DoesNotContain("user", json, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Directory.EnumerateFiles(_dir, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public void Registry_IgnoresMalformedClaimIds()
    {
        var registry = NewRegistry();
        Assert.False(registry.Touch("../../etc", _time.Now));
        Assert.False(registry.Touch(_a.ToUpperInvariant(), _time.Now));
        Assert.Empty(registry.Claims);
    }

    [Fact]
    public void Registry_IsCappedAt2000_OldestFirst()
    {
        var registry = NewRegistry();
        for (var i = 0; i < RetentionRegistry.MaxClaims + 5; i++)
        {
            registry.Touch(i.ToString("x40", System.Globalization.CultureInfo.InvariantCulture), _time.Now.AddMinutes(i));
        }

        Assert.Equal(RetentionRegistry.MaxClaims, registry.Claims.Count);
        Assert.False(registry.Contains(0.ToString("x40", System.Globalization.CultureInfo.InvariantCulture)));
        Assert.True(registry.Contains((RetentionRegistry.MaxClaims + 4).ToString("x40", System.Globalization.CultureInfo.InvariantCulture)));
    }

    [Fact]
    public void Registry_CorruptFile_IsSetAside_NotOverwrittenSilently()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "retention.json"), "{not json");
        var registry = NewRegistry();
        Assert.Empty(registry.Claims);
        Assert.True(File.Exists(Path.Combine(_dir, "retention.json.corrupt")));
    }

    // ----- contenu du dossier -----
    private RetentionCatalog NewCatalog(RetentionRegistry registry, out List<IReadOnlyList<string>> hydrated)
    {
        var calls = new List<IReadOnlyList<string>>();
        hydrated = calls;
        var api = new SpyApi(q =>
        {
            calls.Add(q.ClaimIds);
            return q.ClaimIds.Select(id => Claims.Free(id)).ToList();
        });
        var cache = new BoundedMemoryCache(timeProvider: _time);
        var folderCatalog = new FolderCatalog(api, new NoText(), cache, new FakeSettings(), new ThumbnailUrlCache(cache), _time);
        return new RetentionCatalog(registry, _host, _identity, folderCatalog);
    }

    [Fact]
    public async Task Folder_ListsMissingClaims_AndOwnChildren_ButNeverStealsAnItemFromAnotherParent()
    {
        var registry = NewRegistry();
        registry.Touch(_a, _time.Now); // absent de la base
        registry.Touch(_b, _time.Now); // enfant de retention
        registry.Touch(_c, _time.Now); // encore dans « Tendances »
        var folderId = _identity.GetFolderId("retention");
        _host.Present[_host.GetVideoId(_identity.GetItemExternalId(_b))] = folderId;
        _host.Present[_host.GetVideoId(_identity.GetItemExternalId(_c))] = Guid.NewGuid();

        var entries = await NewCatalog(registry, out var hydrated).GetEntriesAsync(default);

        Assert.Equal(new[] { _a, _b }.Order(), entries.Select(e => e.Claim.ClaimId!).Order());
        Assert.Equal(new[] { _a, _b }.Order(), Assert.Single(hydrated).Order());
    }

    [Fact]
    public async Task EmptyRegistry_MakesNoOdyseeCall()
    {
        var entries = await NewCatalog(NewRegistry(), out var hydrated).GetEntriesAsync(default);
        Assert.Empty(entries);
        Assert.Empty(hydrated);
    }

    // ----- service -----
    [Fact]
    public async Task Track_RecordsOnlyAuthenticItemsWithProgress()
    {
        var registry = NewRegistry();
        var service = NewService(registry);
        service.Track("ext-" + _a, _a, resumable: true, played: false, favorite: false);
        service.Track("forged", _b, resumable: true, played: false, favorite: false);
        service.Track("ext-" + _c, _c, resumable: false, played: false, favorite: false);
        service.Track("ext-x", null, resumable: true, played: false, favorite: false);
        await registry.FlushAsync(default);
        Assert.Equal(new[] { _a }, registry.Claims);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public void Track_KeepsResumablePlayedAndFavorite(bool resumable, bool played, bool favorite)
    {
        var registry = NewRegistry();
        NewService(registry).Track("ext-" + _a, _a, resumable, played, favorite);
        Assert.True(registry.Contains(_a));
    }

    [Fact]
    public async Task Removal_RecreatesInTheBackground_AfterTheDebounce_NeverSynchronously()
    {
        var registry = NewRegistry();
        registry.Touch(_a, _time.Now);
        var release = new TaskCompletionSource();
        var service = NewService(registry, (_, _) => release.Task);

        service.OnRemoved("ext-" + _a, _a);

        Assert.Empty(_host.Refreshes); // l'événement rend la main sans appeler l'hôte
        release.SetResult();
        await service.LastScheduled!;
        var refresh = Assert.Single(_host.Refreshes);
        Assert.Equal("retention:1", refresh.ExternalId);
        Assert.Equal(_identity.GetFolderId("retention"), refresh.FolderId);
    }

    [Fact]
    public async Task Removals_InsideTheDebounce_ShareOneRefresh_AndASecondOneUsesTheNextGeneration()
    {
        var registry = NewRegistry();
        registry.Touch(_a, _time.Now);
        registry.Touch(_b, _time.Now);
        var release = new TaskCompletionSource();
        var service = NewService(registry, (_, _) => release.Task);
        service.OnRemoved("ext-" + _a, _a);
        service.OnRemoved("ext-" + _b, _b);
        release.SetResult();
        await service.LastScheduled!;
        Assert.Single(_host.Refreshes);

        service.OnRemoved("ext-" + _a, _a); // seconde recréation, moins de 3 h après
        await service.LastScheduled!;
        Assert.Equal(new[] { "retention:1", "retention:2" }, _host.Refreshes.Select(r => r.ExternalId));
        Assert.Equal(2, registry.Generation);
    }

    [Fact]
    public void Removal_OfAnItemOutsideTheRegistry_OrForged_DoesNothing()
    {
        var registry = NewRegistry();
        registry.Touch(_a, _time.Now);
        var service = NewService(registry);
        service.OnRemoved("ext-" + _b, _b);
        service.OnRemoved("forged", _a);
        service.OnRemoved(null, null);
        Assert.Null(service.LastScheduled);
        Assert.Empty(_host.Refreshes);
    }

    [Fact]
    public async Task Refresh_IsSuspended_WhenTheIdentityKeyIsUnavailable()
    {
        _identity.IsAvailable = false;
        var registry = NewRegistry();
        await NewService(registry).RefreshAsync("test", default);
        Assert.Empty(_host.Refreshes);
        Assert.Equal(0, registry.Generation);
    }

    [Fact]
    public async Task HostFailure_IsReportedToTheAdministrator_AndNeverThrows()
    {
        _host.Fail = true;
        await NewService(NewRegistry()).RefreshAsync("test", default);
        Assert.Equal("retention", Assert.Single(_errors.Snapshot()).Kind);
    }

    [Fact]
    public async Task DailyPrune_KeepsResumablePlayedFavoriteAndRecentAbsent_DropsTheRest()
    {
        var registry = NewRegistry();
        foreach (var claim in new[] { _a, _b, _c, new string('d', 40), new string('e', 40) })
        {
            registry.Touch(claim, _time.Now - TimeSpan.FromDays(60));
        }

        registry.Touch(new string('e', 40), _time.Now - TimeSpan.FromDays(2)); // absent de la base, récent
        _host.Activity[_host.GetVideoId(_identity.GetItemExternalId(_a))] = new ItemActivity(true, false, false);
        _host.Activity[_host.GetVideoId(_identity.GetItemExternalId(_b))] = new ItemActivity(false, true, false);
        _host.Activity[_host.GetVideoId(_identity.GetItemExternalId(_c))] = new ItemActivity(false, false, true);
        _host.Activity[_host.GetVideoId(_identity.GetItemExternalId(new string('d', 40)))] = new ItemActivity(false, false, false);

        await NewService(registry).PruneAndRefreshAsync(default);

        Assert.Equal(new[] { _a, _b, _c, new string('e', 40) }.Order(), registry.Claims.Order());
        Assert.Single(_host.Refreshes);
    }

    [Fact]
    public void ServiceNeverWritesToTheDatabase_ItsHostSurfaceIsReadOnlyPlusTheFolderRefresh()
        => Assert.Equal(
            new[] { "GetActivity", "GetPresence", "GetVideoId", "RefreshFolderAsync" },
            typeof(IRetentionHost).GetMethods().Select(m => m.Name).Order());

    private sealed class FakeVerifier : IItemIdentityVerifier
    {
        public bool IsAuthentic(string? externalId, string? claimId) => claimId is not null && externalId == "ext-" + claimId;
    }

    private sealed class FakeHost : IRetentionHost
    {
        public Dictionary<Guid, Guid> Present { get; } = new();

        public Dictionary<Guid, ItemActivity> Activity { get; } = new();

        public List<(Guid FolderId, string ExternalId)> Refreshes { get; } = new();

        public bool Fail { get; set; }

        public Guid GetVideoId(string externalId) => ItemIdentity.ComputeVideoId(externalId);

        public ItemPresence GetPresence(Guid itemId) => Present.TryGetValue(itemId, out var parent) ? new ItemPresence(true, parent) : new ItemPresence(false, Guid.Empty);

        public ItemActivity? GetActivity(Guid itemId, DateTimeOffset playedSince) => Activity.TryGetValue(itemId, out var activity) ? activity : null;

        public Task<int> RefreshFolderAsync(Guid folderId, string externalId, CancellationToken cancellationToken)
        {
            if (Fail)
            {
                throw new InvalidOperationException("boom");
            }

            Refreshes.Add((folderId, externalId));
            return Task.FromResult(1);
        }
    }

    private sealed class SpyApi : IOdyseeCatalogApi
    {
        private readonly Func<ClaimQuery, IReadOnlyList<OdyseeClaim>> _respond;

        public SpyApi(Func<ClaimQuery, IReadOnlyList<OdyseeClaim>> respond) => _respond = respond;

        public Task<IReadOnlyList<OdyseeClaim>> SearchClaimsAsync(ClaimQuery query, CancellationToken cancellationToken) => Task.FromResult(_respond(query));

        public Task<OdyseeClaim?> ResolveAsync(string lbryUrl, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class NoText : IOdyseeTextSearchApi
    {
        public Task<IReadOnlyList<string>> SearchAsync(string term, int from, int size, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
    }
}
