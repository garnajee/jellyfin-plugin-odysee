using System;
using System.Collections.Frozen;
using System.Collections.Generic;

namespace Jellyfin.Plugin.Odysee.Domain;

/// <summary>Keys of the user-visible texts produced by the plugin (folder names, labels, notices).</summary>
public enum TextKey
{
    /// <summary>Root folder of the hearted channels.</summary>
    FolderSubscriptions,

    /// <summary>Root folder of the known channels.</summary>
    FolderCreators,

    /// <summary>Root folder of the trending videos.</summary>
    FolderTrending,

    /// <summary>Root folder of the recent videos.</summary>
    FolderRecent,

    /// <summary>Root folder of the search results.</summary>
    FolderSearch,

    /// <summary>Root folder of the kept videos.</summary>
    FolderKept,

    /// <summary>Sub-folder of the channels found by a search.</summary>
    FoundChannels,

    /// <summary>Name of a channel folder without a readable title.</summary>
    UntitledChannel,

    /// <summary>Name of the private history playlist.</summary>
    HistoryPlaylist,

    /// <summary>Description of the Odysee channel entity.</summary>
    ChannelDescription,

    /// <summary>Title prefix of a paid (or purchase) video.</summary>
    PaidPrefix,

    /// <summary>Title prefix of a members-only video.</summary>
    MembersPrefix,

    /// <summary>Title prefix of a rental video.</summary>
    RentalPrefix,

    /// <summary>First description line of a paid video.</summary>
    PaidNotice,

    /// <summary>First description line of a members-only video.</summary>
    MembersNotice,

    /// <summary>First description line of a rental video.</summary>
    RentalNotice,

    /// <summary>Start of the description line naming the channel of a video.</summary>
    ChannelLinePrefix,
}

/// <summary>
/// English and French texts of the plugin (v0.3.0). English is the default; the language is chosen by the administrator
/// (<c>PluginConfiguration.Language</c>). Internal keys and Ids never depend on the language.
/// </summary>
public static class PluginText
{
    /// <summary>Default language.</summary>
    public const string DefaultLanguage = "en";

    private static readonly FrozenDictionary<string, FrozenDictionary<TextKey, string>> _texts =
        new Dictionary<string, FrozenDictionary<TextKey, string>>(StringComparer.Ordinal)
        {
            ["en"] = new Dictionary<TextKey, string>
            {
                [TextKey.FolderSubscriptions] = "Subscriptions",
                [TextKey.FolderCreators] = "Channels",
                [TextKey.FolderTrending] = "Trending",
                [TextKey.FolderRecent] = "Recent",
                [TextKey.FolderSearch] = "Search",
                [TextKey.FolderKept] = "Kept",
                [TextKey.FoundChannels] = "Found channels",
                [TextKey.UntitledChannel] = "Odysee channel",
                [TextKey.HistoryPlaylist] = "Odysee history",
                [TextKey.ChannelDescription] = "Free Odysee videos, direct play without transcoding.",
                [TextKey.PaidPrefix] = "[Paid]",
                [TextKey.MembersPrefix] = "[Members]",
                [TextKey.RentalPrefix] = "[Rental]",
                [TextKey.PaidNotice] = "Paid content on Odysee: it cannot be played in Jellyfin. Jellyfin never makes any purchase.",
                [TextKey.MembersNotice] = "Members-only content on Odysee: it cannot be played in Jellyfin. Jellyfin never takes out any membership.",
                [TextKey.RentalNotice] = "Rental content on Odysee: it cannot be played in Jellyfin. Jellyfin never rents anything.",
                [TextKey.ChannelLinePrefix] = "Channel: ",
            }.ToFrozenDictionary(),
            ["fr"] = new Dictionary<TextKey, string>
            {
                [TextKey.FolderSubscriptions] = "Abonnements",
                [TextKey.FolderCreators] = "Chaînes",
                [TextKey.FolderTrending] = "Tendances",
                [TextKey.FolderRecent] = "Récents",
                [TextKey.FolderSearch] = "Recherche",
                [TextKey.FolderKept] = "Conservées",
                [TextKey.FoundChannels] = "Chaînes trouvées",
                [TextKey.UntitledChannel] = "Chaîne Odysee",
                [TextKey.HistoryPlaylist] = "Historique Odysee",
                [TextKey.ChannelDescription] = "Vidéos gratuites d'Odysee, lecture directe sans transcodage.",
                [TextKey.PaidPrefix] = "[Payant]",
                [TextKey.MembersPrefix] = "[Membres]",
                [TextKey.RentalPrefix] = "[Location]",
                [TextKey.PaidNotice] = "Contenu payant sur Odysee : lecture impossible dans Jellyfin. Aucun achat n'est jamais effectué par Jellyfin.",
                [TextKey.MembersNotice] = "Contenu réservé aux membres sur Odysee : lecture impossible dans Jellyfin. Aucune adhésion n'est jamais souscrite par Jellyfin.",
                [TextKey.RentalNotice] = "Contenu en location sur Odysee : lecture impossible dans Jellyfin. Aucune location n'est jamais effectuée par Jellyfin.",
                [TextKey.ChannelLinePrefix] = "Chaîne : ",
            }.ToFrozenDictionary(),
        }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>Gets the supported languages (lowercase ISO 639-1 codes).</summary>
    public static IReadOnlyList<string> Languages { get; } = new[] { "en", "fr" };

    /// <summary>
    /// Supported language for a configured value (unknown or empty: English).
    /// </summary>
    /// <param name="language">Configured value.</param>
    /// <returns>A supported language.</returns>
    public static string Normalize(string? language)
    {
        var value = language?.Trim().ToLowerInvariant();
        return value is not null && _texts.ContainsKey(value) ? value : DefaultLanguage;
    }

    /// <summary>
    /// Text of a key in a language.
    /// </summary>
    /// <param name="language">Language (normalized here).</param>
    /// <param name="key">Key.</param>
    /// <returns>The text.</returns>
    public static string Get(string? language, TextKey key) => _texts[Normalize(language)][key];

    /// <summary>
    /// Every text of a language (completeness tests).
    /// </summary>
    /// <param name="language">Supported language.</param>
    /// <returns>The texts by key.</returns>
    public static IReadOnlyDictionary<TextKey, string> All(string language) => _texts[Normalize(language)];
}
