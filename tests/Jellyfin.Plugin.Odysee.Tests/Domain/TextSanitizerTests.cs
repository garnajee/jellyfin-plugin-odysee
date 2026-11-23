using System;
using Jellyfin.Plugin.Odysee.Domain;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Domain;

public class TextSanitizerTests
{
    [Theory]
    [InlineData("Hello https://evil.invalid/x world", "Hello world")]
    [InlineData("lbry://@chan#1/video ok", "ok")]
    [InlineData("see www.evil.invalid/a b", "see b")]
    [InlineData("<b>bold</b> &amp; <i>x</i>", "bold & x")]
    [InlineData("a​b\tc\n d", "ab c d")]
    [InlineData("  ", "")]
    [InlineData(null, "")]
    public void SanitizeLine_Cases(string? raw, string expected)
        => Assert.Equal(expected, TextSanitizer.SanitizeLine(raw, 100));

    [Fact]
    public void SanitizeLine_DecodedEntitiesCannotRebuildAUrlOrATag()
    {
        var result = TextSanitizer.SanitizeLine("&lt;img src=x&gt; &#104;ttps://evil.invalid/p", 100);
        Assert.DoesNotContain("evil.invalid", result, StringComparison.Ordinal);
        Assert.DoesNotContain("<", result, StringComparison.Ordinal);
    }

    [Fact]
    public void SanitizeLine_IsBounded()
        => Assert.Equal(5, TextSanitizer.SanitizeLine("abcdefghij", 5).Length);

    [Fact]
    public void ToPlainText_ConvertsLinksAndImages()
    {
        var text = TextSanitizer.ToPlainText("[t](https://a.invalid/x) ![alt](https://b.invalid/i.png) ![r][ref]", 1000);
        Assert.DoesNotContain("![", text, StringComparison.Ordinal);
        Assert.DoesNotContain("](", text, StringComparison.Ordinal);
        Assert.Contains("t (https://a.invalid/x)", text, StringComparison.Ordinal);
    }

    [Fact]
    public void ToPlainText_StripsTags_AndReplacesLessThan()
    {
        var text = TextSanitizer.ToPlainText("<script>alert(1)</script>a &lt;b&gt; 1 < 2", 1000);
        Assert.DoesNotContain("<", text, StringComparison.Ordinal);
        Assert.Contains("‹", text, StringComparison.Ordinal);
    }

    [Fact]
    public void ToPlainText_KeepsLineBreaks_CollapsesBlankRuns_AndDropsControls()
        => Assert.Equal("a\nb\n\nc", TextSanitizer.ToPlainText("a\r\nb\n\n\n\n\u0007c", 1000));

    [Fact]
    public void Truncate_NeverSplitsASurrogatePair()
        => Assert.Equal("a", TextSanitizer.Truncate("a\U0001F600", 2));
}
