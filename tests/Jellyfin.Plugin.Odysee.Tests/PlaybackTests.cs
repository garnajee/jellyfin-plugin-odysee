// PROTOTYPE phase 0
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Odysee.Api;
using Jellyfin.Plugin.Odysee.Filters;
using Jellyfin.Plugin.Odysee.Playback;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests;

public class PlayTokenServiceTests
{
    private static readonly Guid User = Guid.Parse("11111111-2222-3333-4444-555555555555");

    [Fact]
    public void UserToken_RoundTrips()
    {
        var time = new FixedTimeProvider(Claims.Now);
        var svc = new PlayTokenService(new FakeSettings(), time);
        var (exp, sig) = svc.CreateUserToken(Claims.FreeId, User);
        Assert.Equal((Claims.Now + TimeSpan.FromHours(8)).ToUnixTimeSeconds(), exp);
        Assert.True(svc.ValidateUserToken(Claims.FreeId, User, exp, sig));
    }

    [Fact]
    public void UserToken_IsBoundToClaimUserAndExpiry()
    {
        var svc = new PlayTokenService(new FakeSettings(), new FixedTimeProvider(Claims.Now));
        var (exp, sig) = svc.CreateUserToken(Claims.FreeId, User);
        Assert.False(svc.ValidateUserToken("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", User, exp, sig));
        Assert.False(svc.ValidateUserToken(Claims.FreeId, Guid.NewGuid(), exp, sig));
        Assert.False(svc.ValidateUserToken(Claims.FreeId, User, exp + 3600, sig)); // prolongation interdite
        Assert.False(svc.ValidateUserToken(Claims.FreeId, User, exp, sig + "x"));
        Assert.False(svc.ValidateUserToken(Claims.FreeId, User, exp, null));
    }

    [Fact]
    public void UserToken_Expires()
    {
        var time = new FixedTimeProvider(Claims.Now);
        var svc = new PlayTokenService(new FakeSettings(), time);
        var (exp, sig) = svc.CreateUserToken(Claims.FreeId, User);
        time.Now += TimeSpan.FromHours(8) + TimeSpan.FromSeconds(1);
        Assert.False(svc.ValidateUserToken(Claims.FreeId, User, exp, sig));
    }

    [Fact]
    public void RelayToken_IsPerClaim()
    {
        var svc = new PlayTokenService(new FakeSettings());
        var token = svc.CreateRelayToken(Claims.FreeId);
        Assert.True(svc.ValidateRelayToken(Claims.FreeId, token));
        Assert.False(svc.ValidateRelayToken("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", token));
        Assert.False(svc.ValidateRelayToken(Claims.FreeId, string.Empty));
    }

    [Fact]
    public void Paths_AreBuiltAsExpected()
    {
        var builder = new PlayPathBuilder(new PlayTokenService(new FakeSettings(), new FixedTimeProvider(Claims.Now)));
        var relay = new Uri(builder.BuildRelayPath("http://127.0.0.1:8096/jf/", Claims.FreeId));
        Assert.Equal("/jf/Odysee/Stream/" + Claims.FreeId, relay.AbsolutePath);
        Assert.True(QueryHelpers.ParseQuery(relay.Query).ContainsKey("r"));
        Assert.Equal("127.0.0.1", relay.Host);

        var client = new Uri(builder.BuildClientPath("https://media.example", Claims.FreeId, User));
        var q = QueryHelpers.ParseQuery(client.Query);
        Assert.Equal("media.example", client.Host);
        Assert.Equal(User.ToString("N"), q["u"].ToString());
        Assert.True(q.ContainsKey("e") && q.ContainsKey("s"));
        Assert.False(q.ContainsKey("r"));
    }
}

public class PlaybackInfoRewriteTests
{
    private static PlayPathBuilder Builder() => new(new PlayTokenService(new FakeSettings(), new FixedTimeProvider(Claims.Now)));

    private static PlaybackInfoResponse Response(bool directPlay) => new()
    {
        MediaSources = new[]
        {
            new MediaSourceInfo
            {
                Path = "http://127.0.0.1:8096/Odysee/Stream/" + Claims.FreeId + "?r=relay",
                SupportsDirectPlay = directPlay,
                SupportsDirectStream = true,
                SupportsTranscoding = true,
                TranscodingUrl = "/videos/x/master.m3u8?...",
                TranscodingContainer = "ts",
                TranscodingSubProtocol = MediaStreamProtocol.hls,
            },
        },
    };

