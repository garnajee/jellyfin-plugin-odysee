using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Jellyfin.Plugin.Odysee.Diagnostics;

/// <summary>Capacité Odysee sollicitée (ADR-001 §2, ADR-006 §3).</summary>
public enum OdyseeCapability
{
    /// <summary>Catalogue (<c>claim_search</c>, <c>resolve</c>).</summary>
    Catalog,

    /// <summary>Recherche plein texte (lighthouse).</summary>
    Search,

    /// <summary>Flux (voie RSS, sonde MP4).</summary>
    Stream,

    /// <summary>Miniatures.</summary>
    Thumbnails,

    /// <summary>Authentification (phase 5).</summary>
    Auth,
}

/// <summary>Compteurs simples (ADR-006 §3). Les valeurs sont remises à zéro au redémarrage.</summary>
public enum PluginCounter
{
    /// <summary>Résolutions RSS (preuve que le listage ne touche pas la voie RSS).</summary>
    RssResolutions,

    /// <summary>URL signées servies depuis le cache.</summary>
    RssResolutionsFromCache,

    /// <summary>Claims refusés par la garde financière.</summary>
    GuardRefusals,

    /// <summary>Requêtes refusées 401/403 sur les routes du plugin.</summary>
    AccessDenied,

    /// <summary>Routes de transcodage, remux ou HLS refusées.</summary>
    TranscodeRoutesRefused,

    /// <summary>Réponses 429 reçues d'Odysee.</summary>
    UpstreamRateLimited,

    /// <summary>Miniatures refusées par la politique anti-SSRF.</summary>
    ThumbnailsRefusedBySsrfPolicy,

    /// <summary>Recherches rendues avant la fin de la matérialisation (délai ou abandon du client).</summary>
    SearchServedPartially,

    /// <summary>Recherches refusées par le quota de nouveaux termes (ADR-002 §7).</summary>
    SearchQuotaRefused,

    /// <summary>Matérialisations de recherche en échec.</summary>
    SearchMaterializationFailures,

    /// <summary>Requêtes refusées par le point loopback (marqueur, ticket, connexion, en-têtes, Host).</summary>
    RelayRefused,

    /// <summary>Redirections servies par le point loopback.</summary>
    RelayRedirects,

    /// <summary>Lectures refusées par le budget (<c>RateLimitExceeded</c> ou 429 au filtre de flux).</summary>
    PlaybackRateLimited,

    /// <summary>Cibles de redirection signées refusées (forme, hôte, DNS non public ; RS-M9).</summary>
    RedirectTargetsRejected,

    /// <summary>Sondes MP4 réussies.</summary>
    CodecProbes,

    /// <summary>Sondes MP4 en échec (repli h264/aac non vérifié).</summary>
    CodecProbeFailures,

    /// <summary>Sources construites avec le repli h264/aac non vérifié.</summary>
    CodecUnverified,

    /// <summary>Lectures refusées parce que le codec n'a pas pu être vérifié (option d'administration, ADR-003 §5).</summary>
    CodecRefusedUnverified,

    /// <summary>
    /// Requêtes de recherche globale ignorées faute de préfixe <c>ody:</c> (aucun appel Odysee ; v0.2.0 étape B). Le
    /// client Web lance ~7 requêtes par saisie : ce compteur compte des requêtes, pas des saisies.
    /// </summary>
    SearchPrefixMiss,

    /// <summary>Chaînes trouvées par la recherche <c>ody:</c> et retenues par la garde.</summary>
    SearchChannelsFound,
}

/// <summary>Instantané immuable des statistiques.</summary>
/// <param name="StartedAt">Instant de démarrage (remise à zéro).</param>
/// <param name="Counters">Compteurs.</param>
/// <param name="Calls">Appels Odysee par capacité.</param>
/// <param name="Failures">Échecs Odysee par capacité.</param>
public sealed record MetricsSnapshot(
    DateTimeOffset StartedAt,
    IReadOnlyDictionary<PluginCounter, long> Counters,
    IReadOnlyDictionary<OdyseeCapability, long> Calls,
    IReadOnlyDictionary<OdyseeCapability, long> Failures);

/// <summary>Temps de réponse d'une capacité sur la dernière heure glissante (ADR-006 §3).</summary>
/// <param name="Count">Nombre de mesures retenues.</param>
/// <param name="P50Milliseconds">Médiane, en ms.</param>
/// <param name="P95Milliseconds">95e centile, en ms.</param>
public sealed record LatencySnapshot(int Count, double P50Milliseconds, double P95Milliseconds);

/// <summary>
/// Statistiques en mémoire, à compteurs atomiques (ADR-006 §3). Aucune donnée privée : uniquement des nombres.
/// Les temps de réponse p50/p95 viennent d'un anneau de 256 mesures par capacité, sur 1 h glissante.
/// </summary>
public sealed class PluginMetrics
{
    /// <summary>Nombre de mesures de temps de réponse conservées par capacité.</summary>
    public const int LatencySamples = 256;

