using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Configuration;
using Jellyfin.Plugin.Odysee.Diagnostics;
using Jellyfin.Plugin.Odysee.Security;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.Playback;

/// <summary>
/// Dynamic source of an Odysee item (<c>IRequiresMediaInfoCallback</c>, ADR-003 §2, VERIFIED L0.1).
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>A single source: <c>Protocol=Http</c>, <c>Container=mp4</c>, <c>Path</c> = loopback endpoint computed at
/// runtime, <c>IsRemote=false</c>, <c>RequiredHttpHeaders["User-Agent"]</c> = claim marker, actual codecs
/// (<see cref="CodecStore"/>) or h264/aac fallback, <c>SupportsProbing=false</c>.</item>
/// <item>Reservation rule: RSS resolution and the probe happen only if a reservation exists for this claim
/// and its codecs are unknown. Otherwise: no network call.</item>
/// <item>The host caches the result for 5 min per external Id, empty lists included: empty list only for a stable
/// refusal (unavailable, guard); a transient error yields the fallback source.</item>
/// </list>
/// </remarks>
public sealed class DynamicSourceFactory
{
    /// <summary>Video codec assumed when the probe did not succeed (ADR-003 §5).</summary>
    public const string FallbackVideoCodec = "h264";

    /// <summary>Audio codec assumed when the probe did not succeed.</summary>
    public const string FallbackAudioCodec = "aac";

    private readonly PlaybackGate _gate;
    private readonly RateLimiter _limiter;
    private readonly SignedUrlResolver _resolver;
    private readonly CodecStore _codecs;
    private readonly ProbeHttpClient _probeClient;
    private readonly RelayAddress _relayAddress;
    private readonly RelayMarker _marker;
    private readonly IHttpContextAccessor _http;
    private readonly PluginMetrics? _metrics;
    private readonly ILogger<DynamicSourceFactory> _logger;
    private readonly IOdyseeSettings? _settings;

    /// <summary>
    /// Initializes a new instance of the <see cref="DynamicSourceFactory"/> class.
    /// </summary>
    /// <param name="gate">Item identification.</param>
    /// <param name="limiter">Budget.</param>
    /// <param name="resolver">Signed URL.</param>
    /// <param name="codecs">Known codecs.</param>
    /// <param name="probeClient">Probe client.</param>
    /// <param name="relayAddress">Loopback endpoint address.</param>
    /// <param name="marker">Relay marker.</param>
    /// <param name="http">Current request (outcome noted for <c>PlaybackInfo</c>).</param>
    /// <param name="logger">Logger.</param>
    /// <param name="metrics">Counters (optional).</param>
    /// <param name="settings">Settings (master switch, codec option).</param>
    public DynamicSourceFactory(
        PlaybackGate gate,
        RateLimiter limiter,
        SignedUrlResolver resolver,
        CodecStore codecs,
        ProbeHttpClient probeClient,
        RelayAddress relayAddress,
        RelayMarker marker,
        IHttpContextAccessor http,
        ILogger<DynamicSourceFactory> logger,
        PluginMetrics? metrics = null,
        IOdyseeSettings? settings = null)
    {
        _settings = settings;
        _gate = gate;
        _limiter = limiter;
        _resolver = resolver;
        _codecs = codecs;
        _probeClient = probeClient;
        _relayAddress = relayAddress;
        _marker = marker;
        _http = http;
        _logger = logger;
        _metrics = metrics;
    }

