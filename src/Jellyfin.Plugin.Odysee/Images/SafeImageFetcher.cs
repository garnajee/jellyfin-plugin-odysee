using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.Images;

/// <summary>Outcome of an image fetch.</summary>
public enum ImageFetchStatus
{
    /// <summary>Image fetched and validated.</summary>
    Success = 0,

    /// <summary>URL refused (scheme, port, shape, literal host...).</summary>
    InvalidUrl,

    /// <summary>Address refused by the address policy.</summary>
    ForbiddenAddress,

    /// <summary>Too many redirects.</summary>
    TooManyRedirects,

    /// <summary>HTTP status other than 200 (outside redirects).</summary>
    BadStatus,

    /// <summary>Content type not allowed.</summary>
    BadContentType,

    /// <summary>Response larger than the maximum size.</summary>
    TooLarge,

    /// <summary>Inconsistent magic bytes, dimensions out of bounds or unreadable, GIF too long.</summary>
    BadImage,

    /// <summary>Total timeout exceeded.</summary>
    Timeout,

    /// <summary>Network error.</summary>
    NetworkError,
}

/// <summary>Result of an image fetch.</summary>
/// <param name="Status">Outcome.</param>
/// <param name="Content">Image bytes (empty on failure).</param>
/// <param name="ContentType">Validated MIME type (null on failure).</param>
/// <param name="Width">Width read from the header.</param>
/// <param name="Height">Height read from the header.</param>
public sealed record ImageFetchResult(ImageFetchStatus Status, ReadOnlyMemory<byte> Content, string? ContentType, long Width, long Height)
{
    /// <summary>Gets a value indicating whether the fetch succeeded.</summary>
    public bool IsSuccess => Status == ImageFetchStatus.Success;

    internal static ImageFetchResult Fail(ImageFetchStatus status) => new(status, ReadOnlyMemory<byte>.Empty, null, 0, 0);
}

/// <summary>
/// Anti-SSRF image fetcher (ADR-005 §2, fix E1). A single instance, a single <see cref="HttpClient"/>
/// built on a dedicated <see cref="SocketsHttpHandler"/> (no <c>IHttpClientFactory</c>: its logging
/// would write the full URL). No direct fallback: the caller decides which URL to entrust to it (RS-F2).
/// </summary>
public sealed class SafeImageFetcher : IDisposable
{
    /// <summary>Maximum URL length.</summary>
    public const int MaxUrlLength = 2048;

    /// <summary>Maximum response size: 5 MiB.</summary>
    public const int MaxBytes = 5 * 1024 * 1024;

    /// <summary>Maximum number of manually followed redirects.</summary>
    public const int MaxRedirects = 2;

    /// <summary>Simultaneous downloads.</summary>
    public const int MaxConcurrency = 4;

    private static readonly TimeSpan _defaultTimeout = TimeSpan.FromSeconds(10);

    private readonly HttpClient _client;
    private readonly ILogger<SafeImageFetcher> _logger;
    private readonly PluginMetrics? _metrics;
    private readonly TimeSpan _timeout;
    private readonly SemaphoreSlim _concurrency = new(MaxConcurrency, MaxConcurrency);

