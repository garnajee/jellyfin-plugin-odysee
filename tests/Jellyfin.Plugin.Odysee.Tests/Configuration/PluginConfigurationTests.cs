using System;
using System.Reflection;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Odysee.Configuration;
using Jellyfin.Plugin.Odysee.Domain;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Configuration;

public class PluginConfigurationTests
{
    private static readonly Regex _secretName = new(
        "secret|password|passwd|token|key|credential|cookie|signature|hmac|salt|bearer|auth|private",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    [Fact]
    public void Configuration_HasNoSecretProperty()
    {
        // Audit F6, ADR-006 §2: the configuration is returned to any administrator by /Plugins/{id}/Configuration.
        var properties = typeof(PluginConfiguration).GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static);
        Assert.NotEmpty(properties);
        foreach (var property in properties)
        {
            Assert.False(_secretName.IsMatch(property.Name), "Suspicious property: " + property.Name);
            Assert.NotEqual(typeof(byte[]), property.PropertyType);
        }

        var fields = typeof(PluginConfiguration).GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.All(fields, f => Assert.False(_secretName.IsMatch(f.Name), "Champ suspect : " + f.Name));
    }

    [Fact]
    public void PrototypeSecretSettings_AreGone()
    {
        Assert.Null(typeof(PluginConfiguration).GetProperty("PlayTokenSecret"));
        Assert.Null(typeof(PluginConfiguration).GetProperty("PlayTokenLifetimeHours"));
    }

    [Fact]
    public void Defaults_FollowArbitrations()
    {
        var configuration = new PluginConfiguration();
        Assert.True(configuration.ShowRestrictedAsUnavailable); // A5
        Assert.Equal(0, configuration.ItemRatingVersion);
    }

    [Fact]
    public void RatingSetting_IsGone()
    {
        // A4 revoked by the user (2026-11-25): no rating setting, no default rating anywhere.
        Assert.Null(typeof(PluginConfiguration).GetProperty("OfficialRating"));
        Assert.Null(typeof(PluginConfiguration).GetField("DefaultOfficialRating"));
        Assert.Null(typeof(ContentPolicy).GetField("DefaultOfficialRating"));
        Assert.Null(typeof(IOdyseeSettings).GetProperty("OfficialRating"));
    }

