using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Jellyfin.Plugin.Odysee.Domain;

/// <summary>
/// Identity of the Odysee items in Jellyfin (ADR-002 §1). The formula is frozen by a test: any change to the
/// channel name, the .NET type or the suffix changes the Id of every item, and therefore loses playback resume.
/// </summary>
/// <remarks>
/// Jellyfin v12.4 formula (<c>jellyfin/jellyfin@83d0d0e</c>):
/// <list type="bullet">
/// <item>Id of a channel item = <c>GetNewItemId(externalId + channelName + "16", typeof(T))</c>
/// (<c>src/Jellyfin.LiveTv/Channels/ChannelManager.cs</c> L941-951);</item>
/// <item>Id of the channel = <c>GetNewItemId("Channel " + Name, typeof(Channel))</c> (same file, L604-609);</item>
/// <item><c>GetNewItemId</c> = MD5 of the UTF-16LE of <c>type.FullName + key</c>, the key being lowercased if
/// <c>EnableCaseSensitiveItemIds</c> is false (<c>LibraryManager.cs</c> L797-816, <c>BaseExtensions.GetMD5</c>
/// L30-35; default value true, <c>ServerConfiguration.cs</c> L89).</item>
/// </list>
/// The type names are copied as strings: the Domain layer does not reference <c>MediaBrowser.Controller</c>.
/// A test checks that they stay equal to <c>typeof(Video).FullName</c> and <c>typeof(Channel).FullName</c>.
/// <para>
/// <b>Id not computable without a secret</b> (orchestrator decision after the security review, finding M3: without
/// it, the anonymous <c>/Items/{id}/Images/Primary</c> serves as an oracle for the presence of a given claim):
/// <c>ChannelItemInfo.Id</c> (hence <c>ExternalId</c>) = first 32 lowercase hexadecimal characters of
/// <c>HMAC-SHA256(identityKey, "odysee:item:" + claim_id)</c>. The key, persisted under
/// <c>DataPath/odysee/keys/identity.key</c>, must never be regenerated: changing it changes every Id.
/// The <c>claim_id</c>, public, stays in <c>ProviderIds["Odysee"]</c>.
/// </para>
/// </remarks>
public static class ItemIdentity
{
    /// <summary>
    /// Name of the shared channel of v0.1.0 (channel Id to migrate) and DISPLAYED name of the private channels (v0.2.0). No
    /// provider carries this name any more: <c>GetChannelProvider</c> also compares names ignoring case
    /// (<c>ChannelManager.cs</c> L1195-1208), a collision would give a user the channel of another (spike v0.2 S1).
    /// </summary>
    public const string ChannelName = "Odysee";

    /// <summary>Number of registered private channel slots (upper bound of the configurable capacity).</summary>
    public const int MaxSlots = 32;

    /// <summary>Prefix of the private channels' provider names (<c>odysee-&lt;20 hex&gt;</c>).</summary>
    public const string ProviderNamePrefix = "odysee-";

    /// <summary>HMAC domain of the provider names (slot key).</summary>
    public const string ProviderNameHmacDomain = "odysee:channel-name:";

    /// <summary>HMAC domain of the user fingerprints (slot key).</summary>
    public const string OwnerHmacDomain = "odysee:slot-owner:";

    /// <summary>HMAC domain of the external Ids of the videos of a private channel.</summary>
    public const string SlotItemHmacDomain = "odysee:slot-item:";

    /// <summary>HMAC domain of the external Ids of the folders of a private channel.</summary>
    public const string SlotFolderHmacDomain = "odysee:slot-folder:";

    /// <summary>Suffix added by <c>ChannelManager.GetIdToHash</c> (v12.4 L941-946).</summary>
    public const string ChannelIdSuffix = "16";

    /// <summary>Type of the channel's videos (<c>ContentType = Clip</c>, ChannelManager.cs L1004-1012).</summary>
    public const string VideoTypeFullName = "MediaBrowser.Controller.Entities.Video";

