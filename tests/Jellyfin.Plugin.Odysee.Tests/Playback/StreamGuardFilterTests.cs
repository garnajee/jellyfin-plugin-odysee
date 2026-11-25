using System;
using System.Collections.Generic;
using System.Reflection;
using System.Security.Claims;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Playback;
using Jellyfin.Plugin.Odysee.Security;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Playback;

/// <summary>
/// <c>StreamGuardFilter</c> (ADR-003 §3a, §6 ; V4, V5 ter, V6) : refus anonyme ou par clé API identique à un Id
/// inconnu, liste de refus, aucune action hors liste ne reçoit de ticket.
/// </summary>
public class StreamGuardFilterTests
{
    private static readonly Guid _itemId = Guid.Parse("f616ce4b-60d8-8763-9b5d-a5cc1338cef7");

    [Theory]
    [InlineData("Videos", "GetVideoStream", GuardedActionKind.Stream)]
    [InlineData("Videos", "HeadVideoStream", GuardedActionKind.Stream)]
    [InlineData("Videos", "GetVideoStreamByContainer", GuardedActionKind.Stream)]
    [InlineData("Videos", "HeadVideoStreamByContainer", GuardedActionKind.Stream)]
    [InlineData("DynamicHls", "GetMasterHlsVideoPlaylist", GuardedActionKind.Denied)]
    [InlineData("DynamicHls", "GetHlsVideoSegment", GuardedActionKind.Denied)]
    [InlineData("HlsSegment", "GetHlsVideoSegmentLegacy", GuardedActionKind.Denied)]
    [InlineData("Audio", "GetAudioStream", GuardedActionKind.Denied)]
    [InlineData("UniversalAudio", "GetUniversalAudioStream", GuardedActionKind.Denied)]
    [InlineData("Subtitle", "GetSubtitle", GuardedActionKind.Denied)]
    [InlineData("Subtitle", "GetSubtitlePlaylist", GuardedActionKind.Denied)]
    [InlineData("Subtitle", "SearchRemoteSubtitles", GuardedActionKind.Denied)]
    [InlineData("VideoAttachments", "GetAttachment", GuardedActionKind.Denied)]
    [InlineData("Trickplay", "GetTrickplayTileImage", GuardedActionKind.Denied)]
    [InlineData("Trickplay", "GetTrickplayHlsPlaylist", GuardedActionKind.Denied)]
    [InlineData("Library", "GetFile", GuardedActionKind.Denied)]
    [InlineData("Library", "GetDownload", GuardedActionKind.Denied)]
    [InlineData("Items", "GetItem", GuardedActionKind.None)]
    [InlineData("Image", "GetItemImage", GuardedActionKind.None)]
    [InlineData("MediaInfo", "GetPlaybackInfo", GuardedActionKind.None)]
    public void Classify_ByControllerAndAction(string controller, string action, GuardedActionKind expected)
        => Assert.Equal(expected, StreamGuardFilter.Classify(Descriptor(controller, action, nameof(Dummy.Plain))));

    [Fact]
    public void Classify_GenericRule_FileProducingAttribute_IsDenied()
    {
        Assert.Equal(GuardedActionKind.Denied, StreamGuardFilter.Classify(Descriptor("Future", "GetThing", nameof(Dummy.ProducesVideo))));
        Assert.Equal(GuardedActionKind.None, StreamGuardFilter.Classify(Descriptor("Future", "GetImage", nameof(Dummy.ProducesImage))));
    }

    [Fact]
    public void ItemId_IsReadFromTheBoundArguments()
    {
        Assert.Equal(_itemId, StreamGuardFilter.ItemIdOf(new Dictionary<string, object?> { ["itemId"] = _itemId }));
        Assert.Equal(_itemId, StreamGuardFilter.ItemIdOf(new Dictionary<string, object?> { ["routeItemId"] = _itemId }));
        Assert.Equal(_itemId, StreamGuardFilter.ItemIdOf(new Dictionary<string, object?> { ["videoId"] = _itemId }));
        Assert.Equal(_itemId, StreamGuardFilter.ItemIdOf(new Dictionary<string, object?> { ["itemId"] = _itemId.ToString("N") }));
        Assert.Null(StreamGuardFilter.ItemIdOf(new Dictionary<string, object?> { ["userId"] = _itemId }));
        Assert.Null(StreamGuardFilter.ItemIdOf(new Dictionary<string, object?> { ["itemId"] = Guid.Empty }));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("00000000000000000000000000000000")] // clé API (VÉRIFIÉ L0.3)
    [InlineData("11111111222233334444555555555555")] // utilisateur inconnu
    public async Task AnonymousApiKeyOrUnknownUser_RunTheHostActionWithAnUnknownId_OnStreamAndDeniedActions(string? userId)
    {
        foreach (var (controller, action) in new[] { ("Videos", "GetVideoStream"), ("DynamicHls", "GetMasterHlsVideoPlaylist"), ("Subtitle", "GetSubtitle") })
        {
            var (filter, tickets) = Create(authentic: true);
            var context = Context(controller, action, userId, staticValue: true);
            var called = false;
            await filter.OnActionExecutionAsync(context, () => Next(context, ref called));

            // L'hôte répond comme pour un Id inconnu (même statut, type et corps) : l'Id lié n'est plus celui de l'élément.
            Assert.True(called);
            Assert.Null(context.Result);
            var replaced = Assert.IsType<Guid>(context.ActionArguments["itemId"]);
            Assert.NotEqual(_itemId, replaced);
            Assert.Equal(0, tickets.PendingCount);
        }
    }

