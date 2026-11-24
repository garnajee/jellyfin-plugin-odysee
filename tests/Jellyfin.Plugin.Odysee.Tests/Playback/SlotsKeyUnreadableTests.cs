using System;
using System.Collections.Generic;
using Jellyfin.Plugin.Odysee.Catalog;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Playback;
using Jellyfin.Plugin.Odysee.Security;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Playback;

/// <summary>Revue sécurité v0.2, E1 : clé <c>slots</c> illisible, l'isolation échoue FERMÉE (sonde inversée).</summary>
public sealed class SlotsKeyUnreadableTests : IDisposable
{
    private static readonly Guid VideoId = Guid.NewGuid();
    private readonly TestSlots _slots = new();

    public void Dispose() => _slots.Dispose();

    [Fact]
    public void SlotsKeyUnreadable_FilterFailsClosed_ForEveryone()
    {
        _slots.Store.GetOrAssign(PrivateFixture.Owner);
        var channelId = ItemIdentity.ComputeChannelId(_slots.Store.ProviderName(0)); // noms enregistrés dans slots.json

        _slots.Keys.NextStatus = KeyLoadStatus.Corrupt;
        var reopened = _slots.Open();
        Assert.False(reopened.IsAvailable);
        Assert.True(reopened.HasStoredProviderNames);

        var video = new Video { Id = VideoId, ChannelId = channelId };
        var library = Proxy.Create<ILibraryManager>((method, args) => method.Name switch
        {
            "GetNewItemId" => ItemIdentity.ComputeNewItemId((string)args![0]!, ((Type)args[1]!).FullName!),
            "GetItemById" when args is { Length: 1 } && args[0] is Guid g && g == VideoId => video,
            _ => null,
        });
        var directory = new PrivateChannelDirectory(reopened, library);
        var lookup = new OdyseeItemLookup(library, directory);
        var filter = new PrivateChannelAccessFilter(lookup, NullLogger<PrivateChannelAccessFilter>.Instance);

        Assert.Contains(channelId, directory.ChannelIds);
        foreach (var user in new Guid?[] { PrivateFixture.Owner, PrivateFixture.Other, null })
        {
            var arguments = new Dictionary<string, object?> { ["itemId"] = VideoId, ["channelId"] = channelId };
            Assert.Equal(2, filter.Sanitize(arguments, user));
            Assert.True(lookup.IsForeignDto(VideoId, channelId, user));
        }

        // Toujours reconnu comme élément Odysee : la garde de lecture refuse au lieu de laisser passer.
        Assert.NotNull(lookup.GetOdyseeItem(VideoId));
        Assert.Null(reopened.Scope(0));
    }
}
