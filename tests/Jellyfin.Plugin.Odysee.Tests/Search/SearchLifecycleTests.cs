using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Caching;
using Jellyfin.Plugin.Odysee.Catalog;
using Jellyfin.Plugin.Odysee.Diagnostics;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions.Models;
using Jellyfin.Plugin.Odysee.Search;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Search;

/// <summary>Cycle de vie de la recherche (ADR-002 §7, §8) : quotas, identité, terme, annulation, purge.</summary>
public class SearchLifecycleTests
{
    private const string Secret = "secret-term-xyz";
    private static readonly Guid Alice = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Bob = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public ConcurrentBag<(LogLevel Level, string Text)> Lines { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Add((logLevel, formatter(state, exception) + " " + exception));
    }

    private sealed class FakeCatalog : IOdyseeCatalogApi
    {
        public Func<ClaimQuery, IReadOnlyList<OdyseeClaim>> Respond { get; set; } = q => q.ClaimIds.Select(i => Claims.Free(i)).ToList();

        public Task<IReadOnlyList<OdyseeClaim>> SearchClaimsAsync(ClaimQuery query, CancellationToken cancellationToken) => Task.FromResult(Respond(query));

        public Task<OdyseeClaim?> ResolveAsync(string lbryUrl, CancellationToken cancellationToken) => Task.FromResult<OdyseeClaim?>(null);
    }

    private sealed class FakeText : IOdyseeTextSearchApi
    {
        private int _calls;

        public Task? Gate { get; set; }

        public bool Throw { get; set; }

        public int Calls => _calls;

        public string[] Ids { get; set; } = Array.Empty<string>();

        public async Task<IReadOnlyList<string>> SearchAsync(string term, int from, int size, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            if (Gate is not null)
            {
                await Gate.ConfigureAwait(false);
            }

            return Throw ? throw new OdyseeApiException(OdyseeApiErrorKind.Http, "GET https://lighthouse/search?s=" + term) : Ids;
        }
    }

    private sealed class FakeHost : ISearchHost
    {
        private readonly SearchFolderStore _store;

        public FakeHost(SearchFolderStore store) => _store = store;

        public HashSet<Guid> Existing { get; } = new();

        public List<string> Listed { get; } = new();

        public System.Collections.Concurrent.ConcurrentQueue<Guid> Refreshed { get; } = new(); // appelé en parallèle (RefreshParallelism)

        public List<SearchFolderRef> Folders { get; } = new();

        public List<Guid> Deleted { get; } = new();

        public HashSet<Guid> Hidden { get; } = new();

        public bool ThrowOnVisible { get; set; }

        public Guid GetVideoId(string externalId) => ItemIdentity.ComputeVideoId(externalId);

        public ItemPresence GetPresence(Guid itemId) => new(Existing.Contains(itemId), Guid.Empty);

        public Task<IReadOnlyList<Guid>> ListFolderAsync(string externalId, CancellationToken cancellationToken)
        {
            Listed.Add(externalId);
            var claims = _store.ResolveClaims(externalId[ItemIdentity.SearchFolderPrefix.Length..]) ?? Array.Empty<CatalogEntry>();
            return Task.FromResult<IReadOnlyList<Guid>>(claims.Select(c => GetVideoId(new FakeIdentity().GetItemExternalId(c.Claim.ClaimId!))).ToList());
        }

        public Task RefreshAsync(Guid itemId, CancellationToken cancellationToken)
        {
            Refreshed.Enqueue(itemId);
            return Task.CompletedTask;
        }

        public bool IsVisibleTo(Guid userId) => ThrowOnVisible ? throw new InvalidOperationException("boom " + Secret) : !Hidden.Contains(userId);

        public IReadOnlyList<SearchFolderRef> ListSearchFolders() => Folders.ToList();

        public void DeleteFolder(Guid folderId)
        {
            Deleted.Add(folderId);
            Folders.RemoveAll(f => f.Id == folderId);
        }
    }

    private sealed class FakePrincipal : ISearchPrincipalAccessor
    {
        public Guid? User { get; set; }

        public Guid? GetPrincipalUserId() => User;

        public Guid? Resolve(out string reason)
        {
            reason = User is null ? "fake" : "session";
            return User;
        }
    }

