using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions;
using Jellyfin.Plugin.Odysee.Odysee.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Odysee;

public class SdkProxyClientTests
{
    private static SdkProxyClient Create(FakeHttpMessageHandler handler, FixedTimeProvider? time = null)
        => new(new FakeHttpClientFactory(handler), NullLogger<SdkProxyClient>.Instance, time ?? new FixedTimeProvider(Claims.Now));

    private static JsonElement Params(FakeHttpMessageHandler handler, int index = 0)
        => JsonDocument.Parse(handler.Requests[index].Body!).RootElement.GetProperty("params").Clone();

    private static IEnumerable<string?> Strings(JsonElement array) => array.EnumerateArray().Select(e => e.GetString());

    [Fact]
    public async Task Trending_SendsFreeOnlyJsonRpcQuery()
    {
        var handler = new FakeHttpMessageHandler((_, _) => Claims.Json(Claims.ClaimSearchJson(Claims.Free())));
        var client = Create(handler);

        var result = await client.SearchClaimsAsync(new ClaimQuery { Order = ClaimOrder.Trending, PageSize = 60 }, CancellationToken.None);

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
        Assert.Equal(new[] { "video" }, Strings(p.GetProperty("stream_types")));
        Assert.Equal(new[] { "stream" }, Strings(p.GetProperty("claim_type")));
        Assert.Equal(new[] { "video/mp4" }, Strings(p.GetProperty("media_types")));
        var notTags = Strings(p.GetProperty("not_tags")).ToList();
        Assert.Contains("c:members-only", notTags);
        Assert.Contains("c:purchase", notTags);
        Assert.Contains("c:rental", notTags);
        Assert.Contains("c:unlisted", notTags);
        Assert.Equal(new[] { "trending_group", "trending_mixed" }, Strings(p.GetProperty("order_by")));
        Assert.Equal(60, p.GetProperty("page_size").GetInt32());
    }

    [Fact]
    public async Task Recent_ExcludesFutureReleases_InQuery()
    {
        var handler = new FakeHttpMessageHandler((_, _) => Claims.Json(Claims.ClaimSearchJson()));
        await Create(handler).SearchClaimsAsync(new ClaimQuery { Order = ClaimOrder.Recent }, CancellationToken.None);
        var p = Params(handler);
        Assert.Equal("<" + Claims.Now.ToUnixTimeSeconds(), p.GetProperty("release_time").GetString());
        Assert.Equal("release_time", p.GetProperty("order_by")[0].GetString());
    }

    [Fact]
    public async Task FreeOnlyFalse_SendsNoPriceOrTagFilter()
    {
        var handler = new FakeHttpMessageHandler((_, _) => Claims.Json(Claims.ClaimSearchJson()));
        await Create(handler).SearchClaimsAsync(new ClaimQuery { FreeOnly = false }, CancellationToken.None);
        var p = Params(handler);
        Assert.False(p.TryGetProperty("fee_amount", out _));
        Assert.False(p.TryGetProperty("not_tags", out _));
    }

    [Fact]
    public async Task ChannelIds_AreSent_AndInvalidOnesDropped()
    {
        var handler = new FakeHttpMessageHandler((_, _) => Claims.Json(Claims.ClaimSearchJson()));
        await Create(handler).SearchClaimsAsync(new ClaimQuery { ChannelIds = [Claims.FreeId, "not-an-id", Claims.FreeId] }, CancellationToken.None);
        Assert.Equal(new[] { Claims.FreeId }, Strings(Params(handler).GetProperty("channel_ids")));
    }

    [Fact]
    public async Task AsRequested_HydratesWithoutFilters_AndDropsInvalidIds()
    {
        var handler = new FakeHttpMessageHandler((_, _) => Claims.Json(Claims.ClaimSearchJson(Claims.Free())));
        var other = new string('b', 40);
        await Create(handler).SearchClaimsAsync(new ClaimQuery { Order = ClaimOrder.AsRequested, ClaimIds = [other, "bad", Claims.FreeId, other] }, CancellationToken.None);
        var p = Params(handler);
        Assert.Equal(new[] { other, Claims.FreeId }, Strings(p.GetProperty("claim_ids")));
        Assert.Equal(2, p.GetProperty("page_size").GetInt32());
        Assert.False(p.TryGetProperty("fee_amount", out _));
        Assert.False(p.TryGetProperty("claim_type", out _));
    }

