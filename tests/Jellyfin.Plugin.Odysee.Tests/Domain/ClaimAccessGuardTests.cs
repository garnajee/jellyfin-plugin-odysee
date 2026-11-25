using System;
using System.Collections.Generic;
using System.Text.Json;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions.Models;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Domain;

public class ClaimAccessGuardTests
{
    [Fact]
    public void FreeMp4Video_IsAllowed_AndVerified()
    {
        var decision = ClaimAccessGuard.Evaluate(Claims.Free(), Claims.Now);
        Assert.True(decision.IsAllowed);
        Assert.Equal(ClaimAccessReason.Allowed, decision.Reason);
        Assert.Equal(ClaimAvailability.Playable, decision.Availability);
        Assert.NotNull(decision.Verified);
        Assert.Equal(Claims.FreeId, decision.Verified!.ClaimId);
        Assert.Equal("channel-roundup-may-2026", decision.Verified.Name);
        Assert.Equal(Claims.SdHash, decision.Verified.SdHash);
        Assert.Equal("786fca", decision.Verified.SdHashPrefix);
        Assert.Equal(Claims.Now, decision.Verified.VerifiedAt);
    }

    [Fact]
    public void Null_IsInvalid()
    {
        var decision = ClaimAccessGuard.Evaluate(null, Claims.Now);
        Assert.Equal(ClaimAccessReason.Invalid, decision.Reason);
        Assert.Null(decision.Verified);
        Assert.Equal(ClaimAvailability.Excluded, decision.Availability);
    }

    [Fact]
    public void VerifiedClaim_IsACopy_NotAViewOnTheMutableClaim()
    {
        var claim = Claims.Free();
        var verified = ClaimAccessGuard.Evaluate(claim, Claims.Now).Verified!;
        claim.Name = "..";
        claim.ClaimId = "0000000000000000000000000000000000000000";
        claim.Value!.Fee = Claims.Fee("\"5\"");
        Assert.Equal("channel-roundup-may-2026", verified.Name);
        Assert.Equal(Claims.FreeId, verified.ClaimId);
    }

    [Fact]
    public void DefaultReason_IsARefusal()
        => Assert.Equal(ClaimAccessReason.Invalid, default(ClaimAccessReason));

    // ---- F1 : montant ----------------------------------------------------------------------------

