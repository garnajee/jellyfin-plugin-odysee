using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Odysee.Admin;
using Jellyfin.Plugin.Odysee.Caching;
using Jellyfin.Plugin.Odysee.Diagnostics;
using Jellyfin.Plugin.Odysee.Playback;
using Jellyfin.Plugin.Odysee.Security;
using Jellyfin.Plugin.Odysee.Tests.Playback;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Admin;

/// <summary>ADR-006 V1 (policy), V2 (static page), V4, V7, V8 at the controller level.</summary>
public sealed class AdminControllerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "odysee-admin-" + Guid.NewGuid().ToString("N"));
    private readonly DiskCache _disk;
    private readonly BoundedMemoryCache _memory = new();
    private readonly PluginMetrics _metrics = new();
    private readonly RecentErrors _errors = new();
    private readonly RateLimiter _limiter = new(new RateLimiterOptions { MaxRelaysPerUser = 1 });
    private readonly FakeIdentityAdmin _identity = new();
    private readonly FakeSettings _settings = new();

    public AdminControllerTests()
    {
        _disk = new DiskCache(_root, 50_000_000, NullLogger<DiskCache>.Instance, null);
    }

    public void Dispose()
    {
        _disk.Dispose();
        _memory.Dispose();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    [Fact]
    public void EveryRoute_IsUnderTheElevationPolicy_AndNoActionIsAnonymous()
    {
        var type = typeof(AdminController);
        var policy = Assert.Single(type.GetCustomAttributes<AuthorizeAttribute>());
        Assert.Equal(Policies.RequiresElevation, policy.Policy);
        Assert.Empty(type.GetCustomAttributes<AllowAnonymousAttribute>());
        var actions = type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
        Assert.NotEmpty(actions);
        Assert.All(actions, m => Assert.Empty(m.GetCustomAttributes<AllowAnonymousAttribute>()));
        Assert.Equal("Odysee/Admin", type.GetCustomAttribute<RouteAttribute>()!.Template);
    }

    [Fact]
    public void Stats_AreSerializable_AndCarryNoUserIdNorName_OnlyFingerprints()
    {
        var gate = new PlaybackGate(new PrivateFixture(Proxy.Create<ILibraryManager>((_, _) => null)).Lookup, new TestVerifier());
        var user = Guid.Parse("9b2f1c3e-aaaa-4bbb-8ccc-1234567890ab");
        var key = gate.UserKey(user);
        Assert.Equal(key, gate.UserKey(user)); // stable for the same user
        Assert.Matches("^[0-9a-f]{8}$", key);
        using var first = _limiter.TryAcquireRelay(key);
        Assert.Null(_limiter.TryAcquireRelay(key)); // refusal broken down by fingerprint
        _limiter.TryAcquireRelay("Alice Martin"); // out-of-format key: never exposed as is
        using var second = _limiter.TryAcquireRelay("Alice Martin");
        _metrics.RecordCall(OdyseeCapability.Catalog, true, TimeSpan.FromMilliseconds(120));

        var result = Controller().Stats();
        var json = JsonSerializer.Serialize(result.Value);
        var stats = Assert.IsType<StatsView>(result.Value);
        Assert.Contains(stats.Refusals, r => r.Fingerprint == key && r.Refusals == 1);
        Assert.DoesNotContain("9b2f1c3e", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(user.ToString("N"), json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Alice", json, StringComparison.Ordinal);
        Assert.All(stats.Refusals, r => Assert.Matches("^([0-9a-f]{8}|other)$", r.Fingerprint));
        Assert.Equal(120, stats.Capabilities["Catalog"].P50Milliseconds);
        Assert.Null(stats.Capabilities["Search"].P50Milliseconds);
        Assert.Equal(_settings.Enabled, stats.Enabled);
        Assert.Contains("RelayRefused", stats.Counters.Keys);
    }

    [Fact]
    public void Errors_AreCleaned_NoSignedUrlNorToken()
    {
        _errors.Record(OdyseeCapability.Stream, "Http 503", "rss.head", "GET https://player.odycdn.com/v6/x.mp4?rss_sig=SECRETSIG&rss_exp=1 failed, Authorization: Bearer abc.def.ghi token=hunter2");
        var list = Assert.IsAssignableFrom<System.Collections.Generic.IReadOnlyList<ErrorView>>(Controller().Errors().Value);
        var entry = Assert.Single(list);
        var json = JsonSerializer.Serialize(list);
        Assert.DoesNotContain("SECRETSIG", json, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", json, StringComparison.Ordinal);
        Assert.DoesNotContain("abc.def.ghi", json, StringComparison.Ordinal);
        Assert.Equal("Stream", entry.Capability);
    }

    [Fact]
    public async System.Threading.Tasks.Task ClearCache_EmptiesTheDiskAndMemoryCaches()
    {
        await _disk.SetAsync(CacheNamespace.Images, "k", new byte[100], "image/png", TimeSpan.FromHours(1), default);
        _memory.Set("m", "value", 100, TimeSpan.FromHours(1));
        Assert.IsType<NoContentResult>(Controller().ClearCache());
        Assert.Equal(0, _disk.Stats().Entries);
        Assert.Equal(0, _memory.Stats().Entries);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("yes")]
    [InlineData("accept_new_identity_key")]
    public void IdentityReset_WithoutTheExactConfirmation_IsABadRequest_AndDoesNothing(string? confirm)
    {
        _identity.Available = false;
        Assert.IsType<BadRequestObjectResult>(Controller().ResetIdentityKey(new IdentityResetRequest { Confirm = confirm }));
        Assert.IsType<BadRequestObjectResult>(Controller().ResetIdentityKey(null));
        Assert.Equal(0, _identity.AcceptCalls);
    }

    [Fact]
    public void IdentityReset_WhenTheKeyIsHealthy_OrNotReady_IsAConflict()
    {
        var request = new IdentityResetRequest { Confirm = AdminController.ResetConfirmation };
        Assert.IsType<ConflictObjectResult>(Controller().ResetIdentityKey(request));
        _identity.Available = false;
        _identity.Pending = true;
        Assert.IsType<ConflictObjectResult>(Controller().ResetIdentityKey(request));
        Assert.Equal(0, _identity.AcceptedCount);
    }

    [Fact]
    public void IdentityReset_WhenDisabled_WithTheConfirmation_IsAccepted()
    {
        _identity.Available = false;
        _identity.Reason = "identity key missing";
        var controller = Controller();
        Assert.False(controller.Stats().Value!.IdentityAvailable);
        Assert.Equal("identity key missing", controller.Stats().Value!.IdentityReason);
        Assert.IsType<NoContentResult>(controller.ResetIdentityKey(new IdentityResetRequest { Confirm = AdminController.ResetConfirmation }));
        Assert.True(controller.Stats().Value!.IdentityAvailable);
    }

    [Fact]
    public void AdminPage_IsAnEmbeddedStaticResource_WithoutAnyEmbeddedData()
    {
        var plugin = typeof(Plugin);
        var page = Assert.Single(((MediaBrowser.Model.Plugins.IHasWebPages)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Plugin))).GetPages());
        Assert.Equal("Odysee", page.Name);
        Assert.Equal("Jellyfin.Plugin.Odysee.Configuration.configPage.html", page.EmbeddedResourcePath);
        using var stream = plugin.Assembly.GetManifestResourceStream(page.EmbeddedResourcePath!);
        Assert.NotNull(stream);
        var html = new StreamReader(stream).ReadToEnd();
        Assert.Contains("OdyseeConfigPage", html, StringComparison.Ordinal);
        Assert.Contains("Odysee/Admin/Stats", html, StringComparison.Ordinal);
        Assert.Contains("PathApiKey", html, StringComparison.Ordinal);

        // V2: no embedded data (the resource is served without authentication): no token, no key, no user Id.
        Assert.DoesNotMatch(new Regex("[0-9a-f]{32,}", RegexOptions.IgnoreCase), html.Replace("06d7b1df-69e7-40e5-af4c-ee7cc61b99a2", string.Empty, StringComparison.Ordinal));
        Assert.DoesNotMatch(new Regex(@"[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}", RegexOptions.IgnoreCase), html.Replace("06d7b1df-69e7-40e5-af4c-ee7cc61b99a2", string.Empty, StringComparison.Ordinal));
        Assert.DoesNotContain("innerHTML", html, StringComparison.Ordinal);

        // v0.3.0: language chosen in the settings (never the browser), Users section, no rating field.
        Assert.DoesNotContain("navigator.language", html, StringComparison.Ordinal);
        Assert.Contains("odyLanguage", html, StringComparison.Ordinal);
        Assert.Contains("Odysee/Admin/Users/Disabled", html, StringComparison.Ordinal);
        Assert.Contains("ConfirmPurge", html, StringComparison.Ordinal);
        Assert.DoesNotContain("OfficialRating", html, StringComparison.Ordinal);

        // D1 (v0.3.0 container validation): the jellyfin-web polyfill of document.createElement throws on the options
        // object form, which left the Users section empty. Only the string form is allowed.
        Assert.DoesNotMatch(new Regex(@"createElement\([^)]*\{"), html);
        Assert.DoesNotMatch(new Regex(@"\bis\s*:\s*'emby-"), html);
        Assert.Contains("document.createElement('input', 'emby-checkbox')", html, StringComparison.Ordinal);

        // Saving the users is impossible until the list was rendered: the button starts disabled and a load failure is
        // shown in both languages (never swallowed).
        Assert.Matches(new Regex("<button[^>]*id=\"odyUsersSave\"[^>]*\\sdisabled[\\s>]"), html);
        Assert.Equal(2, Regex.Count(html, @"usersLoadFailed: '"));
        Assert.Contains("if (!usersLoaded || !users) { return; }", html, StringComparison.Ordinal);
    }

    [Fact]
    public void AdminPage_EnglishAndFrenchTexts_HaveTheSameKeys_AndEveryDataTKeyExists()
    {
        var html = AdminPageHtml();
        var en = PageTextKeys(Between(html, "                en: {", "\n                },\n                fr: {"));
        var fr = PageTextKeys(Between(html, "                fr: {", "\n                }\n            };"));
        Assert.True(en.Count > 90);
        Assert.Equal(en.Order(StringComparer.Ordinal), fr.Order(StringComparer.Ordinal));

        foreach (Match used in Regex.Matches(html, "data-t=\"([A-Za-z0-9]+)\""))
        {
            Assert.Contains(used.Groups[1].Value, en);
        }

        foreach (var key in new[] { "channelPrefix", "channelPrefixD", "prefixInvalid", "prefixConflict", "secFolders", "showTrending", "showTrendingD", "showRecent", "showRecentD" })
        {
            Assert.Contains(key, en);
            Assert.Contains(key, fr);
        }
    }

    [Fact]
    public void AdminPage_HasTheV04Settings_AndChecksThePrefixesLikeTheServer()
    {
        var html = AdminPageHtml();
        foreach (var id in new[] { "odyShowTrending", "odyShowRecent", "odyChannelPrefix", "odyPrefixError" })
        {
            Assert.Contains("id=\"" + id + "\"", html, StringComparison.Ordinal);
        }

        foreach (var field in new[] { "'ShowTrending'", "'ShowRecent'", "'ChannelSearchPrefix'", "'SearchPrefix'" })
        {
            Assert.Contains("set(c, " + field, html, StringComparison.Ordinal);
        }

        // Same rules as ConfigurationValidator: 2 to 12 of [A-Za-z0-9:-], neither prefix starting with the other.
        Assert.Contains("/^[A-Za-z0-9:\\-]{2,12}$/", html, StringComparison.Ordinal);
        Assert.Equal(2, Regex.Count(html, "maxlength=\"12\" pattern=\"\\[A-Za-z0-9:\\\\-\\]\\{2,12\\}\""));
        Assert.Contains("x.indexOf(y) === 0 || y.indexOf(x) === 0", html, StringComparison.Ordinal);
        Assert.DoesNotContain("{2,8}", html, StringComparison.Ordinal);
        Assert.Equal(12, Jellyfin.Plugin.Odysee.Configuration.ConfigurationValidator.MaxSearchPrefixLength);
    }

    private static string AdminPageHtml()
    {
        using var stream = typeof(Plugin).Assembly.GetManifestResourceStream("Jellyfin.Plugin.Odysee.Configuration.configPage.html");
        Assert.NotNull(stream);
        return new StreamReader(stream).ReadToEnd();
    }

    private static string Between(string text, string start, string end)
    {
        var from = text.IndexOf(start, StringComparison.Ordinal);
        Assert.True(from >= 0, start);
        from += start.Length;
        var to = text.IndexOf(end, from, StringComparison.Ordinal);
        Assert.True(to > from, end);
        return text[from..to];
    }

    private static System.Collections.Generic.HashSet<string> PageTextKeys(string block)
        => Regex.Matches(block, @"(?:^|[\s,{])([A-Za-z][A-Za-z0-9]*): '", RegexOptions.Multiline)
            .Select(m => m.Groups[1].Value)
            .ToHashSet(StringComparer.Ordinal);

    [Fact]
    public void SlotRelease_NeedsTheExactConfirmation_AndAnAssignedSlotIndex()
    {
        using var slots = new TestSlots();
        slots.Store.GetOrAssign(PrivateFixture.Owner);
        var controller = new AdminController(_disk, _memory, _metrics, _errors, _limiter, _identity, _settings, slots.Store)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

        var stats = Assert.IsType<StatsView>(controller.Stats().Value);
        Assert.Equal(new[] { 0 }, stats.PrivateChannels!.AssignedSlots);

        Assert.IsType<BadRequestObjectResult>(controller.ReleaseSlot(null));
        Assert.IsType<BadRequestObjectResult>(controller.ReleaseSlot(new SlotReleaseRequest { Slot = 0, Confirm = "yes" }));
        Assert.IsType<BadRequestObjectResult>(controller.ReleaseSlot(new SlotReleaseRequest { Confirm = AdminController.SlotReleaseConfirmation }));
        Assert.Equal(0, slots.Store.FindSlot(PrivateFixture.Owner));

        Assert.IsType<NotFoundObjectResult>(controller.ReleaseSlot(new SlotReleaseRequest { Slot = 5, Confirm = AdminController.SlotReleaseConfirmation }));
        Assert.IsType<NotFoundObjectResult>(controller.ReleaseSlot(new SlotReleaseRequest { Slot = 99, Confirm = AdminController.SlotReleaseConfirmation }));
        Assert.IsType<NoContentResult>(controller.ReleaseSlot(new SlotReleaseRequest { Slot = 0, Confirm = AdminController.SlotReleaseConfirmation }));
        Assert.Null(slots.Store.FindSlot(PrivateFixture.Owner));
        Assert.Equal(Jellyfin.Plugin.Odysee.Catalog.SlotState.Purging, slots.Store.Snapshot()[0].State);
    }

    private AdminController Controller()
        => new(_disk, _memory, _metrics, _errors, _limiter, _identity, _settings)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

    private sealed class FakeIdentityAdmin : IIdentityKeyAdministration
    {
        public bool Available { get; set; } = true;

        public bool Pending { get; set; }

        public string? Reason { get; set; }

        public int AcceptCalls { get; private set; }

        public int AcceptedCount { get; private set; }

        public IdentityKeyStatus GetStatus() => new(Available, Pending, Reason);

        public IdentityResetOutcome AcceptNewKey()
        {
            AcceptCalls++;
            if (Available)
            {
                return IdentityResetOutcome.NotNeeded;
            }

            if (Pending)
            {
                return IdentityResetOutcome.NotReady;
            }

            AcceptedCount++;
            Available = true;
            Reason = null;
            return IdentityResetOutcome.Accepted;
        }
    }
}
