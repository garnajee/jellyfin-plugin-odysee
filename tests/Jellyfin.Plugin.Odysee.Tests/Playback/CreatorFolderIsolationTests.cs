using System;
using System.Collections.Generic;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Playback;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Playback;

/// <summary>
/// v0.2.0 étape B : les nouveaux Id (dossier d'une chaîne, « Chaînes trouvées ») d'un canal privé sont couverts par
/// <see cref="PrivateChannelAccessFilter"/> exactement comme les vidéos et les dossiers fixes.
/// </summary>
public sealed class CreatorFolderIsolationTests : IDisposable
{
    private static readonly Guid CreatorId = Guid.NewGuid();
    private static readonly Guid FoundId = Guid.NewGuid();
    private readonly PrivateFixture _fixture;
    private readonly PrivateChannelAccessFilter _filter;

    public CreatorFolderIsolationTests()
    {
        var library = Proxy.Create<ILibraryManager>((_, _) => null);
        _fixture = new PrivateFixture(library);
        var channelClaim = new string('c', 40);
        var creator = new Folder
        {
            Id = CreatorId,
            ChannelId = _fixture.ChannelId,
            ExternalId = ItemIdentity.ComputeSlotFolderExternalId(TestKeys.Sequential(), _fixture.Scope, ItemIdentity.CreatorFolderKey(channelClaim)),
            ProviderIds = new Dictionary<string, string> { [OdyseeConstants.ChannelProviderKey] = channelClaim },
        };
        var found = new Folder { Id = FoundId, ChannelId = _fixture.ChannelId, ExternalId = ItemIdentity.ComputeSlotFolderExternalId(TestKeys.Sequential(), _fixture.Scope, ItemIdentity.FoundChannelsFolderKey) };
        ((Proxy)(object)library).Handler = (method, args) => method.Name switch
        {
            "GetNewItemId" => ItemIdentity.ComputeNewItemId((string)args![0]!, ((Type)args[1]!).FullName!),
            "GetItemById" when args is { Length: 1 } && args[0] is Guid g => g == CreatorId ? creator : g == FoundId ? found : null,
            _ => null,
        };
        _filter = new PrivateChannelAccessFilter(_fixture.Lookup, NullLogger<PrivateChannelAccessFilter>.Instance);
    }

    public void Dispose() => _fixture.Slots.Dispose();

    [Fact]
    public void CreatorAndFoundFolderIds_OfAnotherUser_AreReplaced_TheOwnersAreKept()
    {
        foreach (var user in new Guid?[] { PrivateFixture.Other, null })
        {
            var arguments = new Dictionary<string, object?> { ["itemId"] = CreatorId, ["parentId"] = FoundId, ["ids"] = new[] { CreatorId } };
            Assert.Equal(3, _filter.Sanitize(arguments, user)); // favori (POST /UserFavoriteItems/{itemId}) compris
            Assert.NotEqual(CreatorId, arguments["itemId"]);
            Assert.NotEqual(FoundId, arguments["parentId"]);
        }

        var own = new Dictionary<string, object?> { ["itemId"] = CreatorId, ["parentId"] = FoundId };
        Assert.Equal(0, _filter.Sanitize(own, PrivateFixture.Owner));
        Assert.Equal(CreatorId, own["itemId"]);
    }

    [Fact]
    public void CreatorFolderDtos_AreForeignForAnotherUser()
    {
        var dto = new BaseItemDto { Id = CreatorId, ChannelId = _fixture.ChannelId };
        Assert.True(_fixture.Lookup.IsForeignDto(dto.Id, dto.ChannelId, PrivateFixture.Other));
        Assert.True(_fixture.Lookup.IsForeignDto(dto.Id, dto.ChannelId, null));
        Assert.False(_fixture.Lookup.IsForeignDto(dto.Id, dto.ChannelId, PrivateFixture.Owner));
    }
}
