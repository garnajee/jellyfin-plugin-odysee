// L0 EXPERIMENT (phase 3) — throwaway code. ADR-002 §3 / §3 bis retention prototype (L0.6).
#pragma warning disable CS1591, SA1600, CA1812, CA1848, CA2254, CA1031
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Filters;
using Jellyfin.Plugin.Odysee.Odysee;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.L0;

/// <summary>Registry of claims to keep (no user id) + generation counter of the parentless "retention" folder.</summary>
public sealed class L0RetentionRegistry
{
    public const string Prefix = "retention:";
    private readonly object _lock = new();
    private readonly string _file;
    private State _state;

    public L0RetentionRegistry(IApplicationPaths paths)
    {
        var dir = Path.Combine(paths.DataPath, "odysee-l0");
        Directory.CreateDirectory(dir);
        _file = Path.Combine(dir, "retention.json");
        _state = File.Exists(_file) ? JsonSerializer.Deserialize<State>(File.ReadAllText(_file)) ?? new State() : new State();
    }

    public int Generation { get { lock (_lock) { return _state.Generation; } } }

    public IReadOnlyCollection<string> Claims { get { lock (_lock) { return _state.Claims.ToArray(); } } }

    public bool Contains(string claimId) { lock (_lock) { return _state.Claims.Contains(claimId); } }

    public bool Add(string claimId)
    {
        lock (_lock)
        {
            if (_state.Claims.Contains(claimId))
            {
                return false;
            }

            _state.Claims.Add(claimId);
            Save();
            return true;
        }
    }

    public int NextGeneration()
    {
        lock (_lock)
        {
            _state.Generation++;
            Save();
            return _state.Generation;
        }
    }

    public static Guid FolderId(ILibraryManager lm) => lm.GetNewItemId("odysee-retention", typeof(Folder));

    public static Guid ItemIdForClaim(ILibraryManager lm, string claimId)
        => lm.GetNewItemId(claimId + OdyseeConstants.ChannelName + "16", typeof(Video));

    private void Save()
    {
        var tmp = _file + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(_state));
        File.Move(tmp, _file, true);
    }

    private sealed class State
    {
        public int Generation { get; set; }

        public List<string> Claims { get; set; } = new();
    }
}

/// <summary>Event-driven recreation of retained items under the parentless folder (background, never re-entrant).</summary>
public sealed class L0RetentionService
{
    private readonly ILibraryManager _libraryManager;
    private readonly IChannelManager _channelManager;
    private readonly OdyseeItemLookup _lookup;
    private readonly L0RetentionRegistry _registry;
    private readonly ILogger<L0RetentionService> _logger;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private int _pending;

    public L0RetentionService(ILibraryManager libraryManager, IChannelManager channelManager, OdyseeItemLookup lookup, L0RetentionRegistry registry, ILogger<L0RetentionService> logger)
    {
        _libraryManager = libraryManager;
        _channelManager = channelManager;
        _lookup = lookup;
        _registry = registry;
        _logger = logger;
    }

    public void OnUserDataSaved(object? sender, UserDataSaveEventArgs e)
    {
        try
        {
            var item = e.Item;
            if (item is null || !item.ChannelId.Equals(_lookup.ChannelId) || !ClaimAccessGuard.IsClaimId(item.ExternalId))
            {
                return;
            }

            var d = e.UserData;
            var keep = d is not null && ((d.PlaybackPositionTicks > 0 && !d.Played) || d.Played || d.IsFavorite);
            _logger.LogInformation(
                "L0-RETENTION UserDataSaved item={ItemId} claim={Claim} reason={Reason} pos={Pos} played={Played} fav={Fav} keep={Keep}",
                item.Id,
                item.ExternalId,
                e.SaveReason,
                d?.PlaybackPositionTicks,
                d?.Played,
                d?.IsFavorite,
                keep);
            if (keep && _registry.Add(item.ExternalId))
            {
                _logger.LogInformation("L0-RETENTION registry += {Claim}", item.ExternalId);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "L0-RETENTION UserDataSaved handler failed");
        }
    }

    public void OnItemRemoved(object? sender, ItemChangeEventArgs e)
    {
        var item = e.Item;
        if (item is null || !item.ChannelId.Equals(_lookup.ChannelId) || item.IsFolder || !_registry.Contains(item.ExternalId))
        {
            return;
        }

        _logger.LogInformation(
            "L0-RETENTION ItemRemoved item={ItemId} claim={Claim} oldParent={Parent} thread={Thread}",
            item.Id,
            item.ExternalId,
            item.ParentId,
            Environment.CurrentManagedThreadId);
        if (Interlocked.Exchange(ref _pending, 1) == 1)
        {
            return; // a refresh is already scheduled (debounce)
        }

        var delay = TimeSpan.FromSeconds(Math.Clamp(Plugin.Instance?.Configuration.L0RetentionDebounceSeconds ?? 5, 1, 120));
        _ = Task.Run(async () =>
        {
            await Task.Delay(delay).ConfigureAwait(false);
            Interlocked.Exchange(ref _pending, 0);
            await RefreshAsync("ItemRemoved").ConfigureAwait(false);
        });
    }

    public async Task<string> RefreshAsync(string reason)
    {
        await _refreshLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var channel = _channelManager.GetChannel(_lookup.ChannelId.ToString("N", System.Globalization.CultureInfo.InvariantCulture));
            var folderId = L0RetentionRegistry.FolderId(_libraryManager);
            var gen = _registry.NextGeneration();
            var externalId = L0RetentionRegistry.Prefix + gen.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (_libraryManager.GetItemById(folderId) is not Folder folder)
            {
                folder = new Folder
                {
                    Id = folderId,
                    Name = "Odysee retention",
                    ChannelId = channel.Id,
                    ExternalId = externalId,
                    DateCreated = DateTime.UtcNow,
                    DateModified = DateTime.UtcNow,
                };
                _libraryManager.CreateItem(folder, null);
                _logger.LogInformation("L0-RETENTION folder created {FolderId} ext={Ext}", folderId, externalId);
            }
            else
            {
                folder.ExternalId = externalId;
                await folder.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, CancellationToken.None).ConfigureAwait(false);
                _logger.LogInformation("L0-RETENTION folder ext -> {Ext}", externalId);
            }

            var started = DateTime.UtcNow;
            var result = await _channelManager.GetChannelItemsInternal(
                new InternalItemsQuery { ChannelIds = new[] { channel.Id }, ParentId = folder.Id },
                new Progress<double>(),
                CancellationToken.None).ConfigureAwait(false);
            var msg = $"refresh({reason}) gen={gen} children={result.TotalRecordCount} in {(DateTime.UtcNow - started).TotalMilliseconds:F0} ms ids=[{string.Join(",", result.Items.Select(i => i.Id.ToString("N")))}]";
            _logger.LogInformation("L0-RETENTION {Msg}", msg);
            return msg;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "L0-RETENTION refresh failed");
            return "error: " + ex.GetType().Name;
        }
        finally
        {
            _refreshLock.Release();
        }
    }
}
