using System;
using System.Linq;
using Jellyfin.Plugin.Odysee.Images;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Images;

/// <summary>ADR-005 V2 bis (RS-M8) : dimensions lues dans l'en-tête, bombes refusées.</summary>
public class ImageHeaderInspectorTests
{
    private static byte[] ApngWith(uint frames)
    {
        var png = ImageBuilders.Png(10, 10).ToList();
        png.AddRange([0, 0, 0, 8, (byte)'a', (byte)'c', (byte)'T', (byte)'L']);
        png.AddRange([(byte)(frames >> 24), (byte)(frames >> 16), (byte)(frames >> 8), (byte)frames, 0, 0, 0, 0]);
        png.AddRange([0, 0, 0, 0]);
        png.AddRange([0, 0, 0, 0, (byte)'I', (byte)'D', (byte)'A', (byte)'T']);
        return [.. png];
    }

    [Theory]
    [InlineData(1u, true)]
    [InlineData(100u, true)]
    [InlineData(101u, false)]
    [InlineData(uint.MaxValue, false)]
    public void Apng_FrameCountIsBounded(uint frames, bool accepted)
    {
        var result = ImageHeaderInspector.Inspect(ApngWith(frames));
        Assert.Equal(accepted, result.Accepted);
        Assert.Equal(DetectedImageFormat.Png, result.Format);
    }

    [Fact]
    public void Png_WithoutAnimationChunk_StaysAccepted()
        => Assert.True(ImageHeaderInspector.Inspect(ImageBuilders.Png(390, 220)).Accepted);

    [Fact]
    public void WebP_AnimatedVp8x_IsRefused()
    {
        var data = ImageBuilders.WebPExtended(100, 100);
        data[20] = 0x02; // drapeau d'animation
        var result = ImageHeaderInspector.Inspect(data);
        Assert.False(result.Accepted);
        Assert.Equal(DetectedImageFormat.WebP, result.Format);

        data[20] = 0x10; // métadonnées sans animation : accepté
        Assert.True(ImageHeaderInspector.Inspect(data).Accepted);
    }

    [Fact]
    public void Png_30000x30000Bomb_IsRefused()
    {
        var result = ImageHeaderInspector.Inspect(ImageBuilders.Png(30000, 30000));
        Assert.False(result.Accepted);
        Assert.Equal(DetectedImageFormat.Png, result.Format);
        Assert.Equal(30000, result.Width);
    }

    [Theory]
    [InlineData(4096u, 4096u, true)]
    [InlineData(3840u, 2160u, true)]
    [InlineData(1u, 1u, true)]
    [InlineData(4097u, 1u, false)]
    [InlineData(1u, 4097u, false)]
    [InlineData(0u, 10u, false)]
    [InlineData(10u, 0u, false)]
    [InlineData(uint.MaxValue, uint.MaxValue, false)]
    [InlineData(4096u, 4097u, false)]
    public void Png_Bounds(uint width, uint height, bool accepted)
        => Assert.Equal(accepted, ImageHeaderInspector.Inspect(ImageBuilders.Png(width, height)).Accepted);

    [Fact]
    public void Png_Truncated_Or_WithoutIhdr_IsRefused()
    {
        var png = ImageBuilders.Png(10, 10);
        Assert.False(ImageHeaderInspector.Inspect(png.AsSpan(0, 23)).Accepted);
        png[12] = (byte)'X';
        Assert.False(ImageHeaderInspector.Inspect(png).Accepted);
    }

    [Theory]
    [InlineData(4096, 4096, true)]
    [InlineData(1920, 1080, true)]
    [InlineData(5000, 3000, false)]
    [InlineData(4097, 1, false)]
    [InlineData(0, 100, false)]
    public void Jpeg_Bounds(int width, int height, bool accepted)
        => Assert.Equal(accepted, ImageHeaderInspector.Inspect(ImageBuilders.Jpeg((ushort)width, (ushort)height)).Accepted);

    [Fact]
    public void Jpeg_ProgressiveSof2_AndWithoutApp0_AreRead()
    {
        var result = ImageHeaderInspector.Inspect(ImageBuilders.Jpeg(640, 480, withApp0: false, sof: 0xC2));
        Assert.True(result.Accepted);
        Assert.Equal(640, result.Width);
        Assert.Equal(480, result.Height);
    }

    [Fact]
    public void Jpeg_C4IsNotAFrameHeader_AndTruncationIsRefused()
    {
        Assert.False(ImageHeaderInspector.Inspect(ImageBuilders.Jpeg(10, 10, sof: 0xC4)).Accepted);
        var jpeg = ImageBuilders.Jpeg(10, 10);
        Assert.False(ImageHeaderInspector.Inspect(jpeg.AsSpan(0, jpeg.Length - 8)).Accepted);
        Assert.False(ImageHeaderInspector.Inspect(jpeg.AsSpan(0, 3)).Accepted);
    }

