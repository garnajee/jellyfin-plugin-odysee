using System;
using System.Linq;
using Jellyfin.Plugin.Odysee.Catalog;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions.Models;
using Jellyfin.Plugin.Odysee.Playback;
using MediaBrowser.Controller.Channels;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Catalog;

/// <summary>Canal : éléments lisibles avec relais, éléments indisponibles sans source (A5), garde réévaluée.</summary>
public class CatalogItemMapperTests
{
    private const string Local = "http://127.0.0.1:8096";

    private static CatalogItemMapper Create(FakeSettings? settings = null, FakeIdentity? identity = null)
        => new(
            identity ?? new FakeIdentity(),
            new PlayPathBuilder(new PlayTokenService(new FakeKeyStore(), new FixedTimeProvider(Claims.Now))),
            settings ?? new FakeSettings(),
            new FixedTimeProvider(Claims.Now));

    private static CatalogEntry Entry(OdyseeClaim claim, ClaimAccessReason reason = ClaimAccessReason.Allowed) => new(claim, reason);

    [Fact]
    public void Playable_GetsTheRelayPath_AndAKeyedExternalId()
    {
        var item = Assert.Single(Create().Map(new[] { Entry(Claims.Free()) }, Local));
        Assert.Equal(ItemIdentity.ComputeItemExternalId(TestKeys.Sequential(), Claims.FreeId), item.Id);
        Assert.StartsWith(Local + PlayPathBuilder.TokenRoute + Claims.FreeId, item.MediaSources.Single().Path, StringComparison.Ordinal);
    }

    [Fact]
    public void Paid_IsShownAsUnavailable_WithNoSourceAndNoRelayToken()
    {
        var claim = Claims.Free();
        claim.Value!.Tags = new() { "c:purchase:3" };
        var item = Assert.Single(Create().Map(new[] { Entry(claim, ClaimAccessReason.Allowed) }, Local));
        Assert.StartsWith("[Payant] ", item.Name, StringComparison.Ordinal);
        Assert.Empty(item.MediaSources);
        Assert.Contains(ContentPolicy.UnavailableTag, item.Tags);
        Assert.DoesNotContain("/Odysee/Stream/", item.Overview, StringComparison.Ordinal);
    }

    [Fact]
    public void ShowRestrictedOff_DropsUnavailableEntries()
    {
        var claim = Claims.Free();
        claim.Value!.Tags = new() { "c:members-only" };
        Assert.Empty(Create(new FakeSettings { ShowRestrictedAsUnavailable = false }).Map(new[] { Entry(claim, ClaimAccessReason.MembersOnly) }, Local));
    }

    [Theory]
    [InlineData("mature")]
    [InlineData("c:unlisted")]
    public void GuardIsReEvaluated_ExcludedClaimsNeverBecomeItems_WhateverTheEntryReason(string tag)
    {
        var claim = Claims.Free();
        claim.Value!.Tags = new() { tag };
        Assert.Empty(Create().Map(new[] { Entry(claim, ClaimAccessReason.Allowed) }, Local));
    }

    [Fact]
    public void NoKey_NoItem()
        => Assert.Throws<InvalidOperationException>(() => Create(identity: new FakeIdentity { IsAvailable = false }).Map(new[] { Entry(Claims.Free()) }, Local));

    [Fact]
    public void Channel_DisablesMediaSourceDisplay_AndNeverProbesMedia()
    {
        Assert.True(typeof(IDisableMediaSourceDisplay).IsAssignableFrom(typeof(OdyseeChannel)));
        Assert.False(typeof(ISupportsMediaProbe).IsAssignableFrom(typeof(OdyseeChannel)));
        Assert.False(typeof(IRequiresMediaInfoCallback).IsAssignableFrom(typeof(OdyseeChannel)));
    }

    [Fact]
    public void Studios_StayEmptyUntilL012IsVerified()
        => Assert.Empty(Assert.Single(Create().Map(new[] { Entry(Claims.Free()) }, Local)).Studios);

    [Fact]
    public void PlaybackInfo_OfAnUnavailableItem_IsNotAllowedWithNoSource()
    {
        var response = new MediaBrowser.Model.MediaInfo.PlaybackInfoResponse
        {
            MediaSources = new[] { new MediaBrowser.Model.Dto.MediaSourceInfo { SupportsDirectPlay = true } },
        };
        OdyseePlaybackInfoFilter.MarkUnavailable(response);
        Assert.Equal(MediaBrowser.Model.Dlna.PlaybackErrorCode.NotAllowed, response.ErrorCode);
        Assert.Empty(response.MediaSources);
    }
}
