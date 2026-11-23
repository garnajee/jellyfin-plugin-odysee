using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.Odysee.Playback;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Playback;

/// <summary>
/// Réécriture de <c>PlaybackInfo</c> (ADR-003 §1, §7 ; V5 quater, V12 ; RS-M2) : aucune source Odysee avec
/// <c>Path</c>, <c>RequiredHttpHeaders</c> ou <c>TranscodingUrl</c>, erreurs comprises ; instance partagée intacte ;
/// éligibilité d'après la valeur calculée par le serveur avant réécriture.
/// </summary>
public class PlaybackInfoRewriteTests
{
    private static readonly Guid _item = Guid.Parse("f616ce4b-60d8-8763-9b5d-a5cc1338cef7");

    private static MediaSourceInfo ServerSource(bool directPlay, bool withTranscodingUrl = false)
    {
        var source = DynamicSourceFactory.BuildSource(
            "http://127.0.0.1:8096/Odysee/Relay/" + Claims.FreeId,
            RelayMarker.Prefix + "AAAAAAAAAAAAAAAAAAAAAA",
            "Titre",
            6_000_000_000,
            null);
        source.Id = _item.ToString("N");
        source.SupportsDirectPlay = directPlay;
        source.SupportsTranscoding = true;
        if (withTranscodingUrl)
        {
            source.TranscodingUrl = "/videos/" + _item.ToString("N") + "/master.m3u8?ApiKey=secret";
            source.TranscodingContainer = "ts";
        }

        return source;
    }

    private static void AssertScrubbed(PlaybackInfoResponse response)
    {
        foreach (var source in response.MediaSources)
        {
            Assert.Null(source.Path);
            Assert.Empty(source.RequiredHttpHeaders);
            Assert.Null(source.TranscodingUrl);
            Assert.Null(source.TranscodingContainer);
            Assert.False(source.SupportsTranscoding);
            Assert.False(source.IsRemote);
        }
    }

    [Fact]
    public void CompatibleProfile_SteersToTheNativeRelay()
    {
        var response = new PlaybackInfoResponse { MediaSources = new[] { ServerSource(directPlay: true) } };
        PlaybackInfoFilter.Rewrite(response, null, PlaybackPathMode.Flags, _item, "https://media.example", null);

        Assert.Null(response.ErrorCode);
        var source = Assert.Single(response.MediaSources);
        Assert.False(source.SupportsDirectPlay);
        Assert.True(source.SupportsDirectStream);
        AssertScrubbed(response);
        Assert.Equal("h264", source.MediaStreams[0].Codec); // codecs conservés
    }

    [Fact]
    public void IncompatibleProfile_IsNoCompatibleStream_WithoutTranscodingUrl()
    {
        var response = new PlaybackInfoResponse { MediaSources = new[] { ServerSource(directPlay: false, withTranscodingUrl: true) } };
        PlaybackInfoFilter.Rewrite(response, null, PlaybackPathMode.Flags, _item, "https://media.example", null);

        Assert.Equal(PlaybackErrorCode.NoCompatibleStream, response.ErrorCode);
        var source = Assert.Single(response.MediaSources);
        Assert.False(source.SupportsDirectStream);
        Assert.False(source.SupportsDirectPlay);
        AssertScrubbed(response);
    }

    [Fact]
    public void EarlyReturnWithAnErrorCode_IsStillScrubbed()
    {
        // MediaInfoController L184-187 : retour anticipé avec ErrorCode, sources non retouchées par l'hôte.
        var response = new PlaybackInfoResponse { ErrorCode = PlaybackErrorCode.NoCompatibleStream, MediaSources = new[] { ServerSource(true, true) } };
        PlaybackInfoFilter.Rewrite(response, null, PlaybackPathMode.Flags, _item, "https://media.example", null);
        Assert.Equal(PlaybackErrorCode.NoCompatibleStream, response.ErrorCode);
        AssertScrubbed(response);
    }

