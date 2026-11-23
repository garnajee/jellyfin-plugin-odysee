using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Diagnostics;
using Jellyfin.Plugin.Odysee.Images;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Images;

/// <summary>ADR-005 V2, V2 bis, V2 quater : récupérateur anti-SSRF, sans Internet.</summary>
public sealed class SafeImageFetcherTests : IDisposable
{
    private static readonly IPAddress _public = IPAddress.Parse("93.184.216.34");

    private readonly List<IPAddress> _connected = [];
    private readonly List<string> _resolved = [];
    private readonly Dictionary<string, Queue<IPAddress[]>> _dns = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<SafeImageFetcher> _fetchers = [];

    public void Dispose()
    {
        foreach (var fetcher in _fetchers)
        {
            fetcher.Dispose();
        }
    }

    [Theory]
    [InlineData("https://cdn.example.com/a.png", true)]
    [InlineData("https://cdn.example.com:443/a.png", true)]
    [InlineData("http://cdn.example.com/a.png", false)]
    [InlineData("ftp://cdn.example.com/a.png", false)]
    [InlineData("https://cdn.example.com:8443/a.png", false)]
    [InlineData("https://user:pass@cdn.example.com/a.png", false)]
    [InlineData("https://user@cdn.example.com/a.png", false)]
    [InlineData("https://10.0.0.1/a.png", false)]
    [InlineData("https://8.8.8.8/a.png", false)]
    [InlineData("https://[::1]/a.png", false)]
    [InlineData("https://[2606:4700::1111]/a.png", false)]
    [InlineData("https://2130706433/a.png", false)]
    [InlineData("https://cdn.example.com/a|b.png", false)]
    [InlineData("https://cdn.example.com/a\u0001.png", false)]
    [InlineData("/relative.png", false)]
    [InlineData("", false)]
    public void TryValidateUrl_Table(string url, bool expected)
        => Assert.Equal(expected, SafeImageFetcher.TryValidateUrl(url, out _));

    [Fact]
    public void TryValidateUrl_RefusesTooLongUrl()
    {
        var ok = "https://cdn.example.com/" + new string('a', SafeImageFetcher.MaxUrlLength - 24);
        Assert.Equal(SafeImageFetcher.MaxUrlLength, ok.Length);
        Assert.True(SafeImageFetcher.TryValidateUrl(ok, out _));
        Assert.False(SafeImageFetcher.TryValidateUrl(ok + "a", out _));
        Assert.False(SafeImageFetcher.TryValidateUrl(null, out _));
    }

    [Fact]
    public async Task Success_ReturnsValidatedImage_AndConnectsToValidatedAddress()
    {
        var png = ImageBuilders.Png(390, 220);
        var fetcher = Create(_ => Respond("image/png", png));
        var result = await fetcher.FetchAsync("https://cdn.example.com/a.png", CancellationToken.None);
        Assert.True(result.IsSuccess);
        Assert.Equal("image/png", result.ContentType);
        Assert.Equal(390, result.Width);
        Assert.Equal(png, result.Content.ToArray());
        Assert.Equal([_public], _connected);
    }

