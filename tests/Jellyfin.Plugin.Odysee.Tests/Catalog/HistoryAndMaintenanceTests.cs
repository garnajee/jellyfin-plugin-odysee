using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Catalog;
using Jellyfin.Plugin.Odysee.Configuration;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Catalog;

/// <summary>ADR-002 §9 : playlist « Historique Odysee », migration v0.1.0, purge à la suppression d'un utilisateur.</summary>
public sealed class HistoryAndMaintenanceTests : IDisposable
{
    private readonly TestSlots _slots = new();
    private readonly FixedTimeProvider _time = new(Claims.Now);
    private readonly ChannelRegistries _channels;

    public HistoryAndMaintenanceTests()
    {
        _slots.Store.GetOrAssign(PrivateFixture.Owner);
        _channels = new ChannelRegistries(_slots.Directory, NullLogger<ChannelRegistry>.Instance);
    }

    public void Dispose()
    {
        _channels.Dispose();
        _slots.Dispose();
    }

    // ----- historique -----
    private HistoryPlaylistService History(FakeHistoryHost host)
        => new(host, _slots.ChannelDirectory, Jellyfin.Plugin.Odysee.Tests.Playback.Proxy.Create<IUserDataManager>((_, _) => null), NullLogger<HistoryPlaylistService>.Instance, _time);

    [Fact]
    public async Task History_IsCreatedPrivatelyForTheOwner_MostRecentFirst_AndRemembered()
    {
        var host = new FakeHistoryHost { Owner = PrivateFixture.Owner };
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        host.Watched = new[] { b, a };
        using var history = History(host);

        Assert.True(await history.SyncAsync(0, CancellationToken.None));

        var created = Assert.Single(host.Created);
        Assert.Equal(PrivateFixture.Owner, created.Owner);
        Assert.Equal(new[] { b, a }, created.Items);
        Assert.Equal(host.PlaylistId, _slots.Store.Snapshot()[0].PlaylistId);
    }

    [Fact]
    public async Task History_IsLeftAlone_WhenUnchanged_AndReplaced_WhenTheOrderChanges()
    {
        var host = new FakeHistoryHost { Owner = PrivateFixture.Owner };
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        host.Watched = new[] { a, b };
        using var history = History(host);
        await history.SyncAsync(0, CancellationToken.None);

        Assert.False(await history.SyncAsync(0, CancellationToken.None));
        Assert.Empty(host.Replaced);

        host.Watched = new[] { b, a }; // b vient d'être regardée
        Assert.True(await history.SyncAsync(0, CancellationToken.None));
        Assert.Equal(new[] { b, a }, Assert.Single(host.Replaced));
    }

    [Fact]
    public async Task History_NothingWithoutOwnerOrActivity()
    {
        var host = new FakeHistoryHost { Owner = null, Watched = new[] { Guid.NewGuid() } };
        using var history = History(host);
        Assert.False(await history.SyncAsync(0, CancellationToken.None));
        host.Owner = PrivateFixture.Owner;
        host.Watched = Array.Empty<Guid>();
        Assert.False(await history.SyncAsync(0, CancellationToken.None));
        Assert.Empty(host.Created);
    }

    // ----- migration et purge -----
    private PrivateChannelMaintenance Maintenance(FakeMaintenanceHost host, FakeConfigurationAccessor configuration, out RetentionRegistries registries)
    {
        registries = new RetentionRegistries(_slots.Directory, NullLogger<RetentionRegistry>.Instance);
        return new PrivateChannelMaintenance(host, _slots.ChannelDirectory, registries, new NoSearches(), configuration, NullLogger<PrivateChannelMaintenance>.Instance, _time, _channels);
    }

    [Fact]
    public async Task Migration_DeletesTheSharedV010ChannelAndItsRegistry_ThroughTheHostApi_Once()
    {
        var host = new FakeMaintenanceHost { Users = new[] { PrivateFixture.Owner } };
        var configuration = new FakeConfigurationAccessor();
        Directory.CreateDirectory(_slots.Directory);
        var legacy = Path.Combine(_slots.Directory, "retention.json");
        File.WriteAllText(legacy, "{}");
        using var maintenance = Maintenance(host, configuration, out var registries);
        using (registries)
        {
            await maintenance.RunOnceAsync(CancellationToken.None);
            await maintenance.RunOnceAsync(CancellationToken.None);
        }

        var deletion = Assert.Single(host.Deleted, d => d.ChannelId == _slots.ChannelDirectory.LegacyChannelId);
        Assert.True(deletion.WithChannel);
        Assert.False(File.Exists(legacy));
        Assert.Equal(PluginConfiguration.CurrentUserChannelMigrationVersion, configuration.Current.UserChannelMigrationVersion);
        Assert.Equal(_slots.ChannelDirectory.ChannelIds, host.Renamed.Take(Jellyfin.Plugin.Odysee.Domain.ItemIdentity.MaxSlots)); // nom affiché « Odysee »
    }