    /// <summary>Type of the channel's folders (<c>ChannelFolderType.Container</c>, ChannelManager.cs L995).</summary>
    public const string FolderTypeFullName = "MediaBrowser.Controller.Entities.Folder";

    /// <summary>Type of the channel item.</summary>
    public const string ChannelTypeFullName = "MediaBrowser.Controller.Channels.Channel";

    /// <summary>HMAC separation domain of the video item Ids.</summary>
    public const string ItemHmacDomain = "odysee:item:";

    /// <summary>HMAC separation domain of the computed folder Ids (search, per-user lists).</summary>
    public const string FolderHmacDomain = "odysee:folder:";

    /// <summary>HMAC message of the check value.</summary>
    public const string CheckMessage = "odysee:check";

    /// <summary>Length of the check value (hexadecimal characters).</summary>
    public const int CheckValueLength = 16;

    /// <summary>Fixed length of a computed external Id (lowercase hexadecimal characters, 128 bits).</summary>
    public const int ExternalIdLength = 32;

    /// <summary>Minimum size of the identity key, in bytes.</summary>
    public const int MinimumKeySize = 32;

    /// <summary><c>ProviderIds</c> key carrying the <c>claim_id</c>.</summary>
    public const string ProviderKey = "Odysee";

    /// <summary>Id of the "Trending" folder.</summary>
    public const string TrendingFolderId = "trending";

    /// <summary>Id of the "Recent" folder.</summary>
    public const string RecentFolderId = "recent";

    /// <summary>Prefix of the retention folders (<c>retention:&lt;generation&gt;</c>, ADR-002 §3 bis).</summary>
    public const string RetentionFolderPrefix = "retention:";

    /// <summary>Prefix of the search folders (<c>search:&lt;fingerprint&gt;:&lt;nonce&gt;</c>, ADR-002 §7).</summary>
    public const string SearchFolderPrefix = "search:";

    /// <summary>Prefix of the per-user folders (<c>u:&lt;fingerprint&gt;:&lt;list&gt;:&lt;generation&gt;</c>, ADR-002 §4).</summary>
    public const string UserFolderPrefix = "u:";

