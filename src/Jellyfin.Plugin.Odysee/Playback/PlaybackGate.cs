using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Plugin.Odysee.Catalog;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Security;
using MediaBrowser.Controller.Entities;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.Odysee.Playback;

/// <summary>Authentic Odysee item targeted by a request.</summary>
/// <param name="Item">Library item.</param>
/// <param name="ClaimId">Claim (from <c>ProviderIds</c>, external Id verified by HMAC).</param>
/// <param name="Unavailable">Item shown as unavailable (paid, members, rental; A5).</param>
public sealed record OdyseeTarget(BaseItem Item, string ClaimId, bool Unavailable);

/// <summary>Outcome noted during a request (dynamic callback) for the <c>PlaybackInfo</c> response.</summary>
public enum PlaybackOutcome
{
    /// <summary>Nothing to report.</summary>
    None,

    /// <summary>Claim refused by the guard: <c>NotAllowed</c>.</summary>
    GuardRefused,

    /// <summary>Odysee 429 or frozen budget: <c>RateLimitExceeded</c>.</summary>
    RateLimited,
}

/// <summary>
/// Common point of the filters and the dynamic callback: identification of an authentic Odysee item (RS-F6, RS-M3),
/// caller identity read only from the principal (RS-M5), user fingerprint for the budget and the
/// statistics, memory of guard refusals (the callback's empty list stays 5 min in the host's cache).
/// </summary>
public sealed class PlaybackGate : IDisposable
{
    /// <summary>Key of <c>HttpContext.Items</c> carrying the outcome noted by the callback.</summary>
    public const string OutcomeItemKey = "Odysee.Playback.Outcome";

    /// <summary>How long a guard refusal is remembered (longer than the host cache's 5 min).</summary>
    public static readonly TimeSpan RefusalMemory = TimeSpan.FromMinutes(10);

    private readonly OdyseeItemLookup _lookup;
    private readonly IItemIdentityVerifier _verifier;
    private readonly TimeProvider _time;
    private readonly HMACSHA256 _fingerprintKey = new(RandomNumberGenerator.GetBytes(32));
    private readonly object _hmacLock = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _guardRefused = new(StringComparer.Ordinal);

    /// <summary>
    /// Initializes a new instance of the <see cref="PlaybackGate"/> class.
    /// </summary>
    /// <param name="lookup">Odysee item lookup.</param>
    /// <param name="verifier">External Id verification.</param>
    /// <param name="time">Clock (null = system).</param>
    public PlaybackGate(OdyseeItemLookup lookup, IItemIdentityVerifier verifier, TimeProvider? time = null)
    {
        _lookup = lookup;
        _verifier = verifier;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>
    /// Odysee item by its internal Id (bound action argument).
    /// </summary>
    /// <param name="itemId">Id.</param>
    /// <returns>The target, or null if the item is not an authentic Odysee item.</returns>
    public OdyseeTarget? FromItemId(Guid itemId) => ToTarget(_lookup.GetOdyseeItem(itemId));

    /// <summary>
    /// Odysee item by its external Id (dynamic callback).
    /// </summary>
    /// <param name="externalId">External Id.</param>
    /// <returns>The target, or null.</returns>
    public OdyseeTarget? FromExternalId(string externalId) => ToTarget(_lookup.FindByExternalId(externalId));

    /// <summary>
    /// Tells whether the item is an item of the Odysee channel (even if not authentic), to refuse without leaking.
    /// </summary>
    /// <param name="itemId">Id.</param>
    /// <returns>True if the item belongs to the channel.</returns>
    public bool IsChannelItem(Guid itemId) => _lookup.GetOdyseeItem(itemId) is not null;

    /// <summary>
    /// Tells whether the Odysee item belongs to the private channel of a user other than <paramref name="userId"/>.
    /// </summary>
    /// <param name="item">Odysee item.</param>
    /// <param name="userId">Principal's user (null: anonymous or API key).</param>
    /// <returns>True if the user is not its owner.</returns>
    public bool IsForeign(BaseItem item, Guid? userId)
        => _lookup.IsForeign(item, userId);

    /// <summary>
    /// Principal's user: non-empty Guid of the <c>Jellyfin-UserId</c> claim, otherwise null (anonymous or API key,
    /// whose Guid is <c>000...0</c>, VERIFIED L0.3).
    /// </summary>
    /// <param name="principal">Request principal.</param>
    /// <returns>The Id, or null.</returns>
    public static Guid? PrincipalUserId(ClaimsPrincipal? principal)
    {
        var raw = principal?.FindFirst(OdyseeConstants.UserIdClaimType)?.Value;
        return Guid.TryParse(raw, out var id) && !id.Equals(Guid.Empty) ? id : null;
    }

    /// <summary>
    /// Opaque fingerprint of a user (HMAC under a startup key, domain <c>odysee:stats:user:</c>,
    /// 8 characters): key of the budget and statistics, never the Id or the name.
    /// </summary>
    /// <param name="userId">User.</param>
    /// <returns>The fingerprint.</returns>
    public string UserKey(Guid userId)
    {
        byte[] mac;
        var input = Encoding.UTF8.GetBytes("odysee:stats:user:" + userId.ToString("N"));
        lock (_hmacLock)
        {
            mac = _fingerprintKey.ComputeHash(input);
        }

        return Convert.ToHexString(mac, 0, 4).ToLowerInvariant();
    }

    /// <summary>Notes a guard refusal for this claim.</summary>
    /// <param name="claimId">Claim.</param>
    public void NoteGuardRefusal(string claimId)
    {
        var now = _time.GetUtcNow();
        if (_guardRefused.Count > 1024)
        {
            foreach (var stale in _guardRefused.Where(p => p.Value <= now).Select(p => p.Key).ToList())
            {
                _guardRefused.TryRemove(stale, out _);
            }
        }

        _guardRefused[claimId] = now + RefusalMemory;
    }

    /// <summary>Tells whether the guard recently refused this claim.</summary>
    /// <param name="claimId">Claim.</param>
    /// <returns>True if refused.</returns>
    public bool WasRefusedByGuard(string claimId)
        => _guardRefused.TryGetValue(claimId, out var until) && until > _time.GetUtcNow();

    /// <summary>
    /// Notes an outcome for the current request (read by the <c>PlaybackInfo</c> filter).
    /// </summary>
    /// <param name="context">HTTP context (null outside a request).</param>
    /// <param name="outcome">Outcome.</param>
    public static void NoteOutcome(HttpContext? context, PlaybackOutcome outcome)
    {
        if (context is not null && outcome != PlaybackOutcome.None)
        {
            context.Items[OutcomeItemKey] = outcome;
        }
    }

    /// <inheritdoc />
    public void Dispose() => _fingerprintKey.Dispose();

    private OdyseeTarget? ToTarget(BaseItem? item)
    {
        if (item is null || item.IsFolder
            || !item.ProviderIds.TryGetValue(ItemIdentity.ProviderKey, out var claimId)
            || !ClaimAccessGuard.IsClaimId(claimId)
            || _lookup.ScopeOf(item) is not { } scope
            || !_verifier.IsAuthentic(item.ExternalId, claimId, scope))
        {
            return null;
        }

        var unavailable = item.Tags.Contains(ContentPolicy.UnavailableTag, StringComparer.Ordinal);
        return new OdyseeTarget(item, claimId, unavailable);
    }
}
