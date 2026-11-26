using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Catalog;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Tests.Playback;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Catalog;

/// <summary>Security review v0.2, M1 and F2: a slot is never reused with the rows or registries of another.</summary>
public sealed class SlotReuseTests : IDisposable
{
    private static readonly Guid Alice = PrivateFixture.Owner;
    private static readonly Guid Bob = PrivateFixture.Other;
    private readonly TestSlots _slots = new(capacity: 2);

    public void Dispose()
    {
        if (File.Exists(_slots.Directory))
        {
            File.Delete(_slots.Directory);
        }

        _slots.Dispose();
    }

    [Fact]
    public void SaveFailure_CancelsTheAssignment_SoNoScopeIsReusedForAnotherUser()
    {
        // Plugin folder replaced by a file: the write fails, even for root (inverted probe).
        Directory.Delete(_slots.Directory, true);
        File.WriteAllText(_slots.Directory, "x");

        Assert.Null(_slots.Store.GetOrAssign(Alice));
        Assert.Null(_slots.Store.FindSlot(Alice));
        Assert.Equal(SlotState.Free, _slots.Store.Snapshot()[0].State);
        Assert.Equal(0, _slots.Store.Generation(0));
        Assert.Null(_slots.Store.Scope(0));

        File.Delete(_slots.Directory);
        Assert.Equal(0, _slots.Store.GetOrAssign(Alice));
        var aliceScope = _slots.Store.Scope(0);
        Assert.NotEqual(ItemIdentity.SlotScope(0, 1), aliceScope); // never a predictable "generation 1"
    }

    [Fact]
    public void EveryAssignment_DrawsANewRandomGeneration_AndKeepsTheHistoryForTheCensus()
    {
        Assert.Equal(0, _slots.Store.GetOrAssign(Alice));
        var first = _slots.Store.Generation(0);
        _slots.Store.Release(Alice);
        _slots.Store.CompletePurge(0);
        Assert.Equal(0, _slots.Store.GetOrAssign(Bob));
        var second = _slots.Store.Generation(0);

        Assert.NotEqual(first, second);
        Assert.NotEqual(first + 1, second);
        Assert.Equal(new[] { second, first }, _slots.Store.KnownGenerations(0));
        Assert.Equal(new[] { second, first }, _slots.Open().KnownGenerations(0)); // persisted
    }

    [Fact]
    public void FreeSlotWithLeftoverRows_GoesBackToPurging_InsteadOfBeingAssigned()
    {
        _slots.Store.LeftoverProbe = slot => slot == 0;
        Assert.Equal(1, _slots.Store.GetOrAssign(Alice));
        Assert.Equal(SlotState.Purging, _slots.Store.Snapshot()[0].State);

        _slots.Store.LeftoverProbe = _ => throw new InvalidOperationException("database not ready");
        Assert.Null(_slots.Store.GetOrAssign(Bob)); // fail closed, no state change
        Assert.Equal(SlotState.Purging, _slots.Store.Snapshot()[0].State);
        Assert.Null(_slots.Store.FindSlot(Bob));
    }

    [Fact]
    public async Task Registries_AreBoundToTheSlotScope_AndNeverInheritedByTheNextOccupant()
    {
        string? scope = "s00gA";
        using var retention = new RetentionRegistries(_slots.Directory, NullLogger<RetentionRegistry>.Instance, _ => scope);
        using var channels = new ChannelRegistries(_slots.Directory, NullLogger<ChannelRegistry>.Instance, _ => scope);
        retention.For(0).Touch(Claims.FreeId, Claims.Now);
        channels.For(0).Touch(new string('c', 40), "Alice's channel", Claims.Now);
        await retention.For(0).FlushAsync(default);
        await channels.For(0).FlushAsync(default);

        // Restored files or missed purge: a new occupant (other scope) does not inherit them.
        scope = "s00gB";
        using (var reopenedRetention = new RetentionRegistries(_slots.Directory, NullLogger<RetentionRegistry>.Instance, _ => scope))
        using (var reopenedChannels = new ChannelRegistries(_slots.Directory, NullLogger<ChannelRegistry>.Instance, _ => scope))
        {
            Assert.Empty(reopenedRetention.For(0).Claims);
            Assert.Equal(0, reopenedChannels.For(0).Count);
        }

        // In-memory instance reused: same rule.
        Assert.Empty(retention.For(0).Claims);
        Assert.Equal(0, channels.For(0).Count);

        // File without a scope (predating the review): never adopted.
        File.WriteAllText(Path.Combine(_slots.Directory, "retention-s01.json"), "{\"Generation\":3,\"Claims\":{\"" + Claims.FreeId + "\":1}}");
        Assert.Empty(retention.For(1).Claims);
    }

