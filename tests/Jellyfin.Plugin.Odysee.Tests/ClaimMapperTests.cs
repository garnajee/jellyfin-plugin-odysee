using System;
using System.Linq;
using Jellyfin.Plugin.Odysee.Catalog;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests;

public class ClaimMapperTests
{
    private const string Path = "http://127.0.0.1:8096/Odysee/Stream/" + Claims.FreeId + "?r=abc";

    private static readonly string ExternalId = Jellyfin.Plugin.Odysee.Domain.ItemIdentity.ComputeItemExternalId(TestKeys.Sequential(), Claims.FreeId);

    [Fact]
    public void Id_IsTheKeyedExternalId_NotTheClaimId_AndStable()
    {
        var a = ClaimMapper.ToChannelItem(Claims.Free(), ExternalId, Path, default);
        var claim = Claims.Free();
        claim.Value!.Title = "Titre modifié";
        var b = ClaimMapper.ToChannelItem(claim, ExternalId, Path, default);
        Assert.Equal(ExternalId, a.Id);
        Assert.NotEqual(Claims.FreeId, a.Id);
        Assert.Equal(a.Id, b.Id);
        Assert.Equal(Claims.FreeId, a.ProviderIds[ClaimMapper.ProviderKey]);
    }

    [Fact]
    public void Metadata_IsMapped()
    {
        var item = ClaimMapper.ToChannelItem(Claims.Free(), ExternalId, Path, default);
        Assert.Equal("Channel Roundup: May 2026", item.Name);
        Assert.Equal("PG-13", item.OfficialRating);
        Assert.Equal(ChannelItemType.Media, item.Type);
        Assert.Equal(ChannelMediaType.Video, item.MediaType);
        Assert.Equal(ChannelMediaContentType.Clip, item.ContentType);
        Assert.Equal(TimeSpan.FromSeconds(600).Ticks, item.RunTimeTicks);
        Assert.Null(item.ImageUrl);
        Assert.Empty(item.People);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1778900000).UtcDateTime, item.PremiereDate);
        Assert.Contains("odysee", item.Tags);
        Assert.DoesNotContain(item.Tags, t => t.StartsWith("c:", StringComparison.Ordinal));
        Assert.Empty(item.Studios);
        Assert.Equal("https://odysee.com/channel-roundup-may-2026:" + Claims.FreeId, item.HomePageUrl);
        Assert.StartsWith(item.HomePageUrl, item.Overview, StringComparison.Ordinal);
        Assert.EndsWith("Description", item.Overview, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://thumbs.odycdn.com/x.webp")]
    [InlineData("http://insecure/x.jpg")]
    [InlineData(null)]
    public void ImageUrl_IsNeverSet_WhateverTheThumbnail(string? thumbnail)
    {
        var claim = Claims.Free();
        claim.Value!.Thumbnail!.Url = thumbnail;
        Assert.True(string.IsNullOrEmpty(ClaimMapper.ToChannelItem(claim, ExternalId, Path, default).ImageUrl));
    }

    [Fact]
    public void Studios_AreFilled_OnlyWhenRequested()
    {
        var item = ClaimMapper.ToChannelItem(Claims.Free(), ExternalId, Path, default, includeStudios: true);
        Assert.Equal(new[] { "Odysee" }, item.Studios);
    }

    [Fact]
    public void MediaSource_IsStaticDirectPlayOnly_WithStablePath()
    {
        var item = ClaimMapper.ToChannelItem(Claims.Free(), ExternalId, Path, default);
        var source = Assert.Single(item.MediaSources);
        Assert.Equal(Path, source.Path);
        Assert.DoesNotContain("odycdn", source.Path, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(MediaProtocol.Http, source.Protocol);
        Assert.True(source.IsRemote);
        Assert.Equal("mp4", source.Container);
        Assert.False(source.SupportsTranscoding);
        Assert.False(source.SupportsDirectStream);
        Assert.True(source.SupportsDirectPlay);
        Assert.False(source.SupportsProbing);
        Assert.Null(source.Id);
        Assert.Equal(361921226, source.Size);
    }

    [Fact]
    public void VideoStream_IsAlwaysDeclared_CodecUnknownByDefault()
    {
        var source = ClaimMapper.ToChannelItem(Claims.Free(), ExternalId, Path, default).MediaSources.Single();
        var video = Assert.Single(source.MediaStreams);
        Assert.Equal(MediaStreamType.Video, video.Type);
        Assert.Null(video.Codec);
        Assert.Equal(1920, video.Width);
        Assert.Equal(1080, video.Height);
    }

    [Fact]
    public void ConfiguredCodecs_AreDeclared()
    {
        var source = ClaimMapper.ToChannelItem(Claims.Free(), ExternalId, Path, new DeclaredCodecs("h264", "aac")).MediaSources.Single();
        Assert.Equal(2, source.MediaStreams.Count);
        Assert.Equal("h264", source.MediaStreams.Single(s => s.Type == MediaStreamType.Video).Codec);
        Assert.Equal("aac", source.MediaStreams.Single(s => s.Type == MediaStreamType.Audio).Codec);
    }

    [Fact]
    public void SourceRevision_IncreasesDateModified()
    {
        var r0 = ClaimMapper.ToChannelItem(Claims.Free(), ExternalId, Path, default, 0);
        var r1 = ClaimMapper.ToChannelItem(Claims.Free(), ExternalId, Path, default, 1);
        Assert.True(r1.DateModified > r0.DateModified);
    }

    [Fact]
    public void MissingDimensions_AreNull()
    {
        var claim = Claims.Free();
        claim.Value!.Video = null;
        var item = ClaimMapper.ToChannelItem(claim, ExternalId, Path, default);
        Assert.Null(item.RunTimeTicks);
        var video = item.MediaSources.Single().MediaStreams.Single();
        Assert.Null(video.Width);
        Assert.Null(video.Height);
    }
}