    /// <summary>
    /// Initializes a new instance of the <see cref="SafeImageFetcher"/> class.
    /// </summary>
    /// <param name="logger">Logger.</param>
    /// <param name="metrics">Statistics.</param>
    public SafeImageFetcher(ILogger<SafeImageFetcher> logger, PluginMetrics metrics)
        : this(logger, metrics, null, null, null, null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="SafeImageFetcher"/> class (tests: resolver, connector, timeout
    /// or HTTP handler injected).
    /// </summary>
    /// <param name="logger">Logger.</param>
    /// <param name="metrics">Statistics (optional).</param>
    /// <param name="handler">Full HTTP handler (null = safe <see cref="SocketsHttpHandler"/>).</param>
    /// <param name="resolver">DNS resolver (null = system).</param>
    /// <param name="connector">TCP connector (null = system).</param>
    /// <param name="timeout">Total timeout (null = 10 s).</param>
    internal SafeImageFetcher(
        ILogger<SafeImageFetcher> logger,
        PluginMetrics? metrics,
        HttpMessageHandler? handler,
        HostResolver? resolver,
        TcpConnector? connector,
        TimeSpan? timeout)
    {
        _logger = logger;
        _metrics = metrics;
        _timeout = timeout ?? _defaultTimeout;
#pragma warning disable CA2000 // The handler belongs to the HttpClient (disposeHandler: true).
        handler ??= CreateHandler(resolver ?? SafeConnector.SystemResolver, connector ?? SafeConnector.SystemConnector);
#pragma warning restore CA2000
        _client = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>
    /// Checks the shape of a URL, without network (ADR-005 §2).
    /// </summary>
    /// <param name="url">Candidate URL.</param>
    /// <param name="uri">Parsed URL if it is accepted.</param>
    /// <returns>True if the URL is acceptable.</returns>
    public static bool TryValidateUrl(string? url, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrEmpty(url) || url.Length > MaxUrlLength)
        {
            return false;
        }

        foreach (var c in url)
        {
            if (c == '|' || c < 0x20 || c == 0x7F)
            {
                return false;
            }
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed))
        {
            return false;
        }

        if (parsed.Scheme != Uri.UriSchemeHttps
            || !string.IsNullOrEmpty(parsed.UserInfo)
            || parsed.Port != SafeConnector.AllowedPort
            || parsed.HostNameType != UriHostNameType.Dns
            || IPAddress.TryParse(parsed.IdnHost, out _))
        {
            return false;
        }

        uri = parsed;
        return true;
    }

    /// <summary>
    /// Downloads and validates an image.
    /// </summary>
    /// <param name="url">Absolute https URL.</param>
    /// <param name="cancellationToken">Cancellation by the caller (propagated).</param>
    /// <returns>The result; never an exception for a refusal or a network error.</returns>
    public async Task<ImageFetchResult> FetchAsync(string url, CancellationToken cancellationToken)
    {
        await _concurrency.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_timeout);
            try
            {
                var result = await FetchCoreAsync(url, timeout.Token).ConfigureAwait(false);
                Record(result.Status);
                return result;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return ImageFetchResult.Fail(ImageFetchStatus.Timeout);
            }
        }
        finally
        {
            _concurrency.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _client.Dispose();
        _concurrency.Dispose();
    }

