// PROTOTYPE phase 0
using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.Odysee;

/// <summary>
/// Sémaphore global : au plus <see cref="OdyseeConstants.MaxConcurrentRequests"/> requêtes Odysee simultanées.
/// </summary>
public sealed class OdyseeRequestThrottle : IDisposable
{
    private readonly SemaphoreSlim _semaphore;

    /// <summary>
    /// Initializes a new instance of the <see cref="OdyseeRequestThrottle"/> class.
    /// </summary>
    /// <param name="maxConcurrent">Nombre maximal de requêtes simultanées.</param>
    public OdyseeRequestThrottle(int maxConcurrent = OdyseeConstants.MaxConcurrentRequests)
    {
        _semaphore = new SemaphoreSlim(maxConcurrent, maxConcurrent);
    }

    /// <summary>Gets le nombre de places libres (tests).</summary>
    public int CurrentCount => _semaphore.CurrentCount;

    /// <summary>Attend une place.</summary>
    /// <param name="cancellationToken">Jeton d'annulation.</param>
    /// <returns>Tâche.</returns>
    public Task WaitAsync(CancellationToken cancellationToken) => _semaphore.WaitAsync(cancellationToken);

    /// <summary>Libère une place.</summary>
    public void Release() => _semaphore.Release();

    /// <inheritdoc />
    public void Dispose() => _semaphore.Dispose();
}

/// <summary>
/// Gestionnaire HTTP appliquant <see cref="OdyseeRequestThrottle"/> à chaque requête des clients nommés Odysee.
/// </summary>
public sealed class OdyseeThrottleHandler : DelegatingHandler
{
    private readonly OdyseeRequestThrottle _throttle;
    private readonly Microsoft.Extensions.Logging.ILogger<OdyseeThrottleHandler>? _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="OdyseeThrottleHandler"/> class.
    /// </summary>
    /// <param name="throttle">Sémaphore partagé.</param>
    /// <param name="logger">Journal (L0 : chaque requête Odysee est tracée, requête masquée).</param>
    public OdyseeThrottleHandler(OdyseeRequestThrottle throttle, Microsoft.Extensions.Logging.ILogger<OdyseeThrottleHandler>? logger = null)
    {
        _throttle = throttle;
        _logger = logger;
    }

    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await _throttle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Le corps est lu dans la portée du sémaphore par HttpClient (ResponseContentRead par défaut).
            var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
#pragma warning disable CA1848, CA2254
            if (_logger is not null && request.RequestUri is { } uri)
            {
                string? method = null;
                if (request.Content is not null && uri.AbsolutePath.Contains("proxy", StringComparison.Ordinal))
                {
                    var body = await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                    var i = body.IndexOf("\"method\":\"", StringComparison.Ordinal);
                    method = i >= 0 ? body.Substring(i + 10, Math.Max(0, body.IndexOf('"', i + 10) - (i + 10))) : null;
                }

                _logger.LogInformation(
                    "L0-ODYSEE-HTTP {Method} {Host}{Path} rpc={Rpc} -> {Status}",
                    request.Method,
                    uri.Host,
                    uri.AbsolutePath,
                    method,
                    (int)response.StatusCode);
            }
#pragma warning restore CA1848, CA2254
            return response;
        }
        finally
        {
            _throttle.Release();
        }
    }
}
