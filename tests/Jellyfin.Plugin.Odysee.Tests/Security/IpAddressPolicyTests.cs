using System.Net;
using Jellyfin.Plugin.Odysee.Security;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Security;

/// <summary>ADR-005 V1 et V2 ter : table de la politique d'adresses (RS-F3).</summary>
public class IpAddressPolicyTests
{
    [Fact]
    public void Ipv6WithScopeId_IsRefused()
    {
        Assert.True(IpAddressPolicy.IsAllowed(IPAddress.Parse("2606:4700::1111")));
        Assert.False(IpAddressPolicy.IsAllowed(new IPAddress(IPAddress.Parse("2606:4700::1111").GetAddressBytes(), 3)));
    }

    [Theory]
    [InlineData("0.0.0.0")]
    [InlineData("0.255.255.255")]
    [InlineData("10.0.0.0")]
    [InlineData("10.255.255.255")]
    [InlineData("100.64.0.0")]
    [InlineData("100.127.255.255")]
    [InlineData("127.0.0.1")]
    [InlineData("127.255.255.255")]
    [InlineData("169.254.169.254")]
    [InlineData("169.254.0.0")]
    [InlineData("172.16.0.0")]
    [InlineData("172.31.255.255")]
    [InlineData("192.0.0.0")]
    [InlineData("192.0.0.255")]
    [InlineData("192.0.2.1")]
    [InlineData("192.31.196.7")]
    [InlineData("192.52.193.7")]
    [InlineData("192.88.99.1")]
    [InlineData("192.168.0.0")]
    [InlineData("192.168.255.255")]
    [InlineData("192.175.48.9")]
    [InlineData("198.18.0.0")]
    [InlineData("198.19.255.255")]
    [InlineData("198.51.100.10")]
    [InlineData("203.0.113.10")]
    [InlineData("224.0.0.1")]
    [InlineData("239.255.255.255")]
    [InlineData("240.0.0.1")]
    [InlineData("255.255.255.254")]
    [InlineData("255.255.255.255")]
    public void DeniedIPv4_IsRefused(string text)
        => Assert.False(IpAddressPolicy.IsAllowed(IPAddress.Parse(text)));

    [Theory]
    [InlineData("1.1.1.1")]
    [InlineData("8.8.8.8")]
    [InlineData("9.255.255.255")]
    [InlineData("11.0.0.0")]
    [InlineData("100.63.255.255")]
    [InlineData("100.128.0.0")]
    [InlineData("126.255.255.255")]
    [InlineData("128.0.0.0")]
    [InlineData("169.253.255.255")]
    [InlineData("169.255.0.0")]
    [InlineData("172.15.255.255")]
    [InlineData("172.32.0.0")]
    [InlineData("191.255.255.255")]
    [InlineData("192.0.1.1")]
    [InlineData("192.0.3.0")]
    [InlineData("192.31.195.255")]
    [InlineData("192.31.197.0")]
    [InlineData("192.52.192.255")]
    [InlineData("192.52.194.0")]
    [InlineData("192.88.98.255")]
    [InlineData("192.88.100.0")]
    [InlineData("192.167.255.255")]
    [InlineData("192.169.0.0")]
    [InlineData("192.175.47.255")]
    [InlineData("192.175.49.0")]
    [InlineData("198.17.255.255")]
    [InlineData("198.20.0.0")]
    [InlineData("198.51.99.255")]
    [InlineData("198.51.101.0")]
    [InlineData("203.0.112.255")]
    [InlineData("203.0.114.0")]
    [InlineData("223.255.255.255")]
    public void PublicIPv4_AndRangeNeighbours_AreAccepted(string text)
        => Assert.True(IpAddressPolicy.IsAllowed(IPAddress.Parse(text)));

