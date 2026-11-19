// PROTOTYPE phase 0
using System;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Odysee.Search;
using MediaBrowser.Controller.Library;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests;

public class SearchProviderTests
{
    private static readonly Guid ChannelId = Guid.NewGuid();
    private static readonly Guid User = Guid.NewGuid();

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
            SearchTerm = "linux",
            UserId = User,
            MediaTypes = new[] { MediaType.Video },
            ExcludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Episode, BaseItemKind.TvChannel },
        };
        Assert.True(OdyseeSearchProvider.IsEligible(q, ChannelId));
    }

    [Fact]
    public void UntypedQuery_IsEligible()
        => Assert.True(OdyseeSearchProvider.IsEligible(new SearchProviderQuery { SearchTerm = "linux", UserId = User }, ChannelId));

    [Theory]
    [InlineData(BaseItemKind.Movie)]
    [InlineData(BaseItemKind.MusicAlbum)]
    [InlineData(BaseItemKind.Series)]
    public void OtherRows_AreNotEligible(BaseItemKind kind)
    {
        var q = new SearchProviderQuery { SearchTerm = "linux", UserId = User, IncludeItemTypes = new[] { kind } };
        Assert.False(OdyseeSearchProvider.IsEligible(q, ChannelId));
    }

    [Fact]
    public void AudioMedia_IsNotEligible()
    {
        var q = new SearchProviderQuery { SearchTerm = "linux", UserId = User, MediaTypes = new[] { MediaType.Audio } };
        Assert.False(OdyseeSearchProvider.IsEligible(q, ChannelId));
    }

    [Fact]
    public void ExcludedVideo_IsNotEligible()
    {
        var q = new SearchProviderQuery { SearchTerm = "linux", UserId = User, ExcludeItemTypes = new[] { BaseItemKind.Video } };
        Assert.False(OdyseeSearchProvider.IsEligible(q, ChannelId));
    }

    [Fact]
    public void NoUser_OrShortTerm_OrOtherParent_IsNotEligible()
    {
        Assert.False(OdyseeSearchProvider.IsEligible(new SearchProviderQuery { SearchTerm = "linux" }, ChannelId));
        Assert.False(OdyseeSearchProvider.IsEligible(new SearchProviderQuery { SearchTerm = "li", UserId = User }, ChannelId));
        Assert.False(OdyseeSearchProvider.IsEligible(new SearchProviderQuery { SearchTerm = "linux", UserId = User, ParentId = Guid.NewGuid() }, ChannelId));
        Assert.True(OdyseeSearchProvider.IsEligible(new SearchProviderQuery { SearchTerm = "linux", UserId = User, ParentId = ChannelId }, ChannelId));
    }
}
