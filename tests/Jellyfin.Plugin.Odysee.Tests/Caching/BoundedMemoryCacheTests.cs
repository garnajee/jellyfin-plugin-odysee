using System;
using Jellyfin.Plugin.Odysee.Caching;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Caching;

/// <summary>ADR-005 §4 (F11) : cache mémoire propre et borné.</summary>
public class BoundedMemoryCacheTests
{
    private readonly FixedTimeProvider _time = new(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));

    [Fact]
    public void SetThenGet_ReturnsTheValue_AndCountsHitsAndMisses()
    {
        using var cache = new BoundedMemoryCache(timeProvider: _time);
        Assert.True(cache.Set("k", "value", 100, TimeSpan.FromMinutes(5)));
        Assert.True(cache.TryGet<string>("k", out var value));
        Assert.Equal("value", value);
        Assert.False(cache.TryGet<string>("absent", out _));
        var stats = cache.Stats();
        Assert.Equal(1, stats.Entries);
        Assert.Equal(100, stats.EstimatedBytes);
        Assert.Equal(1, stats.Hits);
        Assert.Equal(1, stats.Misses);
        Assert.Equal(0.5, stats.HitRate);
    }

    [Fact]
    public void Entry_Expires_WithTheInjectedClock()
    {
        using var cache = new BoundedMemoryCache(timeProvider: _time);
        cache.Set("k", 1, 10, TimeSpan.FromMinutes(5));
        _time.Now += TimeSpan.FromMinutes(4) + TimeSpan.FromSeconds(59);
        Assert.True(cache.TryGet<int>("k", out _));
        _time.Now += TimeSpan.FromSeconds(1);
        Assert.False(cache.TryGet<int>("k", out _));
    }

    [Fact]
    public void WrongType_IsAMiss()
    {
        using var cache = new BoundedMemoryCache(timeProvider: _time);
        cache.Set("k", "text", 10, TimeSpan.FromMinutes(1));
        Assert.False(cache.TryGet<int>("k", out _));
    }

    [Fact]
    public void TotalSize_NeverExceedsTheLimit()
    {
        using var cache = new BoundedMemoryCache(1_000, _time);
        for (var i = 0; i < 200; i++)
        {
            cache.Set("k" + i, i, 100, TimeSpan.FromMinutes(5));
        }

        Assert.True(cache.Stats().EstimatedBytes <= 1_000);
        Assert.True(cache.Stats().Entries <= 10);
    }

    [Fact]
    public void OversizedEntry_IsIgnored_AndLimitIsCappedAt16MiB()
    {
        using var cache = new BoundedMemoryCache(long.MaxValue, _time);
        Assert.Equal(16L * 1024 * 1024, cache.Stats().MaxBytes);
        Assert.False(cache.Set("big", 1, (16L * 1024 * 1024) + 1, TimeSpan.FromMinutes(1)));
        Assert.False(cache.TryGet<int>("big", out _));
    }

    [Fact]
    public void RemoveAndClear_EmptyTheCache()
    {
        using var cache = new BoundedMemoryCache(timeProvider: _time);
        cache.Set("a", 1, 10, TimeSpan.FromMinutes(1));
        cache.Set("b", 2, 10, TimeSpan.FromMinutes(1));
        cache.Remove("a");
        Assert.False(cache.TryGet<int>("a", out _));
        cache.Clear();
        Assert.Equal(0, cache.Stats().Entries);
    }

    [Fact]
    public void InvalidArguments_Throw()
    {
        using var cache = new BoundedMemoryCache(timeProvider: _time);
        Assert.Throws<ArgumentOutOfRangeException>(() => cache.Set("k", 1, 10, TimeSpan.Zero));
        Assert.Throws<ArgumentException>(() => cache.Set(string.Empty, 1, 10, TimeSpan.FromMinutes(1)));
    }

    [Fact]
    public void EntrySize_HasAFloorOf64Bytes()
    {
        using var cache = new BoundedMemoryCache(10_000);
        Assert.True(cache.Set("a", "x", 1, TimeSpan.FromMinutes(1)));
        Assert.True(cache.Set("b", "y", 0, TimeSpan.FromMinutes(1)));
        Assert.Equal(128, cache.Stats().EstimatedBytes);
    }

    [Fact]
    public void ManyTinyEntries_CannotExceedTheByteLimit()
    {
        using var cache = new BoundedMemoryCache(640);
        for (var i = 0; i < 100; i++)
        {
            cache.Set("k" + i, i, 1, TimeSpan.FromMinutes(1));
        }

        Assert.True(cache.Stats().EstimatedBytes <= 640);
        Assert.True(cache.Stats().Entries <= 10);
    }
}