    [Theory]
    [InlineData("\"1\"")]
    [InlineData("\"0.0001\"")]
    [InlineData("2.5")]
    [InlineData("\"abc\"")] // illisible
    [InlineData("null")] // fee présent sans montant
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("true")]
    [InlineData("\"-1\"")] // négatif (le prototype l'acceptait : audit F1)
    [InlineData("-1")]
    [InlineData("-0.5")]
    [InlineData("\"-0\"")] // signe refusé, même pour zéro
    [InlineData("-0")]
    [InlineData("\"0.00000000000000000000000000001\"")] // arrondi à 0 par decimal : doit rester payant
    [InlineData("0.00000000000000000000000000001")]
    [InlineData("\"1,0\"")]
    [InlineData("\"0,0\"")]
    [InlineData("\" 0\"")]
    [InlineData("\"0 \"")]
    [InlineData("\"0\\n\"")]
    [InlineData("\"0e0\"")]
    [InlineData("0e0")]
    [InlineData("\"0x0\"")]
    [InlineData("\"\"")]
    [InlineData("\"+0\"")]
    [InlineData("\"０\"")] // chiffre zéro pleine largeur
    public void NonZeroOrUnreadableFee_IsPaid(string amountJson)
    {
        var claim = Claims.Free();
        claim.Value!.Fee = Claims.Fee(amountJson);
        var decision = ClaimAccessGuard.Evaluate(claim, Claims.Now);
        Assert.False(decision.IsAllowed);
        Assert.Null(decision.Verified);
        Assert.Equal(ClaimAccessReason.Paid, decision.Reason);
        Assert.True(decision.IsAccessRestriction);
        Assert.Equal(ClaimAvailability.Unavailable, decision.Availability);
    }

    [Fact]
    public void FeeObjectWithoutAmount_IsPaid()
    {
        var claim = Claims.Free();
        claim.Value!.Fee = new ClaimFee { Currency = "LBC" };
        Assert.Equal(ClaimAccessReason.Paid, ClaimAccessGuard.Evaluate(claim, Claims.Now).Reason);
    }

    [Theory]
    [InlineData("\"0\"")]
    [InlineData("0")]
    [InlineData("\"0.0\"")]
    [InlineData("0.0")]
    [InlineData("\"00\"")]
    [InlineData("\"0.000000\"")]
    public void ExactlyZeroFee_IsAllowed(string amountJson)
    {
        var claim = Claims.Free();
        claim.Value!.Fee = Claims.Fee(amountJson);
        Assert.True(ClaimAccessGuard.Evaluate(claim, Claims.Now).IsAllowed);
    }

    // ---- F1 : date de publication ----------------------------------------------------------------

    [Theory]
    [InlineData("\"\"")]
    [InlineData("\"abc\"")]
    [InlineData("null")]
    [InlineData("\"1.5\"")]
    [InlineData("1.5")]
    [InlineData("\"-1\"")]
    [InlineData("-1")]
    [InlineData("\" 1778900000\"")]
    [InlineData("\"1778900000 \"")]
    [InlineData("\"99999999999999999999\"")]
    [InlineData("\"253402300800\"")] // au-delà de 9999-12-31
    [InlineData("{}")]
    [InlineData("true")]
    public void UnreadableReleaseTime_IsInvalid(string releaseJson)
    {
        var claim = Claims.Free();
        claim.Value!.ReleaseTimeRaw = JsonDocument.Parse(releaseJson).RootElement.Clone();
        var decision = ClaimAccessGuard.Evaluate(claim, Claims.Now);
        Assert.Equal(ClaimAccessReason.Invalid, decision.Reason);
        Assert.Null(decision.Verified);
    }

    [Theory]
    [InlineData("\"1778900000\"")]
    [InlineData("1778900000")]
    public void ReadableReleaseTime_InThePast_IsAllowed(string releaseJson)
    {
        var claim = Claims.Free();
        claim.Value!.ReleaseTimeRaw = JsonDocument.Parse(releaseJson).RootElement.Clone();
        Assert.True(ClaimAccessGuard.Evaluate(claim, Claims.Now).IsAllowed);
    }

    [Fact]
    public void AbsentReleaseTime_IsAllowed()
    {
        var claim = Claims.Free();
        claim.Value!.ReleaseTime = null;
        Assert.Equal(TimestampState.Absent, claim.Value.ReleaseTimeState);
        Assert.True(ClaimAccessGuard.Evaluate(claim, Claims.Now).IsAllowed);
    }

    [Fact]
    public void FutureRelease_IsScheduled()
    {
        var claim = Claims.Free();
        claim.Value!.ReleaseTime = Claims.Now.ToUnixTimeSeconds() + 3600;
        var decision = ClaimAccessGuard.Evaluate(claim, Claims.Now);
        Assert.Equal(ClaimAccessReason.Scheduled, decision.Reason);
        Assert.Equal(ClaimAvailability.Excluded, decision.Availability);
    }

    [Fact]
    public void ReleaseExactlyNow_IsAllowed()
    {
        var claim = Claims.Free();
        claim.Value!.ReleaseTime = Claims.Now.ToUnixTimeSeconds();
        Assert.True(ClaimAccessGuard.Evaluate(claim, Claims.Now).IsAllowed);
    }

    [Theory]
    [InlineData("c:scheduled:hide")]
    [InlineData("c:scheduled:show")]
    [InlineData("c:scheduled-livestream")]
    [InlineData("C:Scheduled:Show")]
    public void ScheduledTag_WithoutReadableDate_IsScheduled(string tag)
    {
        var claim = Claims.Free();
        claim.Value!.ReleaseTime = null;
        claim.Value.Tags = new List<string> { tag };
        Assert.Equal(ClaimAccessReason.Scheduled, ClaimAccessGuard.Evaluate(claim, Claims.Now).Reason);
    }

    [Fact]
    public void ScheduledTag_WithPastDate_IsAllowed()
    {
        var claim = Claims.Free();
        claim.Value!.Tags = new List<string> { "c:scheduled:show" };
        Assert.True(ClaimAccessGuard.Evaluate(claim, Claims.Now).IsAllowed);
    }

    // ---- F1 : tags de contrôle (avec normalisation Unicode) --------------------------------------

    [Theory]
    [InlineData("c:members-only", ClaimAccessReason.MembersOnly)]
    [InlineData("C:Members-Only", ClaimAccessReason.MembersOnly)]
    [InlineData("c:mem\u200Bbers-only", ClaimAccessReason.MembersOnly)] // espace de largeur nulle
    [InlineData("\u200Bc:members-only", ClaimAccessReason.MembersOnly)]
    [InlineData("c：members-only", ClaimAccessReason.MembersOnly)] // deux-points pleine largeur
    [InlineData("ｃ：ｍｅｍｂｅｒｓ-only", ClaimAccessReason.MembersOnly)]
    [InlineData(" c:members-only ", ClaimAccessReason.MembersOnly)]
    [InlineData("c:members\uFEFF-only", ClaimAccessReason.MembersOnly)]
    [InlineData("c:mem\u034Fbers-only", ClaimAccessReason.MembersOnly)] // joncteur de graphèmes (Mn)
    [InlineData("c:members-only\u3164", ClaimAccessReason.MembersOnly)] // remplissage hangul (Lo)
    [InlineData("c:pur\uFE0Fchase", ClaimAccessReason.Purchase)]
    [InlineData("c:purchase", ClaimAccessReason.Purchase)]
    [InlineData("c:purchase:4.99", ClaimAccessReason.Purchase)]
    [InlineData("c:purch\u00ADase:4.99", ClaimAccessReason.Purchase)] // trait d'union conditionnel
    [InlineData("c:purchased-by-fans", ClaimAccessReason.Purchase)] // ADR-003 §9 : préfixe c:purchase*
    [InlineData("purchase:4.99", ClaimAccessReason.Purchase)] // ancienne forme (PURCHASE_TAG_OLD)
    [InlineData("c:rental", ClaimAccessReason.Rental)]
    [InlineData("c:rental:2.99:7d", ClaimAccessReason.Rental)]
    [InlineData("rental:2.99:7d", ClaimAccessReason.Rental)] // ancienne forme (RENTAL_TAG_OLD)
    [InlineData("c:unlisted", ClaimAccessReason.Unlisted)]
    [InlineData("c:unlisted\u200D", ClaimAccessReason.Unlisted)]
    [InlineData("c:private", ClaimAccessReason.Unlisted)]
    public void RestrictedTags_AreRefused_EvenWithoutFee(string tag, ClaimAccessReason expected)
    {
        // Paiement fiat : fee absent (api-inventory §3) : les tags seuls doivent suffire à refuser.
        var claim = Claims.Free();
        claim.Value!.Fee = null;
        claim.Value.Tags = new List<string> { "music", tag };
        var decision = ClaimAccessGuard.Evaluate(claim, Claims.Now);
        Assert.Equal(expected, decision.Reason);
        Assert.True(decision.IsAccessRestriction);
        Assert.Null(decision.Verified);
    }

    [Theory]
    [InlineData("purchase")] // sans deux-points : tag ordinaire
    [InlineData("rental")]
    [InlineData("members")]
    [InlineData("c:disable-comments")]
    [InlineData("chat:members-only")] // restreint le chat, pas le contenu (tags.ts)
    [InlineData("")]
    [InlineData("   ")]
    public void NonRestrictiveTags_AreAllowed(string tag)
    {
        var claim = Claims.Free();
        claim.Value!.Tags = new List<string> { tag };
        Assert.True(ClaimAccessGuard.Evaluate(claim, Claims.Now).IsAllowed);
    }

    [Fact]
    public void NullTagEntry_IsIgnored()
    {
        var claim = Claims.Free();
        claim.Value!.Tags = new List<string> { null!, "odysee" };
        Assert.True(ClaimAccessGuard.Evaluate(claim, Claims.Now).IsAllowed);
    }

    [Fact]
    public void LoneSurrogateTag_IsInvalid_WithoutThrowing()
    {
        var claim = Claims.Free();
        claim.Value!.Tags = new List<string> { "nsfw\uD800" };
        var decision = ClaimAccessGuard.Evaluate(claim, Claims.Now);
        Assert.Equal(ClaimAccessReason.Invalid, decision.Reason);
        Assert.Null(decision.Verified);
    }

    // ---- Contenu mature (ADR-002 §5, V8) ---------------------------------------------------------

    public static TheoryData<string> AllMatureTags()
    {
        var data = new TheoryData<string>();
        foreach (var tag in ContentPolicy.MatureTags)
        {
            data.Add(tag);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(AllMatureTags))]
    public void EveryMatureTag_IsExcluded(string tag)
    {
        var claim = Claims.Free();
        claim.Value!.Tags = new List<string> { "music", tag };
        var decision = ClaimAccessGuard.Evaluate(claim, Claims.Now);
        Assert.Equal(ClaimAccessReason.Mature, decision.Reason);
        Assert.Equal(ClaimAvailability.Excluded, decision.Availability);
        Assert.Null(decision.Verified);
    }

    [Theory]
    [InlineData("NSFW")]
    [InlineData("N\u200BSFW")] // V8 : U+200B
    [InlineData("ns\u200Cfw")]
    [InlineData("ＮＳＦＷ")] // pleine largeur
    [InlineData(" nsfw ")]
    [InlineData("nsfw\t")]
    [InlineData("Mature\u2060")] // U+2060 WORD JOINER
    [InlineData("nsfw\U000E0041")] // caractère « tag » (Cf hors du plan de base)
    [InlineData("big  boobs")]
    [InlineData("big\u00A0boobs")]
    [InlineData("Big\u3000Boobs")]
    [InlineData("ℌentai")] // NFKC : ℌ → H
    [InlineData("nsf\u034Fw")] // ignorables par défaut hors Cf
    [InlineData("nsfw\uFE0F")]
    [InlineData("nsfw\u3164")]
    [InlineData("ma\uFFA0ture")]
    public void NormalizedMatureTags_AreExcluded(string tag)
    {
        var claim = Claims.Free();
        claim.Value!.Tags = new List<string> { tag };
        Assert.Equal(ClaimAccessReason.Mature, ClaimAccessGuard.Evaluate(claim, Claims.Now).Reason);
    }

    [Theory]
    [InlineData("maturity")]
    [InlineData("nsfw-free")]
    [InlineData("classic")]
    [InlineData("bigboobs")] // la liste Odysee compare des tags exacts
    public void TagsMerelyContainingMatureWords_AreAllowed(string tag)
    {
        var claim = Claims.Free();
        claim.Value!.Tags = new List<string> { tag };
        Assert.True(ClaimAccessGuard.Evaluate(claim, Claims.Now).IsAllowed);
    }

    // ---- Ordre des décisions -----------------------------------------------------------------

    [Fact]
    public void PaidAndMature_IsExcluded_NotShownAsUnavailable()
    {
        var claim = Claims.Free();
        claim.Value!.Fee = Claims.Fee("\"5\"");
        claim.Value.Tags = new List<string> { "nsfw" };
        var decision = ClaimAccessGuard.Evaluate(claim, Claims.Now);
        Assert.Equal(ClaimAccessReason.Mature, decision.Reason);
        Assert.Equal(ClaimAvailability.Excluded, decision.Availability);
    }

    [Fact]
    public void PaidAndUnlisted_IsExcluded()
    {
        var claim = Claims.Free();
        claim.Value!.Fee = Claims.Fee("\"5\"");
        claim.Value.Tags = new List<string> { "c:unlisted" };
        Assert.Equal(ClaimAccessReason.Unlisted, ClaimAccessGuard.Evaluate(claim, Claims.Now).Reason);
    }

    [Fact]
    public void PaidAndScheduled_IsExcluded()
    {
        var claim = Claims.Free();
        claim.Value!.Fee = Claims.Fee("\"5\"");
        claim.Value.ReleaseTime = Claims.Now.ToUnixTimeSeconds() + 60;
        Assert.Equal(ClaimAccessReason.Scheduled, ClaimAccessGuard.Evaluate(claim, Claims.Now).Reason);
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

    [Fact]
    public void MembersOnlyWithZeroFee_IsMembersOnly()
    {
        var claim = Claims.Free();
        claim.Value!.Fee = Claims.Fee("\"0\"");
        claim.Value.Tags = new List<string> { "c:members-only" };
        var decision = ClaimAccessGuard.Evaluate(claim, Claims.Now);
        Assert.Equal(ClaimAccessReason.MembersOnly, decision.Reason);
        Assert.Equal(ClaimAvailability.Unavailable, decision.Availability);
    }

    // ---- F3 : nom du claim -----------------------------------------------------------------------

    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(null)]
    [InlineData("a/b")]
    [InlineData("../x")]
    [InlineData("a\\b")]
    [InlineData("a%2e")]
    [InlineData("%2e%2e")]
    [InlineData("a?b")]
    [InlineData("a#b")]
    [InlineData("a\u0000b")]
    [InlineData("a\nb")]
    [InlineData("a\u007Fb")]
    [InlineData("a\u200Bb")]
    [InlineData("a\uD800b")]
    [InlineData("a\u034Fb")]
    [InlineData("a\u3164b")]
    public void InvalidClaimName_IsInvalid(string? name)
    {
        var claim = Claims.Free();
        claim.Name = name;
        var decision = ClaimAccessGuard.Evaluate(claim, Claims.Now);
        Assert.Equal(ClaimAccessReason.Invalid, decision.Reason);
        Assert.Null(decision.Verified);
    }

    [Fact]
    public void TooLongClaimName_IsInvalid()
    {
        var claim = Claims.Free();
        claim.Name = new string('a', ClaimAccessGuard.MaxClaimNameLength + 1);
        Assert.Equal(ClaimAccessReason.Invalid, ClaimAccessGuard.Evaluate(claim, Claims.Now).Reason);
    }

    [Theory]
    [InlineData("channel-roundup-may-2026")]
    [InlineData("café vidéo")]
    [InlineData("a.b")]
    [InlineData("...")]
    [InlineData("名前")]
    public void ValidClaimName_IsAllowed(string name)
    {
        var claim = Claims.Free();
        claim.Name = name;
        Assert.True(ClaimAccessGuard.Evaluate(claim, Claims.Now).IsAllowed);
    }

    // ---- Média -----------------------------------------------------------------------------------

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
        Assert.Equal(ClaimAvailability.Excluded, decision.Availability);
    }

    [Fact]
    public void AudioStream_IsNotPlayable()
    {
        var claim = Claims.Free();
        claim.Value!.StreamType = "audio";
        Assert.Equal(ClaimAccessReason.NotPlayableMedia, ClaimAccessGuard.Evaluate(claim, Claims.Now).Reason);
    }

    [Theory]
    [InlineData("channel")]
    [InlineData("repost")]
    [InlineData("collection")]
    [InlineData("Stream")]
    [InlineData(null)]
    public void NonStreamClaim_IsNotPlayable(string? valueType)
    {
        var claim = Claims.Free();
        claim.ValueType = valueType;
        Assert.Equal(ClaimAccessReason.NotPlayableMedia, ClaimAccessGuard.Evaluate(claim, Claims.Now).Reason);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("78f")]
    [InlineData("786fca")] // préfixe seul : le sd_hash complet fait 96 caractères
    [InlineData("zzzzzz")]
    public void BadSdHash_IsNotPlayable(string? sd)
    {
        var claim = Claims.Free();
        claim.Value!.Source!.SdHash = sd;
        Assert.Equal(ClaimAccessReason.NotPlayableMedia, ClaimAccessGuard.Evaluate(claim, Claims.Now).Reason);
    }

    [Fact]
    public void SdHashLength_MustBeExactly96()
    {
        Assert.Equal(96, Claims.SdHash.Length);
        Assert.True(ClaimAccessGuard.IsSdHash(Claims.SdHash));
        Assert.True(ClaimAccessGuard.IsSdHash(Claims.SdHash.ToUpperInvariant()));
        Assert.False(ClaimAccessGuard.IsSdHash(Claims.SdHash[..95]));
        Assert.False(ClaimAccessGuard.IsSdHash(Claims.SdHash + "a"));
        Assert.False(ClaimAccessGuard.IsSdHash(Claims.SdHash + "\n"));
    }

    [Theory]
    [InlineData("EE58D95E7E42EC9479E13B28D57556F9FFB373DC")] // majuscules refusées (Odysee renvoie du minuscule)
    [InlineData("ee58d95e")]
    [InlineData("../../etc/passwd")]
    [InlineData("ee58d95e7e42ec9479e13b28d57556f9ffb373dc\n")] // « $ » accepterait le saut de ligne final
    [InlineData("ee58d95e7e42ec9479e13b28d57556f9ffb373dc0")]
    public void BadClaimId_IsInvalid(string id)
    {
        var claim = Claims.Free(id);
        Assert.Equal(ClaimAccessReason.Invalid, ClaimAccessGuard.Evaluate(claim, Claims.Now).Reason);
    }

    [Fact]
    public void ClaimWithoutValue_IsInvalid()
    {
        var claim = Claims.Free();
        claim.Value = null;
        Assert.Equal(ClaimAccessReason.Invalid, ClaimAccessGuard.Evaluate(claim, Claims.Now).Reason);
    }

    // ---- Libellés « indisponible » (A5) ----------------------------------------------------------

    [Theory]
    [InlineData(ClaimAccessReason.Paid, "[Paid]", "[Payant]")]
    [InlineData(ClaimAccessReason.Purchase, "[Paid]", "[Payant]")]
    [InlineData(ClaimAccessReason.MembersOnly, "[Members]", "[Membres]")]
    [InlineData(ClaimAccessReason.Rental, "[Rental]", "[Location]")]
    public void UnavailableReasons_HaveATitlePrefixAndANotice(ClaimAccessReason reason, string prefix, string frenchPrefix)
    {
        Assert.Equal(ClaimAvailability.Unavailable, ContentPolicy.GetAvailability(reason));
        Assert.Equal(prefix, ContentPolicy.GetUnavailableTitlePrefix(reason));
        Assert.Equal(frenchPrefix, ContentPolicy.GetUnavailableTitlePrefix(reason, "fr"));
        Assert.Contains("cannot be played in Jellyfin", ContentPolicy.GetUnavailableNotice(reason), StringComparison.Ordinal);
        Assert.Contains("lecture impossible dans Jellyfin", ContentPolicy.GetUnavailableNotice(reason, "fr"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ClaimAccessReason.Invalid)]
    [InlineData(ClaimAccessReason.NotPlayableMedia)]
    [InlineData(ClaimAccessReason.Mature)]
    [InlineData(ClaimAccessReason.Unlisted)]
    [InlineData(ClaimAccessReason.Scheduled)]
    public void ExcludedReasons_HaveNoUnavailableLabel(ClaimAccessReason reason)
    {
        Assert.Equal(ClaimAvailability.Excluded, ContentPolicy.GetAvailability(reason));
        Assert.Null(ContentPolicy.GetUnavailableTitlePrefix(reason));
        Assert.Null(ContentPolicy.GetUnavailableNotice(reason));
    }
}
