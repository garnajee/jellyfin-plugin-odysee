using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions;
using Jellyfin.Plugin.Odysee.Odysee.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Odysee;

public class LighthouseClientTests
{
    private static LighthouseClient Create(FakeHttpMessageHandler handler)
        => new(new FakeHttpClientFactory(handler), NullLogger<LighthouseClient>.Instance, new FixedTimeProvider(Claims.Now));

    private static HttpResponseMessage Hits(string json)
    {
        // Atypical Content-Type from lighthouse (api-inventory §2.1): the response must remain readable.
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
        response.Content.Headers.TryAddWithoutValidation("Content-Type", "application/json; charset=utf-8; application/x-www-form-urlencoded");
        return response;
    }

    [Fact]
    public async Task Search_BodyLargerThanTheLimit_IsRefusedAsParseError()
    {
        var huge = "[" + new string(' ', OdyseeConstants.MaxResponseBytes + 1024) + "]";
        var handler = new FakeHttpMessageHandler((_, _) => Hits(huge));
        var ex = await Assert.ThrowsAsync<OdyseeApiException>(() => Create(handler).SearchAsync("linux", 0, 20, CancellationToken.None));
        Assert.Equal(OdyseeApiErrorKind.Parse, ex.Kind);
    }

    [Fact]
    public async Task Search_ReturnsValidDistinctIds_InRelevanceOrder()
    {
        var a = new string('a', 40);
        var b = new string('b', 40);
        var handler = new FakeHttpMessageHandler((_, _) => Hits(
            "[{\"claimId\":\"" + b + "\",\"name\":\"x\"},null,{\"claimId\":\"bad\"},{\"claimId\":\"" + a + "\"},{\"claimId\":\"" + b + "\"}]"));

        var ids = await Create(handler).SearchAsync("linux", 0, 20, CancellationToken.None);

        Assert.Equal(new[] { b, a }, ids);
        var request = Assert.Single(handler.Requests).Request;
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("lighthouse.odysee.tv", request.RequestUri!.Host);
        Assert.Equal("/search", request.RequestUri.AbsolutePath);
        var query = request.RequestUri.Query;
        Assert.Contains("s=linux", query, StringComparison.Ordinal);
        Assert.Contains("size=20", query, StringComparison.Ordinal);
        Assert.Contains("from=0", query, StringComparison.Ordinal);
        Assert.Contains("free_only=true", query, StringComparison.Ordinal);
        Assert.Contains("claimType=file", query, StringComparison.Ordinal);
        Assert.Contains("mediaType=video", query, StringComparison.Ordinal);
        Assert.Contains("nsfw=false", query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Search_EscapesTheTerm_AndClampsPaging()
    {
        var handler = new FakeHttpMessageHandler((_, _) => Hits("[]"));
        await Create(handler).SearchAsync("a&b=c d", -5, 5000, CancellationToken.None);
        var query = handler.Requests[0].Request.RequestUri!.Query;
        Assert.Contains("s=a%26b%3Dc%20d", query, StringComparison.Ordinal);
        Assert.Contains("from=0", query, StringComparison.Ordinal);
        Assert.Contains("size=" + LighthouseClient.MaxPageSize, query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Failure_NeverLeaksTheTerm()
    {
        var handler = new FakeHttpMessageHandler((_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        var ex = await Assert.ThrowsAsync<OdyseeApiException>(() => Create(handler).SearchAsync("very-private-term", 0, 10, CancellationToken.None));
        Assert.Equal(503, ex.StatusCode);
        Assert.DoesNotContain("private", ex.Message, StringComparison.Ordinal);
        Assert.Equal(2, handler.Requests.Count); // 503: one retry
    }

    [Fact]
    public async Task Redirect_IsNotFollowed_AndUnreadableBodyIsAParseError()
    {
        var redirect = new FakeHttpMessageHandler((_, _) => new HttpResponseMessage(HttpStatusCode.MovedPermanently));
        var ex = await Assert.ThrowsAsync<OdyseeApiException>(() => Create(redirect).SearchAsync("x", 0, 10, CancellationToken.None));
        Assert.Equal(301, ex.StatusCode);
        Assert.Single(redirect.Requests);

        var garbage = new FakeHttpMessageHandler((_, _) => Hits("{not an array"));
        var parse = await Assert.ThrowsAsync<OdyseeApiException>(() => Create(garbage).SearchAsync("x", 0, 10, CancellationToken.None));
        Assert.Equal(OdyseeApiErrorKind.Parse, parse.Kind);
    }

    [Fact]
    public async Task BlankTerm_IsRejected()
        => await Assert.ThrowsAnyAsync<ArgumentException>(() => Create(new FakeHttpMessageHandler((_, _) => Hits("[]"))).SearchAsync(" ", 0, 10, CancellationToken.None));

    [Fact]
    public async Task SearchChannels_AsksForChannels_WithoutVideoOrPriceFilters()
    {
        var a = new string('a', 40);
        var handler = new FakeHttpMessageHandler((_, _) => Hits("[{\"channel_claim_id\":null,\"claimId\":\"" + a + "\",\"name\":\"@Linux\"},{\"claimId\":\"bad\"}]"));

        var ids = await Create(handler).SearchChannelsAsync("linux", 0, 20, CancellationToken.None);

        Assert.Equal(new[] { a }, ids);
        var query = Assert.Single(handler.Requests).Request.RequestUri!.Query;
        Assert.Contains("claimType=channel", query, StringComparison.Ordinal);
        Assert.Contains("nsfw=false", query, StringComparison.Ordinal);
        Assert.DoesNotContain("mediaType", query, StringComparison.Ordinal);
        Assert.DoesNotContain("free_only", query, StringComparison.Ordinal);
    }
}
