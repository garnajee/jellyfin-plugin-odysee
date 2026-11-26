// PROTOTYPE phase 0
using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.Odysee.Odysee.Http;

/// <summary>
/// Global semaphore: at most <see cref="OdyseeConstants.MaxConcurrentRequests"/> simultaneous Odysee requests.
/// </summary>
public sealed class OdyseeRequestThrottle : IDisposable
{
    private readonly SemaphoreSlim _semaphore;

    /// <summary>
    /// Initializes a new instance of the <see cref="OdyseeRequestThrottle"/> class.
    /// </summary>
    /// <param name="maxConcurrent">Maximum number of simultaneous requests.</param>
    public OdyseeRequestThrottle(int maxConcurrent = OdyseeConstants.MaxConcurrentRequests)
    {
        _semaphore = new SemaphoreSlim(maxConcurrent, maxConcurrent);
    }

    /// <summary>Gets the number of free slots (tests).</summary>
    public int CurrentCount => _semaphore.CurrentCount;

    /// <summary>Waits for a slot.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Task.</returns>
    public Task WaitAsync(CancellationToken cancellationToken) => _semaphore.WaitAsync(cancellationToken);

    /// <summary>Releases a slot.</summary>
    public void Release() => _semaphore.Release();

    /// <inheritdoc />
    public void Dispose() => _semaphore.Dispose();
}

/// <summary>
/// HTTP handler applying <see cref="OdyseeRequestThrottle"/> to every request of the named Odysee clients.
/// </summary>
public sealed class OdyseeThrottleHandler : DelegatingHandler
{
    private readonly OdyseeRequestThrottle _throttle;

    /// <summary>
    /// Initializes a new instance of the <see cref="OdyseeThrottleHandler"/> class.
    /// </summary>
    /// <param name="throttle">Shared semaphore.</param>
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
            // Only the send (up to the headers) is protected by the semaphore: with ResponseContentRead, HttpClient buffers
            // the body AFTER this handler returns, hence outside the semaphore. The body is bounded by
            // MaxResponseContentBufferSize (OdyseeConstants.MaxResponseBytes), not by the semaphore.
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _throttle.Release();
        }
    }
}
