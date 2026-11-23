using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Catalog;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions.Models;
using Jellyfin.Plugin.Odysee.Odysee.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Catalog;

/// <summary>Listes du canal : garde appliquée à chaque claim reçu, sur-échantillonnage, cache, ordre lighthouse.</summary>
public class CatalogListingTests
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

    private static CatalogListing Create(FakeCatalog catalog, FakeText? text = null)
        => new(catalog, text ?? new FakeText(), new MemoryCache(new MemoryCacheOptions()), new FixedTimeProvider(Claims.Now));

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

        Assert.Equal(new[] { ok1.ClaimId }, result.Select(c => c.ClaimId));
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
    public async Task Search_HydratesLighthouseIds_KeepsRelevanceOrder_AndAppliesGuard()
    {
        var a = Claims.Free("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
        var b = Claims.Free("bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb");
        var paid = Claims.Free("cccccccccccccccccccccccccccccccccccccccc");
        paid.Value!.Fee = Claims.Fee("\"1\"");
        var catalog = new FakeCatalog(_ => new[] { a, paid, b });
        var text = new FakeText(b.ClaimId!, paid.ClaimId!, a.ClaimId!);

        var result = await Create(catalog, text).SearchAsync("linux", 20, CancellationToken.None);

        Assert.Equal(new[] { b.ClaimId, a.ClaimId }, result.Select(c => c.ClaimId));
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
        Assert.Empty(await listing.SearchAsync("nothing", 20, CancellationToken.None));
        Assert.Empty(await listing.SearchAsync("nothing", 20, CancellationToken.None));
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
        var listing = new CatalogListing(
            new SdkProxyClient(factory, NullLogger<SdkProxyClient>.Instance, time),
            new LighthouseClient(factory, NullLogger<LighthouseClient>.Instance, time),
            new MemoryCache(new MemoryCacheOptions()),
            time);

        var result = await listing.SearchAsync("linux", 20, CancellationToken.None);

        Assert.Equal(a.ClaimId, Assert.Single(result).ClaimId);
        Assert.Equal(2, handler.Requests.Count);
        Assert.DoesNotContain(handler.Requests, r => r.Request.RequestUri!.AbsoluteUri.Contains("/$/rss/", StringComparison.Ordinal));
    }
}
