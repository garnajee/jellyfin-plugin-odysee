using System;
using System.Buffers.Binary;

namespace Jellyfin.Plugin.Odysee.Images;

/// <summary>Image format recognized by its magic bytes.</summary>
public enum DetectedImageFormat
{
    /// <summary>Unrecognized format.</summary>
    Unknown = 0,

    /// <summary>PNG.</summary>
    Png,

    /// <summary>JPEG.</summary>
    Jpeg,

    /// <summary>WebP.</summary>
    WebP,

    /// <summary>GIF.</summary>
    Gif,
}

/// <summary>Result of the inspection of an image header.</summary>
/// <param name="Accepted">True if the format is recognized and the dimensions are within bounds.</param>
/// <param name="Format">Detected format (even when the dimensions are refused).</param>
/// <param name="Width">Width read (0 if unreadable).</param>
/// <param name="Height">Height read (0 if unreadable).</param>
/// <param name="Frames">Number of frames (GIF, APNG); 1 for the other formats.</param>
/// <param name="Reason">Reason for the refusal, without any image data.</param>
public sealed record ImageInspection(bool Accepted, DetectedImageFormat Format, long Width, long Height, int Frames, string? Reason);

/// <summary>
/// Reads the dimensions of an image from its header, without decoding it (ADR-005 §2, RS-M8). Protects the Jellyfin
/// image encoder against "bombs" (30000 x 30000 PNG of a few KB). Any truncation is a refusal.
/// </summary>
public static class ImageHeaderInspector
{
    /// <summary>Maximum width and height (RS-M8).</summary>
    public const int MaxDimension = 4096;

    /// <summary>Maximum number of pixels: 16 x 1024 x 1024, i.e. exactly 4096 x 4096 (RS-M8).</summary>
    public const long MaxPixels = 16L * 1024 * 1024;

    /// <summary>Maximum number of frames of a GIF or an APNG (RS-M8).</summary>
    public const int MaxGifFrames = 100;

    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>
    /// Inspects the bytes of an image.
    /// </summary>
    /// <param name="data">Complete content (or a sufficient beginning, except GIF which must be walked in full).</param>
    /// <returns>The result.</returns>
    public static ImageInspection Inspect(ReadOnlySpan<byte> data)
    {
        if (data.StartsWith(PngSignature))
        {
            return InspectPng(data);
        }

        if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
        {
            return InspectJpeg(data);
        }

        if (data.Length >= 12 && data[..4].SequenceEqual("RIFF"u8) && data.Slice(8, 4).SequenceEqual("WEBP"u8))
        {
            return InspectWebP(data);
        }

        if (data.Length >= 6 && (data[..6].SequenceEqual("GIF87a"u8) || data[..6].SequenceEqual("GIF89a"u8)))
        {
            return InspectGif(data);
        }

        return Refuse(DetectedImageFormat.Unknown, "unknown signature");
    }

    /// <summary>
    /// MIME type matching the format.
    /// </summary>
    /// <param name="format">Format.</param>
    /// <returns>The MIME type, or null if unknown.</returns>
    public static string? MimeType(DetectedImageFormat format) => format switch
    {
        DetectedImageFormat.Png => "image/png",
        DetectedImageFormat.Jpeg => "image/jpeg",
        DetectedImageFormat.WebP => "image/webp",
        DetectedImageFormat.Gif => "image/gif",
        _ => null,
    };

