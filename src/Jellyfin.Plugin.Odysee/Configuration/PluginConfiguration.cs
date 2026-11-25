using System;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.Odysee.Configuration;

/// <summary>
/// Configuration du plugin. Renvoyée à tout administrateur par <c>GET /Plugins/{id}/Configuration</c> : elle ne
/// contient AUCUN secret (audit F6, ADR-006 §2). Les clés sont dans <c>DataPath/odysee/keys</c>
/// (<see cref="Security.IPluginKeyStore"/>).
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>Version courante du schéma de configuration.</summary>
    public const int CurrentConfigVersion = 1;

    /// <summary>Mode d'orientation par défaut.</summary>
    public const string DefaultPlaybackPathMode = "Flags";

    /// <summary>Version courante du modèle de source (dynamique).</summary>
    public const int CurrentSourceModelVersion = 1;

    /// <summary>Version courante de la migration vers les canaux privés (v0.2.0).</summary>
    public const int CurrentUserChannelMigrationVersion = 1;

    /// <summary>Current version of the stored item rating cleanup (v0.3.0: the former PG-13 rating is removed).</summary>
    public const int CurrentItemRatingVersion = 1;

    /// <summary>Gets or sets a value indicating whether le plugin est actif (interrupteur général, ADR-006 §1).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Gets or sets la taille maximale du cache disque en Mo (50 à 500, ADR-005 §3).</summary>
    public int DiskCacheMaxMegabytes { get; set; } = ConfigurationValidator.DefaultDiskCacheMegabytes;

    /// <summary>Gets or sets la durée de cache des miniatures en minutes (1 à 60).</summary>
    public int ThumbnailCacheMinutes { get; set; } = ConfigurationValidator.DefaultThumbnailMinutes;

    /// <summary>Gets or sets le nombre de claims distincts résolus par la voie RSS par fenêtre (budget du foyer, ADR-003 §8).</summary>
    public int GlobalNewClaimsPerWindow { get; set; } = ConfigurationValidator.DefaultGlobalNewClaims;

    /// <summary>Gets or sets la durée de la fenêtre du budget, en secondes (30 à 600).</summary>
    public int RateWindowSeconds { get; set; } = ConfigurationValidator.DefaultWindowSeconds;

    /// <summary>Gets or sets le plafond global de relais simultanés (1 à 16 ; 2 par utilisateur, fixe).</summary>
    public int MaxRelaysGlobal { get; set; } = ConfigurationValidator.DefaultMaxRelays;

    /// <summary>Gets or sets le plafond global de résolutions RSS par fenêtre, claims engagés compris (jamais inférieur au budget de claims).</summary>
    public int GlobalRssResolutionsPerWindow { get; set; } = ConfigurationValidator.DefaultRssResolutions;

    /// <summary>Gets or sets la durée de vie maximale d'un relais, en minutes (15 à 720) : un bail plus ancien est rendu (revue L7, F5).</summary>
    public int RelayLeaseMaxMinutes { get; set; } = ConfigurationValidator.DefaultRelayLeaseMinutes;

    /// <summary>Gets or sets a value indicating whether la lecture est refusée si le codec n'a pas pu être vérifié (ADR-003 §5).</summary>
    public bool RefuseUnverifiedCodec { get; set; }

    /// <summary>
    /// Gets or sets la version du schéma. 0 = configuration du prototype : à la migration, l'ancien champ
    /// <c>PlayTokenSecret</c> (ignoré à la lecture) disparaît du fichier XML à la première sauvegarde.
    /// </summary>
    public int ConfigVersion { get; set; }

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
    /// Gets or sets la valeur de contrôle de la clé d'identité acceptée par une réinitialisation explicite de
    /// l'administrateur (non secrète). Tant qu'elle égale la valeur de contrôle courante, des éléments à l'ancienne clé
    /// encore en base (en attente de purge) ne désactivent pas le canal. Jamais modifiable par une requête.
    /// </summary>
    public string IdentityResetAcceptedValue { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets le mode d'orientation des clients vers le relais (ADR-003 §1) : <c>Flags</c> (défaut, vérifié sur le
    /// Web) ou <c>PathApiKey</c> (repli réservé à l'essai humain H8, si Android ou Android TV refuse les drapeaux).
    /// </summary>
    public string PlaybackPathMode { get; set; } = DefaultPlaybackPathMode;

    /// <summary>
    /// Gets or sets la version du modèle de source déjà appliquée aux éléments enregistrés : 0 = modèle statique du
    /// prototype (<c>Path</c> en base, <c>channelmediasourceinfos.json</c>), 1 = modèle dynamique (ADR-003 §2). Écrite
    /// par le plugin après la migration ; jamais modifiable par une requête d'administration.
    /// </summary>
    public int SourceModelVersion { get; set; }

    /// <summary>
    /// Gets or sets le nombre d'utilisateurs pouvant recevoir un canal Odysee privé (2 à 32, 12 par défaut ; ADR-002
    /// §9). Appliqué à chaud aux nouvelles affectations ; le réduire ne retire jamais un emplacement déjà affecté.
    /// </summary>
    public int UserChannelSlots { get; set; } = ConfigurationValidator.DefaultUserChannelSlots;

    /// <summary>
    /// Gets or sets the version of the stored item rating cleanup already applied (0: items may still carry the former
    /// PG-13 rating of v0.1/v0.2). Written by the plugin; never modifiable by a request.
    /// </summary>
    public int ItemRatingVersion { get; set; }

    /// <summary>
    /// Gets or sets la version de la migration vers les canaux privés (0 : canal partagé v0.1.0 éventuellement présent).
    /// Jamais modifiable par une requête.
    /// </summary>
    public int UserChannelMigrationVersion { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether la recherche Odysee en ligne est active depuis la recherche globale (v0.2.0
    /// étape B). Elle ne répond QU'AUX termes commençant par <see cref="SearchPrefix"/> ; désactivée, aucun terme ne
    /// déclenche d'appel Odysee (jamais de retour à la recherche sans préfixe).
    /// </summary>
    public bool OdyseeSearchEnabled { get; set; } = true;

    /// <summary>
    /// Gets or sets le préfixe de la recherche Odysee (<c>ody:</c> par défaut ; 2 à 8 caractères parmi lettres ASCII,
    /// chiffres et <c>:</c>, insensible à la casse).
    /// </summary>
    public string SearchPrefix { get; set; } = ConfigurationValidator.DefaultSearchPrefix;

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
    /// Gets or sets the Jellyfin users for whom the plugin is disabled (v0.3.0, at most
    /// <see cref="ConfigurationValidator.MaxDisabledUsers"/>): no private channel, no Odysee search, no playback, no image.
    /// Changed only through <c>POST Odysee/Admin/Users/Disabled</c> (purge confirmation); never by the generic
    /// configuration request. Not secrets, but never logged.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1819:Properties should not return arrays", Justification = "XML-serialized plugin configuration.")]
    public Guid[] DisabledUserIds { get; set; } = Array.Empty<Guid>();
}
