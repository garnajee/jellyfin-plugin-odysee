using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Odysee.Caching;
using Jellyfin.Plugin.Odysee.Configuration;
using Jellyfin.Plugin.Odysee.Diagnostics;
using Jellyfin.Plugin.Odysee.Security;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Odysee.Admin;

/// <summary>Body of the request to accept a new identity key.</summary>
public sealed class IdentityResetRequest
{
    /// <summary>Gets or sets the expected confirmation text: <see cref="AdminController.ResetConfirmation"/>.</summary>
    public string? Confirm { get; set; }
}

/// <summary>Body of the request to release a private channel slot (no user data).</summary>
public sealed class SlotReleaseRequest
{
    /// <summary>Gets or sets the slot index, as shown in <c>Stats.PrivateChannels.AssignedSlots</c>.</summary>
    public int? Slot { get; set; }

    /// <summary>Gets or sets the expected confirmation text: <see cref="AdminController.SlotReleaseConfirmation"/>.</summary>
    public string? Confirm { get; set; }
}

/// <summary>
/// Body of <c>POST Odysee/Admin/Users/Disabled</c> (v0.3.0): the complete set of users for whom the plugin is disabled.
/// </summary>
public sealed class DisabledUsersRequest
{
    /// <summary>Gets or sets the Ids of the users to disable (every other user is enabled).</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2227:Collection properties should be read only", Justification = "JSON request body.")]
    public List<Guid>? UserIds { get; set; }

    /// <summary>Gets or sets a value indicating whether the administrator confirms the purge of the private channels of
    /// newly disabled users (required as soon as one of them holds a channel).</summary>
    public bool ConfirmPurge { get; set; }
}

/// <summary>A Jellyfin user as seen by the Odysee administration (no data beyond what the Jellyfin dashboard shows).</summary>
/// <param name="Id">User Id.</param>
/// <param name="Name">User name.</param>
/// <param name="Disabled">The plugin is disabled for this user.</param>
/// <param name="HasChannel">The user holds a private Odysee channel slot.</param>
public sealed record OdyseeUserView(Guid Id, string Name, bool Disabled, bool HasChannel);

/// <summary>Occupancy of a cache.</summary>
/// <param name="Entries">Entries.</param>
/// <param name="Bytes">Bytes used (estimate for memory).</param>
/// <param name="MaxBytes">Limit.</param>
/// <param name="Hits">Hits.</param>
/// <param name="Misses">Misses.</param>
/// <param name="Evictions">Evictions (disk cache only, otherwise null).</param>
public sealed record CacheView(long Entries, long Bytes, long MaxBytes, long Hits, long Misses, long? Evictions);

/// <summary>Calls and response times of an Odysee capability.</summary>
/// <param name="Calls">Calls.</param>
/// <param name="Failures">Failures.</param>
/// <param name="Samples">Retained response time measurements (sliding 1 h).</param>
/// <param name="P50Milliseconds">Median (null if no measurement).</param>
/// <param name="P95Milliseconds">95th percentile (null if no measurement).</param>
public sealed record CapabilityView(long Calls, long Failures, int Samples, double? P50Milliseconds, double? P95Milliseconds);

/// <summary>Rate refusals of a user, identified by their opaque fingerprint.</summary>
/// <param name="Fingerprint">Fingerprint of 8 hexadecimal characters (neither Id nor name).</param>
/// <param name="Refusals">Number of refusals.</param>
public sealed record RefusalView(string Fingerprint, long Refusals);

/// <summary>Statistics for the administration page. No personal data or secret.</summary>
/// <param name="Enabled">Master switch.</param>
/// <param name="StartedAtUtc">Counter start (reset on restart).</param>
/// <param name="IdentityAvailable">Identity key loaded and consistent.</param>
/// <param name="IdentityPending">Key checks not yet run.</param>
/// <param name="IdentityReason">Reason for the deactivation (no secret).</param>
/// <param name="DiskCache">Disk cache.</param>
/// <param name="MemoryCache">Memory cache.</param>
/// <param name="Counters">Counters.</param>
/// <param name="Capabilities">Odysee calls per capability.</param>
/// <param name="ActiveRelays">Active relays.</param>
/// <param name="BudgetFrozen">Budget frozen (Odysee 429).</param>
/// <param name="Refusals">Refusals by user fingerprint.</param>
/// <param name="PrivateChannels">Private channel slots (no user Id or name).</param>
public sealed record StatsView(
    bool Enabled,
    DateTimeOffset StartedAtUtc,
    bool IdentityAvailable,
    bool IdentityPending,
    string? IdentityReason,
    CacheView DiskCache,
    CacheView MemoryCache,
    IReadOnlyDictionary<string, long> Counters,
    IReadOnlyDictionary<string, CapabilityView> Capabilities,
    int ActiveRelays,
    bool BudgetFrozen,
    IReadOnlyList<RefusalView> Refusals,
    PrivateChannelsView? PrivateChannels = null);

