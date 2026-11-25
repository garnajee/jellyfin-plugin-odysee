using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Configuration;
using Jellyfin.Plugin.Odysee.Diagnostics;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;

namespace Jellyfin.Plugin.Odysee.Playback;

/// <summary>
/// Loopback endpoint <c>GET /Odysee/Relay/{claimId}</c> (ADR-003 §3b) called by the host's native <c>static=true</c> relay,
/// which forwards only User-Agent and Range. It answers 302 to the fresh signed URL if and only if:
/// well-formed claim; local connection without forwarding header and <c>Host</c> = listening address
/// (<see cref="LoopbackGuard"/>, safety net); valid claim marker (current or previous hour); single-use ticket
/// consumed (<see cref="RelayTicketStore"/>); financial guard on a claim younger than 60 s; validated target (DNS
/// "all public addresses", reserve M1). Any failure: 404 without detail.
/// </summary>
[ApiController]
[Route("Odysee")]
public sealed class RelayController : ControllerBase
{
    private readonly RelayAddress _address;
    private readonly RelayMarker _marker;
    private readonly RelayTicketStore _tickets;
    private readonly SignedUrlResolver _resolver;
    private readonly CodecStore _codecs;
    private readonly PluginMetrics? _metrics;
    private readonly ILogger<RelayController> _logger;
    private readonly IOdyseeSettings? _settings;

    /// <summary>
    /// Initializes a new instance of the <see cref="RelayController"/> class.
    /// </summary>
    /// <param name="address">Loopback endpoint address.</param>
    /// <param name="marker">Relay marker.</param>
    /// <param name="tickets">Single-use tickets.</param>
    /// <param name="resolver">Signed URL.</param>
    /// <param name="codecs">Known codecs (invalidated if the file changed).</param>
    /// <param name="logger">Logger.</param>
    /// <param name="metrics">Counters (optional).</param>
    /// <param name="settings">Settings (master switch).</param>
    public RelayController(
        RelayAddress address,
        RelayMarker marker,
        RelayTicketStore tickets,
        SignedUrlResolver resolver,
        CodecStore codecs,
        ILogger<RelayController> logger,
        PluginMetrics? metrics = null,
        IOdyseeSettings? settings = null)
    {
        _settings = settings;
        _address = address;
        _marker = marker;
        _tickets = tickets;
        _resolver = resolver;
        _codecs = codecs;
        _logger = logger;
        _metrics = metrics;
    }

    /// <summary>
    /// Redirect to the fresh signed URL.
    /// </summary>
    /// <param name="claimId">Claim (40 lowercase hexadecimal characters).</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>302 or 404.</returns>
    [HttpGet("Relay/{claimId}")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status302Found)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> Relay([FromRoute] string claimId, CancellationToken cancellationToken)
    {
        Response.Headers[HeaderNames.CacheControl] = "no-store";
        if (_settings is { Enabled: false })
        {
            return Refuse("disabled");
        }

        if (!ClaimAccessGuard.IsClaimId(claimId))
        {
            return Refuse("claim");
        }

        var loopback = LoopbackGuard.Check(HttpContext, _address.Current().Host);
        if (loopback != LoopbackRefusal.None)
        {
            return Refuse(loopback.ToString());
        }

        if (!_marker.IsValid(claimId, Request.Headers[HeaderNames.UserAgent].ToString()))
        {
            return Refuse("marker");
        }

        // The ticket is consumed only after the marker: a request without a marker does not burn the legitimate credit.
        if (!_tickets.TryConsume(claimId))
        {
            return Refuse("ticket");
        }

        var result = await _resolver.ResolveAsync(claimId, commit: true, cancellationToken).ConfigureAwait(false);
        if (result.Status != SignedUrlStatus.Ok || result.Url is null)
        {
            _logger.LogWarning("Odysee loopback endpoint: resolution of {ClaimId} failed ({Status})", claimId, result.Status);
            return Refuse("resolve:" + result.Status);
        }

        if (!result.FromCache && result.SdHash is not null)
        {
            // File replaced under the same claim: known codecs will be forgotten (memory only here).
            _codecs.NoteCurrentSdHash(claimId, result.SdHash);
        }

        _metrics?.Increment(PluginCounter.RelayRedirects);
        _logger.LogDebug("Odysee loopback endpoint: 302 for {ClaimId} (cache {FromCache})", claimId, result.FromCache);
        return new RedirectResult(result.Url.AbsoluteUri, permanent: false, preserveMethod: false);
    }

    private NotFoundResult Refuse(string reason)
    {
        _metrics?.Increment(PluginCounter.RelayRefused);
        _logger.LogInformation("Odysee loopback endpoint: refusal ({Reason})", reason);
        return NotFound();
    }
}
