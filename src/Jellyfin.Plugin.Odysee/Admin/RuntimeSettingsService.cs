using System;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Caching;
using Jellyfin.Plugin.Odysee.Configuration;
using Jellyfin.Plugin.Odysee.Security;
using Microsoft.Extensions.Hosting;

namespace Jellyfin.Plugin.Odysee.Admin;

/// <summary>
/// Applique les réglages d'administration aux singletons déjà construits (budget de débit, relais, cache disque),
/// au démarrage puis à chaque enregistrement de la configuration (ADR-006 §2). Les valeurs lues ont déjà été bornées
/// par <see cref="ConfigurationValidator"/> ; elles sont ramenées une seconde fois dans leurs bornes ici.
/// </summary>
public sealed class RuntimeSettingsService : IHostedService
{
    private readonly IPluginConfigurationAccessor _configuration;
    private readonly RateLimiter _limiter;
    private readonly DiskCache _diskCache;

    /// <summary>
    /// Initializes a new instance of the <see cref="RuntimeSettingsService"/> class.
    /// </summary>
    /// <param name="configuration">Configuration courante.</param>
    /// <param name="limiter">Budget de lecture.</param>
    /// <param name="diskCache">Cache disque.</param>
    public RuntimeSettingsService(IPluginConfigurationAccessor configuration, RateLimiter limiter, DiskCache diskCache)
    {
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _limiter = limiter ?? throw new ArgumentNullException(nameof(limiter));
        _diskCache = diskCache ?? throw new ArgumentNullException(nameof(diskCache));
    }

    /// <summary>
    /// Reporte les réglages du budget dans les options du limiteur.
    /// </summary>
    /// <param name="configuration">Configuration.</param>
    /// <param name="options">Options à mettre à jour.</param>
    public static void ApplyTo(PluginConfiguration configuration, RateLimiterOptions options)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(options);
        var claims = Math.Clamp(configuration.GlobalNewClaimsPerWindow, 1, 10);
        options.GlobalNewClaimsPerWindow = claims;
        options.Window = TimeSpan.FromSeconds(Math.Clamp(configuration.RateWindowSeconds, 30, 600));
        options.MaxRelaysGlobal = Math.Clamp(configuration.MaxRelaysGlobal, 1, 16);
        options.GlobalRssResolutionsPerWindow = Math.Max(claims, Math.Clamp(configuration.GlobalRssResolutionsPerWindow, 2, 30));
        options.RelayLeaseMaxAge = TimeSpan.FromMinutes(Math.Clamp(configuration.RelayLeaseMaxMinutes, 15, 720));
    }

    /// <summary>Applique la configuration courante.</summary>
    public void Apply()
    {
        var configuration = _configuration.Current;
        ApplyTo(configuration, _limiter.Options);
        _diskCache.SetMaxMegabytes(configuration.DiskCacheMaxMegabytes);
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        Apply();
        ConfigurationEvents.Applied += OnConfigurationApplied;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        ConfigurationEvents.Applied -= OnConfigurationApplied;
        return Task.CompletedTask;
    }

    private void OnConfigurationApplied(object? sender, EventArgs e) => Apply();
}