    private sealed class Rig
    {
        public FixedTimeProvider Time { get; } = new(Claims.Now);

        public FakeKeyStore Keys { get; } = new();

        public FakeText Text { get; } = new();

        public FakeCatalog Catalog { get; } = new();

        public CapturingLogger<OdyseeSearchProvider> ProviderLog { get; } = new();

        public CapturingLogger<SearchMaterializer> MaterializerLog { get; } = new();

        public BoundedMemoryCache Cache { get; }

        public SearchFolderStore Store { get; }

        public FakeHost Host { get; }

        public FakePrincipal Principal { get; } = new();

        public OdyseeSearchProvider Provider { get; }

        public Rig(TimeSpan? wait = null)
        {
            Cache = new BoundedMemoryCache(timeProvider: Time);
            Store = new SearchFolderStore(Keys, Time);
            Host = new FakeHost(Store);
            var folder = new FolderCatalog(Catalog, Text, Cache, new FakeSettings(), new ThumbnailUrlCache(Cache), Time);
            var materializer = new SearchMaterializer(folder, Host, new FakeIdentity(), new PluginMetrics(), MaterializerLog);
            Provider = new OdyseeSearchProvider(Store, materializer, Host, Principal, new FakeIdentity(), null!, new PluginMetrics(), ProviderLog, Time, wait ?? TimeSpan.FromSeconds(5));
        }

        public static string Id(char c) => new(c, 40);

        public Task<IReadOnlyList<SearchResult>> Search(Guid user, string term, CancellationToken ct = default)
            => Provider.SearchAsync(new SearchProviderQuery { SearchTerm = term, UserId = user }, ct);
    }

    [Fact]
    public async Task Search_ReturnsCreatedItems_RefreshedBeforeReturning_InRelevanceOrder()
    {
        var rig = new Rig();
        rig.Text.Ids = new[] { Rig.Id('b'), Rig.Id('a'), Rig.Id('c') };
        rig.Principal.User = Alice;
        var existing = rig.Host.GetVideoId(new FakeIdentity().GetItemExternalId(Rig.Id('a')));
        rig.Host.Existing.Add(existing);

        var results = await rig.Search(Alice, "linux");

        Assert.Equal(3, results.Count);
        Assert.Equal(existing, results[1].ItemId);
        Assert.Equal(2, rig.Host.Refreshed.Count);
        Assert.DoesNotContain(existing, rig.Host.Refreshed);
        Assert.True(results[0].Score > results[1].Score);
    }

