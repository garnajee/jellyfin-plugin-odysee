using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Jellyfin.Plugin.Odysee.Domain;

/// <summary>
/// Identité des éléments Odysee dans Jellyfin (ADR-002 §1). La formule est figée par un test : toute modification du
/// nom du canal, du type .NET ou du suffixe change l'Id de tous les éléments, donc perd la reprise de lecture.
/// </summary>
/// <remarks>
/// Formule de Jellyfin v12.4 (<c>jellyfin/jellyfin@83d0d0e</c>) :
/// <list type="bullet">
/// <item>Id d'un élément de canal = <c>GetNewItemId(externalId + channelName + "16", typeof(T))</c>
/// (<c>src/Jellyfin.LiveTv/Channels/ChannelManager.cs</c> L941-951) ;</item>
/// <item>Id du canal = <c>GetNewItemId("Channel " + Name, typeof(Channel))</c> (même fichier, L604-609) ;</item>
/// <item><c>GetNewItemId</c> = MD5 de l'UTF-16LE de <c>type.FullName + clé</c>, la clé étant mise en minuscules si
/// <c>EnableCaseSensitiveItemIds</c> est faux (<c>LibraryManager.cs</c> L797-816, <c>BaseExtensions.GetMD5</c>
/// L30-35 ; valeur par défaut vraie, <c>ServerConfiguration.cs</c> L89).</item>
/// </list>
/// Les noms de types sont recopiés en chaînes : la couche Domain ne référence pas <c>MediaBrowser.Controller</c>.
/// Un test vérifie qu'ils restent égaux à <c>typeof(Video).FullName</c> et <c>typeof(Channel).FullName</c>.
/// <para>
/// <b>Id non calculable sans secret</b> (décision de l'orchestrateur après la revue de sécurité, constat M3 : sans
/// cela, <c>/Items/{id}/Images/Primary</c>, anonyme, sert d'oracle de présence d'un claim donné) :
/// <c>ChannelItemInfo.Id</c> (donc <c>ExternalId</c>) = 32 premiers caractères hexadécimaux minuscules de
/// <c>HMAC-SHA256(cléIdentité, "odysee:item:" + claim_id)</c>. La clé, persistée sous
/// <c>DataPath/odysee/keys/identity.key</c>, ne doit jamais être régénérée : la changer change tous les Id.
/// Le <c>claim_id</c>, public, reste dans <c>ProviderIds["Odysee"]</c>.
/// </para>
/// </remarks>
public static class ItemIdentity
{
    /// <summary>Nom du canal. NE JAMAIS LE CHANGER : il entre dans l'Id du canal et de tous les éléments.</summary>
    public const string ChannelName = "Odysee";

    /// <summary>Suffixe ajouté par <c>ChannelManager.GetIdToHash</c> (v12.4 L941-946).</summary>
    public const string ChannelIdSuffix = "16";

    /// <summary>Type des vidéos du canal (<c>ContentType = Clip</c>, ChannelManager.cs L1004-1012).</summary>
    public const string VideoTypeFullName = "MediaBrowser.Controller.Entities.Video";

    /// <summary>Type des dossiers du canal (<c>ChannelFolderType.Container</c>, ChannelManager.cs L995).</summary>
    public const string FolderTypeFullName = "MediaBrowser.Controller.Entities.Folder";

    /// <summary>Type de l'élément canal.</summary>
    public const string ChannelTypeFullName = "MediaBrowser.Controller.Channels.Channel";

    /// <summary>Domaine de séparation HMAC des Id d'éléments vidéo.</summary>
    public const string ItemHmacDomain = "odysee:item:";

    /// <summary>Domaine de séparation HMAC des Id de dossiers calculés (recherche, listes par utilisateur).</summary>
    public const string FolderHmacDomain = "odysee:folder:";

    /// <summary>Message HMAC de la valeur de contrôle.</summary>
    public const string CheckMessage = "odysee:check";

    /// <summary>Longueur de la valeur de contrôle (caractères hexadécimaux).</summary>
    public const int CheckValueLength = 16;

    /// <summary>Longueur fixe d'un Id externe calculé (caractères hexadécimaux minuscules, 128 bits).</summary>
    public const int ExternalIdLength = 32;

    /// <summary>Taille minimale de la clé d'identité, en octets.</summary>
    public const int MinimumKeySize = 32;

    /// <summary>Clé <c>ProviderIds</c> portant le <c>claim_id</c>.</summary>
    public const string ProviderKey = "Odysee";

