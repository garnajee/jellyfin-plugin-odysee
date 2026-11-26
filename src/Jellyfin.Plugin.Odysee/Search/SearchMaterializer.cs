using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Catalog;
using Jellyfin.Plugin.Odysee.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.Search;

/// <summary>
/// Materialization of a search (ADR-002 §7 and §8): lighthouse + hydration + guard (via <see cref="FolderCatalog"/>),
/// creation of missing items through the channel manager, refresh of each created item, then incremental publication
/// of the Ids. A channel-only search (v0.4.0) runs the channel search alone and publishes nothing. Runs in the background without a request cancellation token; it, and it alone,
/// ends the "in flight" entry. No stream or RSS call.
/// </summary>
public sealed class SearchMaterializer
{
    private const int RefreshParallelism = 4;

    private readonly FolderCatalog _catalog;
    private readonly ISearchHost _host;
    private readonly IItemIdentityProvider _identity;
    private readonly PluginMetrics _metrics;
    private readonly ILogger<SearchMaterializer> _logger;
    private readonly ChannelCatalog? _channels;
    private readonly CreatorFolders? _creators;
    private readonly ChannelPlaylists? _playlists;

    /// <summary>
    /// Initializes a new instance of the <see cref="SearchMaterializer"/> class.
    /// </summary>
    /// <param name="catalog">Catalog.</param>
    /// <param name="host">Host operations.</param>
    /// <param name="identity">Item identity.</param>
    /// <param name="metrics">Counters.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="channels">Channel search (null: videos only).</param>
    /// <param name="creators">Registry of the slots' channels (null: channels not registered).</param>
    /// <param name="playlists">Channel playlists of the channel-only searches (null: none, the channels are only under
    /// Search > Found channels).</param>
    public SearchMaterializer(FolderCatalog catalog, ISearchHost host, IItemIdentityProvider identity, PluginMetrics metrics, ILogger<SearchMaterializer> logger, ChannelCatalog? channels = null, CreatorFolders? creators = null, ChannelPlaylists? playlists = null)
    {
        _playlists = playlists;
        _channels = channels;
        _creators = creators;
        _catalog = catalog;
        _host = host;
        _identity = identity;
        _metrics = metrics;
        _logger = logger;
    }

    /// <summary>Starts the materialization in the background; never throws.</summary>
    /// <param name="entry">Folder.</param>
    public void Start(SearchEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        _ = Task.Run(() => RunAsync(entry));
    }

