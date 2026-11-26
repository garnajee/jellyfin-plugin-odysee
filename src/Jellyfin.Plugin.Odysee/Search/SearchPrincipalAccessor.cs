using System;
using System.Globalization;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.Odysee.Search;

/// <summary>Identity of the current request, read from the principal only (RS-M5).</summary>
public interface ISearchPrincipalAccessor
{
    /// <summary>
    /// Reads the user Id from the principal's <c>Jellyfin-UserId</c> claim.
    /// </summary>
    /// <returns>The Id, or null (no HTTP context, API key, claim absent or unreadable).</returns>
    Guid? GetPrincipalUserId();

    /// <summary>Like <see cref="GetPrincipalUserId"/>, with the reason for the absence (diagnostic log, no personal data).</summary>
    /// <param name="reason">Reason: session, no accessor, no context, claim absent, or unreadable claim.</param>
    /// <returns>The Id, or null.</returns>
    Guid? Resolve(out string reason);
}

/// <summary>Implementation on <see cref="IHttpContextAccessor"/> (L0.11: visibility from the provider to be verified in a container).</summary>
public sealed class SearchPrincipalAccessor : ISearchPrincipalAccessor
{
    private readonly IHttpContextAccessor? _accessor;

    /// <summary>
    /// Initializes a new instance of the <see cref="SearchPrincipalAccessor"/> class.
    /// </summary>
    /// <param name="accessor">HTTP context access (registered by the host); null: anonymous search.</param>
    public SearchPrincipalAccessor(IHttpContextAccessor? accessor = null) => _accessor = accessor;

    /// <inheritdoc />
    public Guid? GetPrincipalUserId() => Resolve(out _);

    /// <inheritdoc />
    public Guid? Resolve(out string reason)
    {
        if (_accessor is null)
        {
            reason = "no accessor";
            return null;
        }

        if (_accessor.HttpContext is not { } context)
        {
            reason = "no context";
            return null;
        }

        var value = context.User?.FindFirst(OdyseeConstants.UserIdClaimType)?.Value;
        if (value is null)
        {
            reason = "claim absent";
            return null;
        }

        if (Guid.TryParse(value, CultureInfo.InvariantCulture, out var id) && id != Guid.Empty)
        {
            reason = "session";
            return id;
        }

        // API key: Jellyfin sets an empty Jellyfin-UserId (observed in a container, L5): anonymous.
        reason = Guid.TryParse(value, CultureInfo.InvariantCulture, out _) ? "API key" : "unreadable claim";
        return null;
    }
}
