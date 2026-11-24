using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Playback;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Search;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Playback;

/// <summary>ADR-002 §9 couche (d) : un Id d'un canal privé étranger reçoit la réponse d'un Id inconnu.</summary>
public sealed class PrivateChannelAccessFilterTests : IDisposable
{
    private static readonly Guid VideoId = Guid.NewGuid();
    private static readonly Guid FolderId = Guid.NewGuid();
    private static readonly Guid OtherVideoId = Guid.NewGuid();
    private readonly PrivateFixture _fixture;
    private readonly PrivateChannelAccessFilter _filter;

    public PrivateChannelAccessFilterTests()
    {
        var library = Proxy.Create<ILibraryManager>((_, _) => null);
        _fixture = new PrivateFixture(library);
        var video = new Video { Id = VideoId, ChannelId = _fixture.ChannelId };
        var folder = new Folder { Id = FolderId, ChannelId = _fixture.ChannelId };
        var other = new Video { Id = OtherVideoId, ChannelId = Guid.NewGuid() }; // autre plugin ou bibliothèque
        ((Proxy)(object)library).Handler = (method, args) => method.Name switch
        {
            "GetNewItemId" => ItemIdentity.ComputeNewItemId((string)args![0]!, ((Type)args[1]!).FullName!),
            "GetItemById" when args is { Length: 1 } && args[0] is Guid g => g == VideoId ? video : g == FolderId ? folder : g == OtherVideoId ? other : null,
            _ => null,
        };
        _filter = new PrivateChannelAccessFilter(_fixture.Lookup, NullLogger<PrivateChannelAccessFilter>.Instance);
    }

    public void Dispose() => _fixture.Slots.Dispose();

    [Fact]
    public void ForeignItemFolderAndChannelIds_AreReplaced_ForAnotherUserAndForApiKeys()
    {
        foreach (var user in new Guid?[] { PrivateFixture.Other, null })
        {
            var arguments = new Dictionary<string, object?>
            {
                ["itemId"] = VideoId,
                ["parentId"] = FolderId,
                ["channelId"] = _fixture.ChannelId,
                ["ids"] = new[] { OtherVideoId, VideoId },
                ["folderId"] = FolderId.ToString("N"),
                ["userId"] = VideoId, // jamais un Id d'élément : ignoré
            };

            Assert.Equal(5, _filter.Sanitize(arguments, user));
            Assert.NotEqual(VideoId, arguments["itemId"]);
            Assert.NotEqual(FolderId, arguments["parentId"]);
            Assert.NotEqual(_fixture.ChannelId, arguments["channelId"]);
            var ids = (Guid[])arguments["ids"]!;
            Assert.Equal(OtherVideoId, ids[0]);
            Assert.NotEqual(VideoId, ids[1]);
            Assert.NotEqual(Guid.Empty, ids[1]); // jamais un tableau vide (« pas de filtre »)
            Assert.NotEqual(FolderId.ToString("N"), arguments["folderId"]);
            Assert.Equal(VideoId, arguments["userId"]);
        }
    }

    [Fact]
    public void RequestBodiesAndLists_AreSanitizedToo()
    {
        var body = new FakeBody { ItemId = VideoId, Ids = new List<Guid> { VideoId, OtherVideoId }, UserId = VideoId, Name = VideoId.ToString("N") };
        var list = new List<Guid> { VideoId };
        var arguments = new Dictionary<string, object?> { ["request"] = body, ["ids"] = list };

        Assert.Equal(3, _filter.Sanitize(arguments, PrivateFixture.Other));
        Assert.NotEqual(VideoId, body.ItemId);
        Assert.NotEqual(VideoId, body.Ids[0]);
        Assert.Equal(OtherVideoId, body.Ids[1]);
        Assert.Equal(VideoId, body.UserId); // jamais un Id d'élément
        Assert.Equal(VideoId.ToString("N"), body.Name); // ni *Id ni *Ids
        Assert.NotEqual(VideoId, list[0]);
    }

