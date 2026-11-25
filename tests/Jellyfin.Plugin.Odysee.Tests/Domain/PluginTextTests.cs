using System;
using System.Linq;
using Jellyfin.Plugin.Odysee.Catalog;
using Jellyfin.Plugin.Odysee.Domain;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Domain;

/// <summary>v0.3.0: English and French dictionaries of the plugin texts.</summary>
public sealed class PluginTextTests
{
    [Fact]
    public void EveryLanguage_HasEveryKey_NonEmpty()
    {
        foreach (var language in PluginText.Languages)
        {
            var texts = PluginText.All(language);
            foreach (var key in Enum.GetValues<TextKey>())
            {
                Assert.True(texts.TryGetValue(key, out var text) && !string.IsNullOrWhiteSpace(text), language + " is missing " + key);
            }

            Assert.Equal(Enum.GetValues<TextKey>().Length, texts.Count);
        }
    }

    [Fact]
    public void Languages_AreDistinct_AndEnglishIsTheDefault()
    {
        Assert.Equal(new[] { "en", "fr" }, PluginText.Languages);
        Assert.Equal("Trending", PluginText.Get(null, TextKey.FolderTrending));
        Assert.Equal("Trending", PluginText.Get("de", TextKey.FolderTrending));
        Assert.Equal("Tendances", PluginText.Get(" FR ", TextKey.FolderTrending));

        // Folder names differ per language (a relabel can always tell them apart).
        var keys = Enum.GetValues<TextKey>();
        Assert.All(keys, k => Assert.NotEqual(PluginText.Get("en", k), PluginText.Get("fr", k)));
    }

    [Fact]
    public void FolderKeys_NeverDependOnTheLanguage()
    {
        foreach (var folder in Enum.GetValues<PrivateFolder>())
        {
            Assert.NotEqual(OdyseeChannel.FolderName(folder, "en"), OdyseeChannel.FolderName(folder, "fr"));
            Assert.DoesNotContain(PluginText.Languages, l => OdyseeChannel.FolderKey(folder) == OdyseeChannel.FolderName(folder, l));
        }

        Assert.Equal(new[] { "subscriptions", "creators", "trending", "recent", "search", "kept" }, Enum.GetValues<PrivateFolder>().Select(OdyseeChannel.FolderKey));
    }
}
