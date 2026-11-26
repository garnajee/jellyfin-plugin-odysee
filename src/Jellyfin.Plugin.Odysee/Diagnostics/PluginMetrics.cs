using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Jellyfin.Plugin.Odysee.Diagnostics;

/// <summary>Odysee capability in use (ADR-001 §2, ADR-006 §3).</summary>
public enum OdyseeCapability
{
    /// <summary>Catalog (<c>claim_search</c>, <c>resolve</c>).</summary>
    Catalog,

    /// <summary>Full-text search (lighthouse).</summary>
    Search,

    /// <summary>Stream (RSS path, MP4 probe).</summary>
    Stream,

    /// <summary>Thumbnails.</summary>
    Thumbnails,

    /// <summary>Authentication (phase 5).</summary>
    Auth,
}

/// <summary>Simple counters (ADR-006 §3). Values are reset to zero on restart.</summary>
public enum PluginCounter
{
    /// <summary>RSS resolutions (proof that listing does not touch the RSS path).</summary>
    RssResolutions,

    /// <summary>Signed URLs served from the cache.</summary>
    RssResolutionsFromCache,

    /// <summary>Claims refused by the financial guard.</summary>
    GuardRefusals,

    /// <summary>Requests refused with 401/403 on the plugin routes.</summary>
    AccessDenied,

    /// <summary>Transcode, remux or HLS routes refused.</summary>
    TranscodeRoutesRefused,

    /// <summary>429 responses received from Odysee.</summary>
    UpstreamRateLimited,

    /// <summary>Thumbnails refused by the anti-SSRF policy.</summary>
    ThumbnailsRefusedBySsrfPolicy,

    /// <summary>Searches rendered before materialization finished (timeout or client abort).</summary>
    SearchServedPartially,

    /// <summary>Searches refused by the new-terms quota (ADR-002 §7).</summary>
    SearchQuotaRefused,

    /// <summary>Failed search materializations.</summary>
    SearchMaterializationFailures,

    /// <summary>Requests refused by the loopback endpoint (marker, ticket, connection, headers, Host).</summary>
    RelayRefused,

    /// <summary>Redirects served by the loopback endpoint.</summary>
    RelayRedirects,

    /// <summary>Reads refused by the budget (<c>RateLimitExceeded</c> or 429 at the stream filter).</summary>
    PlaybackRateLimited,

    /// <summary>Signed redirect targets refused (shape, host, non-public DNS; RS-M9).</summary>
    RedirectTargetsRejected,

    /// <summary>Successful MP4 probes.</summary>
    CodecProbes,

    /// <summary>Failed MP4 probes (unverified h264/aac fallback).</summary>
    CodecProbeFailures,

    /// <summary>Sources built with the unverified h264/aac fallback.</summary>
    CodecUnverified,

    /// <summary>Reads refused because the codec could not be verified (administration option, ADR-003 §5).</summary>
    CodecRefusedUnverified,

    /// <summary>
    /// Global search requests ignored for lack of the <c>ody:</c> prefix (no Odysee call; v0.2.0 step B). The
    /// Web client issues ~7 requests per keystroke batch: this counter counts requests, not inputs.
    /// </summary>
    SearchPrefixMiss,

    /// <summary>Channels found by the <c>ody:</c> search and retained by the guard.</summary>
    SearchChannelsFound,
}

/// <summary>Immutable snapshot of the statistics.</summary>
/// <param name="StartedAt">Start instant (reset to zero).</param>
/// <param name="Counters">Counters.</param>
/// <param name="Calls">Odysee calls per capability.</param>
/// <param name="Failures">Odysee failures per capability.</param>
public sealed record MetricsSnapshot(
    DateTimeOffset StartedAt,
    IReadOnlyDictionary<PluginCounter, long> Counters,
    IReadOnlyDictionary<OdyseeCapability, long> Calls,
    IReadOnlyDictionary<OdyseeCapability, long> Failures);

/// <summary>Response time of a capability over the last sliding hour (ADR-006 §3).</summary>
/// <param name="Count">Number of retained measurements.</param>
/// <param name="P50Milliseconds">Median, in ms.</param>
/// <param name="P95Milliseconds">95th percentile, in ms.</param>
public sealed record LatencySnapshot(int Count, double P50Milliseconds, double P95Milliseconds);

/// <summary>
/// In-memory statistics with atomic counters (ADR-006 §3). No private data: numbers only.
/// The p50/p95 response times come from a ring of 256 measurements per capability, over a sliding 1 h window.
/// </summary>
public sealed class PluginMetrics
{
    /// <summary>Number of response-time measurements kept per capability.</summary>
    public const int LatencySamples = 256;

    /// <summary>Sliding window of the response times.</summary>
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
    /// <param name="timeProvider">Clock (null = system).</param>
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
    /// Increments a counter.
    /// </summary>
    /// <param name="counter">Counter.</param>
    public void Increment(PluginCounter counter) => Interlocked.Increment(ref _counters[Index(counter)]);

    /// <summary>
    /// Records an Odysee call.
    /// </summary>
    /// <param name="capability">Capability.</param>
    /// <param name="success">True if the call succeeded.</param>
    /// <param name="elapsed">Duration of the call (null = not measured).</param>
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
    /// Takes a snapshot.
    /// </summary>
    /// <returns>The snapshot.</returns>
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
    /// Median and 95th percentile of the response times over the last hour.
    /// </summary>
    /// <param name="capability">Capability.</param>
    /// <returns>The percentiles, or null if no measurement is retained.</returns>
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
