using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Catalog;
using Jellyfin.Plugin.Odysee.Security;

namespace Jellyfin.Plugin.Odysee.Search;

/// <summary>
/// In-memory search folder (ADR-002 §7): the term exists ONLY here (never in the database, on disk, in a cache key
/// or in a log).
/// </summary>
public sealed class SearchEntry
{
    private readonly object _gate = new();
    private readonly SortedDictionary<int, Guid> _published = new();

    internal SearchEntry(string fingerprint, string nonce, Guid userId, string term, string termKey, DateTimeOffset now, int slot = 0, bool channelsOnly = false)
    {
        Slot = slot;
        ChannelsOnly = channelsOnly;
        Fingerprint = fingerprint;
        Nonce = nonce;
        UserId = userId;
        Term = term;
        TermKey = termKey;
        CreatedAt = now;
        LastUsed = now;
    }

    /// <summary>Gets the slot of the user's private channel (the "Search" folder where results live).</summary>
    public int Slot { get; }

    /// <summary>
    /// Gets a value indicating whether the search looks for channels only (channel prefix, v0.4.0): no video search,
    /// no video in the folder.
    /// </summary>
    public bool ChannelsOnly { get; }

    /// <summary>Gets the HMAC fingerprint (user, term, mode).</summary>
    public string Fingerprint { get; }

    /// <summary>Gets the creation nonce (generation suffix, ADR-002 §3 bis).</summary>
    public string Nonce { get; }

    /// <summary>Gets the user (<see cref="Guid.Empty"/> for anonymous).</summary>
    public Guid UserId { get; }

    /// <summary>Gets the term, memory only.</summary>
    public string Term { get; }

    /// <summary>Gets the fingerprint of the term, common to all users (Odysee cache key).</summary>
    public string TermKey { get; }

    /// <summary>Gets the entry identifier: <c>search:&lt;fingerprint&gt;:&lt;nonce&gt;</c> (memory only, never in the database).</summary>
    public string ExternalId => ItemIdentityPrefix + Fingerprint + ":" + Nonce;

    /// <summary>Gets the creation time.</summary>
    public DateTimeOffset CreatedAt { get; }

    /// <summary>Gets or sets the last use (modified under the store lock).</summary>
    internal DateTimeOffset LastUsed { get; set; }

    /// <summary>Gets or sets the claims retained for the folder, read by the channel.</summary>
    public IReadOnlyList<CatalogEntry> Claims { get; set; } = Array.Empty<CatalogEntry>();

    /// <summary>Gets or sets the channels found (kept), read by the "Found channels" sub-folder.</summary>
    public IReadOnlyList<ChannelCandidate> Channels { get; set; } = Array.Empty<ChannelCandidate>();

    /// <summary>Gets the completion source of the materialization (removed by the materialization itself).</summary>
    internal TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Gets a value indicating whether the materialization is complete.</summary>
    public bool IsCompleted => Done.Task.IsCompleted;

    private static string ItemIdentityPrefix => Domain.ItemIdentity.SearchFolderPrefix;

    /// <summary>Publishes an available Id, at its relevance rank.</summary>
    /// <param name="rank">Rank (0 = the most relevant).</param>
    /// <param name="id">Jellyfin Id.</param>
    public void Publish(int rank, Guid id)
    {
        lock (_gate)
        {
            _published[rank] = id;
        }
    }

    /// <summary>Snapshot of the available Ids, in relevance order.</summary>
    /// <returns>The Ids.</returns>
    public IReadOnlyList<Guid> Snapshot()
    {
        lock (_gate)
        {
            return _published.Values.ToArray();
        }
    }
}

/// <summary>Result of a folder request.</summary>
/// <param name="Entry">Folder (null if refused without a usable folder).</param>
/// <param name="Created">True if the caller must start the materialization.</param>
/// <param name="Refused">True if the quota of new terms is exceeded (RS-H1).</param>
public readonly record struct SearchAcquisition(SearchEntry? Entry, bool Created, bool Refused);

/// <summary>
/// In-memory table of search folders, with no dependency on the host (the channel depends on it: ADR-002 §7).
/// HMAC fingerprints under <c>search.key</c> (regenerable), quotas of new terms (6 per user per 10 min,
/// 20 anonymous), of folders (10 per user, 50 in total, least-recently-used eviction) and lifetime of
/// 1 h.
/// </summary>
public sealed class SearchFolderStore : ISearchClaimSource
{
    /// <summary>Name of the key file.</summary>
    public const string KeyName = "search";

    /// <summary>New terms per user per window.</summary>
    public const int NewTermsPerUser = 6;

    /// <summary>New terms for anonymous (global).</summary>
    public const int NewTermsAnonymous = 20;

    /// <summary>Folders per user.</summary>
    public const int FoldersPerUser = 10;

    /// <summary>Folders in total.</summary>
    public const int FoldersTotal = 50;

    /// <summary>Window of the new-terms quota.</summary>
    public static readonly TimeSpan QuotaWindow = TimeSpan.FromMinutes(10);

