using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Catalog;
using Jellyfin.Plugin.Odysee.Configuration;
using MediaBrowser.Controller.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Catalog;

/// <summary>v0.3.0: rewrite of stored Odysee videos (fields the host only sets on a new item).</summary>
public sealed class StoredItemMaintenanceTests
{
    [Fact]
    public async Task FormerRating_IsClearedOnce_WithoutTouchingIds()
    {
        var rated = new Video { Id = Guid.NewGuid(), ExternalId = "a", OfficialRating = "PG-13", Name = "A" };
        var unrated = new Video { Id = Guid.NewGuid(), ExternalId = "b", Name = "B" };
        var host = new FakeHost(rated, unrated);
        var configuration = new FakeConfigurationAccessor();
        using var maintenance = new StoredItemMaintenance(host, configuration, NullLogger<StoredItemMaintenance>.Instance);

        Assert.True(await maintenance.TryRunAsync(CancellationToken.None));
        Assert.Null(rated.OfficialRating);
        Assert.Equal("a", rated.ExternalId);
        Assert.Single(host.Saved);
        Assert.Equal(PluginConfiguration.CurrentItemRatingVersion, configuration.Current.ItemRatingVersion);

        Assert.True(await maintenance.TryRunAsync(CancellationToken.None)); // already applied: no second pass
        Assert.Equal(1, host.Reads);
    }

    [Fact]
    public async Task HostNotReady_PostponesWithoutRecordingTheVersion()
    {
        var host = new FakeHost { NotReady = true };
        var configuration = new FakeConfigurationAccessor();
        using var maintenance = new StoredItemMaintenance(host, configuration, NullLogger<StoredItemMaintenance>.Instance);

        Assert.False(await maintenance.TryRunAsync(CancellationToken.None));
        Assert.Equal(0, configuration.Current.ItemRatingVersion);
    }

    internal sealed class FakeHost : IStoredItemHost
    {
        private readonly List<BaseItem> _items;

        public FakeHost(params BaseItem[] items) => _items = new List<BaseItem>(items);

        public bool NotReady { get; set; }

        public int Reads { get; private set; }

        public List<BaseItem> Saved { get; } = new();

        public IReadOnlyList<BaseItem> GetOdyseeVideos()
        {
            Reads++;
            return NotReady ? throw new InvalidOperationException("not ready") : _items;
        }

        public Task SaveAsync(BaseItem item, CancellationToken cancellationToken)
        {
            Saved.Add(item);
            return Task.CompletedTask;
        }
    }
}