    [Fact]
    public async Task DeletedUser_ReleasesAndPurgesTheSlot_BeforeAnyReassignment()
    {
        var host = new FakeMaintenanceHost { Users = new[] { PrivateFixture.Owner } };
        var configuration = new FakeConfigurationAccessor();
        configuration.Current.UserChannelMigrationVersion = PluginConfiguration.CurrentUserChannelMigrationVersion;
        using var maintenance = Maintenance(host, configuration, out var registries);
        using (registries)
        {
            registries.For(0).Touch(Claims.FreeId, _time.Now);
            await registries.FlushAllAsync(CancellationToken.None);
            _channels.For(0).Touch(new string('c', 40), "Chaîne d'Alice", _time.Now);
            _channels.For(0).SetFavorite(new string('c', 40), true);
            await _channels.For(0).FlushAsync(CancellationToken.None);
            var channelFile = System.IO.Path.Combine(_slots.Directory, ChannelRegistries.FileNameOf(0));
            Assert.True(System.IO.File.Exists(channelFile));

            host.Users = Array.Empty<Guid>();
            await maintenance.OnUserDeletedAsync(PrivateFixture.Owner);

            var deletion = Assert.Single(host.Deleted);
            Assert.Equal(_slots.ChannelDirectory.ChannelId(0), deletion.ChannelId);
            Assert.False(deletion.WithChannel); // l'entité du canal reste (son fournisseur existe toujours)
            Assert.Empty(registries.For(0).Claims);
            Assert.Equal(0, _channels.For(0).Count); // chaînes et favoris d'Alice : jamais hérités par le prochain occupant
            Assert.False(System.IO.File.Exists(channelFile));
            Assert.Equal(Jellyfin.Plugin.Odysee.Catalog.SlotState.Free, _slots.Store.Snapshot()[0].State);
            Assert.Equal(0, _slots.Store.GetOrAssign(PrivateFixture.Other));
            Assert.Equal(2, _slots.Store.Generation(0));
        }
    }

    [Fact]
    public async Task Sweep_ReleasesSlotsWhoseOwnerVanished()
    {
        var host = new FakeMaintenanceHost { Users = Array.Empty<Guid>() };
        var configuration = new FakeConfigurationAccessor();
        configuration.Current.UserChannelMigrationVersion = PluginConfiguration.CurrentUserChannelMigrationVersion;
        using var maintenance = Maintenance(host, configuration, out var registries);
        using (registries)
        {
            await maintenance.RunOnceAsync(CancellationToken.None);
        }

        Assert.Single(host.Deleted);
        Assert.Null(_slots.Store.FindSlot(PrivateFixture.Owner));
    }

    private sealed class FakeHistoryHost : IHistoryHost
    {
        public Guid? Owner { get; set; }

        public IReadOnlyList<Guid> Watched { get; set; } = Array.Empty<Guid>();

        public Guid PlaylistId { get; } = Guid.NewGuid();

        public List<Guid> Entries { get; } = new();

        public List<(Guid Owner, IReadOnlyList<Guid> Items)> Created { get; } = new();

        public List<IReadOnlyList<Guid>> Replaced { get; } = new();

        public Guid? FindOwner(int slot) => Owner;

        public IReadOnlyList<Guid> GetWatched(int slot, Guid owner) => Watched;

        public IReadOnlyList<Guid>? GetPlaylistEntries(Guid playlistId, Guid owner)
            => playlistId == PlaylistId && Created.Count > 0 ? Entries.ToList() : null;

        public Task<Guid> CreatePlaylistAsync(Guid owner, IReadOnlyList<Guid> items)
        {
            Created.Add((owner, items.ToList()));
            Entries.AddRange(items);
            return Task.FromResult(PlaylistId);
        }

        public Task ReplaceEntriesAsync(Guid playlistId, Guid owner, IReadOnlyList<Guid> current, IReadOnlyList<Guid> desired)
        {
            Replaced.Add(desired.ToList());
            Entries.Clear();
            Entries.AddRange(desired);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeMaintenanceHost : IPrivateChannelMaintenanceHost
    {
        public Guid[] Users { get; set; } = Array.Empty<Guid>();

        public List<(Guid ChannelId, bool WithChannel)> Deleted { get; } = new();

        public List<Guid> Renamed { get; } = new();

        public Task EnsureChannelEntitiesAsync() => Task.CompletedTask;

        public Task<bool> EnsureDisplayNameAsync(Guid channelId, CancellationToken cancellationToken)
        {
            Renamed.Add(channelId);
            return Task.FromResult(true);
        }

        public Guid[] GetUserIds() => Users;

        public int DeleteChannelContent(Guid channelId, bool deleteChannel, CancellationToken cancellationToken)
        {
            Deleted.Add((channelId, deleteChannel));
            return 1;
        }
    }

    private sealed class NoSearches : ISearchClaimSource
    {
        public IReadOnlyList<CatalogEntry> ClaimsForSlot(int slot) => Array.Empty<CatalogEntry>();

        public IReadOnlyList<ChannelCandidate> ChannelsForSlot(int slot) => Array.Empty<ChannelCandidate>();

        public void ForgetSlot(int slot)
        {
        }
    }
}
