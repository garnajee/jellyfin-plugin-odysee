// PROTOTYPE phase 0
using System.Collections.Generic;
using Jellyfin.Plugin.Odysee.Odysee;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests;

public class ClaimAccessGuardTests
{
    [Fact]
    public void FreeMp4Video_IsAllowed()
    {
        var decision = ClaimAccessGuard.Evaluate(Claims.Free(), Claims.Now);
        Assert.True(decision.IsAllowed);
        Assert.Equal(ClaimAccessReason.Allowed, decision.Reason);
    }

    [Fact]
    public void Null_IsInvalid()
        => Assert.Equal(ClaimAccessReason.Invalid, ClaimAccessGuard.Evaluate(null, Claims.Now).Reason);

    [Theory]
    [InlineData("\"1\"")]
    [InlineData("\"0.0001\"")]
    [InlineData("2.5")]
    [InlineData("\"abc\"")] // illisible → refus
    [InlineData("null")] // fee présent sans montant → refus
    [InlineData("{}")]
    public void PositiveOrUnreadableFee_IsPaid(string amountJson)
    {
        var claim = Claims.Free();
        claim.Value!.Fee = Claims.Fee(amountJson);
        var decision = ClaimAccessGuard.Evaluate(claim, Claims.Now);
        Assert.False(decision.IsAllowed);
        Assert.Equal(ClaimAccessReason.Paid, decision.Reason);
        Assert.True(decision.IsAccessRestriction);
    }

    [Theory]
    [InlineData("\"0\"")]
    [InlineData("0")]
    [InlineData("\"0.0\"")]
    public void ZeroFee_IsAllowed(string amountJson)
    {
        var claim = Claims.Free();
        claim.Value!.Fee = Claims.Fee(amountJson);
        Assert.True(ClaimAccessGuard.Evaluate(claim, Claims.Now).IsAllowed);
    }

    [Theory]
    [InlineData("c:members-only", ClaimAccessReason.MembersOnly)]
    [InlineData("C:Members-Only", ClaimAccessReason.MembersOnly)]
    [InlineData("c:purchase", ClaimAccessReason.PurchaseOrRental)]
    [InlineData("c:purchase:4.99", ClaimAccessReason.PurchaseOrRental)]
    [InlineData("c:rental", ClaimAccessReason.PurchaseOrRental)]
    [InlineData("c:rental:2.99:7d", ClaimAccessReason.PurchaseOrRental)]
    [InlineData("c:unlisted", ClaimAccessReason.Unlisted)]
    public void RestrictedTags_AreRefused_EvenWithoutFee(string tag, ClaimAccessReason expected)
    {
        // Paiement fiat : fee absent (api-inventory §3) → les tags seuls doivent suffire à refuser.
        var claim = Claims.Free();
        claim.Value!.Fee = null;
        claim.Value.Tags = new List<string> { "music", tag };
        var decision = ClaimAccessGuard.Evaluate(claim, Claims.Now);
        Assert.Equal(expected, decision.Reason);
        Assert.True(decision.IsAccessRestriction);
    }

    [Theory]
    [InlineData("c:purchased-by-fans")] // ne commence pas par "c:purchase:" ni n'est égal → pas une restriction
    [InlineData("purchase")]
    [InlineData("c:disable-comments")]
    public void NonRestrictiveTags_AreAllowed(string tag)
    {
        var claim = Claims.Free();
        claim.Value!.Tags = new List<string> { tag };
        Assert.True(ClaimAccessGuard.Evaluate(claim, Claims.Now).IsAllowed);
    }

    [Fact]
    public void FutureRelease_IsScheduled()
    {
        var claim = Claims.Free();
        claim.Value!.ReleaseTime = Claims.Now.ToUnixTimeSeconds() + 3600;
        Assert.Equal(ClaimAccessReason.Scheduled, ClaimAccessGuard.Evaluate(claim, Claims.Now).Reason);
    }

    [Theory]
    [InlineData("video/webm")]
    [InlineData("video/x-matroska")]
    [InlineData("application/x-mpegurl")]
    [InlineData(null)]
    public void NonMp4_IsNotPlayable(string? mediaType)
    {
        var claim = Claims.Free();
        claim.Value!.Source!.MediaType = mediaType;
        var decision = ClaimAccessGuard.Evaluate(claim, Claims.Now);
        Assert.Equal(ClaimAccessReason.NotPlayableMedia, decision.Reason);
        Assert.False(decision.IsAccessRestriction);
    }

    [Fact]
    public void AudioStream_IsNotPlayable()
    {
        var claim = Claims.Free();
        claim.Value!.StreamType = "audio";
        Assert.Equal(ClaimAccessReason.NotPlayableMedia, ClaimAccessGuard.Evaluate(claim, Claims.Now).Reason);
    }

    [Fact]
    public void Channel_IsNotPlayable()
    {
        var claim = Claims.Free();
        claim.ValueType = "channel";
        Assert.Equal(ClaimAccessReason.NotPlayableMedia, ClaimAccessGuard.Evaluate(claim, Claims.Now).Reason);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("78f")]
    [InlineData("zzzzzz")]
    public void BadSdHash_IsNotPlayable(string? sd)
    {
        var claim = Claims.Free();
        claim.Value!.Source!.SdHash = sd;
        Assert.Equal(ClaimAccessReason.NotPlayableMedia, ClaimAccessGuard.Evaluate(claim, Claims.Now).Reason);
    }

    [Theory]
    [InlineData("EE58D95E7E42EC9479E13B28D57556F9FFB373DC")] // majuscules refusées (Odysee renvoie du minuscule)
    [InlineData("ee58d95e")]
    [InlineData("../../etc/passwd")]
    public void BadClaimId_IsInvalid(string id)
    {
        var claim = Claims.Free(id);
        Assert.Equal(ClaimAccessReason.Invalid, ClaimAccessGuard.Evaluate(claim, Claims.Now).Reason);
    }

    [Fact]
    public void FeeIsCheckedBeforeMediaType()
    {
        // Un claim payant non MP4 doit être signalé comme payant (403), pas comme « non lisible ».
        var claim = Claims.Free();
        claim.Value!.Source!.MediaType = "video/webm";
        claim.Value.Fee = Claims.Fee("\"5\"");
        Assert.Equal(ClaimAccessReason.Paid, ClaimAccessGuard.Evaluate(claim, Claims.Now).Reason);
    }
}
