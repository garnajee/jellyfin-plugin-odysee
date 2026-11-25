using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Jellyfin.Plugin.Odysee.Catalog;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions.Models;
using MediaBrowser.Controller.Channels;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Catalog;

/// <summary>
/// ADR-002 §6 bis (RS-F1, RS-F7), ADR-005 §1 : aucune URL d'éditeur dans un champ produit, description en texte brut,
/// éléments indisponibles sans source.
/// </summary>
public class ClaimMapperPublisherTextTests
{
    private const string Trap = "piege.invalid";
    private const string TrapUrl = "https://" + Trap + "/x?a=1";
    private static readonly string ExternalId = ItemIdentity.ComputeItemExternalId(TestKeys.Sequential(), Claims.FreeId);

    /// <summary>Seule exception : la description, convertie en texte brut où l'URL n'est qu'un texte non cliquable (§6 bis).</summary>
    private static readonly (Type Type, string Property)[] _allowed = [(typeof(ChannelItemInfo), nameof(ChannelItemInfo.Overview))];

    private static OdyseeClaim Hostile()
    {
        var claim = Claims.Free();
        claim.Value!.Title = "Titre " + TrapUrl;
        claim.Value.Description = "Voir [ici](" + TrapUrl + ") ![img](" + TrapUrl + ") <a href=\"" + TrapUrl + "\">x</a> " + TrapUrl;
        claim.Value.Thumbnail!.Url = TrapUrl + "/thumb.png";
        claim.Value.Tags = new List<string> { "ok", TrapUrl, "avant " + TrapUrl + " après", "c:disable-comments" };
        claim.SigningChannel = new SigningChannel
        {
            ClaimId = "8",
            Name = "@" + TrapUrl,
            Value = new SigningChannelValue { Title = "Chaîne " + TrapUrl },
        };
        return claim;
    }

    private static List<string> FindTrap(object? root)
    {
        var hits = new List<string>();
        Walk(root, "$", hits, new HashSet<object>(ReferenceEqualityComparer.Instance), 0);
        return hits;
    }

