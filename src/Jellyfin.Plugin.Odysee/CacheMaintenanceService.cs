using System;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Caching;
using Jellyfin.Plugin.Odysee.Diagnostics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee;

/// <summary>
/// Background service (<c>AddHostedService</c>, VERIFIED L0.7): instantiates the disk cache at startup (purging
/// incomplete <c>*.tmp</c> files) then calls <see cref="DiskCache.Sweep"/> every 5 min (ADR-005 §3). A refused cache
/// (symbolic link) is reported to the administrator.
/// </summary>
public sealed class CacheMaintenanceService : BackgroundService
{
    /// <summary>Sweep period.</summary>
    public static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(5);

    private readonly DiskCache _cache;
    private readonly RecentErrors _errors;
    private readonly ILogger<CacheMaintenanceService> _logger;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new instance of the <see cref="CacheMaintenanceService"/> class.
    /// </summary>
    /// <param name="cache">Disk cache (its construction purges incomplete files).</param>
    /// <param name="errors">Recent errors.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="timeProvider">Clock.</param>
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
            _errors.Record(OdyseeCapability.Thumbnails, "cache-disabled", "startup", "Disk cache disabled: " + _cache.DisabledReason);
        }

        return base.StartAsync(cancellationToken);
    }

    /// <summary>One sweep (exposed for tests).</summary>
    internal void SweepOnce()
    {
        try
        {
            _cache.Sweep();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Disk cache sweep failed ({ErrorType})", ex.GetType().Name);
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
            // Server shutdown.
        }
    }
}
