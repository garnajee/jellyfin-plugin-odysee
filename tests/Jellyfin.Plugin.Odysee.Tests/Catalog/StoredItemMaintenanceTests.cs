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
        Assert.Equal("en", configuration.Current.ItemTextLanguage);
    }

    [Fact]
    public async Task FormerRating_IsClearedOnce_OnTheChannelEntities_AndHistoryPlaylists_AfterVersion1()
    {
        // D3/R1 (v0.3.0 container validation): an installation already at version 1 (videos only) gets version 2.
        var video = new Video { Id = Guid.NewGuid(), Name = "V" };
        var channel = new MediaBrowser.Controller.Channels.Channel { Id = Guid.NewGuid(), Name = "Odysee", OfficialRating = "PG-13" };
        var playlist = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), Name = "Odysee history", OfficialRating = "PG-13" };
        var unrated = new MediaBrowser.Controller.Channels.Channel { Id = Guid.NewGuid(), Name = "Odysee" };
        var host = new FakeHost(video);
        host.Containers.AddRange(new BaseItem[] { channel, unrated, playlist });
        var configuration = new FakeConfigurationAccessor();
        configuration.Current.ItemRatingVersion = 1;
        configuration.Current.ItemTextLanguage = "en";
        using var maintenance = new StoredItemMaintenance(host, configuration, NullLogger<StoredItemMaintenance>.Instance);
        Assert.False(maintenance.IsUpToDate);

        Assert.True(await maintenance.TryRunAsync(CancellationToken.None));
        Assert.Null(channel.OfficialRating);
        Assert.Null(playlist.OfficialRating);
        Assert.Equal(new BaseItem[] { channel, playlist }, host.Saved); // only the rated ones are saved
        Assert.Equal(2, configuration.Current.ItemRatingVersion);

        Assert.True(await maintenance.TryRunAsync(CancellationToken.None)); // once only
        Assert.Equal(2, host.Saved.Count);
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

    [Fact]
    public async Task LanguageChange_RelabelsOnlyThePluginTexts_InPlace()
    {
        const string Url = "https://odysee.com/@chan:1/video:2";
        var paid = new Video
        {
            Id = Guid.NewGuid(),
            Name = "[Payant] Chaîne : le film",
            Overview = "Contenu payant sur Odysee : lecture impossible dans Jellyfin. Aucun achat n'est jamais effectué par Jellyfin.\n\n"
                + Url + "\nChaîne : Ma chaîne\n\nDescription\nChaîne : citation",
        };
        var free = new Video { Id = Guid.NewGuid(), Name = "Libre", Overview = Url + "\nChaîne : Autre" };
        var publisher = new Video { Id = Guid.NewGuid(), Name = "[Payant]x", Overview = "Texte\nChaîne : rien" };
        var id = paid.Id;
        var host = new FakeHost(paid, free, publisher);
        var configuration = new FakeConfigurationAccessor();
        configuration.Current.ItemRatingVersion = PluginConfiguration.CurrentItemRatingVersion;
        using var maintenance = new StoredItemMaintenance(host, configuration, NullLogger<StoredItemMaintenance>.Instance);

        Assert.True(await maintenance.TryRunAsync(CancellationToken.None)); // legacy French texts -> English (default)
        Assert.Equal("[Paid] Chaîne : le film", paid.Name);
        Assert.Equal(
            "Paid content on Odysee: it cannot be played in Jellyfin. Jellyfin never makes any purchase.\n\n" + Url + "\nChannel: Ma chaîne\n\nDescription\nChaîne : citation",
            paid.Overview);
        Assert.Equal(Url + "\nChannel: Autre", free.Overview);
        Assert.Equal("[Payant]x", publisher.Name); // publisher text untouched
        Assert.Equal("Texte\nChaîne : rien", publisher.Overview);
        Assert.Equal(id, paid.Id);
        Assert.Equal("en", configuration.Current.ItemTextLanguage);
        Assert.Equal(2, host.Saved.Count);

        configuration.Current.Language = "fr";
        Assert.True(await maintenance.TryRunAsync(CancellationToken.None));
        Assert.Equal("[Payant] Chaîne : le film", paid.Name);
        Assert.StartsWith("Contenu payant sur Odysee", paid.Overview, StringComparison.Ordinal);
        Assert.Equal(Url + "\nChaîne : Autre", free.Overview);
        Assert.Equal("fr", configuration.Current.ItemTextLanguage);
    }

    internal sealed class FakeHost : IStoredItemHost
    {
        private readonly List<BaseItem> _items;

        public FakeHost(params BaseItem[] items) => _items = new List<BaseItem>(items);

        public List<BaseItem> Containers { get; } = new();

        public bool NotReady { get; set; }

        public int Reads { get; private set; }

        public List<BaseItem> Saved { get; } = new();

        public IReadOnlyList<BaseItem> GetOdyseeVideos()
        {
            Reads++;
            return NotReady ? throw new InvalidOperationException("not ready") : _items;
        }

        public IReadOnlyList<BaseItem> GetOdyseeContainers()
            => NotReady ? throw new InvalidOperationException("not ready") : Containers;

        public Task SaveAsync(BaseItem item, CancellationToken cancellationToken)
        {
            Saved.Add(item);
            return Task.CompletedTask;
        }
    }
}