    internal async Task RunAsync(SearchEntry entry)
    {
        try
        {
            // No request token: the work benefits subsequent calls; Odysee timeouts bound the duration.
            var scope = _host.ScopeOf(entry.Slot) ?? throw new InvalidOperationException("Slot not assigned.");
            if (entry.ChannelsOnly)
            {
                // Channel prefix (v0.4.0): one lighthouse channel search, never a video search, no video in the folder.
                var channelsOnly = await SearchChannelsAsync(entry).ConfigureAwait(false);
                entry.Channels = channelsOnly;
                if (channelsOnly.Count > 0)
                {
                    // The listing changes the slot's cache epoch: "Found channels" will be re-read on display.
                    await _host.ListSearchFolderAsync(entry.Slot, CancellationToken.None).ConfigureAwait(false);
                    await PublishChannelPlaylistsAsync(entry, scope, channelsOnly).ConfigureAwait(false);
                }

                return;
            }

            // Channels (lighthouse claimType=channel) in parallel with the videos; their failure does not affect the videos.
            var channelSearch = SearchChannelsAsync(entry);
            var claims = await _catalog.SearchAsync(entry.Term, entry.TermKey, OdyseeConstants.FolderItemCount, CancellationToken.None).ConfigureAwait(false);
            var kept = new List<CatalogEntry>(claims.Count);
            var ranks = new Dictionary<Guid, int>();
            var rank = 0;
            var searchFolder = _host.GetSearchFolderId(entry.Slot);
            foreach (var claim in claims)
            {
                var id = _host.GetVideoId(entry.Slot, _identity.GetSlotItemExternalId(scope, claim.Claim.ClaimId!));
                var presence = _host.GetPresence(id);
                if (presence.Exists)
                {
                    // Already in the user's private channel (the Id depends on the slot): rendered as is,
                    // available immediately. Already under "Search" (earlier search): kept in this
                    // entry, so as not to be purged when the other one expires.
                    entry.Publish(rank, id);
                    if (presence.ParentId == searchFolder)
                    {
                        kept.Add(claim);
                    }
                }
                else
                {
                    kept.Add(claim);
                    ranks[id] = rank;
                }

                rank++;
            }

            entry.Claims = kept;
            var found = await channelSearch.ConfigureAwait(false);
            entry.Channels = found;
            if (ranks.Count > 0 || found.Count > 0)
            {
                // The listing changes the slot's cache epoch: "Found channels" will be re-read on display.
                var created = await _host.ListSearchFolderAsync(entry.Slot, CancellationToken.None).ConfigureAwait(false);
                await Parallel.ForEachAsync(
                    created.Where(ranks.ContainsKey),
                    new ParallelOptions { MaxDegreeOfParallelism = RefreshParallelism, CancellationToken = CancellationToken.None },
                    async (id, ct) =>
                    {
                        try
                        {
                            await _host.RefreshAsync(id, ct).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogDebug("Refreshing a search item failed ({Type}) [{Fingerprint}]", ex.GetType().Name, Short(entry));
                        }

                        entry.Publish(ranks[id], id);
                    }).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            // Never the exception itself: Odysee client errors may carry the URL, hence the term.
            _metrics.Increment(PluginCounter.SearchMaterializationFailures);
            _logger.LogWarning("Search materialization failed ({Type}) [{Fingerprint}]", ex.GetType().Name, Short(entry));
        }
        finally
        {
            entry.Done.TrySetResult();
        }
    }

    /// <summary>
    /// Channel-only search (v0.4.1): one private playlist per channel found, created empty (no Odysee call), published
    /// in relevance order so that the global search returns them (Jellyfin Web 12.4 shows playlists, never channel
    /// folders: spike v0.4.1). A failure keeps the channels under Search > Found channels.
    /// </summary>
    /// <param name="entry">Entry.</param>
    /// <param name="scope">Slot scope.</param>
    /// <param name="found">Channels found.</param>
    /// <returns>A task.</returns>
    private async Task PublishChannelPlaylistsAsync(SearchEntry entry, string scope, IReadOnlyList<ChannelCandidate> found)
    {
        if (_playlists is null || _creators is null)
        {
            return;
        }

        try
        {
            var ids = await _playlists.EnsureAsync(entry.Slot, entry.UserId, _creators.FoundFolderId(scope), _creators.PlaylistRequests(entry.Slot, scope, found), CancellationToken.None).ConfigureAwait(false);
            for (var i = 0; i < ids.Count; i++)
            {
                entry.Publish(i, ids[i]);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug("Creating the channel playlists failed ({Type}) [{Fingerprint}]", ex.GetType().Name, Short(entry));
        }
    }

    private async Task<IReadOnlyList<ChannelCandidate>> SearchChannelsAsync(SearchEntry entry)
    {
        if (_channels is null)
        {
            return Array.Empty<ChannelCandidate>();
        }

        try
        {
            var found = await _channels.SearchAsync(entry.Term, entry.TermKey, CancellationToken.None).ConfigureAwait(false);
            if (found.Count > 0 && _creators is not null)
            {
                _creators.ObserveChannels(entry.Slot, found);
                await _creators.FlushAsync(entry.Slot, CancellationToken.None).ConfigureAwait(false);
            }

            for (var i = 0; i < found.Count; i++)
            {
                _metrics.Increment(PluginCounter.SearchChannelsFound);
            }

            return found;
        }
        catch (Exception ex)
        {
            // Never the exception itself (it may carry the term).
            _logger.LogDebug("Channel search failed ({Type}) [{Fingerprint}]", ex.GetType().Name, Short(entry));
            return Array.Empty<ChannelCandidate>();
        }
    }

    private static string Short(SearchEntry entry) => entry.Fingerprint[..8];
}
