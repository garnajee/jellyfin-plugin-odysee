using System;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Caching;
using Jellyfin.Plugin.Odysee.Diagnostics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee;

/// <summary>
/// Service de fond (<c>AddHostedService</c>, VÉRIFIÉ L0.7) : instancie le cache disque au démarrage (purge des
/// <c>*.tmp</c> incomplets) puis appelle <see cref="DiskCache.Sweep"/> toutes les 5 min (ADR-005 §3). Un cache refusé
/// (lien symbolique) est signalé à l'administrateur.
/// </summary>
public sealed class CacheMaintenanceService : BackgroundService
{
    /// <summary>Période du balayage.</summary>
    public static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(5);

    private readonly DiskCache _cache;
    private readonly RecentErrors _errors;
    private readonly ILogger<CacheMaintenanceService> _logger;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new instance of the <see cref="CacheMaintenanceService"/> class.
    /// </summary>
    /// <param name="cache">Cache disque (sa construction purge les fichiers incomplets).</param>
    /// <param name="errors">Erreurs récentes.</param>
    /// <param name="logger">Journal.</param>
    /// <param name="timeProvider">Horloge.</param>
    public CacheMaintenanceService(DiskCache cache, RecentErrors errors, ILogger<CacheMaintenanceService> logger, TimeProvider timeProvider)
    {
        _cache = cache;
        _errors = errors;
        _logger = logger;
        _timeProvider = timeProvider;
    }

    /// <inheritdoc />
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        if (_cache.IsDisabled)
        {
            _errors.Record(OdyseeCapability.Thumbnails, "cache-disabled", "startup", "Cache disque désactivé : " + _cache.DisabledReason);
        }

        return base.StartAsync(cancellationToken);
    }

    /// <summary>Un balayage (exposé pour les tests).</summary>
    internal void SweepOnce()
    {
        try
        {
            _cache.Sweep();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Balayage du cache disque en échec ({ErrorType})", ex.GetType().Name);
        }
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(SweepInterval, _timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                await Task.Run(SweepOnce, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Arrêt du serveur.
        }
    }
}