    /// <summary>
    /// Public odysee.com URL of a claim: <c>https://odysee.com/{name}:{claimId}</c> (form of the RSS feed links,
    /// api-inventory §3).
    /// </summary>
    /// <param name="name">Claim name.</param>
    /// <param name="claimId">Claim identifier.</param>
    /// <returns>The URL.</returns>
    public static string BuildWebUrl(string name, string claimId)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentException.ThrowIfNullOrEmpty(claimId);
        return "https://odysee.com/" + Uri.EscapeDataString(name) + ":" + claimId;
    }

    /// <summary>
    /// Computes the external Id (<c>ChannelItemInfo.Id</c>) of a video: it depends only on the key and the
    /// <c>claim_id</c> (not the name, nor the title, nor the channel).
    /// </summary>
    /// <param name="identityKey">Identity key (at least 32 bytes).</param>
    /// <param name="claimId">Claim identifier (40 hexadecimal characters; uppercase is lowercased).</param>
    /// <returns>32 lowercase hexadecimal characters.</returns>
    public static string ComputeItemExternalId(ReadOnlySpan<byte> identityKey, string claimId)
    {
        ArgumentNullException.ThrowIfNull(claimId);
        var normalized = claimId.ToLowerInvariant();
        if (!ClaimAccessGuard.IsClaimId(normalized))
        {
            throw new ArgumentException("Invalid claim identifier.", nameof(claimId));
        }

        return ComputeKeyedId(identityKey, ItemHmacDomain + normalized);
    }

    /// <summary>
    /// Computes the external Id of a computed folder (HMAC domain distinct from that of the videos).
    /// </summary>
    /// <param name="identityKey">Identity key.</param>
    /// <param name="folderKey">Logical key of the folder.</param>
    /// <returns>32 lowercase hexadecimal characters.</returns>
    public static string ComputeFolderExternalId(ReadOnlySpan<byte> identityKey, string folderKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(folderKey);
        return ComputeKeyedId(identityKey, FolderHmacDomain + folderKey);
    }

    /// <summary>
    /// Computes the Jellyfin Id of a folder created by the plugin (retention): the first 16 bytes of
    /// <c>HMAC-SHA256(key, "odysee:folder:" + name)</c> (ADR-002 §1). Not computable without the key.
    /// </summary>
    /// <param name="identityKey">Identity key (at least 32 bytes).</param>
    /// <param name="folderName">Logical name of the folder (<c>retention</c>).</param>
    /// <returns>The folder Id.</returns>
    public static Guid ComputeFolderGuid(ReadOnlySpan<byte> identityKey, string folderName)
    {
        ArgumentException.ThrowIfNullOrEmpty(folderName);
        if (identityKey.Length < MinimumKeySize)
        {
            throw new ArgumentException("Identity key too short.", nameof(identityKey));
        }

        return new Guid(HMACSHA256.HashData(identityKey, Encoding.UTF8.GetBytes(FolderHmacDomain + folderName)).AsSpan(0, 16));
    }

    /// <summary>
    /// Computes the Jellyfin Id of an Odysee video from its external Id.
    /// </summary>
    /// <param name="externalId">External Id (<see cref="ComputeItemExternalId"/>).</param>
    /// <param name="caseSensitiveItemIds">Value of the server's <c>EnableCaseSensitiveItemIds</c> (true by default).</param>
    /// <returns>The Id.</returns>
    public static Guid ComputeVideoId(string externalId, bool caseSensitiveItemIds = true)
        => ComputeChannelItemId(externalId, VideoTypeFullName, caseSensitiveItemIds);

    /// <summary>
    /// Computes the Jellyfin Id of a channel item.
    /// </summary>
    /// <param name="externalId">Id of the channel item (<c>ChannelItemInfo.Id</c>).</param>
    /// <param name="typeFullName">Full name of the item's Jellyfin type.</param>
    /// <param name="caseSensitiveItemIds">Value of the server's <c>EnableCaseSensitiveItemIds</c>.</param>
    /// <returns>The Id.</returns>
    public static Guid ComputeChannelItemId(string externalId, string typeFullName, bool caseSensitiveItemIds = true)
    {
        ArgumentException.ThrowIfNullOrEmpty(externalId);
        return ComputeNewItemId(externalId + ChannelName + ChannelIdSuffix, typeFullName, caseSensitiveItemIds);
    }

    /// <summary>
    /// Computes the Jellyfin Id of the Odysee channel.
    /// </summary>
    /// <param name="caseSensitiveItemIds">Value of the server's <c>EnableCaseSensitiveItemIds</c>.</param>
    /// <returns>The Id.</returns>
    public static Guid ComputeChannelId(bool caseSensitiveItemIds = true)
        => ComputeNewItemId("Channel " + ChannelName, ChannelTypeFullName, caseSensitiveItemIds);

    /// <summary>
    /// Replica of <c>LibraryManager.GetNewItemId</c> (v12.4 L797-816) for a key outside <c>ProgramDataPath</c>.
    /// </summary>
    /// <param name="key">Key.</param>
    /// <param name="typeFullName">Full name of the type.</param>
    /// <param name="caseSensitiveItemIds">Value of <c>EnableCaseSensitiveItemIds</c>.</param>
    /// <returns>The Id.</returns>
    public static Guid ComputeNewItemId(string key, string typeFullName, bool caseSensitiveItemIds = true)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentException.ThrowIfNullOrEmpty(typeFullName);
        if (!caseSensitiveItemIds)
        {
            key = key.ToLowerInvariant();
        }

#pragma warning disable CA5351 // MD5 imposed by the Jellyfin Id formula; no cryptographic use.
        return new Guid(MD5.HashData(Encoding.Unicode.GetBytes(typeFullName + key)));
