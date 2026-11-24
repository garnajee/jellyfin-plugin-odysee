using System;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Odysee.Search;
using MediaBrowser.Controller.Library;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Search;

public class SearchProviderTests
{
    private static readonly Guid ChannelId = Guid.NewGuid();

    private static readonly Guid User = Guid.NewGuid();

    private static bool IsChannel(Guid id) => id == ChannelId;

    [Theory]
    [InlineData("  Linux   Mint ", "linux mint")]
    [InlineData("abc", "abc")]
    [InlineData("ab", null)]
    [InlineData("   ", null)]
    [InlineData(null, null)]
    public void NormalizeTerm(string? input, string? expected)
        => Assert.Equal(expected, OdyseeSearchProvider.NormalizeTerm(input));

    [Fact]
    public void NormalizeTerm_Truncates()
        => Assert.Equal(100, OdyseeSearchProvider.NormalizeTerm(new string('a', 500))!.Length);

    [Fact]
    public void WebVideoRow_IsEligible()
    {
        // jellyfin-web useVideoSearch.ts : mediaTypes=[Video], excludeItemTypes=[Movie,Episode,TvChannel].
        var q = new SearchProviderQuery
        {
            SearchTerm = "ody: linux",
            UserId = User,
            MediaTypes = new[] { MediaType.Video },
            ExcludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Episode, BaseItemKind.TvChannel },
        };
        Assert.True(OdyseeSearchProvider.IsEligible(q, IsChannel));
    }

    [Fact]
    public void UntypedQuery_IsEligible()
        => Assert.True(OdyseeSearchProvider.IsEligible(new SearchProviderQuery { SearchTerm = "ody: linux", UserId = User }, IsChannel));

    [Theory]
    [InlineData(BaseItemKind.Movie)]
    [InlineData(BaseItemKind.MusicAlbum)]
    [InlineData(BaseItemKind.Series)]
    public void OtherRows_AreNotEligible(BaseItemKind kind)
    {
        var q = new SearchProviderQuery { SearchTerm = "ody: linux", UserId = User, IncludeItemTypes = new[] { kind } };
        Assert.False(OdyseeSearchProvider.IsEligible(q, IsChannel));
    }

    [Fact]
    public void AudioMedia_IsNotEligible()
    {
        var q = new SearchProviderQuery { SearchTerm = "ody: linux", UserId = User, MediaTypes = new[] { MediaType.Audio } };
        Assert.False(OdyseeSearchProvider.IsEligible(q, IsChannel));
    }

    [Fact]
    public void ExcludedVideo_IsNotEligible()
    {
        var q = new SearchProviderQuery { SearchTerm = "ody: linux", UserId = User, ExcludeItemTypes = new[] { BaseItemKind.Video } };
        Assert.False(OdyseeSearchProvider.IsEligible(q, IsChannel));
    }

    [Fact]
    public void NoUser_OrShortTerm_OrOtherParent_IsNotEligible()
    {
        Assert.False(OdyseeSearchProvider.IsEligible(new SearchProviderQuery { SearchTerm = "ody: linux" }, IsChannel));
        Assert.False(OdyseeSearchProvider.IsEligible(new SearchProviderQuery { SearchTerm = "ody: li", UserId = User }, IsChannel));
        Assert.False(OdyseeSearchProvider.IsEligible(new SearchProviderQuery { SearchTerm = "ody: linux", UserId = User, ParentId = Guid.NewGuid() }, IsChannel));
        Assert.True(OdyseeSearchProvider.IsEligible(new SearchProviderQuery { SearchTerm = "ody: linux", UserId = User, ParentId = ChannelId }, IsChannel));
    }
}