    /// <summary>
    /// Dynamic sources of an item (called by <c>OdyseeChannel.GetChannelItemMediaInfo</c>).
    /// </summary>
    /// <param name="externalId">External Id (HMAC of the claim).</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>Zero or one source.</returns>
    public async Task<IEnumerable<MediaSourceInfo>> GetMediaSourcesAsync(string externalId, CancellationToken cancellationToken)
    {
        if (_settings is { Enabled: false })
        {
            // Master switch off: no source, no network call.
            return Array.Empty<MediaSourceInfo>();
        }

        var target = _gate.FromExternalId(externalId);
        if (target is null || target.Unavailable)
        {
            // Paid, members, rental (A5) or unknown item: never a source, never a network call.
            return Array.Empty<MediaSourceInfo>();
        }

        var claimId = target.ClaimId;
        if (_gate.WasRefusedByGuard(claimId) || _resolver.HasProbeFailed(claimId))
        {
            PlaybackGate.NoteOutcome(_http.HttpContext, PlaybackOutcome.GuardRefused);
            return Array.Empty<MediaSourceInfo>();
        }

        var record = await _codecs.GetAsync(claimId, null, cancellationToken).ConfigureAwait(false);
        var reserved = _limiter.CanResolve(claimId);
        _logger.LogDebug(
            "Dynamic callback {ClaimId}: codecs {Codecs}, reservation {Reserved}",
            claimId,
            record is null ? "unknown" : "known",
            reserved);
        var probeAttempted = false;
        if (record is null && reserved)
        {
            probeAttempted = true;
            var probed = await ProbeAsync(claimId, cancellationToken).ConfigureAwait(false);
            if (probed.Refused)
            {
                return Array.Empty<MediaSourceInfo>();
            }

            record = probed.Record;
        }

        if (record is null)
        {
            _metrics?.Increment(PluginCounter.CodecUnverified);
            if (probeAttempted && _settings is { RefuseUnverifiedCodec: true })
            {
                // Admin option (ADR-003 §5): a probe took place without a result, playback is refused rather
                // than attempted with assumed codecs. Without a probe (no reservation), the fallback source stays.
                _metrics?.Increment(PluginCounter.CodecRefusedUnverified);
                PlaybackGate.NoteOutcome(_http.HttpContext, PlaybackOutcome.GuardRefused);
                return Array.Empty<MediaSourceInfo>();
            }
        }

        return new[] { BuildSource(claimId, target.Item.Name, target.Item.RunTimeTicks, record) };
    }

    /// <summary>
    /// Builds the source (pure function, excluding address and marker).
    /// </summary>
    /// <param name="claimId">Claim.</param>
    /// <param name="name">Display name (already cleaned by the mapping).</param>
    /// <param name="runTimeTicks">Duration.</param>
    /// <param name="record">Probed codecs, or null (unverified h264/aac fallback).</param>
    /// <returns>The source.</returns>
    public MediaSourceInfo BuildSource(string claimId, string? name, long? runTimeTicks, CodecRecord? record)
        => BuildSource(_relayAddress.Current().BaseUrl + RelayAddress.RelayRoute + claimId, _marker.BuildUserAgent(claimId), name, runTimeTicks, record);

