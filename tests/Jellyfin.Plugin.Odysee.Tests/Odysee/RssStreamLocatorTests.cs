using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Diagnostics;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions;
using Jellyfin.Plugin.Odysee.Odysee.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Odysee;

/// <summary>ADR-003 V5 quinquies (RS-M9), ADR-001 V3 : voie RSS, aucune redirection suivie, aucun réessai.</summary>
public class RssStreamLocatorTests
{
    private static readonly string _signed =
        "https://player.odycdn.com/v6/streams/" + Claims.FreeId + "/786fca.mp4?download=true&rss_exp=" + (Claims.Now.ToUnixTimeSeconds() + 600) + "&rss_sig=SIG";

    private static VerifiedFreeClaim Verified()
        => ClaimAccessGuard.Evaluate(Claims.Free(), Claims.Now).Verified ?? throw new InvalidOperationException("claim refusé");

    private static (RssStreamLocator Locator, FakeHttpMessageHandler Handler, FakeHttpClientFactory Factory) Create(Func<HttpRequestMessage, HttpResponseMessage> respond, PluginMetrics? metrics = null)
    {
        var handler = new FakeHttpMessageHandler((request, _) => respond(request));
        var factory = new FakeHttpClientFactory(handler);
        return (new RssStreamLocator(factory, NullLogger<RssStreamLocator>.Instance, new FixedTimeProvider(Claims.Now), metrics), handler, factory);
    }

    private static HttpResponseMessage Redirect(string? location, HttpStatusCode code = HttpStatusCode.Found)
    {
        var response = new HttpResponseMessage(code);
        if (location is not null)
        {
            response.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
        }

        return response;
    }

    [Fact]
    public async Task Free_OneHeadWithoutRedirect_ReturnsSignedUrlAndExpiry()
    {
        var (locator, handler, factory) = Create(_ => Redirect(_signed));

        var result = await locator.LocateAsync(Verified(), CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(_signed, result!.Url.AbsoluteUri);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(Claims.Now.ToUnixTimeSeconds() + 600), result.ExpiresAt);
        var request = Assert.Single(handler.Requests).Request;
        Assert.Equal(HttpMethod.Head, request.Method);
        Assert.Equal("https://odysee.com/$/rss/media/channel-roundup-may-2026/" + Claims.FreeId + "/786fca.mp4", request.RequestUri!.AbsoluteUri);
        Assert.Equal(new[] { OdyseeConstants.HttpClientNoRedirectName }, factory.CreatedNames);
    }

    [Theory]
    [InlineData(HttpStatusCode.MovedPermanently)]
    [InlineData(HttpStatusCode.Found)]
    [InlineData(HttpStatusCode.SeeOther)]
    [InlineData(HttpStatusCode.TemporaryRedirect)]
    [InlineData(HttpStatusCode.PermanentRedirect)]
    public async Task EveryRedirectStatus_IsAccepted_WhenTheTargetIsTrusted(HttpStatusCode status)
    {
        var (locator, _, _) = Create(_ => Redirect(_signed, status));
        Assert.NotNull(await locator.LocateAsync(Verified(), CancellationToken.None));
    }

