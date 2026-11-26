using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Catalog;
using Jellyfin.Plugin.Odysee.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.Search;

/// <summary>
/// Purge of expired search results (ADR-002 §7, §9): every 15 min, re-reads the "Search" folder of
/// each private channel whose set of live searches changed (expiry after 1 h without use, eviction);
/// the listing deletes through the official API the videos no longer in it (watched videos move to
/// "Kept"). No term is ever in the database.
/// </summary>
public sealed class SearchPurgeService : BackgroundService
{
    /// <summary>Purge period.</summary>
    public static readonly TimeSpan Period = TimeSpan.FromMinutes(15);

    private readonly SearchFolderStore _store;
    private readonly ISearchHost _host;
    private readonly UserSlotStore _slots;
    private readonly ILogger<SearchPurgeService> _logger;
    private readonly TimeProvider _time;
    private readonly IOdyseeSettings? _settings;
    private readonly Dictionary<int, string> _signatures = new();
    private readonly ChannelPlaylists? _playlists;

    /// <summary>
    /// Initializes a new instance of the <see cref="SearchPurgeService"/> class.
    /// </summary>
    /// <param name="store">In-memory searches.</param>
    /// <param name="host">Host operations.</param>
    /// <param name="slots">Slots.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="time">Clock.</param>
    /// <param name="settings">Settings (master switch).</param>
    /// <param name="playlists">Channel playlists (v0.4.1): those created before the startup, then those unused for 1 h
    /// (null: none).</param>
    public SearchPurgeService(SearchFolderStore store, ISearchHost host, UserSlotStore slots, ILogger<SearchPurgeService> logger, TimeProvider time, IOdyseeSettings? settings = null, ChannelPlaylists? playlists = null)
    {
        _playlists = playlists;
        _settings = settings;
        _store = store;
        _host = host;
        _slots = slots;
        _logger = logger;
        _time = time;
    }

    /// <summary>One purge pass; never throws.</summary>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The number of "Search" folders re-read.</returns>
    public async Task<int> PurgeOnceAsync(CancellationToken cancellationToken)
    {
        var relisted = 0;
        if (_playlists is not null)
        {
            try
            {
                // Even when the plugin is switched off: the playlists are the user's visible clutter.
                await _playlists.SweepAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning("Purge of channel playlists failed ({Type})", ex.GetType().Name);
            }
        }

        if (_settings is { Enabled: false })
        {
            return relisted;
        }

        foreach (var slot in _slots.Snapshot().Where(s => s.State == SlotState.Assigned).Select(s => s.Slot))
        {
            var signature = _store.LiveSignature(slot);
            if (_signatures.TryGetValue(slot, out var previous) && string.Equals(previous, signature, StringComparison.Ordinal))
            {
                continue;
            }

            try
            {
                // First pass after startup: the table is empty, results from before the restart go.
                await _host.ListSearchFolderAsync(slot, cancellationToken).ConfigureAwait(false);
                _signatures[slot] = signature;
                relisted++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning("Purge of search results failed ({Type})", ex.GetType().Name);
            }
        }

        if (relisted > 0)
        {
            _logger.LogDebug("\"Search\" folders re-read: {Count}", relisted);
        }

        return relisted;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            // Initial delay: the database may not be ready at startup.
            await Task.Delay(TimeSpan.FromMinutes(2), _time, stoppingToken).ConfigureAwait(false);
            using var timer = new PeriodicTimer(Period, _time);
            do
            {
                await PurgeOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            // Server shutdown.
        }
    }
}
