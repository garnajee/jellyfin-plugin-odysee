using System;
using System.Linq;
using System.Threading;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.Odysee.Catalog;

/// <summary>
/// Assignment of a private channel slot (security review v0.2, M3): a slot is only assigned to a
/// user who exists (<see cref="IUserManager.GetUserById"/>), is not disabled, has access to the channel according to their
/// channel policy, AND whose interactive request is the one in progress (principal of <see cref="IHttpContextAccessor"/>
/// equal to that user). Never from a background task ("Refresh channels", sweep) nor for an arbitrary
/// Guid supplied by the host: <c>HttpContext</c> propagates to tasks started from a request
/// (<c>AsyncLocal</c>), so it is the equality of the principal that counts, not its presence. A user who already has a
/// slot keeps it.
/// </summary>
public sealed class SlotAssignment
{
    private readonly UserSlotStore _slots;
    private readonly PrivateChannelDirectory _directory;
    private readonly IHttpContextAccessor _http;
    private readonly Lazy<IUserManager> _users;

    /// <summary>
    /// Initializes a new instance of the <see cref="SlotAssignment"/> class.
    /// </summary>
    /// <param name="directory">Private channels.</param>
    /// <param name="http">Current request.</param>
    /// <param name="services">Container (users resolved on demand: never a circular dependency with the
    /// channel manager that builds the channels).</param>
    public SlotAssignment(PrivateChannelDirectory directory, IHttpContextAccessor http, IServiceProvider services)
        : this(directory, http, new Lazy<IUserManager>(() => services.GetRequiredService<IUserManager>(), LazyThreadSafetyMode.ExecutionAndPublication))
    {
        ArgumentNullException.ThrowIfNull(services);
    }

    internal SlotAssignment(PrivateChannelDirectory directory, IHttpContextAccessor http, Lazy<IUserManager> users)
    {
        _directory = directory;
        _slots = directory.Slots;
        _http = http;
        _users = users;
    }

    /// <summary>
    /// Slot of the user; assigned only if all the conditions are met.
    /// </summary>
    /// <param name="userId">User.</param>
    /// <returns>The slot, or null (no assignment).</returns>
    public int? SlotFor(Guid userId)
    {
        if (userId == Guid.Empty)
        {
            return null;
        }

        if (_slots.FindSlot(userId) is { } existing)
        {
            return existing;
        }

        if (!IsInteractiveRequestOf(userId)
            || _users.Value.GetUserById(userId) is not { } user
            || user.HasPermission(PermissionKind.IsDisabled))
        {
            return null;
        }

        return _slots.GetOrAssign(userId, slot => IsChannelAllowed(user, _directory.ChannelId(slot)));
    }

    /// <summary>
    /// Channel policy of the user for a channel, like the host's <c>Channel.IsVisible</c> (<c>Channel.cs</c>
    /// L28-42, v12.4, read in spike S7, ADR-002 §9): a non-empty <c>BlockedChannels</c> list replaces the
    /// "all channels" / allowed channels check. API: <c>UserEntityExtensions.HasPermission</c> / <c>GetPreferenceValues</c>
    /// (Jellyfin.Data 12.4.0 package), <c>PermissionKind.EnableAllChannels</c>, <c>PreferenceKind.EnabledChannels</c>,
    /// <c>PreferenceKind.BlockedChannels</c> (Jellyfin.Database.Implementations 12.4.0).
    /// </summary>
    /// <param name="user">User.</param>
    /// <param name="channelId">Channel.</param>
    /// <returns>True if allowed.</returns>
    internal static bool IsChannelAllowed(User user, Guid channelId)
    {
        if (channelId == Guid.Empty)
        {
            return false;
        }

        var blocked = user.GetPreferenceValues<Guid>(PreferenceKind.BlockedChannels);
        if (blocked.Length > 0)
        {
            return !blocked.Contains(channelId);
        }

        return user.HasPermission(PermissionKind.EnableAllChannels)
            || user.GetPreferenceValues<Guid>(PreferenceKind.EnabledChannels).Contains(channelId);
    }

    private bool IsInteractiveRequestOf(Guid userId)
    {
        var raw = _http.HttpContext?.User?.FindFirst(OdyseeConstants.UserIdClaimType)?.Value;
        return Guid.TryParse(raw, out var principal) && principal == userId;
    }
}
