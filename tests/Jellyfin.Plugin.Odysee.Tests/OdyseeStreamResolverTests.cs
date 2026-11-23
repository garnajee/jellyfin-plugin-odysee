// PROTOTYPE phase 0
using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions.Models;
using Jellyfin.Plugin.Odysee.Odysee.Http;
using Jellyfin.Plugin.Odysee.Playback;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests;

public class OdyseeStreamResolverTests
{
    private static string SignedLocation(long exp) =>
        "https://player.odycdn.com/v6/streams/" + Claims.FreeId + "/786fca.mp4?download=true&magic=1&rss_claim=" + Claims.FreeId
        + "&rss_sd=786fca&rss_exp=" + exp + "&rss_sig=SIG";

    private static (OdyseeStreamResolver Resolver, FakeHttpMessageHandler Handler, FixedTimeProvider Time) Create(
        OdyseeClaim? claim,
        Func<HttpRequestMessage, HttpResponseMessage> rss)
    {
        var time = new FixedTimeProvider(Claims.Now);
        var cache = new MemoryCache(new MemoryCacheOptions { Clock = new SystemClockAdapter(time) });
        var handler = new FakeHttpMessageHandler((req, _) =>
            req.RequestUri!.Host == "odysee.com"
                ? rss(req)
                : Claims.Json(claim is null ? Claims.ClaimSearchJson() : Claims.ClaimSearchJson(claim)));
        var factory = new FakeHttpClientFactory(handler);
        return (NewResolver(factory, cache, time), handler, time);
    }

    private static OdyseeStreamResolver NewResolver(FakeHttpClientFactory factory, IMemoryCache cache, TimeProvider time)
        => new(
            new SdkProxyClient(factory, NullLogger<SdkProxyClient>.Instance, time),
            new RssStreamLocator(factory, NullLogger<RssStreamLocator>.Instance, time),
            cache,
            NullLogger<OdyseeStreamResolver>.Instance,
            time);

    private static HttpResponseMessage Redirect(string location, HttpStatusCode code = HttpStatusCode.Found)
    {
        var r = new HttpResponseMessage(code);
        r.Headers.Location = new Uri(location);
        return r;
    }

    [Fact]
    public async Task FreeClaim_HeadWithoutRedirect_ReturnsValidatedSignedUrl()
    {
        var exp = Claims.Now.ToUnixTimeSeconds() + 600;
        var (resolver, handler, _) = Create(Claims.Free(), _ => Redirect(SignedLocation(exp)));

        var result = await resolver.ResolveAsync(Claims.FreeId, CancellationToken.None);

        Assert.Equal(StreamResolveStatus.Ok, result.Status);
        Assert.Equal(SignedLocation(exp), result.SignedUrl!.AbsoluteUri);
        var rss = handler.Requests.Single(r => r.Request.RequestUri!.Host == "odysee.com").Request;
        Assert.Equal(HttpMethod.Head, rss.Method);
        Assert.Equal("https://odysee.com/$/rss/media/channel-roundup-may-2026/" + Claims.FreeId + "/786fca.mp4", rss.RequestUri!.AbsoluteUri);
    }

    [Theory]
    [InlineData(-1L)]
    [InlineData(253402300800L)]
    [InlineData(long.MaxValue)]
    public async Task RssExp_OutOfRange_IsTreatedAsAbsent_WithoutException(long exp)
    {
        var (resolver, _, _) = Create(Claims.Free(), _ => Redirect(SignedLocation(exp)));
        var result = await resolver.ResolveAsync(Claims.FreeId, CancellationToken.None);
        Assert.Equal(StreamResolveStatus.Ok, result.Status);
    }