    private static ImageInspection InspectPng(ReadOnlySpan<byte> data)
    {
        // Signature (8) + length (4) + "IHDR" (4) + width (4) + height (4), big-endian 32-bit integers.
        if (data.Length < 24 || !data.Slice(12, 4).SequenceEqual("IHDR"u8))
        {
            return Refuse(DetectedImageFormat.Png, "png header unreadable");
        }

        var dimensions = Check(DetectedImageFormat.Png, BinaryPrimitives.ReadUInt32BigEndian(data[16..]), BinaryPrimitives.ReadUInt32BigEndian(data[20..]), 1);
        if (!dimensions.Accepted)
        {
            return dimensions;
        }

        // APNG: the acTL chunk (frame count) precedes the first IDAT. Each chunk: length (4) + type (4) + data + CRC (4).
        var pos = 33; // after the IHDR chunk (8 + 25)
        while (pos + 8 <= data.Length)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(data[pos..]);
            var type = data.Slice(pos + 4, 4);
            if (type.SequenceEqual("IDAT"u8))
            {
                break;
            }

            if (type.SequenceEqual("acTL"u8))
            {
                if (length < 8 || pos + 16 > data.Length)
                {
                    return Refuse(DetectedImageFormat.Png, "apng header unreadable");
                }

                var frames = BinaryPrimitives.ReadUInt32BigEndian(data[(pos + 8)..]);
                return frames is >= 1 and <= MaxGifFrames
                    ? new ImageInspection(true, DetectedImageFormat.Png, dimensions.Width, dimensions.Height, (int)frames, null)
                    : new ImageInspection(false, DetectedImageFormat.Png, dimensions.Width, dimensions.Height, (int)Math.Min(frames, int.MaxValue), "apng has too many frames");
            }

            var next = (long)pos + 12 + length;
            if (next > data.Length)
            {
                break;
            }

            pos = (int)next;
        }

