using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Jellyfin.Plugin.Odysee.Playback;

/// <summary>
/// Marqueur de relais (ADR-003 §3b, RS-F4) : User-Agent
/// <c>Jellyfin-Plugin-Odysee/&lt;version&gt; (+https://github.com/garnajee/jellyfin-plugin-odysee) relay/&lt;m&gt;</c> avec
/// <c>m = base64url(HMAC-SHA256(cléDeDémarrage, "odysee:relay:" + claimId + ":" + h))[0..22]</c>, <c>h</c> = numéro
/// d'heure UTC. Clé de 32 octets tirée à chaque démarrage, en mémoire seulement. Heures acceptées : courante et
/// précédente (la source dynamique reste 5 min en cache chez l'hôte).
/// </summary>
/// <remarks>
/// Le marqueur est transmis par le relais jusqu'au CDN d'Odysee après la 302 (L0.4) : il est conçu pour que cette
/// fuite soit sans conséquence (propre à un claim, ≤ 2 h, clé de démarrage, inutile sans ticket).
/// </remarks>
public sealed class RelayMarker : IDisposable
{
    /// <summary>Préfixe ajouté au User-Agent du plugin.</summary>
    public const string Separator = " relay/";

    private const int MarkerLength = 22;

    private readonly HMACSHA256 _hmac;
    private readonly object _lock = new();
    private readonly TimeProvider _time;

    /// <summary>
    /// Initializes a new instance of the <see cref="RelayMarker"/> class.
    /// </summary>
    /// <param name="time">Horloge (null = système).</param>
    /// <param name="key">Clé (tests uniquement ; null = 32 octets aléatoires).</param>
    public RelayMarker(TimeProvider? time = null, byte[]? key = null)
    {
        _time = time ?? TimeProvider.System;
        _hmac = new HMACSHA256(key ?? RandomNumberGenerator.GetBytes(32));
    }

    /// <summary>Gets le préfixe commun de tous les marqueurs (sert à reconnaître une source Odysee).</summary>
    public static string Prefix => OdyseeConstants.UserAgent + Separator;

    /// <summary>
    /// User-Agent de relais de l'heure courante pour ce claim.
    /// </summary>
    /// <param name="claimId">Claim.</param>
    /// <returns>La valeur du User-Agent.</returns>
    public string BuildUserAgent(string claimId) => Prefix + Compute(claimId, HourOf(_time.GetUtcNow()));

    /// <summary>
    /// Vérifie, en temps constant, un User-Agent reçu (heure courante ou précédente).
    /// </summary>
    /// <param name="claimId">Claim de la route.</param>
    /// <param name="userAgent">User-Agent reçu.</param>
    /// <returns>Vrai si le marqueur est valide.</returns>
    public bool IsValid(string claimId, string? userAgent)
    {
        if (string.IsNullOrEmpty(userAgent) || !userAgent.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var received = Encoding.ASCII.GetBytes(userAgent[Prefix.Length..]);
        var hour = HourOf(_time.GetUtcNow());
        var current = Encoding.ASCII.GetBytes(Compute(claimId, hour));
        var previous = Encoding.ASCII.GetBytes(Compute(claimId, hour - 1));
        var okCurrent = CryptographicOperations.FixedTimeEquals(received, current);
        var okPrevious = CryptographicOperations.FixedTimeEquals(received, previous);
        return okCurrent | okPrevious;
    }

    /// <inheritdoc />
    public void Dispose() => _hmac.Dispose();

    private static long HourOf(DateTimeOffset now) => now.ToUnixTimeSeconds() / 3600;

    private string Compute(string claimId, long hour)
    {
        var input = Encoding.UTF8.GetBytes("odysee:relay:" + claimId + ":" + hour.ToString(CultureInfo.InvariantCulture));
        byte[] mac;
        lock (_lock)
        {
            mac = _hmac.ComputeHash(input);
        }

        return Convert.ToBase64String(mac).TrimEnd('=').Replace('+', '-').Replace('/', '_')[..MarkerLength];
    }
}
