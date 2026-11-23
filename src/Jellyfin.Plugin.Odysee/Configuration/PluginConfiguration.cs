using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.Odysee.Configuration;

/// <summary>
/// Configuration du plugin. Renvoyée à tout administrateur par <c>GET /Plugins/{id}/Configuration</c> : elle ne
/// contient AUCUN secret (audit F6, ADR-006 §2). Les clés sont dans <c>DataPath/odysee/keys</c>
/// (<see cref="Security.IPluginKeyStore"/>).
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>Classification par défaut (A4) ; égale à <c>Domain.ContentPolicy.DefaultOfficialRating</c> (vérifié
    /// par un test : la couche Configuration ne dépend d'aucune autre).</summary>
    public const string DefaultOfficialRating = "PG-13";

    /// <summary>Version courante du schéma de configuration.</summary>
    public const int CurrentConfigVersion = 1;

    /// <summary>
    /// Gets or sets la version du schéma. 0 = configuration du prototype : à la migration, l'ancien champ
    /// <c>PlayTokenSecret</c> (ignoré à la lecture) disparaît du fichier XML à la première sauvegarde.
    /// </summary>
    public int ConfigVersion { get; set; }

    /// <summary>
    /// Gets or sets la classification appliquée à chaque élément Odysee et au canal (ADR-002 §5, arbitrage A4).
    /// </summary>
    public string OfficialRating { get; set; } = DefaultOfficialRating;

    /// <summary>
    /// Gets or sets a value indicating whether les contenus payants et réservés aux membres sont affichés comme
    /// indisponibles (vrai, arbitrage A5) plutôt qu'exclus. Jamais lisibles dans les deux cas.
    /// </summary>
    public bool ShowRestrictedAsUnavailable { get; set; } = true;

    /// <summary>
    /// Gets or sets la valeur de contrôle de la clé d'identité (16 hexadécimaux, NON secrète : ADR-002 §1 a). Écrite par le
    /// plugin au premier démarrage ; jamais modifiable par une requête d'administration
    /// (<c>Plugin.UpdateConfiguration</c> la conserve).
    /// </summary>
    public string IdentityCheckValue { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets le codec vidéo supposé des MP4 Odysee (vide = inconnu). Réglage du prototype, remplacé par la
    /// sonde MP4 au lot L7 (ADR-003 §5).
    /// </summary>
    /// <remarks>
    /// NON VÉRIFIÉ : Odysee ne publie pas le codec dans les métadonnées, et lbry-sdk
    /// (<c>lbry/file_analysis.py</c>, commit e063dcb) considère comme « streamable » h264, vp8, vp9, av1 et theora.
    /// </remarks>
    public string AssumedVideoCodec { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets le codec audio supposé (vide = aucun flux audio déclaré). Réglage du prototype (lot L7).
    /// </summary>
    public string AssumedAudioCodec { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets un numéro de révision incrémenté quand un réglage influençant les sources change
    /// (prototype : il entre dans <c>DataVersion</c> et <c>DateModified</c>).
    /// </summary>
    public int MediaSourceRevision { get; set; }
}
