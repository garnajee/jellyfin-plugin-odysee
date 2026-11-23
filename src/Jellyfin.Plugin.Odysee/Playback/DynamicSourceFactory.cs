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
/// Source dynamique d'un élément Odysee (<c>IRequiresMediaInfoCallback</c>, ADR-003 §2, VÉRIFIÉ L0.1).
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Une seule source : <c>Protocol=Http</c>, <c>Container=mp4</c>, <c>Path</c> = point loopback calculé à
/// l'exécution, <c>IsRemote=false</c>, <c>RequiredHttpHeaders["User-Agent"]</c> = marqueur du claim, codecs réels
/// (<see cref="CodecStore"/>) ou repli h264/aac, <c>SupportsProbing=false</c>.</item>
/// <item>Règle de réservation : la résolution RSS et la sonde n'ont lieu que si une réservation existe pour ce claim
/// et que ses codecs sont inconnus. Sinon : aucun appel réseau.</item>
/// <item>L'hôte met le résultat en cache 5 min par Id externe, listes vides comprises : liste vide seulement pour un
/// refus stable (indisponible, garde) ; une erreur transitoire donne la source de repli.</item>
/// </list>
/// </remarks>
public sealed class DynamicSourceFactory
{
    /// <summary>Codec vidéo supposé quand la sonde n'a pas abouti (ADR-003 §5).</summary>
    public const string FallbackVideoCodec = "h264";

    /// <summary>Codec audio supposé quand la sonde n'a pas abouti.</summary>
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
    /// <param name="gate">Identification des éléments.</param>
    /// <param name="limiter">Budget.</param>
    /// <param name="resolver">URL signée.</param>
    /// <param name="codecs">Codecs connus.</param>
    /// <param name="probeClient">Client de la sonde.</param>
    /// <param name="relayAddress">Adresse du point loopback.</param>
    /// <param name="marker">Marqueur de relais.</param>
    /// <param name="http">Requête en cours (issue notée pour <c>PlaybackInfo</c>).</param>
    /// <param name="logger">Journal.</param>
    /// <param name="metrics">Compteurs (optionnel).</param>
    /// <param name="settings">Réglages (interrupteur général, option de codec).</param>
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
    /// Sources dynamiques d'un élément (appelé par <c>OdyseeChannel.GetChannelItemMediaInfo</c>).
    /// </summary>
    /// <param name="externalId">Id externe (HMAC du claim).</param>
    /// <param name="cancellationToken">Annulation.</param>
    /// <returns>Zéro ou une source.</returns>
    public async Task<IEnumerable<MediaSourceInfo>> GetMediaSourcesAsync(string externalId, CancellationToken cancellationToken)
    {
        if (_settings is { Enabled: false })
        {
            // Interrupteur général coupé : aucune source, aucun appel réseau.
            return Array.Empty<MediaSourceInfo>();
        }

        var target = _gate.FromExternalId(externalId);
        if (target is null || target.Unavailable)
        {
            // Payant, membres, location (A5) ou élément inconnu : jamais de source, jamais d'appel réseau.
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
            "Rappel dynamique {ClaimId} : codecs {Codecs}, réservation {Reserved}",
            claimId,
            record is null ? "inconnus" : "connus",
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
                // Option d'administration (ADR-003 §5) : une sonde a eu lieu sans résultat, la lecture est refusée plutôt
                // que tentée avec des codecs supposés. Sans sonde (pas de réservation), la source de repli reste.
                _metrics?.Increment(PluginCounter.CodecRefusedUnverified);
                PlaybackGate.NoteOutcome(_http.HttpContext, PlaybackOutcome.GuardRefused);
                return Array.Empty<MediaSourceInfo>();
            }
        }

        return new[] { BuildSource(claimId, target.Item.Name, target.Item.RunTimeTicks, record) };
    }

    /// <summary>
    /// Construit la source (fonction pure, hors adresse et marqueur).
    /// </summary>
    /// <param name="claimId">Claim.</param>
    /// <param name="name">Nom affiché (déjà nettoyé par le mapping).</param>
    /// <param name="runTimeTicks">Durée.</param>
    /// <param name="record">Codecs sondés, ou null (repli h264/aac non vérifié).</param>
    /// <returns>La source.</returns>
    public MediaSourceInfo BuildSource(string claimId, string? name, long? runTimeTicks, CodecRecord? record)
        => BuildSource(_relayAddress.Current().BaseUrl + RelayAddress.RelayRoute + claimId, _marker.BuildUserAgent(claimId), name, runTimeTicks, record);

    /// <summary>
    /// Construit la source à partir d'une adresse et d'un marqueur donnés (testable).
    /// </summary>
    /// <param name="path">URL du point loopback.</param>
    /// <param name="userAgent">Marqueur de relais.</param>
    /// <param name="name">Nom affiché.</param>
    /// <param name="runTimeTicks">Durée.</param>
    /// <param name="record">Codecs sondés, ou null.</param>
    /// <returns>La source.</returns>
    public static MediaSourceInfo BuildSource(string path, string userAgent, string? name, long? runTimeTicks, CodecRecord? record)
    {
        var codecs = record?.Codecs;
        var streams = new List<MediaStream>
        {
            // Un flux vidéo est toujours déclaré (aucune sonde distante de l'hôte, ADR-002 §6 bis).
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
            // Id laissé vide : ChannelManager.NormalizeMediaSources lui donne l'Id de l'élément.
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
            _logger.LogWarning("Sonde MP4 de {ClaimId} impossible : {Error}", claimId, ex.GetType().Name);
            return (false, null);
        }

        if (probe.Outcome == ProbeOutcome.NotPartialContent)
        {
            // RS-M9 : pas de 206 direct, l'URL signée n'est pas mise en cache (et oubliée si elle l'était). Revue L7, F1 :
            // le claim n'a plus de source lisible ni de 302 pendant 10 min (mémoire partagée avec le point loopback).
            _resolver.NoteProbeFailure(claimId);
            _gate.NoteGuardRefusal(claimId);
            PlaybackGate.NoteOutcome(_http.HttpContext, PlaybackOutcome.GuardRefused);
            _metrics?.Increment(PluginCounter.CodecProbeFailures);
            _logger.LogWarning("Sonde MP4 de {ClaimId} : réponse autre qu'un 206 direct, claim non lisible pendant la mémoire d'échec", claimId);
            return (true, null);
        }

        _resolver.Commit(claimId, resolved);
        if (probe.Outcome != ProbeOutcome.Ok || probe.Codecs is null || resolved.SdHash is null)
        {
            _metrics?.Increment(PluginCounter.CodecProbeFailures);
            _logger.LogWarning(
                "Sonde MP4 de {ClaimId} sans résultat ({Outcome}, {Requests} requêtes, {Bytes} octets) : repli h264/aac non vérifié",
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
            "Sonde MP4 de {ClaimId} : {Video} {Profile} {Width}x{Height}, audio {Audio}{Assumed} ({Requests} requêtes, {Bytes} octets)",
            claimId,
            probe.Codecs.VideoCodec,
            probe.Codecs.VideoProfile,
            probe.Codecs.Width,
            probe.Codecs.Height,
            probe.Codecs.AudioCodec ?? "aucun",
            probe.Codecs.AudioAssumed ? " (supposé, moov tronqué)" : string.Empty,
            probe.Requests,
            probe.BytesRead);
        return (false, record);
    }
}
