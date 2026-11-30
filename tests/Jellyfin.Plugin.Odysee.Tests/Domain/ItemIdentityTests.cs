using System;
using Jellyfin.Plugin.Odysee.Domain;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Domain;

/// <summary>
/// ADR-002 V1: frozen identity formula. Expected values computed independently (Python: hmac/sha256,
/// md5 of the UTF-16LE, uuid bytes_le) and cross-checked with Jellyfin's implementation (BaseExtensions.GetMD5).
/// </summary>
public class ItemIdentityTests
{
    [Fact]
    public void ExternalId_IsPinned_ForTheSequentialTestKey()
        => Assert.Equal("3d3e9e92c7e82127aba527c66e50023d", ItemIdentity.ComputeItemExternalId(TestKeys.Sequential(), Claims.FreeId));

    [Fact]
    public void VideoId_IsPinned()
    {
        var external = ItemIdentity.ComputeItemExternalId(TestKeys.Sequential(), Claims.FreeId);
        Assert.Equal(Guid.Parse("3430c319-e301-05ab-b335-753f0fabc307"), ItemIdentity.ComputeVideoId(external));
    }

    [Fact]
    public void VideoId_MatchesJellyfinFormula()
    {
        // ChannelManager.GetIdToHash + LibraryManager.GetNewItemId (v12.4), with Jellyfin's real GetMD5.
        var external = ItemIdentity.ComputeItemExternalId(TestKeys.Sequential(), Claims.FreeId);
        var expected = (typeof(Video).FullName + external + "Odysee" + "16").GetMD5();
        Assert.Equal(expected, ItemIdentity.ComputeVideoId(external));
        Assert.Equal(
            (typeof(Video).FullName + (external + "Odysee16").ToLowerInvariant()).GetMD5(),
            ItemIdentity.ComputeVideoId(external, caseSensitiveItemIds: false));
    }

    [Fact]
    public void ChannelId_IsPinned_AndMatchesARealContainerValue()
    {
        // 76d3c4b7... is the channel Id observed in the prototype's Jellyfin 12.4 container (.work/ids.txt, phase 0).
        Assert.Equal(Guid.Parse("76d3c4b740c982f3292bc89c6466f626"), ItemIdentity.ComputeChannelId());
        Assert.Equal(("MediaBrowser.Controller.Channels.Channel" + "Channel Odysee").GetMD5(), ItemIdentity.ComputeChannelId());
    }

    [Fact]
    public void TypeNamesAndChannelName_AreUnchanged()
    {
        Assert.Equal(ItemIdentity.VideoTypeFullName, typeof(Video).FullName);
        Assert.Equal(ItemIdentity.FolderTypeFullName, typeof(Folder).FullName);
        Assert.Equal(ItemIdentity.ChannelTypeFullName, typeof(Channel).FullName);
        Assert.Equal("Odysee", ItemIdentity.ChannelName);
        Assert.Equal("16", ItemIdentity.ChannelIdSuffix);
        Assert.Equal("odysee:item:", ItemIdentity.ItemHmacDomain);
        Assert.Equal("Odysee", ItemIdentity.ProviderKey);
    }

    [Fact]
    public void ExternalId_IsStable_ForTheSameKey()
        => Assert.Equal(
            ItemIdentity.ComputeItemExternalId(TestKeys.Sequential(), Claims.FreeId),
            ItemIdentity.ComputeItemExternalId(TestKeys.Sequential(), Claims.FreeId));

    [Fact]
    public void ExternalId_Differs_ForAnotherKey()
    {
        var other = new byte[32];
        Array.Fill(other, (byte)1);
        Assert.Equal("910945b89771bc2e294e58bacb354393", ItemIdentity.ComputeItemExternalId(other, Claims.FreeId));
        Assert.NotEqual(ItemIdentity.ComputeItemExternalId(TestKeys.Sequential(), Claims.FreeId), ItemIdentity.ComputeItemExternalId(other, Claims.FreeId));
    }

