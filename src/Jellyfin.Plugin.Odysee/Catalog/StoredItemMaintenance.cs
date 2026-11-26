using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Odysee.Configuration;
using Jellyfin.Plugin.Odysee.Domain;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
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
    /// Containers that may still carry the former rating: the channel entity of every slot and the "Odysee history"
    /// playlists registered for the slots.
    /// </summary>
    /// <returns>The stored containers.</returns>
    IReadOnlyList<BaseItem> GetOdyseeContainers();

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
    /// <remarks>
    /// The host copies <c>IChannel.ParentalRating</c> into the channel entity only in <c>ChannelManager.GetChannel(IChannel)</c>
    /// (L499, v12.4), run by the "Refresh channels" task (every 24 h by default). A playlist takes its rating from its
    /// children but keeps the current one when no child is rated (<c>BaseItem.UpdateRatingToItems</c> L3021, v12.4).
    /// Only the playlists registered for a slot are returned (never matched by name).
    /// </remarks>
    public IReadOnlyList<BaseItem> GetOdyseeContainers()
    {
        var channels = _directory.ChannelIds;
        if (channels.Count == 0)
        {
            throw new InvalidOperationException("Private Odysee channels are not computable yet.");
        }

        var items = new List<BaseItem>();
        foreach (var id in channels)
        {
            if (_libraryManager.GetItemById(id) is { } channel)
            {
                items.Add(channel);
            }
        }

        foreach (var info in _directory.Slots.Snapshot())
        {
            if (info.PlaylistId is { } playlistId && _libraryManager.GetItemById(playlistId) is Playlist playlist)
            {
                items.Add(playlist);
            }
        }

        return items;
    }

    /// <inheritdoc />
    /// <remarks>
    /// <c>UpdateToRepositoryAsync</c> runs the host's metadata savers (<c>LibraryManager.UpdateItemsAsync</c> L2660-2668,
    /// v12.4): a playlist's <c>playlist.xml</c>, which holds its own <c>ContentRating</c> copy read back at refresh, is
    /// rewritten too (<c>PlaylistXmlSaver.IsEnabledFor</c>, update type MetadataImport or higher).
    /// </remarks>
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
/// <item>v0.3.0: the PG-13 rating of v0.1/v0.2 (A4, revoked) is cleared once (<see cref="PluginConfiguration.ItemRatingVersion"/>)
/// on the stored videos, and (version 2) on the channel entity of every slot and on the registered history playlists,
/// which the host would otherwise keep rated for up to 24 h (channel) or for good (playlist).</item>
/// <item>v0.3.0: the texts the plugin wrote in another language are relabelled in the configured language
/// (<see cref="PluginConfiguration.ItemTextLanguage"/>): unavailable title prefix, unavailable notice and channel line.
/// Only the exact texts of <see cref="PluginText"/> are replaced; the publisher's title and description are kept.</item>
/// </list>
/// Attempted at startup and after each configuration change, then every minute on failure (at most 10 times). Never
/// touches Ids, never deletes an item.
/// </summary>
public sealed class StoredItemMaintenance : BackgroundService
{
    private readonly IStoredItemHost _host;
    private readonly IPluginConfigurationAccessor _configuration;
    private readonly ILogger<StoredItemMaintenance> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _stopping = new();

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
    internal bool IsUpToDate
        => _configuration.Current.ItemRatingVersion >= PluginConfiguration.CurrentItemRatingVersion
           && string.Equals(_configuration.Current.ItemTextLanguage, TargetLanguage, StringComparison.Ordinal);

    private string TargetLanguage => PluginText.Normalize(_configuration.Current.Language);

