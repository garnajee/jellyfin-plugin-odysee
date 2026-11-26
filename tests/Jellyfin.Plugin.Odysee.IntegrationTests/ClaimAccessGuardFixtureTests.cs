using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Odysee.Http;
using Jellyfin.Plugin.Odysee.Playback;
using Jellyfin.Plugin.Odysee.Security;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Odysee.IntegrationTests;

/// <summary>
/// Financial guard replayed on real anonymized <c>claim_search</c> responses (capture of 2026-11-22,
/// <c>tests/fixtures/odysee/</c>), and proof by a spy HTTP handler that no RSS call nor <c>get</c> is issued
/// for a protected claim (ADR-002 V9, ADR-003 V9, ADR-008 §2).
/// </summary>
public class ClaimAccessGuardFixtureTests
{
    /// <summary>Capture instant: the fixtures' publication dates are evaluated at this instant.</summary>
    private static readonly DateTimeOffset _capturedAt = new(2026, 11, 22, 20, 12, 30, TimeSpan.Zero);

    [Theory]
    [InlineData("claim_search.free.json", ClaimAccessReason.Allowed, ClaimAvailability.Playable)]
    [InlineData("claim_search.paid.json", ClaimAccessReason.Paid, ClaimAvailability.Unavailable)]
    [InlineData("claim_search.purchase.json", ClaimAccessReason.Purchase, ClaimAvailability.Unavailable)]
    [InlineData("claim_search.members.json", ClaimAccessReason.MembersOnly, ClaimAvailability.Unavailable)]
    [InlineData("claim_search.mature.json", ClaimAccessReason.Mature, ClaimAvailability.Excluded)]
    [InlineData("claim_search.repost.json", ClaimAccessReason.NotPlayableMedia, ClaimAvailability.Excluded)]
    public void RealClaims_AreClassified(string fixture, ClaimAccessReason reason, ClaimAvailability availability)
    {
        var decision = ClaimAccessGuard.Evaluate(Fixtures.SingleClaim(fixture), _capturedAt);
        Assert.Equal(reason, decision.Reason);
        Assert.Equal(availability, decision.Availability);
        Assert.Equal(reason == ClaimAccessReason.Allowed, decision.Verified is not null);
    }

    [Fact]
    public void PaidFixture_IsAnLbcFeeAboveZero()
    {
        // The price-check mutation test only makes sense if the paid fixture really carries an LBC "fee" > 0
        // (the fiat c:purchase payment leaves "fee" absent).
        var fee = Fixtures.SingleClaim("claim_search.paid.json").Value!.Fee!;
        Assert.Equal("LBC", fee.Currency);
        Assert.True(decimal.Parse(fee.Amount.GetString()!, System.Globalization.CultureInfo.InvariantCulture) > 0);
    }

    [Fact]
    public void FreeFixture_HasAPastScheduledShowTag_AndStaysPlayable()
    {
        // Real-world finding: a published free claim carries c:scheduled:show; only a future or unreadable date refuses it.
        var claim = Fixtures.SingleClaim("claim_search.free.json");
        Assert.Contains("c:scheduled:show", claim.Value!.Tags!);
        Assert.True(ClaimAccessGuard.Evaluate(claim, _capturedAt).IsAllowed);
    }

    [Fact]
    public void FreeFixture_BeforeItsReleaseTime_IsScheduled()
    {
        var claim = Fixtures.SingleClaim("claim_search.free.json");
        var before = DateTimeOffset.FromUnixTimeSeconds(claim.Value!.ReleaseTime!.Value - 1);
        Assert.Equal(ClaimAccessReason.Scheduled, ClaimAccessGuard.Evaluate(claim, before).Reason);
    }

    [Fact]
    public void RepostFixture_IsARepost()
    {
        var claim = Fixtures.SingleClaim("claim_search.repost.json");
        Assert.Equal("repost", claim.ValueType);
    }

    [Theory]
    [InlineData("claim_search.paid.json")]
    [InlineData("claim_search.purchase.json")]
    [InlineData("claim_search.members.json")]
    [InlineData("claim_search.mature.json")]
    [InlineData("claim_search.repost.json")]
    public async Task ProtectedClaims_NeverTriggerRssOrGet(string fixture)
    {
        var claimId = Fixtures.SingleClaim(fixture).ClaimId!;
        var (resolver, spy) = CreateResolver(fixture);

        var result = await resolver.ResolveAsync(claimId, CancellationToken.None);

        Assert.NotEqual(SignedUrlStatus.Ok, result.Status);
        Assert.Null(result.Url);
        Assert.All(spy.Requests, r =>
        {
            Assert.Equal("api.na-backend.odysee.com", r.Uri.Host);
            Assert.DoesNotContain("/$/rss/", r.Uri.AbsoluteUri, StringComparison.Ordinal);
            Assert.DoesNotContain("\"method\":\"get\"", r.Body ?? string.Empty, StringComparison.Ordinal);
            Assert.Contains("\"method\":\"claim_search\"", r.Body ?? string.Empty, StringComparison.Ordinal);
        });
        Assert.Single(spy.Requests);
    }

    /// <summary>
    /// Cases without a real capture (rental, unlisted, scheduled): DERIVED IN MEMORY from the real fixture of a
    /// free claim, changing only the tags or the date (labelled "derived", not captured).
    /// </summary>
    public static TheoryData<string, ClaimAccessReason> DerivedProtectedCases() => new()
    {
        { "rental", ClaimAccessReason.Rental },
        { "rental-legacy", ClaimAccessReason.Rental },
        { "unlisted", ClaimAccessReason.Unlisted },
        { "scheduled-future", ClaimAccessReason.Scheduled },
        { "scheduled-unreadable", ClaimAccessReason.Invalid },
    };

