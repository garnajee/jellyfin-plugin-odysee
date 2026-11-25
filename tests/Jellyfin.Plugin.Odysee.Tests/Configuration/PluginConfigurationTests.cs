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
        // Audit F6, ADR-006 §2 : la configuration est renvoyée à tout administrateur par /Plugins/{id}/Configuration.
        var properties = typeof(PluginConfiguration).GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static);
        Assert.NotEmpty(properties);
        foreach (var property in properties)
        {
            Assert.False(_secretName.IsMatch(property.Name), "Propriété suspecte : " + property.Name);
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
        // L'ancien champ est ignoré à la lecture, donc absent à la première sauvegarde (migration ConfigVersion).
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
