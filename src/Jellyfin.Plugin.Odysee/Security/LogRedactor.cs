using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Odysee.Security;

/// <summary>
/// Single redaction point for everything that may enter a log, an exception message or the list of the last
/// errors (ADR-001 §6, ADR-006 §3, audit F4 and F5).
/// </summary>
/// <remarks>
/// Never kept: the query of URLs (<c>rss_sig</c> signatures, <c>hash77</c>, tokens), the CDN hash segment of
/// <c>secure.odycdn.com/&lt;hash&gt;/...</c>, the user information of a URL
/// (<c>https://u:p@host</c>), the <c>auth_token</c>, <c>access_token</c>, <c>refresh_token</c>,
/// <c>device_code</c>, <c>user_code</c>, <c>rss_sig</c>, <c>hash77</c> parameters, bearer tokens (<c>Bearer ...</c>),
/// the <c>Authorization</c> header and e-mail addresses.
/// </remarks>
public static partial class LogRedactor
{
    /// <summary>Replacement mark.</summary>
    public const string Mask = "***";

    /// <summary>Hosts whose first path segment is a signature (audit F4).</summary>
    private static readonly string[] _hashPathHosts = ["secure.odycdn.com"];

    /// <summary>
    /// Reduces a URL to <c>scheme://host[:port]/path?***</c>, without user information or fragment.
    /// </summary>
    /// <param name="url">URL.</param>
    /// <returns>Loggable form.</returns>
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
    /// Cleans a free text (Odysee error message, exception message): URLs reduced, sensitive parameters,
    /// bearer tokens, authorization headers and e-mail addresses masked.
    /// </summary>
    /// <param name="text">Text.</param>
    /// <returns>Cleaned text (empty if null).</returns>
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
    /// Loggable fingerprint of a search term: first 8 hexadecimal characters of an HMAC (ADR-001 §6).
    /// </summary>
    /// <param name="term">Term.</param>
    /// <param name="key">Key (at least 32 bytes).</param>
    /// <returns>The fingerprint.</returns>
    public static string Fingerprint(string term, ReadOnlySpan<byte> key)
    {
        ArgumentNullException.ThrowIfNull(term);
        if (key.Length < 32)
        {
            throw new ArgumentException("Key too short.", nameof(key));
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
