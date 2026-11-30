using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Catalog;
using Jellyfin.Plugin.Odysee.Search;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Search;

/// <summary>
/// v0.4.1: a channel playlist is filled the first time its owner opens it, never for another user or an API key.
/// </summary>
public sealed class ChannelPlaylistFillFilterTests : IDisposable
{
    private static readonly Guid Alice = PrivateFixture.Owner;
    private static readonly Guid Bob = PrivateFixture.Other;
    private readonly TestSlots _slots = new(capacity: 2);
    private readonly FixedTimeProvider _time = new(Claims.Now);
    private readonly CountingHost _host = new();

    public ChannelPlaylistFillFilterTests()
    {
        _slots.Store.GetOrAssign(Alice);
        _slots.Store.GetOrAssign(Bob);
    }

    public void Dispose() => _slots.Dispose();

    private static ActionExecutingContext Context(string argument, object value, Guid? user)
    {
        var http = new DefaultHttpContext();
        if (user is { } id)
        {
            http.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(OdyseeConstants.UserIdClaimType, id.ToString()) }, "Test"));
        }

        return new ActionExecutingContext(new ActionContext(http, new RouteData(), new ActionDescriptor()), new List<IFilterMetadata>(), new Dictionary<string, object?> { [argument] = value }, controller: null!);
    }

    [Theory]
    [InlineData("itemId")]
    [InlineData("playlistId")]
    [InlineData("parentId")]
    public async Task OwnerOpening_FillsOnce_ThenTheRequestGoesOn(string argument)
    {
        using var playlists = new ChannelPlaylists(_slots.Store, new Lazy<IChannelPlaylistHost>(() => _host), null, NullLogger<ChannelPlaylists>.Instance, _time);
        var slot = _slots.Store.FindSlot(Alice)!.Value;
        var id = (await playlists.EnsureAsync(slot, Alice, "found", new[] { new ChannelPlaylistRequest(new string('a', 40), "A", "folder-a") }, CancellationToken.None))[0];
        var filter = new ChannelPlaylistFillFilter(playlists, NullLogger<ChannelPlaylistFillFilter>.Instance);
        var calls = 0;
        Task<ActionExecutedContext> Next()
        {
            calls++;
            return Task.FromResult<ActionExecutedContext>(null!);
        }

        await filter.OnActionExecutionAsync(Context(argument, id, null), Next);   // API key / anonymous
        await filter.OnActionExecutionAsync(Context(argument, id, Bob), Next);    // another user
        Assert.Equal(0, _host.Listed);

        await filter.OnActionExecutionAsync(Context(argument, id, Alice), Next);
        await filter.OnActionExecutionAsync(Context(argument, id, Alice), Next);
        await filter.OnActionExecutionAsync(Context(argument, Guid.NewGuid(), Alice), Next); // any other item
        Assert.Equal(1, _host.Listed);
        Assert.Equal(5, calls);
    }

    [Fact]
    public async Task AFailedFilling_NeverBlocksTheRequest()
    {
        _host.Fail = true;
        using var playlists = new ChannelPlaylists(_slots.Store, new Lazy<IChannelPlaylistHost>(() => _host), null, NullLogger<ChannelPlaylists>.Instance, _time);
        var slot = _slots.Store.FindSlot(Alice)!.Value;
        var id = (await playlists.EnsureAsync(slot, Alice, "found", new[] { new ChannelPlaylistRequest(new string('a', 40), "A", "folder-a") }, CancellationToken.None))[0];
        var filter = new ChannelPlaylistFillFilter(playlists, NullLogger<ChannelPlaylistFillFilter>.Instance);
        var calls = 0;

        await filter.OnActionExecutionAsync(Context("itemId", id, Alice), () =>
        {
            calls++;
            return Task.FromResult<ActionExecutedContext>(null!);
        });

        Assert.Equal(1, calls);
        Assert.True(playlists.NeedsFill(id)); // tried again on the next opening
    }

    private sealed class CountingHost : IChannelPlaylistHost
    {
        public int Listed { get; private set; }

        public bool Fail { get; set; }

        public Task<Guid> CreateAsync(Guid owner, int slot, string claimId, string name) => Task.FromResult(Guid.NewGuid());

        public ChannelPlaylistState GetState(Guid playlistId, Guid owner, int slot) => ChannelPlaylistState.Owned;

        public bool Delete(Guid playlistId) => true;

        public Task<IReadOnlyList<Guid>> ListChannelVideosAsync(int slot, string foundFolderExternalId, string folderExternalId, CancellationToken cancellationToken)
        {
            Listed++;
            return Fail ? throw new InvalidOperationException("odysee down") : Task.FromResult<IReadOnlyList<Guid>>(new[] { Guid.NewGuid() });
        }

        public Task AddAsync(Guid playlistId, Guid owner, int slot, IReadOnlyList<Guid> items) => Task.CompletedTask;
    }
}
