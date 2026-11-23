using System;
using System.Buffers.Binary;

namespace Jellyfin.Plugin.Odysee.Images;

/// <summary>Format d'image reconnu par ses octets magiques.</summary>
public enum DetectedImageFormat
{
    /// <summary>Format non reconnu.</summary>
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

/// <summary>Résultat de l'inspection d'un en-tête d'image.</summary>
/// <param name="Accepted">Vrai si le format est reconnu et les dimensions sont dans les bornes.</param>
/// <param name="Format">Format détecté (même en cas de refus de dimensions).</param>
/// <param name="Width">Largeur lue (0 si illisible).</param>
/// <param name="Height">Hauteur lue (0 si illisible).</param>
/// <param name="Frames">Nombre d'images (GIF, APNG) ; 1 pour les autres formats.</param>
/// <param name="Reason">Raison du refus, sans donnée de l'image.</param>
public sealed record ImageInspection(bool Accepted, DetectedImageFormat Format, long Width, long Height, int Frames, string? Reason);

/// <summary>
/// Lit les dimensions d'une image dans son en-tête, sans la décoder (ADR-005 §2, RS-M8). Protège l'encodeur
/// d'images de Jellyfin contre les « bombes » (PNG 30000 x 30000 de quelques Ko). Toute troncature est un refus.
/// </summary>
public static class ImageHeaderInspector
{
    /// <summary>Largeur et hauteur maximales (RS-M8).</summary>
    public const int MaxDimension = 4096;

    /// <summary>Nombre maximal de pixels : 16 x 1024 x 1024, soit exactement 4096 x 4096 (RS-M8).</summary>
    public const long MaxPixels = 16L * 1024 * 1024;

    /// <summary>Nombre maximal d'images d'un GIF ou d'un APNG (RS-M8).</summary>
    public const int MaxGifFrames = 100;

    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>
    /// Inspecte les octets d'une image.
    /// </summary>
    /// <param name="data">Contenu complet (ou début suffisant, sauf GIF qui doit être parcouru en entier).</param>
    /// <returns>Le résultat.</returns>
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
    /// Type MIME correspondant au format.
    /// </summary>
    /// <param name="format">Format.</param>
    /// <returns>Le type MIME, ou null si inconnu.</returns>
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
        // Signature (8) + longueur (4) + "IHDR" (4) + largeur (4) + hauteur (4), entiers 32 bits grand-boutiste.
        if (data.Length < 24 || !data.Slice(12, 4).SequenceEqual("IHDR"u8))
        {
            return Refuse(DetectedImageFormat.Png, "png header unreadable");
        }

        var dimensions = Check(DetectedImageFormat.Png, BinaryPrimitives.ReadUInt32BigEndian(data[16..]), BinaryPrimitives.ReadUInt32BigEndian(data[20..]), 1);
        if (!dimensions.Accepted)
        {
            return dimensions;
        }

        // APNG : le bloc acTL (nombre d'images) précède le premier IDAT. Chaque bloc : longueur (4) + type (4) + données + CRC (4).
        var pos = 33; // après le bloc IHDR (8 + 25)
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
                pos++; // octets de remplissage
            }

            if (pos >= data.Length)
            {
                break;
            }

            var marker = data[pos++];
            if (marker == 0x01 || (marker >= 0xD0 && marker <= 0xD8))
            {
                continue; // marqueurs sans longueur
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
                // Longueur (2) + précision (1) + hauteur (2) + largeur (2).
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
        // RIFF (4) + taille (4) + WEBP (4) + fourcc du premier bloc (4) + taille du bloc (4) + charge utile à 20.
        if (data.Length < 30)
        {
            return Refuse(DetectedImageFormat.WebP, "webp truncated");
        }

        var chunk = data.Slice(12, 4);
        if (chunk.SequenceEqual("VP8X"u8))
        {
            // Drapeaux (4), puis largeur - 1 et hauteur - 1 sur 24 bits petit-boutistes.
            // Bit 0x02 des drapeaux = animation : refusée (images multiples non bornées par les dimensions seules).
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
            // Étiquette de trame (3 octets), code de départ 9D 01 2A, puis largeur et hauteur sur 14 bits.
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
                case 0x3B: // fin de flux
                    return frames == 0
                        ? Refuse(DetectedImageFormat.Gif, "gif without image")
                        : new ImageInspection(true, DetectedImageFormat.Gif, screenWidth, screenHeight, frames, null);
                case 0x21: // extension : étiquette puis sous-blocs
                    pos++;
                    if (!SkipSubBlocks(data, ref pos))
                    {
                        return Refuse(DetectedImageFormat.Gif, "gif truncated");
                    }

                    break;
                case 0x2C: // descripteur d'image : x, y, largeur, hauteur, drapeaux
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

                    pos++; // taille minimale de code LZW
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
