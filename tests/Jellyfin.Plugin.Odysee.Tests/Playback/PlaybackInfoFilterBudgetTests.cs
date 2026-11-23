using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Odysee.Catalog;
using Jellyfin.Plugin.Odysee.Configuration;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Playback;
using Jellyfin.Plugin.Odysee.Security;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dlna;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Playback;

/// <summary>Revue L7, F4 : visibilité vérifiée avant toute réservation de budget ; compteur global sans utilisateur.</summary>
public class PlaybackInfoFilterBudgetTests
{
    private static readonly Guid _itemId = Guid.Parse("f616ce4b-60d8-8763-9b5d-a5cc1338cef7");
    private static readonly Guid _userId = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly string _other = "b".PadRight(40, 'b');

    [Fact]
    public async Task InvisibleItem_ReservesNoBudget()
    {
        var (filter, limiter, _) = Create(visible: false, anonymousLimit: 60);
        var context = Context(_userId.ToString("N"));
        await filter.OnActionExecutionAsync(context, () => Next(context));

        // Budget global de 1 claim : s'il avait été réservé, un autre claim serait refusé.
        Assert.Equal(Admission.Admitted, limiter.TryReserve("someone", _other));
        Assert.Null(StateError(context));
    }

    [Fact]
    public async Task VisibleItem_ReservesTheBudget()
    {
        var (filter, limiter, _) = Create(visible: true, anonymousLimit: 60);
        var context = Context(_userId.ToString("N"));
        await filter.OnActionExecutionAsync(context, () => Next(context));
        Assert.Equal(Admission.RefusedGlobal, limiter.TryReserve("someone", _other));
    }

    [Theory]
    [InlineData("00000000000000000000000000000000")] // clé API
    [InlineData("99999999999999999999999999999999")] // autre utilisateur que le principal : traité en anonyme
    public async Task ApiKeyOrInvisibleCallers_ShareAGlobalCounter_ThenAreRateLimited(string principal)
    {
        var (filter, limiter, _) = Create(visible: false, anonymousLimit: 2);
        PlaybackErrorCode? last = null;
        for (var i = 0; i < 3; i++)
        {
            var context = Context(principal);
            await filter.OnActionExecutionAsync(context, () => Next(context));
            last = StateError(context);
        }

        Assert.Equal(PlaybackErrorCode.RateLimitExceeded, last);
        Assert.Equal(Admission.Admitted, limiter.TryReserve("someone", _other)); // toujours aucune réservation
    }

    private static PlaybackErrorCode? StateError(ActionExecutingContext context)
    {
        var state = context.HttpContext.Items[PlaybackInfoFilter.StateItemKey]!;
        return (PlaybackErrorCode?)state.GetType().GetProperty("Error")!.GetValue(state);
    }

    private static Task<ActionExecutedContext> Next(ActionExecutingContext context)
        => Task.FromResult(new ActionExecutedContext(context, new List<IFilterMetadata>(), null!));

    private static ActionExecutingContext Context(string principalUserId)
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(OdyseeConstants.UserIdClaimType, principalUserId) }, "Test")),
        };
        var descriptor = new ControllerActionDescriptor { ControllerName = "MediaInfo", ActionName = "GetPlaybackInfo" };
        var arguments = new Dictionary<string, object?> { ["itemId"] = _itemId, ["userId"] = Guid.Empty };
        return new ActionExecutingContext(new ActionContext(http, new RouteData(), descriptor), new List<IFilterMetadata>(), arguments, controller: null!);
    }

    private static (PlaybackInfoFilter Filter, RateLimiter Limiter, PlaybackGate Gate) Create(bool visible, int anonymousLimit)
    {
        var library = Proxy.Create<ILibraryManager>((_, _) => null);
        var lookup = new OdyseeItemLookup(library);
        var video = new Video
        {
            Id = _itemId,
            ChannelId = lookup.ChannelId,
            ExternalId = ItemIdentity.ComputeItemExternalId(TestKeys.Sequential(), Claims.FreeId),
            ProviderIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [ItemIdentity.ProviderKey] = Claims.FreeId },
        };
        ((Proxy)(object)library).Handler = (method, args) => method.Name switch
        {
            "GetNewItemId" => ItemIdentity.ComputeNewItemId((string)args![0]!, ((Type)args[1]!).FullName!),
            "GetItemById" when args is { Length: 1 } && args[0] is Guid g && g == _itemId => video,
            _ => null,
        };
        var time = new FixedTimeProvider(Claims.Now);
        var limiter = new RateLimiter(new RateLimiterOptions { GlobalNewClaimsPerWindow = 1, PlaybackInfoAnonymousPerMinute = anonymousLimit }, time);
        var gate = new PlaybackGate(lookup, new TestVerifier(), time);
        var user = new User("alice", "default", "default");
        var users = Proxy.Create<IUserManager>((m, _) => m.Name == "GetUserById" ? user : null);
        var filter = new PlaybackInfoFilter(
            gate,
            limiter,
            Proxy.Create<IPluginConfigurationAccessor>((_, _) => null),
            NullLogger<PlaybackInfoFilter>.Instance,
            users,
            null,
            (_, _) => visible);
        return (filter, limiter, gate);
    }
}
