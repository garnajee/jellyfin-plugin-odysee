using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Catalog;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Catalog;

/// <summary>
/// v0.4.1: channel playlists of the channel-only searches (private, created empty, filled on the first opening by the
/// owner, deleted after 1 h, after a restart, or when the slot changes owner; never a playlist the user changed).
/// </summary>
public sealed class ChannelPlaylistsTests : IDisposable
{
    private static readonly Guid Alice = PrivateFixture.Owner;
    private static readonly Guid Bob = PrivateFixture.Other;
    private readonly TestSlots _slots = new(capacity: 2);
    private readonly FixedTimeProvider _time = new(Claims.Now);
    private readonly FakePlaylistHost _host = new();
    private readonly string _path;

    public ChannelPlaylistsTests()
    {
        _slots.Store.GetOrAssign(Alice);
        _slots.Store.GetOrAssign(Bob);
        _path = Path.Combine(_slots.Directory, "channel-playlists.json");
    }

    public void Dispose() => _slots.Dispose();

    private ChannelPlaylists Open() => new(_slots.Store, new Lazy<IChannelPlaylistHost>(() => _host), _path, NullLogger<ChannelPlaylists>.Instance, _time);

    private static ChannelPlaylistRequest Channel(char c) => new(new string(c, 40), "Channel " + c, "folder-" + c);

    [Fact]
    public async Task Ensure_CreatesOneEmptyPrivatePlaylistPerChannel_InOrder_AndReusesThem()
    {
        using var playlists = Open();
        var slot = _slots.Store.FindSlot(Alice)!.Value;

        var ids = await playlists.EnsureAsync(slot, Alice, "found", new[] { Channel('a'), Channel('b') }, CancellationToken.None);

        Assert.Equal(2, ids.Count);
        Assert.Equal(new[] { (Alice, "Channel a"), (Alice, "Channel b") }, _host.Created.Select(c => (c.Owner, c.Name)));
        Assert.Equal(ids, _host.Created.Select(c => c.Id));
        Assert.All(ids, id => Assert.Equal(slot, _slots.Store.SlotOfPlaylist(id)));   // isolation: an item of the slot
        Assert.Empty(_host.Listed);                                                     // no Odysee call at search time
        Assert.True(playlists.NeedsFill(ids[0]));
        Assert.Equal("folder-b", playlists.Find(ids[1])!.FolderExternalId);
        Assert.Equal(ids[0], playlists.FindByFolder(slot, "folder-a")!.PlaylistId);

        var again = await playlists.EnsureAsync(slot, Alice, "found", new[] { Channel('b'), Channel('a') }, CancellationToken.None);
        Assert.Equal(new[] { ids[1], ids[0] }, again);
        Assert.Equal(2, _host.Created.Count);
    }

    [Fact]
    public async Task Ensure_RefusesAUserWhoDoesNotOwnTheSlot()
    {
        using var playlists = Open();
        var aliceSlot = _slots.Store.FindSlot(Alice)!.Value;

        Assert.Empty(await playlists.EnsureAsync(aliceSlot, Bob, "found", new[] { Channel('a') }, CancellationToken.None));
        Assert.Empty(_host.Created);
    }

    [Fact]
    public async Task Ensure_AFailingChannel_IsLeftOut_NeverTheWholeList()
    {
        using var playlists = Open();
        var slot = _slots.Store.FindSlot(Alice)!.Value;
        _host.FailFor = "Channel b";

        var ids = await playlists.EnsureAsync(slot, Alice, "found", new[] { Channel('a'), Channel('b'), Channel('c') }, CancellationToken.None);

        Assert.Equal(new[] { "Channel a", "Channel c" }, _host.Created.Select(c => c.Name));
        Assert.Equal(_host.Created.Select(c => c.Id), ids);
    }

    [Fact]
    public async Task Fill_OnlyForTheOwner_Once_WithTheChannelVideos()
    {
        using var playlists = Open();
        var slot = _slots.Store.FindSlot(Alice)!.Value;
        var id = (await playlists.EnsureAsync(slot, Alice, "found", new[] { Channel('a') }, CancellationToken.None))[0];
        var videos = new[] { Guid.NewGuid(), Guid.NewGuid() };
        _host.Videos = videos;

        Assert.False(await playlists.FillAsync(id, Bob, CancellationToken.None));
        Assert.Empty(_host.Listed);

        Assert.True(await playlists.FillAsync(id, Alice, CancellationToken.None));
        Assert.Equal(new[] { (slot, "found", "folder-a") }, _host.Listed);
        Assert.Equal(new[] { (id, Alice, slot, (IReadOnlyList<Guid>)videos) }, _host.Added);
        Assert.False(playlists.NeedsFill(id));

        Assert.False(await playlists.FillAsync(id, Alice, CancellationToken.None));   // once
        Assert.Single(_host.Listed);
    }

