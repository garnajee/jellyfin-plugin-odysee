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
/// Dossier de recherche en mémoire (ADR-002 §7) : le terme n'existe QUE ici (jamais en base, sur disque, dans une clé
/// de cache ni dans un journal).
/// </summary>
public sealed class SearchEntry
{
    private readonly object _gate = new();
    private readonly SortedDictionary<int, Guid> _published = new();

    internal SearchEntry(string fingerprint, string nonce, Guid userId, string term, string termKey, DateTimeOffset now, int slot = 0)
    {
        Slot = slot;
        Fingerprint = fingerprint;
        Nonce = nonce;
        UserId = userId;
        Term = term;
        TermKey = termKey;
        CreatedAt = now;
        LastUsed = now;
    }

    /// <summary>Gets l'emplacement du canal privé de l'utilisateur (dossier « Recherche » où vivent les résultats).</summary>
    public int Slot { get; }

    /// <summary>Gets l'empreinte HMAC (utilisateur, terme).</summary>
    public string Fingerprint { get; }

    /// <summary>Gets l'aléa de création (suffixe de génération, ADR-002 §3 bis).</summary>
    public string Nonce { get; }

    /// <summary>Gets l'utilisateur (<see cref="Guid.Empty"/> pour l'anonyme).</summary>
    public Guid UserId { get; }

    /// <summary>Gets le terme, mémoire seulement.</summary>
    public string Term { get; }

    /// <summary>Gets l'empreinte du terme, commune aux utilisateurs (clé du cache Odysee).</summary>
    public string TermKey { get; }

    /// <summary>Gets l'identifiant de l'entrée : <c>search:&lt;empreinte&gt;:&lt;aléa&gt;</c> (mémoire seulement, jamais en base).</summary>
    public string ExternalId => ItemIdentityPrefix + Fingerprint + ":" + Nonce;

    /// <summary>Gets l'instant de création.</summary>
    public DateTimeOffset CreatedAt { get; }

    /// <summary>Gets or sets le dernier usage (modifié sous le verrou du magasin).</summary>
    internal DateTimeOffset LastUsed { get; set; }

    /// <summary>Gets or sets les claims retenus pour le dossier, lus par le canal.</summary>
    public IReadOnlyList<CatalogEntry> Claims { get; set; } = Array.Empty<CatalogEntry>();

    /// <summary>Gets or sets les chaînes trouvées (gardées), lues par le sous-dossier « Chaînes trouvées ».</summary>
    public IReadOnlyList<ChannelCandidate> Channels { get; set; } = Array.Empty<ChannelCandidate>();

    /// <summary>Gets the completion source de la matérialisation (retirée par la matérialisation elle-même).</summary>
    internal TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Gets a value indicating whether la matérialisation est terminée.</summary>
    public bool IsCompleted => Done.Task.IsCompleted;

    private static string ItemIdentityPrefix => Domain.ItemIdentity.SearchFolderPrefix;

    /// <summary>Publie un Id disponible, à son rang de pertinence.</summary>
    /// <param name="rank">Rang (0 = le plus pertinent).</param>
    /// <param name="id">Id Jellyfin.</param>
    public void Publish(int rank, Guid id)
    {
        lock (_gate)
        {
            _published[rank] = id;
        }
    }

    /// <summary>Instantané des Id disponibles, dans l'ordre de pertinence.</summary>
    /// <returns>Les Id.</returns>
    public IReadOnlyList<Guid> Snapshot()
    {
        lock (_gate)
        {
            return _published.Values.ToArray();
        }
    }
}

/// <summary>Résultat d'une demande de dossier.</summary>
/// <param name="Entry">Dossier (null si refusé sans dossier utilisable).</param>
/// <param name="Created">Vrai si l'appelant doit lancer la matérialisation.</param>
/// <param name="Refused">Vrai si le quota de nouveaux termes est dépassé (RS-H1).</param>
public readonly record struct SearchAcquisition(SearchEntry? Entry, bool Created, bool Refused);

/// <summary>
/// Table en mémoire des dossiers de recherche, sans aucune dépendance à l'hôte (le canal en dépend : ADR-002 §7).
/// Empreintes HMAC sous <c>search.key</c> (régénérable), quotas de nouveaux termes (6 par utilisateur et par 10 min,
/// 20 en anonyme), de dossiers (10 par utilisateur, 50 au total, éviction du moins récemment utilisé) et durée de vie de
/// 1 h.
/// </summary>
public sealed class SearchFolderStore : ISearchClaimSource
{
    /// <summary>Nom du fichier de clé.</summary>
    public const string KeyName = "search";

