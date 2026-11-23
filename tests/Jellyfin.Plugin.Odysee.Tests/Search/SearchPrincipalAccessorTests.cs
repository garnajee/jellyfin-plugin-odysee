using System;
using System.Security.Claims;
using Jellyfin.Plugin.Odysee.Search;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Search;

public sealed class SearchPrincipalAccessorTests
{
    private static SearchPrincipalAccessor With(string? claim, bool context = true)
    {
        var accessor = new HttpContextAccessor();
        if (context)
        {
            var http = new DefaultHttpContext();
            if (claim is not null)
            {
                http.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(OdyseeConstants.UserIdClaimType, claim) }, "t"));
            }

            accessor.HttpContext = http;
        }

        return new SearchPrincipalAccessor(accessor);
    }

    [Fact]
    public void Session_claim_in_N_format_as_set_by_Jellyfin_is_resolved()
    {
        var id = Guid.NewGuid();
        Assert.Equal(id, With(id.ToString("N")).Resolve(out var reason));
        Assert.Equal("session", reason);
    }

    [Fact]
    public void Anonymous_reasons_are_distinguished()
    {
        Assert.Null(new SearchPrincipalAccessor().Resolve(out var r1));
        Assert.Equal("pas d'accessor", r1);
        Assert.Null(With(null, context: false).Resolve(out var r2));
        Assert.Equal("pas de contexte", r2);
        Assert.Null(With(null).Resolve(out var r3));
        Assert.Equal("claim absent", r3);
        Assert.Null(With(Guid.Empty.ToString("N")).Resolve(out var r4));
        Assert.Equal("clé API", r4);
        Assert.Null(With("zzz").Resolve(out var r5));
        Assert.Equal("claim illisible", r5);
    }
}