    [Fact]
    public async Task SignedUrl_IsCached_UntilEarlierOfFiveMinutesAndRssExpMinusMargin()
    {
        var exp = Claims.Now.ToUnixTimeSeconds() + 600;
        var (resolver, handler, time) = Create(Claims.Free(), _ => Redirect(SignedLocation(exp)));

        await resolver.ResolveAsync(Claims.FreeId, CancellationToken.None);
        time.Now += TimeSpan.FromMinutes(4);
        await resolver.ResolveAsync(Claims.FreeId, CancellationToken.None);
        Assert.Equal(1, handler.Requests.Count(r => r.Request.RequestUri!.Host == "odysee.com"));

        time.Now += TimeSpan.FromMinutes(2); // 6 min > 5 min
        await resolver.ResolveAsync(Claims.FreeId, CancellationToken.None);
        Assert.Equal(2, handler.Requests.Count(r => r.Request.RequestUri!.Host == "odysee.com"));
    }

    [Fact]
    public async Task ShortRssExp_ShortensCache()
    {
        var exp = Claims.Now.ToUnixTimeSeconds() + 120; // expiry - 90 s = 30 s
        var (resolver, handler, time) = Create(Claims.Free(), _ => Redirect(SignedLocation(exp)));
        await resolver.ResolveAsync(Claims.FreeId, CancellationToken.None);
        time.Now += TimeSpan.FromSeconds(45);
        await resolver.ResolveAsync(Claims.FreeId, CancellationToken.None);
        Assert.Equal(2, handler.Requests.Count(r => r.Request.RequestUri!.Host == "odysee.com"));
    }

    [Theory]
    [InlineData("c:members-only")]
    [InlineData("c:purchase:2")]
    [InlineData("c:rental")]
    public async Task RestrictedClaim_IsForbidden_AndRssIsNeverCalled(string tag)
    {
        var claim = Claims.Free();
        claim.Value!.Tags = new() { tag };
        var (resolver, handler, _) = Create(claim, _ => throw new InvalidOperationException("RSS ne doit pas être appelé"));

        var result = await resolver.ResolveAsync(Claims.FreeId, CancellationToken.None);

        Assert.Equal(StreamResolveStatus.Forbidden, result.Status);
        Assert.DoesNotContain(handler.Requests, r => r.Request.RequestUri!.Host == "odysee.com");
    }

    [Fact]
    public async Task PaidClaim_IsForbidden_AndRssIsNeverCalled()
    {
        var claim = Claims.Free();
        claim.Value!.Fee = Claims.Fee("\"0.5\"");
        var (resolver, handler, _) = Create(claim, _ => throw new InvalidOperationException("RSS ne doit pas être appelé"));
        var result = await resolver.ResolveAsync(Claims.FreeId, CancellationToken.None);
        Assert.Equal(StreamResolveStatus.Forbidden, result.Status);
        Assert.Equal(ClaimAccessReason.Paid, result.Reason);
        Assert.DoesNotContain(handler.Requests, r => r.Request.RequestUri!.Host == "odysee.com");
    }

    [Fact]
    public async Task UnknownClaim_IsNotFound()
    {
        var (resolver, _, _) = Create(null, _ => throw new InvalidOperationException());
        Assert.Equal(StreamResolveStatus.NotFound, (await resolver.ResolveAsync(Claims.FreeId, CancellationToken.None)).Status);
    }

    [Fact]
    public async Task InvalidClaimId_IsNotFound_WithoutNetwork()
    {
        var (resolver, handler, _) = Create(Claims.Free(), _ => throw new InvalidOperationException());
        Assert.Equal(StreamResolveStatus.NotFound, (await resolver.ResolveAsync("../x", CancellationToken.None)).Status);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("https://evil.example/x.mp4")]
    [InlineData("http://player.odycdn.com/x.mp4")]
    public async Task NonWhitelistedRedirect_IsUpstreamError(string location)
    {
        var (resolver, _, _) = Create(Claims.Free(), _ => Redirect(location));
        var result = await resolver.ResolveAsync(Claims.FreeId, CancellationToken.None);
        Assert.Equal(StreamResolveStatus.UpstreamError, result.Status);
        Assert.Null(result.SignedUrl);
    }

