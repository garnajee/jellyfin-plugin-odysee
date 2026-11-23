using System.Linq;
using System.Net;
using Jellyfin.Plugin.Odysee.Playback;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Playback;

/// <summary>Source dynamique (ADR-003 §2, V3) et adresse du point loopback (ADR-003 §4, V14).</summary>
public class DynamicSourceTests
{
    private const string Path = "http://127.0.0.1:8096/Odysee/Relay/" + Claims.FreeId;

    [Fact]
    public void Source_IsLocalHttpMp4_WithTheMarker_AndNoProbing()
    {
        var source = DynamicSourceFactory.BuildSource(Path, "marker", "Titre", 42, null);
        Assert.Equal(Path, source.Path);
        Assert.Equal(MediaProtocol.Http, source.Protocol);
        Assert.False(source.IsRemote); // L0.1 : jamais IsRemote pour l'adresse loopback
        Assert.Equal("mp4", source.Container);
        Assert.Equal("marker", source.RequiredHttpHeaders["User-Agent"]);
        Assert.True(source.SupportsDirectPlay);
        Assert.False(source.SupportsTranscoding);
        Assert.False(source.SupportsProbing);
        Assert.Null(source.Id); // normalisé par l'hôte à l'Id de l'élément
        Assert.Equal(42, source.RunTimeTicks);
        Assert.DoesNotContain("odycdn", source.Path, System.StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void UnknownCodecs_FallBackToH264Aac()
    {
        var source = DynamicSourceFactory.BuildSource(Path, "m", null, null, null);
        Assert.Equal("h264", source.MediaStreams.Single(s => s.Type == MediaStreamType.Video).Codec);
        Assert.Equal("aac", source.MediaStreams.Single(s => s.Type == MediaStreamType.Audio).Codec);
    }

    [Fact]
    public void ProbedCodecs_AreDeclared()
    {
        var record = new CodecRecord(Claims.SdHash, new CodecInfo("hevc", "Main 10", 120, 3840, 2160, 10, "opus", null, 2, 48000), 123);
        var source = DynamicSourceFactory.BuildSource(Path, "m", null, null, record);
        var video = source.MediaStreams.Single(s => s.Type == MediaStreamType.Video);
        Assert.Equal("hevc", video.Codec);
        Assert.Equal("Main 10", video.Profile);
        Assert.Equal(10, video.BitDepth);
        Assert.Equal(3840, video.Width);
        Assert.Equal("opus", source.MediaStreams.Single(s => s.Type == MediaStreamType.Audio).Codec);
        Assert.Equal(123, source.Size);
    }

    [Fact]
    public void VideoOnlyFile_DeclaresNoAudioStream()
    {
        var record = new CodecRecord(Claims.SdHash, new CodecInfo("h264", "High", 41, 1920, 1080, 8, null, null, null, null), null);
        var source = DynamicSourceFactory.BuildSource(Path, "m", null, null, record);
        Assert.Single(source.MediaStreams);
        Assert.Null(source.DefaultAudioStreamIndex);
    }

    [Fact]
    public void RelayAddress_AnyInterface_IsLoopback()
    {
        var endpoint = RelayAddress.Compute(new[] { IPAddress.IPv6Any }, true, 8096, null);
        Assert.Equal("http://127.0.0.1:8096", endpoint.BaseUrl);
        Assert.Equal("127.0.0.1:8096", endpoint.Host);
        Assert.Equal("[::1]:8096", RelayAddress.Compute(new[] { IPAddress.Any }, false, 8096, null).Host);
        Assert.Equal("127.0.0.1:8096", RelayAddress.Compute(System.Array.Empty<IPAddress>(), true, 8096, null).Host);
    }

    [Fact]
    public void RelayAddress_PreciseInterface_IsTheFirstBind_LoopbackPreferred()
    {
        // L0.10 : Kestrel lié à 172.25.0.2 seulement ; 127.0.0.1 en dur échouerait.
        Assert.Equal("http://172.25.0.2:8096", RelayAddress.Compute(new[] { IPAddress.Parse("172.25.0.2") }, true, 8096, null).BaseUrl);
        Assert.Equal("127.0.0.1:8096", RelayAddress.Compute(new[] { IPAddress.Parse("172.25.0.2"), IPAddress.Loopback }, true, 8096, null).Host);
        Assert.Equal("[fd00::5]:8096", RelayAddress.Compute(new[] { IPAddress.Parse("fd00::5") }, true, 8096, null).Host);
    }

    [Theory]
    [InlineData("/jellyfin", "http://127.0.0.1:8096/jellyfin")]
    [InlineData("jellyfin/", "http://127.0.0.1:8096/jellyfin")]
    [InlineData("", "http://127.0.0.1:8096")]
    public void RelayAddress_IncludesTheBaseUrl(string baseUrl, string expected)
        => Assert.Equal(expected, RelayAddress.Compute(new[] { IPAddress.Any }, true, 8096, baseUrl).BaseUrl);
}
