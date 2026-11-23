using System;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Diagnostics;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.Odysee.Http;

/// <summary>
/// Exécute un appel Odysee d'une capacité : un seul réessai (lecture idempotente, erreur transitoire), disjoncteur,
/// diagnostics (ADR-001 §5). Une instance par capacité.
/// </summary>
/// <remarks>
/// Disjoncteur : après <see cref="FailureThreshold"/> échecs consécutifs, ouvert <see cref="OpenDuration"/>, puis UNE
/// requête d'essai ; les autres appelants reçoivent <see cref="OdyseeApiErrorKind.CircuitOpen"/> pendant l'essai.
/// L'annulation de l'appelant est relancée telle quelle : ni enveloppée, ni réessayée, ni comptée.
/// </remarks>
internal sealed class OdyseeCallExecutor
{
    internal const int FailureThreshold = 5;

    internal static readonly TimeSpan OpenDuration = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan _warningInterval = TimeSpan.FromMinutes(1);

    private readonly OdyseeCapability _capability;
    private readonly TimeProvider _timeProvider;
    private readonly PluginMetrics? _metrics;
    private readonly RecentErrors? _recentErrors;
    private readonly ILogger _logger;
    private readonly Func<CancellationToken, Task> _retryDelay;
    private readonly object _lock = new();
    private int _consecutiveFailures;
    private DateTimeOffset? _openUntil;
    private bool _probeInFlight;
    private DateTimeOffset _lastWarning = DateTimeOffset.MinValue;

    internal OdyseeCallExecutor(
        OdyseeCapability capability,
        TimeProvider timeProvider,
        ILogger logger,
        PluginMetrics? metrics = null,
        RecentErrors? recentErrors = null,
        Func<CancellationToken, Task>? retryDelay = null)
    {
        _capability = capability;
        _timeProvider = timeProvider;
        _logger = logger;
        _metrics = metrics;
        _recentErrors = recentErrors;
        _retryDelay = retryDelay ?? (token => Task.Delay(RandomNumberGenerator.GetInt32(200, 801), token));
    }

    /// <summary>Gets a value indicating whether le disjoncteur est ouvert (tests).</summary>
    internal bool IsOpen
    {
        get
        {
            lock (_lock)
            {
                return _openUntil is not null;
            }
        }
    }

    internal async Task<T> ExecuteAsync<T>(string operation, bool retryable, Func<CancellationToken, Task<T>> call, CancellationToken cancellationToken)
    {
        bool isProbe;
        try
        {
            isProbe = Enter(operation);
        }
        catch (OdyseeApiException ex)
        {
            // Appel non tenté : visible dans les diagnostics et le journal (au plus 1 Warning par minute).
            Rejected(operation, ex);
            throw;
        }

        var started = _timeProvider.GetTimestamp();
        var finished = false;
        try
        {
            try
            {
                var result = await AttemptAsync(operation, call, cancellationToken).ConfigureAwait(false);
                Succeeded(_timeProvider.GetElapsedTime(started));
                finished = true;
                return result;
            }
            catch (OdyseeApiException ex) when (retryable && ex.IsTransient)
            {
                // Erreur transitoire d'une lecture idempotente : réessai unique ci-dessous.
            }
            catch (OdyseeApiException ex)
            {
                Failed(operation, ex, isProbe, _timeProvider.GetElapsedTime(started));
                finished = true;
                throw;
            }

            // Réessai unique, après un délai aléatoire (200 à 800 ms par défaut).
            await _retryDelay(cancellationToken).ConfigureAwait(false);
            try
            {
                var result = await AttemptAsync(operation, call, cancellationToken).ConfigureAwait(false);
                Succeeded(_timeProvider.GetElapsedTime(started));
                finished = true;
                return result;
            }
            catch (OdyseeApiException ex)
            {
                Failed(operation, ex, isProbe, _timeProvider.GetElapsedTime(started));
                finished = true;
                throw;
            }
        }
        finally
        {
            if (!finished)
            {
                // Annulation de l'appelant : l'essai ne dit rien sur la santé d'Odysee.
                ReleaseProbe(isProbe);
            }
        }
    }

