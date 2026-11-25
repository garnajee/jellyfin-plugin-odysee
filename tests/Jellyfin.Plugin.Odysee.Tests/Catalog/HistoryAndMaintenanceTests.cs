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
    private HistoryPlaylistService History(FakeHistoryHost host, FakeSettings? settings = null)
        => new(host, _slots.ChannelDirectory, Jellyfin.Plugin.Odysee.Tests.Playback.Proxy.Create<IUserDataManager>((_, _) => null), NullLogger<HistoryPlaylistService>.Instance, _time, settings);

    [Fact]
    public async Task History_IsNamedInTheConfiguredLanguage_AndRenamedInPlace_OnALanguageChange()
    {
        var settings = new FakeSettings();
        var host = new FakeHistoryHost { Owner = PrivateFixture.Owner, Watched = new[] { Guid.NewGuid() } };
        using var history = History(host, settings);

        Assert.True(await history.SyncAsync(0, CancellationToken.None));
        Assert.Equal("Odysee history", host.Name); // English by default

        settings.Language = "fr";
        Assert.True(await history.SyncAsync(0, CancellationToken.None)); // same entries: renamed only
        Assert.Equal(new[] { "Historique Odysee" }, host.Renames);
        Assert.Single(host.Created); // same playlist, same Id
        Assert.Equal(host.PlaylistId, _slots.Store.Snapshot()[0].PlaylistId);

        host.Name = "My Odysee"; // renamed by the user: never overwritten
        settings.Language = "en";
        Assert.False(await history.SyncAsync(0, CancellationToken.None));
        Assert.Single(host.Renames);
    }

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
            var ownerGeneration = _slots.Store.Generation(0);
            Assert.Equal(0, _slots.Store.GetOrAssign(PrivateFixture.Other));
            Assert.NotEqual(ownerGeneration, _slots.Store.Generation(0));
        }
    }

    [Fact]
    public async Task DisabledUser_IsReleasedAndPurged_HistoryPlaylistIncluded_AndReEnablingGivesANewEmptyChannel()
    {
        var host = new FakeMaintenanceHost { Users = new[] { PrivateFixture.Owner } };
        var configuration = new FakeConfigurationAccessor();
        configuration.Current.UserChannelMigrationVersion = PluginConfiguration.CurrentUserChannelMigrationVersion;
        var playlist = Guid.NewGuid();
        _slots.Store.SetPlaylist(0, playlist);
        var generation = _slots.Store.Generation(0);
        using var maintenance = Maintenance(host, configuration, out var registries);
        using (registries)
        {
            registries.For(0).Touch(Claims.FreeId, _time.Now);
            await registries.FlushAllAsync(CancellationToken.None);
            _channels.For(0).Touch(new string('c', 40), "Chan", _time.Now);
            _channels.For(0).SetFavorite(new string('c', 40), true);
            await _channels.For(0).FlushAsync(CancellationToken.None);

            // Disabled (config saved; the release is done by the maintenance even if the admin request stopped early).
            configuration.Current.DisabledUserIds = new[] { PrivateFixture.Owner };
            _slots.Disabled.Add(PrivateFixture.Owner);
            Assert.Null(_slots.Store.FindSlot(PrivateFixture.Owner)); // no usable slot at once
            Assert.Equal(0, _slots.Store.FindAssignedSlot(PrivateFixture.Owner));
            await maintenance.RunOnceAsync(CancellationToken.None);

            Assert.Equal(_slots.ChannelDirectory.ChannelId(0), Assert.Single(host.Deleted).ChannelId);
            Assert.Equal(new[] { playlist }, host.DeletedPlaylists); // the user still exists: the plugin deletes it
            Assert.Empty(registries.For(0).Claims);
            Assert.Equal(0, _channels.For(0).Count);
            Assert.Equal(Jellyfin.Plugin.Odysee.Catalog.SlotState.Free, _slots.Store.Snapshot()[0].State);
            Assert.Null(_slots.Store.Snapshot()[0].PlaylistId);
            Assert.Null(_slots.Store.GetOrAssign(PrivateFixture.Owner)); // never a new slot while disabled
            Assert.False(_slots.Store.HasSlot(PrivateFixture.Owner));

            // Re-enabled: a NEW empty channel (new generation, so new Ids; registries already empty).
            configuration.Current.DisabledUserIds = Array.Empty<Guid>();
            _slots.Disabled.Clear();
            Assert.Equal(0, _slots.Store.GetOrAssign(PrivateFixture.Owner));
            Assert.NotEqual(generation, _slots.Store.Generation(0));
            Assert.Empty(registries.For(0).Claims);
            Assert.Equal(0, _channels.For(0).Count);
            Assert.Null(_slots.Store.Snapshot()[0].PlaylistId);
        }
    }

    [Fact]
    public void ReleasingADisabledUser_KeepsThePlaylistMappedToThePurgingSlot_AndRaisesTheEvent()
    {
        var playlist = Guid.NewGuid();
        _slots.Store.SetPlaylist(0, playlist);
        var released = new List<int>();
        _slots.Store.SlotReleased += (_, e) => released.Add(e.Slot);
        _slots.Disabled.Add(PrivateFixture.Owner);

        Assert.True(_slots.Store.ReleaseUser(PrivateFixture.Owner));
        Assert.False(_slots.Store.ReleaseUser(PrivateFixture.Owner)); // once
        Assert.Equal(new[] { 0 }, released);
        Assert.Equal(0, _slots.Store.SlotOfPlaylist(playlist)); // foreign to everyone until purged
        Assert.True(_slots.ChannelDirectory.IsForeign(0, PrivateFixture.Owner));
    }

    [Fact]
    public async Task Sweep_ReleasesSlotsWhoseOwnerVanished()
    {
        var host = new FakeMaintenanceHost { Users = new[] { Guid.NewGuid() } }; // liste non vide : hôte prêt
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

    [Fact]
    public async Task Purge_KeepsTheSlotPurging_WhileARegistryFileCannotBeDeleted()
    {
        var host = new FakeMaintenanceHost { Users = new[] { PrivateFixture.Owner } };
        var configuration = new FakeConfigurationAccessor();
        configuration.Current.UserChannelMigrationVersion = PluginConfiguration.CurrentUserChannelMigrationVersion;
        using var maintenance = Maintenance(host, configuration, out var registries);
        using (registries)
        {
            var blocked = Path.Combine(_slots.Directory, "retention-s00.json");
            Directory.CreateDirectory(blocked); // File.Delete échoue sur un dossier
            await maintenance.OnUserDeletedAsync(PrivateFixture.Owner);
            Assert.Equal(SlotState.Purging, _slots.Store.Snapshot()[0].State);
            Assert.NotEqual(0, _slots.Store.GetOrAssign(PrivateFixture.Other)); // jamais réaffecté avant la purge

            Directory.Delete(blocked);
            await maintenance.RunOnceAsync(CancellationToken.None);
            Assert.Equal(SlotState.Free, _slots.Store.Snapshot()[0].State);
        }
    }

    [Fact]
    public async Task Maintenance_ConnectsTheLeftoverProbe_OnStart()
    {
        var host = new FakeMaintenanceHost { Users = new[] { PrivateFixture.Owner } };
        var configuration = new FakeConfigurationAccessor();
        using var maintenance = Maintenance(host, configuration, out var registries);
        using (registries)
        {
            await maintenance.StartAsync(CancellationToken.None);
            try
            {
                Assert.NotNull(_slots.Store.LeftoverProbe);
                host.WithContent.Add(_slots.ChannelDirectory.ChannelId(1));
                Assert.Equal(2, _slots.Store.GetOrAssign(PrivateFixture.Other)); // emplacement 1 : lignes restantes
                Assert.Equal(SlotState.Purging, _slots.Store.Snapshot()[1].State);
            }
            finally
            {
                await maintenance.StopAsync(CancellationToken.None);
            }
        }

        Assert.Null(_slots.Store.LeftoverProbe);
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

        public string? Name { get; set; }

        public List<string> Renames { get; } = new();

        public Task<Guid> CreatePlaylistAsync(Guid owner, IReadOnlyList<Guid> items, string name)
        {
            Name = name;
            Created.Add((owner, items.ToList()));
            Entries.AddRange(items);
            return Task.FromResult(PlaylistId);
        }

        public string? GetPlaylistName(Guid playlistId, Guid owner) => playlistId == PlaylistId && Created.Count > 0 ? Name : null;

        public Task RenamePlaylistAsync(Guid playlistId, Guid owner, string name)
        {
            Renames.Add(name);
            Name = name;
            return Task.CompletedTask;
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

        public HashSet<Guid> WithContent { get; } = new();

        public bool HasChannelContent(Guid channelId) => WithContent.Contains(channelId);

        public int DeleteChannelContent(Guid channelId, bool deleteChannel, CancellationToken cancellationToken)
        {
            Deleted.Add((channelId, deleteChannel));
            return 1;
        }

        public List<Guid> DeletedPlaylists { get; } = new();

        public bool DeletePlaylist(Guid playlistId)
        {
            DeletedPlaylists.Add(playlistId);
            return true;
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