    /// <summary>Lifetime of an unused folder.</summary>
    public static readonly TimeSpan FolderLifetime = TimeSpan.FromHours(1);

    private const string FolderDomain = "odysee:search-folder:";
    private const string ChannelFolderDomain = "odysee:search-folder-channels:";
    private const string TermDomain = "odysee:search-term:";
    private const int FingerprintLength = 26;
    private const string Base32Alphabet = "abcdefghijklmnopqrstuvwxyz234567";

    private readonly IPluginKeyStore _keys;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly Dictionary<string, SearchEntry> _entries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _retired = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, List<DateTimeOffset>> _newTerms = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="SearchFolderStore"/> class.
    /// </summary>
    /// <param name="keys">Key store.</param>
    /// <param name="time">Clock.</param>
    public SearchFolderStore(IPluginKeyStore keys, TimeProvider time)
    {
        _keys = keys;
        _time = time;
    }

    /// <summary>Gets the number of active folders.</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    /// <summary>
    /// Computes the fingerprints of a normalized term.
    /// </summary>
    /// <param name="userId">User (<see cref="Guid.Empty"/> for anonymous).</param>
    /// <param name="normalizedTerm">Normalized term.</param>
    /// <param name="folderFingerprint">Folder fingerprint (26 base32 characters).</param>
    /// <param name="termKey">Fingerprint of the term alone.</param>
    /// <param name="channelsOnly">Channel-only search: its own folder fingerprint (never shared with the general search
    /// of the same term); the term fingerprint (Odysee cache key) is the same.</param>
    /// <returns>False if the search key is unavailable.</returns>
    public bool TryFingerprint(Guid userId, string normalizedTerm, out string folderFingerprint, out string termKey, bool channelsOnly = false)
    {
        ArgumentNullException.ThrowIfNull(normalizedTerm);
        folderFingerprint = string.Empty;
        termKey = string.Empty;
        var loaded = _keys.GetOrCreateKey(KeyName, CorruptKeyPolicy.Regenerate);
        if (loaded.Key is not { } memory)
        {
            return false;
        }

        var key = memory.Span;
        var term = Encoding.UTF8.GetBytes(normalizedTerm);
        var user = Encoding.UTF8.GetBytes(userId.ToString("N", CultureInfo.InvariantCulture));
        var folderMessage = Encoding.UTF8.GetBytes(channelsOnly ? ChannelFolderDomain : FolderDomain).Concat(user).Append((byte)0).Concat(term).ToArray();
        folderFingerprint = Base32(HMACSHA256.HashData(key, folderMessage))[..FingerprintLength];
        termKey = Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(TermDomain).Concat(term).ToArray()))[..32];
        return true;
    }

    /// <summary>Requests the folder of a (user, term); applies the quotas.</summary>
    /// <param name="userId">User or anonymous.</param>
    /// <param name="normalizedTerm">Normalized term (fingerprint key).</param>
    /// <param name="lookupTerm">Term to search for (original case, for URLs).</param>
    /// <param name="slot">Slot of the user's private channel.</param>
    /// <param name="channelsOnly">Channel-only search (same quotas as the general search).</param>
    /// <returns>The result.</returns>
    public SearchAcquisition Acquire(Guid userId, string normalizedTerm, string lookupTerm, int slot = 0, bool channelsOnly = false)
    {
        if (!TryFingerprint(userId, normalizedTerm, out var fingerprint, out var termKey, channelsOnly))
        {
            return new SearchAcquisition(null, false, false);
        }

        var now = _time.GetUtcNow();
        lock (_gate)
        {
            SweepLocked(now);
            _entries.TryGetValue(fingerprint, out var existing);
            if (existing is not null && existing.Slot == slot && (!existing.IsCompleted || now - existing.CreatedAt < OdyseeConstants.ResponseCacheDuration))
            {
                existing.LastUsed = now;
                return new SearchAcquisition(existing, false, false);
            }

            // New term (or term cached for more than 5 min): counts in the quota (RS-H1).
            if (!_newTerms.TryGetValue(userId, out var stamps))
            {
                stamps = new List<DateTimeOffset>();
                _newTerms[userId] = stamps;
            }

            stamps.RemoveAll(s => now - s >= QuotaWindow);
            var limit = userId == Guid.Empty ? NewTermsAnonymous : NewTermsPerUser;
            if (stamps.Count >= limit)
            {
                return new SearchAcquisition(existing, false, true);
            }

            stamps.Add(now);
            if (existing is not null)
            {
                _retired[existing.ExternalId] = now + FolderLifetime;
            }

            var entry = new SearchEntry(fingerprint, NewNonce(), userId, lookupTerm, termKey, now, slot, channelsOnly);
            _entries[fingerprint] = entry;
            EvictLocked(userId, entry);
            return new SearchAcquisition(entry, true, false);
        }
    }

    /// <summary>Finds a folder by the external Id of the channel's list (<c>fingerprint:nonce</c>).</summary>
    /// <param name="suffix">External Id without the <c>search:</c> prefix.</param>
    /// <returns>The folder, or null (restart, purge, stale nonce).</returns>
    public SearchEntry? Resolve(string suffix)
    {
        ArgumentNullException.ThrowIfNull(suffix);
        var parts = suffix.Split(':');
        if (parts.Length != 2)
        {
            return null;
        }

        lock (_gate)
        {
            if (_entries.TryGetValue(parts[0], out var entry) && string.Equals(entry.Nonce, parts[1], StringComparison.Ordinal))
            {
                entry.LastUsed = _time.GetUtcNow();
                return entry;
            }

            return null;
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<CatalogEntry> ClaimsForSlot(int slot)
    {
        List<SearchEntry> entries;
        lock (_gate)
        {
            SweepLocked(_time.GetUtcNow());
            entries = _entries.Values.Where(e => e.Slot == slot).OrderByDescending(e => e.CreatedAt).ToList();
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var claims = new List<CatalogEntry>();
        foreach (var entry in entries)
        {
            claims.AddRange(entry.Claims.Where(c => c.Claim.ClaimId is { } id && seen.Add(id)));
        }

        return claims;
    }

    /// <inheritdoc />
    public IReadOnlyList<ChannelCandidate> ChannelsForSlot(int slot)
    {
        List<SearchEntry> entries;
        lock (_gate)
        {
            SweepLocked(_time.GetUtcNow());
            entries = _entries.Values.Where(e => e.Slot == slot).OrderByDescending(e => e.CreatedAt).ToList();
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        return entries.SelectMany(e => e.Channels).Where(c => seen.Add(c.ClaimId)).ToList();
    }

    /// <summary>
    /// Signature of a slot's live searches: when it changes (expiry), the "Search" folder
    /// must be re-listed to purge expired results.
    /// </summary>
    /// <param name="slot">Slot.</param>
    /// <returns>The signature (sorted identifiers, memory only).</returns>
    public string LiveSignature(int slot)
    {
        lock (_gate)
        {
            SweepLocked(_time.GetUtcNow());
            return string.Join(',', _entries.Values.Where(e => e.Slot == slot && e.IsCompleted).Select(e => e.ExternalId).Order(StringComparer.Ordinal));
        }
    }

    /// <inheritdoc />
    public void ForgetSlot(int slot)
    {
        lock (_gate)
        {
            foreach (var key in _entries.Where(p => p.Value.Slot == slot && p.Value.IsCompleted).Select(p => p.Key).ToList())
            {
                _entries.Remove(key);
            }
        }
    }

    /// <summary>
    /// External Ids to keep in the database: active folders and folders replaced less than 1 h ago. First removes the
    /// expired folders (unused for more than 1 h, materialization complete).
    /// </summary>
    /// <returns>The live external Ids.</returns>
    public IReadOnlySet<string> LiveExternalIds()
    {
        lock (_gate)
        {
            SweepLocked(_time.GetUtcNow());
            var live = new HashSet<string>(_entries.Values.Select(e => e.ExternalId), StringComparer.Ordinal);
            live.UnionWith(_retired.Keys);
            return live;
        }
    }

    private static string Base32(ReadOnlySpan<byte> data)
    {
        var sb = new StringBuilder((data.Length * 8 / 5) + 1);
        int buffer = 0, bits = 0;
        foreach (var b in data)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                sb.Append(Base32Alphabet[(buffer >> (bits - 5)) & 31]);
                bits -= 5;
            }
        }

        if (bits > 0)
        {
            sb.Append(Base32Alphabet[(buffer << (5 - bits)) & 31]);
        }

        return sb.ToString();
    }

    private static string NewNonce() => Base32(RandomNumberGenerator.GetBytes(10));

    private void SweepLocked(DateTimeOffset now)
    {
        foreach (var expired in _entries.Where(p => p.Value.IsCompleted && now - p.Value.LastUsed >= FolderLifetime).Select(p => p.Key).ToList())
        {
            _entries.Remove(expired);
        }

        foreach (var expired in _retired.Where(p => p.Value <= now).Select(p => p.Key).ToList())
        {
            _retired.Remove(expired);
        }
    }

    private void EvictLocked(Guid userId, SearchEntry keep)
    {
        while (_entries.Values.Count(e => e.UserId == userId) > FoldersPerUser && EvictOldest(e => e.UserId == userId))
        {
        }

        while (_entries.Count > FoldersTotal && EvictOldest(_ => true))
        {
        }

        bool EvictOldest(Func<SearchEntry, bool> scope)
        {
            var victim = _entries.Values.Where(e => !ReferenceEquals(e, keep) && e.IsCompleted && scope(e)).OrderBy(e => e.LastUsed).FirstOrDefault();
            if (victim is null)
            {
                return false;
            }

            _entries.Remove(victim.Fingerprint);
            return true;
        }
    }
}
