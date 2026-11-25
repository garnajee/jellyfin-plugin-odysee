using System;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Caching;
using Jellyfin.Plugin.Odysee.Configuration;
using Jellyfin.Plugin.Odysee.Security;
using Microsoft.Extensions.Hosting;

namespace Jellyfin.Plugin.Odysee.Admin;

/// <summary>
/// Applies the administration settings to the already-built singletons (rate budget, relays, disk cache),
/// at startup and then on every configuration save (ADR-006 §2). The values read have already been bounded
/// by <see cref="ConfigurationValidator"/>; they are clamped a second time to their bounds here.
/// </summary>
public sealed class RuntimeSettingsService : IHostedService
{
    private readonly IPluginConfigurationAccessor _configuration;
    private readonly RateLimiter _limiter;
    private readonly DiskCache _diskCache;

    /// <summary>
    /// Initializes a new instance of the <see cref="RuntimeSettingsService"/> class.
    /// </summary>
    /// <param name="configuration">Current configuration.</param>
    /// <param name="limiter">Read budget.</param>
    /// <param name="diskCache">Disk cache.</param>
    public RuntimeSettingsService(IPluginConfigurationAccessor configuration, RateLimiter limiter, DiskCache diskCache)
    {
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _limiter = limiter ?? throw new ArgumentNullException(nameof(limiter));
        _diskCache = diskCache ?? throw new ArgumentNullException(nameof(diskCache));
    }

    /// <summary>
    /// Copies the budget settings into the limiter options.
    /// </summary>
    /// <param name="configuration">Configuration.</param>
    /// <param name="options">Options to update.</param>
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

    /// <summary>Applies the current configuration.</summary>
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
