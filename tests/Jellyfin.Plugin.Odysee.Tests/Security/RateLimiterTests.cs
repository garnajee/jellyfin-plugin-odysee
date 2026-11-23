using System;
using System.Collections.Generic;
using Jellyfin.Plugin.Odysee.Security;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Security;

/// <summary>Budget de lecture (ADR-003 §8, V8, V8 bis ; RS-H1), horloge contrôlée.</summary>
public class RateLimiterTests
{
    private const string A = "userA";
    private const string B = "userB";
    private const string C = "userC";

    private static string Claim(int n) => n.ToString("x40", System.Globalization.CultureInfo.InvariantCulture);

    private static (RateLimiter Limiter, FixedTimeProvider Time) Create(int global = 2)
    {
        var time = new FixedTimeProvider(Claims.Now);
        return (new RateLimiter(new RateLimiterOptions { GlobalNewClaimsPerWindow = global }, time), time);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 1)]
    [InlineData(3, 2)]
    [InlineData(5, 4)]
    public void UserBucket_IsMaxOneGlobalMinusOne(int global, int bucket)
        => Assert.Equal(bucket, new RateLimiterOptions { GlobalNewClaimsPerWindow = global }.UserBucket);

    [Fact]
    public void ThirdDistinctClaim_Within120s_IsRefusedByTheGlobalBudget_WithoutResolution()
    {
        var (limiter, time) = Create();
        Assert.Equal(Admission.Admitted, limiter.TryReserve(A, Claim(1)));
        limiter.Confirm(A, Claim(1));
        Assert.Equal(Admission.Admitted, limiter.TryReserve(B, Claim(2)));
        limiter.Confirm(B, Claim(2));
        time.Now += TimeSpan.FromSeconds(60);

        Assert.Equal(Admission.RefusedGlobal, limiter.TryReserve(C, Claim(3)));
        Assert.False(limiter.CanResolve(Claim(3))); // aucune résolution RSS possible pour ce claim

        time.Now += TimeSpan.FromSeconds(61); // fenêtre glissante écoulée
        Assert.Equal(Admission.Admitted, limiter.TryReserve(C, Claim(3)));
    }

    [Fact]
    public void OneUser_CannotOccupyTheWholeBudget()
    {
        var (limiter, _) = Create();
        Assert.Equal(Admission.Admitted, limiter.TryReserve(A, Claim(1)));
        limiter.Confirm(A, Claim(1));
        Assert.Equal(Admission.RefusedUser, limiter.TryReserve(A, Claim(2)));
        Assert.Equal(Admission.Admitted, limiter.TryReserve(B, Claim(2)));
    }

    [Fact]
    public void Reservation_WithoutStream_IsReturnedAfter30s()
    {
        var (limiter, time) = Create();
        Assert.Equal(Admission.Admitted, limiter.TryReserve(A, Claim(1)));
        Assert.True(limiter.CanResolve(Claim(1)));
        Assert.Equal(Admission.RefusedUser, limiter.TryReserve(A, Claim(2)));

        time.Now += TimeSpan.FromSeconds(30);
        Assert.False(limiter.CanResolve(Claim(1)));
        Assert.Equal(Admission.Admitted, limiter.TryReserve(A, Claim(2)));
    }

    [Fact]
    public void Reservation_IsNotReturned_WhenTheRssResolutionHappened()
    {
        var (limiter, time) = Create();
        limiter.TryReserve(A, Claim(1));
        limiter.RecordResolution(Claim(1)); // coût engagé chez Odysee
        time.Now += TimeSpan.FromSeconds(31);
        Assert.Equal(Admission.RefusedUser, limiter.TryReserve(A, Claim(2)));
        time.Now += TimeSpan.FromSeconds(90);
        Assert.Equal(Admission.Admitted, limiter.TryReserve(A, Claim(2)));
    }

    [Fact]
    public void TwoUsers_AStartsANewClaimEvery60s_BStillGetsOnePerWindow()
    {
        // V8 bis : A essaie un nouveau claim toutes les 60 s pendant 10 min ; B en demande un toutes les 120 s.
        var (limiter, time) = Create();
        var aAdmitted = 0;
        var bAdmitted = 0;
        var aRefused = 0;
        for (var minute = 0; minute < 10; minute++)
        {
            var a = limiter.TryReserve(A, Claim(100 + minute));
            if (a == Admission.Admitted)
            {
                aAdmitted++;
                limiter.Confirm(A, Claim(100 + minute));
                limiter.RecordResolution(Claim(100 + minute));
            }
            else
            {
                aRefused++;
            }

            if (minute % 2 == 0)
            {
                var b = limiter.TryReserve(B, Claim(200 + minute));
                Assert.Equal(Admission.Admitted, b);
                limiter.Confirm(B, Claim(200 + minute));
                limiter.RecordResolution(Claim(200 + minute));
                bAdmitted++;
            }

            time.Now += TimeSpan.FromSeconds(60);
        }

        Assert.Equal(5, bAdmitted);
        Assert.Equal(5, aAdmitted);
        Assert.Equal(5, aRefused);
        Assert.Equal(5, limiter.RefusalsByUser()[A]);
        Assert.False(limiter.RefusalsByUser().ContainsKey(B));
    }

    [Fact]
    public void ThreeViewersOfTheSameClaim_WithSeekBursts_NeverGet429()
    {
        var (limiter, time) = Create();
        foreach (var user in new[] { A, B, C })
        {
            Assert.NotEqual(Admission.RefusedGlobal, limiter.TryReserve(user, Claim(1)));
            limiter.Confirm(user, Claim(1));
        }

        for (var burst = 0; burst < 10; burst++)
        {
            foreach (var user in new[] { A, B, C })
            {
                for (var i = 0; i < 10; i++)
                {
                    Assert.True(limiter.TryCountStreamRequest(user, Claim(1)));
                    Assert.Contains(limiter.TryReserve(user, Claim(1)), new[] { Admission.Admitted, Admission.AlreadyActive });
                    using var lease = limiter.TryAcquireRelay(user);
                    Assert.NotNull(lease);
                }
            }

            time.Now += TimeSpan.FromSeconds(10);
        }
    }

    [Fact]
    public void LongPause_ThenSeek_ReResolutionOfAnEngagedClaim_IsFree()
    {
        var (limiter, time) = Create();
        limiter.TryReserve(A, Claim(1));
        limiter.Confirm(A, Claim(1));
        limiter.RecordResolution(Claim(1));
        time.Now += TimeSpan.FromMinutes(11);

        Assert.Equal(Admission.AlreadyActive, limiter.TryReserve(A, Claim(1)));
        Assert.True(limiter.CanResolve(Claim(1)));
        limiter.RecordResolution(Claim(1)); // inscrite (Odysee la compte) sans débiter de seau
        Assert.Equal(Admission.Admitted, limiter.TryReserve(B, Claim(2)));
        Assert.Equal(Admission.RefusedGlobal, limiter.TryReserve(C, Claim(3)));
    }

    [Fact]
    public void RelayLease_OlderThanTheMaximumAge_IsReclaimed_ExactlyOnce()
    {
        var time = new FixedTimeProvider(Claims.Now);
        var options = new RateLimiterOptions { MaxRelaysPerUser = 2, MaxRelaysGlobal = 2, RelayLeaseMaxAge = TimeSpan.FromHours(1) };
        var limiter = new RateLimiter(options, time);
        var stuck1 = limiter.TryAcquireRelay(A);
        var stuck2 = limiter.TryAcquireRelay(B);
        Assert.Null(limiter.TryAcquireRelay(C)); // plafond atteint : F5, des baux jamais rendus épuiseraient les relais

        time.Now += TimeSpan.FromMinutes(59);
        Assert.Null(limiter.TryAcquireRelay(C));
        time.Now += TimeSpan.FromMinutes(2);
        var fresh = limiter.TryAcquireRelay(C);
        Assert.NotNull(fresh);
        Assert.Equal(1, limiter.ActiveRelays);

        // La fin tardive de la réponse d'origine ne rend rien une seconde fois.
        stuck1!.Dispose();
        stuck2!.Dispose();
        Assert.Equal(1, limiter.ActiveRelays);
        Assert.Equal(0, limiter.ReapExpiredRelays());
        fresh!.Dispose();
        Assert.Equal(0, limiter.ActiveRelays);
    }

    [Fact]
    public void Relays_TwoPerUser_AndAGlobalCeiling()
    {
        var time = new FixedTimeProvider(Claims.Now);
        var limiter = new RateLimiter(new RateLimiterOptions { MaxRelaysPerUser = 2, MaxRelaysGlobal = 3 }, time);
        var a1 = limiter.TryAcquireRelay(A);
        var a2 = limiter.TryAcquireRelay(A);
        Assert.NotNull(a1);
        Assert.NotNull(a2);
        Assert.Null(limiter.TryAcquireRelay(A)); // 3ᵉ relais simultané de A
        var b1 = limiter.TryAcquireRelay(B);
        Assert.NotNull(b1);
        Assert.Null(limiter.TryAcquireRelay(C)); // plafond global
        a1!.Dispose();
        a1.Dispose(); // double libération sans effet
        Assert.Equal(2, limiter.ActiveRelays);
        using var c1 = limiter.TryAcquireRelay(C);
        Assert.NotNull(c1);
        a2!.Dispose();
        b1!.Dispose();
    }

    [Fact]
    public void StreamRequests_PerUserAndClaim_120PerMinute_NotSharedBetweenViewers()
    {
        var (limiter, time) = Create();
        for (var i = 0; i < 120; i++)
        {
            Assert.True(limiter.TryCountStreamRequest(A, Claim(1)));
        }

        Assert.False(limiter.TryCountStreamRequest(A, Claim(1)));
        Assert.True(limiter.TryCountStreamRequest(B, Claim(1)));
        time.Now += TimeSpan.FromMinutes(1);
        Assert.True(limiter.TryCountStreamRequest(A, Claim(1)));
    }

    [Fact]
    public void PlaybackInfo_30PerUserPerMinute()
    {
        var (limiter, _) = Create();
        for (var i = 0; i < 30; i++)
        {
            Assert.True(limiter.TryCountPlaybackInfo(A));
        }

        Assert.False(limiter.TryCountPlaybackInfo(A));
        Assert.True(limiter.TryCountPlaybackInfo(B));
    }

    [Fact]
    public void Odysee429_FreezesTheBudget_UntilRetryAfter()
    {
        var (limiter, time) = Create();
        limiter.TryReserve(A, Claim(1));
        limiter.Freeze(time.Now + TimeSpan.FromSeconds(120));
        Assert.True(limiter.IsFrozen);
        Assert.Equal(Admission.Frozen, limiter.TryReserve(B, Claim(2)));
        Assert.False(limiter.CanResolve(Claim(1))); // même un claim réservé n'est plus résolu
        time.Now += TimeSpan.FromSeconds(121);
        Assert.False(limiter.IsFrozen);
        Assert.Equal(Admission.Admitted, limiter.TryReserve(B, Claim(2)));
    }

    [Fact]
    public void Freeze_NeverShortensAnExistingFreeze()
    {
        var (limiter, time) = Create();
        limiter.Freeze(time.Now + TimeSpan.FromSeconds(120));
        limiter.Freeze(time.Now + TimeSpan.FromSeconds(10));
        time.Now += TimeSpan.FromSeconds(60);
        Assert.True(limiter.IsFrozen);
    }

    [Fact]
    public void Refusals_AreCountedPerUserKey()
    {
        var (limiter, _) = Create();
        limiter.TryReserve(A, Claim(1));
        limiter.Confirm(A, Claim(1));
        limiter.TryReserve(A, Claim(2));
        limiter.TryReserve(A, Claim(3));
        IReadOnlyDictionary<string, long> refusals = limiter.RefusalsByUser();
        Assert.Equal(2, refusals[A]);
    }

    [Fact]
    public void RssCap_AppliesToActiveClaims_AndSlidesWithTheWindow()
    {
        var time = new FixedTimeProvider(Claims.Now);
        var limiter = new RateLimiter(new RateLimiterOptions { GlobalRssResolutionsPerWindow = 3 }, time);
        limiter.TryReserve(A, Claim(1));
        limiter.Confirm(A, Claim(1));
        for (var i = 0; i < 3; i++)
        {
            Assert.True(limiter.CanResolve(Claim(1)));
            limiter.RecordResolution(Claim(1));
            time.Now += TimeSpan.FromSeconds(10);
        }

        Assert.False(limiter.CanResolve(Claim(1)));
        Assert.True(limiter.IsRssCapped);
        time.Now += TimeSpan.FromSeconds(91); // la 1re résolution (t0) sort de la fenêtre de 120 s
        Assert.True(limiter.CanResolve(Claim(1)));
        Assert.False(limiter.IsRssCapped);
    }

    [Fact]
    public void EngagedClaims_AreCappedPerUser_AndNeverRenewedBeyondTheCap()
    {
        var (limiter, time) = Create(global: 10);
        for (var i = 1; i <= 4; i++)
        {
            Assert.Equal(Admission.Admitted, limiter.TryReserve(A, Claim(i)));
            limiter.Confirm(A, Claim(i));
        }

        time.Now += TimeSpan.FromSeconds(130); // fenêtre passée : seuls les claims engagés restent actifs
        Assert.True(limiter.CanResolve(Claim(1)));
        Assert.True(limiter.CanResolve(Claim(3)));
        Assert.False(limiter.CanResolve(Claim(4))); // 4e claim : non engagé
        Assert.True(new RateLimiterOptions().MaxEngagedClaimsPerUser == 3);

        // Un autre utilisateur a son propre plafond.
        Assert.Equal(Admission.Admitted, limiter.TryReserve(B, Claim(9)));
        limiter.Confirm(B, Claim(9));
        time.Now += TimeSpan.FromSeconds(130);
        Assert.True(limiter.CanResolve(Claim(9)));
    }

    [Fact]
    public void AnonymousPlaybackInfo_HasAGlobalPerMinuteCounter()
    {
        var time = new FixedTimeProvider(Claims.Now);
        var limiter = new RateLimiter(new RateLimiterOptions { PlaybackInfoAnonymousPerMinute = 2 }, time);
        Assert.True(limiter.TryCountAnonymousPlaybackInfo());
        Assert.True(limiter.TryCountAnonymousPlaybackInfo());
        Assert.False(limiter.TryCountAnonymousPlaybackInfo());
        Assert.True(limiter.TryCountPlaybackInfo(A)); // sans effet sur les utilisateurs identifiés
        time.Now += TimeSpan.FromSeconds(61);
        Assert.True(limiter.TryCountAnonymousPlaybackInfo());
    }
}