    [Fact]
    public async Task FlushAfterPurge_NeverRecreatesTheFile()
    {
        string? scope = "s00gA";
        using var channels = new ChannelRegistries(_slots.Directory, NullLogger<ChannelRegistry>.Instance, _ => scope);
        using var retention = new RetentionRegistries(_slots.Directory, NullLogger<RetentionRegistry>.Instance, _ => scope);
        var registry = channels.For(0);
        var kept = retention.For(0);
        var path = Path.Combine(_slots.Directory, ChannelRegistries.FileNameOf(0));
        var keptPath = Path.Combine(_slots.Directory, "retention-s00.json");

        scope = null; // slot released
        Assert.True(await channels.DeleteAsync(0, default));
        Assert.True(await retention.DeleteAsync(0, default));
        registry.Touch(new string('d', 40), "In-flight request", Claims.Now); // flush in Task.Run of an in-flight request
        kept.Touch(Claims.FreeId, Claims.Now);
        await registry.FlushAsync(default);
        await kept.FlushAsync(default);

        Assert.False(File.Exists(path));
        Assert.False(File.Exists(keptPath));
    }

    [Fact]
    public void ItemOfAPreviousScope_IsForeignEvenForTheCurrentOwner()
    {
        var current = Guid.NewGuid();
        var stale = Guid.NewGuid();
        var folder = Guid.NewGuid();
        var items = new Dictionary<Guid, BaseItem>();
        var library = Proxy.Create<ILibraryManager>((method, args) => method.Name switch
        {
            "GetNewItemId" => ItemIdentity.ComputeNewItemId((string)args![0]!, ((Type)args[1]!).FullName!),
            "GetItemById" when args is { Length: 1 } && args[0] is Guid g => items.GetValueOrDefault(g),
            _ => null,
        });
        _slots.Store.GetOrAssign(Alice);
        var directory = _slots.DirectoryOver(library);
        var lookup = new OdyseeItemLookup(library, directory, new TestVerifier());
        var channelId = ItemIdentity.ComputeChannelId(_slots.Store.ProviderName(0));
        var scope = _slots.Store.Scope(0)!;
        var key = TestKeys.Sequential();
        items[current] = new Video { Id = current, ChannelId = channelId, ExternalId = ItemIdentity.ComputeSlotItemExternalId(key, scope, Claims.FreeId), ProviderIds = new(StringComparer.OrdinalIgnoreCase) { [ItemIdentity.ProviderKey] = Claims.FreeId } };
        items[stale] = new Video { Id = stale, ChannelId = channelId, ExternalId = ItemIdentity.ComputeSlotItemExternalId(key, ItemIdentity.SlotScope(0, 1), Claims.FreeId), ProviderIds = new(StringComparer.OrdinalIgnoreCase) { [ItemIdentity.ProviderKey] = Claims.FreeId } };
        items[folder] = new Folder { Id = folder, ChannelId = channelId, ExternalId = ItemIdentity.ComputeSlotFolderExternalId(key, scope, OdyseeChannel.FolderKey(PrivateFolder.Trending)) };

        Assert.False(lookup.IsForeignId(current, Alice));
        Assert.False(lookup.IsForeignId(folder, Alice));
        Assert.True(lookup.IsForeignId(stale, Alice));
        Assert.True(lookup.IsForeignDto(stale, channelId, Alice));
        Assert.False(lookup.IsForeignDto(current, channelId, Alice));
        Assert.True(lookup.IsForeignId(current, Bob));
    }

    /// <summary>
    /// Regression D1 (v0.2 validation in a container): Jellyfin gives the channel entity a <c>ChannelId</c> equal to its
    /// own Id; it must not be verified as a fixed folder, otherwise its owner no longer sees it.
    /// </summary>
    [Fact]
    public void TheChannelEntityItself_IsVisibleToItsOwnerAndForeignToOthers()
    {
        var items = new Dictionary<Guid, BaseItem>();
        var library = Proxy.Create<ILibraryManager>((method, args) => method.Name switch
        {
            "GetNewItemId" => ItemIdentity.ComputeNewItemId((string)args![0]!, ((Type)args[1]!).FullName!),
            "GetItemById" when args is { Length: 1 } && args[0] is Guid g => items.GetValueOrDefault(g),
            _ => null,
        });
        _slots.Store.GetOrAssign(Alice);
        var directory = _slots.DirectoryOver(library);
        var lookup = new OdyseeItemLookup(library, directory, new TestVerifier());
        var channelId = ItemIdentity.ComputeChannelId(_slots.Store.ProviderName(0));
        items[channelId] = new MediaBrowser.Controller.Channels.Channel { Id = channelId, ChannelId = channelId };

        Assert.False(lookup.IsForeignId(channelId, Alice));
        Assert.False(lookup.IsForeignDto(channelId, channelId, Alice));
        Assert.False(lookup.IsForeign(items[channelId], Alice));
        Assert.True(lookup.IsForeignId(channelId, Bob));
        Assert.True(lookup.IsForeignDto(channelId, channelId, Bob));
    }
}
