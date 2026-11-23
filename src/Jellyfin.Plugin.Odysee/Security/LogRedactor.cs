using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Odysee.Security;

/// <summary>
/// Rédaction unique de tout ce qui peut entrer dans un journal, un message d'exception ou la liste des dernières
/// erreurs (ADR-001 §6, ADR-006 §3, audit F4 et F5).
/// </summary>
/// <remarks>
/// Ne sont jamais conservés : la requête des URL (signatures <c>rss_sig</c>, <c>hash77</c>, jetons), le segment de
/// hachage CDN de <c>secure.odycdn.com/&lt;hash&gt;/…</c>, les informations d'utilisateur d'une URL
/// (<c>https://u:p@hôte</c>), les paramètres <c>auth_token</c>, <c>access_token</c>, <c>refresh_token</c>,
/// <c>device_code</c>, <c>user_code</c>, <c>rss_sig</c>, <c>hash77</c>, les jetons porteurs (<c>Bearer …</c>),
/// l'en-tête <c>Authorization</c> et les adresses e-mail.
/// </remarks>
public static partial class LogRedactor
{
    /// <summary>Marque de remplacement.</summary>
    public const string Mask = "***";

    /// <summary>Hôtes dont le premier segment de chemin est une signature (audit F4).</summary>
    private static readonly string[] _hashPathHosts = ["secure.odycdn.com"];

    /// <summary>
    /// Réduit une URL à <c>schéma://hôte[:port]/chemin?***</c>, sans informations d'utilisateur ni fragment.
    /// </summary>
    /// <param name="url">URL.</param>
    /// <returns>Forme journalisable.</returns>
    public static string RedactUrl(Uri? url)
    {
        if (url is null)
        {
            return "(null)";
        }

        if (!url.IsAbsoluteUri)
        {
            return "(relative)";
        }

        var builder = new StringBuilder();
        builder.Append(url.Scheme).Append("://").Append(url.IdnHost);
        if (!url.IsDefaultPort)
        {
            builder.Append(':').Append(url.Port.ToString(CultureInfo.InvariantCulture));
        }

        var path = url.AbsolutePath;
        if (Array.Exists(_hashPathHosts, h => string.Equals(h, url.Host, StringComparison.OrdinalIgnoreCase)))
        {
            path = HashSegmentRegex().Replace(path, "/" + Mask);
        }

        builder.Append(path);
        if (!string.IsNullOrEmpty(url.Query))
        {
            builder.Append('?').Append(Mask);
        }

        return builder.ToString();
    }

    /// <summary>
    /// Nettoie un texte libre (message d'erreur Odysee, message d'exception) : URL réduites, paramètres sensibles,
    /// jetons porteurs, en-têtes d'autorisation et adresses e-mail masqués.
    /// </summary>
    /// <param name="text">Texte.</param>
    /// <returns>Texte nettoyé (vide si null).</returns>
    public static string RedactText(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var result = UrlRegex().Replace(text, m => Uri.TryCreate(m.Value, UriKind.Absolute, out var uri) ? RedactUrl(uri) : Mask);
        result = SensitiveParameterRegex().Replace(result, m => m.Groups["name"].Value + m.Groups["sep"].Value + Mask);
        result = AuthorizationRegex().Replace(result, m => m.Groups["name"].Value + m.Groups["sep"].Value + Mask);
        result = BearerRegex().Replace(result, "Bearer " + Mask);
        result = EmailRegex().Replace(result, Mask + "@" + Mask);
        return result;
    }

    /// <summary>
    /// Empreinte journalisable d'un terme de recherche : 8 premiers caractères hexadécimaux d'un HMAC (ADR-001 §6).
    /// </summary>
    /// <param name="term">Terme.</param>
    /// <param name="key">Clé (au moins 32 octets).</param>
    /// <returns>L'empreinte.</returns>
    public static string Fingerprint(string term, ReadOnlySpan<byte> key)
    {
        ArgumentNullException.ThrowIfNull(term);
        if (key.Length < 32)
        {
            throw new ArgumentException("Clé trop courte.", nameof(key));
        }

        return Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(term)))[..8];
    }

    [GeneratedRegex(@"^/[^/]+", RegexOptions.CultureInvariant)]
    private static partial Regex HashSegmentRegex();

    [GeneratedRegex(@"\b[a-zA-Z][a-zA-Z0-9+.\-]*://[^\s""'<>]+", RegexOptions.CultureInvariant)]
    private static partial Regex UrlRegex();

    [GeneratedRegex(
        @"(?<name>\b(?:rss_sig|rss_exp|hash77|auth_token|access_token|refresh_token|id_token|device_code|user_code|client_secret|password|api_key|apikey|token)\b)(?<sep>""?\s*[=:]\s*""?)[^\s&""',;}]+",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex SensitiveParameterRegex();

    [GeneratedRegex(@"(?<name>\b(?:Authorization|X-Emby-Token|X-MediaBrowser-Token|X-Emby-Authorization|Cookie|Set-Cookie)\b)(?<sep>\s*[:=]\s*)[^\r\n]+", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex AuthorizationRegex();

    [GeneratedRegex(@"\bBearer\s+[A-Za-z0-9\-._~+/]+=*", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex BearerRegex();

    [GeneratedRegex(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}", RegexOptions.CultureInvariant)]
    private static partial Regex EmailRegex();
}