    [Fact]
    public void Jpeg_EndOfImageBeforeFrameHeader_IsRefused()
        => Assert.False(ImageHeaderInspector.Inspect(new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 }).Accepted);

    [Theory]
    [InlineData(4096, 4096, true)]
    [InlineData(8192, 8192, false)]
    [InlineData(4097, 1, false)]
    public void WebPExtended_Bounds(int width, int height, bool accepted)
        => Assert.Equal(accepted, ImageHeaderInspector.Inspect(ImageBuilders.WebPExtended(width, height)).Accepted);

    [Theory]
    [InlineData(390, 220, true)]
    [InlineData(16383, 16383, false)]
    [InlineData(4097, 10, false)]
    public void WebPLossy_Bounds(int width, int height, bool accepted)
        => Assert.Equal(accepted, ImageHeaderInspector.Inspect(ImageBuilders.WebPLossy(width, height)).Accepted);

    [Theory]
    [InlineData(4096, 4096, true)]
    [InlineData(16384, 16384, false)]
    [InlineData(4097, 10, false)]
    public void WebPLossless_Bounds(int width, int height, bool accepted)
        => Assert.Equal(accepted, ImageHeaderInspector.Inspect(ImageBuilders.WebPLossless(width, height)).Accepted);

    [Fact]
    public void WebP_Truncated_Or_BadStartCode_IsRefused()
    {
        var lossy = ImageBuilders.WebPLossy(10, 10);
        Assert.False(ImageHeaderInspector.Inspect(lossy.AsSpan(0, 29)).Accepted);
        lossy[24] = 0;
        Assert.False(ImageHeaderInspector.Inspect(lossy).Accepted);
        var lossless = ImageBuilders.WebPLossless(10, 10);
        lossless[20] = 0;
        Assert.False(ImageHeaderInspector.Inspect(lossless).Accepted);
    }

    [Fact]
    public void Gif_OneFrame_IsAccepted_With100Frames_AndRefusedWith101()
    {
        Assert.True(ImageHeaderInspector.Inspect(ImageBuilders.Gif(10, 10, [(10, 10)])).Accepted);
        var hundred = ImageHeaderInspector.Inspect(ImageBuilders.Gif(10, 10, Enumerable.Repeat(((ushort)10, (ushort)10), 100).ToList()));
        Assert.True(hundred.Accepted);
        Assert.Equal(100, hundred.Frames);
        var tooMany = ImageHeaderInspector.Inspect(ImageBuilders.Gif(10, 10, Enumerable.Repeat(((ushort)10, (ushort)10), 101).ToList()));
        Assert.False(tooMany.Accepted);
    }

    [Fact]
    public void Gif_InnerFrameTooLarge_Or_ScreenTooLarge_IsRefused()
    {
        Assert.False(ImageHeaderInspector.Inspect(ImageBuilders.Gif(10, 10, [(10, 10), (5000, 10)])).Accepted);
        Assert.False(ImageHeaderInspector.Inspect(ImageBuilders.Gif(30000, 30000, [(10, 10)])).Accepted);
    }

    [Fact]
    public void Gif_Unterminated_Truncated_Or_WithoutImage_IsRefused()
    {
        Assert.False(ImageHeaderInspector.Inspect(ImageBuilders.Gif(10, 10, [(10, 10)], terminate: false)).Accepted);
        var gif = ImageBuilders.Gif(10, 10, [(10, 10)]);
        Assert.False(ImageHeaderInspector.Inspect(gif.AsSpan(0, gif.Length - 6)).Accepted);
        Assert.False(ImageHeaderInspector.Inspect(ImageBuilders.Gif(10, 10, [])).Accepted);
        Assert.False(ImageHeaderInspector.Inspect(gif.AsSpan(0, 12)).Accepted);
    }

    [Fact]
    public void UnknownSignature_Svg_Empty_AreRefused()
    {
        Assert.False(ImageHeaderInspector.Inspect([]).Accepted);
        Assert.False(ImageHeaderInspector.Inspect("<svg xmlns='http://www.w3.org/2000/svg'/>"u8).Accepted);
        Assert.False(ImageHeaderInspector.Inspect("<html></html>"u8).Accepted);
        Assert.Equal(DetectedImageFormat.Unknown, ImageHeaderInspector.Inspect("GIF"u8).Format);
    }

    [Fact]
    public void MimeType_MapsFormats()
    {
        Assert.Equal("image/png", ImageHeaderInspector.MimeType(DetectedImageFormat.Png));
        Assert.Equal("image/jpeg", ImageHeaderInspector.MimeType(DetectedImageFormat.Jpeg));
        Assert.Equal("image/webp", ImageHeaderInspector.MimeType(DetectedImageFormat.WebP));
        Assert.Equal("image/gif", ImageHeaderInspector.MimeType(DetectedImageFormat.Gif));
        Assert.Null(ImageHeaderInspector.MimeType(DetectedImageFormat.Unknown));
    }
}
