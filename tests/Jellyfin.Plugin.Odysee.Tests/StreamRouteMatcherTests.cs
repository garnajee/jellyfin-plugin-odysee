// PROTOTYPE phase 0
using System;
using Jellyfin.Plugin.Odysee.Playback;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests;

public class StreamRouteMatcherTests
{
    private const string IdN = "0123456789abcdef0123456789abcdef";
    private static readonly Guid Id = Guid.ParseExact(IdN, "N");

    [Theory]
    [InlineData("/Videos/" + IdN + "/master.m3u8")]
    [InlineData("/videos/" + IdN + "/MASTER.M3U8")]
    [InlineData("/Videos/" + IdN + "/main.m3u8")]
    [InlineData("/Videos/" + IdN + "/live.m3u8")]
    [InlineData("/Videos/" + IdN + "/hls1/main/0.ts")]
    [InlineData("/Videos/" + IdN + "/hls1/main/12.mp4")]
    [InlineData("/Videos/" + IdN + "/hls/pl/stream.m3u8")]
    [InlineData("/Videos/" + IdN + "/hls/pl/3.ts")]
    [InlineData("/Audio/" + IdN + "/master.m3u8")]
    [InlineData("/Audio/" + IdN + "/main.m3u8")]
    [InlineData("/Audio/" + IdN + "/hls1/main/0.aac")]
    [InlineData("/Audio/" + IdN + "/hls/seg/stream.mp3")]
    [InlineData("/Audio/" + IdN + "/universal")]
    [InlineData("/Videos/01234567-89ab-cdef-0123-456789abcdef/master.m3u8")] // Guid format D
    [InlineData("/jellyfin/Videos/" + IdN + "/master.m3u8")] // avec BaseUrl
    public void HlsAndTranscodeRoutes_AreBlocked(string path)
    {
        var match = StreamRouteMatcher.Match(path, "true");
        Assert.Equal(StreamRouteKind.Blocked, match.Kind);
        Assert.Equal(Id, match.ItemId);
    }

    [Theory]
    [InlineData("/Videos/" + IdN + "/stream", null)]
    [InlineData("/Videos/" + IdN + "/stream", "false")]
    [InlineData("/Videos/" + IdN + "/stream", "")]
    [InlineData("/Videos/" + IdN + "/stream", "1")] // la liaison ASP.NET de bool? refuserait « 1 »
    [InlineData("/Videos/" + IdN + "/stream.mkv", null)]
    [InlineData("/Videos/" + IdN + "/stream.ts", "no")]
    [InlineData("/Audio/" + IdN + "/stream.mp3", null)]
    public void StreamWithoutStatic_IsBlocked(string path, string? staticValue)
        => Assert.Equal(StreamRouteKind.Blocked, StreamRouteMatcher.Match(path, staticValue).Kind);

    [Theory]
    [InlineData("/Videos/" + IdN + "/stream", "true")]
    [InlineData("/Videos/" + IdN + "/stream", "True")]
    [InlineData("/Videos/" + IdN + "/stream.mp4", "true")]
    [InlineData("/Audio/" + IdN + "/stream.mp3", "TRUE")]
    public void StreamWithStatic_IsAllowedRelay(string path, string staticValue)
    {
        var match = StreamRouteMatcher.Match(path, staticValue);
        Assert.Equal(StreamRouteKind.StaticStream, match.Kind);
        Assert.Equal(Id, match.ItemId);
    }

    [Theory]
    [InlineData("/Items/" + IdN + "/PlaybackInfo")]
    [InlineData("/items/" + IdN + "/playbackinfo")]
    public void PlaybackInfo_IsRecognized(string path)
    {
        var match = StreamRouteMatcher.Match(path, null);
        Assert.Equal(StreamRouteKind.PlaybackInfo, match.Kind);
        Assert.Equal(Id, match.ItemId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("/")]
    [InlineData("/Items/" + IdN)]
    [InlineData("/Items/" + IdN + "/Images/Primary")]
    [InlineData("/Videos/" + IdN)]
    [InlineData("/Videos/" + IdN + "/AdditionalParts")]
    [InlineData("/Videos/not-a-guid/master.m3u8")]
    [InlineData("/Videos/" + IdN + "/stream/extra")]
    [InlineData("/Odysee/Stream/ee58d95e7e42ec9479e13b28d57556f9ffb373dc")]
    [InlineData("/System/Info")]
    public void OtherRoutes_AreIgnored(string? path)
        => Assert.Equal(StreamRouteKind.None, StreamRouteMatcher.Match(path, null).Kind);
}
