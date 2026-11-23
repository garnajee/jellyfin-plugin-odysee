using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions;
using Jellyfin.Plugin.Odysee.Odysee.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Odysee.IntegrationTests;

/// <summary>
/// Rejeu des réponses réelles anonymisées par les clients remplaçables (lot L3) : le gestionnaire HTTP espion ne touche
/// jamais le réseau.
/// </summary>
public class ClientFixtureReplayTests
{
    private static readonly DateTimeOffset _capturedAt = new(2026, 11, 22, 20, 12, 30, TimeSpan.Zero);

    private static HttpResponseMessage Ok(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    [Fact]
    public async Task LighthouseFixture_IsReplayed_ThroughTheTextSearchClient()
    {
        using var doc = JsonDocument.Parse(Fixtures.Read("lighthouse.search.json"));
        var body = doc.RootElement.GetProperty("body");
        var expected = body.EnumerateArray().Select(e => e.GetProperty("claimId").GetString()!).ToList();
        Assert.Equal(3, expected.Count);
        var spy = new SpyHttpMessageHandler((_, _) => Ok(body.GetRawText()));
        var client = new LighthouseClient(new SpyHttpClientFactory(spy), NullLogger<LighthouseClient>.Instance, new FixedTimeProvider(_capturedAt));

        var ids = await client.SearchAsync("linux", 0, 5, CancellationToken.None);

        Assert.Equal(expected, ids);
        var request = Assert.Single(spy.Requests);
        Assert.Equal("lighthouse.odysee.tv", request.Uri.Host);
    }

    [Fact]
    public async Task ResolveFixture_IsReplayed_ThroughTheCatalogClient()
    {
        var spy = new SpyHttpMessageHandler((_, _) => Ok(Fixtures.Read("resolve.free.json")));
        var client = new SdkProxyClient(new SpyHttpClientFactory(spy), NullLogger<SdkProxyClient>.Instance, new FixedTimeProvider(_capturedAt));

        var claim = await client.ResolveAsync("lbry://@Odysee#8/channel-roundup-may-2026#e", CancellationToken.None);

        Assert.NotNull(claim);
        Assert.Equal("ee58d95e7e42ec9479e13b28d57556f9ffb373dc", claim!.ClaimId);
        Assert.True(ClaimAccessGuard.Evaluate(claim, _capturedAt).IsAllowed);
        var request = Assert.Single(spy.Requests);
        Assert.Contains("\"method\":\"resolve\"", request.Body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("claim_search.free.json", true)]
    [InlineData("claim_search.paid.json", false)]
    [InlineData("claim_search.purchase.json", false)]
    [InlineData("claim_search.members.json", false)]
    public async Task ClaimSearchFixtures_AreReturnedRaw_AndTheGuardDecidesAfterwards(string fixture, bool allowed)
    {
        var spy = new SpyHttpMessageHandler((_, _) => Ok(Fixtures.Read(fixture)));
        var client = new SdkProxyClient(new SpyHttpClientFactory(spy), NullLogger<SdkProxyClient>.Instance, new FixedTimeProvider(_capturedAt));

        var claims = await client.SearchClaimsAsync(new ClaimQuery { Order = ClaimOrder.AsRequested, ClaimIds = [Fixtures.SingleClaim(fixture).ClaimId!] }, CancellationToken.None);

        var claim = Assert.Single(claims);
        Assert.Equal(allowed, ClaimAccessGuard.Evaluate(claim, _capturedAt).IsAllowed);
        Assert.DoesNotContain(spy.Requests, r => r.Uri.AbsoluteUri.Contains("/$/rss/", StringComparison.Ordinal));
        Assert.DoesNotContain(spy.Requests, r => (r.Body ?? string.Empty).Contains("\"method\":\"get\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NoRedirectIsFollowed_ByTheProxyClient()
    {
        var spy = new SpyHttpMessageHandler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Found);
            response.Headers.Location = new Uri("https://evil.example/");
            return response;
        });
        var client = new SdkProxyClient(new SpyHttpClientFactory(spy), NullLogger<SdkProxyClient>.Instance, new FixedTimeProvider(_capturedAt));

        await Assert.ThrowsAsync<OdyseeApiException>(() => client.SearchClaimsAsync(new ClaimQuery(), CancellationToken.None));

        Assert.Equal(new List<string> { "api.na-backend.odysee.com" }, spy.Requests.Select(r => r.Uri.Host).ToList());
    }
}
