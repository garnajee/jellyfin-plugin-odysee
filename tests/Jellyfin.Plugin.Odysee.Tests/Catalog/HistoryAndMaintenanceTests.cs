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

/// <summary>ADR-002 §9: "Odysee History" playlist, v0.1.0 migration, purge when a user is deleted.</summary>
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
    private HistoryPlaylistService History(FakeHistoryHost host, FakeSettings? settings = null, TimeProvider? time = null, HistoryResyncSignal? resync = null)
        => new(host, _slots.ChannelDirectory, Jellyfin.Plugin.Odysee.Tests.Playback.Proxy.Create<IUserDataManager>((_, _) => null), NullLogger<HistoryPlaylistService>.Instance, time ?? _time, settings, resync);

    [Fact]
    public async Task ResyncSignal_IsWired_OnStart_AndIgnoresSlotsWithoutScope()
    {
        var signal = new HistoryResyncSignal();
        using var history = History(new FakeHistoryHost { Owner = PrivateFixture.Owner }, resync: signal);
        await history.StartAsync(CancellationToken.None);
        try
        {
            signal.Request(31); // free slot: ignored, never throws
            signal.Request(-1);
            Assert.Null(history.LastScheduled);
            signal.Request(0);
            Assert.NotNull(history.LastScheduled);
            Assert.NotNull(history.LastLateScheduled);
        }
        finally
        {
            await history.StopAsync(CancellationToken.None);
        }

        signal.Request(0); // unsubscribed on stop: nothing scheduled any more
    }

    [Fact]
    public async Task Resync_AddsARecreatedWatchedVideo_AfterTheDebounce_AndAgainAfterTheLatePass()
    {
        // O2 (v0.3.0 container validation): the watched video came back under "Kept" but stayed out of the history.
        var first = Guid.NewGuid();
        var recreated = Guid.NewGuid();
        var host = new FakeHistoryHost { Owner = PrivateFixture.Owner, Watched = new[] { first } };
        var time = new ManualTimeProvider();
        using var history = History(host, time: time);
        Assert.True(await history.SyncAsync(0, CancellationToken.None));

        host.Watched = new[] { recreated, first }; // user data reattached to the recreated video
        history.RequestResync(0);
        await time.FireAsync(HistoryPlaylistService.Debounce);
        await history.LastScheduled!;
        Assert.Equal(new[] { recreated, first }, host.Entries);

        host.Watched = new[] { first, recreated }; // user data reattached only later: caught by the late pass
        await time.FireAsync(HistoryPlaylistService.LateResync);
        await history.LastLateScheduled!;
        await time.FireAsync(HistoryPlaylistService.Debounce);
        await history.LastScheduled!;
        Assert.Equal(new[] { first, recreated }, host.Entries);
    }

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

        host.Name = "odysee-65f90b8b0771d5faedcf4d01737b46b6"; // folder name left as displayed name: given its name again
        Assert.True(await history.SyncAsync(0, CancellationToken.None));
        Assert.Equal(new[] { "Historique Odysee", "Historique Odysee" }, host.Renames);

        host.Name = "My Odysee"; // renamed by the user: never overwritten
        settings.Language = "en";
        Assert.False(await history.SyncAsync(0, CancellationToken.None));
        Assert.Equal(2, host.Renames.Count);
    }

    [Theory]
    [InlineData("Odysee history", "Historique Odysee")] // name given by the plugin: the configured language
    [InlineData("My Odysee", "My Odysee")] // renamed by the user: kept
    public async Task LegacyHistory_IsRecreatedInAnOpaqueFolder_FromTheUserData_ThenDeleted(string legacyName, string expectedName)
    {
        // v0.4.3: the v0.4.2 history lives in "playlists/Odysee history", its Id computable from that name.
        var legacy = Guid.NewGuid();
        var (a, b, c) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var host = new FakeHistoryHost { Owner = PrivateFixture.Owner, Name = legacyName, Watched = new[] { c, b, a } };
        host.Legacy.Add(legacy);
        host.Entries.AddRange(new[] { b, a });
        _slots.Store.SetPlaylist(0, legacy);
        using var history = History(host, new FakeSettings { Language = "fr" });

        Assert.True(await history.SyncAsync(0, CancellationToken.None));

        var created = Assert.Single(host.Created);
        Assert.Equal(new[] { c, b, a }, created.Items); // rebuilt from the user data, nothing lost
        Assert.Equal(expectedName, host.Name);
        Assert.Equal(host.PlaylistId, _slots.Store.Snapshot()[0].PlaylistId);
        Assert.Equal(new[] { legacy }, host.DeletedPlaylists);
        Assert.Equal(0, _slots.Store.SlotOfPlaylist(host.PlaylistId));
        Assert.Null(_slots.Store.SlotOfPlaylist(legacy));

        Assert.False(await history.SyncAsync(0, CancellationToken.None)); // migrated once
        Assert.Single(host.Created);
    }

    [Fact]
    public async Task LegacyHistory_IsKept_WhenTheOpaqueOneCannotBeCreated()
    {
        var legacy = Guid.NewGuid();
        var host = new FakeHistoryHost { Owner = PrivateFixture.Owner, Name = "Odysee history", Watched = new[] { Guid.NewGuid() }, FailCreation = true };
        host.Legacy.Add(legacy);
        _slots.Store.SetPlaylist(0, legacy);
        using var history = History(host);

        Assert.False(await history.SyncAsync(0, CancellationToken.None));

        Assert.Empty(host.DeletedPlaylists);
        Assert.Equal(legacy, _slots.Store.Snapshot()[0].PlaylistId);
    }

    [Fact]
    public async Task LegacyHistory_WithoutWatchedVideos_IsDeleted_AndNotRecreated()
    {
        var legacy = Guid.NewGuid();
        var host = new FakeHistoryHost { Owner = PrivateFixture.Owner, Name = "Odysee history" };
        host.Legacy.Add(legacy);
        _slots.Store.SetPlaylist(0, legacy);
        using var history = History(host);

        Assert.True(await history.SyncAsync(0, CancellationToken.None));

        Assert.Empty(host.Created);
        Assert.Equal(new[] { legacy }, host.DeletedPlaylists);
        Assert.Null(_slots.Store.Snapshot()[0].PlaylistId);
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

        host.Watched = new[] { b, a }; // b was just watched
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

    // ----- migration and purge -----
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
        Assert.Equal(_slots.ChannelDirectory.ChannelIds, host.Renamed.Take(Jellyfin.Plugin.Odysee.Domain.ItemIdentity.MaxSlots)); // displayed name "Odysee"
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
            _channels.For(0).Touch(new string('c', 40), "Alice's channel", _time.Now);
            _channels.For(0).SetFavorite(new string('c', 40), true);
            await _channels.For(0).FlushAsync(CancellationToken.None);
            var channelFile = System.IO.Path.Combine(_slots.Directory, ChannelRegistries.FileNameOf(0));
            Assert.True(System.IO.File.Exists(channelFile));

            host.Users = Array.Empty<Guid>();
            await maintenance.OnUserDeletedAsync(PrivateFixture.Owner);

            var deletion = Assert.Single(host.Deleted);
            Assert.Equal(_slots.ChannelDirectory.ChannelId(0), deletion.ChannelId);
            Assert.False(deletion.WithChannel); // the channel entity stays (its provider still exists)
            Assert.Empty(registries.For(0).Claims);
            Assert.Equal(0, _channels.For(0).Count); // Alice's channels and favorites: never inherited by the next occupant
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
        var host = new FakeMaintenanceHost { Users = new[] { Guid.NewGuid() } }; // non-empty list: host ready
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
            Directory.CreateDirectory(blocked); // File.Delete fails on a folder
            await maintenance.OnUserDeletedAsync(PrivateFixture.Owner);
            Assert.Equal(SlotState.Purging, _slots.Store.Snapshot()[0].State);
            Assert.NotEqual(0, _slots.Store.GetOrAssign(PrivateFixture.Other)); // never reassigned before the purge

            Directory.Delete(blocked);
            await maintenance.RunOnceAsync(CancellationToken.None);
            Assert.Equal(SlotState.Free, _slots.Store.Snapshot()[0].State);
        }
    }

    [Fact]
    public void Watched_ReadsTheUserDataThroughTheBatch_SoARecreatedVideoIsSeen()
    {
        // O2 (v0.3.0 container validation): GetUserData reads only the rows held by the item object, empty on a video the
        // host recreated (same Id) until another save; the batch also reads the database, where the host reattached them.
        var channelId = _slots.ChannelDirectory.ChannelId(0);
        var video = new MediaBrowser.Controller.Entities.Video { Id = Guid.NewGuid(), ChannelId = channelId, ExternalId = "x" };
        video.ProviderIds["Odysee"] = "claim";
        var user = new Jellyfin.Database.Implementations.Entities.User("alice", "default", "default") { Id = PrivateFixture.Owner };
        var library = Jellyfin.Plugin.Odysee.Tests.Playback.Proxy.Create<ILibraryManager>((m, _) => m.Name == "GetItemList"
            ? new List<MediaBrowser.Controller.Entities.BaseItem> { video }
            : null);
        var users = Jellyfin.Plugin.Odysee.Tests.Playback.Proxy.Create<IUserManager>((m, _) => m.Name == "GetUserById" ? user : null);
        var userData = Jellyfin.Plugin.Odysee.Tests.Playback.Proxy.Create<IUserDataManager>((m, _) => m.Name switch
        {
            "GetUserData" => new MediaBrowser.Controller.Entities.UserItemData { Key = "k" }, // stale: not played
            "GetUserDataBatch" => new Dictionary<Guid, MediaBrowser.Controller.Entities.UserItemData>
            {
                [video.Id] = new() { Key = "k", Played = true, LastPlayedDate = DateTime.UtcNow },
            },
            _ => null,
        });
        var host = new HistoryHost(library, users, userData, null!, _slots.ChannelDirectory, null!, null!, new AlwaysAuthentic(), new FakeIdentity(), null!);

        Assert.Equal(new[] { video.Id }, host.GetWatched(0, PrivateFixture.Owner));
    }

    [Fact]
    public async Task PlaylistEntries_AreReadFromTheDatabase_AndStaleCachedLinksAreRemovedToo()
    {
        // O2 (v0.3.0 container validation): the cached playlist still listed deleted videos (same Ids once recreated),
        // the database did not, so the history was considered up to date and the videos never came back.
        Guid A() => Guid.NewGuid();
        var (kept, deleted1, deleted2) = (A(), A(), A());
        var playlistId = Guid.NewGuid();
        static MediaBrowser.Controller.Entities.LinkedChild Link(Guid id) => new() { ItemId = id };
        var cached = new MediaBrowser.Controller.Playlists.Playlist { Id = playlistId, OwnerUserId = PrivateFixture.Owner, LinkedChildren = new[] { Link(kept), Link(deleted1), Link(deleted2) } };
        var persisted = new MediaBrowser.Controller.Playlists.Playlist { Id = playlistId, OwnerUserId = PrivateFixture.Owner, LinkedChildren = new[] { Link(kept) } };
        var library = Jellyfin.Plugin.Odysee.Tests.Playback.Proxy.Create<ILibraryManager>((m, _) => m.Name == "GetItemById" ? cached : null);
        List<string>? removed = null;
        var playlists = Jellyfin.Plugin.Odysee.Tests.Playback.Proxy.Create<MediaBrowser.Controller.Playlists.IPlaylistManager>((m, args) =>
        {
            if (m.Name == "RemoveItemFromPlaylistAsync")
            {
                removed = ((IEnumerable<string>)args![1]!).ToList();
                return Task.CompletedTask;
            }

            return m.Name == "GetPlaylistForUser" ? persisted : null;
        });
        var host = new HistoryHost(library, null!, null!, playlists, _slots.ChannelDirectory, null!, null!, new AlwaysAuthentic(), new FakeIdentity(), null!);

        Assert.Equal(new[] { kept }, host.GetPlaylistEntries(playlistId, PrivateFixture.Owner));
        Assert.Null(host.GetPlaylistEntries(playlistId, Guid.NewGuid())); // another owner

        await host.ReplaceEntriesAsync(playlistId, PrivateFixture.Owner, new[] { kept }, Array.Empty<Guid>());
        Assert.Equal(new[] { kept, deleted1, deleted2 }.Select(g => g.ToString("N", System.Globalization.CultureInfo.InvariantCulture)), removed);
    }

    [Fact]
    public void PurgedPlaylistFolder_IsDeletable_OnlyWhenItIsAPlaylistsSubfolder_HoldingOnlyPlaylistXml()
    {
        // R3 (v0.3.0 container validation): the purge left "playlists/Odysee history/playlist.xml" on disk.
        var root = Path.Combine(Path.GetTempPath(), "ody-r3-" + Guid.NewGuid().ToString("N"));
        var playlists = Path.Combine(root, "playlists");
        var own = Path.Combine(playlists, "Odysee history1");
        var extra = Path.Combine(playlists, "Mixed");
        var nested = Path.Combine(playlists, "Nested");
        var outside = Path.Combine(root, "elsewhere");
        try
        {
            foreach (var dir in new[] { own, extra, Path.Combine(nested, "sub"), outside })
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllText(Path.Combine(own, "playlist.xml"), "<Item/>");
            File.WriteAllText(Path.Combine(extra, "playlist.xml"), "<Item/>");
            File.WriteAllText(Path.Combine(extra, "notes.txt"), "user file");
            File.WriteAllText(Path.Combine(outside, "playlist.xml"), "<Item/>");

            Assert.True(PrivateChannelMaintenanceHost.IsOwnPlaylistFolder(own, playlists));
            Assert.True(PrivateChannelMaintenanceHost.IsOwnPlaylistFolder(own + Path.DirectorySeparatorChar, playlists + Path.DirectorySeparatorChar));

            // v0.4.3 opaque folder: same rule (contents only), so legacy and opaque playlists are both cleaned up.
            var opaque = Path.Combine(playlists, "odysee-65f90b8b0771d5faedcf4d01737b46b6");
            Directory.CreateDirectory(opaque);
            File.WriteAllText(Path.Combine(opaque, "playlist.xml"), "<Item/>");
            Assert.True(PrivateChannelMaintenanceHost.IsOwnPlaylistFolder(opaque, playlists));
            Assert.False(OpaquePlaylist.IsLegacyPath(opaque));
            Assert.False(OpaquePlaylist.IsLegacyPath(opaque + Path.DirectorySeparatorChar));
            Assert.True(OpaquePlaylist.IsLegacyPath(own));
            Assert.False(OpaquePlaylist.IsLegacyPath(null));
            Assert.False(PrivateChannelMaintenanceHost.IsOwnPlaylistFolder(extra, playlists)); // another file inside
            Assert.False(PrivateChannelMaintenanceHost.IsOwnPlaylistFolder(nested, playlists)); // sub-folder inside
            Assert.False(PrivateChannelMaintenanceHost.IsOwnPlaylistFolder(outside, playlists)); // not in the playlists folder
            Assert.False(PrivateChannelMaintenanceHost.IsOwnPlaylistFolder(playlists, playlists)); // the playlists folder itself
            Assert.False(PrivateChannelMaintenanceHost.IsOwnPlaylistFolder(Path.Combine(own, "playlist.xml"), playlists)); // a file
            Assert.False(PrivateChannelMaintenanceHost.IsOwnPlaylistFolder(Path.Combine(playlists, "missing"), playlists));
            Assert.False(PrivateChannelMaintenanceHost.IsOwnPlaylistFolder(Path.Combine(playlists, "..", "elsewhere"), playlists));
            Assert.False(PrivateChannelMaintenanceHost.IsOwnPlaylistFolder(null, playlists));
            Assert.False(PrivateChannelMaintenanceHost.IsOwnPlaylistFolder(own, string.Empty));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("folder.jpg", true)]
    [InlineData("folder.png", true)]
    [InlineData("poster.webp", true)]
    [InlineData("POSTER.JPEG", true)]
    [InlineData("folder.gif", true)]
    [InlineData("folder.txt", false)]
    [InlineData("backdrop.jpg", false)]
    [InlineData("folder.jpg.exe", false)]
    [InlineData("notes.txt", false)]
    public void OwnPlaylistFolder_AlsoAcceptsThePlaylistsOwnImage_OnlyThat(string extraFile, bool deletable)
    {
        // v0.4.2: the channel thumbnail is saved in the playlist folder (ImageSaver, Legacy "folder.*" or Compatible
        // "poster.*"); it must not keep the folder (and its image) from being deleted with the playlist.
        var root = Path.Combine(Path.GetTempPath(), "ody-img-" + Guid.NewGuid().ToString("N"));
        var playlists = Path.Combine(root, "playlists");
        var own = Path.Combine(playlists, "Linux");
        try
        {
            Directory.CreateDirectory(own);
            File.WriteAllText(Path.Combine(own, "playlist.xml"), "<Item/>");
            File.WriteAllBytes(Path.Combine(own, extraFile), new byte[] { 1, 2, 3 });

            Assert.Equal(deletable, PrivateChannelMaintenanceHost.IsOwnPlaylistFolder(own, playlists));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void OwnPlaylistFolder_WithAnImageAndAnotherFile_IsNotDeletable()
    {
        var root = Path.Combine(Path.GetTempPath(), "ody-img-" + Guid.NewGuid().ToString("N"));
        var playlists = Path.Combine(root, "playlists");
        var own = Path.Combine(playlists, "Linux");
        try
        {
            Directory.CreateDirectory(Path.Combine(own, "metadata"));
            File.WriteAllText(Path.Combine(own, "playlist.xml"), "<Item/>");
            File.WriteAllBytes(Path.Combine(own, "folder.jpg"), new byte[] { 1 });

            Assert.False(PrivateChannelMaintenanceHost.IsOwnPlaylistFolder(own, playlists)); // a sub-folder
            Directory.Delete(Path.Combine(own, "metadata"));
            Assert.True(PrivateChannelMaintenanceHost.IsOwnPlaylistFolder(own, playlists));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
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
                Assert.Equal(2, _slots.Store.GetOrAssign(PrivateFixture.Other)); // slot 1: remaining rows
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
            => (playlistId == PlaylistId && Created.Count > 0) || IsLegacyPlaylist(playlistId) ? Entries.ToList() : null;

        public HashSet<Guid> Legacy { get; } = new();

        public List<Guid> DeletedPlaylists { get; } = new();

        public bool FailCreation { get; set; }

        public bool IsLegacyPlaylist(Guid playlistId) => Legacy.Contains(playlistId) && !DeletedPlaylists.Contains(playlistId);

        public bool DeletePlaylist(Guid playlistId)
        {
            DeletedPlaylists.Add(playlistId);
            return true;
        }

        public string? Name { get; set; }

        public List<string> Renames { get; } = new();

        public Task<Guid> CreatePlaylistAsync(int slot, Guid owner, IReadOnlyList<Guid> items, string name)
        {
            if (FailCreation)
            {
                throw new InvalidOperationException("identity key unavailable");
            }

            Name = name;
            Created.Add((owner, items.ToList()));
            Entries.Clear();
            Entries.AddRange(items);
            return Task.FromResult(PlaylistId);
        }

        public string? GetPlaylistName(Guid playlistId, Guid owner) => (playlistId == PlaylistId && Created.Count > 0) || IsLegacyPlaylist(playlistId) ? Name : null;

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

    private sealed class AlwaysAuthentic : Jellyfin.Plugin.Odysee.Security.IItemIdentityVerifier
    {
        public bool IsAuthentic(string? externalId, string? claimId) => true;

        public bool IsAuthentic(string? externalId, string? claimId, string scope) => true;

        public bool IsAuthenticChannelFolder(string? externalId, string? channelClaimId, string scope) => false;

        public bool IsAuthenticSlotFolder(string? externalId, string scope, string folderKey) => false;
    }

    /// <summary>Clock whose timers fire only when the test fires them, by due time.</summary>
    private sealed class ManualTimeProvider : TimeProvider
    {
        private readonly List<(TimeSpan Due, TimerCallback Callback, object? State)> _timers = new();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            lock (_timers)
            {
                _timers.Add((dueTime, callback, state));
            }

            return new NoTimer();
        }

        /// <summary>Waits until a timer with this due time is created (5 s at most), then fires it.</summary>
        public async Task FireAsync(TimeSpan due)
        {
            for (var i = 0; i < 500; i++)
            {
                (TimeSpan Due, TimerCallback Callback, object? State)? found = null;
                lock (_timers)
                {
                    var index = _timers.FindIndex(t => t.Due == due);
                    if (index >= 0)
                    {
                        found = _timers[index];
                        _timers.RemoveAt(index);
                    }
                }

                if (found is { } timer)
                {
                    timer.Callback(timer.State);
                    return;
                }

                await Task.Delay(10);
            }

            throw new TimeoutException("No timer due in " + due);
        }

        private sealed class NoTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
