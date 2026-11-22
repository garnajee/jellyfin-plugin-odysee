using System;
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
    /// Calcule l'Id Jellyfin d'une vidéo Odysee.
    /// </summary>
    /// <param name="claimId">Identifiant du claim (= <c>ExternalId</c>).</param>
    /// <param name="caseSensitiveItemIds">Valeur de <c>EnableCaseSensitiveItemIds</c> du serveur (vrai par défaut).</param>
    /// <returns>L'Id.</returns>
    public static Guid ComputeVideoId(string claimId, bool caseSensitiveItemIds = true)
        => ComputeChannelItemId(claimId, VideoTypeFullName, caseSensitiveItemIds);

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
}