    [Fact]
    public void Bodies_AreWalkedWhateverTheirArgumentName_AndEveryGuidPropertyIsInspected()
    {
        // « openLiveStreamDto » contient « livestream » : seul un Guid feuille nommé ainsi serait ignoré, jamais le corps.
        var live = new FakeBody { ItemId = VideoId };
        // Forme de Jellyfin.Api…SyncPlayDtos.PlayRequestDto (assemblage de l'hôte, hors paquets NuGet).
        var play = new PlayQueueBody { PlayingQueue = Array.AsReadOnly(new[] { VideoId, OtherVideoId }) };
        var progress = new MediaBrowser.Model.Session.PlaybackProgressInfo
        {
            Item = new BaseItemDto { Id = VideoId },
            NowPlayingQueue = new[] { new MediaBrowser.Model.Session.QueueItem { Id = VideoId } },
        };
        var texts = new NestedBody { Keys = new[] { VideoId.ToString("N"), "texte" } };
        var arguments = new Dictionary<string, object?>
        {
            ["openLiveStreamDto"] = live,
            ["playRequest"] = play,
            ["playbackProgressInfo"] = progress,
            ["body"] = texts,
            ["itemIds"] = new[] { VideoId.ToString("D") },
        };

        Assert.Equal(6, _filter.Sanitize(arguments, PrivateFixture.Other));
        Assert.NotEqual(VideoId, live.ItemId);
        Assert.NotEqual(VideoId, play.PlayingQueue[0]);
        Assert.Equal(OtherVideoId, play.PlayingQueue[1]);
        Assert.NotEqual(VideoId, progress.Item.Id);
        Assert.NotEqual(VideoId, progress.NowPlayingQueue[0].Id);
        Assert.NotEqual(VideoId.ToString("N"), texts.Keys[0]);
        Assert.Equal("texte", texts.Keys[1]);
        Assert.NotEqual(VideoId.ToString("D"), ((string[])arguments["itemIds"]!)[0]);
    }

    [Fact]
    public void Bodies_AreWalkedOnBoundedDepth_AndAdministrationSettingsAreNeverAltered()
    {
        var deep = new NestedBody { Child = new NestedBody { Child = new NestedBody { Child = new NestedBody { ItemId = VideoId } } } };
        var shallow = new NestedBody { Child = new NestedBody { Child = new NestedBody { ItemId = VideoId } } };
        var policy = new MediaBrowser.Model.Users.UserPolicy { EnabledChannels = new[] { _fixture.ChannelId } };
        var arguments = new Dictionary<string, object?> { ["deep"] = deep, ["shallow"] = shallow, ["newPolicy"] = policy };

        Assert.Equal(1, _filter.Sanitize(arguments, PrivateFixture.Other));
        Assert.Equal(VideoId, deep.Child!.Child!.Child!.ItemId); // au-delà de 3 niveaux : jamais parcouru
        Assert.NotEqual(VideoId, shallow.Child!.Child!.ItemId);
        Assert.Equal(_fixture.ChannelId, policy.EnabledChannels[0]);
    }

    [Fact]
    public void OwnerAndUnrelatedItems_AreUntouched()
    {
        var arguments = new Dictionary<string, object?>
        {
            ["itemId"] = VideoId,
            ["parentId"] = FolderId,
            ["channelId"] = _fixture.ChannelId,
            ["ids"] = new[] { VideoId },
        };
        Assert.Equal(0, _filter.Sanitize(arguments, PrivateFixture.Owner));
        Assert.Equal(VideoId, arguments["itemId"]);

        var unrelated = new Dictionary<string, object?> { ["itemId"] = OtherVideoId };
        Assert.Equal(0, _filter.Sanitize(unrelated, PrivateFixture.Other));
        Assert.Equal(OtherVideoId, unrelated["itemId"]);
    }

    [Fact]
    public async Task HistoryPlaylist_IsPrivateToItsOwner_EvenForApiKeys()
    {
        var playlist = Guid.NewGuid();
        _fixture.Slots.Store.SetPlaylist(0, playlist);

        var arguments = new Dictionary<string, object?> { ["playlistId"] = playlist };
        Assert.Equal(1, _filter.Sanitize(arguments, null));
        Assert.Equal(0, _filter.Sanitize(new Dictionary<string, object?> { ["playlistId"] = playlist }, PrivateFixture.Owner));

        var query = new QueryResult<BaseItemDto>(0, 1, new[] { new BaseItemDto { Id = playlist } });
        await RunResult(query, null);
        Assert.Empty(query.Items);
    }

