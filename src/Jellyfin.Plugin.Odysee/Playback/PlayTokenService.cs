// PROTOTYPE phase 0 : supprimé au lot L7 (ADR-001 §7, ADR-003 §3).
// Jetons HMAC-SHA256 pour le point de redirection anonyme /Odysee/Stream/{claimId}.
// - Jeton client : lié à (claim, utilisateur, expiration). Inséré dans Path UNIQUEMENT dans la réponse PlaybackInfo
//   (jamais stocké en base), pour la balise <video> du web qui n'envoie aucun en-tête d'authentification.
// - Jeton relais : lié au claim seul, sans expiration, stocké dans Path en base (donc visible via Fields=MediaSources) :
//   il n'est accepté QUE depuis la boucle locale (relais static=true du serveur lui-même).
using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Plugin.Odysee.Security;
using Microsoft.AspNetCore.WebUtilities;

namespace Jellyfin.Plugin.Odysee.Playback;

/// <summary>Émission et vérification des jetons de lecture.</summary>
public sealed class PlayTokenService
{
    /// <summary>Nom de la clé HMAC dans le magasin (hors configuration, audit F6).</summary>
    public const string KeyName = "playtoken";

    /// <summary>Durée de validité d'un jeton client (constante : ce n'est plus un réglage).</summary>
    public static readonly TimeSpan UserTokenLifetime = TimeSpan.FromHours(8);

    private readonly IPluginKeyStore _keyStore;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new instance of the <see cref="PlayTokenService"/> class.
    /// </summary>
    /// <param name="keyStore">Magasin de clés (clé « playtoken », régénérée si illisible : les jetons sont éphémères).</param>
    /// <param name="timeProvider">Horloge (null = système).</param>
    public PlayTokenService(IPluginKeyStore keyStore, TimeProvider? timeProvider = null)
    {
        _keyStore = keyStore ?? throw new ArgumentNullException(nameof(keyStore));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Crée un jeton client.</summary>
    /// <param name="claimId">Claim.</param>
    /// <param name="userId">Utilisateur Jellyfin.</param>
    /// <returns>(expiration Unix, signature).</returns>
    public (long Expires, string Signature) CreateUserToken(string claimId, Guid userId)
    {
        var exp = (_timeProvider.GetUtcNow() + UserTokenLifetime).ToUnixTimeSeconds();
        return (exp, Sign(UserPayload(claimId, userId, exp)));
    }

    /// <summary>Vérifie un jeton client (signature à temps constant puis expiration).</summary>
    /// <param name="claimId">Claim.</param>
    /// <param name="userId">Utilisateur.</param>
    /// <param name="expires">Expiration Unix.</param>
    /// <param name="signature">Signature base64url.</param>
    /// <returns>Vrai si valide et non expiré.</returns>
    public bool ValidateUserToken(string claimId, Guid userId, long expires, string? signature)
    {
        if (string.IsNullOrEmpty(signature) || !FixedEquals(Sign(UserPayload(claimId, userId, expires)), signature))
        {
            return false;
        }

        return _timeProvider.GetUtcNow().ToUnixTimeSeconds() < expires;
    }

    /// <summary>Crée le jeton relais d'un claim.</summary>
    /// <param name="claimId">Claim.</param>
    /// <returns>Signature base64url.</returns>
    public string CreateRelayToken(string claimId) => Sign("relay\n" + claimId);

    /// <summary>Vérifie un jeton relais.</summary>
    /// <param name="claimId">Claim.</param>
    /// <param name="signature">Signature.</param>
    /// <returns>Vrai si valide.</returns>
    public bool ValidateRelayToken(string claimId, string? signature)
        => !string.IsNullOrEmpty(signature) && FixedEquals(CreateRelayToken(claimId), signature);

    private static string UserPayload(string claimId, Guid userId, long exp)
        => "user\n" + claimId + "\n" + userId.ToString("N", CultureInfo.InvariantCulture) + "\n" + exp.ToString(CultureInfo.InvariantCulture);

    private static bool FixedEquals(string expected, string actual)
        => CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(actual));

    private string Sign(string payload)
    {
        // Pas de repli sur une clé éphémère (audit F6) : sans clé, aucun jeton.
        var key = _keyStore.GetOrCreateKey(KeyName, CorruptKeyPolicy.Regenerate).Key
            ?? throw new InvalidOperationException("Clé des jetons de lecture indisponible.");
        return WebEncoders.Base64UrlEncode(HMACSHA256.HashData(key.Span, Encoding.UTF8.GetBytes(payload)));
    }
}
