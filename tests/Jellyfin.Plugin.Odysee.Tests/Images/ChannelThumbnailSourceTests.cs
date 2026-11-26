using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Caching;
using Jellyfin.Plugin.Odysee.Diagnostics;
using Jellyfin.Plugin.Odysee.Images;
using Jellyfin.Plugin.Odysee.Odysee.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Images;

/// <summary>
/// v0.4.2: square channel thumbnail of the channel playlists: resizer only, disk cache, never the publisher host, and
/// never an Odysee API call (the URL must come from the channel search).
/// </summary>
public sealed class ChannelThumbnailSourceTests : IDisposable
{
    private const string OriginHost = "thumbs.hostile.invalid";
    private static readonly string ChannelId = new('c', 40);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "odysee-chthumb-" + Guid.NewGuid().ToString("N"));
    private readonly FixedTimeProvider _time = new(Claims.Now);
    private readonly BoundedMemoryCache _memory;
    private readonly ThumbnailUrlCache _thumbnails;
    private readonly DiskCache _disk;
    private readonly List<string> _requested = [];
    private Func<HttpRequestMessage, HttpResponseMessage> _respond = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError);
    private SafeImageFetcher? _fetcher;

    public ChannelThumbnailSourceTests()
    {
        _memory = new BoundedMemoryCache(timeProvider: _time);
        _thumbnails = new ThumbnailUrlCache(_memory);
        _disk = new DiskCache(_root, 100_000_000, NullLogger<DiskCache>.Instance, _time);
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

    private ChannelThumbnailSource Create(FakeSettings? settings = null)
    {
        var handler = new FakeHttpMessageHandler((request, _) =>
        {
            _requested.Add(request.RequestUri!.AbsoluteUri);
            return _respond(request);
        });
        _fetcher = new SafeImageFetcher(NullLogger<SafeImageFetcher>.Instance, new PluginMetrics(), handler, null, null, null);
        return new ChannelThumbnailSource(_thumbnails, new OdyseeThumbnailUrlBuilder(), _fetcher, _disk, NullLogger<ChannelThumbnailSource>.Instance, settings);
    }

    private static HttpResponseMessage Image(byte[] body, string type = "image/png")
    {
        var content = new ByteArrayContent(body);
        content.Headers.TryAddWithoutValidation("Content-Type", type);
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    [Fact]
    public async Task KnownUrl_AsksOnlyTheResizer_ForASquare_AndCachesIt()
    {
        _thumbnails.Remember(ChannelId, "https://" + OriginHost + "/avatar.png");
        _respond = _ => Image(ImageBuilders.Png(300, 300));
        var source = Create();

        var first = await source.GetAsync(ChannelId, CancellationToken.None);
        var second = await source.GetAsync(ChannelId, CancellationToken.None);

        Assert.NotNull(first);
        Assert.Equal("image/png", first!.ContentType);
        Assert.NotNull(second);
        var url = Assert.Single(_requested); // the second one comes from the disk cache
        Assert.StartsWith("https://thumbnails.odycdn.com/optimize/s:300:300/quality:85/plain/https://" + OriginHost, url, StringComparison.Ordinal);
        Assert.Equal(1, _disk.Stats().ImageEntries);
    }

    [Fact]
    public async Task UnknownUrl_GivesNoImage_WithoutAnyRequest()
    {
        var source = Create();

        Assert.Null(await source.GetAsync(ChannelId, CancellationToken.None));
        Assert.Null(await source.GetAsync(string.Empty, CancellationToken.None));
        Assert.Empty(_requested); // no resizer request, and no catalog to fall back to (no Odysee API call)
    }

    [Fact]
    public async Task ResizerFailure_GivesNoImage_NeverCallsThePublisherHost_AndIsNotCached()
    {
        _thumbnails.Remember(ChannelId, "https://" + OriginHost + "/avatar.png");
        var source = Create();

        Assert.Null(await source.GetAsync(ChannelId, CancellationToken.None));
        Assert.Null(await source.GetAsync(ChannelId, CancellationToken.None));

        Assert.Equal(2, _requested.Count); // a failure is not cached
        Assert.DoesNotContain(_requested, r => new Uri(r).Host == OriginHost);
        Assert.Equal(0, _disk.Stats().Entries);
    }

    [Fact]
    public async Task NotAnImage_IsRefused()
    {
        _thumbnails.Remember(ChannelId, "https://" + OriginHost + "/avatar.png");
        _respond = _ => Image("<html>"u8.ToArray(), "text/html");
        var source = Create();

        Assert.Null(await source.GetAsync(ChannelId, CancellationToken.None));
        Assert.Equal(0, _disk.Stats().Entries);
    }

    [Theory]
    [InlineData("http://thumbs.hostile.invalid/a.png")]
    [InlineData("https://127.0.0.1/a.png")]
    [InlineData("not a url")]
    public async Task UnacceptableSourceUrl_MakesNoRequest(string url)
    {
        _thumbnails.Remember(ChannelId, url);
        var source = Create();

        Assert.Null(await source.GetAsync(ChannelId, CancellationToken.None));
        Assert.Empty(_requested);
    }

    [Fact]
    public async Task MasterSwitchOff_GivesNoImage()
    {
        _thumbnails.Remember(ChannelId, "https://" + OriginHost + "/avatar.png");
        _respond = _ => Image(ImageBuilders.Png(300, 300));
        var source = Create(new FakeSettings { Enabled = false });

        Assert.Null(await source.GetAsync(ChannelId, CancellationToken.None));
        Assert.Empty(_requested);
    }
}
