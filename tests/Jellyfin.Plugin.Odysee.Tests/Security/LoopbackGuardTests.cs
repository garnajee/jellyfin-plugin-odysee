using System.Net;
using Jellyfin.Plugin.Odysee.Security;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Security;

/// <summary>Filet du point loopback (ADR-003 §3b, V5, RS-F5) : connexion locale, en-têtes de transfert, Host.</summary>
public class LoopbackGuardTests
{
    private const string Expected = "127.0.0.1:8096";

    private static DefaultHttpContext Context(string remote, string local, string host = Expected)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(remote);
        context.Connection.LocalIpAddress = IPAddress.Parse(local);
        context.Request.Host = new HostString(host);
        return context;
    }

    [Theory]
    [InlineData("127.0.0.1", "127.0.0.1")]
    [InlineData("::ffff:127.0.0.1", "::ffff:127.0.0.1")]
    [InlineData("::1", "::1")]
    public void Loopback_IsAccepted(string remote, string local)
        => Assert.Equal(LoopbackRefusal.None, LoopbackGuard.Check(Context(remote, local), Expected));

    [Fact]
    public void ServerConnectingToItself_OnAPreciseInterface_IsAccepted()
    {
        // L0.10 : Kestrel lié à 172.25.0.2 seulement, remote = local.
        var context = Context("172.25.0.2", "172.25.0.2", "172.25.0.2:8096");
        Assert.Equal(LoopbackRefusal.None, LoopbackGuard.Check(context, "172.25.0.2:8096"));
    }

    [Theory]
    [InlineData("192.168.1.20", "172.25.0.2")]
    [InlineData("172.25.0.1", "172.25.0.2")]
    [InlineData("8.8.8.8", "127.0.0.1")]
    public void NonLocalConnection_IsRefused(string remote, string local)
        => Assert.Equal(LoopbackRefusal.NotLocal, LoopbackGuard.Check(Context(remote, local), Expected));

    [Theory]
    [InlineData("X-Forwarded-For")]
    [InlineData("X-Original-For")]
    [InlineData("X-Forwarded-Host")]
    [InlineData("X-Forwarded-Proto")]
    [InlineData("X-Real-IP")]
    [InlineData("Forwarded")]
    [InlineData("Via")]
    [InlineData("X-Client-IP")]
    [InlineData("True-Client-IP")]
    [InlineData("CF-Connecting-IP")]
    public void ForwardingHeader_IsRefused(string header)
    {
        var context = Context("127.0.0.1", "127.0.0.1");
        context.Request.Headers[header] = "203.0.113.9";
        Assert.Equal(LoopbackRefusal.ForwardingHeader, LoopbackGuard.Check(context, Expected));
    }

    [Theory]
    [InlineData("jellyfin.example.org")]
    [InlineData("localhost:8096")]
    [InlineData("127.0.0.1:8920")]
    [InlineData("")]
    public void ForeignHost_IsRefused(string host)
    {
        var context = Context("127.0.0.1", "127.0.0.1", host.Length == 0 ? "x" : host);
        if (host.Length == 0)
        {
            context.Request.Host = default;
        }

        Assert.Equal(LoopbackRefusal.ForeignHost, LoopbackGuard.Check(context, Expected));
    }

    [Fact]
    public void Host_IsCaseInsensitive_AndPort80MayBeImplicit()
    {
        Assert.True(LoopbackGuard.IsExpectedHost("[::1]:8096", "[::1]:8096"));
        Assert.True(LoopbackGuard.IsExpectedHost("127.0.0.1", "127.0.0.1:80"));
        Assert.False(LoopbackGuard.IsExpectedHost("127.0.0.1", "127.0.0.1:8096"));
    }
}
