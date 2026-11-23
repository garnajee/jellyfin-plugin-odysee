using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions.Models;
using Jellyfin.Plugin.Odysee.Odysee.Http;
using Jellyfin.Plugin.Odysee.Playback;
using Jellyfin.Plugin.Odysee.Security;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Playback;

/// <summary>Résolution de l'URL signée (ADR-003 §3c, §8, §9 ; V5 quinquies, V8 ; réserve M1).</summary>
public class SignedUrlResolverTests
{
    private static string Location(long exp) =>
        "https://player.odycdn.com/v6/streams/" + Claims.FreeId + "/786fca.mp4?rss_exp=" + exp + "&rss_sig=SIG";

    private sealed record Setup(SignedUrlResolver Resolver, RateLimiter Limiter, FakeHttpMessageHandler Http, FixedTimeProvider Time)
    {
        public int RssCalls => Http.Requests.Count(r => r.Request.RequestUri!.Host == "odysee.com");

        public int ClaimSearchCalls => Http.Requests.Count(r => r.Request.RequestUri!.Host == "api.na-backend.odysee.com");
    }

    private static Setup Create(OdyseeClaim claim, Func<HttpRequestMessage, HttpResponseMessage>? rss = null, string resolvedAddress = "104.18.0.1")
    {
        var time = new FixedTimeProvider(Claims.Now);
        var exp = Claims.Now.ToUnixTimeSeconds() + 600;
        rss ??= _ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Found);
            response.Headers.Location = new Uri(Location(exp));
            return response;
        };
        var handler = new FakeHttpMessageHandler((req, _) => req.RequestUri!.Host == "odysee.com" ? rss(req) : Claims.Json(Claims.ClaimSearchJson(claim)));
        var factory = new FakeHttpClientFactory(handler);
        var limiter = new RateLimiter(time: time);
        var validator = new RedirectTargetValidator((_, _) => Task.FromResult(new[] { IPAddress.Parse(resolvedAddress) }), OdyseeUrls.AllowedRedirectHosts);
        var resolver = new SignedUrlResolver(
            new SdkProxyClient(factory, NullLogger<SdkProxyClient>.Instance, time),
            new RssStreamLocator(factory, NullLogger<RssStreamLocator>.Instance, time),
            limiter,
            validator,
            NullLogger<SignedUrlResolver>.Instance,
            time: time);
        return new Setup(resolver, limiter, handler, time);
    }

    [Fact]
    public async Task WithoutReservation_NoRssCall()
    {
        var s = Create(Claims.Free());
        var result = await s.Resolver.ResolveAsync(Claims.FreeId, true, CancellationToken.None);
        Assert.Equal(SignedUrlStatus.NoBudget, result.Status);
        Assert.Equal(0, s.RssCalls);
    }

    [Fact]
    public async Task WithReservation_ResolvesOnce_ThenServesFromCache()
    {
        var s = Create(Claims.Free());
        s.Limiter.TryReserve("u", Claims.FreeId);
        var first = await s.Resolver.ResolveAsync(Claims.FreeId, true, CancellationToken.None);
        var second = await s.Resolver.ResolveAsync(Claims.FreeId, true, CancellationToken.None);

        Assert.Equal(SignedUrlStatus.Ok, first.Status);
        Assert.False(first.FromCache);
        Assert.True(second.FromCache);
        Assert.Equal(Claims.SdHash, first.SdHash);
        Assert.Equal(1, s.RssCalls);
        Assert.Equal("SignedUrlResult(Ok)", first.ToString()); // jamais l'URL dans une chaîne
    }

    [Fact]
    public async Task Cache_LastsAtMostFiveMinutes_AndUntilRssExpMinus90s()
    {
        var s = Create(Claims.Free());
        s.Limiter.TryReserve("u", Claims.FreeId);
        var first = await s.Resolver.ResolveAsync(Claims.FreeId, true, CancellationToken.None);
        Assert.Equal(Claims.Now + TimeSpan.FromMinutes(5), first.ExpiresAt);
        s.Time.Now += TimeSpan.FromMinutes(5);
        s.Limiter.Confirm("u", Claims.FreeId);
        var again = await s.Resolver.ResolveAsync(Claims.FreeId, true, CancellationToken.None);
        Assert.False(again.FromCache);
        Assert.Equal(2, s.RssCalls);
    }

    [Fact]
    public async Task NoCommit_LeavesTheCacheEmpty_UntilCommit()
    {
        var s = Create(Claims.Free());
        s.Limiter.TryReserve("u", Claims.FreeId);
        var probe = await s.Resolver.ResolveAsync(Claims.FreeId, false, CancellationToken.None);
        var next = await s.Resolver.ResolveAsync(Claims.FreeId, false, CancellationToken.None);
        Assert.False(next.FromCache);
        s.Resolver.Commit(Claims.FreeId, next);
        Assert.True((await s.Resolver.ResolveAsync(Claims.FreeId, false, CancellationToken.None)).FromCache);
        Assert.Equal(SignedUrlStatus.Ok, probe.Status);
    }

    [Fact]
    public async Task PaidClaim_IsRefusedBeforeAnyRssCall_EvenWithBudget()
    {
        var claim = Claims.Free();
        claim.Value!.Fee = Claims.Fee("1.5");
        var s = Create(claim);
        s.Limiter.TryReserve("u", Claims.FreeId);
        var result = await s.Resolver.ResolveAsync(Claims.FreeId, true, CancellationToken.None);
        Assert.Equal(SignedUrlStatus.GuardRefused, result.Status);
        Assert.Equal(0, s.RssCalls);
    }

    [Theory]
    [InlineData("10.0.0.5")]
    [InlineData("127.0.0.1")]
    [InlineData("fd00::1")]
    public async Task LocationResolvingToAPrivateAddress_GivesNo302_AndIsNotCached(string address)
    {
        var s = Create(Claims.Free(), resolvedAddress: address);
        s.Limiter.TryReserve("u", Claims.FreeId);
        var result = await s.Resolver.ResolveAsync(Claims.FreeId, true, CancellationToken.None);
        Assert.Equal(SignedUrlStatus.InvalidTarget, result.Status);
        Assert.Null(result.Url);
        var again = await s.Resolver.ResolveAsync(Claims.FreeId, true, CancellationToken.None);
        Assert.False(again.FromCache);
    }

    [Theory]
    [InlineData("http://player.odycdn.com/v6/streams/x/786fca.mp4")]
    [InlineData("https://player.odycdn.com:8443/v6/streams/x/786fca.mp4")]
    [InlineData("https://evil.example/v6/streams/x/786fca.mp4")]
    [InlineData("https://u:p@player.odycdn.com/v6/streams/x/786fca.mp4")]
    [InlineData("https://104.18.0.1/v6/streams/x/786fca.mp4")]
    public async Task InvalidLocation_GivesNo302(string location)
    {
        var s = Create(Claims.Free(), _ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Found);
            response.Headers.Location = new Uri(location);
            return response;
        });
        s.Limiter.TryReserve("u", Claims.FreeId);
        var result = await s.Resolver.ResolveAsync(Claims.FreeId, true, CancellationToken.None);
        Assert.Equal(SignedUrlStatus.InvalidTarget, result.Status);
        Assert.Null(result.Url);
    }

    [Fact]
    public async Task Odysee429_FreezesTheBudget_WithRetryAfter()
    {
        var s = Create(Claims.Free(), _ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(300));
            return response;
        });
        s.Limiter.TryReserve("u", Claims.FreeId);
        var result = await s.Resolver.ResolveAsync(Claims.FreeId, true, CancellationToken.None);
        Assert.Equal(SignedUrlStatus.RateLimited, result.Status);
        Assert.True(s.Limiter.IsFrozen);
        s.Time.Now += TimeSpan.FromSeconds(200);
        Assert.True(s.Limiter.IsFrozen);
        Assert.Equal(Admission.Frozen, s.Limiter.TryReserve("v", "b".PadRight(40, 'b')));
    }

    [Fact]
    public async Task Claim_IsReReadAfter60s_ForTheGuard()
    {
        var s = Create(Claims.Free());
        s.Limiter.TryReserve("u", Claims.FreeId);
        s.Limiter.Confirm("u", Claims.FreeId);
        await s.Resolver.ResolveAsync(Claims.FreeId, false, CancellationToken.None);
        await s.Resolver.ResolveAsync(Claims.FreeId, false, CancellationToken.None);
        Assert.Equal(1, s.ClaimSearchCalls);
        s.Time.Now += TimeSpan.FromSeconds(61);
        await s.Resolver.ResolveAsync(Claims.FreeId, false, CancellationToken.None);
        Assert.Equal(2, s.ClaimSearchCalls);
    }
}