    [Fact]
    public async Task RefusedRedirect_IsNotCached()
    {
        var exp = Claims.Now.ToUnixTimeSeconds() + 600;
        var calls = 0;
        var (resolver, handler, _) = Create(Claims.Free(), _ => ++calls == 1 ? Redirect("https://evil.example/x.mp4") : Redirect(SignedLocation(exp)));

        Assert.Equal(StreamResolveStatus.UpstreamError, (await resolver.ResolveAsync(Claims.FreeId, CancellationToken.None)).Status);
        Assert.Equal(StreamResolveStatus.Ok, (await resolver.ResolveAsync(Claims.FreeId, CancellationToken.None)).Status);
        Assert.Equal(2, handler.Requests.Count(r => r.Request.RequestUri!.Host == "odysee.com"));
    }

    [Fact]
    public async Task ClaimIsAlwaysFetchedFresh_ForTheGuard()
    {
        // La réponse signée expire du cache avant le claim : le claim n'est jamais mis en cache (garde financière).
        var exp = Claims.Now.ToUnixTimeSeconds() + 120;
        var (resolver, handler, time) = Create(Claims.Free(), _ => Redirect(SignedLocation(exp)));
        await resolver.ResolveAsync(Claims.FreeId, CancellationToken.None);
        time.Now += TimeSpan.FromSeconds(45);
        await resolver.ResolveAsync(Claims.FreeId, CancellationToken.None);
        Assert.Equal(2, handler.Requests.Count(r => r.Request.RequestUri!.Host != "odysee.com"));
    }

    [Fact]
    public async Task Rss200_IsUpstreamError()
    {
        var (resolver, _, _) = Create(Claims.Free(), _ => new HttpResponseMessage(HttpStatusCode.OK));
        Assert.Equal(StreamResolveStatus.UpstreamError, (await resolver.ResolveAsync(Claims.FreeId, CancellationToken.None)).Status);
    }

    [Fact]
    public async Task Rss404_IsNotFound()
    {
        var (resolver, _, _) = Create(Claims.Free(), _ => new HttpResponseMessage(HttpStatusCode.NotFound));
        Assert.Equal(StreamResolveStatus.NotFound, (await resolver.ResolveAsync(Claims.FreeId, CancellationToken.None)).Status);
    }

    [Fact]
    public async Task ProxyFailure_IsUpstreamError()
    {
        var time = new FixedTimeProvider(Claims.Now);
        var cache = new MemoryCache(new MemoryCacheOptions());
        var handler = new FakeHttpMessageHandler((_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        var factory = new FakeHttpClientFactory(handler);
        var resolver = NewResolver(factory, cache, time);
        Assert.Equal(StreamResolveStatus.UpstreamError, (await resolver.ResolveAsync(Claims.FreeId, CancellationToken.None)).Status);
    }

    [Fact]
    public async Task UsesNoRedirectClient_ForRss()
    {
        var exp = Claims.Now.ToUnixTimeSeconds() + 600;
        var time = new FixedTimeProvider(Claims.Now);
        var cache = new MemoryCache(new MemoryCacheOptions());
        var handler = new FakeHttpMessageHandler((req, _) => req.RequestUri!.Host == "odysee.com" ? Redirect(SignedLocation(exp)) : Claims.Json(Claims.ClaimSearchJson(Claims.Free())));
        var factory = new FakeHttpClientFactory(handler);
        var resolver = NewResolver(factory, cache, time);
        await resolver.ResolveAsync(Claims.FreeId, CancellationToken.None);
        Assert.Contains(OdyseeConstants.HttpClientNoRedirectName, factory.CreatedNames);
    }

    private sealed class SystemClockAdapter : Microsoft.Extensions.Internal.ISystemClock
    {
        private readonly TimeProvider _time;

        public SystemClockAdapter(TimeProvider time) => _time = time;

        public DateTimeOffset UtcNow => _time.GetUtcNow();
    }
}
