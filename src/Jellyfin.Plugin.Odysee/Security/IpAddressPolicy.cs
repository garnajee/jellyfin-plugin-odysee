using System;
using System.Net;
using System.Net.Sockets;

namespace Jellyfin.Plugin.Odysee.Security;

/// <summary>
/// Politique d'adresses du récupérateur d'images (ADR-005 §2, RS-F3) : seules les adresses publiques sont acceptées.
/// IPv4 : liste de refus. IPv6 : liste blanche <c>2000::/3</c> moins des sous-plages. Fonction pure.
/// </summary>
public static class IpAddressPolicy
{
    // Plages IPv4 refusées (ADR-005 §2) : (adresse de base, longueur du préfixe).
    private static readonly (uint Base, int Bits)[] _deniedV4 =
    [
        (V4(0, 0, 0, 0), 8),
        (V4(10, 0, 0, 0), 8),
        (V4(100, 64, 0, 0), 10),
        (V4(127, 0, 0, 0), 8),
        (V4(169, 254, 0, 0), 16),
        (V4(172, 16, 0, 0), 12),
        (V4(192, 0, 0, 0), 24),
        (V4(192, 0, 2, 0), 24),
        (V4(192, 31, 196, 0), 24),
        (V4(192, 52, 193, 0), 24),
        (V4(192, 88, 99, 0), 24),
        (V4(192, 168, 0, 0), 16),
        (V4(192, 175, 48, 0), 24),
        (V4(198, 18, 0, 0), 15),
        (V4(198, 51, 100, 0), 24),
        (V4(203, 0, 113, 0), 24),
        (V4(224, 0, 0, 0), 4),
        (V4(240, 0, 0, 0), 4),
        (V4(255, 255, 255, 255), 32),
    ];

    // Sous-plages de 2000::/3 refusées : (octets de tête, longueur du préfixe).
    // 2001::/23 contient Teredo (2001::/32), 2001:2::/48, ORCHID (2001:10::/28, 2001:20::/28) et les blocs IETF.
    private static readonly (byte[] Prefix, int Bits)[] _deniedV6InGlobal =
    [
        ([0x20, 0x01, 0x00, 0x00], 23),
        ([0x20, 0x01, 0x0d, 0xb8], 32),
        ([0x20, 0x02], 16),
        ([0x3f, 0xff, 0x00, 0x00], 20),
    ];

    /// <summary>
    /// Indique si l'adresse est une destination publique autorisée.
    /// </summary>
    /// <param name="address">Adresse (IPv4 ou IPv6).</param>
    /// <returns>Vrai si l'adresse est autorisée.</returns>
    public static bool IsAllowed(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            return IsAllowedV4(address);
        }

        if (address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return false;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            return IsAllowedV4(address.MapToIPv4());
        }

        // Une adresse à portée (zone, ex. fe80::1%eth0) n'est jamais une destination publique.
        if (address.ScopeId != 0)
        {
            return false;
        }

        Span<byte> bytes = stackalloc byte[16];
        if (!address.TryWriteBytes(bytes, out var written) || written != 16)
        {
            return false;
        }

        // Liste blanche : 2000::/3. Tout le reste (::, ::1, ::/96 dont IPv4-compatible, fc00::/7, fe80::/10, ff00::/8,
        // 64:ff9b::/96 NAT64, 5f00::/16...) est refusé.
        if ((bytes[0] & 0xE0) != 0x20)
        {
            return false;
        }

        foreach (var (prefix, bits) in _deniedV6InGlobal)
        {
            if (Matches(bytes, prefix, bits))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsAllowedV4(IPAddress address)
    {
        Span<byte> b = stackalloc byte[4];
        if (!address.TryWriteBytes(b, out var written) || written != 4)
        {
            return false;
        }

        var value = V4(b[0], b[1], b[2], b[3]);
        foreach (var (baseAddress, bits) in _deniedV4)
        {
            var mask = uint.MaxValue << (32 - bits);
            if ((value & mask) == (baseAddress & mask))
            {
                return false;
            }
        }

        return true;
    }

    private static bool Matches(ReadOnlySpan<byte> address, byte[] prefix, int bits)
    {
        var fullBytes = bits / 8;
        for (var i = 0; i < fullBytes; i++)
        {
            if (address[i] != prefix[i])
            {
                return false;
            }
        }

        var rest = bits % 8;
        if (rest == 0)
        {
            return true;
        }

        var mask = (byte)(0xFF << (8 - rest));
        return (address[fullBytes] & mask) == (prefix[fullBytes] & mask);
    }

    private static uint V4(byte a, byte b, byte c, byte d)
        => ((uint)a << 24) | ((uint)b << 16) | ((uint)c << 8) | d;
}