    [Fact]
    public async Task IpLiteralUrl_IsRefusedWithoutAnyRequest()
    {
        var metrics = new PluginMetrics();
        var fetcher = Create(_ => throw new InvalidOperationException("must not be reached"), metrics: metrics);
        var result = await fetcher.FetchAsync("https://10.0.0.1/a.png", CancellationToken.None);
        Assert.Equal(ImageFetchStatus.InvalidUrl, result.Status);
        Assert.Empty(_resolved);
        Assert.Equal(1, metrics.Snapshot().Counters[PluginCounter.ThumbnailsRefusedBySsrfPolicy]);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.0.0.5")]
    [InlineData("169.254.169.254")]
    [InlineData("192.168.1.1")]
    [InlineData("::1")]
    [InlineData("fd00::1")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("64:ff9b::a00:1")]
    public async Task HostResolvingToForbiddenAddress_IsRefused_AndNeverConnected(string address)
    {
        Dns("evil.example.com", IPAddress.Parse(address));
        var fetcher = Create(_ => Respond("image/png", ImageBuilders.Png(10, 10)));
        var result = await fetcher.FetchAsync("https://evil.example.com/a.png", CancellationToken.None);
        Assert.Equal(ImageFetchStatus.ForbiddenAddress, result.Status);
        Assert.Empty(_connected);
    }

    [Fact]
    public async Task HostMixingPublicAndPrivateAddresses_IsRefusedAsAWhole()
    {
        Dns("mixed.example.com", _public, IPAddress.Parse("10.0.0.5"));
        var fetcher = Create(_ => Respond("image/png", ImageBuilders.Png(10, 10)));
        var result = await fetcher.FetchAsync("https://mixed.example.com/a.png", CancellationToken.None);
        Assert.Equal(ImageFetchStatus.ForbiddenAddress, result.Status);
        Assert.Empty(_connected);
    }

    [Fact]
    public async Task DnsRebinding_PublicThenPrivate_ConnectsOnlyToTheValidatedAddress()
    {
        // Première résolution : publique ; la seconde (qui n'a jamais lieu pour la même connexion) serait privée.
        Dns("rebind.example.com", _public);
        Dns("rebind.example.com", IPAddress.Parse("127.0.0.1"));
        var fetcher = Create(_ => Respond("image/png", ImageBuilders.Png(10, 10)));

        var first = await fetcher.FetchAsync("https://rebind.example.com/a.png", CancellationToken.None);
        Assert.True(first.IsSuccess);
        Assert.Single(_resolved); // une seule résolution par connexion
        Assert.Equal([_public], _connected); // et la connexion va à l'adresse validée

        // Une nouvelle connexion résout à nouveau : désormais privée, donc refusée.
        var second = await fetcher.FetchAsync("https://rebind.example.com/a.png", CancellationToken.None);
        Assert.Equal(ImageFetchStatus.ForbiddenAddress, second.Status);
        Assert.Equal([_public], _connected);
    }

    [Fact]
    public async Task Redirect_Relative_IsFollowed_ThenRevalidated()
    {
        var png = ImageBuilders.Png(10, 10);
        var fetcher = Create(request => request.RequestUri!.AbsolutePath == "/a.png"
            ? Redirect("/b.png")
            : Respond("image/png", png));
        var result = await fetcher.FetchAsync("https://cdn.example.com/a.png", CancellationToken.None);
        Assert.True(result.IsSuccess);
    }

    [Theory]
    [InlineData("https://10.0.0.1/a.png")]
    [InlineData("https://[::1]/a.png")]
    [InlineData("http://cdn.example.com/a.png")]
    [InlineData("https://cdn.example.com:8080/a.png")]
    [InlineData("https://user:pw@cdn.example.com/a.png")]
    public async Task Redirect_ToForbiddenUrl_IsRefused(string location)
    {
        var fetcher = Create(_ => Redirect(location));
        var result = await fetcher.FetchAsync("https://cdn.example.com/a.png", CancellationToken.None);
        Assert.Equal(ImageFetchStatus.InvalidUrl, result.Status);
    }

    [Fact]
    public async Task Redirect_ToNameResolvingToLoopback_IsRefusedAtConnect()
    {
        Dns("internal.example.com", IPAddress.Parse("127.0.0.1"));
        var fetcher = Create(request => request.RequestUri!.Host == "cdn.example.com"
            ? Redirect("https://internal.example.com/secret.png")
            : Respond("image/png", ImageBuilders.Png(10, 10)));
        var result = await fetcher.FetchAsync("https://cdn.example.com/a.png", CancellationToken.None);
        Assert.Equal(ImageFetchStatus.ForbiddenAddress, result.Status);
        Assert.Equal([_public], _connected); // seule la première connexion (publique) a eu lieu
    }

    [Fact]
    public async Task Redirects_AreBoundedToTwo()
    {
        var calls = 0;
        var png = ImageBuilders.Png(10, 10);
        var twoRedirects = Create(_ => ++calls <= 2 ? Redirect("/next.png") : Respond("image/png", png));
        Assert.True((await twoRedirects.FetchAsync("https://cdn.example.com/a.png", CancellationToken.None)).IsSuccess);
        Assert.Equal(3, calls);

        var endless = Create(_ => Redirect("/again.png"));
        var result = await endless.FetchAsync("https://cdn.example.com/a.png", CancellationToken.None);
        Assert.Equal(ImageFetchStatus.TooManyRedirects, result.Status);
    }

    [Fact]
    public async Task Redirect_WithoutLocation_IsABadStatus()
    {
        var fetcher = Create(_ => new HttpResponseMessage(HttpStatusCode.Found));
        Assert.Equal(ImageFetchStatus.BadStatus, (await fetcher.FetchAsync("https://cdn.example.com/a.png", CancellationToken.None)).Status);
    }

    [Fact]
    public async Task BodyOver5MiB_WithContentLength_IsRefused()
    {
        var fetcher = Create(_ => Respond("image/png", new byte[SafeImageFetcher.MaxBytes + 1]));
        Assert.Equal(ImageFetchStatus.TooLarge, (await fetcher.FetchAsync("https://cdn.example.com/a.png", CancellationToken.None)).Status);
    }

    [Fact]
    public async Task BodyOver5MiB_WithoutContentLength_IsCutOff()
    {
        var png = ImageBuilders.Png(10, 10);
        var fetcher = Create(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new NoLengthContent("image/png", png, SafeImageFetcher.MaxBytes + 1024),
        });
        Assert.Equal(ImageFetchStatus.TooLarge, (await fetcher.FetchAsync("https://cdn.example.com/a.png", CancellationToken.None)).Status);
    }