    [Fact]
    public async Task NotFound_ReturnsNull_WithoutRetry()
    {
        var (locator, handler, _) = Create(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        Assert.Null(await locator.LocateAsync(Verified(), CancellationToken.None));
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("http://player.odycdn.com/v6/streams/x/786fca.mp4")]
    [InlineData("https://player.odycdn.com:8443/v6/streams/x/786fca.mp4")]
    [InlineData("https://evil.example/v6/streams/x/786fca.mp4")]
    [InlineData("https://player.odycdn.com.evil.example/x.mp4")]
    [InlineData("https://user:pass@player.odycdn.com/x.mp4")]
    [InlineData("https://203.0.113.9/x.mp4")]
    [InlineData("https://[2001:db8::1]/x.mp4")]
    [InlineData("/v6/streams/x/786fca.mp4")]
    public async Task UntrustedLocation_IsRejected_WithoutLeakingIt(string location)
    {
        var (locator, handler, _) = Create(_ => Redirect(location));

        var ex = await Assert.ThrowsAsync<OdyseeApiException>(() => locator.LocateAsync(Verified(), CancellationToken.None));

        Assert.Equal(OdyseeApiErrorKind.UntrustedRedirect, ex.Kind);
        Assert.DoesNotContain("evil", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("odycdn", ex.Message, StringComparison.Ordinal);
        Assert.Single(handler.Requests); // aucune redirection suivie, aucun réessai
    }

    [Fact]
    public async Task RedirectWithoutLocation_IsRejected()
    {
        var (locator, _, _) = Create(_ => Redirect(null));
        var ex = await Assert.ThrowsAsync<OdyseeApiException>(() => locator.LocateAsync(Verified(), CancellationToken.None));
        Assert.Equal(OdyseeApiErrorKind.UntrustedRedirect, ex.Kind);
    }

    [Fact]
    public async Task RejectedRedirect_IsNotRemembered_NextCallHeadsAgain()
    {
        var calls = 0;
        var (locator, handler, _) = Create(_ => ++calls == 1 ? Redirect("https://evil.example/x.mp4") : Redirect(_signed));

        await Assert.ThrowsAsync<OdyseeApiException>(() => locator.LocateAsync(Verified(), CancellationToken.None));
        var second = await locator.LocateAsync(Verified(), CancellationToken.None);

        Assert.NotNull(second);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.PartialContent)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.BadGateway)]
    public async Task OtherStatuses_AreTypedErrors_NeverRetried(HttpStatusCode status)
    {
        var (locator, handler, _) = Create(_ => new HttpResponseMessage(status));
        var ex = await Assert.ThrowsAsync<OdyseeApiException>(() => locator.LocateAsync(Verified(), CancellationToken.None));
        Assert.Equal(OdyseeApiErrorKind.Http, ex.Kind);
        Assert.Equal((int)status, ex.StatusCode);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task TooManyRequests_IsRateLimited_WithRetryAfter_NeverRetried()
    {
        var (locator, handler, _) = Create(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(90));
            return response;
        });
        var ex = await Assert.ThrowsAsync<OdyseeApiException>(() => locator.LocateAsync(Verified(), CancellationToken.None));
        Assert.Equal(OdyseeApiErrorKind.RateLimited, ex.Kind);
        Assert.Equal(TimeSpan.FromSeconds(90), ex.RetryAfter);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task TransportFailure_IsNotRetried()
    {
        var (locator, handler, _) = Create(_ => throw new HttpRequestException("down"));
        var ex = await Assert.ThrowsAsync<OdyseeApiException>(() => locator.LocateAsync(Verified(), CancellationToken.None));
        Assert.Equal(OdyseeApiErrorKind.Transport, ex.Kind);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Circuit_OpensAfterFiveFailures_ThenNoHeadIsSent()
    {
        var (locator, handler, _) = Create(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        for (var i = 0; i < OdyseeCallExecutor.FailureThreshold; i++)
        {
            await Assert.ThrowsAsync<OdyseeApiException>(() => locator.LocateAsync(Verified(), CancellationToken.None));
        }

        var ex = await Assert.ThrowsAsync<OdyseeApiException>(() => locator.LocateAsync(Verified(), CancellationToken.None));
        Assert.Equal(OdyseeApiErrorKind.CircuitOpen, ex.Kind);
        Assert.Equal(OdyseeCallExecutor.FailureThreshold, handler.Requests.Count);
    }

    [Fact]
    public async Task CountsRssResolutions_OnlyWhenHeadIsSent()
    {
        var metrics = new PluginMetrics(new FixedTimeProvider(Claims.Now));
        var (locator, _, _) = Create(_ => Redirect(_signed), metrics);
        await locator.LocateAsync(Verified(), CancellationToken.None);
        await locator.LocateAsync(Verified(), CancellationToken.None);
        Assert.Equal(2, metrics.Snapshot().Counters[PluginCounter.RssResolutions]);
    }

    [Fact]
    public async Task OnlyAVerifiedClaimIsAccepted()
        => await Assert.ThrowsAsync<ArgumentNullException>(() => Create(_ => Redirect(_signed)).Locator.LocateAsync(null!, CancellationToken.None));

    [Fact]
    public void InterfaceAcceptsNothingButAVerifiedClaim()
        => Assert.Equal(typeof(VerifiedFreeClaim), typeof(IOdyseeStreamLocator).GetMethod(nameof(IOdyseeStreamLocator.LocateAsync))!.GetParameters().First().ParameterType);
}
