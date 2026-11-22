using System.Linq;
using System.Reflection;
using Jellyfin.Plugin.Odysee.Domain;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Domain;

public class TagNormalizerTests
{
    [Theory]
    [InlineData("nsfw", "nsfw")]
    [InlineData("NSFW", "nsfw")]
    [InlineData("ns\u200Bfw", "nsfw")] // U+200B ZERO WIDTH SPACE (Cf)
    [InlineData("ns\u200C\u200Dfw", "nsfw")] // ZWNJ, ZWJ
    [InlineData("\uFEFFnsfw", "nsfw")] // BOM
    [InlineData("ns\u00ADfw", "nsfw")] // trait d'union conditionnel
    [InlineData("ns\u2060fw", "nsfw")] // WORD JOINER
    [InlineData("nsfw\U000E0041\U000E007F", "nsfw")] // caractères « tag » hors du plan de base
    [InlineData("ＮＳＦＷ", "nsfw")] // pleine largeur (NFKC)
    [InlineData("c：members-only", "c:members-only")] // deux-points pleine largeur
    [InlineData("c:mem\u200Bbers-only", "c:members-only")]
    [InlineData("  c:unlisted  ", "c:unlisted")]
    [InlineData("big   boobs", "big boobs")]
    [InlineData("big\tboobs", "big boobs")]
    [InlineData("big\u00A0boobs", "big boobs")] // espace insécable
    [InlineData("big\u2003boobs", "big boobs")] // espace cadratin
    [InlineData("big\u200B \u200Bboobs", "big boobs")]
    [InlineData("a\u0001b", "ab")] // contrôle (Cc)
    [InlineData("ﬁlm", "film")] // ligature
    [InlineData("Ⅻ", "xii")]
    [InlineData("nsf\u034Fw", "nsfw")] // COMBINING GRAPHEME JOINER (Mn, ignorable par défaut)
    [InlineData("nsfw\uFE0F", "nsfw")] // sélecteur de variante (Mn)
    [InlineData("nsfw\U000E0100", "nsfw")] // sélecteur de variante supplémentaire
    [InlineData("nsfw\u3164", "nsfw")] // HANGUL FILLER (Lo, ramené à U+1160 par NFKC)
    [InlineData("ns\uFFA0fw", "nsfw")] // HALFWIDTH HANGUL FILLER
    [InlineData("ns\u115Ffw", "nsfw")]
    [InlineData("ns\u17B4fw", "nsfw")]
    [InlineData("ns\u180Bfw", "nsfw")]
    [InlineData("ns\u061Cfw", "nsfw")]
    [InlineData("c:mem\u034Fbers-only", "c:members-only")]
    [InlineData("", "")]
    [InlineData("\u200B", "")]
    [InlineData("   ", "")]
    public void Normalize_ProducesComparableForm(string raw, string expected)
    {
        Assert.True(TagNormalizer.TryNormalize(raw, out var normalized));
        Assert.Equal(expected, normalized);
    }

    [Fact]
    public void Null_IsEmpty()
    {
        Assert.True(TagNormalizer.TryNormalize(null, out var normalized));
        Assert.Equal(string.Empty, normalized);
    }

    [Theory]
    [InlineData("nsfw\uD800")] // demi-paire haute isolée
    [InlineData("\uDC00nsfw")] // demi-paire basse isolée
    public void LoneSurrogate_IsUnreadable_AndDoesNotThrow(string raw)
    {
        Assert.False(TagNormalizer.TryNormalize(raw, out var normalized));
        Assert.Equal(string.Empty, normalized);
        Assert.Null(TagNormalizer.Normalize(raw));
    }

    [Fact]
    public void Normalize_IsIdempotent()
    {
        foreach (var raw in new[] { "ＮＳＦＷ", "c：mem\u200Bbers-only", "big\u00A0\u00A0Boobs", "Ⅻ" })
        {
            var once = TagNormalizer.Normalize(raw)!;
            Assert.Equal(once, TagNormalizer.Normalize(once));
        }
    }
}

public class ContentPolicyTests
{
    [Fact]
    public void MatureTags_MatchOdyseeFrontendList()
    {
        // OdyseeTeam/odysee-frontend ui/constants/tags.ts MATURE_TAGS, commit b092a747.
        string[] expected =
        [
            "porn", "porno", "nsfw", "mature", "xxx", "sex", "creampie", "blowjob", "handjob", "boobs", "big boobs",
            "big dick", "pussy", "cumshot", "anal", "hard fucking", "ass", "fuck", "hentai",
        ];
        Assert.Equal(expected.OrderBy(t => t, System.StringComparer.Ordinal), ContentPolicy.MatureTags.Order(System.StringComparer.Ordinal));
    }

    [Fact]
    public void MatureTags_AreAlreadyNormalized()
    {
        foreach (var tag in ContentPolicy.MatureTags)
        {
            Assert.Equal(tag, TagNormalizer.Normalize(tag));
        }
    }

    [Fact]
    public void CatalogExcludedTags_ContainControlAndMatureTags()
    {
        foreach (var tag in new[] { "c:members-only", "c:purchase", "c:rental", "c:unlisted", "c:private" })
        {
            Assert.Contains(tag, ContentPolicy.CatalogExcludedTags);
        }

        Assert.All(ContentPolicy.MatureTags, t => Assert.Contains(t, ContentPolicy.CatalogExcludedTags));
    }

    [Fact]
    public void DefaultOfficialRating_IsPg13()
        => Assert.Equal("PG-13", ContentPolicy.DefaultOfficialRating); // arbitrage A4, docs/decisions.md
}

public class VerifiedFreeClaimShapeTests
{
    [Fact]
    public void HasNoPublicConstructor()
        => Assert.Empty(typeof(VerifiedFreeClaim).GetConstructors(BindingFlags.Public | BindingFlags.Instance));

    [Fact]
    public void IsSealed_AndNotARecord()
    {
        Assert.True(typeof(VerifiedFreeClaim).IsSealed);
        Assert.Null(typeof(VerifiedFreeClaim).GetMethod("<Clone>$", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance));
    }

    [Fact]
    public void HasNoSetters()
    {
        foreach (var property in typeof(VerifiedFreeClaim).GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
        {
            Assert.Null(property.SetMethod);
        }
    }

    [Fact]
    public void DecisionHasNoPublicConstructor()
        => Assert.Empty(typeof(ClaimAccessDecision).GetConstructors(BindingFlags.Public | BindingFlags.Instance));
}