    /// <summary>
    /// Builds the source from a given address and marker (testable).
    /// </summary>
    /// <param name="path">Loopback endpoint URL.</param>
    /// <param name="userAgent">Relay marker.</param>
    /// <param name="name">Display name.</param>
    /// <param name="runTimeTicks">Duration.</param>
    /// <param name="record">Probed codecs, or null.</param>
    /// <returns>The source.</returns>
    public static MediaSourceInfo BuildSource(string path, string userAgent, string? name, long? runTimeTicks, CodecRecord? record)
    {
        var codecs = record?.Codecs;
        var streams = new List<MediaStream>
        {
            // A video stream is always declared (no remote probe by the host, ADR-002 §6 bis).
            new()
            {
                Type = MediaStreamType.Video,
                Index = 0,
                IsDefault = true,
                Codec = codecs?.VideoCodec ?? FallbackVideoCodec,
                Profile = codecs?.VideoProfile,
                Level = codecs?.VideoLevel,
                Width = codecs?.Width,
                Height = codecs?.Height,
                BitDepth = codecs?.BitDepth,
            },
        };

        if (codecs is null || codecs.AudioCodec is not null)
        {
            streams.Add(new MediaStream
            {
                Type = MediaStreamType.Audio,
                Index = 1,
                IsDefault = true,
                Codec = codecs?.AudioCodec ?? FallbackAudioCodec,
                Profile = codecs?.AudioProfile,
                Channels = codecs?.Channels,
                SampleRate = codecs?.SampleRate,
            });
        }

        return new MediaSourceInfo
        {
            // Id left empty: ChannelManager.NormalizeMediaSources gives it the item's Id.
            Path = path,
            Protocol = MediaProtocol.Http,
            IsRemote = false,
            Container = "mp4",
            Size = record?.Size,
            RunTimeTicks = runTimeTicks,
            Name = name,
            Type = MediaSourceType.Default,
            SupportsDirectPlay = true,
            SupportsDirectStream = false,
            SupportsTranscoding = false,
            SupportsProbing = false,
            IsInfiniteStream = false,
            RequiresOpening = false,
            RequiresClosing = false,
            RequiredHttpHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["User-Agent"] = userAgent },
            MediaStreams = streams,
            DefaultAudioStreamIndex = streams.Count > 1 ? 1 : null,
        };
    }

    private async Task<(bool Refused, CodecRecord? Record)> ProbeAsync(string claimId, CancellationToken cancellationToken)
    {
        var resolved = await _resolver.ResolveAsync(claimId, commit: false, cancellationToken).ConfigureAwait(false);
        switch (resolved.Status)
        {
            case SignedUrlStatus.Ok:
                break;
            case SignedUrlStatus.GuardRefused:
            case SignedUrlStatus.Unplayable:
                _gate.NoteGuardRefusal(claimId);
                PlaybackGate.NoteOutcome(_http.HttpContext, PlaybackOutcome.GuardRefused);
                return (true, null);
            case SignedUrlStatus.RateLimited:
                PlaybackGate.NoteOutcome(_http.HttpContext, PlaybackOutcome.RateLimited);
                return (false, null);
            default:
                return (false, null);
        }

        return await RunProbeAsync(claimId, resolved, cancellationToken).ConfigureAwait(false);
    }

    private async Task<(bool Refused, CodecRecord? Record)> RunProbeAsync(string claimId, SignedUrlResult resolved, CancellationToken cancellationToken)
    {
        ProbeResult probe;
        try
        {
            probe = await Mp4CodecProbe.ProbeAsync(_probeClient.For(resolved.Url!), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or System.IO.IOException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            _metrics?.Increment(PluginCounter.CodecProbeFailures);
            _logger.LogWarning("MP4 probe of {ClaimId} failed: {Error}", claimId, ex.GetType().Name);
            return (false, null);
        }

        if (probe.Outcome == ProbeOutcome.NotPartialContent)
        {
            // RS-M9: no direct 206, the signed URL is not cached (and forgotten if it was). Review L7, F1:
            // the claim has no readable source nor 302 for 10 min (memory shared with the loopback endpoint).
            _resolver.NoteProbeFailure(claimId);
            _gate.NoteGuardRefusal(claimId);
            PlaybackGate.NoteOutcome(_http.HttpContext, PlaybackOutcome.GuardRefused);
            _metrics?.Increment(PluginCounter.CodecProbeFailures);
            _logger.LogWarning("MP4 probe of {ClaimId}: response other than a direct 206, claim not readable during the failure memory", claimId);
            return (true, null);
        }

        _resolver.Commit(claimId, resolved);
        if (probe.Outcome != ProbeOutcome.Ok || probe.Codecs is null || resolved.SdHash is null)
        {
            _metrics?.Increment(PluginCounter.CodecProbeFailures);
            _logger.LogWarning(
                "MP4 probe of {ClaimId} without result ({Outcome}, {Requests} requests, {Bytes} bytes): unverified h264/aac fallback",
                claimId,
                probe.Outcome,
                probe.Requests,
                probe.BytesRead);
            return (false, null);
        }

        var record = new CodecRecord(resolved.SdHash, probe.Codecs, resolved.Size);
        await _codecs.SetAsync(claimId, record, cancellationToken).ConfigureAwait(false);
        _metrics?.Increment(PluginCounter.CodecProbes);
        _logger.LogInformation(
            "MP4 probe of {ClaimId}: {Video} {Profile} {Width}x{Height}, audio {Audio}{Assumed} ({Requests} requests, {Bytes} bytes)",
            claimId,
            probe.Codecs.VideoCodec,
            probe.Codecs.VideoProfile,
            probe.Codecs.Width,
            probe.Codecs.Height,
            probe.Codecs.AudioCodec ?? "none",
            probe.Codecs.AudioAssumed ? " (assumed, moov truncated)" : string.Empty,
            probe.Requests,
            probe.BytesRead);
        return (false, record);
    }
}
