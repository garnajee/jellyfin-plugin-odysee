using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Odysee.Admin;
using Jellyfin.Plugin.Odysee.Caching;
using Jellyfin.Plugin.Odysee.Catalog;
using Jellyfin.Plugin.Odysee.Configuration;
using Jellyfin.Plugin.Odysee.Diagnostics;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Playback;
using Jellyfin.Plugin.Odysee.Security;
using Jellyfin.Plugin.Odysee.Tests.Playback;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Catalog;

/// <summary>v0.3.0: plugin disabled for a given user (admin API, isolation, purge, re-enabling).</summary>
public sealed class DisabledUsersTests : IDisposable
{
    private static readonly Guid Alice = PrivateFixture.Owner;
    private static readonly Guid Bob = PrivateFixture.Other;
    private static readonly Guid VideoId = Guid.NewGuid();
    private readonly string _root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "odysee-users-" + Guid.NewGuid().ToString("N"));
    private readonly TestSlots _slots = new(capacity: 4);
    private readonly FakeConfigurationAccessor _configuration = new();
    private readonly DiskCache _disk;
    private readonly BoundedMemoryCache _memory = new();

    public DisabledUsersTests()
    {
        _disk = new DiskCache(_root, 50_000_000, NullLogger<DiskCache>.Instance, null);
        _slots.Store.GetOrAssign(Alice);
    }

    public void Dispose()
    {
        _disk.Dispose();
        _memory.Dispose();
        _slots.Dispose();
        if (System.IO.Directory.Exists(_root))
        {
            System.IO.Directory.Delete(_root, true);
        }
    }

    // ----- configuration -----
    [Fact]
    public void Validator_DropsEmptyAndDuplicateIds_AndBoundsTheList()
    {
        var many = Enumerable.Range(0, ConfigurationValidator.MaxDisabledUsers + 10).Select(_ => Guid.NewGuid()).ToArray();
        var configuration = new PluginConfiguration { DisabledUserIds = new[] { Alice, Alice, Guid.Empty }.Concat(many).ToArray() };
        var corrected = ConfigurationValidator.Normalize(configuration);
        Assert.Contains(nameof(PluginConfiguration.DisabledUserIds), corrected);
        Assert.Equal(ConfigurationValidator.MaxDisabledUsers, configuration.DisabledUserIds.Length);
        Assert.Equal(Alice, configuration.DisabledUserIds[0]);
        Assert.DoesNotContain(Guid.Empty, configuration.DisabledUserIds);
        Assert.Empty(new PluginConfiguration().DisabledUserIds);

        var none = new PluginConfiguration { DisabledUserIds = null! };
        ConfigurationValidator.Normalize(none);
        Assert.Empty(none.DisabledUserIds);
    }

    [Fact]
    public void DisabledUsers_FollowsTheConfiguredArray()
    {
        var set = new DisabledUsers(_configuration);
        Assert.False(set.Contains(Alice));
        _configuration.Current.DisabledUserIds = new[] { Alice };
        Assert.True(set.Contains(Alice));
        Assert.False(set.Contains(Bob));
        Assert.False(set.Contains(Guid.Empty));
        _configuration.Current.DisabledUserIds = Array.Empty<Guid>();
        Assert.False(set.Contains(Alice));
    }

    // ----- isolation -----
    [Fact]
    public void DisabledUser_HasNoChannel_NoSlot_AndIsAStrangerToTheirOwnItems()
    {
        var library = Proxy.Create<ILibraryManager>((_, _) => null);
        var fixture = new PrivateFixture(library);
        try
        {
            var video = new Video { Id = VideoId, ChannelId = fixture.ChannelId };
            ((Proxy)(object)library).Handler = (method, args) => method.Name switch
            {
                "GetNewItemId" => ItemIdentity.ComputeNewItemId((string)args![0]!, ((Type)args[1]!).FullName!),
                "GetItemById" when args is { Length: 1 } && args[0] is Guid g && g == VideoId => video,
                _ => null,
            };
            var gate = new PlaybackGate(fixture.Lookup, new TestVerifier());
            var filter = new PrivateChannelAccessFilter(fixture.Lookup, NullLogger<PrivateChannelAccessFilter>.Instance);
            Assert.False(gate.IsForeign(video, Alice));

            fixture.Slots.Disabled.Add(Alice);

            // Same answer as for a stranger: the access filter replaces the Id (host answers « unknown Id », 404) for every
            // action (item, PlaybackInfo, images infos, favorites), and the stream guard refuses.
            Assert.True(gate.IsForeign(video, Alice));
            Assert.True(fixture.Lookup.IsForeignId(VideoId, Alice));
            Assert.True(fixture.Lookup.IsForeignDto(VideoId, fixture.ChannelId, Alice));
            var arguments = new Dictionary<string, object?> { ["itemId"] = VideoId };
            Assert.Equal(1, filter.Sanitize(arguments, Alice));
            Assert.NotEqual(VideoId, arguments["itemId"]);
            Assert.Null(fixture.Slots.Store.FindSlot(Alice));
            Assert.Null(fixture.Slots.Store.GetOrAssign(Alice));
            Assert.False(fixture.Slots.Store.IsOwner(0, Alice));
            Assert.True(fixture.Slots.Store.IsDisabled(Alice));
        }
        finally
        {
            fixture.Slots.Dispose();
        }
    }

    [Fact]
    public async Task DisabledUser_SeesNoChannel_AndListingMakesNoOdyseeCall()
    {
        var api = new CountingCatalog();
        var time = new FixedTimeProvider(Claims.Now);
        var cache = new BoundedMemoryCache(timeProvider: time);
        var catalog = new FolderCatalog(api, new NoText(), cache, new FakeSettings(), new ThumbnailUrlCache(cache), time);
        var channel = new OdyseeChannel(0, catalog, null!, new NoSearchClaims(), null!, new FakeSettings(), new FakeIdentity(), _slots.Store, NullLogger<OdyseeChannel>.Instance, time);
        var trending = new FakeIdentity().GetSlotFolderExternalId(_slots.Store.Scope(0)!, OdyseeChannel.FolderKey(PrivateFolder.Trending));
        Assert.True(channel.IsEnabledFor(Alice.ToString("N")));

        _slots.Disabled.Add(Alice);

        Assert.False(channel.IsEnabledFor(Alice.ToString("N")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => channel.GetChannelItems(new InternalChannelItemQuery { UserId = Alice, FolderId = trending }, CancellationToken.None));
        Assert.Equal(0, api.Calls); // never an Odysee call for a disabled user
    }

    // ----- admin API -----
    private AdminController Controller(params User[] users)
    {
        var manager = Proxy.Create<IUserManager>((method, _) => method.Name == "GetUsers" ? users : null);
        return new AdminController(_disk, _memory, new PluginMetrics(), new RecentErrors(), new RateLimiter(), new FakeIdentityAdmin(), new FakeSettings(), _slots.Store, manager, _configuration)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
    }

    private static User UserOf(Guid id, string name) => new(name, "default", "default") { Id = id };

    [Fact]
    public void UsersList_ShowsNameDisabledAndChannel_SortedByName()
    {
        _configuration.Current.DisabledUserIds = new[] { Bob };
        var controller = Controller(UserOf(Bob, "bob"), UserOf(Alice, "Alice"));
        var users = Assert.IsAssignableFrom<IReadOnlyList<OdyseeUserView>>(controller.Users().Value);
        Assert.Equal(new[] { new OdyseeUserView(Alice, "Alice", false, true), new OdyseeUserView(Bob, "bob", true, false) }, users);
        Assert.Equal("no-store", controller.Response.Headers.CacheControl.ToString());
    }

    [Fact]
    public void DisableRequest_IsStrictlyValidated()
    {
        var controller = Controller(UserOf(Alice, "Alice"), UserOf(Bob, "bob"));
        Assert.IsType<BadRequestObjectResult>(controller.SetDisabledUsers(null).Result);
        Assert.IsType<BadRequestObjectResult>(controller.SetDisabledUsers(new DisabledUsersRequest()).Result);
        Assert.IsType<BadRequestObjectResult>(controller.SetDisabledUsers(new DisabledUsersRequest { UserIds = new() { Guid.NewGuid() }, ConfirmPurge = true }).Result); // unknown user
        Assert.IsType<BadRequestObjectResult>(controller.SetDisabledUsers(new DisabledUsersRequest { UserIds = new() { Guid.Empty }, ConfirmPurge = true }).Result);
        var tooMany = Enumerable.Range(0, ConfigurationValidator.MaxDisabledUsers + 1).Select(_ => Guid.NewGuid()).ToList();
        Assert.IsType<BadRequestObjectResult>(controller.SetDisabledUsers(new DisabledUsersRequest { UserIds = tooMany, ConfirmPurge = true }).Result);

        // Alice holds a channel: purge confirmation required.
        Assert.IsType<BadRequestObjectResult>(controller.SetDisabledUsers(new DisabledUsersRequest { UserIds = new() { Alice } }).Result);
        Assert.Empty(_configuration.Current.DisabledUserIds);
        Assert.Equal(0, _slots.Store.FindSlot(Alice));
        Assert.Equal(0, _configuration.Writes);
    }

    [Fact]
    public void DisableRequest_WithoutAChannel_NeedsNoConfirmation_AndReEnablingIsAnEmptySet()
    {
        var controller = Controller(UserOf(Alice, "Alice"), UserOf(Bob, "bob"));
        var result = controller.SetDisabledUsers(new DisabledUsersRequest { UserIds = new() { Bob, Bob } });
        var users = Assert.IsAssignableFrom<IReadOnlyList<OdyseeUserView>>(result.Value);
        Assert.True(users.Single(u => u.Id == Bob).Disabled);
        Assert.Equal(new[] { Bob }, _configuration.Current.DisabledUserIds);

        controller.SetDisabledUsers(new DisabledUsersRequest { UserIds = new() });
        Assert.Empty(_configuration.Current.DisabledUserIds);
    }

    [Fact]
    public void ConfirmedDisable_SavesThenReleasesTheSlotForPurge()
    {
        var released = new List<int>();
        _slots.Store.SlotReleased += (_, e) => released.Add(e.Slot);
        var controller = Controller(UserOf(Alice, "Alice"), UserOf(Bob, "bob"));

        var result = controller.SetDisabledUsers(new DisabledUsersRequest { UserIds = new() { Alice }, ConfirmPurge = true });

        var users = Assert.IsAssignableFrom<IReadOnlyList<OdyseeUserView>>(result.Value);
        Assert.Equal(new OdyseeUserView(Alice, "Alice", true, false), users.Single(u => u.Id == Alice));
        Assert.Equal(new[] { Alice }, _configuration.Current.DisabledUserIds);
        Assert.Equal(SlotState.Purging, _slots.Store.Snapshot()[0].State);
        Assert.Equal(new[] { 0 }, released); // the maintenance purges it at once
    }

    private sealed class CountingCatalog : Jellyfin.Plugin.Odysee.Odysee.Abstractions.IOdyseeCatalogApi
    {
        public int Calls { get; private set; }

        public Task<IReadOnlyList<Jellyfin.Plugin.Odysee.Odysee.Abstractions.Models.OdyseeClaim>> SearchClaimsAsync(Jellyfin.Plugin.Odysee.Odysee.Abstractions.ClaimQuery query, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult<IReadOnlyList<Jellyfin.Plugin.Odysee.Odysee.Abstractions.Models.OdyseeClaim>>(Array.Empty<Jellyfin.Plugin.Odysee.Odysee.Abstractions.Models.OdyseeClaim>());
        }

        public Task<Jellyfin.Plugin.Odysee.Odysee.Abstractions.Models.OdyseeClaim?> ResolveAsync(string lbryUrl, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult<Jellyfin.Plugin.Odysee.Odysee.Abstractions.Models.OdyseeClaim?>(null);
        }
    }

    private sealed class NoText : Jellyfin.Plugin.Odysee.Odysee.Abstractions.IOdyseeTextSearchApi
    {
        public Task<IReadOnlyList<string>> SearchAsync(string term, int from, int size, CancellationToken cancellationToken)
            => throw new InvalidOperationException("no Odysee call expected");
    }

    private sealed class NoSearchClaims : ISearchClaimSource
    {
        public IReadOnlyList<CatalogEntry> ClaimsForSlot(int slot) => Array.Empty<CatalogEntry>();

        public IReadOnlyList<ChannelCandidate> ChannelsForSlot(int slot) => Array.Empty<ChannelCandidate>();

        public void ForgetSlot(int slot)
        {
        }
    }

    private sealed class FakeIdentityAdmin : IIdentityKeyAdministration
    {
        public IdentityKeyStatus GetStatus() => new(true, false, null);

        public IdentityResetOutcome AcceptNewKey() => IdentityResetOutcome.NotNeeded;
    }
}