    [Fact]
    public void Validator_TrimsValues_AndSetsVersion()
    {
        var configuration = new PluginConfiguration { PlaybackPathMode = " pathapikey ", SourceModelVersion = -3 };
        ConfigurationValidator.Normalize(configuration);
        Assert.Equal("PathApiKey", configuration.PlaybackPathMode);
        Assert.Equal(0, configuration.SourceModelVersion);
        Assert.Equal(PluginConfiguration.CurrentConfigVersion, configuration.ConfigVersion);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Redirect")]
    public void Validator_UnknownPlaybackMode_FallsBackToFlags(string? mode)
    {
        var configuration = new PluginConfiguration { PlaybackPathMode = mode! };
        var corrected = ConfigurationValidator.Normalize(configuration);
        Assert.Equal("Flags", configuration.PlaybackPathMode);
        Assert.Contains(nameof(PluginConfiguration.PlaybackPathMode), corrected);
    }

    [Theory]
    [InlineData(600, 500)]
    [InlineData(10, 50)]
    [InlineData(-5, 50)]
    [InlineData(250, 250)]
    public void Validator_ClampsDiskCache(int requested, int expected)
    {
        var configuration = new PluginConfiguration { DiskCacheMaxMegabytes = requested };
        var corrected = ConfigurationValidator.Normalize(configuration);
        Assert.Equal(expected, configuration.DiskCacheMaxMegabytes);
        Assert.Equal(requested != expected, System.Linq.Enumerable.Contains(corrected, nameof(PluginConfiguration.DiskCacheMaxMegabytes)));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(61, 60)]
    [InlineData(15, 15)]
    public void Validator_ClampsThumbnailMinutes(int requested, int expected)
    {
        var configuration = new PluginConfiguration { ThumbnailCacheMinutes = requested };
        ConfigurationValidator.Normalize(configuration);
        Assert.Equal(expected, configuration.ThumbnailCacheMinutes);
        Assert.Equal(TimeSpan.FromMinutes(expected), new PluginOdyseeSettings(new StubAccessor(configuration)).ThumbnailTtl);
    }

    [Fact]
    public void Validator_ClampsRateSettings_AndKeepsRssCapAtOrAboveBudget()
    {
        var configuration = new PluginConfiguration
        {
            GlobalNewClaimsPerWindow = 99,
            RateWindowSeconds = 1,
            MaxRelaysGlobal = 0,
            GlobalRssResolutionsPerWindow = 2,
            RelayLeaseMaxMinutes = 100000,
        };
        ConfigurationValidator.Normalize(configuration);
        Assert.Equal(10, configuration.GlobalNewClaimsPerWindow);
        Assert.Equal(30, configuration.RateWindowSeconds);
        Assert.Equal(1, configuration.MaxRelaysGlobal);
        Assert.Equal(10, configuration.GlobalRssResolutionsPerWindow);
        Assert.Equal(720, configuration.RelayLeaseMaxMinutes);
    }

    [Fact]
    public void Defaults_AreInsideTheirBounds_AndNothingIsCorrected()
    {
        var configuration = new PluginConfiguration();
        Assert.True(configuration.Enabled);
        Assert.False(configuration.RefuseUnverifiedCodec);
        Assert.Empty(ConfigurationValidator.Normalize(configuration));
    }

    [Fact]
    public void LegacyXml_WithSecret_IsReadWithoutIt_AndNotWrittenBack()
    {
        // The old field is ignored on read, hence absent on the first save (ConfigVersion migration).
        const string legacy = "<?xml version=\"1.0\"?><PluginConfiguration xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\"><AssumedVideoCodec>h264</AssumedVideoCodec><PlayTokenSecret>SECRETVALUE</PlayTokenSecret><PlayTokenLifetimeHours>8</PlayTokenLifetimeHours></PluginConfiguration>";
        var serializer = new System.Xml.Serialization.XmlSerializer(typeof(PluginConfiguration));
        using var text = new System.IO.StringReader(legacy);
        using var reader = System.Xml.XmlReader.Create(text, new System.Xml.XmlReaderSettings { DtdProcessing = System.Xml.DtdProcessing.Prohibit, XmlResolver = null });
        var configuration = (PluginConfiguration)serializer.Deserialize(reader)!;
        Assert.Equal(0, configuration.ConfigVersion);
        ConfigurationValidator.Normalize(configuration);

        using var writer = new System.IO.StringWriter();
        serializer.Serialize(writer, configuration);
        Assert.DoesNotContain("SECRETVALUE", writer.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("PlayToken", writer.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("AssumedVideoCodec", writer.ToString(), StringComparison.Ordinal);
        Assert.Contains("<ConfigVersion>1</ConfigVersion>", writer.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void V03Settings_SurviveTheXmlRoundTrip_AndTheFormerRatingIsIgnored()
    {
        var id = Guid.Parse("0f0e0d0c-0b0a-4908-8706-050403020100");
        var configuration = new PluginConfiguration { Language = "fr", DisabledUserIds = new[] { id }, ItemRatingVersion = 1, ItemTextLanguage = "fr" };
        var serializer = new System.Xml.Serialization.XmlSerializer(typeof(PluginConfiguration));
        using var writer = new System.IO.StringWriter();
        serializer.Serialize(writer, configuration);
        var xml = writer.ToString().Replace("<ConfigVersion>", "<OfficialRating>PG-13</OfficialRating><ConfigVersion>", StringComparison.Ordinal);

        using var text = new System.IO.StringReader(xml);
        using var reader = System.Xml.XmlReader.Create(text, new System.Xml.XmlReaderSettings { DtdProcessing = System.Xml.DtdProcessing.Prohibit, XmlResolver = null });
        var read = (PluginConfiguration)serializer.Deserialize(reader)!;
        Assert.Equal("fr", read.Language);
        Assert.Equal(new[] { id }, read.DisabledUserIds);
        Assert.Equal(1, read.ItemRatingVersion);
        Assert.Equal("fr", read.ItemTextLanguage);
    }

    [Fact]
    public void GenericSave_NeverChangesPluginManagedFields_NorTheDisabledUsers()
    {
        var current = new PluginConfiguration
        {
            IdentityCheckValue = "0123456789abcdef",
            SourceModelVersion = 1,
            UserChannelMigrationVersion = 1,
            ItemRatingVersion = 1,
            ItemTextLanguage = "en",
            DisabledUserIds = new[] { Guid.NewGuid() },
        };
        var incoming = new PluginConfiguration { Language = "fr", DisabledUserIds = new[] { Guid.NewGuid(), Guid.NewGuid() }, ItemTextLanguage = "fr" };

        Plugin.KeepPluginManagedFields(incoming, current);

        Assert.Same(current.DisabledUserIds, incoming.DisabledUserIds); // no disable without the purge confirmation endpoint
        Assert.Equal("0123456789abcdef", incoming.IdentityCheckValue);
        Assert.Equal(1, incoming.ItemRatingVersion);
        Assert.Equal("en", incoming.ItemTextLanguage);
        Assert.Equal("fr", incoming.Language); // an ordinary setting
    }

    [Fact]
    public void LanguageEpoch_IsNeverTakenFromARequest_AndGrowsAtEachLanguageChange()
    {
        var current = new PluginConfiguration { Language = "en", LanguageEpoch = 4 };

        var forged = new PluginConfiguration { Language = "en", LanguageEpoch = 99 };
        Plugin.KeepPluginManagedFields(forged, current);
        Assert.Equal(4, forged.LanguageEpoch); // same language: unchanged, the forged value is ignored

        var sameAfterNormalization = new PluginConfiguration { Language = "xx", LanguageEpoch = 0 };
        Plugin.KeepPluginManagedFields(sameAfterNormalization, current);
        Assert.Equal(4, sameAfterNormalization.LanguageEpoch); // "xx" is normalized to "en": no change

        // en -> fr -> en within the 3 h cache lifetime: three distinct epochs, hence three distinct DataVersions.
        var settings = new PluginOdyseeSettings(new StubAccessor(current));
        var versions = new System.Collections.Generic.List<int> { settings.LanguageEpoch };
        foreach (var language in new[] { "fr", "en" })
        {
            var incoming = new PluginConfiguration { Language = language, LanguageEpoch = 0 };
            Plugin.KeepPluginManagedFields(incoming, current);
            current.Language = incoming.Language;
            current.LanguageEpoch = incoming.LanguageEpoch;
            versions.Add(settings.LanguageEpoch);
        }

        Assert.Equal(new[] { 4, 5, 6 }, versions);
    }

    [Fact]
    public void Settings_ReadFromAccessor()
    {
        var accessor = new StubAccessor(new PluginConfiguration { ShowRestrictedAsUnavailable = false });
        var settings = new PluginOdyseeSettings(accessor);
        Assert.False(settings.ShowRestrictedAsUnavailable);
    }

    [Fact]
    public void Accessor_OutsideServer_ReturnsDefaults()
        => Assert.True(new PluginConfigurationAccessor().Current.ShowRestrictedAsUnavailable);

    private sealed class StubAccessor : IPluginConfigurationAccessor
    {
        public StubAccessor(PluginConfiguration current) => Current = current;

        public PluginConfiguration Current { get; }

        public void SetIdentityCheckValue(string value) => Current.IdentityCheckValue = value;

        public void AcceptIdentityReset(string value) => Current.IdentityResetAcceptedValue = value;

        public void SetUserChannelMigrationVersion(int version) => Current.UserChannelMigrationVersion = version;

        public void SetItemRatingVersion(int version) => Current.ItemRatingVersion = version;

        public void SetItemTextLanguage(string language) => Current.ItemTextLanguage = language;

        public void SetDisabledUserIds(System.Collections.Generic.IReadOnlyCollection<Guid> userIds) => Current.DisabledUserIds = System.Linq.Enumerable.ToArray(userIds);
    }

    [Theory]
    [InlineData(null, "ody:")]
    [InlineData("", "ody:")]
    [InlineData(" yt: ", "yt:")]
    [InlineData("ODY:", "ODY:")]
    [InlineData("o", "ody:")]
    [InlineData("toolongprefix", "ody:")]
    [InlineData("::", "ody:")]
    [InlineData("o d:", "ody:")]
    [InlineData("é:", "ody:")]
    public void Validator_BoundsTheSearchPrefix(string? prefix, string expected)
    {
        var configuration = new PluginConfiguration { SearchPrefix = prefix! };
        ConfigurationValidator.Normalize(configuration);
        Assert.Equal(expected, configuration.SearchPrefix);
        Assert.True(new PluginConfiguration().OdyseeSearchEnabled);
        Assert.Equal("ody:", new PluginConfiguration().SearchPrefix);
    }

    [Theory]
    [InlineData(null, "ody-chan:")]
    [InlineData("", "ody-chan:")]
    [InlineData(" chan: ", "chan:")]
    [InlineData("ODY-CHAN:", "ODY-CHAN:")]
    [InlineData("c-", "c-")]
    [InlineData("--", "ody-chan:")]
    [InlineData("toolongprefix", "ody-chan:")]
    [InlineData("twelve-char:", "twelve-char:")]
    [InlineData("o c:", "ody-chan:")]
    [InlineData("ç:", "ody-chan:")]
    public void Validator_BoundsTheChannelSearchPrefix(string? prefix, string expected)
    {
        var configuration = new PluginConfiguration { ChannelSearchPrefix = prefix! };
        ConfigurationValidator.Normalize(configuration);
        Assert.Equal(expected, configuration.ChannelSearchPrefix);
        Assert.Equal("ody:", configuration.SearchPrefix);
        Assert.Equal("ody-chan:", new PluginConfiguration().ChannelSearchPrefix);
    }

    [Theory]
    [InlineData("ody:", "ody:", "ody:", "ody-chan:")] // equal
    [InlineData("ody:", "ODY:", "ody:", "ody-chan:")] // equal, case-insensitive
    [InlineData("ody:", "ody:c", "ody:", "ody-chan:")] // the channel prefix starts with the general one
    [InlineData("ody:x", "ODY:", "ody:x", "ody-chan:")] // the general prefix starts with the channel one
    [InlineData("ody-chan", "ody-chan:", "ody:", "ody-chan:")] // the default channel prefix conflicts too: both reset
    [InlineData("ody-", "ody-chan:", "ody:", "ody-chan:")]
    [InlineData("ody-", "c:", "ody-", "c:")] // compatible: kept
    [InlineData("yt:", "ytc:", "yt:", "ytc:")] // "ytc:" does not start with "yt:"
    public void Validator_KeepsTheTwoPrefixesDistinct_AndNeverPrefixOfEachOther(string search, string channel, string expectedSearch, string expectedChannel)
    {
        var configuration = new PluginConfiguration { SearchPrefix = search, ChannelSearchPrefix = channel };
        ConfigurationValidator.Normalize(configuration);
        Assert.Equal(expectedSearch, configuration.SearchPrefix);
        Assert.Equal(expectedChannel, configuration.ChannelSearchPrefix);
        Assert.True(ConfigurationValidator.ArePrefixesCompatible(configuration.SearchPrefix, configuration.ChannelSearchPrefix));

        // The settings apply the same rules to a hand-edited file (never two overlapping prefixes).
        var settings = new PluginOdyseeSettings(new StubAccessor(new PluginConfiguration { SearchPrefix = search, ChannelSearchPrefix = channel }));
        Assert.Equal(expectedSearch, settings.SearchPrefix);
        Assert.Equal(expectedChannel, settings.ChannelSearchPrefix);
    }

    [Fact]
    public void Validator_ReportsTheCorrectedPrefixes_ByNameOnly()
    {
        var configuration = new PluginConfiguration { SearchPrefix = "ody:", ChannelSearchPrefix = "ody:" };
        var corrected = ConfigurationValidator.Normalize(configuration);
        Assert.Contains(nameof(PluginConfiguration.ChannelSearchPrefix), corrected);
        Assert.DoesNotContain(nameof(PluginConfiguration.SearchPrefix), corrected);
        Assert.Empty(ConfigurationValidator.Normalize(new PluginConfiguration()));
    }

    [Fact]
    public void TrendingAndRecent_AreShownByDefault()
    {
        var configuration = new PluginConfiguration();
        Assert.True(configuration.ShowTrending);
        Assert.True(configuration.ShowRecent);
        var settings = new PluginOdyseeSettings(new StubAccessor(new PluginConfiguration { ShowTrending = false, ShowRecent = false, FolderEpoch = 3 }));
        Assert.False(settings.ShowTrending);
        Assert.False(settings.ShowRecent);
        Assert.Equal(3, settings.FolderEpoch);
    }

    [Fact]
    public void FolderEpoch_IsNeverTakenFromARequest_AndGrowsWhenTrendingOrRecentChanges()
    {
        var current = new PluginConfiguration { FolderEpoch = 2 };

        var forged = new PluginConfiguration { FolderEpoch = 99 };
        Plugin.KeepPluginManagedFields(forged, current);
        Assert.Equal(2, forged.FolderEpoch); // nothing changed: the forged value is ignored

        var epochs = new System.Collections.Generic.List<int>();
        foreach (var (trending, recent) in new[] { (false, true), (false, false), (true, true), (true, true) })
        {
            var incoming = new PluginConfiguration { ShowTrending = trending, ShowRecent = recent, FolderEpoch = 0 };
            Plugin.KeepPluginManagedFields(incoming, current);
            current.ShowTrending = incoming.ShowTrending;
            current.ShowRecent = incoming.ShowRecent;
            current.FolderEpoch = incoming.FolderEpoch;
            epochs.Add(current.FolderEpoch);
        }

        Assert.Equal(new[] { 3, 4, 5, 5 }, epochs); // the last save changes nothing: same epoch

        var overflow = new PluginConfiguration { ShowTrending = false };
        Plugin.KeepPluginManagedFields(overflow, new PluginConfiguration { FolderEpoch = int.MaxValue });
        Assert.Equal(1, overflow.FolderEpoch);
    }

    [Theory]
    [InlineData(null, "en", true)]
    [InlineData("", "en", true)]
    [InlineData("en", "en", false)]
    [InlineData(" FR ", "fr", false)]
    [InlineData("de", "en", true)]
    public void Validator_BoundsTheLanguage(string? language, string expected, bool corrected)
    {
        var configuration = new PluginConfiguration { Language = language! };
        var names = ConfigurationValidator.Normalize(configuration);
        Assert.Equal(expected, configuration.Language);
        Assert.Equal(corrected, System.Linq.Enumerable.Contains(names, nameof(PluginConfiguration.Language)));
        Assert.Equal("en", new PluginConfiguration().Language);
        Assert.Equal(expected, new PluginOdyseeSettings(new StubAccessor(new PluginConfiguration { Language = language! })).Language);
    }

    [Fact]
    public void SupportedLanguages_MatchTheDictionaries()
        => Assert.Equal(PluginText.Languages, ConfigurationValidator.SupportedLanguages);
}