    [Fact]
    public async Task Action_ForAnotherUser_RunsTheHostActionWithAnUnknownId()
    {
        var context = ActionContext("Items", PrivateFixture.Other, new Dictionary<string, object?> { ["itemId"] = VideoId });
        var called = false;
        await _filter.OnActionExecutionAsync(context, () =>
        {
            called = true;
            return Task.FromResult(new ActionExecutedContext(context, new List<IFilterMetadata>(), null!));
        });
        Assert.True(called); // l'action de l'hôte répond elle-même « Id inconnu »
        Assert.Null(context.Result);
        Assert.NotEqual(VideoId, context.ActionArguments["itemId"]);
    }

    [Fact]
    public async Task ImageRendering_IsExempt_ButNotImageInfosNorImageWrites()
    {
        async Task<object?> Run(string method, string template, bool anonymous)
        {
            var context = ActionContext("Image", PrivateFixture.Other, new Dictionary<string, object?> { ["itemId"] = VideoId });
            context.HttpContext.Request.Method = method;
            var descriptor = (ControllerActionDescriptor)context.ActionDescriptor;
            descriptor.AttributeRouteInfo = new Microsoft.AspNetCore.Mvc.Routing.AttributeRouteInfo { Template = template };
            descriptor.EndpointMetadata = anonymous ? new List<object> { new Microsoft.AspNetCore.Authorization.AllowAnonymousAttribute() } : new List<object>();
            await _filter.OnActionExecutionAsync(context, () => Task.FromResult(new ActionExecutedContext(context, new List<IFilterMetadata>(), null!)));
            return context.ActionArguments["itemId"];
        }

        Assert.Equal(VideoId, await Run("GET", "Items/{itemId}/Images/{imageType}", anonymous: true));
        Assert.Equal(VideoId, await Run("HEAD", "Items/{itemId}/Images/{imageType}/{imageIndex}", anonymous: true));
        Assert.Equal(VideoId, await Run("GET", "Items/{itemId}/Images/{imageType}", anonymous: false)); // sans [AllowAnonymous] explicite
        Assert.NotEqual(VideoId, await Run("GET", "Items/{itemId}/Images", anonymous: false)); // ImageInfo.Path
        Assert.NotEqual(VideoId, await Run("POST", "Items/{itemId}/Images/{imageType}", anonymous: false));
        Assert.NotEqual(VideoId, await Run("DELETE", "Items/{itemId}/Images/{imageType}", anonymous: false));
    }

    [Fact]
    public async Task Results_DropForeignItems_AndAdjustTheCount()
    {
        var own = new BaseItemDto { Id = VideoId, ChannelId = _fixture.ChannelId };
        var unrelated = new BaseItemDto { Id = OtherVideoId };
        var query = new QueryResult<BaseItemDto>(0, 10, new[] { own, unrelated });

        await RunResult(query, PrivateFixture.Other);
        Assert.Equal(new[] { unrelated }, query.Items);
        Assert.Equal(9, query.TotalRecordCount);

        var mine = new QueryResult<BaseItemDto>(0, 2, new[] { own, unrelated });
        await RunResult(mine, PrivateFixture.Owner);
        Assert.Equal(2, mine.Items.Count);

        var hints = new SearchHintResult(new[] { new SearchHint { Id = VideoId, ChannelId = _fixture.ChannelId }, new SearchHint { Id = OtherVideoId } }, 2);
        var result = await RunResult(hints, PrivateFixture.Other);
        var filtered = Assert.IsType<SearchHintResult>(((ObjectResult)result.Result).Value);
        Assert.Single(filtered.SearchHints);
        Assert.Equal(1, filtered.TotalRecordCount);

        var single = await RunResult(own, null);
        Assert.IsType<NotFoundResult>(single.Result);
    }

