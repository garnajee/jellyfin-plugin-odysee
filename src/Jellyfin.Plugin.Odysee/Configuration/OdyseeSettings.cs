using System;

namespace Jellyfin.Plugin.Odysee.Configuration;

/// <summary>
/// Settings derived from the configuration, abstracted for tests. No secret here (audit F6).
/// </summary>
public interface IOdyseeSettings
{
    /// <summary>Gets a value indicating whether paid and members-only content is shown as unavailable (A5).</summary>
    bool ShowRestrictedAsUnavailable { get; }

    /// <summary>Gets a value indicating whether the plugin is enabled (master switch, ADR-006 §1).</summary>
    bool Enabled { get; }

    /// <summary>Gets the thumbnail cache duration (1 to 60 min).</summary>
    TimeSpan ThumbnailTtl { get; }

    /// <summary>Gets a value indicating whether playback is refused when the codec could not be verified (ADR-003 §5).</summary>
    bool RefuseUnverifiedCodec { get; }

    /// <summary>Gets a value indicating whether the online Odysee search (with prefix) is enabled.</summary>
    bool OdyseeSearchEnabled { get; }

    /// <summary>Gets the Odysee search prefix (validated; <c>ody:</c> if the value is invalid).</summary>
    string SearchPrefix { get; }

    /// <summary>Gets the language of the texts produced by the plugin (<c>en</c> or <c>fr</c>; <c>en</c> when invalid).</summary>
    string Language { get; }

    /// <summary>Gets the number of language changes so far (part of the listing cache key).</summary>
    int LanguageEpoch { get; }

    /// <summary>Gets the channel-only Odysee search prefix (validated and compatible with <see cref="SearchPrefix"/>).</summary>
    string ChannelSearchPrefix { get; }

    /// <summary>Gets a value indicating whether the "Trending" folder is listed.</summary>
    bool ShowTrending { get; }

    /// <summary>Gets a value indicating whether the "Recent" folder is listed.</summary>
    bool ShowRecent { get; }

    /// <summary>Gets the number of changes of the folder visibility settings so far (part of the listing cache key).</summary>
    int FolderEpoch { get; }
}

/// <summary>
/// Settings read from the plugin configuration.
/// </summary>
public sealed class PluginOdyseeSettings : IOdyseeSettings
{
    private readonly IPluginConfigurationAccessor _configuration;

    /// <summary>
    /// Initializes a new instance of the <see cref="PluginOdyseeSettings"/> class.
    /// </summary>
    /// <param name="configuration">Configuration access.</param>
    public PluginOdyseeSettings(IPluginConfigurationAccessor configuration)
    {
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
    }

    /// <inheritdoc />
    public bool ShowRestrictedAsUnavailable => _configuration.Current.ShowRestrictedAsUnavailable;

    /// <inheritdoc />
    public bool Enabled => _configuration.Current.Enabled;

    /// <inheritdoc />
    public TimeSpan ThumbnailTtl => TimeSpan.FromMinutes(Math.Clamp(_configuration.Current.ThumbnailCacheMinutes, 1, 60));

    /// <inheritdoc />
    public bool RefuseUnverifiedCodec => _configuration.Current.RefuseUnverifiedCodec;

    /// <inheritdoc />
    public bool OdyseeSearchEnabled => _configuration.Current.OdyseeSearchEnabled;

    /// <inheritdoc />
    public string Language => ConfigurationValidator.NormalizeLanguage(_configuration.Current.Language);

    /// <inheritdoc />
    public int LanguageEpoch => _configuration.Current.LanguageEpoch;

    /// <inheritdoc />
    public int FolderEpoch => _configuration.Current.FolderEpoch;

    /// <inheritdoc />
    public bool ShowTrending => _configuration.Current.ShowTrending;

    /// <inheritdoc />
    public bool ShowRecent => _configuration.Current.ShowRecent;

    /// <inheritdoc />
    public string SearchPrefix => Prefixes.SearchPrefix;

    /// <inheritdoc />
    public string ChannelSearchPrefix => Prefixes.ChannelSearchPrefix;

    private (string SearchPrefix, string ChannelSearchPrefix) Prefixes
        => ConfigurationValidator.EffectivePrefixes(_configuration.Current.SearchPrefix, _configuration.Current.ChannelSearchPrefix);
}
