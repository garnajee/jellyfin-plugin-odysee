using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Jellyfin.Plugin.Odysee.Security;

/// <summary>Settings of the read budget (ADR-003 §8, RS-H1). Default values of the ADR, to be measured in batch L12.</summary>
public sealed class RateLimiterOptions
{
    /// <summary>Gets or sets the number of distinct claims resolved through the RSS path over the window (household, one IP).</summary>
    /// <remarks>Source: <c>docs/odysee/api-inventory.md</c> §4.2 (429 beyond 2 distinct claims per 120 s).</remarks>
    public int GlobalNewClaimsPerWindow { get; set; } = 2;

    /// <summary>Gets or sets the sliding window of the global budget and of the buckets.</summary>
    public TimeSpan Window { get; set; } = TimeSpan.FromSeconds(120);

    /// <summary>Gets or sets the duration of a reservation without a stream request before it is returned.</summary>
    public TimeSpan ReservationHold { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Gets or sets the duration during which a read claim stays "committed" (free re-resolutions).</summary>
    public TimeSpan EngagedFor { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>Gets or sets the number of Odysee <c>PlaybackInfo</c> per user and per minute.</summary>
    public int PlaybackInfoPerUserPerMinute { get; set; } = 30;

    /// <summary>Gets or sets the number of simultaneous relays per user.</summary>
    public int MaxRelaysPerUser { get; set; } = 2;

    /// <summary>Gets or sets the global cap of simultaneous relays.</summary>
    public int MaxRelaysGlobal { get; set; } = 4;

    /// <summary>Gets or sets the number of stream requests per (user, claim) and per minute.</summary>
    public int StreamRequestsPerUserClaimPerMinute { get; set; } = 120;

    /// <summary>Gets or sets the global cap of RSS resolutions per window, active claims included (review L7, F2).</summary>
    public int GlobalRssResolutionsPerWindow { get; set; } = 6;

    /// <summary>Gets or sets the maximum number of claims committed simultaneously per user (review L7, F2).</summary>
    public int MaxEngagedClaimsPerUser { get; set; } = 3;

    /// <summary>Gets or sets the duration of the negative cache of a claim whose resolution failed (review L7, F2).</summary>
    public TimeSpan NegativeCacheDuration { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Gets or sets the memory of a probe without a 206: no readable source nor 302 during this delay (review L7, F1).</summary>
    public TimeSpan ProbeFailureMemory { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Gets or sets the number of <c>PlaybackInfo</c> per minute for calls without a user (API key, another user, invisible item).</summary>
    public int PlaybackInfoAnonymousPerMinute { get; set; } = 60;

    /// <summary>Gets or sets the maximum lifetime of a relay: an older lease is returned at the next access (review L7, F5).</summary>
    public TimeSpan RelayLeaseMaxAge { get; set; } = TimeSpan.FromHours(4);

    /// <summary>Gets the size of the per-user bucket: max(1, global - 1).</summary>
    public int UserBucket => Math.Max(1, GlobalNewClaimsPerWindow - 1);
}

/// <summary>Outcome of a reservation request.</summary>
public enum Admission
{
    /// <summary>Slot reserved in the user's bucket and in the global budget.</summary>
    Admitted,

    /// <summary>Claim already active (reserved, resolved or committed): nothing is counted.</summary>
    AlreadyActive,

    /// <summary>User's bucket full.</summary>
    RefusedUser,

    /// <summary>Household global budget exhausted.</summary>
    RefusedGlobal,

    /// <summary>Budget frozen after a 429 from Odysee (Retry-After).</summary>
    Frozen,
}

/// <summary>
/// Fairly shared read budget (ADR-003 §8, RS-H1). An entry = one admitted or resolved claim; it counts
/// during the window if it is confirmed (stream received or RSS resolution done), otherwise only for the duration of the
/// reservation (30 s), after which it is returned on its own. The user keys are opaque (fingerprints).
/// </summary>
public sealed class RateLimiter
{
    private readonly RateLimiterOptions _options;
    private readonly TimeProvider _time;
    private readonly object _lock = new();
    private readonly List<Entry> _entries = new();
    private readonly Dictionary<string, DateTimeOffset> _engaged = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, DateTimeOffset>> _engagedByUser = new(StringComparer.Ordinal);
    private readonly Queue<DateTimeOffset> _rssResolutions = new();
    private readonly Dictionary<string, Queue<DateTimeOffset>> _playbackInfo = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Queue<DateTimeOffset>> _streamRequests = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _relaysByUser = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _refusalsByUser = new(StringComparer.Ordinal);
    private readonly List<RelayLease> _leases = new();
    private int _relaysGlobal;
    private DateTimeOffset _frozenUntil = DateTimeOffset.MinValue;

    /// <summary>
    /// Initializes a new instance of the <see cref="RateLimiter"/> class.
    /// </summary>
    /// <param name="options">Settings (null = default values).</param>
    /// <param name="time">Clock (null = system).</param>
    public RateLimiter(RateLimiterOptions? options = null, TimeProvider? time = null)
    {
        _options = options ?? new RateLimiterOptions();
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Gets the settings.</summary>
    public RateLimiterOptions Options => _options;

    /// <summary>Gets a value indicating whether the budget is frozen (429 from Odysee).</summary>
    public bool IsFrozen
    {
        get
        {
            lock (_lock)
            {
                return _time.GetUtcNow() < _frozenUntil;
            }
        }
    }

    /// <summary>Gets a value indicating whether the global cap of RSS resolutions of the window is reached.</summary>
    public bool IsRssCapped
    {
        get
        {
            lock (_lock)
            {
                return RssCappedLocked(_time.GetUtcNow());
            }
        }
    }

    /// <summary>Gets the number of active relays.</summary>
    public int ActiveRelays
    {
        get
        {
            lock (_lock)
            {
                return _relaysGlobal;
            }
        }
    }

    /// <summary>
    /// Reserves a slot for a claim (filter before <c>PlaybackInfo</c> or <c>StreamGuardFilter</c>).
    /// </summary>
    /// <param name="userKey">Opaque key of the user.</param>
    /// <param name="claimId">Claim.</param>
    /// <returns>The outcome.</returns>
    public Admission TryReserve(string userKey, string claimId)
    {
        ArgumentException.ThrowIfNullOrEmpty(userKey);
        ArgumentException.ThrowIfNullOrEmpty(claimId);
        lock (_lock)
        {
            var now = _time.GetUtcNow();
            Prune(now);
            if (now < _frozenUntil)
            {
                CountRefusal(userKey);
                return Admission.Frozen;
            }

            if (IsActiveLocked(claimId, now))
            {
                return Admission.AlreadyActive;
            }

            var userClaims = _entries.Where(e => Counts(e, now) && string.Equals(e.UserKey, userKey, StringComparison.Ordinal))
                .Select(e => e.ClaimId).Distinct(StringComparer.Ordinal).Count();
            if (userClaims >= _options.UserBucket)
            {
                CountRefusal(userKey);
                return Admission.RefusedUser;
            }

            if (DistinctGlobalLocked(now) >= _options.GlobalNewClaimsPerWindow)
            {
                CountRefusal(userKey);
                return Admission.RefusedGlobal;
            }

            _entries.Add(new Entry(claimId, userKey, now));
            return Admission.Admitted;
        }
    }

    /// <summary>
    /// A stream request from this user for this claim has arrived: the reservation is no longer returnable and the
    /// claim becomes committed.
    /// </summary>
    /// <param name="userKey">Opaque key of the user.</param>
    /// <param name="claimId">Claim.</param>
    public void Confirm(string userKey, string claimId)
    {
        lock (_lock)
        {
            var now = _time.GetUtcNow();
            foreach (var entry in _entries)
            {
                if (string.Equals(entry.ClaimId, claimId, StringComparison.Ordinal)
                    && string.Equals(entry.UserKey, userKey, StringComparison.Ordinal))
                {
                    entry.Confirmed = true;
                }
            }

            // Per-user cap: beyond it, the claim is not committed (no free re-resolution after the window).
            if (!_engagedByUser.TryGetValue(userKey, out var mine))
            {
                mine = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
                _engagedByUser[userKey] = mine;
            }

            foreach (var key in mine.Where(p => now - p.Value >= _options.EngagedFor).Select(p => p.Key).ToList())
            {
                mine.Remove(key);
            }

            if (mine.ContainsKey(claimId) || mine.Count < _options.MaxEngagedClaimsPerUser)
            {
                mine[claimId] = now;
                _engaged[claimId] = now;
            }
        }
    }

    /// <summary>
    /// Indicates whether an RSS resolution is allowed for this claim: reservation in progress, claim resolved within the window or
    /// committed, and budget not frozen (reservation rule, ADR-003 §2).
    /// </summary>
    /// <param name="claimId">Claim.</param>
    /// <returns>True if the resolution is allowed.</returns>
    public bool CanResolve(string claimId)
    {
        lock (_lock)
        {
            var now = _time.GetUtcNow();
            Prune(now);
            return now >= _frozenUntil && !RssCappedLocked(now) && IsActiveLocked(claimId, now);
        }
    }

    /// <summary>
    /// Records a completed RSS resolution (cost incurred at Odysee): the reservation is no longer returnable; a
    /// re-resolution of a committed claim outside the window is recorded without being counted against any bucket.
    /// </summary>
    /// <param name="claimId">Claim.</param>
    public void RecordResolution(string claimId)
    {
        lock (_lock)
        {
            var now = _time.GetUtcNow();
            Prune(now);
            _rssResolutions.Enqueue(now);
            var found = false;
            foreach (var entry in _entries)
            {
                if (string.Equals(entry.ClaimId, claimId, StringComparison.Ordinal) && Counts(entry, now))
                {
                    entry.Confirmed = true;
                    found = true;
                }
            }

            if (!found)
            {
                _entries.Add(new Entry(claimId, null, now) { Confirmed = true });
            }
        }
    }

    /// <summary>Freezes the budget until the given instant (429 from Odysee, Retry-After).</summary>
    /// <param name="until">End of the freeze.</param>
    public void Freeze(DateTimeOffset until)
    {
        lock (_lock)
        {
            if (until > _frozenUntil)
            {
                _frozenUntil = until;
            }
        }
    }

    /// <summary>Counts a <c>PlaybackInfo</c> without an identifiable authenticated user (global counter).</summary>
    /// <returns>False if the limit is reached.</returns>
    public bool TryCountAnonymousPlaybackInfo()
        => TryCount(_playbackInfo, "\0anonymous", _options.PlaybackInfoAnonymousPerMinute, "anonymous");

    /// <summary>Counts a <c>PlaybackInfo</c> (limit per user and per minute).</summary>
    /// <param name="userKey">Opaque key of the user.</param>
    /// <returns>False if the limit is reached.</returns>
    public bool TryCountPlaybackInfo(string userKey)
        => TryCount(_playbackInfo, userKey, _options.PlaybackInfoPerUserPerMinute, userKey);

    /// <summary>Counts a stream request (limit per user and claim, and per minute).</summary>
    /// <param name="userKey">Opaque key of the user.</param>
    /// <param name="claimId">Claim.</param>
    /// <returns>False if the limit is reached.</returns>
    public bool TryCountStreamRequest(string userKey, string claimId)
        => TryCount(_streamRequests, userKey + "|" + claimId, _options.StreamRequestsPerUserClaimPerMinute, userKey);

    /// <summary>Takes a relay token (2 per user, global cap), returned at the end of the response.</summary>
    /// <param name="userKey">Opaque key of the user.</param>
    /// <returns>The lease, or null if the limit is reached.</returns>
    public IDisposable? TryAcquireRelay(string userKey)
    {
        lock (_lock)
        {
            ReapExpiredLeasesLocked(_time.GetUtcNow());
            var mine = _relaysByUser.GetValueOrDefault(userKey);
            if (mine >= _options.MaxRelaysPerUser || _relaysGlobal >= _options.MaxRelaysGlobal)
            {
                CountRefusal(userKey);
                return null;
            }

            _relaysByUser[userKey] = mine + 1;
            _relaysGlobal++;
            var lease = new RelayLease(this, userKey, _time.GetUtcNow());
            _leases.Add(lease);
            return lease;
        }
    }

    /// <summary>
    /// Returns the relay leases older than <see cref="RateLimiterOptions.RelayLeaseMaxAge"/>: a connection that never
    /// ends cannot occupy a relay indefinitely (review L7, F5). Same atomic exchange as
    /// <see cref="RelayLease.Dispose"/>: never a double return.
    /// </summary>
    /// <returns>The number of leases returned.</returns>
    public int ReapExpiredRelays()
    {
        lock (_lock)
        {
            return ReapExpiredLeasesLocked(_time.GetUtcNow());
        }
    }

    private int ReapExpiredLeasesLocked(DateTimeOffset now)
    {
        var reaped = 0;
        for (var i = _leases.Count - 1; i >= 0; i--)
        {
            var lease = _leases[i];
            if (now - lease.AcquiredAt >= _options.RelayLeaseMaxAge && lease.Expire())
            {
                reaped++;
            }
        }

        return reaped;
    }

    /// <summary>Refusals per user key (fingerprint), for the statistics (ADR-003 §8).</summary>
    /// <returns>Snapshot.</returns>
    public IReadOnlyDictionary<string, long> RefusalsByUser()
    {
        lock (_lock)
        {
            return new Dictionary<string, long>(_refusalsByUser, StringComparer.Ordinal);
        }
    }

    private static bool Counts(Entry entry, DateTimeOffset now, TimeSpan window, TimeSpan hold)
        => now - entry.CreatedAt < window && (entry.Confirmed || now - entry.CreatedAt < hold);

    private bool Counts(Entry entry, DateTimeOffset now) => Counts(entry, now, _options.Window, _options.ReservationHold);

    private bool RssCappedLocked(DateTimeOffset now)
    {
        while (_rssResolutions.Count > 0 && now - _rssResolutions.Peek() >= _options.Window)
        {
            _rssResolutions.Dequeue();
        }

        return _rssResolutions.Count >= _options.GlobalRssResolutionsPerWindow;
    }

    private int DistinctGlobalLocked(DateTimeOffset now)
        => _entries.Where(e => Counts(e, now)).Select(e => e.ClaimId).Distinct(StringComparer.Ordinal).Count();

    private bool IsActiveLocked(string claimId, DateTimeOffset now)
        => _entries.Any(e => string.Equals(e.ClaimId, claimId, StringComparison.Ordinal) && Counts(e, now))
           || (_engaged.TryGetValue(claimId, out var at) && now - at < _options.EngagedFor);

    private bool TryCount(Dictionary<string, Queue<DateTimeOffset>> map, string key, int limit, string userKey)
    {
        lock (_lock)
        {
            var now = _time.GetUtcNow();
            if (!map.TryGetValue(key, out var queue))
            {
                queue = new Queue<DateTimeOffset>();
                map[key] = queue;
            }

            while (queue.Count > 0 && now - queue.Peek() >= TimeSpan.FromMinutes(1))
            {
                queue.Dequeue();
            }

            if (queue.Count >= limit)
            {
                CountRefusal(userKey);
                return false;
            }

            queue.Enqueue(now);
            if (map.Count > 1024)
            {
                // Memory bound: keys without a recent request are forgotten.
                foreach (var stale in map.Where(p => p.Value.Count == 0 || now - p.Value.Last() >= TimeSpan.FromMinutes(1)).Select(p => p.Key).ToList())
                {
                    map.Remove(stale);
                }
            }

            return true;
        }
    }

    private void Prune(DateTimeOffset now)
    {
        _entries.RemoveAll(e => !Counts(e, now));
        if (_engagedByUser.Count > 256)
        {
            foreach (var user in _engagedByUser.Where(p => p.Value.Values.All(at => now - at >= _options.EngagedFor)).Select(p => p.Key).ToList())
            {
                _engagedByUser.Remove(user);
            }
        }

        if (_engaged.Count > 256)
        {
            foreach (var key in _engaged.Where(p => now - p.Value >= _options.EngagedFor).Select(p => p.Key).ToList())
            {
                _engaged.Remove(key);
            }
        }
    }

    private void CountRefusal(string userKey)
    {
        if (_refusalsByUser.Count < 256 || _refusalsByUser.ContainsKey(userKey))
        {
            _refusalsByUser[userKey] = _refusalsByUser.GetValueOrDefault(userKey) + 1;
        }
    }

    private void Release(RelayLease lease, string userKey)
    {
        lock (_lock)
        {
            _leases.Remove(lease);
            var mine = _relaysByUser.GetValueOrDefault(userKey);
            if (mine <= 1)
            {
                _relaysByUser.Remove(userKey);
            }
            else
            {
                _relaysByUser[userKey] = mine - 1;
            }

            _relaysGlobal = Math.Max(0, _relaysGlobal - 1);
        }
    }

    private sealed class Entry
    {
        public Entry(string claimId, string? userKey, DateTimeOffset createdAt)
        {
            ClaimId = claimId;
            UserKey = userKey;
            CreatedAt = createdAt;
        }

        public string ClaimId { get; }

        public string? UserKey { get; }

        public DateTimeOffset CreatedAt { get; }

        public bool Confirmed { get; set; }
    }

    private sealed class RelayLease : IDisposable
    {
        private readonly string _userKey;
        private RateLimiter? _owner;

        public RelayLease(RateLimiter owner, string userKey, DateTimeOffset acquiredAt)
        {
            _owner = owner;
            _userKey = userKey;
            AcquiredAt = acquiredAt;
        }

        public DateTimeOffset AcquiredAt { get; }

        /// <summary>Returns the lease (called under the limiter's lock). False if it was already returned.</summary>
        public bool Expire()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            if (owner is null)
            {
                return false;
            }

            owner.Release(this, _userKey);
            return true;
        }

        public void Dispose() => Expire();
    }
}