    private static async Task<T> AttemptAsync<T>(string operation, Func<CancellationToken, Task<T>> call, CancellationToken cancellationToken)
    {
        try
        {
            return await call(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is OdyseeApiException or System.Net.Http.HttpRequestException or System.Text.Json.JsonException or OperationCanceledException)
        {
            throw OdyseeHttpErrors.FromException(operation, ex);
        }
    }

    private bool Enter(string operation)
    {
        lock (_lock)
        {
            if (_openUntil is null)
            {
                return false;
            }

            if (_timeProvider.GetUtcNow() < _openUntil || _probeInFlight)
            {
                throw OdyseeHttpErrors.CircuitOpen(operation);
            }

            _probeInFlight = true;
            return true;
        }
    }

    private void Succeeded(TimeSpan elapsed)
    {
        lock (_lock)
        {
            _consecutiveFailures = 0;
            _openUntil = null;
            _probeInFlight = false;
        }

        _metrics?.RecordCall(_capability, true, elapsed);
    }

    private void Failed(string operation, OdyseeApiException exception, bool isProbe, TimeSpan elapsed)
    {
        var counts = OdyseeHttpErrors.CountsForCircuit(exception);
        var now = _timeProvider.GetUtcNow();
        var shouldWarn = false;
        lock (_lock)
        {
            if (exception.Kind == OdyseeApiErrorKind.RateLimited)
            {
                // 429 : geler la capacité jusqu'à now + Retry-After (120 s par défaut), sans requête réseau d'ici là.
                var freezeUntil = now + (exception.RetryAfter ?? OdyseeHttpErrors.DefaultRetryAfter);
                if (_openUntil is null || freezeUntil > _openUntil)
                {
                    _openUntil = freezeUntil;
                }
            }
            else if (counts)
            {
                _consecutiveFailures++;
                if (isProbe || _consecutiveFailures >= FailureThreshold)
                {
                    _openUntil = now + OpenDuration;
                }
            }
            else if (isProbe)
            {
                // Odysee a répondu (refus applicatif) : il est joignable, le disjoncteur se referme.
                _consecutiveFailures = 0;
                _openUntil = null;
            }

            if (isProbe)
            {
                _probeInFlight = false;
            }

            if (now - _lastWarning >= _warningInterval)
            {
                _lastWarning = now;
                shouldWarn = true;
            }
        }

        _metrics?.RecordCall(_capability, false, elapsed);
        _recentErrors?.Record(_capability, OdyseeHttpErrors.KindLabel(exception), operation, exception.Message);
        if (shouldWarn)
        {
            // Au plus un Warning par minute et par capacité (ADR-001 §6) ; ni exception ni détail : libellés seuls.
            _logger.LogWarning("Appel Odysee en échec ({Capability}) : {Kind}", _capability, OdyseeHttpErrors.KindLabel(exception));
        }
    }

    private void Rejected(string operation, OdyseeApiException exception)
    {
        var now = _timeProvider.GetUtcNow();
        var shouldWarn = false;
        lock (_lock)
        {
            if (now - _lastWarning >= _warningInterval)
            {
                _lastWarning = now;
                shouldWarn = true;
            }
        }

        _recentErrors?.Record(_capability, OdyseeHttpErrors.KindLabel(exception), operation, exception.Message);
        if (shouldWarn)
        {
            _logger.LogWarning("Appel Odysee non tenté ({Capability}) : {Kind}", _capability, OdyseeHttpErrors.KindLabel(exception));
        }
    }

    private void ReleaseProbe(bool isProbe)
    {
        if (!isProbe)
        {
            return;
        }

        lock (_lock)
        {
            _probeInFlight = false;
        }
    }
}