    [Fact]
    public async Task Term_IsNeverInFolderIdCacheKeyOrLogs_EvenWhenOdyseeFails()
    {
        var rig = new Rig();
        rig.Principal.User = Alice;
        rig.Text.Throw = true;
        await rig.Search(Alice, Secret);
        rig.Text.Throw = false;
        rig.Text.Ids = new[] { Rig.Id('a') };
        await rig.Search(Alice, Secret + "2");

        Assert.DoesNotContain(rig.Host.Listed, e => e.Contains(Secret, StringComparison.OrdinalIgnoreCase));
        Assert.All(rig.Host.Listed, e => Assert.Matches("^search:[a-z2-7]{26}:[a-z2-7]{16}$", e));
        Assert.All(rig.ProviderLog.Lines.Concat(rig.MaterializerLog.Lines), l => Assert.DoesNotContain(Secret, l.Text, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(rig.MaterializerLog.Lines, l => l.Level == LogLevel.Warning);

        // Clé de cache : empreinte seule. Le terme en clair ne retrouve rien, l'empreinte oui.
        Assert.True(rig.Store.TryFingerprint(Guid.Empty, Secret.ToLowerInvariant() + "2", out _, out var termKey));
        Assert.True(rig.Cache.TryGet("odysee:search:u:20:" + termKey, out IReadOnlyList<CatalogEntry>? cached));
        Assert.NotNull(cached);
        Assert.False(rig.Cache.TryGet("odysee:search:u:20:" + Secret + "2", out IReadOnlyList<CatalogEntry>? clear));
        Assert.Null(clear);
    }

    [Fact]
    public async Task Cancellation_DuringWait_DoesNotThrow_LogsNoTerm_KeepsMaterializing_AndNextCallReusesIt()
    {
        var rig = new Rig();
        rig.Principal.User = Alice;
        var gate = new TaskCompletionSource();
        rig.Text.Gate = gate.Task;
        rig.Text.Ids = new[] { Rig.Id('a'), Rig.Id('b') };
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        var first = await rig.Search(Alice, Secret, cts.Token);

        Assert.Empty(first);
        Assert.DoesNotContain(rig.ProviderLog.Lines.Concat(rig.MaterializerLog.Lines), l => l.Level >= LogLevel.Warning && l.Text.Contains(Secret, StringComparison.OrdinalIgnoreCase));

        // L'entrée en vol n'a pas été retirée : un deuxième appel pendant la matérialisation ne la relance pas.
        var second = rig.Search(Alice, Secret);
        gate.SetResult();
        Assert.Equal(2, (await second).Count);
        Assert.Equal(1, rig.Text.Calls);
        Assert.Equal(2, (await rig.Search(Alice, Secret)).Count);
        Assert.Equal(1, rig.Text.Calls);
        Assert.Single(rig.Host.Listed);
    }

    [Fact]
    public async Task Wait_IsBounded_AndReturnsPartialList()
    {
        var rig = new Rig(TimeSpan.FromMilliseconds(150));
        rig.Principal.User = Alice;
        rig.Text.Gate = new TaskCompletionSource().Task;
        var started = DateTime.UtcNow;

        var results = await rig.Search(Alice, "linux");

        Assert.Empty(results);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task Search_NeverThrows_OnNullQueryHostFailureOrPreCancelledToken()
    {
        var rig = new Rig();
        rig.Principal.User = Alice;
        Assert.Empty(await rig.Provider.SearchAsync(null!, CancellationToken.None));
        rig.Host.ThrowOnVisible = true;
        Assert.Empty(await rig.Search(Alice, Secret));
        rig.Host.ThrowOnVisible = false;
        rig.Text.Ids = new[] { Rig.Id('a') };
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        _ = await rig.Search(Alice, "linux", cancelled.Token);
        Assert.DoesNotContain(rig.ProviderLog.Lines, l => l.Text.Contains(Secret, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Identity_RequestedUserDifferentFromPrincipal_ApiKey_OrNoContext_IsAnonymous()
    {
        var rig = new Rig();
        rig.Text.Ids = new[] { Rig.Id('a') };
        Assert.True(rig.Store.TryFingerprint(Guid.Empty, "linux", out var anonymous, out _));
        Assert.True(rig.Store.TryFingerprint(Bob, "linux", out var bobFingerprint, out _));

        rig.Principal.User = Alice; // administrateur Alice, userId=Bob
        await rig.Search(Bob, "linux");
        rig.Principal.User = null; // clé API ou aucun contexte
        await rig.Search(Bob, "linux2");
        rig.Principal.User = Bob;
        await rig.Search(Bob, "linux3");

        Assert.StartsWith("search:" + anonymous + ":", rig.Host.Listed[0], StringComparison.Ordinal);
        Assert.NotEqual(anonymous, bobFingerprint);
        Assert.DoesNotContain(rig.Host.Listed.Take(2), e => e.Contains(bobFingerprint, StringComparison.Ordinal));
        Assert.True(rig.Store.TryFingerprint(Bob, "linux3", out var bob3, out _));
        Assert.StartsWith("search:" + bob3 + ":", rig.Host.Listed[2], StringComparison.Ordinal);
    }

    [Fact]
    public async Task UserWithoutChannelAccess_GetsNothing_AndNothingIsMaterialized()
    {
        var rig = new Rig();
        rig.Principal.User = Alice;
        rig.Host.Hidden.Add(Alice);
        rig.Text.Ids = new[] { Rig.Id('a') };

        Assert.Empty(await rig.Search(Alice, "linux"));
        Assert.Equal(0, rig.Text.Calls);

        // Principal visible mais utilisateur demandé masqué : refus aussi.
        rig.Host.Hidden.Clear();
        rig.Host.Hidden.Add(Bob);
        Assert.Empty(await rig.Search(Bob, "linux"));
        Assert.Equal(0, rig.Text.Calls);
    }

    [Fact]
    public void NewTermQuota_PerUser_AnonymousGlobal_AndWindow()
    {
        var time = new FixedTimeProvider(Claims.Now);
        var store = new SearchFolderStore(new FakeKeyStore(), time);
        for (var i = 0; i < SearchFolderStore.NewTermsPerUser; i++)
        {
            Assert.True(store.Acquire(Alice, "term" + i, "term" + i).Created);
        }

        var refused = store.Acquire(Alice, "another", "another");
        Assert.True(refused.Refused);
        Assert.Null(refused.Entry);
        Assert.True(store.Acquire(Bob, "another", "another").Created); // quota indépendant
        Assert.False(store.Acquire(Alice, "term0", "term0").Refused); // déjà en cache : ne compte pas

        time.Now = time.Now.AddMinutes(10).AddSeconds(1);
        Assert.True(store.Acquire(Alice, "another", "another").Created);

        for (var i = 0; i < SearchFolderStore.NewTermsAnonymous; i++)
        {
            Assert.True(store.Acquire(Guid.Empty, "anon" + i, "anon" + i).Created);
        }

        Assert.True(store.Acquire(Guid.Empty, "anon-more", "anon-more").Refused);
    }

    [Fact]
    public void FolderQuota_TenPerUser_FiftyTotal_EvictsLeastRecentlyUsed()
    {
        var time = new FixedTimeProvider(Claims.Now);
        var store = new SearchFolderStore(new FakeKeyStore(), time);
        var first = new List<SearchEntry>();
        for (var i = 0; i < 12; i++)
        {
            var entry = store.Acquire(Alice, "t" + i, "t" + i).Entry!;
            entry.Done.TrySetResult();
            first.Add(entry);
            time.Now = time.Now.AddMinutes(2);
        }

        Assert.DoesNotContain(first[0].ExternalId, store.LiveExternalIds());
        Assert.Equal(10, store.Count);
        Assert.Null(store.Resolve(first[0].Fingerprint + ":" + first[0].Nonce));
        Assert.NotNull(store.Resolve(first[11].Fingerprint + ":" + first[11].Nonce));

        var users = Enumerable.Range(0, 6).Select(_ => Guid.NewGuid()).ToList();
        for (var round = 0; round < 10; round++)
        {
            foreach (var user in users)
            {
                store.Acquire(user, "r" + round, "r" + round).Entry!.Done.TrySetResult();
            }

            time.Now = time.Now.AddMinutes(2);
        }

        Assert.Equal(SearchFolderStore.FoldersTotal, store.Count);
    }

    [Fact]
    public void Purge_RemovesExpiredOrphanedAndLegacyClearTermFolders_KeepsLiveOnes()
    {
        var time = new FixedTimeProvider(Claims.Now);
        var store = new SearchFolderStore(new FakeKeyStore(), time);
        var host = new FakeHost(store);
        var liveEntry = store.Acquire(Alice, "live", "live").Entry!;
        liveEntry.Done.TrySetResult();
        var oldEntry = store.Acquire(Alice, "old", "old").Entry!;
        oldEntry.Done.TrySetResult();
        var (liveId, oldId, legacyId, orphanId) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        host.Folders.AddRange(new[]
        {
            new SearchFolderRef(liveId, liveEntry.ExternalId),
            new SearchFolderRef(oldId, oldEntry.ExternalId),
            new SearchFolderRef(legacyId, "search:" + Secret),
            new SearchFolderRef(orphanId, "search:abcdefghijklmnopqrstuvwxyz:aaaaaaaaaaaaaaaa"),
        });
        var purge = new SearchPurgeService(store, host, NullLogger<SearchPurgeService>.Instance, time);

        Assert.Equal(2, purge.PurgeOnce()); // prototype en clair et orphelin (après redémarrage)
        Assert.Equivalent(new[] { legacyId, orphanId }, host.Deleted);

        time.Now = time.Now.AddMinutes(30);
        _ = store.Resolve(liveEntry.Fingerprint + ":" + liveEntry.Nonce); // utilisé : reste
        time.Now = time.Now.AddMinutes(31);
        host.Deleted.Clear();
        purge.PurgeOnce();
        Assert.Equal(new[] { oldId }, host.Deleted);
        Assert.Equal(1, store.Count);
    }

    [Fact]
    public async Task StaleTermRecreated_KeepsPreviousFolderAliveFor1h_SoReturnedIdsSurvivePurge()
    {
        var rig = new Rig();
        rig.Principal.User = Alice;
        rig.Text.Ids = new[] { Rig.Id('a') };
        await rig.Search(Alice, "linux");
        var firstFolder = Assert.Single(rig.Host.Listed);
        rig.Time.Now = rig.Time.Now.AddMinutes(6);
        await rig.Search(Alice, "linux");

        Assert.Equal(2, rig.Host.Listed.Count);
        Assert.NotEqual(firstFolder, rig.Host.Listed[1]);
        Assert.Contains(firstFolder, rig.Store.LiveExternalIds());
        rig.Time.Now = rig.Time.Now.AddMinutes(61);
        Assert.DoesNotContain(firstFolder, rig.Store.LiveExternalIds());
    }

    [Fact]
    public void SearchKeyUnavailable_MeansNoSearch()
    {
        var keys = new FakeKeyStore { NextStatus = Jellyfin.Plugin.Odysee.Security.KeyLoadStatus.Corrupt };
        var store = new SearchFolderStore(keys, new FixedTimeProvider(Claims.Now));
        Assert.Null(store.Acquire(Alice, "linux", "linux").Entry);
    }

    [Theory]
    [InlineData("https://odysee.com/@chan:3/video-name:a", "lbry://@chan#3/video-name#a")]
    [InlineData("https://www.odysee.com/video:a", "lbry://video#a")]
    [InlineData("lbry://@chan#3/video#a", "lbry://@chan#3/video#a")]
    [InlineData("https://odysee.com/$/following", null)]
    [InlineData("https://evil.example/@chan:3/v:a", null)]
    [InlineData("linux mint", null)]
    public void UrlSearch_ConvertsOdyseeUrls(string term, string? expected)
        => Assert.Equal(expected, FolderCatalog.TryToLbryUrl(term));

    [Fact]
    public async Task ClaimIdSearch_UsesClaimSearchByIds_NotLighthouse()
    {
        var rig = new Rig();
        rig.Principal.User = Alice;

        var results = await rig.Search(Alice, Rig.Id('d'));

        Assert.Single(results);
        Assert.Equal(0, rig.Text.Calls);
    }

    [Fact]
    public async Task Materialization_ShowsPaidAsUnavailable_ExcludesMature()
    {
        var rig = new Rig();
        rig.Principal.User = Alice;
        var paid = Claims.Free(Rig.Id('c'));
        paid.Value!.Fee = Claims.Fee("\"1\"");
        var mature = Claims.Free(Rig.Id('e'));
        mature.Value!.Tags = new List<string> { "mature" };
        rig.Catalog.Respond = _ => new[] { paid, mature, Claims.Free(Rig.Id('a')) };
        rig.Text.Ids = new[] { paid.ClaimId!, mature.ClaimId!, Rig.Id('a') };

        var results = await rig.Search(Alice, "linux");

        Assert.Equal(2, results.Count);
        Assert.Equal(2, rig.Store.Resolve(rig.Host.Listed[0][ItemIdentity.SearchFolderPrefix.Length..])!.Claims.Count);
    }

    [Fact]
    public void ProviderAndMaterializerGraph_NeverInjectsChannelManager()
    {
        foreach (var type in new[] { typeof(OdyseeSearchProvider), typeof(SearchMaterializer), typeof(SearchFolderStore), typeof(SearchHost), typeof(SearchPurgeService) })
        {
            foreach (var parameter in type.GetConstructors().SelectMany(c => c.GetParameters()))
            {
                Assert.NotEqual(typeof(MediaBrowser.Controller.Channels.IChannelManager), parameter.ParameterType);
            }
        }
    }

    [Fact]
    public void Registrator_RegistersSearchServices_ButNotTheProviderItself()
    {
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        new PluginServiceRegistrator().RegisterServices(services, null!);
        var registered = services.Select(d => d.ServiceType).ToHashSet();
        foreach (var type in new[] { typeof(SearchFolderStore), typeof(ISearchClaimSource), typeof(ISearchHost), typeof(ISearchPrincipalAccessor), typeof(SearchMaterializer) })
        {
            Assert.Contains(type, registered);
        }

        Assert.DoesNotContain(typeof(OdyseeSearchProvider), registered);
        Assert.DoesNotContain(typeof(ISearchProvider), registered);
    }
}
