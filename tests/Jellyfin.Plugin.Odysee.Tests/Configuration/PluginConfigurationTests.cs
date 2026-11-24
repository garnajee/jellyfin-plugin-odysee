using System;
using System.Reflection;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Odysee.Catalog;
using Jellyfin.Plugin.Odysee.Configuration;
using Jellyfin.Plugin.Odysee.Domain;
using MediaBrowser.Controller.Channels;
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
        Assert.Equal("PG-13", configuration.OfficialRating); // A4
        Assert.True(configuration.ShowRestrictedAsUnavailable); // A5
        Assert.Equal(ContentPolicy.DefaultOfficialRating, PluginConfiguration.DefaultOfficialRating);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("PG\n13")]
    [InlineData("0123456789012345678901234567890123456789")]
    public void Validator_ResetsInvalidRating(string? rating)
    {
        var configuration = new PluginConfiguration { OfficialRating = rating! };
        var corrected = ConfigurationValidator.Normalize(configuration);
        Assert.Equal("PG-13", configuration.OfficialRating);
        Assert.Contains(nameof(PluginConfiguration.OfficialRating), corrected);
    }

    [Fact]
    public void Validator_TrimsValues_AndSetsVersion()
    {
        var configuration = new PluginConfiguration { OfficialRating = "  R  ", PlaybackPathMode = " pathapikey ", SourceModelVersion = -3 };
        ConfigurationValidator.Normalize(configuration);
        Assert.Equal("R", configuration.OfficialRating);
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

    [Theory]
    [InlineData("PG-13", ChannelParentalRating.UsPG13)]
    [InlineData("pg-13", ChannelParentalRating.UsPG13)]
    [InlineData("G", ChannelParentalRating.GeneralAudience)]
    [InlineData("PG", ChannelParentalRating.UsPG)]
    [InlineData("R", ChannelParentalRating.UsR)]
    [InlineData("NC-17", ChannelParentalRating.Adult)]
    [InlineData("FSK-12", ChannelParentalRating.UsPG13)]
    [InlineData(null, ChannelParentalRating.UsPG13)]
    public void ChannelRating_FollowsItemRating(string? rating, ChannelParentalRating expected)
        => Assert.Equal(expected, OdyseeChannel.MapParentalRating(rating));

    [Fact]
    public void Settings_ReadFromAccessor()
    {
        var accessor = new StubAccessor(new PluginConfiguration { OfficialRating = "R", ShowRestrictedAsUnavailable = false });
        var settings = new PluginOdyseeSettings(accessor);
        Assert.Equal("R", settings.OfficialRating);
        Assert.False(settings.ShowRestrictedAsUnavailable);
    }

    [Fact]
    public void Accessor_OutsideServer_ReturnsDefaults()
        => Assert.Equal("PG-13", new PluginConfigurationAccessor().Current.OfficialRating);

    private sealed class StubAccessor : IPluginConfigurationAccessor
    {
        public StubAccessor(PluginConfiguration current) => Current = current;

        public PluginConfiguration Current { get; }

        public void SetIdentityCheckValue(string value) => Current.IdentityCheckValue = value;

        public void AcceptIdentityReset(string value) => Current.IdentityResetAcceptedValue = value;

        public void SetUserChannelMigrationVersion(int version) => Current.UserChannelMigrationVersion = version;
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
}