    [Theory]
    [InlineData(PlaybackErrorCode.NotAllowed)]
    [InlineData(PlaybackErrorCode.RateLimitExceeded)]
    public void PluginErrors_ClearTheSources(PlaybackErrorCode error)
    {
        var response = new PlaybackInfoResponse { MediaSources = new[] { ServerSource(true) } };
        PlaybackInfoFilter.Rewrite(response, error, PlaybackPathMode.Flags, _item, "https://media.example", "token");
        Assert.Equal(error, response.ErrorCode);
        Assert.Empty(response.MediaSources);
    }

    [Fact]
    public void NoSourceAtAll_IsNoCompatibleStream()
    {
        var response = new PlaybackInfoResponse { MediaSources = Array.Empty<MediaSourceInfo>() };
        PlaybackInfoFilter.Rewrite(response, null, PlaybackPathMode.Flags, _item, "https://media.example", null);
        Assert.Equal(PlaybackErrorCode.NoCompatibleStream, response.ErrorCode);
    }

    [Fact]
    public void SharedCachedInstance_IsNeverModified()
    {
        var cached = ServerSource(directPlay: true);
        var before = System.Text.Json.JsonSerializer.Serialize(cached);
        var response = new PlaybackInfoResponse { MediaSources = new List<MediaSourceInfo> { cached } };

        PlaybackInfoFilter.Rewrite(response, null, PlaybackPathMode.PathApiKey, _item, "https://media.example", "alice-token");

        Assert.NotSame(cached, response.MediaSources[0]);
        Assert.Equal(before, System.Text.Json.JsonSerializer.Serialize(cached));
        Assert.NotNull(cached.Path);
        Assert.NotEmpty(cached.RequiredHttpHeaders);
    }

    [Fact]
    public void PathApiKeyFallback_UsesTheCallersOwnToken_OnlyOnTheCopy()
    {
        var cached = ServerSource(directPlay: true);
        var alice = new PlaybackInfoResponse { MediaSources = new[] { cached } };
        PlaybackInfoFilter.Rewrite(alice, null, PlaybackPathMode.PathApiKey, _item, "https://media.example", "alice-token");
        var bob = new PlaybackInfoResponse { MediaSources = new[] { cached } };
        PlaybackInfoFilter.Rewrite(bob, null, PlaybackPathMode.PathApiKey, _item, "https://media.example", "bob-token");

        var a = Assert.Single(alice.MediaSources);
        Assert.Equal("https://media.example/Videos/" + _item.ToString("N") + "/stream.mp4?static=true&mediaSourceId=" + _item.ToString("N") + "&ApiKey=alice-token", a.Path);
        Assert.True(a.SupportsDirectPlay);
        Assert.Empty(a.RequiredHttpHeaders);
        Assert.DoesNotContain("alice-token", Assert.Single(bob.MediaSources).Path, StringComparison.Ordinal);
        Assert.DoesNotContain("/Odysee/Relay/", a.Path, StringComparison.Ordinal);
    }

    [Fact]
    public void PathApiKeyFallback_WithoutToken_IsNoCompatibleStream()
    {
        var response = new PlaybackInfoResponse { MediaSources = new[] { ServerSource(true) } };
        PlaybackInfoFilter.Rewrite(response, null, PlaybackPathMode.PathApiKey, _item, "https://media.example", null);
        Assert.Equal(PlaybackErrorCode.NoCompatibleStream, response.ErrorCode);
        Assert.Null(response.MediaSources.Single().Path);
    }

    [Fact]
    public void Copy_IsDeep()
    {
        var source = ServerSource(true);
        var copy = PlaybackInfoFilter.Copy(source);
        copy.RequiredHttpHeaders.Clear();
        copy.MediaStreams[0].Codec = "hevc";
        Assert.NotEmpty(source.RequiredHttpHeaders);
        Assert.Equal("h264", source.MediaStreams[0].Codec);
    }
}