    /// <summary>
    /// Relabels the plugin texts of a stored video into a language.
    /// </summary>
    /// <param name="item">Stored video (edited in place).</param>
    /// <param name="language">Target language.</param>
    /// <returns>True if a field changed.</returns>
    internal static bool Relabel(BaseItem item, string language)
    {
        ArgumentNullException.ThrowIfNull(item);
        var changed = false;
        foreach (var other in PluginText.Languages.Where(l => !string.Equals(l, language, StringComparison.Ordinal)))
        {
            foreach (var (prefix, notice) in new[]
            {
                (TextKey.PaidPrefix, TextKey.PaidNotice),
                (TextKey.MembersPrefix, TextKey.MembersNotice),
                (TextKey.RentalPrefix, TextKey.RentalNotice),
            })
            {
                var from = PluginText.Get(other, prefix) + " ";
                if (item.Name is { } name && name.StartsWith(from, StringComparison.Ordinal))
                {
                    item.Name = PluginText.Get(language, prefix) + " " + name[from.Length..];
                    changed = true;
                }

                var fromNotice = PluginText.Get(other, notice) + "\n\n";
                if (item.Overview is { } overview && overview.StartsWith(fromNotice, StringComparison.Ordinal))
                {
                    item.Overview = PluginText.Get(language, notice) + "\n\n" + overview[fromNotice.Length..];
                    changed = true;
                }
            }

            // Channel line: only right after the odysee.com link line built by the plugin (ClaimMapper.BuildOverview).
            var line = "\n" + PluginText.Get(other, TextKey.ChannelLinePrefix);
            if (item.Overview is { } text && text.IndexOf(line, StringComparison.Ordinal) is var at and >= 0)
            {
                var lineStart = text.LastIndexOf('\n', Math.Max(0, at - 1)) + 1;
                if (text.AsSpan(lineStart).StartsWith("https://odysee.com/", StringComparison.Ordinal))
                {
                    item.Overview = text[..at] + "\n" + PluginText.Get(language, TextKey.ChannelLinePrefix) + text[(at + line.Length)..];
                    changed = true;
                }
            }
        }

        return changed;
    }

    /// <inheritdoc />
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await TryRunAsync(cancellationToken).ConfigureAwait(false);
        ConfigurationEvents.Applied += OnConfigurationApplied;
        await base.StartAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        ConfigurationEvents.Applied -= OnConfigurationApplied;
        await _stopping.CancelAsync().ConfigureAwait(false);
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public override void Dispose()
    {
        _stopping.Dispose();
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

            var language = TargetLanguage;
            var clearRating = _configuration.Current.ItemRatingVersion < PluginConfiguration.CurrentItemRatingVersion;
            var relabel = !string.Equals(_configuration.Current.ItemTextLanguage, language, StringComparison.Ordinal);
            var changed = 0;
            var videos = _host.GetOdyseeVideos();
            foreach (var item in videos)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var dirty = false;
                if (clearRating && item.OfficialRating is not null)
                {
                    item.OfficialRating = null;
                    dirty = true;
                }

                dirty |= relabel && Relabel(item, language);
                if (dirty)
                {
                    await _host.SaveAsync(item, cancellationToken).ConfigureAwait(false);
                    changed++;
                }
            }

            var containersChanged = 0;
            if (clearRating)
            {
                foreach (var container in _host.GetOdyseeContainers())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (container.OfficialRating is not null)
                    {
                        container.OfficialRating = null;
                        await _host.SaveAsync(container, cancellationToken).ConfigureAwait(false);
                        containersChanged++;
                    }
                }

                _configuration.SetItemRatingVersion(PluginConfiguration.CurrentItemRatingVersion);
                _logger.LogInformation("Odysee channels and history playlists unrated: {Count}", containersChanged);
            }

            if (relabel)
            {
                _configuration.SetItemTextLanguage(language);
            }

            _logger.LogInformation("Stored Odysee videos rewritten: {Count} of {Total}", changed, videos.Count);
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

    private void OnConfigurationApplied(object? sender, EventArgs e)
    {
        if (IsUpToDate)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await TryRunAsync(_stopping.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Server shutdown.
            }
        });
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