    private static void Walk(object? node, string path, List<string> hits, HashSet<object> seen, int depth)
    {
        if (node is null || depth > 6)
        {
            return;
        }

        if (node is string text)
        {
            if (text.Contains(Trap, StringComparison.OrdinalIgnoreCase))
            {
                hits.Add(path);
            }

            return;
        }

        var type = node.GetType();
        if (type.IsPrimitive || type.IsEnum || node is DateTime or DateTimeOffset or TimeSpan or Guid or decimal)
        {
            return;
        }

        if (!seen.Add(node))
        {
            return;
        }

        if (node is IDictionary dictionary)
        {
            foreach (DictionaryEntry entry in dictionary)
            {
                Walk(entry.Key, path + "{key}", hits, seen, depth + 1);
                Walk(entry.Value, path + "[" + entry.Key + "]", hits, seen, depth + 1);
            }

            return;
        }

        if (node is IEnumerable sequence)
        {
            var index = 0;
            foreach (var element in sequence)
            {
                Walk(element, path + "[" + index++ + "]", hits, seen, depth + 1);
            }

            return;
        }

        if (type.Namespace?.StartsWith("MediaBrowser.", StringComparison.Ordinal) != true)
        {
            return;
        }

        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.GetIndexParameters().Length == 0))
        {
            if (_allowed.Any(a => a.Type == type && a.Property == property.Name))
            {
                continue;
            }

            object? child;
            try
            {
                child = property.GetValue(node);
            }
            catch (TargetInvocationException)
            {
                continue;
            }

            Walk(child, path + "." + property.Name, hits, seen, depth + 1);
        }
    }

    [Fact]
    public void Walker_FindsATrapPlantedInAnyStringProperty_Control()
    {
        var item = ClaimMapper.ToChannelItem(Claims.Free(), ExternalId);
        Assert.Empty(FindTrap(item));
        item.MediaSources.Add(new MediaBrowser.Model.Dto.MediaSourceInfo { MediaStreams = new[] { new MediaBrowser.Model.Entities.MediaStream { Language = TrapUrl } } });
        item.Tags.Add("x " + TrapUrl);
        item.ProviderIds["Other"] = TrapUrl;
        var hits = FindTrap(item);
        Assert.Contains(hits, h => h.Contains("Language", StringComparison.Ordinal));
        Assert.Contains(hits, h => h.Contains("Tags", StringComparison.Ordinal));
        Assert.Contains(hits, h => h.Contains("[Other]", StringComparison.Ordinal));
    }

    [Fact]
    public void Playable_NoStringPropertyContainsAPublisherUrl_ExceptTheOverview()
    {
        var item = ClaimMapper.ToChannelItem(Hostile(), ExternalId, includeStudios: true);
        Assert.Empty(FindTrap(item));
        Assert.True(string.IsNullOrEmpty(item.ImageUrl));
        Assert.Empty(item.People);
    }

    [Fact]
    public void Unavailable_NoStringPropertyContainsAPublisherUrl_ExceptTheOverview()
    {
        var claim = Hostile();
        claim.Value!.Tags!.Add("c:purchase:3");
        var item = ClaimMapper.ToChannelItem(claim, ExternalId, unavailableReason: ClaimAccessReason.Purchase, includeStudios: true);
        Assert.Empty(FindTrap(item));
        Assert.True(string.IsNullOrEmpty(item.ImageUrl));
        Assert.Empty(item.People);
    }

    [Fact]
    public void Overview_KeepsThePublisherUrlAsInertPlainText()
    {
        var item = ClaimMapper.ToChannelItem(Hostile(), ExternalId);
        Assert.Contains(TrapUrl, item.Overview, StringComparison.Ordinal);
        Assert.DoesNotContain("<", item.Overview, StringComparison.Ordinal);
        Assert.DoesNotContain("![", item.Overview, StringComparison.Ordinal);
        Assert.DoesNotContain("](", item.Overview, StringComparison.Ordinal);
        Assert.Contains("ici (" + TrapUrl + ")", item.Overview, StringComparison.Ordinal);
    }

    [Fact]
    public void Overview_IsBoundedTo4000Characters_IncludingTheLink_AndNeverSplitsASurrogatePair()
    {
        var claim = Claims.Free();
        claim.Value!.Description = new string('a', 3000) + string.Concat(Enumerable.Repeat("\U0001F600", 3000));
        var item = ClaimMapper.ToChannelItem(claim, ExternalId);
        Assert.True(item.Overview.Length <= ClaimMapper.MaxOverviewLength);
        Assert.StartsWith(item.HomePageUrl, item.Overview, StringComparison.Ordinal);
        Assert.False(char.IsHighSurrogate(item.Overview[^1]));
    }

    [Fact]
    public void Overview_WithoutDescription_IsTheLinkBuiltByThePlugin()
    {
        var claim = Claims.Free();
        claim.Value!.Description = null;
        claim.SigningChannel = null;
        var item = ClaimMapper.ToChannelItem(claim, ExternalId);
        Assert.Equal(item.HomePageUrl, item.Overview);
    }

    [Fact]
    public void Overview_NamesTheChannel_AfterTheLink_WithoutAnyPublisherUrl()
    {
        var claim = Hostile();
        claim.Value!.Description = null;
        var item = ClaimMapper.ToChannelItem(claim, ExternalId);
        Assert.Equal(item.HomePageUrl + "\nChannel: Chaîne", item.Overview); // English by default
        Assert.DoesNotContain(Trap, item.Overview, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(item.HomePageUrl + "\nChaîne : Chaîne", ClaimMapper.ToChannelItem(claim, ExternalId, language: "fr").Overview);
    }

    [Theory]
    [InlineData(ClaimAccessReason.Paid, "[Paid] ", "Paid content on Odysee", null)]
    [InlineData(ClaimAccessReason.Purchase, "[Paid] ", "Paid content on Odysee", "en")]
    [InlineData(ClaimAccessReason.MembersOnly, "[Members] ", "Members-only content on Odysee", null)]
    [InlineData(ClaimAccessReason.Rental, "[Rental] ", "Rental content on Odysee", null)]
    [InlineData(ClaimAccessReason.Paid, "[Payant] ", "Contenu payant sur Odysee", "fr")]
    [InlineData(ClaimAccessReason.Purchase, "[Payant] ", "Contenu payant sur Odysee", "fr")]
    [InlineData(ClaimAccessReason.MembersOnly, "[Membres] ", "Contenu réservé aux membres", "fr")]
    [InlineData(ClaimAccessReason.Rental, "[Location] ", "Contenu en location", "fr")]
    public void Unavailable_IsLabelled_HasNoSourceAndNoRelayPath(ClaimAccessReason reason, string prefix, string notice, string? language)
    {
        var item = ClaimMapper.ToChannelItem(Claims.Free(), ExternalId, unavailableReason: reason, language: language);
        Assert.StartsWith(prefix + "Channel Roundup", item.Name, StringComparison.Ordinal);
        Assert.StartsWith(notice, item.Overview, StringComparison.Ordinal);
        Assert.Contains(item.HomePageUrl, item.Overview, StringComparison.Ordinal);
        Assert.Contains(ContentPolicy.UnavailableTag, item.Tags);
        Assert.Empty(item.MediaSources);
        Assert.Null(item.OfficialRating);
        Assert.Equal(Claims.FreeId, item.ProviderIds[ClaimMapper.ProviderKey]);
    }

    [Theory]
    [InlineData(ClaimAccessReason.Mature)]
    [InlineData(ClaimAccessReason.Unlisted)]
    [InlineData(ClaimAccessReason.Scheduled)]
    [InlineData(ClaimAccessReason.Allowed)]
    [InlineData(ClaimAccessReason.Invalid)]
    public void NonUnavailableReasons_CannotBeMappedAsUnavailable(ClaimAccessReason reason)
        => Assert.Throws<ArgumentException>(() => ClaimMapper.ToChannelItem(Claims.Free(), ExternalId, unavailableReason: reason));

    [Fact]
    public void Playable_HasNoUnavailableTag_AndNoSavedSource()
    {
        var item = ClaimMapper.ToChannelItem(Hostile(), ExternalId);
        Assert.DoesNotContain(ContentPolicy.UnavailableTag, item.Tags);
        Assert.Empty(item.MediaSources);
        Assert.Equal(new[] { "ok", "avant après" }, item.Tags);
    }

    [Fact]
    public void ContentType_IsClip_AndTheItemIsNotAProbeCandidate()
    {
        var item = ClaimMapper.ToChannelItem(Claims.Free(), ExternalId);
        Assert.Equal(MediaBrowser.Model.Channels.ChannelMediaContentType.Clip, item.ContentType);
        Assert.Empty(item.MediaSources);
        Assert.False(typeof(ISupportsMediaProbe).IsAssignableFrom(typeof(OdyseeChannel)));
    }

    [Fact]
    public void EmptyTitle_FallsBackToTheClaimName()
    {
        var claim = Claims.Free();
        claim.Value!.Title = "  " + TrapUrl;
        var item = ClaimMapper.ToChannelItem(claim, ExternalId);
        Assert.Equal("channel-roundup-may-2026", item.Name);
    }
}