    [Fact]
    public void ExternalId_HasFixedLowercaseHexFormat()
    {
        foreach (var claimId in new[] { Claims.FreeId, new string('0', 40), new string('f', 40) })
        {
            var id = ItemIdentity.ComputeItemExternalId(TestKeys.Sequential(), claimId);
            Assert.Equal(ItemIdentity.ExternalIdLength, id.Length);
            Assert.Matches("^[0-9a-f]{32}$", id);
            Assert.DoesNotContain(claimId, id, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ExternalId_DependsOnlyOnTheClaimId_NotOnTheName()
    {
        // The API only takes the claim_id: the name, the title and the channel cannot enter the Id.
        var a = Claims.Free();
        var b = Claims.Free();
        b.Name = "other-name";
        b.Value!.Title = "Other title";
        Assert.Equal(
            ItemIdentity.ComputeItemExternalId(TestKeys.Sequential(), a.ClaimId!),
            ItemIdentity.ComputeItemExternalId(TestKeys.Sequential(), b.ClaimId!));
        Assert.Equal(
            ItemIdentity.ComputeItemExternalId(TestKeys.Sequential(), Claims.FreeId),
            ItemIdentity.ComputeItemExternalId(TestKeys.Sequential(), Claims.FreeId.ToUpperInvariant()));
    }

    [Fact]
    public void FolderDomain_IsSeparated()
    {
        Assert.Equal("2048651e2857fd18fca36a4104e5260e", ItemIdentity.ComputeFolderExternalId(TestKeys.Sequential(), "trending"));
        Assert.NotEqual(
            ItemIdentity.ComputeFolderExternalId(TestKeys.Sequential(), Claims.FreeId),
            ItemIdentity.ComputeItemExternalId(TestKeys.Sequential(), Claims.FreeId));
    }

    [Theory]
    [InlineData("not-a-claim")]
    [InlineData("")]
    [InlineData("ee58d95e7e42ec9479e13b28d57556f9ffb373dc\n")]
    public void ExternalId_RejectsInvalidClaimIds(string claimId)
        => Assert.Throws<ArgumentException>(() => ItemIdentity.ComputeItemExternalId(TestKeys.Sequential(), claimId));

    [Fact]
    public void ExternalId_RejectsShortKeys()
        => Assert.Throws<ArgumentException>(() => ItemIdentity.ComputeItemExternalId(new byte[16], Claims.FreeId));

    [Fact]
    public void CheckValue_IsFrozen_NonSecretLooking_AndSeparatedFromItemIds()
    {
        Assert.Equal("8b2ccbdf232cd42c", ItemIdentity.ComputeCheckValue(TestKeys.Sequential()));
        Assert.Throws<ArgumentException>(() => ItemIdentity.ComputeCheckValue(new byte[8]));
    }

    [Theory]
    [InlineData("3d3e9e92c7e82127aba527c66e50023d", true)]
    [InlineData("ee58d95e7e42ec9479e13b28d57556f9ffb373dc", false)]
    [InlineData("3D3E9E92C7E82127ABA527C66E50023D", false)]
    [InlineData("3d3e9e92c7e82127aba527c66e50023", false)]
    [InlineData(null, false)]
    public void IsKeyedExternalId_RecognisesOnlyTheCurrentFormat(string? id, bool expected)
        => Assert.Equal(expected, ItemIdentity.IsKeyedExternalId(id));

    [Fact]
    public void RetentionFolderId_IsFrozen_AndNotComputableWithoutTheKey()
    {
        Assert.Equal(new Guid("69176abc-a55a-b58d-c856-9017d3723ece"), ItemIdentity.ComputeFolderGuid(TestKeys.Sequential(), "retention"));
        Assert.NotEqual(ItemIdentity.ComputeFolderGuid(TestKeys.Sequential(), "retention"), ItemIdentity.ComputeFolderGuid(FakeKeyStore.KeyFor("other"), "retention"));
        Assert.Throws<ArgumentException>(() => ItemIdentity.ComputeFolderGuid(new byte[8], "retention"));
    }

    [Fact]
    public void PlaylistFolderName_IsPinned_KeyedPerScopeAndPlaylist_AndOpaque()
    {
        var key = TestKeys.Sequential();
        var history = ItemIdentity.ComputePlaylistFolderName(key, "s00g1", ItemIdentity.HistoryPlaylistKey);

        Assert.Equal("odysee-65f90b8b0771d5faedcf4d01737b46b6", history);
        Assert.True(ItemIdentity.IsOpaquePlaylistFolderName(history));
        var channel = ItemIdentity.ComputePlaylistFolderName(key, "s00g1", ItemIdentity.CreatorFolderKey(Claims.FreeId));
        Assert.NotEqual(history, channel);
        Assert.NotEqual(channel, ItemIdentity.ComputePlaylistFolderName(key, "s01g1", ItemIdentity.CreatorFolderKey(Claims.FreeId)));
        Assert.NotEqual(channel, ItemIdentity.ComputePlaylistFolderName(key, "s00g2", ItemIdentity.CreatorFolderKey(Claims.FreeId)));
        Assert.NotEqual(channel, ItemIdentity.ComputePlaylistFolderName(FakeKeyStore.KeyFor("other"), "s00g1", ItemIdentity.CreatorFolderKey(Claims.FreeId)));

        // Distinct HMAC domain: never the external Id of the channel folder of the same slot.
        Assert.NotEqual(
            ItemIdentity.ComputeSlotFolderExternalId(key, "s00g1", ItemIdentity.CreatorFolderKey(Claims.FreeId)),
            channel[ItemIdentity.PlaylistFolderPrefix.Length..]);
        Assert.Throws<ArgumentException>(() => ItemIdentity.ComputePlaylistFolderName(new byte[8], "s00g1", ItemIdentity.HistoryPlaylistKey));
    }

    [Theory]
    [InlineData("odysee-65f90b8b0771d5faedcf4d01737b46b6", true)]
    [InlineData("odysee-65f90b8b0771d5faedcf4d01737b46b61", true)] // folder already existed: the host appends "1"
    [InlineData("odysee-65f90b8b0771d5faedcf4d01737b46b611", true)]
    [InlineData("Odysee history", false)] // v0.4.2 history
    [InlineData("Odysee history1", false)]
    [InlineData("Historique Odysee", false)]
    [InlineData("linux", false)] // v0.4.2 channel playlist
    [InlineData("odysee-linux", false)]
    [InlineData("odysee-65F90B8B0771D5FAEDCF4D01737B46B6", false)]
    [InlineData("odysee-65f90b8b0771d5faedcf4d01737b46b", false)] // too short
    [InlineData("odysee-65f90b8b0771d5faedcf4d01737b46b6x", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void OpaquePlaylistFolderName_IsRecognized_LegacyNamesAreNot(string? name, bool opaque)
        => Assert.Equal(opaque, ItemIdentity.IsOpaquePlaylistFolderName(name));

    [Fact]
    public void PlaylistId_FollowsTheFolder_SoTheChannelNameNoLongerGivesIt()
    {
        // Id of a playlist = GetNewItemId(path, typeof(Playlist)) (Folder.AddChild L236, v12.4): the folder decides.
        const string Type = "MediaBrowser.Controller.Playlists.Playlist";
        Assert.Equal(Type, typeof(MediaBrowser.Controller.Playlists.Playlist).FullName);
        var opaque = ItemIdentity.ComputePlaylistFolderName(TestKeys.Sequential(), "s00g1", ItemIdentity.CreatorFolderKey(Claims.FreeId));
        Assert.NotEqual(
            ItemIdentity.ComputeNewItemId("/config/data/playlists/linux", Type),
            ItemIdentity.ComputeNewItemId("/config/data/playlists/" + opaque, Type));
    }
}
