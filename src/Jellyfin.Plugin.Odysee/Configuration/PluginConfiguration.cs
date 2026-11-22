// PROTOTYPE phase 0
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.Odysee.Configuration;

/// <summary>
/// Configuration du plugin (lisible par les administrateurs uniquement).
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Gets or sets le codec vidéo supposé des MP4 Odysee (vide = inconnu).
    /// </summary>
    /// <remarks>
    /// NON VÉRIFIÉ : Odysee ne publie pas le codec dans les métadonnées, et lbry-sdk
    /// (<c>lbry/file_analysis.py</c>, commit e063dcb) considère comme « streamable » h264, vp8, vp9, av1 et theora.
    /// Un codec vide empêche la lecture directe sur les profils qui listent leurs codecs
    /// (<c>ContainerHelper.ContainsContainer</c> renvoie false pour une valeur vide).
    /// Pour les tests en conteneur : mettre « h264 ».
    /// </remarks>
    public string AssumedVideoCodec { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets le codec audio supposé (vide = aucun flux audio déclaré). Pour les tests : « aac ».
    /// </summary>
    public string AssumedAudioCodec { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets le secret HMAC des jetons de lecture (généré au premier démarrage, jamais journalisé).
    /// </summary>
    public string PlayTokenSecret { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets la durée de validité d'un jeton de lecture client, en heures.
    /// </summary>
    public int PlayTokenLifetimeHours { get; set; } = 8;

    /// <summary>
    /// Gets or sets un numéro de révision incrémenté quand un réglage influençant les sources change.
    /// Il entre dans <c>DataVersion</c> et <c>DateModified</c> pour forcer la réécriture des sources.
    /// </summary>
    public int MediaSourceRevision { get; set; }

    // ---- L0 (phase 3) experiment knobs: throwaway, never shipped ----

    /// <summary>Gets or sets claim ids (comma separated) removed from Trending/Recent (forces a real purge, L0.6).</summary>
    public string L0ExcludeClaimIds { get; set; } = string.Empty;

    /// <summary>Gets or sets a number appended to DataVersion to bypass the 3 h channel cache (L0.6).</summary>
    public int L0DataVersionBump { get; set; }

    /// <summary>Gets or sets forced PlaybackInfo errors, "claimId=NotAllowed;claimId=RateLimitExceeded" (human client test).</summary>
    public string L0ForceErrors { get; set; } = string.Empty;

    /// <summary>Gets or sets the PlaybackInfo rewrite mode: "Flags" (ADR-003 §1) or "PathApiKey" (ADR-003 §1 fallback).</summary>
    public string L0PlaybackMode { get; set; } = "Flags";

    /// <summary>Gets or sets the retention debounce in seconds (ADR: 30 s; L0 default 5 s).</summary>
    public int L0RetentionDebounceSeconds { get; set; } = 5;
}
