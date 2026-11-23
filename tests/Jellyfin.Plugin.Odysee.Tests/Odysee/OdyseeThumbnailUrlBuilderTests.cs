using System;
using Jellyfin.Plugin.Odysee.Images;
using Jellyfin.Plugin.Odysee.Odysee.Http;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Odysee;

public class OdyseeThumbnailUrlBuilderTests
{
    private readonly OdyseeThumbnailUrlBuilder _builder = new();

    [Fact]
    public void Build_UsesTheVerifiedResizerForm_AndPassesTheSafeFetcherUrlValidation()
    {
        var url = _builder.Build(new Uri("https://thumbs.odycdn.com/abc.webp"), 390, 220);
        Assert.Equal("https://thumbnails.odycdn.com/optimize/s:390:220/quality:85/plain/https://thumbs.odycdn.com/abc.webp", url!.AbsoluteUri);
        Assert.True(SafeImageFetcher.TryValidateUrl(url.AbsoluteUri, out _));
    }

    [Theory]
    [InlineData("http://thumbs.odycdn.com/a.png")]
    [InlineData("https://127.0.0.1/a.png")]
    [InlineData("https://[::1]/a.png")]
    [InlineData("https://u:p@thumbs.odycdn.com/a.png")]
    [InlineData("https://thumbs.odycdn.com:8443/a.png")]
    [InlineData("ftp://thumbs.odycdn.com/a.png")]
    public void Build_RefusesUnacceptableSources(string source)
        => Assert.Null(_builder.Build(new Uri(source), 390, 220));

    [Theory]
    [InlineData(0, 220)]
    [InlineData(390, 0)]
    [InlineData(5000, 220)]
    [InlineData(-1, 1)]
    public void Build_RefusesUnreasonableSizes(int width, int height)
        => Assert.Null(_builder.Build(new Uri("https://thumbs.odycdn.com/a.png"), width, height));

    [Fact]
    public void Build_RefusesTooLongResults_AndKeepsPipesEncoded()
    {
        Assert.Null(_builder.Build(new Uri("https://thumbs.odycdn.com/" + new string('a', 2100)), 390, 220));

        // Le « | » (séparateur de ConvertImageToLocal) ne survit jamais dans l'URL produite : il reste encodé.
        var piped = _builder.Build(new Uri("https://thumbs.odycdn.com/a%7Cb|c.png"), 390, 220);
        Assert.DoesNotContain('|', piped!.AbsoluteUri);
        Assert.True(SafeImageFetcher.TryValidateUrl(piped.AbsoluteUri, out _));
    }
}
