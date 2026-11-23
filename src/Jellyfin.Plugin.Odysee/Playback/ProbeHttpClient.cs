using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.Odysee.Playback;

/// <summary>
/// Client HTTP de la sonde MP4 (ADR-003 §5) : ne suit aucune redirection, lit au plus la longueur demandée (le reste
/// de la réponse est abandonné), HTTP/2 au plus. Client dédié plutôt qu'<c>IHttpClientFactory</c> : la journalisation
/// de la fabrique écrirait l'URL signée en clair. Le gestionnaire est fourni par la racine de composition (connexion
/// réservée aux adresses publiques sur le port 443, comme le récupérateur d'images).
/// </summary>
public sealed class ProbeHttpClient : IDisposable
{
    private readonly HttpClient _client;

    /// <summary>
    /// Initializes a new instance of the <see cref="ProbeHttpClient"/> class.
    /// </summary>
    /// <param name="handler">Gestionnaire HTTP (sans redirection).</param>
    public ProbeHttpClient(HttpMessageHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _client = new HttpClient(handler, disposeHandler: true) { Timeout = TimeSpan.FromSeconds(15) };
    }

    /// <summary>
    /// Lecture Range bornée sur l'URL signée.
    /// </summary>
    /// <param name="url">URL signée (jamais journalisée).</param>
    /// <returns>Le lecteur.</returns>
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
