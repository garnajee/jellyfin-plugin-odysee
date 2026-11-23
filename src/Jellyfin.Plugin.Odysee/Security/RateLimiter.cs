using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Jellyfin.Plugin.Odysee.Security;

/// <summary>Réglages du budget de lecture (ADR-003 §8, RS-H1). Valeurs par défaut de l'ADR, à mesurer au lot L12.</summary>
public sealed class RateLimiterOptions
{
    /// <summary>Gets or sets le nombre de claims distincts résolus par la voie RSS sur la fenêtre (foyer, une IP).</summary>
    /// <remarks>Source : <c>docs/odysee/api-inventory.md</c> §4.2 (429 au-delà de 2 claims distincts par 120 s).</remarks>
    public int GlobalNewClaimsPerWindow { get; set; } = 2;

    /// <summary>Gets or sets la fenêtre glissante du budget global et des seaux.</summary>
    public TimeSpan Window { get; set; } = TimeSpan.FromSeconds(120);

    /// <summary>Gets or sets la durée d'une réservation sans requête de flux avant restitution.</summary>
    public TimeSpan ReservationHold { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Gets or sets la durée pendant laquelle un claim lu reste « engagé » (re-résolutions gratuites).</summary>
    public TimeSpan EngagedFor { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>Gets or sets le nombre de <c>PlaybackInfo</c> Odysee par utilisateur et par minute.</summary>
    public int PlaybackInfoPerUserPerMinute { get; set; } = 30;

    /// <summary>Gets or sets le nombre de relais simultanés par utilisateur.</summary>
    public int MaxRelaysPerUser { get; set; } = 2;

    /// <summary>Gets or sets le plafond global de relais simultanés.</summary>
    public int MaxRelaysGlobal { get; set; } = 4;

    /// <summary>Gets or sets le nombre de requêtes de flux par (utilisateur, claim) et par minute.</summary>
    public int StreamRequestsPerUserClaimPerMinute { get; set; } = 120;

    /// <summary>Gets or sets le plafond global de résolutions RSS par fenêtre, claims actifs compris (revue L7, F2).</summary>
    public int GlobalRssResolutionsPerWindow { get; set; } = 6;

    /// <summary>Gets or sets le nombre maximal de claims engagés simultanément par utilisateur (revue L7, F2).</summary>
    public int MaxEngagedClaimsPerUser { get; set; } = 3;

    /// <summary>Gets or sets la durée du cache négatif d'un claim dont la résolution a échoué (revue L7, F2).</summary>
    public TimeSpan NegativeCacheDuration { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Gets or sets la mémoire d'une sonde sans 206 : pas de source lisible ni de 302 pendant ce délai (revue L7, F1).</summary>
    public TimeSpan ProbeFailureMemory { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Gets or sets le nombre de <c>PlaybackInfo</c> par minute pour les appels sans utilisateur (clé API, autre utilisateur, élément invisible).</summary>
    public int PlaybackInfoAnonymousPerMinute { get; set; } = 60;

    /// <summary>Gets or sets la durée de vie maximale d'un relais : un bail plus ancien est rendu au prochain accès (revue L7, F5).</summary>
    public TimeSpan RelayLeaseMaxAge { get; set; } = TimeSpan.FromHours(4);

    /// <summary>Gets la taille du seau par utilisateur : max(1, global − 1).</summary>
    public int UserBucket => Math.Max(1, GlobalNewClaimsPerWindow - 1);
}

/// <summary>Issue d'une demande de réservation.</summary>
public enum Admission
{
    /// <summary>Créneau réservé dans le seau de l'utilisateur et dans le budget global.</summary>
    Admitted,

    /// <summary>Claim déjà actif (réservé, résolu ou engagé) : rien n'est décompté.</summary>
    AlreadyActive,

    /// <summary>Seau de l'utilisateur plein.</summary>
    RefusedUser,

    /// <summary>Budget global du foyer épuisé.</summary>
    RefusedGlobal,

    /// <summary>Budget gelé après un 429 d'Odysee (Retry-After).</summary>
    Frozen,
}

/// <summary>
/// Budget de lecture partagé équitablement (ADR-003 §8, RS-H1). Une entrée = un claim admis ou résolu ; elle compte
/// pendant la fenêtre si elle est confirmée (flux reçu ou résolution RSS faite), sinon pendant la seule durée de
/// réservation (30 s), après quoi elle est rendue d'elle-même. Les clés d'utilisateur sont opaques (empreintes).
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
    /// <param name="options">Réglages (null = valeurs par défaut).</param>
    /// <param name="time">Horloge (null = système).</param>
    public RateLimiter(RateLimiterOptions? options = null, TimeProvider? time = null)
    {
        _options = options ?? new RateLimiterOptions();
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Gets les réglages.</summary>
    public RateLimiterOptions Options => _options;

    /// <summary>Gets a value indicating whether le budget est gelé (429 d'Odysee).</summary>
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

    /// <summary>Gets a value indicating whether le plafond global de résolutions RSS de la fenêtre est atteint.</summary>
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

    /// <summary>Gets le nombre de relais actifs.</summary>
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
    /// Réserve un créneau pour un claim (filtre avant <c>PlaybackInfo</c> ou <c>StreamGuardFilter</c>).
    /// </summary>
    /// <param name="userKey">Clé opaque de l'utilisateur.</param>
    /// <param name="claimId">Claim.</param>
    /// <returns>L'issue.</returns>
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
    /// Une requête de flux de cet utilisateur pour ce claim est arrivée : la réservation n'est plus restituable et le
    /// claim devient engagé.
    /// </summary>
    /// <param name="userKey">Clé opaque de l'utilisateur.</param>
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

            // Plafond par utilisateur : au-delà, le claim n'est pas engagé (pas de re-résolution gratuite après la fenêtre).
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
    /// Indique si une résolution RSS est permise pour ce claim : réservation en cours, claim résolu dans la fenêtre ou
    /// engagé, et budget non gelé (règle de réservation, ADR-003 §2).
    /// </summary>
    /// <param name="claimId">Claim.</param>
    /// <returns>Vrai si la résolution est permise.</returns>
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
    /// Enregistre une résolution RSS faite (coût engagé chez Odysee) : la réservation n'est plus restituable ; une
    /// re-résolution d'un claim engagé hors fenêtre est inscrite sans être décomptée d'aucun seau.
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

    /// <summary>Gèle le budget jusqu'à l'instant donné (429 d'Odysee, Retry-After).</summary>
    /// <param name="until">Fin du gel.</param>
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

    /// <summary>Compte un <c>PlaybackInfo</c> sans utilisateur authentifié identifiable (compteur global).</summary>
    /// <returns>Faux si la limite est atteinte.</returns>
    public bool TryCountAnonymousPlaybackInfo()
        => TryCount(_playbackInfo, "\0anonymous", _options.PlaybackInfoAnonymousPerMinute, "anonymous");

    /// <summary>Compte un <c>PlaybackInfo</c> (limite par utilisateur et par minute).</summary>
    /// <param name="userKey">Clé opaque de l'utilisateur.</param>
    /// <returns>Faux si la limite est atteinte.</returns>
    public bool TryCountPlaybackInfo(string userKey)
        => TryCount(_playbackInfo, userKey, _options.PlaybackInfoPerUserPerMinute, userKey);

    /// <summary>Compte une requête de flux (limite par utilisateur et claim, et par minute).</summary>
    /// <param name="userKey">Clé opaque de l'utilisateur.</param>
    /// <param name="claimId">Claim.</param>
    /// <returns>Faux si la limite est atteinte.</returns>
    public bool TryCountStreamRequest(string userKey, string claimId)
        => TryCount(_streamRequests, userKey + "|" + claimId, _options.StreamRequestsPerUserClaimPerMinute, userKey);

    /// <summary>Prend un jeton de relais (2 par utilisateur, plafond global), rendu à la fin de la réponse.</summary>
    /// <param name="userKey">Clé opaque de l'utilisateur.</param>
    /// <returns>Le bail, ou null si la limite est atteinte.</returns>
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
    /// Rend les baux de relais plus anciens que <see cref="RateLimiterOptions.RelayLeaseMaxAge"/> : une connexion qui ne
    /// se termine jamais ne peut pas occuper un relais indéfiniment (revue L7, F5). Même échange atomique que
    /// <see cref="RelayLease.Dispose"/> : jamais de double restitution.
    /// </summary>
    /// <returns>Le nombre de baux rendus.</returns>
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

    /// <summary>Refus par clé d'utilisateur (empreinte), pour les statistiques (ADR-003 §8).</summary>
    /// <returns>Instantané.</returns>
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
                // Borne mémoire : on oublie les clés sans requête récente.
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

        /// <summary>Rend le bail (appelé sous le verrou du limiteur). Faux s'il était déjà rendu.</summary>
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