    [Fact]
    public void ReplaceItemId_ChangesOnlyTheItemArguments()
    {
        var arguments = new Dictionary<string, object?>
        {
            ["routeItemId"] = _itemId,
            ["itemId"] = _itemId.ToString("N"),
            ["routeMediaSourceId"] = _itemId.ToString("N"),
            ["userId"] = _itemId,
        };
        StreamGuardFilter.ReplaceItemId(arguments, _itemId);
        Assert.NotEqual(_itemId, arguments["routeItemId"]);
        Assert.NotEqual(_itemId.ToString("N"), arguments["itemId"]);
        Assert.Equal(_itemId.ToString("N"), arguments["routeMediaSourceId"]);
        Assert.Equal(_itemId, arguments["userId"]);
    }

    [Fact]
    public async Task ForgedOdyseeItem_IsRefusedLikeAnUnknownId()
    {
        var (filter, tickets) = Create(authentic: false);
        var context = Context("Videos", "GetVideoStream", "11111111222233334444555555555555", staticValue: true);
        var called = false;
        await filter.OnActionExecutionAsync(context, () => Next(context, ref called));
        Assert.NotEqual(_itemId, context.ActionArguments["itemId"]);
        Assert.Equal(0, tickets.PendingCount);
    }

    [Fact]
    public async Task ActionOutsideTheDenyList_ForAnOdyseeItem_RunsWithoutATicket()
    {
        // V5 ter (RS-M1) : une action de l'hôte non listée n'obtient aucun ticket, donc aucune 302 du point loopback.
        var (filter, tickets) = Create(authentic: true);
        var context = Context("Items", "GetItem", null, staticValue: false);
        var called = false;
        await filter.OnActionExecutionAsync(context, () => Next(context, ref called));
        Assert.True(called);
        Assert.Equal(0, tickets.PendingCount);
    }

    [Fact]
    public async Task NonOdyseeItem_IsUntouched()
    {
        var (filter, tickets) = Create(authentic: true, channelItem: false);
        var context = Context("DynamicHls", "GetMasterHlsVideoPlaylist", null, staticValue: false);
        var called = false;
        await filter.OnActionExecutionAsync(context, () => Next(context, ref called));
        Assert.True(called);
        Assert.Null(context.Result);
        Assert.Equal(0, tickets.PendingCount);
    }

    private static Task<ActionExecutedContext> Next(ActionExecutingContext context, ref bool called)
    {
        called = true;
        return Task.FromResult(new ActionExecutedContext(context, new List<IFilterMetadata>(), null!));
    }

    private static ControllerActionDescriptor Descriptor(string controller, string action, string method) => new()
    {
        ControllerName = controller,
        ActionName = action,
        MethodInfo = typeof(Dummy).GetMethod(method)!,
    };

