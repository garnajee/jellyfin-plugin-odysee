// PROTOTYPE phase 0
using System;
using System.Security.Cryptography;

namespace Jellyfin.Plugin.Odysee.Configuration;

/// <summary>
/// Accès aux réglages, abstrait pour les tests.
/// </summary>
public interface IOdyseeSettings
{
    /// <summary>Gets le codec vidéo supposé (null si inconnu).</summary>
    string? AssumedVideoCodec { get; }

    /// <summary>Gets le codec audio supposé (null si inconnu).</summary>
    string? AssumedAudioCodec { get; }

    /// <summary>Gets la clé HMAC des jetons de lecture.</summary>
    ReadOnlySpan<byte> TokenKey { get; }

    /// <summary>Gets la durée de validité d'un jeton client.</summary>
    TimeSpan PlayTokenLifetime { get; }

    /// <summary>Gets la révision des sources.</summary>
    int MediaSourceRevision { get; }
}

/// <summary>
/// Réglages lus dans la configuration du plugin.
/// </summary>
public sealed class PluginOdyseeSettings : IOdyseeSettings
{
    // Repli si le plugin n'est pas encore instancié : clé éphémère (les jetons ne survivent pas au redémarrage).
    private readonly byte[] _fallbackKey = RandomNumberGenerator.GetBytes(32);

    /// <inheritdoc />
    public string? AssumedVideoCodec => Normalize(Plugin.Instance?.Configuration.AssumedVideoCodec);

    /// <inheritdoc />
    public string? AssumedAudioCodec => Normalize(Plugin.Instance?.Configuration.AssumedAudioCodec);

    /// <inheritdoc />
    public ReadOnlySpan<byte> TokenKey
    {
        get
        {
            var secret = Plugin.Instance?.Configuration.PlayTokenSecret;
            if (!string.IsNullOrEmpty(secret))
            {
                try
                {
                    return Convert.FromBase64String(secret);
                }
                catch (FormatException)
                {
                    // Secret corrompu : clé éphémère.
                }
            }

            return _fallbackKey;
        }
    }

    /// <inheritdoc />
    public TimeSpan PlayTokenLifetime => TimeSpan.FromHours(Math.Clamp(Plugin.Instance?.Configuration.PlayTokenLifetimeHours ?? 8, 1, 48));

    /// <inheritdoc />
    public int MediaSourceRevision => Plugin.Instance?.Configuration.MediaSourceRevision ?? 0;

    private static string? Normalize(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim().ToLowerInvariant();
}