    [Theory]
    [InlineData("text/html")]
    [InlineData("image/svg+xml")]
    [InlineData("application/octet-stream")]
    [InlineData("image/jpg")]
    [InlineData("image/bmp")]
    public async Task WrongContentType_IsRefused(string contentType)
    {
        var fetcher = Create(_ => Respond(contentType, ImageBuilders.Png(10, 10)));
        Assert.Equal(ImageFetchStatus.BadContentType, (await fetcher.FetchAsync("https://cdn.example.com/a.png", CancellationToken.None)).Status);
    }

    [Fact]
    public async Task ResponseWithoutContentType_IsRefused()
    {
        var fetcher = Create(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(ImageBuilders.Png(10, 10)) });
        Assert.Equal(ImageFetchStatus.BadContentType, (await fetcher.FetchAsync("https://cdn.example.com/a.png", CancellationToken.None)).Status);
    }

    [Fact]
    public async Task ForgedMagicBytes_AreRefused()
    {
        var html = System.Text.Encoding.ASCII.GetBytes("<html><script>alert(1)</script></html>");
        var forged = Create(_ => Respond("image/png", html));
        Assert.Equal(ImageFetchStatus.BadImage, (await forged.FetchAsync("https://cdn.example.com/a.png", CancellationToken.None)).Status);

        // Type annoncé PNG mais octets JPEG : incohérent.
        var mismatch = Create(_ => Respond("image/png", ImageBuilders.Jpeg(10, 10)));
        Assert.Equal(ImageFetchStatus.BadImage, (await mismatch.FetchAsync("https://cdn.example.com/a.png", CancellationToken.None)).Status);
    }

    [Fact]
    public async Task PngBomb_IsRefused()
    {
        var fetcher = Create(_ => Respond("image/png", ImageBuilders.Png(30000, 30000)));
        Assert.Equal(ImageFetchStatus.BadImage, (await fetcher.FetchAsync("https://cdn.example.com/a.png", CancellationToken.None)).Status);
    }

    [Fact]
    public async Task GifWith101Frames_IsRefused_AndWebPAndJpegAreAcceptedWithinBounds()
    {
        var gif = ImageBuilders.Gif(10, 10, Enumerable.Repeat(((ushort)10, (ushort)10), 101).ToList());
        var tooMany = Create(_ => Respond("image/gif", gif));
        Assert.Equal(ImageFetchStatus.BadImage, (await tooMany.FetchAsync("https://cdn.example.com/a.gif", CancellationToken.None)).Status);

        var webp = Create(_ => Respond("image/webp", ImageBuilders.WebPExtended(390, 220)));
        Assert.True((await webp.FetchAsync("https://cdn.example.com/a.webp", CancellationToken.None)).IsSuccess);
        var jpeg = Create(_ => Respond("IMAGE/JPEG", ImageBuilders.Jpeg(1920, 1080)));
        Assert.True((await jpeg.FetchAsync("https://cdn.example.com/a.jpg", CancellationToken.None)).IsSuccess);
    }

    [Fact]
    public async Task NonOkStatus_IsRefused()
    {
        var fetcher = Create(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        Assert.Equal(ImageFetchStatus.BadStatus, (await fetcher.FetchAsync("https://cdn.example.com/a.png", CancellationToken.None)).Status);
        var partial = Create(_ => new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(ImageBuilders.Png(10, 10)) });
        Assert.Equal(ImageFetchStatus.BadStatus, (await partial.FetchAsync("https://cdn.example.com/a.png", CancellationToken.None)).Status);
    }

    [Fact]
    public async Task SlowServer_TimesOut()
    {
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> slow = async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        };
        var fetcher = Create(_ => throw new InvalidOperationException(), asyncHandler: slow, timeout: TimeSpan.FromMilliseconds(200));
        Assert.Equal(ImageFetchStatus.Timeout, (await fetcher.FetchAsync("https://cdn.example.com/a.png", CancellationToken.None)).Status);
    }

    [Fact]
    public async Task CallerCancellation_Propagates()
    {
        using var cts = new CancellationTokenSource();
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> cancelling = async (_, ct) =>
        {
            await cts.CancelAsync();
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        };
        var fetcher = Create(_ => throw new InvalidOperationException(), asyncHandler: cancelling);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fetcher.FetchAsync("https://cdn.example.com/a.png", cts.Token));
    }

    [Fact]
    public async Task NetworkFailure_IsReportedWithoutException()
    {
        var fetcher = Create(_ => throw new HttpRequestException("boom"));
        Assert.Equal(ImageFetchStatus.NetworkError, (await fetcher.FetchAsync("https://cdn.example.com/a.png", CancellationToken.None)).Status);
    }

    [Fact]
    public async Task RealHandler_RefusesLoopbackBeforeAnyConnection()
    {
        // Gestionnaire réel (SocketsHttpHandler + ConnectCallback), résolveur et connecteur factices.
        var connections = 0;
        var fetcher = Track(new SafeImageFetcher(
            NullLogger<SafeImageFetcher>.Instance,
            null,
            null,
            (_, _) => Task.FromResult(new[] { IPAddress.Parse("127.0.0.1") }),
            (_, _, _) =>
            {
                connections++;
                throw new IOException("must not connect");
            },
            null));
        var result = await fetcher.FetchAsync("https://trap.example.com/a.png", CancellationToken.None);
        Assert.Equal(ImageFetchStatus.ForbiddenAddress, result.Status);
        Assert.Equal(0, connections);
    }

    [Fact]
    public async Task RealHandler_ConnectsToTheValidatedAddress_NotToAnotherResolution()
    {
        var resolutions = 0;
        IPAddress? connectedTo = null;
        var connectedPort = 0;
        var fetcher = Track(new SafeImageFetcher(
            NullLogger<SafeImageFetcher>.Instance,
            null,
            null,
            (_, _) =>
            {
                resolutions++;
                return Task.FromResult(new[] { _public });
            },
            (address, port, _) =>
            {
                connectedTo = address;
                connectedPort = port;
                throw new IOException("refused by the test server");
            },
            null));
        var result = await fetcher.FetchAsync("https://cdn.example.com/a.png", CancellationToken.None);
        Assert.Equal(ImageFetchStatus.NetworkError, result.Status);
        Assert.Equal(1, resolutions);
        Assert.Equal(_public, connectedTo);
        Assert.Equal(443, connectedPort);
    }

    [Fact]
    public void RealHandler_IsConfiguredWithoutProxyRedirectOrCookies()
    {
        // Le gestionnaire réel du récupérateur (même fabrique que le constructeur public), résolveur et connecteur factices.
        using var handler = SafeImageFetcher.CreateHandler(
            (_, _) => Task.FromResult(new[] { _public }),
            (_, _, _) => throw new IOException("no network"));
        Assert.False(handler.UseProxy);
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseCookies);
        Assert.Equal(DecompressionMethods.None, handler.AutomaticDecompression);
        Assert.NotNull(handler.ConnectCallback);
    }

    [Fact]
    public async Task RealHandler_FullFlow_RefusesLoopbackThenConnectsOnce_WithoutNetwork()
    {
        var resolutions = 0;
        var connections = new List<(IPAddress Address, int Port)>();
        var targets = new Queue<IPAddress>([IPAddress.Loopback, _public]);
        var fetcher = Track(new SafeImageFetcher(
            NullLogger<SafeImageFetcher>.Instance,
            null,
            null,
            (_, _) =>
            {
                resolutions++;
                return Task.FromResult(new[] { targets.Dequeue() });
            },
            (address, port, _) =>
            {
                connections.Add((address, port));
                throw new IOException("refused by the test server");
            },
            null));

        var loopback = await fetcher.FetchAsync("https://a.example.com/a.png", CancellationToken.None);
        Assert.Equal(ImageFetchStatus.ForbiddenAddress, loopback.Status);
        Assert.Empty(connections);

        var valid = await fetcher.FetchAsync("https://b.example.com/a.png", CancellationToken.None);
        Assert.Equal(ImageFetchStatus.NetworkError, valid.Status);
        Assert.Equal(2, resolutions); // une seule résolution par tentative de connexion
        Assert.Equal([(_public, 443)], connections);
    }

    [Fact]
    public async Task Request_IsPinnedToHttp2OrLower()
    {
        HttpRequestMessage? seen = null;
        var fetcher = Create(request =>
        {
            seen = request;
            return Respond("image/png", ImageBuilders.Png(10, 10));
        });
        Assert.True((await fetcher.FetchAsync("https://cdn.example.com/a.png", CancellationToken.None)).IsSuccess);
        Assert.Equal(HttpVersion.Version20, seen!.Version);
        Assert.Equal(HttpVersionPolicy.RequestVersionOrLower, seen.VersionPolicy);
    }

    [Fact]
    public async Task RealHandler_WithSystemResolver_RefusesLocalhost()
    {
        // Aucun accès Internet nécessaire : « localhost » se résout localement vers une adresse de bouclage.
        var fetcher = Track(new SafeImageFetcher(NullLogger<SafeImageFetcher>.Instance, null, null, null, null, null));
        var result = await fetcher.FetchAsync("https://localhost/a.png", CancellationToken.None);
        Assert.Contains(result.Status, new[] { ImageFetchStatus.ForbiddenAddress, ImageFetchStatus.NetworkError });
        Assert.False(result.IsSuccess);
    }

    [Fact]
    public async Task SafeConnector_RefusesWrongPortAndIpLiteral()
    {
        HostResolver resolver = (_, _) => Task.FromResult(new[] { _public });
        TcpConnector connector = (_, _, _) => Task.FromResult<Stream>(new MemoryStream());
        await Assert.ThrowsAsync<SsrfRefusedException>(() => SafeConnector.ConnectAsync("cdn.example.com", 80, resolver, connector, CancellationToken.None));
        await Assert.ThrowsAsync<SsrfRefusedException>(() => SafeConnector.ConnectAsync("8.8.8.8", 443, resolver, connector, CancellationToken.None));
        await Assert.ThrowsAsync<SsrfRefusedException>(() => SafeConnector.ConnectAsync("empty.example.com", 443, (_, _) => Task.FromResult(Array.Empty<IPAddress>()), connector, CancellationToken.None));
    }

    private static HttpResponseMessage Respond(string contentType, byte[] body)
    {
        var content = new ByteArrayContent(body);
        content.Headers.TryAddWithoutValidation("Content-Type", contentType);
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private static HttpResponseMessage Redirect(string location)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Found);
        response.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
        return response;
    }

    private void Dns(string host, params IPAddress[] addresses)
    {
        if (!_dns.TryGetValue(host, out var queue))
        {
            _dns[host] = queue = new Queue<IPAddress[]>();
        }

        queue.Enqueue(addresses);
    }

    private SafeImageFetcher Track(SafeImageFetcher fetcher)
    {
        _fetchers.Add(fetcher);
        return fetcher;
    }

    /// <summary>
    /// Fabrique un récupérateur dont le gestionnaire joue le rôle du <c>SocketsHttpHandler</c> : pour chaque requête,
    /// il exécute d'abord la même logique de connexion que le <c>ConnectCallback</c> (résolution, politique, connexion).
    /// </summary>
    private SafeImageFetcher Create(
        Func<HttpRequestMessage, HttpResponseMessage> respond,
        PluginMetrics? metrics = null,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? asyncHandler = null,
        TimeSpan? timeout = null)
    {
        HostResolver resolver = (host, _) =>
        {
            _resolved.Add(host);
            if (_dns.TryGetValue(host, out var queue) && queue.Count > 0)
            {
                return Task.FromResult(queue.Dequeue());
            }

            return Task.FromResult(new[] { _public });
        };
        TcpConnector connector = (address, _, _) =>
        {
            _connected.Add(address);
            return Task.FromResult<Stream>(new MemoryStream());
        };
        var handler = new DelegateHandler(async (request, ct) =>
        {
            await SafeConnector.ConnectAsync(request.RequestUri!.Host, request.RequestUri.Port, resolver, connector, ct);
            return asyncHandler is null ? respond(request) : await asyncHandler(request, ct);
        });
        return Track(new SafeImageFetcher(NullLogger<SafeImageFetcher>.Instance, metrics, handler, resolver, connector, timeout));
    }

    private sealed class DelegateHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _send;

        public DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) => _send = send;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => _send(request, cancellationToken);
    }

    /// <summary>Contenu sans Content-Length (transfert segmenté) : en-tête valide puis remplissage.</summary>
    private sealed class NoLengthContent : HttpContent
    {
        private readonly byte[] _head;
        private readonly int _total;

        public NoLengthContent(string contentType, byte[] head, int total)
        {
            _head = head;
            _total = total;
            Headers.TryAddWithoutValidation("Content-Type", contentType);
        }

        protected override async Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context)
        {
            await stream.WriteAsync(_head);
            await stream.WriteAsync(new byte[_total - _head.Length]);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
