using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Caching;
using Jellyfin.Plugin.Odysee.Catalog;
using Jellyfin.Plugin.Odysee.Diagnostics;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Images;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions.Models;
using Jellyfin.Plugin.Odysee.Odysee.Http;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Drawing;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Images;

/// <summary>ADR-005 V2 quater, V4, V5 (unitaire) : fournisseur d'images, redimensionneur seul, aucun repli direct.</summary>
public sealed class OdyseeImageProviderTests : IDisposable
{
    private const string OriginHost = "thumbs.hostile.invalid";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "odysee-img-" + Guid.NewGuid().ToString("N"));
    private readonly FixedTimeProvider _time = new(Claims.Now);
    private readonly ILibraryManager _library = DispatchProxy.Create<ILibraryManager, LibraryProxy>();
    private readonly PrivateFixture _fixture;
    private readonly BoundedMemoryCache _memory;
    private readonly ThumbnailUrlCache _thumbnails;
    private readonly DiskCache _disk;
    private readonly ItemIdentityProvider _identity;
    private readonly List<string> _requested = [];
    private readonly List<ClaimQuery> _queries = [];
    private Func<HttpRequestMessage, HttpResponseMessage> _respond = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError);
    private SafeImageFetcher? _fetcher;

    public OdyseeImageProviderTests()
    {
        _fixture = new PrivateFixture(_library);
        _memory = new BoundedMemoryCache(timeProvider: _time);
        _thumbnails = new ThumbnailUrlCache(_memory);
        _disk = new DiskCache(_root, 100_000_000, NullLogger<DiskCache>.Instance, _time);
        _identity = new ItemIdentityProvider(new FakeKeyStore(), new FakeCensus(), new FakeConfigurationAccessor(), new RecentErrors(), NullLogger<ItemIdentityProvider>.Instance);
    }

    public void Dispose()
    {
        _fetcher?.Dispose();
        _disk.Dispose();
        _memory.Dispose();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private OdyseeImageProvider Create(Jellyfin.Plugin.Odysee.Configuration.IOdyseeSettings? settings = null)
    {
        var handler = new FakeHttpMessageHandler((request, _) =>
        {
            _requested.Add(request.RequestUri!.AbsoluteUri);
            return _respond(request);
        });
        _fetcher = new SafeImageFetcher(NullLogger<SafeImageFetcher>.Instance, new PluginMetrics(), handler, null, null, null);
        var catalog = new SpyCatalog(q =>
        {
            _queries.Add(q);
            var claim = Claims.Free();
            claim.Value!.Thumbnail!.Url = "https://" + OriginHost + "/fallback.png";
            return [claim];
        });
        return new OdyseeImageProvider(_fixture.Lookup, _identity, _thumbnails, catalog, new OdyseeThumbnailUrlBuilder(), _fetcher, _disk, NullLogger<OdyseeImageProvider>.Instance, settings);
    }

    private Video Item(string? claimId = Claims.FreeId, string? externalId = null, Guid? channel = null)
    {
        var item = new Video
        {
            ChannelId = channel ?? _fixture.ChannelId,
            ExternalId = externalId ?? _identity.GetSlotItemExternalId(_fixture.Scope, Claims.FreeId),
        };
        if (claimId is not null)
        {
            item.ProviderIds["Odysee"] = claimId;
        }

        return item;
    }

    private static HttpResponseMessage Image(byte[] body, string type = "image/png")
    {
        var content = new ByteArrayContent(body);
        content.Headers.TryAddWithoutValidation("Content-Type", type);
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    [Fact]
    public async Task GetImage_AsksOnlyTheResizer_ReturnsTheImage_AndCachesIt()
    {
        _thumbnails.Remember(Claims.FreeId, "https://" + OriginHost + "/a.png");
        _respond = _ => Image(ImageBuilders.Png(390, 220));
        var provider = Create();

        var first = await provider.GetImage(Item(), ImageType.Primary, CancellationToken.None);
        var second = await provider.GetImage(Item(), ImageType.Primary, CancellationToken.None);

        Assert.True(first.HasImage);
        Assert.NotNull(first.Stream);
        Assert.Equal(ImageFormat.Png, first.Format);
        Assert.True(second.HasImage);
        var url = Assert.Single(_requested); // la seconde demande vient du cache disque (15 min)
        Assert.StartsWith("https://thumbnails.odycdn.com/optimize/s:390:220/quality:85/plain/https://" + OriginHost, url, StringComparison.Ordinal);
        Assert.Equal(1, _disk.Stats().ImageEntries);
        Assert.Empty(_queries);
    }

    [Fact]
    public async Task CachedThumbnail_ExpiresAfter15Minutes()
    {
        _thumbnails.Remember(Claims.FreeId, "https://" + OriginHost + "/a.png");
        _respond = _ => Image(ImageBuilders.Png(390, 220));
        var provider = Create();
        await provider.GetImage(Item(), ImageType.Primary, CancellationToken.None);
        _time.Now += TimeSpan.FromMinutes(16);
        _thumbnails.Remember(Claims.FreeId, "https://" + OriginHost + "/a.png");
        await provider.GetImage(Item(), ImageType.Primary, CancellationToken.None);
        Assert.Equal(2, _requested.Count);
    }

    [Fact]
    public async Task ConfiguredThumbnailDuration_IsUsed_AndMasterSwitchOffHidesTheImages()
    {
        _thumbnails.Remember(Claims.FreeId, "https://" + OriginHost + "/a.png");
        _respond = _ => Image(ImageBuilders.Png(390, 220));
        var settings = new FakeSettings { ThumbnailTtl = TimeSpan.FromMinutes(2) };
        var provider = Create(settings);
        await provider.GetImage(Item(), ImageType.Primary, CancellationToken.None);
        _time.Now += TimeSpan.FromMinutes(3);
        _thumbnails.Remember(Claims.FreeId, "https://" + OriginHost + "/a.png");
        await provider.GetImage(Item(), ImageType.Primary, CancellationToken.None);
        Assert.Equal(2, _requested.Count);

        settings.Enabled = false;
        Assert.False(provider.Supports(Item()));
    }

    [Fact]
    public async Task ResizerFailure_GivesNoImage_NeverCallsTheOriginHost_AndIsNotCached()
    {
        _thumbnails.Remember(Claims.FreeId, "https://" + OriginHost + "/a.png");
        var provider = Create();

        var first = await provider.GetImage(Item(), ImageType.Primary, CancellationToken.None);
        var second = await provider.GetImage(Item(), ImageType.Primary, CancellationToken.None);

        Assert.False(first.HasImage);
        Assert.False(second.HasImage);
        Assert.Equal(2, _requested.Count); // pas de cache d'échec : nouvel essai
        Assert.All(_requested, r => Assert.StartsWith("https://thumbnails.odycdn.com/", r, StringComparison.Ordinal));
        Assert.DoesNotContain(_requested, r => new Uri(r).Host == OriginHost);
        Assert.Equal(0, _disk.Stats().Entries);
    }

    [Theory]
    [InlineData("http://thumbs.hostile.invalid/a.png")]
    [InlineData("https://127.0.0.1/a.png")]
    [InlineData("https://user:pw@thumbs.hostile.invalid/a.png")]
    [InlineData("not a url")]
    public async Task UnacceptableSourceUrl_MakesNoRequestAtAll(string source)
    {
        _thumbnails.Remember(Claims.FreeId, source);
        var provider = Create();
        Assert.False((await provider.GetImage(Item(), ImageType.Primary, CancellationToken.None)).HasImage);
        Assert.Empty(_requested);
    }

    [Fact]
    public async Task UnknownThumbnail_FallsBackToClaimSearchByIdWithoutAnyStreamCall()
    {
        _respond = _ => Image(ImageBuilders.Png(390, 220));
        var provider = Create();
        Assert.True((await provider.GetImage(Item(), ImageType.Primary, CancellationToken.None)).HasImage);
        var query = Assert.Single(_queries);
        Assert.Equal(new[] { Claims.FreeId }, query.ClaimIds);
        Assert.Contains(OriginHost, Assert.Single(_requested), StringComparison.Ordinal); // dans le chemin du redimensionneur seulement
        Assert.StartsWith("https://thumbnails.odycdn.com/", _requested[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task ForgedItem_GetsNoImageAndNoRequest()
    {
        var provider = Create();
        var forged = Item(externalId: new string('a', 32));
        Assert.False((await provider.GetImage(forged, ImageType.Primary, CancellationToken.None)).HasImage);
        Assert.False((await provider.GetImage(Item(claimId: null), ImageType.Primary, CancellationToken.None)).HasImage);
        Assert.False((await provider.GetImage(Item(), ImageType.Backdrop, CancellationToken.None)).HasImage);
        Assert.Empty(_requested);
        Assert.Empty(_queries);
    }

    [Fact]
    public void Supports_RequiresTheOdyseeChannel_AnAuthenticExternalId_AndDoesNoIo()
    {
        var provider = Create();
        Assert.True(provider.Supports(Item()));
        Assert.False(provider.Supports(Item(externalId: new string('b', 32))));
        Assert.False(provider.Supports(Item(claimId: "../../x")));
        Assert.False(provider.Supports(Item(channel: Guid.NewGuid())));
        Assert.False(provider.Supports(new Folder { ChannelId = _fixture.ChannelId }));
        Assert.False(provider.Supports(Item(channel: _library.GetNewItemId("Channel Odysee", typeof(Channel))))); // canal v0.1.0
        Assert.Empty(_requested);
        Assert.Empty(_queries);
        Assert.Equal(new[] { ImageType.Primary }, provider.GetSupportedImages(Item()));
    }

    [Fact]
    public void ChannelIdFormula_MatchesTheHostFormula()
        => Assert.Equal(ItemIdentity.ComputeChannelId(), _library.GetNewItemId("Channel Odysee", typeof(Channel)));

    private sealed class SpyCatalog : IOdyseeCatalogApi
    {
        private readonly Func<ClaimQuery, IReadOnlyList<OdyseeClaim>> _respond;

        public SpyCatalog(Func<ClaimQuery, IReadOnlyList<OdyseeClaim>> respond) => _respond = respond;

        public Task<IReadOnlyList<OdyseeClaim>> SearchClaimsAsync(ClaimQuery query, CancellationToken cancellationToken)
            => Task.FromResult(_respond(query));

        public Task<OdyseeClaim?> ResolveAsync(string lbryUrl, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    [Fact]
    public async Task ChannelFolder_GetsItsThumbnail_ThroughTheResizer_OnlyWhenAuthentic()
    {
        var channelId = new string('c', 40);
        Folder Folder(string? externalId = null, string? providerKey = OdyseeConstants.ChannelProviderKey, Guid? channel = null)
        {
            var folder = new Folder
            {
                ChannelId = channel ?? _fixture.ChannelId,
                ExternalId = externalId ?? _identity.GetSlotFolderExternalId(_fixture.Scope, Jellyfin.Plugin.Odysee.Domain.ItemIdentity.CreatorFolderKey(channelId)),
            };
            if (providerKey is not null)
            {
                folder.ProviderIds[providerKey] = channelId;
            }

            return folder;
        }

        var provider = Create();
        Assert.True(provider.Supports(Folder()));
        Assert.False(provider.Supports(Folder(externalId: new string('b', 32))));                                // forgé
        Assert.False(provider.Supports(Folder(externalId: _identity.GetSlotFolderExternalId(_fixture.Scope, "trending")))); // dossier fixe
        Assert.False(provider.Supports(Folder(providerKey: OdyseeConstants.ChannelName)));                     // clé des vidéos
        Assert.False(provider.Supports(Folder(channel: Guid.NewGuid())));                                       // autre canal
        Assert.True(provider.Supports(Folder(externalId: _identity.GetSlotFolderExternalId(_fixture.Scope, Jellyfin.Plugin.Odysee.Domain.ItemIdentity.SubscriptionFolderKey(channelId))))); // « Subscriptions » sub-folder (v0.3.0)

        _thumbnails.Remember(channelId, "https://" + OriginHost + "/avatar.png");
        _respond = _ => Image(ImageBuilders.Png(390, 220));
        var image = await provider.GetImage(Folder(), ImageType.Primary, CancellationToken.None);
        Assert.True(image.HasImage);
        Assert.StartsWith("https://thumbnails.odycdn.com/optimize/", Assert.Single(_requested), StringComparison.Ordinal);
        Assert.Empty(_queries);
    }
}