    [Fact]
    public async Task AsRequested_WithoutValidIds_EmitsNoCall()
    {
        var handler = new FakeHttpMessageHandler((_, _) => Claims.Json(Claims.ClaimSearchJson()));
        var result = await Create(handler).SearchClaimsAsync(new ClaimQuery { Order = ClaimOrder.AsRequested, ClaimIds = ["bad"] }, CancellationToken.None);
        Assert.Empty(result);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task ClaimsAreReturnedRaw_WithoutGuard()
    {
        var paid = Claims.Free();
        paid.Value!.Tags = new() { "c:purchase:3" };
        var handler = new FakeHttpMessageHandler((_, _) => Claims.Json(Claims.ClaimSearchJson(paid)));
        var result = await Create(handler).SearchClaimsAsync(new ClaimQuery(), CancellationToken.None);
        Assert.Single(result);
    }

    [Fact]
    public async Task JsonRpcError_ThrowsTypedError_WithoutRpcMessage()
    {
        var handler = new FakeHttpMessageHandler((_, _) => Claims.Json("{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32500,\"message\":\"secret-host.internal\"},\"id\":1}"));
        var ex = await Assert.ThrowsAsync<OdyseeApiException>(() => Create(handler).SearchClaimsAsync(new ClaimQuery(), CancellationToken.None));
        Assert.Equal(OdyseeApiErrorKind.JsonRpc, ex.Kind);
        Assert.Equal(-32500, ex.RpcCode);
        Assert.DoesNotContain("secret-host", ex.Message, StringComparison.Ordinal);
        Assert.Single(handler.Requests); // erreur non transitoire : pas de réessai
    }

    [Fact]
    public async Task JsonRpcEof_IsRetriedOnce()
    {
        var handler = new FakeHttpMessageHandler((_, _) => Claims.Json("{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32603,\"message\":\"rpc call resolve() on http://lbrynet-b-33: EOF\"},\"id\":1}"));
        var ex = await Assert.ThrowsAsync<OdyseeApiException>(() => Create(handler).SearchClaimsAsync(new ClaimQuery(), CancellationToken.None));
        Assert.Equal(OdyseeApiErrorKind.JsonRpc, ex.Kind);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task HttpError_ThrowsTyped_AndTransientOnesAreRetriedOnce()
    {
        var handler = new FakeHttpMessageHandler((_, _) => new HttpResponseMessage(HttpStatusCode.BadGateway));
        var ex = await Assert.ThrowsAsync<OdyseeApiException>(() => Create(handler).SearchClaimsAsync(new ClaimQuery(), CancellationToken.None));
        Assert.Equal(OdyseeApiErrorKind.Http, ex.Kind);
        Assert.Equal(502, ex.StatusCode);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task Redirect_IsAnError_AndIsNotFollowed()
    {
        var handler = new FakeHttpMessageHandler((_, _) =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.Found);
            r.Headers.Location = new Uri("https://evil.example/");
            return r;
        });
        var ex = await Assert.ThrowsAsync<OdyseeApiException>(() => Create(handler).SearchClaimsAsync(new ClaimQuery(), CancellationToken.None));
        Assert.Equal(302, ex.StatusCode);
        Assert.Single(handler.Requests);
        Assert.DoesNotContain("evil", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RateLimited_IsTyped_AndNotRetried()
    {
        var handler = new FakeHttpMessageHandler((_, _) => new HttpResponseMessage(HttpStatusCode.TooManyRequests));
        var ex = await Assert.ThrowsAsync<OdyseeApiException>(() => Create(handler).SearchClaimsAsync(new ClaimQuery(), CancellationToken.None));
        Assert.Equal(OdyseeApiErrorKind.RateLimited, ex.Kind);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task UnreadableBody_IsAParseError()
    {
        var handler = new FakeHttpMessageHandler((_, _) => Claims.Json("not json"));
        var ex = await Assert.ThrowsAsync<OdyseeApiException>(() => Create(handler).SearchClaimsAsync(new ClaimQuery(), CancellationToken.None));
        Assert.Equal(OdyseeApiErrorKind.Parse, ex.Kind);
    }

    [Fact]
    public async Task MalformedClaim_DoesNotBreakTheList()
    {
        // Avant F1, ce claim (release_time "", sd_hash de 8 caractères) passait la garde : la page reste lisible.
        var valid = JsonSerializer.Serialize(Claims.Free("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"));
        var json = """
        {"jsonrpc":"2.0","result":{"items":[{"claim_id":"ee58d95e7e42ec9479e13b28d57556f9ffb373dc","name":"n","value_type":"stream","timestamp":1779000000,
         "value":{"title":"t","release_time":"","stream_type":"video","video":{"duration":"12","width":"abc"},
         "source":{"media_type":"video/mp4","sd_hash":"786fca00","size":"361921226"}}},
        """ + valid + "]},\"id\":1}";
        var handler = new FakeHttpMessageHandler((_, _) => Claims.Json(json));
        var result = await Create(handler).SearchClaimsAsync(new ClaimQuery(), CancellationToken.None);
        Assert.Equal(2, result.Count);
    }

    [Fact]
    public async Task Resolve_ReturnsNullOnNotFound_AndTheClaimOtherwise()
    {
        const string json = "{\"jsonrpc\":\"2.0\",\"result\":{\"lbry://nope#1\":{\"error\":{\"name\":\"NOT_FOUND\",\"text\":\"Could not find claim\"}}},\"id\":1}";
        var handler = new FakeHttpMessageHandler((_, _) => Claims.Json(json));
        Assert.Null(await Create(handler).ResolveAsync("lbry://nope#1", CancellationToken.None));
        using var doc = JsonDocument.Parse(handler.Requests[0].Body!);
        Assert.Equal("resolve", doc.RootElement.GetProperty("method").GetString());

        var ok = new FakeHttpMessageHandler((_, _) => Claims.Json("{\"jsonrpc\":\"2.0\",\"result\":{\"lbry://x#1\":" + JsonSerializer.Serialize(Claims.Free()) + "},\"id\":1}"));
        Assert.Equal(Claims.FreeId, (await Create(ok).ResolveAsync("lbry://x#1", CancellationToken.None))!.ClaimId);
    }

    [Fact]
    public async Task UsesTheApiNamedClient()
    {
        var handler = new FakeHttpMessageHandler((_, _) => Claims.Json(Claims.ClaimSearchJson()));
        var factory = new FakeHttpClientFactory(handler);
        var client = new SdkProxyClient(factory, NullLogger<SdkProxyClient>.Instance);
        await client.SearchClaimsAsync(new ClaimQuery(), CancellationToken.None);
        Assert.Equal(new[] { OdyseeConstants.HttpClientName }, factory.CreatedNames);
    }
}