    /// <summary>Id du dossier « Tendances ».</summary>
    public const string TrendingFolderId = "trending";

    /// <summary>Id du dossier « Récents ».</summary>
    public const string RecentFolderId = "recent";

    /// <summary>Préfixe des dossiers de conservation (<c>retention:&lt;génération&gt;</c>, ADR-002 §3 bis).</summary>
    public const string RetentionFolderPrefix = "retention:";

    /// <summary>Préfixe des dossiers de recherche (<c>search:&lt;empreinte&gt;:&lt;aléa&gt;</c>, ADR-002 §7).</summary>
    public const string SearchFolderPrefix = "search:";

    /// <summary>Préfixe des dossiers par utilisateur (<c>u:&lt;empreinte&gt;:&lt;liste&gt;:&lt;génération&gt;</c>, ADR-002 §4).</summary>
    public const string UserFolderPrefix = "u:";

    /// <summary>
    /// URL publique odysee.com d'un claim : <c>https://odysee.com/{name}:{claimId}</c> (forme des liens du flux RSS,
    /// api-inventory §3).
    /// </summary>
    /// <param name="name">Nom du claim.</param>
    /// <param name="claimId">Identifiant du claim.</param>
    /// <returns>L'URL.</returns>
    public static string BuildWebUrl(string name, string claimId)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentException.ThrowIfNullOrEmpty(claimId);
        return "https://odysee.com/" + Uri.EscapeDataString(name) + ":" + claimId;
    }

    /// <summary>
    /// Calcule l'Id externe (<c>ChannelItemInfo.Id</c>) d'une vidéo : il ne dépend que de la clé et du
    /// <c>claim_id</c> (ni du nom, ni du titre, ni de la chaîne).
    /// </summary>
    /// <param name="identityKey">Clé d'identité (au moins 32 octets).</param>
    /// <param name="claimId">Identifiant du claim (40 caractères hexadécimaux ; les majuscules sont ramenées en minuscules).</param>
    /// <returns>32 caractères hexadécimaux minuscules.</returns>
    public static string ComputeItemExternalId(ReadOnlySpan<byte> identityKey, string claimId)
    {
        ArgumentNullException.ThrowIfNull(claimId);
        var normalized = claimId.ToLowerInvariant();
        if (!ClaimAccessGuard.IsClaimId(normalized))
        {
            throw new ArgumentException("Identifiant de claim invalide.", nameof(claimId));
        }

        return ComputeKeyedId(identityKey, ItemHmacDomain + normalized);
    }

    /// <summary>
    /// Calcule l'Id externe d'un dossier calculé (domaine HMAC distinct de celui des vidéos).
    /// </summary>
    /// <param name="identityKey">Clé d'identité.</param>
    /// <param name="folderKey">Clé logique du dossier.</param>
    /// <returns>32 caractères hexadécimaux minuscules.</returns>
    public static string ComputeFolderExternalId(ReadOnlySpan<byte> identityKey, string folderKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(folderKey);
        return ComputeKeyedId(identityKey, FolderHmacDomain + folderKey);
    }

    /// <summary>
    /// Calcule l'Id Jellyfin d'un dossier créé par le plugin (conservation) : les 16 premiers octets de
    /// <c>HMAC-SHA256(clé, "odysee:folder:" + nom)</c> (ADR-002 §1). Non calculable sans la clé.
    /// </summary>
    /// <param name="identityKey">Clé d'identité (au moins 32 octets).</param>
    /// <param name="folderName">Nom logique du dossier (<c>retention</c>).</param>
    /// <returns>L'Id du dossier.</returns>
    public static Guid ComputeFolderGuid(ReadOnlySpan<byte> identityKey, string folderName)
    {
        ArgumentException.ThrowIfNullOrEmpty(folderName);
        if (identityKey.Length < MinimumKeySize)
        {
            throw new ArgumentException("Clé d'identité trop courte.", nameof(identityKey));
        }

        return new Guid(HMACSHA256.HashData(identityKey, Encoding.UTF8.GetBytes(FolderHmacDomain + folderName)).AsSpan(0, 16));
    }

    /// <summary>
    /// Calcule l'Id Jellyfin d'une vidéo Odysee à partir de son Id externe.
    /// </summary>
    /// <param name="externalId">Id externe (<see cref="ComputeItemExternalId"/>).</param>
    /// <param name="caseSensitiveItemIds">Valeur de <c>EnableCaseSensitiveItemIds</c> du serveur (vrai par défaut).</param>
    /// <returns>L'Id.</returns>
    public static Guid ComputeVideoId(string externalId, bool caseSensitiveItemIds = true)
        => ComputeChannelItemId(externalId, VideoTypeFullName, caseSensitiveItemIds);

    /// <summary>
    /// Calcule l'Id Jellyfin d'un élément du canal.
    /// </summary>
    /// <param name="externalId">Id de l'élément de canal (<c>ChannelItemInfo.Id</c>).</param>
    /// <param name="typeFullName">Nom complet du type Jellyfin de l'élément.</param>
    /// <param name="caseSensitiveItemIds">Valeur de <c>EnableCaseSensitiveItemIds</c> du serveur.</param>
    /// <returns>L'Id.</returns>
    public static Guid ComputeChannelItemId(string externalId, string typeFullName, bool caseSensitiveItemIds = true)
    {
        ArgumentException.ThrowIfNullOrEmpty(externalId);
        return ComputeNewItemId(externalId + ChannelName + ChannelIdSuffix, typeFullName, caseSensitiveItemIds);
    }

    /// <summary>
    /// Calcule l'Id Jellyfin du canal Odysee.
    /// </summary>
    /// <param name="caseSensitiveItemIds">Valeur de <c>EnableCaseSensitiveItemIds</c> du serveur.</param>
    /// <returns>L'Id.</returns>
    public static Guid ComputeChannelId(bool caseSensitiveItemIds = true)
        => ComputeNewItemId("Channel " + ChannelName, ChannelTypeFullName, caseSensitiveItemIds);

    /// <summary>
    /// Réplique de <c>LibraryManager.GetNewItemId</c> (v12.4 L797-816) pour une clé hors de <c>ProgramDataPath</c>.
    /// </summary>
    /// <param name="key">Clé.</param>
    /// <param name="typeFullName">Nom complet du type.</param>
    /// <param name="caseSensitiveItemIds">Valeur de <c>EnableCaseSensitiveItemIds</c>.</param>
    /// <returns>L'Id.</returns>
    public static Guid ComputeNewItemId(string key, string typeFullName, bool caseSensitiveItemIds = true)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentException.ThrowIfNullOrEmpty(typeFullName);
        if (!caseSensitiveItemIds)
        {
            key = key.ToLowerInvariant();
        }

