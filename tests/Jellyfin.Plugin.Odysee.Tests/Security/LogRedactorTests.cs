using System;
using Jellyfin.Plugin.Odysee.Security;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Security;

public class LogRedactorTests
{
    [Theory]
    [InlineData("https://player.odycdn.com/v6/streams/x/786fca.mp4?download=true&rss_exp=1&rss_sig=SECRET", "https://player.odycdn.com/v6/streams/x/786fca.mp4?***")]
    [InlineData("https://secure.odycdn.com/SECRETHASH/v6/streams/x/786fca.mp4?hash77=SECRET", "https://secure.odycdn.com/***/v6/streams/x/786fca.mp4?***")]
    [InlineData("https://user:SECRET@player.odycdn.com/x.mp4", "https://player.odycdn.com/x.mp4")]
    [InlineData("https://odysee.com/x#SECRET", "https://odysee.com/x")]
    [InlineData("http://127.0.0.1:8096/Odysee/Stream/abc?r=SECRET", "http://127.0.0.1:8096/Odysee/Stream/abc?***")]
    [InlineData("https://api.na-backend.odysee.com/api/v1/proxy", "https://api.na-backend.odysee.com/api/v1/proxy")]
    public void RedactUrl_KeepsOnlySchemeHostPortAndPath(string url, string expected)
    {
        var redacted = LogRedactor.RedactUrl(new Uri(url));
        Assert.Equal(expected, redacted);
        Assert.DoesNotContain("SECRET", redacted, StringComparison.Ordinal);
    }

    [Fact]
    public void RedactUrl_HandlesNullAndRelative()
    {
        Assert.Equal("(null)", LogRedactor.RedactUrl(null));
        Assert.Equal("(relative)", LogRedactor.RedactUrl(new Uri("/a?b=SECRET", UriKind.Relative)));
    }

    [Theory]
    [InlineData("rpc call resolve() on https://lbrynet.example/x?auth_token=SECRET: EOF")]
    [InlineData("redirect to https://player.odycdn.com/v6/streams/a/b.mp4?rss_sig=SECRET&rss_exp=1")]
    [InlineData("auth_token=SECRET&x=1")]
    [InlineData("{\"access_token\":\"SECRET\",\"refresh_token\":\"SECRET\"}")]
    [InlineData("device_code=SECRET user_code=SECRET")]
    [InlineData("Authorization: Bearer SECRET")]
    [InlineData("header X-Emby-Token: SECRET")]
    [InlineData("bearer SECRET")]
    [InlineData("token=SECRET")]
    [InlineData("contact alice.SECRET@example.com now")]
    [InlineData("hash77=SECRET")]
    [InlineData("https://u:SECRET@secure.odycdn.com/SECRET/v6/x.mp4")]
    public void RedactText_RemovesSecrets(string text)
    {
        var redacted = LogRedactor.RedactText(text);
        Assert.DoesNotContain("SECRET", redacted, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("rss_sig=")]
    [InlineData("hash77=")]
    [InlineData("auth_token=")]
    [InlineData("Bearer ")]
    public void RedactText_LeavesNoForbiddenPatternWithAValue(string pattern)
    {
        var redacted = LogRedactor.RedactText("a " + pattern + "VALUE b");
        Assert.DoesNotContain("VALUE", redacted, StringComparison.Ordinal);
    }

    [Fact]
    public void RedactText_KeepsHarmlessText()
        => Assert.Equal("claim_search JSON-RPC -32603: internal error", LogRedactor.RedactText("claim_search JSON-RPC -32603: internal error"));

    [Fact]
    public void RedactText_HandlesNull()
        => Assert.Equal(string.Empty, LogRedactor.RedactText(null));

    [Fact]
    public void Fingerprint_IsShortStableAndKeyed()
    {
        var a = LogRedactor.Fingerprint("linux", TestKeys.Sequential());
        Assert.Equal(8, a.Length);
        Assert.Equal(a, LogRedactor.Fingerprint("linux", TestKeys.Sequential()));
        Assert.NotEqual(a, LogRedactor.Fingerprint("linux", new byte[32]));
        Assert.DoesNotContain("linux", a, StringComparison.Ordinal);
    }
}
