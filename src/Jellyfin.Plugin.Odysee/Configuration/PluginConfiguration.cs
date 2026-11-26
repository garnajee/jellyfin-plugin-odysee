using System;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.Odysee.Configuration;

/// <summary>
/// Plugin configuration. Returned to any administrator by <c>GET /Plugins/{id}/Configuration</c>: it contains
/// NO secret (audit F6, ADR-006 §2). The keys are in <c>DataPath/odysee/keys</c>
/// (<see cref="Security.IPluginKeyStore"/>).
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>Current version of the configuration schema.</summary>
    public const int CurrentConfigVersion = 1;

    /// <summary>Default routing mode.</summary>
    public const string DefaultPlaybackPathMode = "Flags";

    /// <summary>Current version of the source model (dynamic).</summary>
    public const int CurrentSourceModelVersion = 1;

    /// <summary>Current version of the migration to private channels (v0.2.0).</summary>
    public const int CurrentUserChannelMigrationVersion = 1;

    /// <summary>
    /// Current version of the stored item rating cleanup (v0.3.0: the former PG-13 rating is removed). 1: stored videos.
    /// 2: also the channel entity of every slot and the registered "Odysee history" playlists.
    /// </summary>
    public const int CurrentItemRatingVersion = 2;

    /// <summary>Gets or sets a value indicating whether the plugin is enabled (master switch, ADR-006 §1).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Gets or sets the maximum disk cache size in MB (50 to 500, ADR-005 §3).</summary>
    public int DiskCacheMaxMegabytes { get; set; } = ConfigurationValidator.DefaultDiskCacheMegabytes;

    /// <summary>Gets or sets the thumbnail cache duration in minutes (1 to 60).</summary>
    public int ThumbnailCacheMinutes { get; set; } = ConfigurationValidator.DefaultThumbnailMinutes;

    /// <summary>Gets or sets the number of distinct claims resolved through the RSS route per window (household budget, ADR-003 §8).</summary>
    public int GlobalNewClaimsPerWindow { get; set; } = ConfigurationValidator.DefaultGlobalNewClaims;

    /// <summary>Gets or sets the duration of the budget window, in seconds (30 to 600).</summary>
    public int RateWindowSeconds { get; set; } = ConfigurationValidator.DefaultWindowSeconds;

    /// <summary>Gets or sets the global cap of simultaneous relays (1 to 16; 2 per user, fixed).</summary>
    public int MaxRelaysGlobal { get; set; } = ConfigurationValidator.DefaultMaxRelays;

    /// <summary>Gets or sets the global cap of RSS resolutions per window, committed claims included (never lower than the claims budget).</summary>
    public int GlobalRssResolutionsPerWindow { get; set; } = ConfigurationValidator.DefaultRssResolutions;

    /// <summary>Gets or sets the maximum lifetime of a relay, in minutes (15 to 720): an older lease is released (review L7, F5).</summary>
    public int RelayLeaseMaxMinutes { get; set; } = ConfigurationValidator.DefaultRelayLeaseMinutes;

    /// <summary>Gets or sets a value indicating whether playback is refused when the codec could not be verified (ADR-003 §5).</summary>
    public bool RefuseUnverifiedCodec { get; set; }

    /// <summary>
    /// Gets or sets the schema version. 0 = prototype configuration: on migration, the former
    /// <c>PlayTokenSecret</c> field (ignored on read) disappears from the XML file on the first save.
    /// </summary>
    public int ConfigVersion { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether paid and members-only content is shown as
    /// unavailable (true, decision A5) rather than excluded. Never playable in either case.
    /// </summary>
    public bool ShowRestrictedAsUnavailable { get; set; } = true;

    /// <summary>
    /// Gets or sets the identity key check value (16 hex digits, NOT secret: ADR-002 §1 a). Written by the
    /// plugin on first startup; never modifiable by an administration request
    /// (<c>Plugin.UpdateConfiguration</c> preserves it).
    /// </summary>
    public string IdentityCheckValue { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the identity key check value accepted by an explicit reset by the
    /// administrator (not secret). As long as it equals the current check value, items with the old key
    /// still in the database (awaiting purge) do not disable the channel. Never modifiable by a request.
    /// </summary>
    public string IdentityResetAcceptedValue { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the mode used to steer clients to the relay (ADR-003 §1): <c>Flags</c> (default, verified on the
    /// Web) or <c>PathApiKey</c> (fallback reserved for human trial H8, if Android or Android TV refuses the flags).
    /// </summary>
    public string PlaybackPathMode { get; set; } = DefaultPlaybackPathMode;

    /// <summary>
    /// Gets or sets the version of the source model already applied to stored items: 0 = static prototype
    /// model (<c>Path</c> in the database, <c>channelmediasourceinfos.json</c>), 1 = dynamic model (ADR-003 §2). Written
    /// by the plugin after the migration; never modifiable by an administration request.
    /// </summary>
    public int SourceModelVersion { get; set; }

    /// <summary>
    /// Gets or sets the number of users that can receive a private Odysee channel (2 to 32, 12 by default; ADR-002
    /// §9). Applied live to new assignments; reducing it never removes an already assigned slot.
    /// </summary>
    public int UserChannelSlots { get; set; } = ConfigurationValidator.DefaultUserChannelSlots;

    /// <summary>
    /// Gets or sets the version of the stored item rating cleanup already applied (0: items may still carry the former
    /// PG-13 rating of v0.1/v0.2). Written by the plugin; never modifiable by a request.
    /// </summary>
    public int ItemRatingVersion { get; set; }

    /// <summary>
    /// Gets or sets the version of the migration to private channels (0: a shared v0.1.0 channel may be present).
    /// Never modifiable by a request.
    /// </summary>
    public int UserChannelMigrationVersion { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the online Odysee search is enabled from the global search (v0.2.0
    /// step B). It answers ONLY terms starting with <see cref="SearchPrefix"/>; when disabled, no term
    /// triggers an Odysee call (never a fallback to prefix-less search).
    /// </summary>
    public bool OdyseeSearchEnabled { get; set; } = true;

    /// <summary>
    /// Gets or sets the general Odysee search prefix (<c>ody:</c> by default: videos and channels; 2 to 12 characters
    /// among ASCII letters, digits, <c>:</c> and <c>-</c>, case-insensitive). Never equal to, nor a prefix of (or prefixed
    /// by), <see cref="ChannelSearchPrefix"/>.
    /// </summary>
    public string SearchPrefix { get; set; } = ConfigurationValidator.DefaultSearchPrefix;

    /// <summary>
    /// Gets or sets the channel-only Odysee search prefix (v0.4.0, <c>ody-chan:</c> by default; same rules as
    /// <see cref="SearchPrefix"/>, and distinct from it). Such a term searches channels only, never videos.
    /// </summary>
    public string ChannelSearchPrefix { get; set; } = ConfigurationValidator.DefaultChannelSearchPrefix;

    /// <summary>
    /// Gets or sets a value indicating whether the "Trending" folder is listed at the root of the private channels
    /// (v0.4.0, default true). Hidden: the folder is not listed and makes no Odysee call.
    /// </summary>
    public bool ShowTrending { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether the "Recent" folder is listed at the root of the private channels
    /// (v0.4.0, default true). Hidden: the folder is not listed and makes no Odysee call.
    /// </summary>
    public bool ShowRecent { get; set; } = true;

    /// <summary>
    /// Gets or sets the number of changes of <see cref="ShowTrending"/> or <see cref="ShowRecent"/> so far. Part of the
    /// channel <c>DataVersion</c> (like <see cref="LanguageEpoch"/>): every change gives a new listing cache key, so the
    /// root of the private channels is updated at once. Written by the plugin; never modifiable by a request.
    /// </summary>
    public int FolderEpoch { get; set; }

    /// <summary>
    /// Gets or sets the language of the admin page and of the texts produced by the plugin: folder names, history
    /// playlist, unavailable labels and notices, channel line (<c>en</c>, default, or <c>fr</c>). Ids never depend on it.
    /// </summary>
    public string Language { get; set; } = ConfigurationValidator.DefaultLanguage;

    /// <summary>
    /// Gets or sets the language of the texts already rewritten on stored videos (empty: texts of v0.1/v0.2, French).
    /// Written by the plugin; never modifiable by a request.
    /// </summary>
    public string ItemTextLanguage { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the number of changes of <see cref="Language"/> so far. Part of the channel <c>DataVersion</c>, so every
    /// language change gives a new listing cache key, even when going back to a language used less than 3 h ago (the
    /// host would otherwise reuse the old listing file and never rename the folders). Written by the plugin when the
    /// language changes; never modifiable by a request.
    /// </summary>
    public int LanguageEpoch { get; set; }

    /// <summary>
    /// Gets or sets the Jellyfin users for whom the plugin is disabled (v0.3.0, at most
    /// <see cref="ConfigurationValidator.MaxDisabledUsers"/>): no private channel, no Odysee search, no playback, no image.
    /// Changed only through <c>POST Odysee/Admin/Users/Disabled</c> (purge confirmation); never by the generic
    /// configuration request. Not secrets, but never logged.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1819:Properties should not return arrays", Justification = "XML-serialized plugin configuration.")]
    public Guid[] DisabledUserIds { get; set; } = Array.Empty<Guid>();
}
