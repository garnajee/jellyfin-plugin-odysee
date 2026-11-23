// PROTOTYPE phase 0
using System;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions.Models;
using Jellyfin.Plugin.Odysee.Odysee.Http;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests;

public class OdyseeUrlsTests
{
    [Fact]
    public void RssUrl_MatchesObservedFormat()
    {
        // Format testé le 2026-11-19 : https://odysee.com/$/rss/media/channel-roundup-may-2026/ee58…/786fca.mp4
        var url = OdyseeUrls.BuildRssMediaUrl(Verify(Claims.Free()));
        Assert.Equal("https://odysee.com/$/rss/media/channel-roundup-may-2026/" + Claims.FreeId + "/786fca.mp4", url.AbsoluteUri);
    }

    [Fact]
    public void RssUrl_EscapesName()
    {
        var claim = Claims.Free();
        claim.Name = "a b:c";
        var url = OdyseeUrls.BuildRssMediaUrl(Verify(claim));
        Assert.Contains("/a%20b%3Ac/", url.AbsoluteUri, StringComparison.Ordinal);
        Assert.Equal("odysee.com", url.Host);
    }

    [Fact]
    public void RssUrl_LowercasesSdHashPrefix()
    {
        var claim = Claims.Free();
        claim.Value!.Source!.SdHash = Claims.SdHash.ToUpperInvariant();
        Assert.EndsWith("/786fca.mp4", OdyseeUrls.BuildRssMediaUrl(Verify(claim)).AbsoluteUri, StringComparison.Ordinal);
    }

    [Fact]
    public void RssUrl_RejectsNull()
        => Assert.Throws<ArgumentNullException>(() => OdyseeUrls.BuildRssMediaUrl(null!));

    private static VerifiedFreeClaim Verify(OdyseeClaim claim)
        => ClaimAccessGuard.Evaluate(claim, Claims.Now).Verified ?? throw new InvalidOperationException("claim refusé");

    [Theory]
    [InlineData("https://player.odycdn.com/v6/streams/x/786fca.mp4?download=true&rss_exp=1&rss_sig=abc")]
    [InlineData("https://PLAYER.odycdn.com/v6/streams/x/786fca.mp4")]
    [InlineData("https://secure.odycdn.com/h/v6/streams/x/786fca.mp4?hash77=x")]
    public void Redirect_AllowsWhitelistedHttpsHosts(string location)
    {
        Assert.True(OdyseeUrls.TryValidateSignedRedirect(new Uri(location), out var validated));
        Assert.NotNull(validated);
    }

    [Theory]
    [InlineData("http://player.odycdn.com/v6/streams/x/786fca.mp4")] // pas https
    [InlineData("https://evil.example/v6/streams/x.mp4")]
    [InlineData("https://player.odycdn.com.evil.example/x.mp4")]
    [InlineData("https://evilplayer.odycdn.com/x.mp4")]
    [InlineData("https://player.odycdn.com:8443/x.mp4")] // port non standard
    [InlineData("https://user:pass@player.odycdn.com/x.mp4")]
    [InlineData("ftp://player.odycdn.com/x.mp4")]
    [InlineData("https://127.0.0.1/x.mp4")]
    [InlineData("https://[::1]/x.mp4")]
    [InlineData("https://[2001:db8::1]/x.mp4")]
    [InlineData("https://2130706433/x.mp4")] // IPv4 en décimal : littéral
    [InlineData("https://player.odycdn.com:80/x.mp4")]
    [InlineData("https://player.odycdn.com/x.mp4\n?a=b")]
    [InlineData("https://player.odycdn.com/v6/streams/x/786fca.mp4#frag")] // fragment non vide
    [InlineData("https://player.odycdn.com/x.mp4")] // chemin hors /v6/streams/
    [InlineData("https://player.odycdn.com/evil/v6/streams/x.mp4")]
    [InlineData("https://secure.odycdn.com/x.mp4")]
    [InlineData("https://secure.odycdn.com/v6/streams/x.mp4")] // pas de segment de hachage
    public void Redirect_RejectsOthers(string location)
        => Assert.False(OdyseeUrls.TryValidateSignedRedirect(new Uri(location), out _));

    [Fact]
    public void Redirect_AcceptsExplicitPort443()
        => Assert.True(OdyseeUrls.TryValidateSignedRedirect(new Uri("https://player.odycdn.com:443/v6/streams/x/786fca.mp4"), out _));

    [Fact]
    public void Redirect_RejectsNullAndRelative()
    {
        Assert.False(OdyseeUrls.TryValidateSignedRedirect(null, out _));
        Assert.False(OdyseeUrls.TryValidateSignedRedirect(new Uri("/v6/streams/x.mp4", UriKind.Relative), out _));
    }

    [Fact]
    public void Mask_HidesQuery()
    {
        var masked = OdyseeUrls.Mask(new Uri("https://player.odycdn.com/v6/streams/x/786fca.mp4?download=true&rss_sig=SECRET"));
        Assert.Equal("https://player.odycdn.com/v6/streams/x/786fca.mp4?***", masked);
        Assert.DoesNotContain("SECRET", masked, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("253402300800")]
    [InlineData("9223372036854775807")]
    [InlineData("abc")]
    public void ReadRssExpiry_OutOfRange_ReturnsNull(string value)
        => Assert.Null(OdyseeUrls.ReadRssExpiry(new Uri("https://player.odycdn.com/a.mp4?rss_exp=" + value)));

    [Theory]
    [InlineData(0L)]
    [InlineData(253402300799L)]
    public void ReadRssExpiry_Bounds_AreAccepted(long value)
        => Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(value), OdyseeUrls.ReadRssExpiry(new Uri("https://player.odycdn.com/a.mp4?rss_exp=" + value)));

    [Fact]
    public void ReadRssExpiry_ParsesQuery()
    {
        var exp = OdyseeUrls.ReadRssExpiry(new Uri("https://player.odycdn.com/a.mp4?magic=1&rss_exp=1779000600&rss_sig=x"));
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1779000600), exp);
        Assert.Null(OdyseeUrls.ReadRssExpiry(new Uri("https://player.odycdn.com/a.mp4")));
    }
}