/// <summary>Private channel slots (ADR-002 §9).</summary>
/// <param name="Capacity">Configured capacity (new assignments).</param>
/// <param name="Registered">Registered channels (upper bound).</param>
/// <param name="Assigned">Assigned slots.</param>
/// <param name="Purging">Released slots awaiting purge.</param>
/// <param name="Available">Slot key loaded.</param>
/// <param name="AssignedSlots">Indexes of the assigned slots (for <c>POST Slots/Release</c>).</param>
public sealed record PrivateChannelsView(int Capacity, int Registered, int Assigned, int Purging, bool Available, IReadOnlyList<int>? AssignedSlots = null);

/// <summary>A recent API error (already sanitized when recorded).</summary>
/// <param name="TimestampUtc">UTC timestamp.</param>
/// <param name="Capability">Capability.</param>
/// <param name="Kind">Kind.</param>
/// <param name="Operation">Symbolic operation.</param>
/// <param name="Message">Sanitized message.</param>
public sealed record ErrorView(DateTimeOffset TimestampUtc, string Capability, string Kind, string Operation, string Message);

/// <summary>
/// Administration API (ADR-006 §2). All routes require <c>RequiresElevation</c> (administrator or administration
/// API key): 401 without a token, 403 for a standard user. No response contains a user Id or name,
/// a token, a secret or a signed URL.
/// </summary>
[ApiController]
[Route("Odysee/Admin")]
[Authorize(Policy = Policies.RequiresElevation)]
[Produces("application/json")]
public sealed partial class AdminController : ControllerBase
{
    /// <summary>Exact text to provide to confirm acceptance of a new identity key.</summary>
    public const string ResetConfirmation = "ACCEPT_NEW_IDENTITY_KEY";

    /// <summary>Exact text to provide to confirm the release of a private channel slot.</summary>
    public const string SlotReleaseConfirmation = "RELEASE_PRIVATE_CHANNEL_SLOT";

    private readonly DiskCache _disk;
    private readonly BoundedMemoryCache _memory;
    private readonly PluginMetrics _metrics;
    private readonly RecentErrors _errors;
    private readonly RateLimiter _limiter;
    private readonly IIdentityKeyAdministration _identity;
    private readonly IOdyseeSettings _settings;
    private readonly IPrivateChannelStatus? _slots;
    private readonly IUserManager? _users;
    private readonly IPluginConfigurationAccessor? _configuration;

    /// <summary>
    /// Initializes a new instance of the <see cref="AdminController"/> class.
    /// </summary>
    /// <param name="disk">Disk cache.</param>
    /// <param name="memory">Memory cache.</param>
    /// <param name="metrics">Counters.</param>
    /// <param name="errors">Recent errors.</param>
    /// <param name="limiter">Read budget.</param>
    /// <param name="identity">Identity key.</param>
    /// <param name="settings">Settings.</param>
    /// <param name="slots">Private channel slots.</param>
    /// <param name="users">Jellyfin users (user administration, v0.3.0).</param>
    /// <param name="configuration">Configuration (disabled users, v0.3.0).</param>
    public AdminController(
        DiskCache disk,
        BoundedMemoryCache memory,
        PluginMetrics metrics,
        RecentErrors errors,
        RateLimiter limiter,
        IIdentityKeyAdministration identity,
        IOdyseeSettings settings,
        IPrivateChannelStatus? slots = null,
        IUserManager? users = null,
        IPluginConfigurationAccessor? configuration = null)
    {
        _users = users;
        _configuration = configuration;
        _slots = slots;
        _disk = disk;
        _memory = memory;
        _metrics = metrics;
        _errors = errors;
        _limiter = limiter;
        _identity = identity;
        _settings = settings;
    }

