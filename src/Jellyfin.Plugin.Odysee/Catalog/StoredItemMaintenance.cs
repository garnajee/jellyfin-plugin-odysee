using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Odysee.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.Catalog;

/// <summary>
/// Host operations on the Odysee videos already stored in the library (abstracted for tests).
/// </summary>
public interface IStoredItemHost
{
    /// <summary>
    /// Odysee videos stored in every private channel.
    /// </summary>
    /// <returns>The stored videos.</returns>
    /// <exception cref="InvalidOperationException">The private channels cannot be computed yet (retry later).</exception>
    IReadOnlyList<BaseItem> GetOdyseeVideos();

    /// <summary>
    /// Saves an item edited in place.
    /// </summary>
    /// <param name="item">Item.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>A task.</returns>
    Task SaveAsync(BaseItem item, CancellationToken cancellationToken);
}

/// <summary>
/// <see cref="IStoredItemHost"/> on <see cref="ILibraryManager"/> (same query as <c>SourceModelMigrationService</c>).
/// </summary>
public sealed class LibraryStoredItemHost : IStoredItemHost
{
    private readonly ILibraryManager _libraryManager;
    private readonly PrivateChannelDirectory _directory;

    /// <summary>
    /// Initializes a new instance of the <see cref="LibraryStoredItemHost"/> class.
    /// </summary>
    /// <param name="libraryManager">Library.</param>
    /// <param name="directory">Private channels.</param>
    public LibraryStoredItemHost(ILibraryManager libraryManager, PrivateChannelDirectory directory)
    {
        _libraryManager = libraryManager;
        _directory = directory;
    }

    /// <inheritdoc />
    public IReadOnlyList<BaseItem> GetOdyseeVideos()
    {
        var channels = _directory.ChannelIds;
        if (channels.Count == 0)
        {
            throw new InvalidOperationException("Private Odysee channels are not computable yet.");
        }

        return _libraryManager.GetItemList(new InternalItemsQuery
        {
            ChannelIds = channels.ToArray(),
            IncludeItemTypes = new[] { BaseItemKind.Video },
            Recursive = true,
        }).Where(i => !i.IsFolder).ToList();
    }

    /// <inheritdoc />
    public Task SaveAsync(BaseItem item, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        return item.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, cancellationToken);
    }
}

/// <summary>
/// Rewrites fields of Odysee videos already stored in the library that the host never refreshes on an existing item:
/// <c>ChannelManager.GetChannelItemEntityAsync</c> copies <c>Name</c>, <c>Overview</c> and <c>OfficialRating</c> only
/// for a NEW item (<c>ChannelManager.cs</c> L1027-1040, v12.4; only container folders are renamed afterwards,
/// L1044-1051). A <c>DataVersion</c> bump therefore cannot remove the former rating.
/// <list type="bullet">
/// <item>v0.3.0: the PG-13 rating of v0.1/v0.2 (A4, revoked) is cleared once (<see cref="PluginConfiguration.ItemRatingVersion"/>).</item>
/// </list>
/// Attempted at startup, then every minute on failure (at most 10 times). Never touches Ids, never deletes an item.
/// </summary>
public sealed class StoredItemMaintenance : BackgroundService
{
    private readonly IStoredItemHost _host;
    private readonly IPluginConfigurationAccessor _configuration;
    private readonly ILogger<StoredItemMaintenance> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>
    /// Initializes a new instance of the <see cref="StoredItemMaintenance"/> class.
    /// </summary>
    /// <param name="host">Stored items.</param>
    /// <param name="configuration">Configuration (applied versions).</param>
    /// <param name="logger">Logger.</param>
    public StoredItemMaintenance(IStoredItemHost host, IPluginConfigurationAccessor configuration, ILogger<StoredItemMaintenance> logger)
    {
        _host = host;
        _configuration = configuration;
        _logger = logger;
    }

    /// <summary>Gets a value indicating whether every pending rewrite has been applied.</summary>
    internal bool IsUpToDate => _configuration.Current.ItemRatingVersion >= PluginConfiguration.CurrentItemRatingVersion;

    /// <inheritdoc />
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await TryRunAsync(cancellationToken).ConfigureAwait(false);
        await base.StartAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public override void Dispose()
    {
        _gate.Dispose();
        base.Dispose();
    }

    /// <summary>
    /// Applies the pending rewrites; never throws (except cancellation).
    /// </summary>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>True when everything is up to date.</returns>
    internal async Task<bool> TryRunAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsUpToDate)
            {
                return true;
            }

            var cleared = 0;
            var videos = _host.GetOdyseeVideos();
            foreach (var item in videos)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (item.OfficialRating is null)
                {
                    continue;
                }

                item.OfficialRating = null;
                await _host.SaveAsync(item, cancellationToken).ConfigureAwait(false);
                cleared++;
            }

            _configuration.SetItemRatingVersion(PluginConfiguration.CurrentItemRatingVersion);
            _logger.LogInformation("Stored Odysee videos: former rating cleared on {Count} of {Total}", cleared, videos.Count);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Stored Odysee videos rewrite postponed ({ErrorType})", ex.GetType().Name);
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            for (var attempt = 0; attempt < 10 && !IsUpToDate; attempt++)
            {
                await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken).ConfigureAwait(false);
                await TryRunAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Server shutdown.
        }
    }
}
