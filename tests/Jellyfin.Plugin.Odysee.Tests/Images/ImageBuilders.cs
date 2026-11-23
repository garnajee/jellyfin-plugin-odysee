using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace Jellyfin.Plugin.Odysee.Tests.Images;

/// <summary>Fabrique d'en-têtes d'images minimaux (non décodables, suffisants pour l'inspection d'en-tête).</summary>
internal static class ImageBuilders
{
    public static byte[] Png(uint width, uint height)
    {
        var data = new byte[33];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(data, 0);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(8), 13);
        "IHDR"u8.CopyTo(data.AsSpan(12));
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(16), width);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(20), height);
        data[24] = 8;
        return data;
    }

    public static byte[] Jpeg(ushort width, ushort height, bool withApp0 = true, byte sof = 0xC0)
    {
        var bytes = new List<byte> { 0xFF, 0xD8 };
        if (withApp0)
        {
            bytes.AddRange([0xFF, 0xE0, 0x00, 0x10, (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0, 1, 1, 0, 0, 1, 0, 1, 0, 0]);
        }

        bytes.AddRange([0xFF, 0xFF, 0xFF, sof, 0x00, 0x0B, 0x08, (byte)(height >> 8), (byte)height, (byte)(width >> 8), (byte)width, 0x01, 0x01, 0x11, 0x00]);
        bytes.AddRange([0xFF, 0xD9]);
        return [.. bytes];
    }

    public static byte[] WebPLossy(int width, int height)
    {
        var data = new byte[40];
        "RIFF"u8.CopyTo(data);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), 32);
        "WEBPVP8 "u8.CopyTo(data.AsSpan(8));
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(16), 20);
        data[23] = 0x9D;
        data[24] = 0x01;
        data[25] = 0x2A;
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(26), (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(28), (ushort)height);
        return data;
    }

    public static byte[] WebPLossless(int width, int height)
    {
        var data = new byte[40];
        "RIFF"u8.CopyTo(data);
        "WEBPVP8L"u8.CopyTo(data.AsSpan(8));
        data[20] = 0x2F;
        var bits = (uint)(width - 1) | ((uint)(height - 1) << 14);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(21), bits);
        return data;
    }

    public static byte[] WebPExtended(int width, int height)
    {
        var data = new byte[40];
        "RIFF"u8.CopyTo(data);
        "WEBPVP8X"u8.CopyTo(data.AsSpan(8));
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(16), 10);
        var w = width - 1;
        var h = height - 1;
        data[24] = (byte)w;
        data[25] = (byte)(w >> 8);
        data[26] = (byte)(w >> 16);
        data[27] = (byte)h;
        data[28] = (byte)(h >> 8);
        data[29] = (byte)(h >> 16);
        return data;
    }

    /// <summary>GIF : écran logique, puis une image par entrée de <paramref name="frames"/>.</summary>
    public static byte[] Gif(ushort screenWidth, ushort screenHeight, IReadOnlyList<(ushort W, ushort H)> frames, bool terminate = true)
    {
        var bytes = new List<byte>("GIF89a"u8.ToArray());
        bytes.AddRange([(byte)screenWidth, (byte)(screenWidth >> 8), (byte)screenHeight, (byte)(screenHeight >> 8), 0x00, 0, 0]);
        foreach (var (w, h) in frames)
        {
            // Extension de contrôle graphique : 21 F9 04 <4 octets> 00.
            bytes.AddRange([0x21, 0xF9, 0x04, 0, 0, 0, 0, 0x00]);
            // Descripteur d'image : 2C x y largeur hauteur drapeaux, taille LZW, un sous-bloc de 2 octets, terminateur.
            bytes.AddRange([0x2C, 0, 0, 0, 0, (byte)w, (byte)(w >> 8), (byte)h, (byte)(h >> 8), 0x00, 0x02, 0x02, 0x44, 0x01, 0x00]);
        }

        if (terminate)
        {
            bytes.Add(0x3B);
        }

        return [.. bytes];
    }
}
