using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Jellyfin.Plugin.Odysee.Playback;

/// <summary>
/// Relay marker (ADR-003 §3b, RS-F4): User-Agent
/// <c>Jellyfin-Plugin-Odysee/&lt;version&gt; (+https://github.com/garnajee/jellyfin-plugin-odysee) relay/&lt;m&gt;</c> with
/// <c>m = base64url(HMAC-SHA256(startupKey, "odysee:relay:" + claimId + ":" + h))[0..22]</c>, <c>h</c> = UTC
/// hour number. 32-byte key drawn at each startup, in memory only. Accepted hours: current and
/// previous (the dynamic source stays cached 5 min on the host).
/// </summary>
/// <remarks>
/// The marker is forwarded by the relay to Odysee's CDN after the 302 (L0.4): it is designed so that this
/// leak is harmless (specific to one claim, up to 2 h, startup key, useless without a ticket).
/// </remarks>
public sealed class RelayMarker : IDisposable
{
    /// <summary>Prefix added to the plugin's User-Agent.</summary>
    public const string Separator = " relay/";

    private const int MarkerLength = 22;

    private readonly HMACSHA256 _hmac;
    private readonly object _lock = new();
    private readonly TimeProvider _time;

    /// <summary>
    /// Initializes a new instance of the <see cref="RelayMarker"/> class.
    /// </summary>
    /// <param name="time">Clock (null = system).</param>
    /// <param name="key">Key (tests only; null = 32 random bytes).</param>
    public RelayMarker(TimeProvider? time = null, byte[]? key = null)
    {
        _time = time ?? TimeProvider.System;
        _hmac = new HMACSHA256(key ?? RandomNumberGenerator.GetBytes(32));
    }

    /// <summary>Gets the common prefix of all markers (used to recognise an Odysee source).</summary>
    public static string Prefix => OdyseeConstants.UserAgent + Separator;

    /// <summary>
    /// Relay User-Agent for the current hour for this claim.
    /// </summary>
    /// <param name="claimId">Claim.</param>
    /// <returns>The User-Agent value.</returns>
    public string BuildUserAgent(string claimId) => Prefix + Compute(claimId, HourOf(_time.GetUtcNow()));

    /// <summary>
    /// Verifies, in constant time, a received User-Agent (current or previous hour).
    /// </summary>
    /// <param name="claimId">Route claim.</param>
    /// <param name="userAgent">Received User-Agent.</param>
    /// <returns>True if the marker is valid.</returns>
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
