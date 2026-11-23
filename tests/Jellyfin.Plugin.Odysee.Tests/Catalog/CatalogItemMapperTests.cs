using System;
using Jellyfin.Plugin.Odysee.Catalog;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions.Models;
using MediaBrowser.Controller.Channels;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Catalog;

/// <summary>Canal : éléments lisibles sans source enregistrée (modèle dynamique), indisponibles sans source (A5), garde réévaluée.</summary>
public class CatalogItemMapperTests
{
    private static CatalogItemMapper Create(FakeSettings? settings = null, FakeIdentity? identity = null)
        => new(
            identity ?? new FakeIdentity(),
            settings ?? new FakeSettings(),
            new FixedTimeProvider(Claims.Now));

    private static CatalogEntry Entry(OdyseeClaim claim, ClaimAccessReason reason = ClaimAccessReason.Allowed) => new(claim, reason);

    [Fact]
    public void Playable_HasNoSavedSource_AndAKeyedExternalId()
    {
        var item = Assert.Single(Create().Map(new[] { Entry(Claims.Free()) }));
        Assert.Equal(ItemIdentity.ComputeItemExternalId(TestKeys.Sequential(), Claims.FreeId), item.Id);

        // Modèle dynamique (ADR-003 §2) : aucune source enregistrée, donc ni Path ni jeton en base (audit M1).
        Assert.Empty(item.MediaSources);
        Assert.Equal(Claims.FreeId, item.ProviderIds[ItemIdentity.ProviderKey]);
    }

    [Fact]
    public void Paid_IsShownAsUnavailable_WithNoSourceAndNoRelayToken()
    {
        var claim = Claims.Free();
        claim.Value!.Tags = new() { "c:purchase:3" };
        var item = Assert.Single(Create().Map(new[] { Entry(claim, ClaimAccessReason.Allowed) }));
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
        Assert.Empty(Create(new FakeSettings { ShowRestrictedAsUnavailable = false }).Map(new[] { Entry(claim, ClaimAccessReason.MembersOnly) }));
    }

    [Theory]
    [InlineData("mature")]
    [InlineData("c:unlisted")]
    public void GuardIsReEvaluated_ExcludedClaimsNeverBecomeItems_WhateverTheEntryReason(string tag)
    {
        var claim = Claims.Free();
        claim.Value!.Tags = new() { tag };
        Assert.Empty(Create().Map(new[] { Entry(claim, ClaimAccessReason.Allowed) }));
    }

    [Fact]
    public void NoKey_NoItem()
        => Assert.Throws<InvalidOperationException>(() => Create(identity: new FakeIdentity { IsAvailable = false }).Map(new[] { Entry(Claims.Free()) }));

    [Fact]
    public void Channel_DisablesMediaSourceDisplay_UsesDynamicSources_AndNeverProbesMedia()
    {
        Assert.True(typeof(IDisableMediaSourceDisplay).IsAssignableFrom(typeof(OdyseeChannel)));
        Assert.False(typeof(ISupportsMediaProbe).IsAssignableFrom(typeof(OdyseeChannel)));
        Assert.True(typeof(IRequiresMediaInfoCallback).IsAssignableFrom(typeof(OdyseeChannel)));
    }

    [Fact]
    public void Studios_StayEmptyUntilL012IsVerified()
        => Assert.Empty(Assert.Single(Create().Map(new[] { Entry(Claims.Free()) })).Studios);
}
