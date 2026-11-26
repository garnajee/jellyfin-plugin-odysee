using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Odysee.Http;
using Jellyfin.Plugin.Odysee.Security;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Security;

/// <summary>V5 quinquies (RS-M9, reservation M1): no 302 to an invalid target or one resolved to a non-public address.</summary>
public class RedirectTargetValidatorTests
{
    private const string Good = "https://player.odycdn.com/v6/streams/" + Claims.FreeId + "/786fca.mp4?rss_exp=1&rss_sig=s";

    private static RedirectTargetValidator Create(params string[] addresses)
    {
        DnsResolver resolver = (_, _) => Task.FromResult(Array.ConvertAll(addresses, IPAddress.Parse));
        return new RedirectTargetValidator(resolver, OdyseeUrls.AllowedRedirectHosts);
    }

    [Fact]
    public async Task PublicResolution_IsAccepted()
        => Assert.Equal(RedirectRefusal.None, await Create("104.18.0.1", "2606:4700::6810:1").ValidateAsync(new Uri(Good), CancellationToken.None));

    [Theory]
    [InlineData("http://player.odycdn.com/v6/streams/x/786fca.mp4")]
    [InlineData("https://player.odycdn.com:8443/v6/streams/x/786fca.mp4")]
    [InlineData("https://user:pass@player.odycdn.com/v6/streams/x/786fca.mp4")]
    [InlineData("https://104.18.0.1/v6/streams/x/786fca.mp4")]
    [InlineData("https://[2606:4700::6810:1]/v6/streams/x/786fca.mp4")]
    [InlineData("https://player.odycdn.com/v6/streams/x/786fca.mp4#frag")]
    [InlineData("ftp://player.odycdn.com/v6/streams/x/786fca.mp4")]
    public async Task InvalidForm_IsRefused(string location)
        => Assert.Equal(RedirectRefusal.Form, await Create("104.18.0.1").ValidateAsync(new Uri(location), CancellationToken.None));

    [Fact]
    public async Task RelativeOrNull_IsRefused()
    {
        var validator = Create("104.18.0.1");
        Assert.Equal(RedirectRefusal.Form, await validator.ValidateAsync(null, CancellationToken.None));
        Assert.Equal(RedirectRefusal.Form, await validator.ValidateAsync(new Uri("/v6/streams/x", UriKind.Relative), CancellationToken.None));
    }

    [Theory]
    [InlineData("https://evil.example/v6/streams/x/786fca.mp4")]
    [InlineData("https://player.odycdn.com.evil.example/v6/streams/x/786fca.mp4")]
    public async Task UnknownHost_IsRefused(string location)
        => Assert.Equal(RedirectRefusal.Host, await Create("104.18.0.1").ValidateAsync(new Uri(location), CancellationToken.None));

    [Theory]
    [InlineData("10.0.0.5")]
    [InlineData("127.0.0.1")]
    [InlineData("192.168.1.10")]
    [InlineData("169.254.169.254")]
    [InlineData("::1")]
    [InlineData("fd00::1")]
    [InlineData("::ffff:10.0.0.1")]
    public async Task PrivateResolution_IsRefused(string address)
        => Assert.Equal(RedirectRefusal.NonPublicAddress, await Create(address).ValidateAsync(new Uri(Good), CancellationToken.None));

    [Fact]
    public async Task MixedPublicAndPrivate_IsRefused()
        => Assert.Equal(RedirectRefusal.NonPublicAddress, await Create("104.18.0.1", "10.0.0.5").ValidateAsync(new Uri(Good), CancellationToken.None));

    [Fact]
    public async Task EmptyOrFailedResolution_IsRefused()
    {
        Assert.Equal(RedirectRefusal.Unresolved, await Create().ValidateAsync(new Uri(Good), CancellationToken.None));
        var failing = new RedirectTargetValidator((_, _) => throw new SocketException((int)SocketError.HostNotFound), OdyseeUrls.AllowedRedirectHosts);
        Assert.Equal(RedirectRefusal.Unresolved, await failing.ValidateAsync(new Uri(Good), CancellationToken.None));
    }

    [Fact]
    public async Task Resolver_ReceivesTheHostOnly()
    {
        string? seen = null;
        var validator = new RedirectTargetValidator(
            (host, _) =>
            {
                seen = host;
                return Task.FromResult(new[] { IPAddress.Parse("104.18.0.1") });
            },
            OdyseeUrls.AllowedRedirectHosts);
        await validator.ValidateAsync(new Uri(Good), CancellationToken.None);
        Assert.Equal("player.odycdn.com", seen);
    }
}
