using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Odysee.Catalog;
using Jellyfin.Plugin.Odysee.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee;

/// <summary>
/// One-time switch from the static source model (prototype) to the dynamic model (ADR-003 §2, batch L7):
/// for every video item of the channel, <c>Path</c> (former token relay URL, audit M1) is reset to null in the database and
/// <c>channelmediasourceinfos.json</c> is deleted.
/// </summary>
/// <remarks>
/// Why: static sources are only rewritten by <c>ChannelManager</c> if the item is new or force-updated
/// (<c>ChannelManager.cs</c> L1171-1183, v12.4); a retained item or one coming from search may never be listed
/// again. A remaining <c>Path</c> would make a real static source be returned instead of the <c>Placeholder</c>,
/// hence duplicate source Ids, even a remote probe (<c>MediaSourceManager.GetPlaybackMediaSources</c>
/// L176-195). The migration is attempted at startup, then every minute on failure (at most 10 times).
/// </remarks>
public sealed class SourceModelMigrationService : BackgroundService
{
    /// <summary>Name of the host's static sources file.</summary>
    public const string SavedSourcesFileName = "channelmediasourceinfos.json";

    private readonly ILibraryManager _libraryManager;
    private readonly OdyseeItemLookup _lookup;
    private readonly IPluginConfigurationAccessor _configuration;
    private readonly ILogger<SourceModelMigrationService> _logger;
    private bool _done;

    /// <summary>
    /// Initializes a new instance of the <see cref="SourceModelMigrationService"/> class.
    /// </summary>
    /// <param name="libraryManager">Library.</param>
    /// <param name="lookup">Odysee channel Id.</param>
    /// <param name="configuration">Configuration (model version already applied).</param>
    /// <param name="logger">Logger.</param>
    public SourceModelMigrationService(ILibraryManager libraryManager, OdyseeItemLookup lookup, IPluginConfigurationAccessor configuration, ILogger<SourceModelMigrationService> logger)
    {
        _libraryManager = libraryManager;
        _lookup = lookup;
        _configuration = configuration;
        _logger = logger;
    }

    /// <inheritdoc />
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await TryMigrateAsync(cancellationToken).ConfigureAwait(false);
        await base.StartAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Applies the migration if it has not been applied yet.
    /// </summary>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>True if the migration is done (now or before).</returns>
    internal async Task<bool> TryMigrateAsync(CancellationToken cancellationToken)
    {
        if (_done || _configuration.Current.SourceModelVersion >= PluginConfiguration.CurrentSourceModelVersion)
        {
            _done = true;
            return true;
        }

        try
        {
            var items = _libraryManager.GetItemList(new InternalItemsQuery
            {
                ChannelIds = _lookup.Directory.ChannelIds.Append(_lookup.Directory.LegacyChannelId).ToArray(),
                IncludeItemTypes = new[] { BaseItemKind.Video },
                Recursive = true,
            });
            int paths = 0, files = 0;
            foreach (var item in items)
            {
                if (item.IsFolder)
                {
                    continue;
                }

                if (item.Path is not null)
                {
                    item.Path = null;
                    await item.UpdateToRepositoryAsync(ItemUpdateType.None, cancellationToken).ConfigureAwait(false);
                    paths++;
                }

                var saved = Path.Combine(item.GetInternalMetadataPath(), SavedSourcesFileName);
                if (File.Exists(saved))
                {
                    File.Delete(saved);
                    files++;
                }
            }

            Plugin.Instance?.SetSourceModelVersion(PluginConfiguration.CurrentSourceModelVersion);
            _done = true;
            _logger.LogInformation(
                "Switch to the dynamic source model: {Items} items, {Paths} Path cleared, {Files} saved sources deleted",
                items.Count,
                paths,
                files);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Switch to the dynamic source model postponed: {Error}", ex.GetType().Name);
            return false;
        }
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            for (var attempt = 0; attempt < 10 && !_done; attempt++)
            {
                await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken).ConfigureAwait(false);
                await TryMigrateAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Server shutdown.
        }
    }
}
