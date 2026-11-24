// SPIKE v0.2 (throwaway): synthetic per-user channels, no network call. Not production code.
#pragma warning disable CS1591, SA1600, SA1402, SA1649, CA1062, CA1822, CA1031, CA1002, CA2227, CA1819, SA1101, SA1309, SA1201, SA1204, SA1202, CA1307, CA1305, SA1600, SA1611, SA1615, CA1848, CA2254, CA1716, CA1040, SA1028, SA1513, SA1503, SA1116, SA1117, SA1118, CA1051, SA1401, SA1501
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.Spike;

public sealed class SpikeSlotStore
{
    private readonly ConcurrentDictionary<string, int> _slots = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();

    public int SlotCount { get; set; } = 3;

    public bool DynamicAssign { get; set; } = true;

    public bool Guard { get; set; }

    public bool CacheKey { get; set; }

    public string? Slot3NameOverride { get; set; }

    public long EnabledCalls;

    public long ItemCalls;

    public IReadOnlyDictionary<string, int> Snapshot() => new Dictionary<string, int>(_slots);

    public int? Get(string userId) => _slots.TryGetValue(Norm(userId), out var s) ? s : null;

    public int? GetOrAssign(string userId)
    {
        var key = Norm(userId);
        if (_slots.TryGetValue(key, out var s))
        {
            return s;
        }

        if (!DynamicAssign)
        {
            return null;
        }

        lock (_gate)
        {
            if (_slots.TryGetValue(key, out s))
            {
                return s;
            }

            for (var i = 1; i <= SlotCount; i++)
            {
                if (!_slots.Values.Contains(i))
                {
                    _slots[key] = i;
                    return i;
                }
            }
        }

        return null;
    }

    public void Set(string userId, int slot) => _slots[Norm(userId)] = slot;

    public void Clear() => _slots.Clear();

    public string? OwnerOf(int slot) => _slots.FirstOrDefault(kv => kv.Value == slot).Key;

    private static string Norm(string userId) => Guid.TryParse(userId, out var g) ? g.ToString("N") : userId;
}

public class SpikeChannel : IChannel, IHasCacheKey
{
    private readonly SpikeSlotStore _store;
    private readonly ILogger _logger;
    private readonly string _name;

    public SpikeChannel(int slot, string name, SpikeSlotStore store, ILogger logger)
    {
        Slot = slot;
        _name = name;
        _store = store;
        _logger = logger;
    }

    public int Slot { get; }

    public virtual string Name => _name;

    public string Description => "spike";

    public string DataVersion => "spike1";

    public string HomePageUrl => "https://odysee.com";

    public ChannelParentalRating ParentalRating => ChannelParentalRating.UsPG13;

    public InternalChannelFeatures GetChannelFeatures() => new()
    {
        ContentTypes = new List<ChannelMediaContentType> { ChannelMediaContentType.Clip },
        MediaTypes = new List<ChannelMediaType> { ChannelMediaType.Video },
        MaxPageSize = 50,
    };

    public bool IsEnabledFor(string userId)
    {
        Interlocked.Increment(ref _store.EnabledCalls);
        var slot = _store.GetOrAssign(userId);
        var ok = slot == Slot;
        _logger.LogInformation("SPIKE IsEnabledFor slot={Slot} user={User} assigned={Assigned} -> {Ok}", Slot, Short(userId), slot, ok);
        return ok;
    }

    public string? GetCacheKey(string? userId) => _store.CacheKey ? userId : null;

    public Task<ChannelItemResult> GetChannelItems(InternalChannelItemQuery query, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _store.ItemCalls);
        var user = query.UserId == Guid.Empty ? "(none)" : query.UserId.ToString("N");
        _logger.LogInformation("SPIKE GetChannelItems slot={Slot} user={User} folder={Folder}", Slot, Short(user), query.FolderId ?? "(root)");
        if (_store.Guard && query.UserId != Guid.Empty)
        {
            var owner = _store.OwnerOf(Slot);
            if (!string.Equals(owner, query.UserId.ToString("N"), StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogInformation("SPIKE guard refused slot={Slot}", Slot);
                throw new InvalidOperationException("spike guard: not the slot owner");
            }
        }

        var items = (query.FolderId ?? string.Empty) switch
        {
            "" => new List<ChannelItemInfo>
            {
                Folder("trending", "Tendances", ChannelFolderType.Container),
                Folder("search-x", "Recherche", ChannelFolderType.Container),
                Folder("kept", "Conservees", ChannelFolderType.Container),
                Folder("creator-a", "Zorglubcreator Alpha", ChannelFolderType.Container),
                Folder("creator-b", "Zorglubcreator Beta", ChannelFolderType.MusicArtist),
                Folder("creator-c", "Zorglubcreator Gamma", ChannelFolderType.Series),
            },
            "trending" => Videos("t", 3),
            "search-x" => Videos("s", 2),
            "kept" => Videos("k", 1),
            "creator-a" => Videos("ca", 1),
            "creator-b" => Videos("cb", 1),
            "creator-c" => Videos("cc", 1),
            _ => new List<ChannelItemInfo>(),
        };
        return Task.FromResult(new ChannelItemResult { Items = items, TotalRecordCount = items.Count });
    }

    public Task<DynamicImageResponse> GetChannelImage(ImageType type, CancellationToken cancellationToken)
        => Task.FromResult(new DynamicImageResponse { HasImage = false });

    public IEnumerable<ImageType> GetSupportedChannelImages() => Array.Empty<ImageType>();

    private static ChannelItemInfo Folder(string id, string name, ChannelFolderType type)
        => new() { Id = id, Name = name, Type = ChannelItemType.Folder, FolderType = type };

    private static List<ChannelItemInfo> Videos(string prefix, int count)
        => Enumerable.Range(1, count).Select(i => new ChannelItemInfo
        {
            Id = "spk-" + prefix + i,
            Name = "Spikevid " + prefix + i,
            Type = ChannelItemType.Media,
            ContentType = ChannelMediaContentType.Clip,
            MediaType = ChannelMediaType.Video,
            RunTimeTicks = TimeSpan.FromMinutes(10).Ticks,
            DateCreated = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc),
        }).ToList();

    private static string Short(string? id) => string.IsNullOrEmpty(id) ? "(none)" : id.Length > 4 ? id[..4] : id;
}

/// <summary>Distinct class (same assembly) for slot 3; its name can be overridden at runtime for the provider-matching test.</summary>
public sealed class SpikeChannelB : SpikeChannel
{
    private readonly SpikeSlotStore _store;

    public SpikeChannelB(int slot, string name, SpikeSlotStore store, ILogger logger)
        : base(slot, name, store, logger)
    {
        _store = store;
    }

    public override string Name => _store.Slot3NameOverride ?? base.Name;
}
