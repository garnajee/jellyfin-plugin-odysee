using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.Images;

/// <summary>Issue d'une récupération d'image.</summary>
public enum ImageFetchStatus
{
    /// <summary>Image récupérée et validée.</summary>
    Success = 0,

    /// <summary>URL refusée (schéma, port, forme, hôte littéral...).</summary>
    InvalidUrl,

    /// <summary>Adresse refusée par la politique d'adresses.</summary>
    ForbiddenAddress,

    /// <summary>Trop de redirections.</summary>
    TooManyRedirects,

    /// <summary>Statut HTTP autre que 200 (hors redirection).</summary>
    BadStatus,

    /// <summary>Type de contenu non autorisé.</summary>
    BadContentType,

    /// <summary>Réponse supérieure à la taille maximale.</summary>
    TooLarge,

    /// <summary>Octets magiques incohérents, dimensions hors bornes ou illisibles, GIF trop long.</summary>
    BadImage,

    /// <summary>Délai total dépassé.</summary>
    Timeout,

    /// <summary>Erreur réseau.</summary>
    NetworkError,
}

/// <summary>Résultat d'une récupération d'image.</summary>
/// <param name="Status">Issue.</param>
/// <param name="Content">Octets de l'image (vide si échec).</param>
/// <param name="ContentType">Type MIME validé (null si échec).</param>
/// <param name="Width">Largeur lue dans l'en-tête.</param>
/// <param name="Height">Hauteur lue dans l'en-tête.</param>
public sealed record ImageFetchResult(ImageFetchStatus Status, ReadOnlyMemory<byte> Content, string? ContentType, long Width, long Height)
{
    /// <summary>Gets a value indicating whether la récupération a réussi.</summary>
    public bool IsSuccess => Status == ImageFetchStatus.Success;

    internal static ImageFetchResult Fail(ImageFetchStatus status) => new(status, ReadOnlyMemory<byte>.Empty, null, 0, 0);
}

/// <summary>
/// Récupérateur d'images anti-SSRF (ADR-005 §2, correctif E1). Une seule instance, un seul <see cref="HttpClient"/>
/// construit sur un <see cref="SocketsHttpHandler"/> dédié (pas d'<c>IHttpClientFactory</c> : sa journalisation
/// écrirait l'URL complète). Aucun repli direct : l'appelant décide quelle URL lui confier (RS-F2).
/// </summary>
public sealed class SafeImageFetcher : IDisposable
{
    /// <summary>Longueur maximale d'URL.</summary>
    public const int MaxUrlLength = 2048;

    /// <summary>Taille maximale de la réponse : 5 Mio.</summary>
    public const int MaxBytes = 5 * 1024 * 1024;

    /// <summary>Nombre maximal de redirections suivies manuellement.</summary>
    public const int MaxRedirects = 2;

    /// <summary>Téléchargements simultanés.</summary>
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
    /// <param name="logger">Journal.</param>
    /// <param name="metrics">Statistiques.</param>
    public SafeImageFetcher(ILogger<SafeImageFetcher> logger, PluginMetrics metrics)
        : this(logger, metrics, null, null, null, null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="SafeImageFetcher"/> class (tests : résolveur, connecteur, délai
    /// ou gestionnaire HTTP injectés).
    /// </summary>
    /// <param name="logger">Journal.</param>
    /// <param name="metrics">Statistiques (facultatif).</param>
    /// <param name="handler">Gestionnaire HTTP complet (null = <see cref="SocketsHttpHandler"/> sûr).</param>
    /// <param name="resolver">Résolveur DNS (null = système).</param>
    /// <param name="connector">Connecteur TCP (null = système).</param>
    /// <param name="timeout">Délai total (null = 10 s).</param>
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
#pragma warning disable CA2000 // Le gestionnaire appartient au HttpClient (disposeHandler: true).
        handler ??= CreateHandler(resolver ?? SafeConnector.SystemResolver, connector ?? SafeConnector.SystemConnector);
#pragma warning restore CA2000
        _client = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>
    /// Vérifie la forme d'une URL, sans réseau (ADR-005 §2).
    /// </summary>
    /// <param name="url">URL candidate.</param>
    /// <param name="uri">URL analysée si elle est acceptée.</param>
    /// <returns>Vrai si l'URL est acceptable.</returns>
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
    /// Télécharge et valide une image.
    /// </summary>
    /// <param name="url">URL absolue en https.</param>
    /// <param name="cancellationToken">Annulation par l'appelant (propagée).</param>
    /// <returns>Le résultat ; jamais d'exception pour un refus ou une erreur réseau.</returns>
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
                // HTTP/3 (QUIC) ne passe pas par ConnectCallback : on plafonne à HTTP/2 (ADR-005 §2).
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
        // Refus en Debug : hôte et raison seulement, jamais l'URL complète (ADR-005 §2, Journal).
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