    [Fact]
    public async Task Sweep_DeletesExpiredAndForeignPlaylists_ButNeverOneTheUserChanged()
    {
        using var playlists = Open();
        var slot = _slots.Store.FindSlot(Alice)!.Value;
        var ids = await playlists.EnsureAsync(slot, Alice, "found", new[] { Channel('a'), Channel('b') }, CancellationToken.None);

        Assert.Equal(0, await playlists.SweepAsync(CancellationToken.None));
        _time.Now += TimeSpan.FromMinutes(59);
        playlists.Touch(ids[0]);
        _time.Now += TimeSpan.FromMinutes(2);
        Assert.Equal(1, await playlists.SweepAsync(CancellationToken.None));   // b expired, a opened 2 min ago
        Assert.Equal(new[] { ids[1] }, _host.Deleted);
        Assert.Null(_slots.Store.SlotOfPlaylist(ids[1]));

        _host.States[ids[0]] = ChannelPlaylistState.Changed;
        _time.Now += TimeSpan.FromHours(2);
        Assert.Equal(1, await playlists.SweepAsync(CancellationToken.None));
        Assert.Equal(new[] { ids[1] }, _host.Deleted);                         // handed over to the user, not deleted
        Assert.Equal(0, playlists.Count);
    }

    [Fact]
    public async Task Sweep_AfterARestart_DeletesOnlyThePlaylistsOfThePreviousRun()
    {
        var slot = _slots.Store.FindSlot(Alice)!.Value;
        Guid old;
        using (var before = Open())
        {
            old = (await before.EnsureAsync(slot, Alice, "found", new[] { Channel('a') }, CancellationToken.None))[0];
        }

        using var after = Open();
        Assert.Equal(slot, after.Find(old)!.Slot);
        Assert.Equal(slot, _slots.Store.SlotOfPlaylist(old));                  // still isolated until deleted
        var fresh = (await after.EnsureAsync(slot, Alice, "found", new[] { Channel('a') }, CancellationToken.None))[0];
        Assert.NotEqual(old, fresh);                                          // never reused
        Assert.Contains(old, _host.Deleted);

        var newer = (await after.EnsureAsync(slot, Alice, "found", new[] { Channel('c') }, CancellationToken.None))[0];
        Assert.Equal(0, await after.SweepAsync(CancellationToken.None));
        Assert.NotNull(after.Find(fresh));
        Assert.NotNull(after.Find(newer));
    }

    [Fact]
    public async Task Sweep_DeletesThePlaylistsOfASlotThatChangedOwner()
    {
        using var playlists = Open();
        var slot = _slots.Store.FindSlot(Alice)!.Value;
        var id = (await playlists.EnsureAsync(slot, Alice, "found", new[] { Channel('a') }, CancellationToken.None))[0];
        _slots.Store.Release(Alice);

        Assert.Equal(1, await playlists.SweepAsync(CancellationToken.None));
        Assert.Equal(new[] { id }, _host.Deleted);
    }

    [Fact]
    public async Task Ensure_KeepsAtMostMaxPerSlot_DeletingTheLeastRecentlyUsed()
    {
        using var playlists = Open();
        var slot = _slots.Store.FindSlot(Alice)!.Value;
        var first = await playlists.EnsureAsync(slot, Alice, "found", Enumerable.Range(0, ChannelPlaylists.MaxPerSlot).Select(i => new ChannelPlaylistRequest(new string('a', 39) + (char)('a' + (i % 26)), "c" + i, "f" + i)).ToList(), CancellationToken.None);
        _time.Now += TimeSpan.FromMinutes(1);

        await playlists.EnsureAsync(slot, Alice, "found", new[] { Channel('z') }, CancellationToken.None);

        Assert.Equal(ChannelPlaylists.MaxPerSlot, playlists.Count);
        Assert.Single(_host.Deleted);
    }