    [Theory]
    [MemberData(nameof(DerivedProtectedCases))]
    public async Task DerivedProtectedClaims_NeverTriggerRssOrGet(string kind, ClaimAccessReason reason)
    {
        var claim = Fixtures.SingleClaim("claim_search.free.json");
        switch (kind)
        {
            case "rental":
                claim.Value!.Tags!.Add("c:rental");
                break;
            case "rental-legacy":
                claim.Value!.Tags!.Add("rental:1");
                break;
            case "unlisted":
                claim.Value!.Tags!.Add("c:unlisted");
                break;
            case "scheduled-future":
                claim.Value!.ReleaseTime = _capturedAt.ToUnixTimeSeconds() + 86400;
                break;
            default:
                claim.Value!.ReleaseTimeRaw = JsonDocument.Parse("\"not-a-date\"").RootElement.Clone();
                break;
        }

        var json = JsonSerializer.Serialize(new { jsonrpc = "2.0", result = new { items = new[] { claim } }, id = 1 });
        var (resolver, spy) = CreateResolverFromJson(json);

        var result = await resolver.ResolveAsync(claim.ClaimId!, CancellationToken.None);

        // The exact reason rules out a refusal for an unrelated cause (JSON round trip of the derived claim).
        Assert.Equal(reason, result.Reason);
        Assert.NotEqual(SignedUrlStatus.Ok, result.Status);
        Assert.Null(result.Url);
        var request = Assert.Single(spy.Requests);
        Assert.Equal("api.na-backend.odysee.com", request.Uri.Host);
        Assert.Contains("\"method\":\"claim_search\"", request.Body ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("\"method\":\"get\"", request.Body ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DerivedControl_UnmodifiedFreeClaim_ThroughTheSameRoundTrip_IsPlayable()
    {
        var claim = Fixtures.SingleClaim("claim_search.free.json");
        var json = JsonSerializer.Serialize(new { jsonrpc = "2.0", result = new { items = new[] { claim } }, id = 1 });
        var (resolver, spy) = CreateResolverFromJson(json);

        var result = await resolver.ResolveAsync(claim.ClaimId!, CancellationToken.None);

        Assert.Equal(SignedUrlStatus.Ok, result.Status);
        Assert.Single(spy.Requests, r => r.Uri.AbsoluteUri.Contains("/$/rss/media/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FreeClaim_UsesExactlyOneRssHead()
    {
        var claimId = Fixtures.SingleClaim("claim_search.free.json").ClaimId!;
        var (resolver, spy) = CreateResolver("claim_search.free.json");

        var result = await resolver.ResolveAsync(claimId, CancellationToken.None);

        Assert.Equal(SignedUrlStatus.Ok, result.Status);
        var rss = spy.Requests.Where(r => r.Uri.AbsoluteUri.Contains("/$/rss/media/", StringComparison.Ordinal)).ToList();
        var head = Assert.Single(rss);
        Assert.Equal(HttpMethod.Head, head.Method);
        Assert.Equal("https://odysee.com/$/rss/media/channel-roundup-may-2026/" + claimId + "/786fca.mp4", head.Uri.AbsoluteUri);
        Assert.DoesNotContain(spy.Requests, r => (r.Body ?? string.Empty).Contains("\"method\":\"get\"", StringComparison.Ordinal));
    }

    private static (ReservedResolver Resolver, SpyHttpMessageHandler Spy) CreateResolver(string fixture)
        => CreateResolverFromJson(Fixtures.Read(fixture));

    private static (ReservedResolver Resolver, SpyHttpMessageHandler Spy) CreateResolverFromJson(string json)
    {
        var spy = new SpyHttpMessageHandler((request, _) =>
        {
            if (request.RequestUri!.Host == "api.na-backend.odysee.com")
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            }

            var response = new HttpResponseMessage(HttpStatusCode.Found);
            response.Headers.Location = new Uri("https://player.odycdn.com/v6/streams/x/786fca.mp4?rss_exp=1795400000&rss_sig=test");
            return response;
        });
        var factory = new SpyHttpClientFactory(spy);
        var time = new FixedTimeProvider(_capturedAt);
        var limiter = new RateLimiter(time: time);
        var validator = new RedirectTargetValidator((_, _) => Task.FromResult(new[] { IPAddress.Parse("104.18.0.1") }), OdyseeUrls.AllowedRedirectHosts);
        var resolver = new SignedUrlResolver(
            new SdkProxyClient(factory, NullLogger<SdkProxyClient>.Instance, time),
            new RssStreamLocator(factory, NullLogger<RssStreamLocator>.Instance, time),
            limiter,
            validator,
            NullLogger<SignedUrlResolver>.Instance,
            time: time);
        return (new ReservedResolver(resolver, limiter), spy);
    }

    /// <summary>Resolution with a reservation already made (budget available): only the guard can refuse.</summary>
    private sealed record ReservedResolver(SignedUrlResolver Inner, RateLimiter Limiter)
    {
        public Task<SignedUrlResult> ResolveAsync(string claimId, CancellationToken cancellationToken)
        {
            Limiter.TryReserve("test-user", claimId);
            return Inner.ResolveAsync(claimId, commit: true, cancellationToken);
        }
    }
}