    [Theory]
    [InlineData("::")]
    [InlineData("::1")]
    [InlineData("::2")]
    [InlineData("::8.8.8.8")] // IPv4-compatible : refusé (ADR : ::/96 hors de 2000::/3)
    [InlineData("::10.0.0.1")]
    [InlineData("64:ff9b::a00:1")] // NAT64 vers 10.0.0.1
    [InlineData("64:ff9b::808:808")] // NAT64 vers 8.8.8.8 : refusé aussi
    [InlineData("64:ff9b:1::1")]
    [InlineData("100::1")]
    [InlineData("5f00::1")]
    [InlineData("fc00::1")]
    [InlineData("fd12:3456::1")]
    [InlineData("fe80::1")]
    [InlineData("febf::1")]
    [InlineData("fec0::1")]
    [InlineData("ff02::1")]
    [InlineData("1fff:ffff:ffff:ffff:ffff:ffff:ffff:ffff")]
    [InlineData("4000::1")]
    public void NonGlobalIPv6_IsRefused(string text)
        => Assert.False(IpAddressPolicy.IsAllowed(IPAddress.Parse(text)));

    [Theory]
    [InlineData("2001::1")] // Teredo
    [InlineData("2001:0:ffff::1")]
    [InlineData("2001:1::1")]
    [InlineData("2001:2::1")]
    [InlineData("2001:3::1")]
    [InlineData("2001:10::1")]
    [InlineData("2001:20::1")]
    [InlineData("2001:1ff:ffff::1")] // dernière adresse de 2001::/23
    [InlineData("2001:db8::1")]
    [InlineData("2001:db8:ffff::1")]
    [InlineData("2002::1")]
    [InlineData("2002:808:808::1")] // 6to4 vers 8.8.8.8
    [InlineData("2002:ffff::1")]
    [InlineData("3fff::1")]
    [InlineData("3fff:fff:ffff::1")]
    public void DeniedRangesInsideGlobalUnicast_AreRefused(string text)
        => Assert.False(IpAddressPolicy.IsAllowed(IPAddress.Parse(text)));

    [Theory]
    [InlineData("2001:200::1")] // juste après 2001::/23
    [InlineData("2001:4860:4860::8888")]
    [InlineData("2001:db7:ffff::1")]
    [InlineData("2001:db9::1")]
    [InlineData("2003::1")]
    [InlineData("2000::1")]
    [InlineData("2606:4700:4700::1111")]
    [InlineData("2a00:1450:4007:80f::200e")]
    [InlineData("3ffe::1")]
    [InlineData("3fff:1000::1")] // juste après 3fff::/20
    [InlineData("3fff:f000::1")] // 3fff::/20 s'arrête avant : 3fff:0fff
    [InlineData("3fff:ffff:ffff:ffff:ffff:ffff:ffff:ffff")]
    public void GlobalIPv6_IsAccepted(string text)
    {
        // 3fff:ffff:... est hors de 3fff::/20 (3fff:0000-0fff) donc accepté ; 3fff:1000:: aussi.
        Assert.True(IpAddressPolicy.IsAllowed(IPAddress.Parse(text)));
    }

    [Theory]
    [InlineData("::ffff:10.0.0.1")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("::ffff:169.254.169.254")]
    [InlineData("::ffff:192.168.1.1")]
    [InlineData("::ffff:0.0.0.0")]
    [InlineData("::ffff:255.255.255.255")]
    [InlineData("::ffff:a00:1")]
    public void MappedPrivateIPv4_IsRefused(string text)
        => Assert.False(IpAddressPolicy.IsAllowed(IPAddress.Parse(text)));

    [Theory]
    [InlineData("::ffff:8.8.8.8")]
    [InlineData("::ffff:1.1.1.1")]
    public void MappedPublicIPv4_IsAccepted(string text)
        => Assert.True(IpAddressPolicy.IsAllowed(IPAddress.Parse(text)));

    [Fact]
    public void Null_Throws()
        => Assert.Throws<System.ArgumentNullException>(() => IpAddressPolicy.IsAllowed(null!));
}
