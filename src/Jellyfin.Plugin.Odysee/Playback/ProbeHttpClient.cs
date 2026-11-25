using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.Odysee.Playback;

/// <summary>
/// HTTP client for the MP4 probe (ADR-003 §5): follows no redirect, reads at most the requested length (the rest
/// of the response is abandoned), HTTP/2 at most. Dedicated client rather than <c>IHttpClientFactory</c>: the factory's logging
/// would write the signed URL in clear. The handler is supplied by the composition root (connection
/// restricted to public addresses on port 443, like the image fetcher).
/// </summary>
public sealed class ProbeHttpClient : IDisposable
{
    private readonly HttpClient _client;

    /// <summary>
    /// Initializes a new instance of the <see cref="ProbeHttpClient"/> class.
    /// </summary>
    /// <param name="handler">HTTP handler (no redirect).</param>
    public ProbeHttpClient(HttpMessageHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _client = new HttpClient(handler, disposeHandler: true) { Timeout = TimeSpan.FromSeconds(15) };
    }

    /// <summary>
    /// Bounded Range read on the signed URL.
    /// </summary>
    /// <param name="url">Signed URL (never logged).</param>
    /// <returns>The reader.</returns>
    public RangeReader For(Uri url)
    {
        ArgumentNullException.ThrowIfNull(url);
        return async (offset, length, cancellationToken) =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url)
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            };
            request.Headers.UserAgent.ParseAdd(OdyseeConstants.UserAgent);
            request.Headers.Range = new RangeHeaderValue(offset, offset + length - 1);
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            if (response.StatusCode != HttpStatusCode.PartialContent)
            {
                return new RangeReadResult(status, null, null, Array.Empty<byte>());
            }

            var range = response.Content.Headers.ContentRange;
            var buffer = new byte[length];
            var read = 0;
            var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                while (read < length)
                {
                    var n = await stream.ReadAsync(buffer.AsMemory(read, length - read), cancellationToken).ConfigureAwait(false);
                    if (n == 0)
                    {
                        break;
                    }

                    read += n;
                }
            }

            return new RangeReadResult(status, range?.From, range?.Length, read == length ? buffer : buffer[..read]);
        };
    }

    /// <inheritdoc />
    public void Dispose() => _client.Dispose();
}