        return dimensions;
    }

    private static ImageInspection InspectJpeg(ReadOnlySpan<byte> data)
    {
        var pos = 2;
        while (pos < data.Length)
        {
            if (data[pos] != 0xFF)
            {
                return Refuse(DetectedImageFormat.Jpeg, "jpeg segment misaligned");
            }

            while (pos < data.Length && data[pos] == 0xFF)
            {
                pos++; // padding bytes
            }

            if (pos >= data.Length)
            {
                break;
            }

            var marker = data[pos++];
            if (marker == 0x01 || (marker >= 0xD0 && marker <= 0xD8))
            {
                continue; // markers without a length
            }

            if (marker == 0xD9 || marker == 0xDA)
            {
                return Refuse(DetectedImageFormat.Jpeg, "jpeg frame header not found");
            }

            if (pos + 2 > data.Length)
            {
                break;
            }

            var length = BinaryPrimitives.ReadUInt16BigEndian(data[pos..]);
            var isStartOfFrame = marker >= 0xC0 && marker <= 0xCF && marker != 0xC4 && marker != 0xC8 && marker != 0xCC;
            if (isStartOfFrame)
            {
                // Length (2) + precision (1) + height (2) + width (2).
                if (length < 8 || pos + 7 > data.Length)
                {
                    break;
                }

                var height = BinaryPrimitives.ReadUInt16BigEndian(data[(pos + 3)..]);
                var width = BinaryPrimitives.ReadUInt16BigEndian(data[(pos + 5)..]);
                return Check(DetectedImageFormat.Jpeg, width, height, 1);
            }

            if (length < 2)
            {
                return Refuse(DetectedImageFormat.Jpeg, "jpeg segment length invalid");
            }

            pos += length;
        }

        return Refuse(DetectedImageFormat.Jpeg, "jpeg truncated");
    }

    private static ImageInspection InspectWebP(ReadOnlySpan<byte> data)
    {
        // RIFF (4) + size (4) + WEBP (4) + fourcc of the first chunk (4) + chunk size (4) + payload at 20.
        if (data.Length < 30)
        {
            return Refuse(DetectedImageFormat.WebP, "webp truncated");
        }

        var chunk = data.Slice(12, 4);
        if (chunk.SequenceEqual("VP8X"u8))
        {
            // Flags (4), then width - 1 and height - 1 on 24 bits, little-endian.
            // Bit 0x02 of the flags = animation: refused (multiple frames not bounded by the dimensions alone).
            if ((data[20] & 0x02) != 0)
            {
                return Refuse(DetectedImageFormat.WebP, "animated webp refused");
            }

            var width = 1L + data[24] + (data[25] << 8) + (data[26] << 16);
            var height = 1L + data[27] + (data[28] << 8) + (data[29] << 16);
            return Check(DetectedImageFormat.WebP, width, height, 1);
        }

        if (chunk.SequenceEqual("VP8L"u8))
        {
            if (data[20] != 0x2F)
            {
                return Refuse(DetectedImageFormat.WebP, "vp8l signature invalid");
            }

            var bits = BinaryPrimitives.ReadUInt32LittleEndian(data[21..]);
            return Check(DetectedImageFormat.WebP, (bits & 0x3FFF) + 1, ((bits >> 14) & 0x3FFF) + 1, 1);
        }

        if (chunk.SequenceEqual("VP8 "u8))
        {
            // Frame tag (3 bytes), start code 9D 01 2A, then width and height on 14 bits.
            if (data[23] != 0x9D || data[24] != 0x01 || data[25] != 0x2A)
            {
                return Refuse(DetectedImageFormat.WebP, "vp8 start code invalid");
            }

            return Check(
                DetectedImageFormat.WebP,
                BinaryPrimitives.ReadUInt16LittleEndian(data[26..]) & 0x3FFF,
                BinaryPrimitives.ReadUInt16LittleEndian(data[28..]) & 0x3FFF,
                1);
        }

        return Refuse(DetectedImageFormat.WebP, "webp chunk unsupported");
    }

    private static ImageInspection InspectGif(ReadOnlySpan<byte> data)
    {
        if (data.Length < 13)
        {
            return Refuse(DetectedImageFormat.Gif, "gif truncated");
        }

        long screenWidth = BinaryPrimitives.ReadUInt16LittleEndian(data[6..]);
        long screenHeight = BinaryPrimitives.ReadUInt16LittleEndian(data[8..]);
        var screen = Check(DetectedImageFormat.Gif, screenWidth, screenHeight, 0);
        if (!screen.Accepted)
        {
            return screen;
        }

        var packed = data[10];
        var pos = 13;
        if ((packed & 0x80) != 0)
        {
            pos += 3 * (1 << ((packed & 0x07) + 1));
        }

        var frames = 0;
        while (pos < data.Length)
        {
            var block = data[pos++];
            switch (block)
            {
                case 0x3B: // end of stream
                    return frames == 0
                        ? Refuse(DetectedImageFormat.Gif, "gif without image")
                        : new ImageInspection(true, DetectedImageFormat.Gif, screenWidth, screenHeight, frames, null);
                case 0x21: // extension: label then sub-blocks
                    pos++;
                    if (!SkipSubBlocks(data, ref pos))
                    {
                        return Refuse(DetectedImageFormat.Gif, "gif truncated");
                    }

                    break;
                case 0x2C: // image descriptor: x, y, width, height, flags
                    if (pos + 9 > data.Length)
                    {
                        return Refuse(DetectedImageFormat.Gif, "gif truncated");
                    }

                    frames++;
                    if (frames > MaxGifFrames)
                    {
                        return new ImageInspection(false, DetectedImageFormat.Gif, screenWidth, screenHeight, frames, "gif has too many frames");
                    }

                    var frame = Check(DetectedImageFormat.Gif, BinaryPrimitives.ReadUInt16LittleEndian(data[(pos + 4)..]), BinaryPrimitives.ReadUInt16LittleEndian(data[(pos + 6)..]), frames);
                    if (!frame.Accepted)
                    {
                        return frame;
                    }

                    var imagePacked = data[pos + 8];
                    pos += 9;
                    if ((imagePacked & 0x80) != 0)
                    {
                        pos += 3 * (1 << ((imagePacked & 0x07) + 1));
                    }

                    pos++; // minimum LZW code size
                    if (!SkipSubBlocks(data, ref pos))
                    {
                        return Refuse(DetectedImageFormat.Gif, "gif truncated");
                    }

                    break;
                default:
                    return Refuse(DetectedImageFormat.Gif, "gif block invalid");
            }
        }

        return Refuse(DetectedImageFormat.Gif, "gif truncated");
    }

    private static bool SkipSubBlocks(ReadOnlySpan<byte> data, ref int pos)
    {
        while (pos < data.Length)
        {
            var size = data[pos++];
            if (size == 0)
            {
                return true;
            }

            pos += size;
        }

        return false;
    }

    private static ImageInspection Check(DetectedImageFormat format, long width, long height, int frames)
    {
        if (width <= 0 || height <= 0)
        {
            return new ImageInspection(false, format, width, height, frames, "dimensions unreadable");
        }

        if (width > MaxDimension || height > MaxDimension || width * height > MaxPixels)
        {
            return new ImageInspection(false, format, width, height, frames, "dimensions too large");
        }

        return new ImageInspection(true, format, width, height, frames, null);
    }

    private static ImageInspection Refuse(DetectedImageFormat format, string reason)
        => new(false, format, 0, 0, 0, reason);
}