    /// <summary>Nouveaux termes par utilisateur et par fenêtre.</summary>
    public const int NewTermsPerUser = 6;

    /// <summary>Nouveaux termes en anonyme (global).</summary>
    public const int NewTermsAnonymous = 20;

    /// <summary>Dossiers par utilisateur.</summary>
    public const int FoldersPerUser = 10;

    /// <summary>Dossiers au total.</summary>
    public const int FoldersTotal = 50;

    /// <summary>Fenêtre du quota de nouveaux termes.</summary>
    public static readonly TimeSpan QuotaWindow = TimeSpan.FromMinutes(10);

    /// <summary>Durée de vie d'un dossier non utilisé.</summary>
    public static readonly TimeSpan FolderLifetime = TimeSpan.FromHours(1);

    private const string FolderDomain = "odysee:search-folder:";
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
    /// <param name="keys">Magasin de clés.</param>
    /// <param name="time">Horloge.</param>
    public SearchFolderStore(IPluginKeyStore keys, TimeProvider time)
    {
        _keys = keys;
        _time = time;
    }

    /// <summary>Gets the number of dossiers actifs.</summary>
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
    /// Calcule les empreintes d'un terme normalisé.
    /// </summary>
    /// <param name="userId">Utilisateur (<see cref="Guid.Empty"/> pour l'anonyme).</param>
    /// <param name="normalizedTerm">Terme normalisé.</param>
    /// <param name="folderFingerprint">Empreinte du dossier (26 caractères base32).</param>
    /// <param name="termKey">Empreinte du terme seul.</param>
    /// <returns>Faux si la clé de recherche est indisponible.</returns>
    public bool TryFingerprint(Guid userId, string normalizedTerm, out string folderFingerprint, out string termKey)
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
        var folderMessage = Encoding.UTF8.GetBytes(FolderDomain).Concat(user).Append((byte)0).Concat(term).ToArray();
        folderFingerprint = Base32(HMACSHA256.HashData(key, folderMessage))[..FingerprintLength];
        termKey = Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(TermDomain).Concat(term).ToArray()))[..32];
        return true;
    }

    /// <summary>Demande le dossier d'un (utilisateur, terme) ; applique les quotas.</summary>
    /// <param name="userId">Utilisateur ou anonyme.</param>
    /// <param name="normalizedTerm">Terme normalisé (clé de l'empreinte).</param>
    /// <param name="lookupTerm">Terme à rechercher (casse d'origine, pour les URL).</param>
    /// <param name="slot">Emplacement du canal privé de l'utilisateur.</param>
    /// <returns>Le résultat.</returns>
    public SearchAcquisition Acquire(Guid userId, string normalizedTerm, string lookupTerm, int slot = 0)
    {
        if (!TryFingerprint(userId, normalizedTerm, out var fingerprint, out var termKey))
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

            // Nouveau terme (ou terme en cache depuis plus de 5 min) : compte dans le quota (RS-H1).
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

            var entry = new SearchEntry(fingerprint, NewNonce(), userId, lookupTerm, termKey, now, slot);
            _entries[fingerprint] = entry;
            EvictLocked(userId, entry);
            return new SearchAcquisition(entry, true, false);
        }
    }

    /// <summary>Retrouve un dossier par l'Id externe de la liste du canal (<c>empreinte:aléa</c>).</summary>
    /// <param name="suffix">Id externe sans le préfixe <c>search:</c>.</param>
    /// <returns>Le dossier, ou null (redémarrage, purge, aléa périmé).</returns>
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
    /// Signature des recherches vivantes d'un emplacement : quand elle change (expiration), le dossier « Recherche »
    /// doit être relisté pour purger les résultats expirés.
    /// </summary>
    /// <param name="slot">Emplacement.</param>
    /// <returns>La signature (identifiants triés, mémoire seulement).</returns>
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
    /// Ids externes à conserver en base : dossiers actifs et dossiers remplacés depuis moins d'1 h. Retire d'abord les
    /// dossiers expirés (non utilisés depuis plus d'1 h, matérialisation terminée).
    /// </summary>
    /// <returns>Les Id externes vivants.</returns>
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
