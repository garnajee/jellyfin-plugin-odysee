using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Caching;
using Jellyfin.Plugin.Odysee.Catalog;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions.Models;
using Jellyfin.Plugin.Odysee.Odysee.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Catalog;

/// <summary>Contenu des dossiers : garde appliquée à chaque claim reçu, sur-échantillonnage, cache, ordre lighthouse.</summary>
public class FolderCatalogTests
{
    private sealed class FakeCatalog : IOdyseeCatalogApi
    {
        private readonly Func<ClaimQuery, IReadOnlyList<OdyseeClaim>> _respond;

        public FakeCatalog(Func<ClaimQuery, IReadOnlyList<OdyseeClaim>> respond) => _respond = respond;

        public List<ClaimQuery> Queries { get; } = new();

        public Task<IReadOnlyList<OdyseeClaim>> SearchClaimsAsync(ClaimQuery query, CancellationToken cancellationToken)
        {
            Queries.Add(query);
            return Task.FromResult(_respond(query));
        }

        public Task<OdyseeClaim?> ResolveAsync(string lbryUrl, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class FakeText : IOdyseeTextSearchApi
    {
        private readonly IReadOnlyList<string> _ids;

        public FakeText(params string[] ids) => _ids = ids;

        public int Calls { get; private set; }

        public Task<IReadOnlyList<string>> SearchAsync(string term, int from, int size, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(_ids);
        }
    }

    private static FolderCatalog Create(FakeCatalog catalog, FakeText? text = null, FakeSettings? settings = null, ThumbnailUrlCache? thumbnails = null)
    {
        var time = new FixedTimeProvider(Claims.Now);
        var cache = new BoundedMemoryCache(timeProvider: time);
        return new FolderCatalog(catalog, text ?? new FakeText(), cache, settings ?? new FakeSettings(), thumbnails ?? new ThumbnailUrlCache(cache), time);
    }

    [Fact]
    public async Task Trending_OverFetches_AppliesGuard_AndTruncates()
    {
        var paid = Claims.Free("1111111111111111111111111111111111111111");
        paid.Value!.Tags = new() { "c:purchase:3" };
        var members = Claims.Free("2222222222222222222222222222222222222222");
        members.Value!.Tags = new() { "c:members-only" };
        var ok1 = Claims.Free("3333333333333333333333333333333333333333");
        var ok2 = Claims.Free("4444444444444444444444444444444444444444");
        var catalog = new FakeCatalog(_ => new[] { paid, members, ok1, ok2 });

        var result = await Create(catalog).GetTrendingAsync(1, CancellationToken.None);

        Assert.Equal(new[] { ok1.ClaimId }, result.Select(c => c.Claim.ClaimId));
        var query = Assert.Single(catalog.Queries);
        Assert.Equal(ClaimOrder.Trending, query.Order);
        Assert.Equal(3, query.PageSize);
        Assert.True(query.FreeOnly);
    }

    [Fact]
    public async Task Recent_UsesTheRecentOrder()
    {
        var catalog = new FakeCatalog(_ => Array.Empty<OdyseeClaim>());
        await Create(catalog).GetRecentAsync(20, CancellationToken.None);
        Assert.Equal(ClaimOrder.Recent, catalog.Queries[0].Order);
        Assert.Equal(60, catalog.Queries[0].PageSize);
    }

    [Fact]
    public async Task Lists_AreCached()
    {
        var catalog = new FakeCatalog(_ => new[] { Claims.Free() });
        var listing = Create(catalog);
        await listing.GetTrendingAsync(20, CancellationToken.None);
        await listing.GetTrendingAsync(20, CancellationToken.None);
        Assert.Single(catalog.Queries);
    }

    [Fact]
    public async Task Failure_Propagates_AndIsNotCached()
    {
        var calls = 0;
        var catalog = new FakeCatalog(_ => ++calls == 1 ? throw new OdyseeApiException(OdyseeApiErrorKind.Http, "x") : new[] { Claims.Free() });
        var listing = Create(catalog);
        await Assert.ThrowsAsync<OdyseeApiException>(() => listing.GetTrendingAsync(20, CancellationToken.None));
        Assert.Single(await listing.GetTrendingAsync(20, CancellationToken.None));
    }

    [Fact]
    public async Task Search_HydratesLighthouseIds_KeepsRelevanceOrder_AndShowsPaidAsUnavailable()
    {
        var a = Claims.Free("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
        var b = Claims.Free("bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb");
        var paid = Claims.Free("cccccccccccccccccccccccccccccccccccccccc");
        paid.Value!.Fee = Claims.Fee("\"1\"");
        var catalog = new FakeCatalog(_ => new[] { a, paid, b });
        var text = new FakeText(b.ClaimId!, paid.ClaimId!, a.ClaimId!);

        var result = await Create(catalog, text).SearchAsync("linux", "k-linux", 20, CancellationToken.None);

        Assert.Equal(new[] { b.ClaimId, paid.ClaimId, a.ClaimId }, result.Select(c => c.Claim.ClaimId));
        Assert.Equal(new[] { ClaimAccessReason.Allowed, ClaimAccessReason.Paid, ClaimAccessReason.Allowed }, result.Select(c => c.Reason));
        var query = Assert.Single(catalog.Queries);
        Assert.Equal(ClaimOrder.AsRequested, query.Order);
        Assert.False(query.FreeOnly);
        Assert.Equal(new[] { b.ClaimId!, paid.ClaimId!, a.ClaimId! }, query.ClaimIds);
    }

    [Fact]
    public async Task Search_WithNoHit_EmitsNoCatalogCall_AndIsCached()
    {
        var catalog = new FakeCatalog(_ => Array.Empty<OdyseeClaim>());
        var text = new FakeText();
        var listing = Create(catalog, text);
        Assert.Empty(await listing.SearchAsync("nothing", "k-nothing", 20, CancellationToken.None));
        Assert.Empty(await listing.SearchAsync("nothing", "k-nothing", 20, CancellationToken.None));
        Assert.Empty(catalog.Queries);
        Assert.Equal(1, text.Calls);
    }

    [Fact]
    public async Task EndToEnd_WithRealClients_SearchUsesLighthouseThenHydrates()
    {
        var a = Claims.Free("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
        var handler = new FakeHttpMessageHandler((request, _) => request.RequestUri!.Host == "lighthouse.odysee.tv"
            ? Claims.Json("[{\"claimId\":\"" + a.ClaimId + "\",\"name\":\"z\"}]")
            : Claims.Json(Claims.ClaimSearchJson(a)));
        var factory = new FakeHttpClientFactory(handler);
        var time = new FixedTimeProvider(Claims.Now);
        var cache = new BoundedMemoryCache(timeProvider: time);
        var listing = new FolderCatalog(
            new SdkProxyClient(factory, NullLogger<SdkProxyClient>.Instance, time),
            new LighthouseClient(factory, NullLogger<LighthouseClient>.Instance, time),
            cache,
            new FakeSettings(),
            new ThumbnailUrlCache(cache),
            time);

        var result = await listing.SearchAsync("linux", "k-linux", 20, CancellationToken.None);

        Assert.Equal(a.ClaimId, Assert.Single(result).Claim.ClaimId);
        Assert.Equal(2, handler.Requests.Count);
        Assert.DoesNotContain(handler.Requests, r => r.Request.RequestUri!.AbsoluteUri.Contains("/$/rss/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Search_WithTheRestrictedSettingOff_ExcludesPaidAndMembers()
    {
        var a = Claims.Free("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
        var paid = Claims.Free("cccccccccccccccccccccccccccccccccccccccc");
        paid.Value!.Fee = Claims.Fee("\"1\"");
        var catalog = new FakeCatalog(_ => new[] { a, paid });
        var text = new FakeText(a.ClaimId!, paid.ClaimId!);

        var result = await Create(catalog, text, new FakeSettings { ShowRestrictedAsUnavailable = false }).SearchAsync("linux", "k-linux", 20, CancellationToken.None);

        Assert.Equal(a.ClaimId, Assert.Single(result).Claim.ClaimId);
    }

    [Theory]
    [InlineData("mature")]
    [InlineData("c:unlisted")]
    [InlineData("c:scheduled:hide")]
    public async Task Search_NeverShowsMatureUnlistedOrScheduled_EvenWhenPaid(string tag)
    {
        var bad = Claims.Free("dddddddddddddddddddddddddddddddddddddddd");
        bad.Value!.Tags = new() { tag, "c:purchase:3" };
        bad.Value.ReleaseTime = Claims.Now.AddDays(1).ToUnixTimeSeconds();
        var catalog = new FakeCatalog(_ => new[] { bad });

        var result = await Create(catalog, new FakeText(bad.ClaimId!)).SearchAsync("linux", "k-linux", 20, CancellationToken.None);

        Assert.Empty(result);
    }

    [Fact]
    public async Task Trending_NeverReturnsUnavailableEntries_EvenIfOdyseeSendsThem()
    {
        var paid = Claims.Free("1111111111111111111111111111111111111111");
        paid.Value!.Tags = new() { "c:purchase:3" };
        var ok = Claims.Free("3333333333333333333333333333333333333333");
        var result = await Create(new FakeCatalog(_ => new[] { paid, ok })).GetTrendingAsync(20, CancellationToken.None);
        Assert.Equal(ok.ClaimId, Assert.Single(result).Claim.ClaimId);
    }

    [Fact]
    public async Task GetByIds_UsesBatchesOf50_KeepsTheRequestedOrder_AndKeepsUnavailableEntries()
    {
        var ids = Enumerable.Range(1, 120).Select(i => i.ToString("x40", System.Globalization.CultureInfo.InvariantCulture)).ToList();
        var catalog = new FakeCatalog(q => q.ClaimIds.Select(id =>
        {
            var claim = Claims.Free(id);
            if (id == ids[60])
            {
                claim.Value!.Tags = new() { "c:members-only" };
            }

            return claim;
        }).Reverse().ToList());

        var result = await Create(catalog).GetByIdsAsync(ids, CancellationToken.None);

        Assert.Equal(new[] { 50, 50, 20 }, catalog.Queries.Select(q => q.ClaimIds.Count));
        Assert.All(catalog.Queries, q => Assert.False(q.FreeOnly));
        Assert.Equal(ids, result.Select(e => e.Claim.ClaimId));
        Assert.Equal(ClaimAccessReason.MembersOnly, result[60].Reason);
        Assert.False(result[60].IsPlayable);
    }

    [Fact]
    public async Task GetByIds_IgnoresMalformedIds_AndMakesNoCallWhenNothingIsLeft()
    {
        var catalog = new FakeCatalog(_ => Array.Empty<OdyseeClaim>());
        var result = await Create(catalog).GetByIdsAsync(new[] { "not-a-claim", "../etc", string.Empty }, CancellationToken.None);
        Assert.Empty(result);
        Assert.Empty(catalog.Queries);
    }

    [Fact]
    public async Task Listing_RemembersThumbnailUrls_ForTheImageProvider()
    {
        var cache = new BoundedMemoryCache(timeProvider: new FixedTimeProvider(Claims.Now));
        var thumbnails = new ThumbnailUrlCache(cache);
        var catalog = new FakeCatalog(_ => new[] { Claims.Free() });

        await Create(catalog, thumbnails: thumbnails).GetTrendingAsync(20, CancellationToken.None);

        Assert.True(thumbnails.TryGet(Claims.FreeId, out var url));
        Assert.Equal("https://thumbs.odycdn.com/x.webp", url);
    }

    [Fact]
    public void ListsUseThePluginsBoundedCache_NotTheHostsMemoryCache()
    {
        var parameters = typeof(FolderCatalog).GetConstructors().Single().GetParameters();
        Assert.Contains(parameters, p => p.ParameterType == typeof(BoundedMemoryCache));
        Assert.DoesNotContain(parameters, p => p.ParameterType.FullName?.StartsWith("Microsoft.Extensions.Caching", StringComparison.Ordinal) == true);
    }
}