    internal static SocketsHttpHandler CreateHandler(HostResolver resolver, TcpConnector connector) => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.None,
        PooledConnectionLifetime = TimeSpan.FromMinutes(1),
        ConnectTimeout = TimeSpan.FromSeconds(5),
        MaxResponseHeadersLength = 16,
        ConnectCallback = async (context, ct) =>
            await SafeConnector.ConnectAsync(context.DnsEndPoint.Host, context.DnsEndPoint.Port, resolver, connector, ct).ConfigureAwait(false),
    };

    private static bool IsRedirect(HttpStatusCode status) => status is
        HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
        or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

    private static bool IsRefusal(Exception? exception)
    {
        for (var e = exception; e is not null; e = e.InnerException)
        {
            if (e is SsrfRefusedException)
            {
                return true;
            }

            if (e is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions)
                {
                    if (IsRefusal(inner))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static DetectedImageFormat ExpectedFormat(string? mediaType) => mediaType?.ToLowerInvariant() switch
    {
        "image/jpeg" => DetectedImageFormat.Jpeg,
        "image/png" => DetectedImageFormat.Png,
        "image/webp" => DetectedImageFormat.WebP,
        "image/gif" => DetectedImageFormat.Gif,
        _ => DetectedImageFormat.Unknown,
    };

    private async Task<ImageFetchResult> FetchCoreAsync(string url, CancellationToken cancellationToken)
    {
        if (!TryValidateUrl(url, out var current))
        {
            return Refused(ImageFetchStatus.InvalidUrl, "-", "invalid url");
        }

        for (var redirects = 0; ; redirects++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, current)
            {
                // HTTP/3 (QUIC) does not go through ConnectCallback: capped at HTTP/2 (ADR-005 §2).
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            };
            request.Headers.UserAgent.ParseAdd(OdyseeConstants.UserAgent);
            request.Headers.Accept.ParseAdd("image/webp,image/png,image/jpeg,image/gif");

            HttpResponseMessage response;
            try
            {
                response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or SsrfRefusedException or AggregateException)
            {
                return IsRefusal(ex)
                    ? Refused(ImageFetchStatus.ForbiddenAddress, current.Host, "address or port refused")
                    : Failed(ImageFetchStatus.NetworkError, current.Host, "network error");
            }

            using (response)
            {
                if (IsRedirect(response.StatusCode))
                {
                    var location = response.Headers.Location;
                    if (location is null)
                    {
                        return Failed(ImageFetchStatus.BadStatus, current.Host, "redirect without location");
                    }

                    if (redirects >= MaxRedirects)
                    {
                        return Refused(ImageFetchStatus.TooManyRedirects, current.Host, "too many redirects");
                    }

                    var target = location.IsAbsoluteUri ? location.OriginalString : new Uri(current, location).AbsoluteUri;
                    if (!TryValidateUrl(target, out var next))
                    {
                        return Refused(ImageFetchStatus.InvalidUrl, current.Host, "redirect target refused");
                    }

                    current = next;
                    continue;
                }

                return await ReadResponseAsync(response, current.Host, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task<ImageFetchResult> ReadResponseAsync(HttpResponseMessage response, string host, CancellationToken cancellationToken)
    {
        if (response.StatusCode != HttpStatusCode.OK)
        {
            return Failed(ImageFetchStatus.BadStatus, host, "status not 200");
        }

        var declared = ExpectedFormat(response.Content.Headers.ContentType?.MediaType);
        if (declared == DetectedImageFormat.Unknown)
        {
            return Failed(ImageFetchStatus.BadContentType, host, "content type not allowed");
        }

        if (response.Content.Headers.ContentLength > MaxBytes)
        {
            return Failed(ImageFetchStatus.TooLarge, host, "content length too large");
        }

        byte[] content;
        try
        {
            using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            int read;
            while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > MaxBytes)
                {
                    return Failed(ImageFetchStatus.TooLarge, host, "body too large");
                }

                await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }

            content = buffer.ToArray();
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return Failed(ImageFetchStatus.NetworkError, host, "network error while reading");
        }

        var inspection = ImageHeaderInspector.Inspect(content);
        if (!inspection.Accepted || inspection.Format != declared)
        {
            return Failed(ImageFetchStatus.BadImage, host, inspection.Reason ?? "content type and signature differ");
        }

        return new ImageFetchResult(ImageFetchStatus.Success, content, ImageHeaderInspector.MimeType(inspection.Format), inspection.Width, inspection.Height);
    }

    private ImageFetchResult Refused(ImageFetchStatus status, string host, string reason)
    {
        // Refusal at Debug level: host and reason only, never the full URL (ADR-005 §2, Logging).
        _logger.LogDebug("Image fetch refused for host {Host}: {Reason}", host, reason);
        return ImageFetchResult.Fail(status);
    }

    private ImageFetchResult Failed(ImageFetchStatus status, string host, string reason)
    {
        _logger.LogDebug("Image fetch failed for host {Host}: {Reason}", host, reason);
        return ImageFetchResult.Fail(status);
    }

    private void Record(ImageFetchStatus status)
    {
        if (status is ImageFetchStatus.InvalidUrl or ImageFetchStatus.ForbiddenAddress or ImageFetchStatus.TooManyRedirects)
        {
            _metrics?.Increment(PluginCounter.ThumbnailsRefusedBySsrfPolicy);
        }
    }
}
