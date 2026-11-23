using System;
using Jellyfin.Plugin.Odysee.Catalog;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Model.Channels;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests;

public class ClaimMapperTests
{
    private static readonly string ExternalId = Jellyfin.Plugin.Odysee.Domain.ItemIdentity.ComputeItemExternalId(TestKeys.Sequential(), Claims.FreeId);

    [Fact]
    public void Id_IsTheKeyedExternalId_NotTheClaimId_AndStable()
    {
        var a = ClaimMapper.ToChannelItem(Claims.Free(), ExternalId);
        var claim = Claims.Free();
        claim.Value!.Title = "Titre modifié";
        var b = ClaimMapper.ToChannelItem(claim, ExternalId);
        Assert.Equal(ExternalId, a.Id);
        Assert.NotEqual(Claims.FreeId, a.Id);
        Assert.Equal(a.Id, b.Id);
        Assert.Equal(Claims.FreeId, a.ProviderIds[ClaimMapper.ProviderKey]);
    }

    [Fact]
    public void Metadata_IsMapped()
    {
        var item = ClaimMapper.ToChannelItem(Claims.Free(), ExternalId);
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
        Assert.True(string.IsNullOrEmpty(ClaimMapper.ToChannelItem(claim, ExternalId).ImageUrl));
    }

    [Fact]
    public void Studios_AreFilled_OnlyWhenRequested()
    {
        var item = ClaimMapper.ToChannelItem(Claims.Free(), ExternalId, includeStudios: true);
        Assert.Equal(new[] { "Odysee" }, item.Studios);
    }

    [Fact]
    public void NoSourceIsSaved_DynamicModel()
    {
        // ADR-003 §2 : la source est fournie à la lecture par le rappel dynamique ; rien n'est enregistré par l'hôte.
        Assert.Empty(ClaimMapper.ToChannelItem(Claims.Free(), ExternalId).MediaSources);
    }

    [Fact]
    public void DateModified_CarriesTheSourceModelOffset()
    {
        // Le décalage force ChannelManager à mettre à jour les éléments déjà enregistrés (Path effacé, JSON supprimé).
        var item = ClaimMapper.ToChannelItem(Claims.Free(), ExternalId);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(Claims.Free().Timestamp!.Value).UtcDateTime + ClaimMapper.SourceModelOffset, item.DateModified);
    }

    [Fact]
    public void MissingDuration_IsNull()
    {
        var claim = Claims.Free();
        claim.Value!.Video = null;
        Assert.Null(ClaimMapper.ToChannelItem(claim, ExternalId).RunTimeTicks);
    }
}