    [Fact]
    public async Task Ensure_GivesEveryPlaylistItsChannelThumbnail_BeforeAnswering()
    {
        var images = new FakeImages();
        using var playlists = new ChannelPlaylists(_slots.Store, new Lazy<IChannelPlaylistHost>(() => _host), _path, NullLogger<ChannelPlaylists>.Instance, _time, new Lazy<IChannelPlaylistImages?>(() => images));
        var slot = _slots.Store.FindSlot(Alice)!.Value;

        var ids = await playlists.EnsureAsync(slot, Alice, "found", new[] { Channel('a'), Channel('b') }, CancellationToken.None);

        Assert.Equal(new[] { (ids[0], new string('a', 40)), (ids[1], new string('b', 40)) }, images.Calls.OrderBy(c => c.ClaimId));
        Assert.Empty(_host.Listed); // still no Odysee call at search time

        // A reused playlist is offered again (the host skips one that already has an image).
        await playlists.EnsureAsync(slot, Alice, "found", new[] { Channel('a') }, CancellationToken.None);
        Assert.Equal(3, images.Calls.Count);
        Assert.DoesNotContain("http", File.ReadAllText(_path), StringComparison.OrdinalIgnoreCase); // no URL persisted
    }

    [Fact]
    public async Task Ensure_AFailingOrSlowThumbnail_NeverCostsThePlaylist()
    {
        var images = new FakeImages { FailFor = new string('a', 40), HangFor = new string('b', 40) };
        using var playlists = new ChannelPlaylists(_slots.Store, new Lazy<IChannelPlaylistHost>(() => _host), _path, NullLogger<ChannelPlaylists>.Instance, _time, new Lazy<IChannelPlaylistImages?>(() => images))
        {
            ImageTimeout = TimeSpan.FromMilliseconds(200),
        };
        var slot = _slots.Store.FindSlot(Alice)!.Value;

        var ids = await playlists.EnsureAsync(slot, Alice, "found", new[] { Channel('a'), Channel('b'), Channel('c') }, CancellationToken.None);

        Assert.Equal(3, ids.Count);
        Assert.True(images.HungCancelled);
        Assert.Contains(images.Calls, c => c.ClaimId == new string('c', 40));
    }

    [Fact]
    public async Task Ensure_WithoutAnImageService_StillCreatesThePlaylists()
    {
        using var playlists = Open();
        var slot = _slots.Store.FindSlot(Alice)!.Value;

        Assert.Single(await playlists.EnsureAsync(slot, Alice, "found", new[] { Channel('a') }, CancellationToken.None));
    }

    private sealed class FakeImages : IChannelPlaylistImages
    {
        public System.Collections.Concurrent.ConcurrentQueue<(Guid PlaylistId, string ClaimId)> Queue { get; } = new();

        public List<(Guid PlaylistId, string ClaimId)> Calls => Queue.ToList();

        public string? FailFor { get; init; }

        public string? HangFor { get; init; }

        public bool HungCancelled { get; private set; }

        public async Task<bool> EnsureImageAsync(Guid playlistId, string claimId, CancellationToken cancellationToken)
        {
            Queue.Enqueue((playlistId, claimId));
            if (claimId == FailFor)
            {
                throw new IOException("disk full");
            }

            if (claimId == HangFor)
            {
                try
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    HungCancelled = true;
                    throw;
                }
            }

            return true;
        }
    }

    private sealed class FakePlaylistHost : IChannelPlaylistHost
    {
        public List<(Guid Id, Guid Owner, string Name)> Created { get; } = new();

        public List<Guid> Deleted { get; } = new();

        public List<(int Slot, string Found, string Folder)> Listed { get; } = new();

        public List<(Guid Id, Guid Owner, int Slot, IReadOnlyList<Guid> Items)> Added { get; } = new();

        public Dictionary<Guid, ChannelPlaylistState> States { get; } = new();

        public IReadOnlyList<Guid> Videos { get; set; } = Array.Empty<Guid>();

        public string? FailFor { get; set; }

        public Task<Guid> CreateAsync(Guid owner, int slot, string claimId, string name)
        {
            if (name == FailFor)
            {
                throw new InvalidOperationException("playlist folder not writable");
            }

            var id = Guid.NewGuid();
            Created.Add((id, owner, name));
            return Task.FromResult(id);
        }

        public ChannelPlaylistState GetState(Guid playlistId, Guid owner, int slot)
            => Deleted.Contains(playlistId) ? ChannelPlaylistState.Missing : States.GetValueOrDefault(playlistId, ChannelPlaylistState.Owned);

        public bool Delete(Guid playlistId)
        {
            Deleted.Add(playlistId);
            return true;
        }

        public Task<IReadOnlyList<Guid>> ListChannelVideosAsync(int slot, string foundFolderExternalId, string folderExternalId, CancellationToken cancellationToken)
        {
            Listed.Add((slot, foundFolderExternalId, folderExternalId));
            return Task.FromResult(Videos);
        }

        public Task AddAsync(Guid playlistId, Guid owner, int slot, IReadOnlyList<Guid> items)
        {
            Added.Add((playlistId, owner, slot, items));
            return Task.CompletedTask;
        }
    }
}
