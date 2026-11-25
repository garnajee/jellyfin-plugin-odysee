using System;
using System.Linq;
using Jellyfin.Plugin.Odysee.Playback;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Playback;

/// <summary>Relay marker (RS-F4) and single-use ticket (RS-M1) of the loopback endpoint (V5).</summary>
public class RelayMarkerAndTicketTests
{
    private const string OtherClaim = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    private static readonly byte[] _key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

    [Fact]
    public void Marker_HasTheDocumentedForm()
    {
        using var marker = new RelayMarker(new FixedTimeProvider(Claims.Now), _key);
        var ua = marker.BuildUserAgent(Claims.FreeId);
        Assert.StartsWith(OdyseeConstants.UserAgent + " relay/", ua, StringComparison.Ordinal);
        var m = ua[RelayMarker.Prefix.Length..];
        Assert.Equal(22, m.Length);
        Assert.Matches("^[A-Za-z0-9_-]{22}$", m);
        Assert.Contains("(+https://github.com/garnajee/jellyfin-plugin-odysee)", ua, StringComparison.Ordinal);
    }

    [Fact]
    public void Marker_CurrentAndPreviousHour_AreAccepted_OlderIsRefused()
    {
        var time = new FixedTimeProvider(Claims.Now);
        using var marker = new RelayMarker(time, _key);
        var ua = marker.BuildUserAgent(Claims.FreeId);
        Assert.True(marker.IsValid(Claims.FreeId, ua));
        time.Now += TimeSpan.FromHours(1);
        Assert.True(marker.IsValid(Claims.FreeId, ua)); // source kept in cache for 5 min, straddling the hour
        time.Now += TimeSpan.FromHours(1);
        Assert.False(marker.IsValid(Claims.FreeId, ua));
    }

    [Fact]
    public void Marker_OfAnotherClaim_OrAnotherBootKey_IsRefused()
    {
        var time = new FixedTimeProvider(Claims.Now);
        using var marker = new RelayMarker(time, _key);
        using var otherBoot = new RelayMarker(time);
        Assert.False(marker.IsValid(Claims.FreeId, marker.BuildUserAgent(OtherClaim)));
        Assert.False(marker.IsValid(Claims.FreeId, otherBoot.BuildUserAgent(Claims.FreeId)));
        Assert.False(marker.IsValid(Claims.FreeId, null));
        Assert.False(marker.IsValid(Claims.FreeId, string.Empty));
        Assert.False(marker.IsValid(Claims.FreeId, OdyseeConstants.UserAgent));
        Assert.False(marker.IsValid(Claims.FreeId, "Lavf/60.3.100"));
        Assert.False(marker.IsValid(Claims.FreeId, marker.BuildUserAgent(Claims.FreeId) + "x"));
    }

    [Fact]
    public void DefaultKey_IsRandomPerInstance()
    {
        var time = new FixedTimeProvider(Claims.Now);
        using var first = new RelayMarker(time);
        using var second = new RelayMarker(time);
        Assert.NotEqual(first.BuildUserAgent(Claims.FreeId), second.BuildUserAgent(Claims.FreeId));
    }

    [Fact]
    public void Ticket_IsConsumedOnce()
    {
        var store = new RelayTicketStore(new FixedTimeProvider(Claims.Now));
        Assert.False(store.TryConsume(Claims.FreeId)); // without a ticket
        store.Issue(Claims.FreeId, "u");
        Assert.False(store.TryConsume(OtherClaim)); // ticket of another claim
        Assert.True(store.TryConsume(Claims.FreeId));
        Assert.False(store.TryConsume(Claims.FreeId)); // already consumed
    }

    [Fact]
    public void Ticket_ExpiresAfter10s_AndIsCounted()
    {
        var time = new FixedTimeProvider(Claims.Now);
        var store = new RelayTicketStore(time);
        store.Issue(Claims.FreeId, "u");
        time.Now += TimeSpan.FromSeconds(9);
        Assert.Equal(1, store.PendingCount);
        time.Now += TimeSpan.FromSeconds(1);
        Assert.False(store.TryConsume(Claims.FreeId));
        Assert.Equal(1, store.ExpiredCount);
    }

    [Fact]
    public void Tickets_AreBounded_PerClaimAndInTotal()
    {
        var time = new FixedTimeProvider(Claims.Now);
        var store = new RelayTicketStore(time);
        for (var i = 0; i < 10; i++)
        {
            store.Issue(Claims.FreeId, "u");
        }

        Assert.Equal(RelayTicketStore.MaxPerClaim, store.PendingCount);
        for (var i = 0; i < 100; i++)
        {
            store.Issue(i.ToString("x40", System.Globalization.CultureInfo.InvariantCulture), "u");
        }

        Assert.Equal(RelayTicketStore.MaxTotal, store.PendingCount);
    }

    [Fact]
    public void Ticket_ConsumesTheOldestValidOne()
    {
        var time = new FixedTimeProvider(Claims.Now);
        var store = new RelayTicketStore(time);
        store.Issue(Claims.FreeId, "u1");
        time.Now += TimeSpan.FromSeconds(5);
        store.Issue(Claims.FreeId, "u2");
        time.Now += TimeSpan.FromSeconds(6); // the first one has expired
        Assert.True(store.TryConsume(Claims.FreeId));
        Assert.False(store.TryConsume(Claims.FreeId));
        Assert.Equal(1, store.ExpiredCount);
    }
}