    [Fact]
    public void Rewrite_RemovesTranscoding_AndSetsClientPath()
    {
        var response = Response(directPlay: true);
        var user = Guid.NewGuid();
        PlaybackInfoFilterAccessor.Rewrite(response, Claims.FreeId, user, "https://media.example/jf", Builder());

        var source = response.MediaSources.Single();
        Assert.Null(source.TranscodingUrl);
        Assert.Null(source.TranscodingContainer);
        Assert.Equal(MediaStreamProtocol.http, source.TranscodingSubProtocol);
        Assert.False(source.SupportsTranscoding);
        Assert.False(source.SupportsDirectStream);
        Assert.True(source.SupportsDirectPlay);
        Assert.StartsWith("https://media.example/jf/Odysee/Stream/" + Claims.FreeId + "?", source.Path, StringComparison.Ordinal);
        Assert.DoesNotContain("r=relay", source.Path, StringComparison.Ordinal);
        Assert.Null(response.ErrorCode);
    }

    [Fact]
    public void Rewrite_NoDirectPlay_SetsNoCompatibleStream()
    {
        var response = Response(directPlay: false);
        PlaybackInfoFilterAccessor.Rewrite(response, Claims.FreeId, Guid.NewGuid(), "https://media.example", Builder());
        Assert.Equal(PlaybackErrorCode.NoCompatibleStream, response.ErrorCode);
        Assert.Null(response.MediaSources.Single().TranscodingUrl);
    }

    [Fact]
    public void Rewrite_WithoutUser_KeepsPath()
    {
        var response = Response(directPlay: true);
        var before = response.MediaSources.Single().Path;
        PlaybackInfoFilterAccessor.Rewrite(response, Claims.FreeId, null, "https://media.example", Builder());
        Assert.Equal(before, response.MediaSources.Single().Path);
    }

    [Fact]
    public void Rewrite_KeepsExistingErrorCode()
    {
        var response = Response(directPlay: false);
        response.ErrorCode = PlaybackErrorCode.NotAllowed;
        PlaybackInfoFilterAccessor.Rewrite(response, Claims.FreeId, Guid.NewGuid(), "https://media.example", Builder());
        Assert.Equal(PlaybackErrorCode.NotAllowed, response.ErrorCode);
    }

    [Fact]
    public void PublicBaseUrl_UsesRequestSchemeHostAndPathBase()
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Scheme = "https";
        ctx.Request.Host = new HostString("media.example", 8920);
        ctx.Request.PathBase = "/jf";
        Assert.Equal("https://media.example:8920/jf", OdyseePlaybackInfoFilter.BuildPublicBaseUrl(ctx.Request));
    }

    private static class PlaybackInfoFilterAccessor
    {
        public static void Rewrite(PlaybackInfoResponse r, string claimId, Guid? user, string baseUrl, PlayPathBuilder builder)
            => OdyseePlaybackInfoFilter.Rewrite(r, claimId, user, baseUrl, builder);
    }
}

public class PlayControllerHelpersTests
{
    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("::1", true)]
    [InlineData("::ffff:127.0.0.1", true)]
    [InlineData("::ffff:192.168.1.10", false)]
    [InlineData("192.168.1.10", false)]
    [InlineData("172.17.0.1", false)]
    public void Loopback_IsDetected(string ip, bool expected)
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Parse(ip);
        Assert.Equal(expected, OdyseePlayController.IsDirectLoopback(ctx));
    }

    [Theory]
    [InlineData("X-Forwarded-For")]
    [InlineData("X-Original-For")]
    [InlineData("X-Real-IP")]
    [InlineData("Forwarded")]
    public void Loopback_WithProxyHeaders_IsRejected(string header)
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Loopback;
        ctx.Request.Headers[header] = "203.0.113.5";
        Assert.False(OdyseePlayController.IsDirectLoopback(ctx));
    }

    [Theory]
    [InlineData("Lavf/61.7.100", true)]
    [InlineData("lavf/60", true)]
    [InlineData("Jellyfin-Server/12.4.0", false)]
    [InlineData("Mozilla/5.0", false)]
    [InlineData("", false)]
    public void MediaProbe_IsDetected(string ua, bool expected)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Headers.UserAgent = ua;
        Assert.Equal(expected, OdyseePlayController.IsMediaProbe(ctx.Request));
    }
}
