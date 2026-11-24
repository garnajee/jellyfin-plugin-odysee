namespace Jellyfin.Plugin.Odysee;

/// <summary>
/// Constantes partagées du plugin.
/// </summary>
public static class OdyseeConstants
{
    /// <summary>
    /// Identifiant fixe du plugin (identique à build.yaml et meta.json).
    /// </summary>
    public const string PluginGuid = "06d7b1df-69e7-40e5-af4c-ee7cc61b99a2";

    /// <summary>
    /// Nom du canal. NE JAMAIS LE CHANGER : il entre dans le calcul de l'Id de tous les éléments
    /// (<c>ChannelManager.GetIdToHash</c>, jellyfin v12.4).
    /// </summary>
    public const string ChannelName = Domain.ItemIdentity.ChannelName;

    /// <summary>
    /// Clé <c>ProviderIds</c> du claim_id d'une CHAÎNE (dossier créateur, v0.2.0 étape B). Distincte de la clé des
    /// vidéos (<see cref="ChannelName"/>) : aucun composant qui lit une vidéo ne peut prendre un dossier de chaîne pour
    /// un claim lisible.
    /// </summary>
    public const string ChannelProviderKey = "OdyseeChannel";

    /// <summary>
    /// User-Agent identifiable envoyé à Odysee.
    /// </summary>
    /// <remarks>Version tirée de l'assembly ; n'usurpe jamais Origin, Referer, LBRY/ ni Roku/ (api-inventory §4.4).</remarks>
    public static readonly string UserAgent = "Jellyfin-Plugin-Odysee/"
        + (typeof(OdyseeConstants).Assembly.GetName().Version?.ToString(3) ?? "0.0.0")
        + " (+https://github.com/garnajee/jellyfin-plugin-odysee)";

    /// <summary>
    /// Client HTTP nommé des API Odysee (proxy SDK, lighthouse) : ne suit AUCUNE redirection (ADR-001 §4).
    /// </summary>
    public const string HttpClientName = "odysee-api";

    /// <summary>
    /// Client HTTP nommé qui ne suit PAS les redirections (lecture du <c>Location</c> de la pièce jointe RSS).
    /// </summary>
    public const string HttpClientNoRedirectName = "odysee-rss";

    /// <summary>
    /// Nombre maximal de requêtes Odysee simultanées.
    /// </summary>
    public const int MaxConcurrentRequests = 2;

    /// <summary>
    /// Délai maximal d'une requête Odysee.
    /// </summary>
    public static readonly System.TimeSpan RequestTimeout = System.TimeSpan.FromSeconds(15);

    /// <summary>
    /// Durée du cache mémoire des réponses Odysee.
    /// </summary>
    public static readonly System.TimeSpan ResponseCacheDuration = System.TimeSpan.FromMinutes(5);

    /// <summary>
    /// Durée maximale du cache d'une URL signée.
    /// </summary>
    public static readonly System.TimeSpan SignedUrlMaxCacheDuration = System.TimeSpan.FromMinutes(5);

    /// <summary>
    /// Taille maximale d'un corps de réponse Odysee (8 Mio).
    /// </summary>
    public const int MaxResponseBytes = 8 * 1024 * 1024;

    /// <summary>
    /// Nombre d'éléments par dossier du canal.
    /// </summary>
    public const int FolderItemCount = 20;

    /// <summary>
    /// Type de claim portant l'Id de l'utilisateur dans le principal de la requête (<c>InternalClaimTypes.UserId</c>).
    /// </summary>
    public const string UserIdClaimType = "Jellyfin-UserId";
}
