using System;
using Jellyfin.Plugin.Odysee.Catalog;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Security;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Domain;

/// <summary>
/// ADR-002 V1 : formule d'identité figée. Valeurs attendues calculées indépendamment (Python : hmac/sha256,
/// md5 de l'UTF-16LE, uuid bytes_le) et recoupées avec l'implémentation de Jellyfin (BaseExtensions.GetMD5).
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
        // ChannelManager.GetIdToHash + LibraryManager.GetNewItemId (v12.4), avec la vraie GetMD5 de Jellyfin.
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
        // 76d3c4b7… est l'Id du canal relevé dans le conteneur Jellyfin 12.4 du prototype (.work/ids.txt, phase 0).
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
        // L'API ne prend que le claim_id : le nom, le titre et la chaîne ne peuvent pas entrer dans l'Id.
        var a = Claims.Free();
        var b = Claims.Free();
        b.Name = "autre-nom";
        b.Value!.Title = "Autre titre";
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
    public void Provider_UsesTheIdentityKey_WithFailPolicy()
    {
        var store = new RecordingKeyStore(TestKeys.Result(KeyLoadStatus.Loaded, TestKeys.Sequential()));
        var provider = new ItemIdentityProvider(store, NullLogger<ItemIdentityProvider>.Instance);
        Assert.True(provider.IsAvailable);
        Assert.Equal("3d3e9e92c7e82127aba527c66e50023d", provider.GetItemExternalId(Claims.FreeId));
        Assert.Equal(("identity", CorruptKeyPolicy.Fail), store.Last);
    }

    [Theory]
    [InlineData(KeyLoadStatus.Corrupt)]
    [InlineData(KeyLoadStatus.Unavailable)]
    public void Provider_WithoutKey_IsUnavailable_AndRefusesToComputeIds(KeyLoadStatus status)
    {
        var provider = new ItemIdentityProvider(new RecordingKeyStore(TestKeys.Result(status, null)), NullLogger<ItemIdentityProvider>.Instance);
        Assert.False(provider.IsAvailable);
        Assert.Throws<InvalidOperationException>(() => provider.GetItemExternalId(Claims.FreeId));
    }

    private sealed class RecordingKeyStore : IPluginKeyStore
    {
        private readonly KeyLoadResult _result;

        public RecordingKeyStore(KeyLoadResult result) => _result = result;

        public (string Name, CorruptKeyPolicy Policy) Last { get; private set; }

        public KeyLoadResult GetOrCreateKey(string name, CorruptKeyPolicy corruptPolicy)
        {
            Last = (name, corruptPolicy);
            return _result;
        }

        public int GetUserGeneration(Guid userId) => 0;

        public int AdvanceUserGeneration(Guid userId) => 1;
    }
}