    private static ActionExecutingContext Context(string controller, string action, string? userId, bool staticValue)
    {
        var http = new DefaultHttpContext();
        if (userId is not null)
        {
            http.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(OdyseeConstants.UserIdClaimType, userId) }, "Test"));
        }

        var actionContext = new ActionContext(http, new RouteData(), Descriptor(controller, action, nameof(Dummy.Plain)));
        var arguments = new Dictionary<string, object?> { ["itemId"] = _itemId, ["static"] = staticValue };
        return new ActionExecutingContext(actionContext, new List<IFilterMetadata>(), arguments, controller: null!);
    }

    private static (StreamGuardFilter Filter, RelayTicketStore Tickets) Create(bool authentic, bool channelItem = true)
    {
        var library = Proxy.Create<ILibraryManager>((method, args) => method.Name == "GetNewItemId"
            ? ItemIdentity.ComputeNewItemId((string)args![0]!, ((Type)args[1]!).FullName!)
            : null);
        var fixture = new PrivateFixture(library);
        var lookup = fixture.Lookup;
        var video = new Video
        {
            Id = _itemId,
            ChannelId = channelItem ? fixture.ChannelId : Guid.NewGuid(),
            ExternalId = authentic ? fixture.ExternalId(Claims.FreeId) : "forged",
            ProviderIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [ItemIdentity.ProviderKey] = Claims.FreeId },
        };
        ((Proxy)(object)library).Handler = (method, args) => method.Name switch
        {
            "GetNewItemId" => ItemIdentity.ComputeNewItemId((string)args![0]!, ((Type)args[1]!).FullName!),
            "GetItemById" when args is { Length: 1 } && args[0] is Guid g && g == _itemId => video,
            _ => null,
        };
        var time = new FixedTimeProvider(Claims.Now);
        var tickets = new RelayTicketStore(time);
        var gate = new PlaybackGate(lookup, new TestVerifier(), time);
        var filter = new StreamGuardFilter(
            gate,
            new RateLimiter(time: time),
            tickets,
            Proxy.Create<IUserManager>((_, _) => null),
            Proxy.Create<IAuthorizationService>((_, _) => null),
            Proxy.Create<IAuthorizationPolicyProvider>((_, _) => null),
            Proxy.Create<INetworkManager>((_, _) => null),
            NullLogger<StreamGuardFilter>.Instance);
        return (filter, tickets);
    }

    /// <summary>Méthodes de référence pour les descripteurs (attributs lus par nom de type).</summary>
    internal sealed class Dummy
    {
        public static void Plain()
        {
        }

        [ProducesVideoFile]
        public static void ProducesVideo()
        {
        }

        [ProducesImageFile]
        public static void ProducesImage()
        {
        }
    }

    [AttributeUsage(AttributeTargets.Method)]
    private sealed class ProducesVideoFileAttribute : Attribute
    {
    }

    [AttributeUsage(AttributeTargets.Method)]
    private sealed class ProducesImageFileAttribute : Attribute
    {
    }
}

/// <summary>Vérificateur d'Id externes avec la clé de test (octets 0..31).</summary>
internal sealed class TestVerifier : IItemIdentityVerifier
{
    public bool IsAuthentic(string? externalId, string? claimId)
        => claimId is not null && externalId is not null
           && string.Equals(externalId, ItemIdentity.ComputeItemExternalId(TestKeys.Sequential(), claimId), StringComparison.Ordinal);

    public bool IsAuthentic(string? externalId, string? claimId, string scope)
        => claimId is not null && externalId is not null
           && string.Equals(externalId, ItemIdentity.ComputeSlotItemExternalId(TestKeys.Sequential(), scope, claimId), StringComparison.Ordinal);

    public bool IsAuthenticChannelFolder(string? externalId, string? channelClaimId, string scope)
        => ClaimAccessGuard.IsClaimId(channelClaimId) && externalId is not null
           && (string.Equals(externalId, ItemIdentity.ComputeSlotFolderExternalId(TestKeys.Sequential(), scope, ItemIdentity.CreatorFolderKey(channelClaimId!)), StringComparison.Ordinal)
               || string.Equals(externalId, ItemIdentity.ComputeSlotFolderExternalId(TestKeys.Sequential(), scope, ItemIdentity.SubscriptionFolderKey(channelClaimId!)), StringComparison.Ordinal));

    public bool IsAuthenticSlotFolder(string? externalId, string scope, string folderKey)
        => externalId is not null
           && string.Equals(externalId, ItemIdentity.ComputeSlotFolderExternalId(TestKeys.Sequential(), scope, folderKey), StringComparison.Ordinal);
}

/// <summary>Faux générique par <see cref="DispatchProxy"/> : chaque appel passe par <see cref="Handler"/>.</summary>
#pragma warning disable CA1852 // DispatchProxy génère un sous-type : la classe ne peut pas être scellée.
internal class Proxy : DispatchProxy
{
    public Func<MethodInfo, object?[]?, object?> Handler { get; set; } = (_, _) => null;

    public static T Create<T>(Func<MethodInfo, object?[]?, object?> handler)
        where T : class
    {
        var proxy = Create<T, Proxy>();
        ((Proxy)(object)proxy).Handler = handler;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        var result = Handler(targetMethod!, args);
        var returnType = targetMethod!.ReturnType;
        if (result is null && returnType.IsValueType && returnType != typeof(void))
        {
            return Activator.CreateInstance(returnType);
        }

        return result;
    }
}
#pragma warning restore CA1852