#pragma warning restore CA5351
    }

    /// <summary>
    /// Check value of the identity key (non-secret): first 16 hexadecimal characters of
    /// <c>HMAC-SHA256(key, "odysee:check")</c> (ADR-002 §1 a). Written to the configuration at first start;
    /// a different value signals a restored or replaced key.
    /// </summary>
    /// <param name="identityKey">Identity key (at least 32 bytes).</param>
    /// <returns>16 lowercase hexadecimal characters.</returns>
    public static string ComputeCheckValue(ReadOnlySpan<byte> identityKey)
    {
        if (identityKey.Length < MinimumKeySize)
        {
            throw new ArgumentException("Identity key too short.", nameof(identityKey));
        }

        return Convert.ToHexStringLower(HMACSHA256.HashData(identityKey, Encoding.UTF8.GetBytes(CheckMessage)))[..CheckValueLength];
    }

    /// <summary>
    /// Indicates whether an external Id has the current form (32 lowercase hexadecimal characters). The prototype Ids (<c>claim_id</c> of
    /// 40 hexadecimal characters) do not have this form.
    /// </summary>
    /// <param name="externalId">External Id.</param>
    /// <returns>True if the form is that of the secret-key Ids.</returns>
    public static bool IsKeyedExternalId(string? externalId)
        => externalId is { Length: ExternalIdLength } && externalId.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    /// <summary>
    /// Provider name (<c>IChannel.Name</c>) of a slot: <c>odysee-</c> + 20 hexadecimal characters of
    /// <c>HMAC-SHA256(slotKey, "odysee:channel-name:" + slot)</c>. It enters the Id of the channel and of all
    /// its items: not computable without the key, never equal (ignoring case) to the displayed name "Odysee".
    /// </summary>
    /// <param name="slotKey">Slot key (at least 32 bytes).</param>
    /// <param name="slot">Slot (0 to <see cref="MaxSlots"/> - 1).</param>
    /// <returns>The name.</returns>
    public static string ComputeProviderName(ReadOnlySpan<byte> slotKey, int slot)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(slot);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(slot, MaxSlots);
        return ProviderNamePrefix + ComputeKeyedId(slotKey, ProviderNameHmacDomain + slot.ToString(System.Globalization.CultureInfo.InvariantCulture))[..20];
    }

    /// <summary>
    /// Fingerprint of a user in the slot store (never the plain Id).
    /// </summary>
    /// <param name="slotKey">Slot key.</param>
    /// <param name="userId">User.</param>
    /// <returns>32 lowercase hexadecimal characters.</returns>
    public static string ComputeOwnerFingerprint(ReadOnlySpan<byte> slotKey, Guid userId)
        => ComputeKeyedId(slotKey, OwnerHmacDomain + userId.ToString("N", System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>
    /// Identity scope of a slot: slot and assignment generation (<c>s07g3</c>). A new
    /// assignment changes the generation, hence every Id: the new occupant inherits no row.
    /// </summary>
    /// <param name="slot">Slot.</param>
    /// <param name="generation">Assignment generation (at least 1).</param>
    /// <returns>The scope.</returns>
    public static string SlotScope(int slot, int generation)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(slot);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(generation);
        return "s" + slot.ToString("D2", System.Globalization.CultureInfo.InvariantCulture) + "g" + generation.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// External Id of a video in a private channel: <c>HMAC-SHA256(identityKey, "odysee:slot-item:" + scope + ":" +
    /// claim_id)</c>, 32 hexadecimal characters.
    /// </summary>
    /// <param name="identityKey">Identity key.</param>
    /// <param name="scope">Scope (<see cref="SlotScope"/>).</param>
    /// <param name="claimId">Claim.</param>
    /// <returns>The external Id.</returns>
    public static string ComputeSlotItemExternalId(ReadOnlySpan<byte> identityKey, string scope, string claimId)
    {
        ArgumentException.ThrowIfNullOrEmpty(scope);
        ArgumentNullException.ThrowIfNull(claimId);
        var normalized = claimId.ToLowerInvariant();
        if (!ClaimAccessGuard.IsClaimId(normalized))
        {
            throw new ArgumentException("Invalid claim identifier.", nameof(claimId));
        }

        return ComputeKeyedId(identityKey, SlotItemHmacDomain + scope + ":" + normalized);
    }

    /// <summary>Prefix of the logical key of a channel (creator) folder in a private channel (v0.2.0, step B).</summary>
    public const string CreatorFolderKeyPrefix = "channel:";

    /// <summary>Prefix of the logical key of a channel sub-folder of "Subscriptions" (v0.3.0): distinct from the channel
    /// folder of "Channels", so the two folders never share an Id.</summary>
    public const string SubscriptionFolderKeyPrefix = "subscription:";

    /// <summary>Logical key of the "Found channels" sub-folder of the "Search" folder.</summary>
    public const string FoundChannelsFolderKey = "search-channels";

    /// <summary>
    /// Logical key of the folder of an Odysee channel (part of its external Id: never change it).
    /// </summary>
    /// <param name="channelClaimId">claim_id of the channel (40 lowercase hexadecimal characters).</param>
    /// <returns>The key.</returns>
    public static string CreatorFolderKey(string channelClaimId)
    {
        if (!ClaimAccessGuard.IsClaimId(channelClaimId))
        {
            throw new ArgumentException("Invalid channel identifier.", nameof(channelClaimId));
        }

        return CreatorFolderKeyPrefix + channelClaimId;
    }

    /// <summary>
    /// Logical key of the sub-folder of a hearted channel in "Subscriptions" (part of its Id: never change it).
    /// </summary>
    /// <param name="channelClaimId">Channel claim_id (40 lowercase hexadecimal characters).</param>
    /// <returns>The key.</returns>
    public static string SubscriptionFolderKey(string channelClaimId)
    {
        if (!ClaimAccessGuard.IsClaimId(channelClaimId))
        {
            throw new ArgumentException("Invalid channel identifier.", nameof(channelClaimId));
        }

        return SubscriptionFolderKeyPrefix + channelClaimId;
    }

    /// <summary>
    /// External Id of a folder of a private channel (all folders, fixed ones included: no constant Id any more).
    /// </summary>
    /// <param name="identityKey">Identity key.</param>
    /// <param name="scope">Scope.</param>
    /// <param name="folderKey">Logical key of the folder.</param>
    /// <returns>32 hexadecimal characters.</returns>
    public static string ComputeSlotFolderExternalId(ReadOnlySpan<byte> identityKey, string scope, string folderKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(scope);
        ArgumentException.ThrowIfNullOrEmpty(folderKey);
        return ComputeKeyedId(identityKey, SlotFolderHmacDomain + scope + ":" + folderKey);
    }

    /// <summary>
    /// Jellyfin Id of an item of a channel named <paramref name="providerName"/>.
    /// </summary>
    /// <param name="externalId">External Id.</param>
    /// <param name="providerName">Provider name.</param>
    /// <param name="typeFullName">Jellyfin type.</param>
    /// <param name="caseSensitiveItemIds">Value of <c>EnableCaseSensitiveItemIds</c>.</param>
    /// <returns>The Id.</returns>
    public static Guid ComputeChannelItemId(string externalId, string providerName, string typeFullName, bool caseSensitiveItemIds = true)
    {
        ArgumentException.ThrowIfNullOrEmpty(externalId);
        ArgumentException.ThrowIfNullOrEmpty(providerName);
        return ComputeNewItemId(externalId + providerName + ChannelIdSuffix, typeFullName, caseSensitiveItemIds);
    }

    /// <summary>
    /// Jellyfin Id of a channel named <paramref name="providerName"/>.
    /// </summary>
    /// <param name="providerName">Provider name.</param>
    /// <param name="caseSensitiveItemIds">Value of <c>EnableCaseSensitiveItemIds</c>.</param>
    /// <returns>The Id.</returns>
    public static Guid ComputeChannelId(string providerName, bool caseSensitiveItemIds = true)
    {
        ArgumentException.ThrowIfNullOrEmpty(providerName);
        return ComputeNewItemId("Channel " + providerName, ChannelTypeFullName, caseSensitiveItemIds);
    }

    /// <summary>HMAC domain of the folder name of a playlist created by the plugin (v0.4.3).</summary>
    public const string PlaylistFolderHmacDomain = "odysee:playlist-folder:";

    /// <summary>Prefix of the folder name of a playlist created by the plugin (v0.4.3).</summary>
    public const string PlaylistFolderPrefix = "odysee-";

    /// <summary>Logical key of the "Odysee history" playlist of a slot (part of its folder name: never change it).</summary>
    public const string HistoryPlaylistKey = "history";

    /// <summary>
    /// Folder name of a playlist created by the plugin (v0.4.3): <c>"odysee-" + HMAC-SHA256(identityKey,
    /// "odysee:playlist-folder:" + scope + ":" + playlistKey)</c> (32 hexadecimal characters). The host derives the
    /// playlist folder from the name given at creation and the Id from that folder
    /// (<c>PlaylistManager.CreatePlaylist</c> L83-130, <c>Folder.AddChild</c> L236, v12.4): with this name, the Id can no
    /// longer be computed from a channel name or from "Odysee history". The displayed name is set afterwards.
    /// </summary>
    /// <param name="identityKey">Identity key.</param>
    /// <param name="scope">Slot scope (<see cref="SlotScope"/>).</param>
    /// <param name="playlistKey"><see cref="HistoryPlaylistKey"/> or <see cref="CreatorFolderKey"/>.</param>
    /// <returns>The folder name.</returns>
    public static string ComputePlaylistFolderName(ReadOnlySpan<byte> identityKey, string scope, string playlistKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(scope);
        ArgumentException.ThrowIfNullOrEmpty(playlistKey);
        return PlaylistFolderPrefix + ComputeKeyedId(identityKey, PlaylistFolderHmacDomain + scope + ":" + playlistKey);
    }

    /// <summary>
    /// Indicates whether a playlist folder name has the opaque form of <see cref="ComputePlaylistFolderName"/>, possibly
    /// followed by the digits the host appends when the folder already exists (<c>PlaylistManager.GetTargetPath</c>,
    /// v12.4). False for the names of v0.4.2 and earlier (channel name, "Odysee history").
    /// </summary>
    /// <param name="folderName">Folder name (last path segment).</param>
    /// <returns>True if opaque.</returns>
    public static bool IsOpaquePlaylistFolderName(string? folderName)
    {
        if (folderName is null || !folderName.StartsWith(PlaylistFolderPrefix, StringComparison.Ordinal)
            || folderName.Length < PlaylistFolderPrefix.Length + ExternalIdLength)
        {
            return false;
        }

        var rest = folderName.AsSpan(PlaylistFolderPrefix.Length);
        foreach (var c in rest[..ExternalIdLength])
        {
            if (!char.IsAsciiHexDigitLower(c))
            {
                return false;
            }
        }

        foreach (var c in rest[ExternalIdLength..])
        {
            if (!char.IsAsciiDigit(c))
            {
                return false;
            }
        }

        return true;
    }

    private static string ComputeKeyedId(ReadOnlySpan<byte> identityKey, string message)
    {
        if (identityKey.Length < MinimumKeySize)
        {
            throw new ArgumentException("Identity key too short.", nameof(identityKey));
        }

        var mac = HMACSHA256.HashData(identityKey, Encoding.UTF8.GetBytes(message));
        return Convert.ToHexStringLower(mac)[..ExternalIdLength];
    }
}
