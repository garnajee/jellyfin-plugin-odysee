// PROTOTYPE phase 0
using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.Odysee.Odysee.Http;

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

    /// <summary>
    /// Initializes a new instance of the <see cref="OdyseeThrottleHandler"/> class.
    /// </summary>
    /// <param name="throttle">Sémaphore partagé.</param>
    public OdyseeThrottleHandler(OdyseeRequestThrottle throttle)
    {
        _throttle = throttle;
    }

    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await _throttle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Seul l'envoi (jusqu'aux en-têtes) est protégé par le sémaphore : avec ResponseContentRead, HttpClient met le
            // corps en mémoire tampon APRÈS le retour de ce gestionnaire, donc hors du sémaphore. Le corps est borné par
            // MaxResponseContentBufferSize (OdyseeConstants.MaxResponseBytes), pas par le sémaphore.
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _throttle.Release();
        }
    }
}