    /// <summary>Fenêtre glissante des temps de réponse.</summary>
    public static readonly TimeSpan LatencyWindow = TimeSpan.FromHours(1);

    private readonly long[] _counters = new long[Enum.GetValues<PluginCounter>().Length];
    private readonly long[] _calls = new long[Enum.GetValues<OdyseeCapability>().Length];
    private readonly long[] _failures = new long[Enum.GetValues<OdyseeCapability>().Length];
    private readonly TimeProvider _timeProvider;
    private readonly DateTimeOffset _startedAt;
    private readonly (DateTimeOffset At, double Milliseconds)[][] _latencies;
    private readonly int[] _latencyNext = new int[Enum.GetValues<OdyseeCapability>().Length];
    private readonly int[] _latencyCount = new int[Enum.GetValues<OdyseeCapability>().Length];
    private readonly object _latencyLock = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="PluginMetrics"/> class.
    /// </summary>
    /// <param name="timeProvider">Horloge (null = système).</param>
    public PluginMetrics(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _startedAt = _timeProvider.GetUtcNow();
        _latencies = new (DateTimeOffset, double)[Enum.GetValues<OdyseeCapability>().Length][];
        for (var i = 0; i < _latencies.Length; i++)
        {
            _latencies[i] = new (DateTimeOffset, double)[LatencySamples];
        }
    }

    /// <summary>
    /// Incrémente un compteur.
    /// </summary>
    /// <param name="counter">Compteur.</param>
    public void Increment(PluginCounter counter) => Interlocked.Increment(ref _counters[Index(counter)]);

    /// <summary>
    /// Enregistre un appel Odysee.
    /// </summary>
    /// <param name="capability">Capacité.</param>
    /// <param name="success">Vrai si l'appel a réussi.</param>
    /// <param name="elapsed">Durée de l'appel (null = non mesurée).</param>
    public void RecordCall(OdyseeCapability capability, bool success, TimeSpan? elapsed = null)
    {
        var index = Index(capability);
        if (elapsed is { } duration)
        {
            lock (_latencyLock)
            {
                _latencies[index][_latencyNext[index]] = (_timeProvider.GetUtcNow(), duration.TotalMilliseconds);
                _latencyNext[index] = (_latencyNext[index] + 1) % LatencySamples;
                _latencyCount[index] = Math.Min(_latencyCount[index] + 1, LatencySamples);
            }
        }

        Interlocked.Increment(ref _calls[index]);
        if (!success)
        {
            Interlocked.Increment(ref _failures[index]);
        }
    }

    /// <summary>
    /// Prend un instantané.
    /// </summary>
    /// <returns>L'instantané.</returns>
    public MetricsSnapshot Snapshot()
    {
        var counters = new Dictionary<PluginCounter, long>();
        foreach (var counter in Enum.GetValues<PluginCounter>())
        {
            counters[counter] = Interlocked.Read(ref _counters[(int)counter]);
        }

        var calls = new Dictionary<OdyseeCapability, long>();
        var failures = new Dictionary<OdyseeCapability, long>();
        foreach (var capability in Enum.GetValues<OdyseeCapability>())
        {
            calls[capability] = Interlocked.Read(ref _calls[(int)capability]);
            failures[capability] = Interlocked.Read(ref _failures[(int)capability]);
        }

        return new MetricsSnapshot(_startedAt, counters, calls, failures);
    }

    /// <summary>
    /// Médiane et 95e centile des temps de réponse de la dernière heure.
    /// </summary>
    /// <param name="capability">Capacité.</param>
    /// <returns>Les centiles, ou null si aucune mesure n'est retenue.</returns>
    public LatencySnapshot? Latency(OdyseeCapability capability)
    {
        var index = Index(capability);
        var cutoff = _timeProvider.GetUtcNow() - LatencyWindow;
        double[] values;
        lock (_latencyLock)
        {
            values = _latencies[index].Take(_latencyCount[index]).Where(s => s.At > cutoff).Select(s => s.Milliseconds).ToArray();
        }

        if (values.Length == 0)
        {
            return null;
        }

        Array.Sort(values);
        return new LatencySnapshot(values.Length, Percentile(values, 0.50), Percentile(values, 0.95));
    }

    private static double Percentile(double[] sorted, double fraction)
        => sorted[Math.Max(0, (int)Math.Ceiling(fraction * sorted.Length) - 1)];

    private static int Index(PluginCounter counter)
        => Enum.IsDefined(counter) ? (int)counter : throw new ArgumentOutOfRangeException(nameof(counter));

    private static int Index(OdyseeCapability capability)
        => Enum.IsDefined(capability) ? (int)capability : throw new ArgumentOutOfRangeException(nameof(capability));
}
