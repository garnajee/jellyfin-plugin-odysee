using System;
using System.Linq;
using Jellyfin.Plugin.Odysee.Diagnostics;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Diagnostics;

public class RecentErrorsTests
{
    [Fact]
    public void Record_KeepsNewestFirst_AndIsBoundedTo50()
    {
        var errors = new RecentErrors(new FixedTimeProvider(Claims.Now));
        for (var i = 0; i < 60; i++)
        {
            errors.Record(OdyseeCapability.Catalog, "Http 503", "claim_search", "erreur " + i);
        }

        var snapshot = errors.Snapshot();
        Assert.Equal(RecentErrors.Capacity, snapshot.Count);
        Assert.Equal("erreur 59", snapshot[0].Message);
        Assert.Equal("erreur 10", snapshot[^1].Message);
        Assert.All(snapshot, e => Assert.Equal(Claims.Now, e.TimestampUtc));
    }

    [Fact]
    public void Record_NeverKeepsSecrets()
    {
        // ADR-006 V4 : fixtures d'erreurs contenant des URL signées et des jetons.
        var errors = new RecentErrors();
        errors.Record(OdyseeCapability.Stream, "Http 403", "rss.head", "GET https://player.odycdn.com/v6/streams/a/b.mp4?rss_sig=SECRET1&rss_exp=1 failed");
        errors.Record(OdyseeCapability.Auth, "Http 401", "sso.token", "{\"access_token\":\"SECRET2\",\"refresh_token\":\"SECRET3\"} for bob.SECRET4@example.com");
        errors.Record(OdyseeCapability.Stream, "Http 403", "rss.head", "https://secure.odycdn.com/SECRET5/v6/x.mp4?hash77=SECRET6");
        errors.Record(OdyseeCapability.Search, "terme=SECRET7 /x?y", "lighthouse.search?s=SECRET8", "Authorization: Bearer SECRET9");

        foreach (var e in errors.Snapshot())
        {
            Assert.DoesNotContain("SECRET", e.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("SECRET", e.Kind, StringComparison.Ordinal);
            Assert.DoesNotContain("SECRET", e.Operation, StringComparison.Ordinal);
        }

        var last = errors.Snapshot()[0];
        Assert.Equal("unknown", last.Kind);
        Assert.Equal("unknown", last.Operation);
    }

    [Fact]
    public void Record_TruncatesLongMessages()
    {
        var errors = new RecentErrors();
        errors.Record(OdyseeCapability.Catalog, "Parse", "claim_search", new string('x', 1000));
        Assert.True(errors.Snapshot()[0].Message.Length <= RecentErrors.MaxMessageLength + 1);
    }

    [Fact]
    public void Clear_EmptiesTheRing()
    {
        var errors = new RecentErrors();
        errors.Record(OdyseeCapability.Catalog, "Timeout", "claim_search", "x");
        errors.Clear();
        Assert.Empty(errors.Snapshot());
    }
}

public class PluginMetricsTests
{
    [Fact]
    public void CountersAndCalls_AreRecorded()
    {
        var metrics = new PluginMetrics(new FixedTimeProvider(Claims.Now));
        metrics.Increment(PluginCounter.RssResolutions);
        metrics.Increment(PluginCounter.RssResolutions);
        metrics.Increment(PluginCounter.GuardRefusals);
        metrics.RecordCall(OdyseeCapability.Catalog, success: true);
        metrics.RecordCall(OdyseeCapability.Catalog, success: false);

        var snapshot = metrics.Snapshot();
        Assert.Equal(Claims.Now, snapshot.StartedAt);
        Assert.Equal(2, snapshot.Counters[PluginCounter.RssResolutions]);
        Assert.Equal(1, snapshot.Counters[PluginCounter.GuardRefusals]);
        Assert.Equal(0, snapshot.Counters[PluginCounter.AccessDenied]);
        Assert.Equal(2, snapshot.Calls[OdyseeCapability.Catalog]);
        Assert.Equal(1, snapshot.Failures[OdyseeCapability.Catalog]);
        Assert.Equal(Enum.GetValues<PluginCounter>().Length, snapshot.Counters.Count);
    }

    [Fact]
    public void UndefinedValues_AreRejected()
    {
        var metrics = new PluginMetrics();
        Assert.Throws<ArgumentOutOfRangeException>(() => metrics.Increment((PluginCounter)999));
        Assert.Throws<ArgumentOutOfRangeException>(() => metrics.RecordCall((OdyseeCapability)999, true));
    }

    [Fact]
    public void ConcurrentIncrements_AreNotLost()
    {
        var metrics = new PluginMetrics();
        System.Threading.Tasks.Parallel.For(0, 10_000, _ => metrics.Increment(PluginCounter.AccessDenied));
        Assert.Equal(10_000, metrics.Snapshot().Counters[PluginCounter.AccessDenied]);
        Assert.True(metrics.Snapshot().Counters.Values.Sum() >= 10_000);
    }
}
