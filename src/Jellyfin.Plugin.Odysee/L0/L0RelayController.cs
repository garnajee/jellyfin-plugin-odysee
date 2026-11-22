// L0 EXPERIMENT (phase 3) — throwaway code. ADR-003 §3b loopback relay point (L0.4, L0.10) + admin helpers (L0.6).
#pragma warning disable CS1591, SA1600, CA1812, CA1848, CA2254, CA1031
using System;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Odysee;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;

namespace Jellyfin.Plugin.Odysee.L0;

[ApiController]
[Route("Odysee")]
public class L0RelayController : ControllerBase
{
    private static readonly string[] ForwardHeaders =
    {
        "X-Forwarded-For", "X-Forwarded-Host", "X-Forwarded-Proto", "X-Original-For", "X-Original-Host", "X-Original-Proto",
        "X-Real-IP", "Forwarded", "Via", "X-Client-IP", "True-Client-IP", "CF-Connecting-IP",
    };

    private readonly IOdyseeStreamResolver _resolver;
    private readonly L0Runtime _runtime;
    private readonly L0RetentionService _retention;
    private readonly L0RetentionRegistry _registry;
    private readonly ILogger<L0RelayController> _logger;

    public L0RelayController(IOdyseeStreamResolver resolver, L0Runtime runtime, L0RetentionService retention, L0RetentionRegistry registry, ILogger<L0RelayController> logger)
    {
        _resolver = resolver;
        _runtime = runtime;
        _retention = retention;
        _registry = registry;
        _logger = logger;
    }

    [HttpGet("Relay/{claimId}")]
    [HttpHead("Relay/{claimId}")]
    [AllowAnonymous]
    public async Task<ActionResult> Relay([FromRoute] string claimId, CancellationToken cancellationToken)
    {
        var conn = HttpContext.Connection;
        var remote = conn.RemoteIpAddress is { IsIPv4MappedToIPv6: true } r ? r.MapToIPv4() : conn.RemoteIpAddress;
        var local = conn.LocalIpAddress is { IsIPv4MappedToIPv6: true } l ? l.MapToIPv4() : conn.LocalIpAddress;
        var ua = Request.Headers[HeaderNames.UserAgent].ToString();
        var markerOk = string.Equals(ua, _runtime.Marker, StringComparison.Ordinal);
        var forwarded = ForwardHeaders.Where(h => Request.Headers.ContainsKey(h)).ToArray();
        var isLoopback = remote is not null && IPAddress.IsLoopback(remote);
        var isSelf = remote is not null && local is not null && remote.Equals(local);
        var permit = ClaimAccessGuard.IsClaimId(claimId) && _runtime.HasPermit(claimId);
        _logger.LogInformation(
            "L0-RELAY {Method} claim={Claim} remote={Remote} local={Local} loopback={Loop} self={Self} host={Host} uaIsMarker={MarkerOk} uaLen={UaLen} forwarded=[{Fwd}] permit={Permit} range={Range}",
            Request.Method,
            claimId,
            remote,
            local,
            isLoopback,
            isSelf,
            Request.Host.Value,
            markerOk,
            ua.Length,
            string.Join(",", forwarded),
            permit,
            Request.Headers.Range.ToString());

        if (!ClaimAccessGuard.IsClaimId(claimId) || !(isLoopback || isSelf) || !markerOk || forwarded.Length > 0 || !permit)
        {
            return NotFound();
        }

        var result = await _resolver.ResolveAsync(claimId, cancellationToken).ConfigureAwait(false);
        if (result.Status == StreamResolveStatus.Ok && result.SignedUrl is not null)
        {
            Response.Headers[HeaderNames.CacheControl] = "no-store";
            return new RedirectResult(result.SignedUrl.AbsoluteUri, false, false);
        }

        _logger.LogWarning("L0-RELAY resolve status={Status} reason={Reason}", result.Status, result.Reason);
        return NotFound();
    }

    [HttpPost("L0/Retention/Refresh")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<ActionResult<string>> RefreshRetention() => await _retention.RefreshAsync("admin").ConfigureAwait(false);

    /// <summary>Deletes an item exactly like ChannelManager's deadIds purge (L0.6 second recreation).</summary>
    [HttpPost("L0/Delete/{itemId}")]
    [Authorize(Policy = "RequiresElevation")]
    public ActionResult<string> DeleteLikePurge([FromRoute] Guid itemId, [FromServices] MediaBrowser.Controller.Library.ILibraryManager libraryManager)
    {
        var item = libraryManager.GetItemById(itemId);
        if (item is null)
        {
            return NotFound();
        }

        var parent = item.GetParent();
        libraryManager.DeleteItem(
            item,
            new MediaBrowser.Controller.Library.DeleteOptions { DeleteFileLocation = false, DeleteFromExternalProvider = false },
            parent,
            false);
        return "deleted " + itemId.ToString("N") + " (parent " + (parent?.Id.ToString("N") ?? "none") + ")";
    }

    [HttpGet("L0/State")]
    [Authorize(Policy = "RequiresElevation")]
    public ActionResult<object> State() => new { Generation = _registry.Generation, Claims = _registry.Claims, CachedClaims = _runtime.Claims.Count };
}