#pragma warning disable CA5351 // MD5 imposé par la formule d'Id de Jellyfin ; aucun usage cryptographique.
        return new Guid(MD5.HashData(Encoding.Unicode.GetBytes(typeFullName + key)));
#pragma warning restore CA5351
    }

    /// <summary>
    /// Valeur de contrôle de la clé d'identité (non secrète) : 16 premiers caractères hexadécimaux de
    /// <c>HMAC-SHA256(clé, "odysee:check")</c> (ADR-002 §1 a). Écrite dans la configuration au premier démarrage ;
    /// une valeur différente signale une clé restaurée ou remplacée.
    /// </summary>
    /// <param name="identityKey">Clé d'identité (au moins 32 octets).</param>
    /// <returns>16 caractères hexadécimaux minuscules.</returns>
    public static string ComputeCheckValue(ReadOnlySpan<byte> identityKey)
    {
        if (identityKey.Length < MinimumKeySize)
        {
            throw new ArgumentException("Clé d'identité trop courte.", nameof(identityKey));
        }

        return Convert.ToHexStringLower(HMACSHA256.HashData(identityKey, Encoding.UTF8.GetBytes(CheckMessage)))[..CheckValueLength];
    }

    /// <summary>
    /// Indique si un Id externe a la forme actuelle (32 hexadécimaux minuscules). Les Id du prototype (<c>claim_id</c> de
    /// 40 hexadécimaux) n'ont pas cette forme.
    /// </summary>
    /// <param name="externalId">Id externe.</param>
    /// <returns>Vrai si la forme est celle des Id à clé secrète.</returns>
    public static bool IsKeyedExternalId(string? externalId)
        => externalId is { Length: ExternalIdLength } && externalId.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    private static string ComputeKeyedId(ReadOnlySpan<byte> identityKey, string message)
    {
        if (identityKey.Length < MinimumKeySize)
        {
            throw new ArgumentException("Clé d'identité trop courte.", nameof(identityKey));
        }

        var mac = HMACSHA256.HashData(identityKey, Encoding.UTF8.GetBytes(message));
        return Convert.ToHexStringLower(mac)[..ExternalIdLength];
    }
}
