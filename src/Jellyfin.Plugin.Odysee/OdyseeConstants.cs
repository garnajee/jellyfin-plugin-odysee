namespace Jellyfin.Plugin.Odysee;

/// <summary>
/// Constants shared by the plugin.
/// </summary>
public static class OdyseeConstants
{
    /// <summary>
    /// Fixed plugin identifier (same as build.yaml and meta.json).
    /// </summary>
    public const string PluginGuid = "06d7b1df-69e7-40e5-af4c-ee7cc61b99a2";

    /// <summary>
    /// Channel name. NEVER CHANGE IT: it goes into the computation of the Id of all items
    /// (<c>ChannelManager.GetIdToHash</c>, jellyfin v12.4).
    /// </summary>
    public const string ChannelName = Domain.ItemIdentity.ChannelName;

    /// <summary>
    /// <c>ProviderIds</c> key of the claim_id of a CHANNEL (creator folder, v0.2.0 step B). Distinct from the videos'
    /// key (<see cref="ChannelName"/>): no component that reads a video can mistake a channel folder for
    /// a playable claim.
    /// </summary>
    public const string ChannelProviderKey = "OdyseeChannel";

    /// <summary>
    /// Identifiable User-Agent sent to Odysee.
    /// </summary>
    /// <remarks>Version taken from the assembly; never spoofs Origin, Referer, LBRY/ or Roku/ (api-inventory §4.4).</remarks>
    public static readonly string UserAgent = "Jellyfin-Plugin-Odysee/"
        + (typeof(OdyseeConstants).Assembly.GetName().Version?.ToString(3) ?? "0.0.0")
        + " (+https://github.com/garnajee/jellyfin-plugin-odysee)";

    /// <summary>
    /// Named HTTP client of the Odysee APIs (SDK proxy, lighthouse): follows NO redirect (ADR-001 §4).
    /// </summary>
    public const string HttpClientName = "odysee-api";

    /// <summary>
    /// Named HTTP client that does NOT follow redirects (reads the <c>Location</c> of the RSS attachment).
    /// </summary>
    public const string HttpClientNoRedirectName = "odysee-rss";

    /// <summary>
    /// Maximum number of simultaneous Odysee requests.
    /// </summary>
    public const int MaxConcurrentRequests = 2;

    /// <summary>
    /// Maximum duration of an Odysee request.
    /// </summary>
    public static readonly System.TimeSpan RequestTimeout = System.TimeSpan.FromSeconds(15);

    /// <summary>
    /// Duration of the memory cache of Odysee responses.
    /// </summary>
    public static readonly System.TimeSpan ResponseCacheDuration = System.TimeSpan.FromMinutes(5);

    /// <summary>
    /// Maximum cache duration of a signed URL.
    /// </summary>
    public static readonly System.TimeSpan SignedUrlMaxCacheDuration = System.TimeSpan.FromMinutes(5);

    /// <summary>
    /// Maximum size of an Odysee response body (8 MiB).
    /// </summary>
    public const int MaxResponseBytes = 8 * 1024 * 1024;

    /// <summary>
    /// Number of items per channel folder.
    /// </summary>
    public const int FolderItemCount = 20;

    /// <summary>
    /// Claim type carrying the user Id in the request principal (<c>InternalClaimTypes.UserId</c>).
    /// </summary>
    public const string UserIdClaimType = "Jellyfin-UserId";
}