    /// <summary>
    /// Statistics (reset on restart).
    /// </summary>
    /// <returns>The statistics.</returns>
    [HttpGet("Stats")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<StatsView> Stats()
    {
        Response.Headers.CacheControl = "no-store";
        _limiter.ReapExpiredRelays();
        var snapshot = _metrics.Snapshot();
        var disk = _disk.Stats();
        var memory = _memory.Stats();
        var identity = _identity.GetStatus();

        var counters = snapshot.Counters.ToDictionary(p => p.Key.ToString(), p => p.Value, StringComparer.Ordinal);
        var capabilities = new Dictionary<string, CapabilityView>(StringComparer.Ordinal);
        foreach (var capability in Enum.GetValues<OdyseeCapability>())
        {
            var latency = _metrics.Latency(capability);
            capabilities[capability.ToString()] = new CapabilityView(
                snapshot.Calls[capability],
                snapshot.Failures[capability],
                latency?.Count ?? 0,
                latency?.P50Milliseconds,
                latency?.P95Milliseconds);
        }

        // Defense in depth: only fingerprints of the expected form get out; the rest is grouped.
        var refusals = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (key, count) in _limiter.RefusalsByUser())
        {
            var label = FingerprintRegex().IsMatch(key) ? key : "other";
            refusals[label] = refusals.GetValueOrDefault(label) + count;
        }

        return new StatsView(
            _settings.Enabled,
            snapshot.StartedAt,
            identity.Available,
            identity.Pending,
            identity.Reason,
            new CacheView(disk.Entries, disk.Bytes, disk.MaxBytes, disk.Hits, disk.Misses, disk.Evictions),
            new CacheView(memory.Entries, memory.EstimatedBytes, memory.MaxBytes, memory.Hits, memory.Misses, null),
            counters,
            capabilities,
            _limiter.ActiveRelays,
            _limiter.IsFrozen,
            refusals.OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.Ordinal).Take(20).Select(p => new RefusalView(p.Key, p.Value)).ToList(),
            PrivateChannels());
    }

    private PrivateChannelsView? PrivateChannels()
    {
        if (_slots is null)
        {
            return null;
        }

        var status = _slots.GetStatus();
        return new PrivateChannelsView(status.Capacity, status.Registered, status.Assigned, status.Purging, status.Available, status.AssignedSlots ?? Array.Empty<int>());
    }

    /// <summary>
    /// Latest API errors (50 at most, from the most recent to the oldest).
    /// </summary>
    /// <returns>The errors, already sanitized.</returns>
    [HttpGet("Errors")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<IReadOnlyList<ErrorView>> Errors()
    {
        Response.Headers.CacheControl = "no-store";
        return _errors.Snapshot()
            .Select(e => new ErrorView(e.TimestampUtc, e.Capability.ToString(), e.Kind, e.Operation, e.Message))
            .ToList();
    }

    /// <summary>
    /// Clears the disk cache and the plugin's memory caches.
    /// </summary>
    /// <returns>204.</returns>
    [HttpPost("Cache/Clear")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public ActionResult ClearCache()
    {
        _disk.Clear();
        _memory.Clear();
        return NoContent();
    }

    /// <summary>
    /// Accepts a new identity key (RS-M3). Requires <c>{"Confirm":"ACCEPT_NEW_IDENTITY_KEY"}</c>; refused (409)
    /// if the current key is healthy or if the checks could not run. The Odysee resumes of the old key
    /// are lost; the old key file is kept.
    /// </summary>
    /// <param name="request">Confirmation.</param>
    /// <returns>204, 400, 409 or 500.</returns>
    [HttpPost("IdentityKey/Reset")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public ActionResult ResetIdentityKey([FromBody] IdentityResetRequest? request)
    {
        if (request is null || !string.Equals(request.Confirm, ResetConfirmation, StringComparison.Ordinal))
        {
            return BadRequest("Confirmation required.");
        }

        return _identity.AcceptNewKey() switch
        {
            IdentityResetOutcome.Accepted => NoContent(),
            IdentityResetOutcome.NotNeeded => Conflict("The identity key is healthy: nothing to reset."),
            IdentityResetOutcome.NotReady => Conflict("The identity key checks have not run yet."),
            _ => StatusCode(StatusCodes.Status500InternalServerError, "The new key could not be written."),
        };
    }

    /// <summary>
    /// Releases a private channel slot (v0.2 security review, M3): <c>{"Slot":3,"Confirm":"RELEASE_PRIVATE_CHANNEL_SLOT"}</c>,
    /// the index being the one from <c>Stats.PrivateChannels.AssignedSlots</c>. The slot goes into purge (items and registries
    /// deleted at the next maintenance pass); its occupant will get a new channel at their next request if
    /// a slot is free.
    /// </summary>
    /// <param name="request">Slot and confirmation.</param>
    /// <returns>204, 400 or 404.</returns>
    [HttpPost("Slots/Release")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult ReleaseSlot([FromBody] SlotReleaseRequest? request)
    {
        if (request is null || !string.Equals(request.Confirm, SlotReleaseConfirmation, StringComparison.Ordinal) || request.Slot is not { } slot)
        {
            return BadRequest("Confirmation required.");
        }

        if (_slots is null || !_slots.ReleaseSlot(slot))
        {
            return NotFound("No assigned private channel slot at this index.");
        }

        return NoContent();
    }

    /// <summary>
    /// Jellyfin users with their Odysee state (v0.3.0).
    /// </summary>
    /// <returns>The users, sorted by name.</returns>
    [HttpGet("Users")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public ActionResult<IReadOnlyList<OdyseeUserView>> Users()
    {
        Response.Headers.CacheControl = "no-store";
        if (_users is null || _configuration is null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "User administration unavailable.");
        }

        return UserViews(_configuration.Current.DisabledUserIds ?? Array.Empty<Guid>());
    }

    /// <summary>
    /// Replaces the set of users for whom the plugin is disabled (v0.3.0). Strict validation: existing users only, at most
    /// <see cref="ConfigurationValidator.MaxDisabledUsers"/>; disabling a user who holds a private channel purges it
    /// (channel, history playlist, registries) and needs <see cref="DisabledUsersRequest.ConfirmPurge"/>. Re-enabled
    /// users get a new, empty channel at their next request.
    /// </summary>
    /// <param name="request">Complete set of disabled users and purge confirmation.</param>
    /// <returns>The users after the change.</returns>
    [HttpPost("Users/Disabled")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public ActionResult<IReadOnlyList<OdyseeUserView>> SetDisabledUsers([FromBody] DisabledUsersRequest? request)
    {
        Response.Headers.CacheControl = "no-store";
        if (_users is null || _configuration is null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "User administration unavailable.");
        }

        if (request?.UserIds is not { } ids)
        {
            return BadRequest("UserIds required.");
        }

        var wanted = ids.Distinct().ToList();
        if (wanted.Count > ConfigurationValidator.MaxDisabledUsers)
        {
            return BadRequest("Too many users.");
        }

        var existing = _users.GetUsers().Select(u => u.Id).ToHashSet();
        if (wanted.Any(id => id == Guid.Empty || !existing.Contains(id)))
        {
            return BadRequest("Unknown user.");
        }

        var current = (_configuration.Current.DisabledUserIds ?? Array.Empty<Guid>()).ToHashSet();
        var added = wanted.Where(id => !current.Contains(id)).ToList();
        if (!request.ConfirmPurge && added.Any(id => _slots?.HasSlot(id) == true))
        {
            return BadRequest("Purge confirmation required: at least one user to disable has a private Odysee channel.");
        }

        // Saved first: from now on the disabled users have no usable slot (UserSlotStore.FindSlot). Then their slots are
        // released for purge (the maintenance also releases them if this step is interrupted). The release is logged with
        // the slot index only, never a user Id nor name.
        _configuration.SetDisabledUserIds(wanted);
        foreach (var id in added)
        {
            _slots?.ReleaseUser(id);
        }

        return UserViews(wanted);
    }

    private List<OdyseeUserView> UserViews(IReadOnlyCollection<Guid> disabled)
    {
        var set = disabled.ToHashSet();
        return _users!.GetUsers()
            .Select(u => new OdyseeUserView(u.Id, u.Username ?? string.Empty, set.Contains(u.Id), _slots?.HasSlot(u.Id) == true))
            .OrderBy(u => u.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(u => u.Id)
            .ToList();
    }

    [GeneratedRegex(@"^[0-9a-f]{8}\z", RegexOptions.CultureInvariant)]
    private static partial Regex FingerprintRegex();
}