    [Fact]
    public async Task Sessions_HideForeignNowPlayingAndViewingItems_AndFilterTheQueue()
    {
        var hostState = new MediaBrowser.Model.Session.PlayerStateInfo { MediaSourceId = VideoId.ToString("N"), PositionTicks = 42 };
        MediaBrowser.Model.Dto.SessionInfoDto Session() => new()
        {
            NowPlayingItem = new BaseItemDto { Id = VideoId, ChannelId = _fixture.ChannelId, Name = "Titre privé" },
            NowViewingItem = new BaseItemDto { Id = FolderId, ChannelId = _fixture.ChannelId },
            PlaylistItemId = "playlistItem0",
            PlayState = hostState,
            NowPlayingQueue = new[] { new MediaBrowser.Model.Session.QueueItem { Id = VideoId }, new MediaBrowser.Model.Session.QueueItem { Id = OtherVideoId } },
        };

        foreach (var user in new Guid?[] { PrivateFixture.Other, null })
        {
            var session = Session();
            await RunResult(new List<MediaBrowser.Model.Dto.SessionInfoDto> { session }, user);
            Assert.Null(session.NowPlayingItem);
            Assert.Null(session.NowViewingItem);
            Assert.Null(session.PlaylistItemId);
            Assert.Null(session.PlayState!.MediaSourceId);
            Assert.NotSame(hostState, session.PlayState); // jamais l'état de la session vivante de l'hôte
            Assert.Equal(VideoId.ToString("N"), hostState.MediaSourceId);
            Assert.Equal(OtherVideoId, Assert.Single(session.NowPlayingQueue!).Id);
        }

        var own = Session();
        await RunResult(new[] { own }, PrivateFixture.Owner);
        Assert.NotNull(own.NowPlayingItem);
        Assert.NotNull(own.NowViewingItem);
        Assert.Equal(2, own.NowPlayingQueue!.Count);
    }

    private static ActionExecutingContext ActionContext(string controller, Guid? user, Dictionary<string, object?> arguments)
    {
        var http = new DefaultHttpContext();
        if (user is { } id)
        {
            http.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(OdyseeConstants.UserIdClaimType, id.ToString("N")) }, "Test"));
        }

        var descriptor = new ControllerActionDescriptor { ControllerName = controller, ActionName = "Get" };
        return new ActionExecutingContext(new ActionContext(http, new RouteData(), descriptor), new List<IFilterMetadata>(), arguments, controller: null!);
    }

    private async Task<ResultExecutingContext> RunResult(object value, Guid? user)
    {
        var http = new DefaultHttpContext();
        if (user is { } id)
        {
            http.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(OdyseeConstants.UserIdClaimType, id.ToString("N")) }, "Test"));
        }

        var context = new ResultExecutingContext(
            new ActionContext(http, new RouteData(), new ControllerActionDescriptor { ControllerName = "Items", ActionName = "Get" }),
            new List<IFilterMetadata>(),
            new ObjectResult(value),
            controller: null!);
        await _filter.OnResultExecutionAsync(context, () => Task.FromResult(new ResultExecutedContext(context, new List<IFilterMetadata>(), context.Result, null!)));
        return context;
    }

    /// <summary>File de lecture en lecture seule (forme de <c>PlayRequestDto.PlayingQueue</c>).</summary>
    internal sealed class PlayQueueBody
    {
        public IReadOnlyList<Guid> PlayingQueue { get; set; } = Array.Empty<Guid>();
    }

    /// <summary>Corps imbriqué (espace de noms Jellyfin.*).</summary>
    internal sealed class NestedBody
    {
        public Guid ItemId { get; set; }

        public string[] Keys { get; set; } = Array.Empty<string>();

        public NestedBody? Child { get; set; }
    }

    /// <summary>Corps de requête de l'hôte (espace de noms Jellyfin.*).</summary>
    internal sealed class FakeBody
    {
        public Guid ItemId { get; set; }

        public IReadOnlyList<Guid> Ids { get; set; } = Array.Empty<Guid>();

        public Guid UserId { get; set; }

        public string? Name { get; set; }
    }
}
