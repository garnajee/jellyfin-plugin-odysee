// PROTOTYPE phase 0
using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions.Models;
using Jellyfin.Plugin.Odysee.Odysee.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests;

public class OdyseeClientTests
{
    private static OdyseeClient Create(FakeHttpMessageHandler handler, out FakeHttpClientFactory factory)
    {
        factory = new FakeHttpClientFactory(handler);
        return new OdyseeClient(factory, new MemoryCache(new MemoryCacheOptions()), NullLogger<OdyseeClient>.Instance, new FixedTimeProvider(Claims.Now));
    }

    [Fact]
    public async Task Trending_SendsFreeOnlyJsonRpcQuery()
    {
        var handler = new FakeHttpMessageHandler((_, _) => Claims.Json(Claims.ClaimSearchJson(Claims.Free())));
        var client = Create(handler, out _);

        var result = await client.GetTrendingAsync(20, CancellationToken.None);

        Assert.Single(result);
        var (request, body) = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://api.na-backend.odysee.com/api/v1/proxy?m=claim_search", request.RequestUri!.AbsoluteUri);
        Assert.Equal("application/json-rpc", request.Content!.Headers.ContentType!.MediaType);

        using var doc = JsonDocument.Parse(body!);
        Assert.Equal("claim_search", doc.RootElement.GetProperty("method").GetString());
        var p = doc.RootElement.GetProperty("params");
        Assert.Equal("<=0", p.GetProperty("fee_amount").GetString());
        Assert.True(p.GetProperty("has_source").GetBoolean());
        Assert.Equal(new[] { "video" }, p.GetProperty("stream_types").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(new[] { "stream" }, p.GetProperty("claim_type").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(new[] { "video/mp4" }, p.GetProperty("media_types").EnumerateArray().Select(e => e.GetString()));
        var notTags = p.GetProperty("not_tags").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Contains("c:members-only", notTags);
        Assert.Contains("c:purchase", notTags);
        Assert.Contains("c:rental", notTags);
        Assert.Contains("c:unlisted", notTags);
        Assert.Equal(new[] { "trending_group", "trending_mixed" }, p.GetProperty("order_by").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(60, p.GetProperty("page_size").GetInt32()); // sur-échantillonnage ×3 avant la garde
    }

    [Fact]
    public async Task Trending_AppliesGuard_AndTruncates()
    {
        var paid = Claims.Free("1111111111111111111111111111111111111111");
        paid.Value!.Tags = new() { "c:purchase:3" };
        var members = Claims.Free("2222222222222222222222222222222222222222");
        members.Value!.Tags = new() { "c:members-only" };
        var ok1 = Claims.Free("3333333333333333333333333333333333333333");
        var ok2 = Claims.Free("4444444444444444444444444444444444444444");
        var handler = new FakeHttpMessageHandler((_, _) => Claims.Json(Claims.ClaimSearchJson(paid, members, ok1, ok2)));
        var client = Create(handler, out _);

        var result = await client.GetTrendingAsync(1, CancellationToken.None);

        Assert.Equal(new[] { ok1.ClaimId }, result.Select(c => c.ClaimId));
    }

    [Fact]
    public async Task Recent_ExcludesFutureReleases_InQuery()
    {
        var handler = new FakeHttpMessageHandler((_, _) => Claims.Json(Claims.ClaimSearchJson()));
        var client = Create(handler, out _);
        await client.GetRecentAsync(20, CancellationToken.None);
        using var doc = JsonDocument.Parse(handler.Requests[0].Body!);
        var p = doc.RootElement.GetProperty("params");
        Assert.Equal("<" + Claims.Now.ToUnixTimeSeconds(), p.GetProperty("release_time").GetString());
        Assert.Equal("release_time", p.GetProperty("order_by")[0].GetString());
    }

    [Fact]
    public async Task Lists_AreCached()
    {
        var handler = new FakeHttpMessageHandler((_, _) => Claims.Json(Claims.ClaimSearchJson(Claims.Free())));
        var client = Create(handler, out _);
        await client.GetTrendingAsync(20, CancellationToken.None);
        await client.GetTrendingAsync(20, CancellationToken.None);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task JsonRpcError_Throws()
    {
        var handler = new FakeHttpMessageHandler((_, _) => Claims.Json("{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32603,\"message\":\"EOF\"},\"id\":1}"));
        var client = Create(handler, out _);
        await Assert.ThrowsAsync<OdyseeApiException>(() => client.GetTrendingAsync(20, CancellationToken.None));
    }

    [Fact]
    public async Task HttpError_Throws()
    {
        var handler = new FakeHttpMessageHandler((_, _) => new HttpResponseMessage(HttpStatusCode.BadGateway));
        var client = Create(handler, out _);
        await Assert.ThrowsAsync<OdyseeApiException>(() => client.GetRecentAsync(20, CancellationToken.None));
    }

    [Fact]
    public async Task MalformedClaim_IsDropped_WithoutBreakingTheList()
    {
        // Avant F1, ce claim (release_time "", sd_hash de 8 caractères) passait la garde. Il doit maintenant être
        // écarté, sans faire échouer la page : le claim valide de la même réponse est conservé.
        var valid = JsonSerializer.Serialize(Claims.Free("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"));
        var json = """
        {"jsonrpc":"2.0","result":{"items":[{"claim_id":"ee58d95e7e42ec9479e13b28d57556f9ffb373dc","name":"n","value_type":"stream","timestamp":1779000000,
         "value":{"title":"t","release_time":"","stream_type":"video","video":{"duration":"12","width":"abc"},
         "source":{"media_type":"video/mp4","sd_hash":"786fca00","size":"361921226"}}},
        """ + valid + "]},\"id\":1}";
        var handler = new FakeHttpMessageHandler((_, _) => Claims.Json(json));
        var client = Create(handler, out _);
        var claim = Assert.Single(await client.GetTrendingAsync(20, CancellationToken.None));
        Assert.Equal("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", claim.ClaimId);
    }

    [Fact]
    public void LenientNumbers_AreParsed_AndUnreadableReleaseTimeIsFlagged()
    {
        const string json = """
        {"claim_id":"ee58d95e7e42ec9479e13b28d57556f9ffb373dc","name":"n","value_type":"stream","timestamp":1779000000,
         "value":{"title":"t","release_time":"","stream_type":"video","video":{"duration":"12","width":"abc"},
         "source":{"media_type":"video/mp4","sd_hash":"786fca00","size":"361921226"}}}
        """;
        var claim = JsonSerializer.Deserialize<OdyseeClaim>(json)!;
        Assert.Null(claim.Value!.ReleaseTime);
        Assert.Equal(TimestampState.Unreadable, claim.Value.ReleaseTimeState);
        Assert.Equal(12, claim.Value.Video!.Duration);
        Assert.Null(claim.Value.Video.Width);
        Assert.Equal(361921226, claim.Value.Source!.Size);
    }

    [Fact]
    public async Task Search_UsesLighthouse_ThenHydrates_KeepingOrder_AndGuard()
    {
        var a = Claims.Free("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
        var b = Claims.Free("bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb");
        var paid = Claims.Free("cccccccccccccccccccccccccccccccccccccccc");
        paid.Value!.Fee = Claims.Fee("\"1\"");
        var handler = new FakeHttpMessageHandler((req, _) =>
            req.RequestUri!.Host == "lighthouse.odysee.tv"
                ? Claims.Json("[{\"claimId\":\"" + b.ClaimId + "\",\"name\":\"x\"},{\"claimId\":\"" + paid.ClaimId + "\",\"name\":\"y\"},{\"claimId\":\"" + a.ClaimId + "\",\"name\":\"z\"},{\"claimId\":\"bad\"}]")
                : Claims.Json(Claims.ClaimSearchJson(a, paid, b)));
        var client = Create(handler, out _);

        var result = await client.SearchAsync("linux", 20, CancellationToken.None);

        Assert.Equal(new[] { b.ClaimId, a.ClaimId }, result.Select(c => c.ClaimId));
        Assert.Equal(2, handler.Requests.Count);
        var lighthouse = handler.Requests[0].Request.RequestUri!;
        Assert.Equal("/search", lighthouse.AbsolutePath);
        Assert.Contains("s=linux", lighthouse.Query, StringComparison.Ordinal);
        Assert.Contains("free_only=true", lighthouse.Query, StringComparison.Ordinal);
        Assert.Contains("claimType=file", lighthouse.Query, StringComparison.Ordinal);
        Assert.Contains("mediaType=video", lighthouse.Query, StringComparison.Ordinal);
        Assert.Contains("nsfw=false", lighthouse.Query, StringComparison.Ordinal);
        using var doc = JsonDocument.Parse(handler.Requests[1].Body!);
        var ids = doc.RootElement.GetProperty("params").GetProperty("claim_ids").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Equal(new[] { b.ClaimId, paid.ClaimId, a.ClaimId }, ids);
    }

    [Fact]
    public async Task GetClaimById_HonorsMaxAge()
    {
        var handler = new FakeHttpMessageHandler((_, _) => Claims.Json(Claims.ClaimSearchJson(Claims.Free())));
        var time = new FixedTimeProvider(Claims.Now);
        var client = new OdyseeClient(new FakeHttpClientFactory(handler), new MemoryCache(new MemoryCacheOptions()), NullLogger<OdyseeClient>.Instance, time);

        Assert.NotNull(await client.GetClaimByIdAsync(Claims.FreeId, TimeSpan.FromSeconds(60), CancellationToken.None));
        time.Now += TimeSpan.FromSeconds(30);
        await client.GetClaimByIdAsync(Claims.FreeId, TimeSpan.FromSeconds(60), CancellationToken.None);
        Assert.Single(handler.Requests);
        time.Now += TimeSpan.FromSeconds(40);
        await client.GetClaimByIdAsync(Claims.FreeId, TimeSpan.FromSeconds(60), CancellationToken.None);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task Resolve_ReturnsNullOnNotFound()
    {
        const string json = "{\"jsonrpc\":\"2.0\",\"result\":{\"lbry://nope#1\":{\"error\":{\"name\":\"NOT_FOUND\",\"text\":\"Could not find claim\"}}},\"id\":1}";
        var handler = new FakeHttpMessageHandler((_, _) => Claims.Json(json));
        var client = Create(handler, out _);
        Assert.Null(await client.ResolveAsync("lbry://nope#1", CancellationToken.None));
        using var doc = JsonDocument.Parse(handler.Requests[0].Body!);
        Assert.Equal("resolve", doc.RootElement.GetProperty("method").GetString());
    }

    [Fact]
    public async Task Throttle_LimitsConcurrency()
    {
        using var throttle = new OdyseeRequestThrottle(2);
        var inFlight = 0;
        var maxSeen = 0;
        var gate = new TaskCompletionSource();
        var inner = new FakeAsyncHandler(async () =>
        {
            var now = Interlocked.Increment(ref inFlight);
            InterlockedMax(ref maxSeen, now);
            await gate.Task;
            Interlocked.Decrement(ref inFlight);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var handler = new OdyseeThrottleHandler(throttle) { InnerHandler = inner };
        using var http = new HttpClient(handler);
        var tasks = Enumerable.Range(0, 5).Select(_ => http.GetAsync(new Uri("https://example.invalid/"))).ToArray();
        await Task.Delay(100);
        Assert.Equal(2, maxSeen);
        gate.SetResult();
        await Task.WhenAll(tasks);
        Assert.Equal(2, maxSeen);
        Assert.Equal(2, throttle.CurrentCount);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }

    private sealed class FakeAsyncHandler : HttpMessageHandler
    {
        private readonly Func<Task<HttpResponseMessage>> _responder;

        public FakeAsyncHandler(Func<Task<HttpResponseMessage>> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => _responder();
    }
}
