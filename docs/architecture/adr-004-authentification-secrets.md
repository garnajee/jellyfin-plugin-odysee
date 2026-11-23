# ADR-004 — Authentification Odysee par utilisateur, secrets, isolation

Amendé le 2026-11-20 (revue sécurité)

Amendé le 2026-11-22 (résultats L0)

Amendé le 2026-11-23 (résultats L7)

- Amendements de la revue sécurité de phase 2 (préfixe `RS-`) : RS-M5 (§5), RS-M6 (§4), RS-M7 (§3), RS-F10 (§2).
- Amendements du lot L0 (`docs/phase3/l0-results.md`) : L0.8 (Data Protection, portée réelle du chiffrement,
  `DataPath`), L0.2 (Q11 pour le Web, §2b).
- Statut : **proposé** (phase 2, 2026-11-20). Mise en œuvre **bloquée par un tiers** : `client_id` OIDC à obtenir
  auprès d'Odysee. Le message n'est pas encore envoyé (`docs/decisions.md`, 2026-11-20).
- Auteur : architecte Jellyfin
- Références : MASTERPROMPT §6, §10, §11 ; `api-inventory.md` §5, §6, §7 ; audit F6 ; `jellyfin12-study.md` §7, §8.

Conventions : `Fichier.cs Lx` = jellyfin v12.4 (`83d0d0e`).

## Contexte

- **Device Flow OIDC.** Le Keycloak `sso.odysee.com/auth/realms/Users` publie un `device_authorization_endpoint`, le
  type de grant `urn:ietf:params:oauth:grant-type:device_code`, `refresh_token`, PKCE et un point de révocation.
  - Ces points ont été vérifiés par le document de découverte (`api-inventory.md` §5.1, test T).
  - L'application Roku officielle s'en sert avec un client public (`odysee-roku`).
  - **Un client tiers doit obtenir son propre `client_id`** auprès d'Odysee (README d'`oidc-examples`). Réutiliser
    celui de Roku reviendrait à usurper l'identité d'un autre client : interdit.
  - odysee-api rejette tout jeton dont `aud` ne contient pas `odysee-apis` (`oauth.go`, `checkAuthorization`).
- **Lien magique** (jeton « legacy » `auth_token`, `api-inventory.md` §5.2) : seulement observé, jamais testé.
  - `user/new` crée un utilisateur Odysee anonyme.
  - Un reCAPTCHA peut être exigé (`needs_recaptcha`), et un serveur ne peut pas le résoudre.
  - Le plugin devrait collecter l'adresse e-mail.
- **Pas de page de plugin pour un non-administrateur.**
  - La liste des pages de configuration exige `RequiresElevation` (`DashboardController.cs` L49-50).
  - jellyfin-web monte `configurationpage` sous `ConnectionRequired level='admin'`.
  - Android TV n'affiche aucune page de plugin (`jellyfin12-study.md` §7).
  - Le seul champ de saisie universel est la recherche globale.
- **Tout élément en base est visible par tous ceux qui voient le canal** (`jellyfin12-study.md` §2.3 ; ADR-002 §2).
  Un élément propre à un utilisateur (par exemple un élément qui afficherait un code) fuiterait vers les autres
  utilisateurs.
- **Canaux de communication par utilisateur réellement disponibles** :
  - `ISessionManager.SendMessageCommand(controllingSessionId, sessionId, MessageCommand, …)` (`ISessionManager.cs`
    L137) : message envoyé à une session donnée. Affichage par les clients prioritaires : **NON VÉRIFIÉ** ;
  - playlist appartenant à l'utilisateur, visible de lui seul (`Playlist.cs` L234-260, ADR-002 §4).
- **Stockage.**
  - `PluginConfiguration` est lisible par tout administrateur via `GET /Plugins/{id}/Configuration` : ne jamais y
    mettre de secret (audit F6, `prototype-notes.md` §6.3).
  - `BasePlugin.DataFolderPath` est le dossier d'installation du plugin, probablement remplacé à la mise à jour
    (`jellyfin12-study.md` §8).
  - `IApplicationPaths.DataPath` (L32) est persistant.
  - **Valeur réelle de `DataPath` : `/config/data/data` dans l'image LinuxServer** (`lscr.io/linuxserver/jellyfin:
    12.4ubu2604-ls60`), et non `/config/data`, qui est `ProgramDataPath`. VÉRIFIÉ (L0.8, 2026-11-22) : trousseau de
    la sonde créé sous `/config/data/data/odysee-l0/keys`. Dans tous les ADR, `DataPath/odysee/...` désigne donc
    `IApplicationPaths.DataPath` résolu à l'exécution ; **aucun chemin n'est jamais supposé** (ADR-005, fait 6).
- **Data Protection d'ASP.NET.** Aucun appel `AddDataProtection` dans les sources de Jellyfin v12.4 (grep vide).
  - `AddAuthentication` (`Jellyfin.Server/Extensions/ApiServiceCollectionExtensions.cs` L100) enregistre
    probablement des services Data Protection par défaut. Leur trousseau de clés irait alors dans le profil de
    l'utilisateur du processus, éphémère dans un conteneur si ce profil n'est pas monté : **NON VÉRIFIÉ**.
  - Les assemblies `Microsoft.AspNetCore.DataProtection` et `.Extensions` font partie du framework partagé
    `Microsoft.AspNetCore.App` (constaté en local, 10.0.11). **Présentes et fonctionnelles dans l'image LinuxServer
    12.4 : VÉRIFIÉ (L0.8, 2026-11-22)** : `DataProtectionProvider.Create` réussit (runtime 10.0), aller-retour
    chiffrement/déchiffrement correct, déchiffrement sous un autre *purpose* refusé.
  - **Le fichier de clé maîtresse est écrit en clair** : `key-<guid>.xml` avec `encrypted=False`, aucun chiffreur
    XML n'étant configuré. Le framework l'a créé en **0600**, mais le dossier `keys/` qu'il a créé lui-même était en
    **0755** (umask). VÉRIFIÉ (L0.8, 2026-11-22). Quiconque peut lire le dossier du trousseau peut donc déchiffrer
    tous les secrets.
- **Suppression d'un utilisateur Jellyfin** : `UserDeletedEventArgs` (`Jellyfin.Data/Events/Users/UserDeletedEventArgs.cs`
  L8), consommable par `IEventConsumer<T>` (`MediaBrowser.Controller/Events/IEventConsumer.cs`). L'enregistrement
  depuis un plugin est déduit du code, **NON VÉRIFIÉ**.

## Décision

### 1. Modes d'authentification

| Mode | Statut | Détail |
|---|---|---|
| **Anonyme** | **V1, par défaut pour tout utilisateur** | Catalogue public, lecture des contenus gratuits. Aucun compte Odysee partagé : en mode anonyme, aucun compte n'est utilisé du tout |
| **Device Flow OIDC** (`sso.odysee.com`) | Voie retenue, **bloquée** jusqu'au `client_id` | Client public sans secret, PKCE inutile (Device Flow), portées à définir avec Odysee (`openid offline_access` + audience `odysee-apis`) |
| **Lien magique** (`auth_token`) | **Repli conditionnel**, soumis à l'**arbitrage humain A2** | Seulement si Odysee ne délivre pas de `client_id` et si l'humain l'accepte. Prototype à faire avec le compte de test : reCAPTCHA, création d'un utilisateur anonyme côté Odysee, durée de vie du jeton |
| Identifiant + mot de passe | **Jamais** | §6 : ne pas collecter de mot de passe pour contourner l'absence d'une interface |

### 2. Où l'utilisateur lance la connexion

**a. Voie principale (certaine) : page d'administration, utilisateur par utilisateur.**

- La page de configuration du plugin (administrateur uniquement, ADR-006) liste les utilisateurs Jellyfin avec leur
  état (anonyme, connecté, expiré), sans jamais afficher de jeton.
- Le bouton « Connecter » démarre un Device Flow **pour cet utilisateur** et affiche `user_code` et `verification_uri`
  (`odysee.com/$/activate`).
- L'utilisateur, souvent l'administrateur lui-même dans un foyer, saisit le code sur **n'importe quel appareil** avec
  **son propre** compte Odysee.
- L'administrateur ne voit jamais le jeton obtenu. Il peut seulement déconnecter.
- **Compte lié affiché (RS-F10)** : une fois la connexion obtenue, la page affiche pour cet utilisateur le **nom
  Odysee lié** (nom d'affichage ou canal par défaut, jamais l'adresse e-mail), pour qu'une liaison au mauvais compte
  se voie immédiatement. Bouton « Déconnecter » à côté.
- Limite : il faut un administrateur pour lancer la connexion. C'est documenté.
- **Hameçonnage par code d'appareil (RS-F10)**, documenté pour l'administrateur et l'utilisateur : un tiers peut
  démarrer son propre Device Flow et inciter la victime à saisir le code **du tiers** sur `odysee.com/$/activate` ;
  le tiers obtiendrait alors un jeton du compte Odysee de la victime. Règles affichées à côté du code :
  ne saisir qu'un code affiché par **sa propre** page d'administration Jellyfin, à l'instant, et vérifier le nom
  d'application affiché par Odysee ; un code reçu par message, e-mail ou d'une autre personne ne doit jamais être
  saisi.

**b. Voie secondaire (à prototyper, lot L5-0) : élément partagé « Se connecter à Odysee » à la racine du canal.**

- L'élément est identique pour tous et **ne contient aucun secret** : seulement un texte d'aide.
- Quand un utilisateur U le « lit », le filtre `PlaybackInfo` reconnaît l'élément et démarre un Device Flow pour U
  (identité issue de la session authentifiée).
- Il remet le code **uniquement à U**, par deux canaux :
  1. `SendMessageCommand` vers la session de U, avec le texte « Code Odysee : ABCD-EFGH, à saisir sur
     odysee.com/$/activate (valable N min) » ;
  2. une playlist de U, visible de lui seul, renommée avec le code et l'état de la connexion.
- La réponse `PlaybackInfo` est `NotAllowed` : rien n'est lu.
- **Réserve** : si un client appelle `PlaybackInfo` depuis une simple page de détail, ouvrir la fiche lancerait un
  Device Flow. **Web : non**, VÉRIFIÉ (L0.2, 2026-11-22, 0 requête `PlaybackInfo` sur la page de détail en 3 essais).
  Android et Android TV : **NON VÉRIFIÉS** (Q11, humain). En cas de problème sur ces clients, le flux n'est lancé que
  sur `/Videos/{id}/stream` (vraie lecture), ou pas plus d'une fois toutes les 10 min par utilisateur.
- Même mécanisme pour un élément « Se déconnecter d'Odysee ».
- Si ni le message ni la playlist ne s'affichent sur un client prioritaire, cette voie est abandonnée pour ce client,
  et la limitation est documentée.

**Jamais** : un élément propre à un utilisateur dans le canal, ou un code dans un titre ou une description d'élément.
Ce serait visible des autres utilisateurs (fait cité plus haut). Le risque d'un `user_code` qui fuit : une autre
personne pourrait l'approuver avec **son** compte Odysee, et U se retrouverait connecté au mauvais compte. Les codes
expirent (`expires_in`) et ne sont jamais journalisés.

**Écartés** :

- un terme de recherche « magique » : effet de bord inattendu d'une recherche, et le terme est journalisé par
  Jellyfin en Debug (`SearchManager.cs` L312-316) ;
- une page HTML du plugin hors de l'application web, via les `menuLinks` de `config.json` : obtention du jeton
  utilisateur non vérifiée, inexistante sur Android TV (`jellyfin12-study.md` §7) ;
- l'injection de script dans l'interface web : revient à modifier le client.

### 3. Stockage des secrets

| Aspect | Décision |
|---|---|
| Emplacement | `Path.Combine(IApplicationPaths.DataPath, "odysee", "users", "<userId N>.bin")`. **Un fichier par utilisateur Jellyfin.** Jamais dans `PluginConfiguration` (F6), jamais dans `DataFolderPath`, jamais dans `CachePath` |
| Droits (RS-M7) | **Dossiers d'abord** : `DataPath/odysee`, `keys/` et `users/` créés en **0700** (`Directory.CreateDirectory(path, UnixFileMode)`) **avant** toute initialisation de Data Protection et avant tout fichier. **Fichiers créés directement en 0600** par `FileStreamOptions.UnixCreateMode`, **fichiers temporaires compris** (le renommage conserve le mode du temporaire). Pas de `SetUnixFileMode` après création, qui laisserait une fenêtre. **La pré-création de `keys/` en 0700 est obligatoire** : laissé au framework, ce dossier est créé en 0755 (VÉRIFIÉ, L0.8, 2026-11-22), ce qui rend la clé maîtresse en clair lisible par tout compte du système qui atteint le dossier parent. Au démarrage : contrôle des modes, correction avec un Warning ; un mode non corrigeable désactive l'authentification (et le canal pour la clé d'identité, ADR-002 §1 a). Les fichiers du trousseau Data Protection écrits par le framework sont protégés par le mode 0700 de `keys/` ; le framework les crée déjà en 0600 (VÉRIFIÉ, L0.8), le contrôle au démarrage les y ramène si besoin. **ACL** : sur Synology DSM, des ACL peuvent élargir l'accès au-delà des bits Unix (**NON VÉRIFIÉ**) ; documenté (vérifier les droits du dossier monté, V3 bis). Sous Windows : ACL héritées du dossier de données, limitation documentée |
| Chiffrement | **Trousseau Data Protection propre au plugin** : `DataProtectionProvider.Create(new DirectoryInfo(DataPath/odysee/keys), …)`, nom d'application `Jellyfin.Plugin.Odysee`. Chaque fichier est protégé avec un *purpose* lié à l'utilisateur (`odysee.user-secrets.v1.<userId>`) : un fichier copié sur un autre utilisateur ne se déchiffre pas (refus d'un autre *purpose* VÉRIFIÉ, L0.8, 2026-11-22). Le trousseau de l'hôte n'est **pas** utilisé (emplacement non maîtrisé, fait cité plus haut) |
| Clé de chiffrement de clés (RS-M7), facultative | L'administrateur peut fournir une clé de chiffrement des clés **hors de `DataPath`** (fichier monté en lecture seule, chemin donné par une variable d'environnement, par exemple un secret Docker) : le trousseau est alors protégé par `ProtectKeysWith…` ou par un chiffrement équivalent. Sans elle, le comportement est celui de la ligne suivante. Mise en œuvre exacte : **NON VÉRIFIÉE** (l'essai L0.8 n'a pas testé de clé de chiffrement de clés ; API disponible hors Windows à confirmer au lot L9) |
| Honnêteté du chiffrement (portée réelle, L0.8) | Sans clé de chiffrement de clés, **la clé maîtresse est en clair sur disque** (`encrypted=False`, VÉRIFIÉ, L0.8, 2026-11-22), à côté des données, sous `DataPath/odysee/keys`. Quiconque lit ce dossier peut tout déchiffrer. Le chiffrement ne protège donc que contre la copie ou l'exposition d'un fichier de secrets **sans** le trousseau (copie d'un seul fichier, export de configuration, API de configuration du plugin, sauvegarde partielle), et contre le transfert d'un fichier d'un utilisateur à un autre (*purpose* lié). Il **ne protège pas** contre un accès au dossier `keys/` ni contre un accès complet au système de fichiers. La protection réelle vient des droits (dossiers 0700 imposés par le plugin, fichiers 0600) et de l'isolation du conteneur. À écrire tel quel dans la documentation administrateur |
| Contenu | `access_token`, `refresh_token`, leurs expirations, `sub` Odysee et un nom d'affichage pour l'état. **Pas d'adresse e-mail.** Pour le repli lien magique : `auth_token` |
| Écriture | Atomique (fichier temporaire puis renommage), sous verrou par utilisateur |
| Repli (RS-M7) | Data Protection est présent dans l'image LinuxServer 12.4 (VÉRIFIÉ, L0.8) ; le repli reste nécessaire pour les autres images et en cas d'échec à l'exécution. Si le framework Data Protection est absent de l'image ou échoue : **refus par défaut**, l'authentification est **désactivée** (mode anonyme seul), erreur visible sur la page d'administration. Le stockage JSON 0600 non chiffré n'est possible qu'après **acceptation explicite** de l'administrateur (case à cocher avec avertissement, enregistrée dans la configuration), jamais silencieusement |
| Sauvegarde et restauration (RS-M7) | La sauvegarde native de Jellyfin **ne copie pas** `DataPath/odysee` (`BackupService.cs` L407-456), alors que la restauration recopie tout le dossier `Data` de l'archive (L156). Documentation : sauvegarder `DataPath/odysee` séparément (clé d'identité, ADR-002 §1 a ; trousseau ; secrets) avec les mêmes droits ; après restauration, vérifier les modes 0700/0600 ; une restauration sans `keys/` rend les secrets indéchiffrables (reconnexion nécessaire) et désactive le canal jusqu'à restauration de la clé d'identité. Une sauvegarde qui contient ces fichiers est aussi sensible que les secrets eux-mêmes |

### 4. Cycle de vie des jetons

- **Interrogation du Device Flow** : service de fond, en respectant l'`interval` renvoyé, avec un recul de 5 s sur
  `slow_down`. Abandon à `expires_in`. Au plus une demande en cours par utilisateur, et 10 dans tout le serveur.
  Chaque interrogation porte un `CancellationToken` propre à l'utilisateur, **annulé** par la déconnexion, la
  suppression de l'utilisateur ou un nouveau « Connecter » (RS-M6).
- **Génération et pierre tombale (RS-M6)**, dans l'interface du magasin de secrets **dès la V1** (même si
  l'authentification reste bloquée) :
  - chaque utilisateur a un **compteur de génération** persistant ; toute opération longue (interrogation du Device
    Flow, renouvellement) lit la génération au départ et ne peut écrire que si elle est inchangée
    (`TryWrite(userId, générationAttendue, secret)`, comparaison sous le verrou par utilisateur) ;
  - la déconnexion et la suppression incrémentent la génération et écrivent une **pierre tombale** (fichier sans
    secret, 0600) avant de supprimer le fichier de secrets : un Device Flow ou un renouvellement en vol qui se termine
    après coup **ne réécrit pas** le fichier ;
  - la pierre tombale est levée seulement par un nouveau « Connecter » explicite, qui ouvre une nouvelle génération.
- **Renouvellement** : à l'usage, si l'expiration est à moins de 60 s, par `grant_type=refresh_token`, sous verrou
  par utilisateur (pas de double renouvellement). Échec `invalid_grant` : état « expiré », fichier supprimé, retour au
  mode anonyme, état visible de l'administrateur et, si la voie 2b est validée, de l'utilisateur.
- **Déconnexion** : annulation des interrogations en cours, génération incrémentée et pierre tombale, révocation du
  `refresh_token` au point `/revoke` (observé chez Roku, **NON VÉRIFIÉ** pour notre client), puis **suppression du
  fichier dans tous les cas**, même si la révocation échoue (§6). Ensuite, **liste de purge explicite** (RS-M6,
  ADR-002 §4 point 5) : playlists Odysee de l'utilisateur, dossiers `u:`, dossiers de recherche et entrées
  empreinte → terme de l'utilisateur, entrées des caches indexées par son empreinte, compteurs de quota.
- **Suppression d'un utilisateur Jellyfin** : consommateur `IEventConsumer<UserDeletedEventArgs>`, qui applique la
  même séquence que la déconnexion (annulation, pierre tombale, révocation, suppression, liste de purge). En repli, une tâche quotidienne supprime les fichiers dont l'utilisateur n'existe plus
  (`IUserManager.GetUserById`).
- **Désinstallation** : la documentation indique de supprimer `DataPath/odysee/`. Le plugin ne peut pas réagir de
  façon fiable à sa propre désinstallation.

### 5. Isolation (§6, §11)

- **L'identité Odysee utilisée pour un appel est toujours déduite côté serveur** de l'utilisateur Jellyfin
  authentifié, par un `OdyseeIdentityResolver` unique, couvert par des tests (RS-M5). **Amendé le 2026-11-23
  (résultats L7)** : ce composant n'est pas encore implémenté (reporté au lot L9) ; la lecture (ADR-003 §3a, §8) lit
  le claim `Jellyfin-UserId` directement dans le principal, selon les règles ci-dessous :
  - il lit **uniquement** le claim `Jellyfin-UserId` du principal de la requête (`HttpContext.User`, via
    `IHttpContextAccessor`, ADR-001 §3) ;
  - il n'utilise **jamais** `SearchProviderQuery.UserId` ni le `userId` de `PlaybackInfo` : ces valeurs viennent d'un
    paramètre de requête (`ItemsController.cs` L263-265, L360-363 ; `MediaInfoController.cs` L77, L151-167) qu'un
    administrateur peut faire désigner un autre utilisateur (`RequestHelpers.cs` L67-85) ;
  - si le `userId` demandé diffère du principal, si la requête vient d'une **clé API** (utilisateur `Guid.Empty`) ou
    si elle est anonyme : identité **anonyme** ;
  - la même règle sert au budget de débit (ADR-003 §8), aux quotas et aux dossiers de recherche (ADR-002 §7) ;
  - jamais d'un paramètre d'URL, d'un en-tête du client ni d'un champ de formulaire.
- Les appels authentifiés passent l'en-tête `Authorization` **par requête**, jamais dans `DefaultRequestHeaders`
  d'un client partagé.
- **Aucune réponse authentifiée n'est mise en cache partagé.** Les caches de données utilisateur sont indexés par une
  empreinte de l'utilisateur et vidés à la déconnexion.
- **Aucun point d'API ne renvoie un jeton**, même à un administrateur. L'API d'administration ne renvoie que des
  états.
- **La lecture reste anonyme côté Odysee en V1**, même pour un utilisateur connecté (voie RSS, ADR-003). Un jeton
  utilisateur n'est **jamais** passé à `get` ni à la voie RSS : règle financière (`feasibility-report.md` §5).

### 6. Données Odysee authentifiées : lecture seule

| Donnée | Point (source) | Statut | Usage prévu | Lot |
|---|---|---|---|---|
| Abonnements | `api.odysee.com/subscription/list` (TZ l. 2683, 2784) ou `preference_get` clé `shared` → `subscriptions`/`following` (FE `sync.ts` l. 862-895) | O, non testé | Liste « Abonnements » par utilisateur (ADR-002 §4) | Phase 5 et suivantes |
| Favoris Odysee | `preference_get` `shared` → `builtinCollections.favorites` | O, non testé | Liste « Favoris Odysee » par utilisateur (§5.4 : uniquement les favoris Odysee) | Phase 5 et suivantes |
| À regarder plus tard | `builtinCollections.watchlater` | O | Idem | Plus tard |
| Playlists publiées | `claim_search claim_type=collection`, `collection_resolve` | D + O | Listes publiques (aussi en anonyme) | Phase 4 et suivantes |
| Playlists privées | `unpublishedCollections` | O | **Jamais matérialisées** (privées, ADR-002 §4) | — |
| Historique | `api.odysee.com/user/view_history` | O | Consultation seulement ; **ne remplace jamais** la progression de Jellyfin (§8). Pas de matérialisation de l'historique brut | Plus tard |
| Positions Odysee | `file/last_positions` | O | **Non utilisé** : Jellyfin est la seule autorité de reprise (§8) | — |
| Achats et adhésions | `customer/list`, `membership_v2/check`, `resolve include_purchase_receipt` | O | Message « acheté / membre — lecture impossible via Jellyfin » (ADR-002 §6) | Plus tard |

- **Écritures interdites** : `preference_set`, `subscription/new|delete`, `reaction/react`, `comment.Create`,
  `file/view`, `sync/set`, etc. (`api-inventory.md` §1). Le frontend peut appeler `preference_set` juste après
  `preference_get` : le plugin ne reproduit pas ce comportement. Toute écriture future exige un arbitrage humain
  (ADR-007).
- Toutes ces réponses doivent être vérifiées avec le compte de test dédié (décision humaine du 2026-11-19) avant
  usage. Fixtures anonymisées obligatoires.

## Alternatives écartées

| Alternative | Raison du rejet |
|---|---|
| Réutiliser le `client_id` `odysee-roku` | Usurpation d'identité d'un client tiers |
| Compte Odysee partagé ou d'administration | Interdit (§6) |
| Secrets dans `PluginConfiguration` | Lisibles par les administrateurs via l'API (F6) |
| Trousseau Data Protection de l'hôte | Emplacement non configuré par Jellyfin, peut-être éphémère (fait cité plus haut) |
| Code de connexion dans un élément du canal | Visible des autres utilisateurs |
| Saisie d'un identifiant et d'un mot de passe | §6 |

## Conséquences

- En V1, l'**authentification individuelle n'est pas livrable** (bloquée par un tiers) : critère §18 « Authentification
  individuelle fonctionnelle » **non satisfait** tant qu'Odysee n'a pas délivré de `client_id`. Le mode anonyme est
  livrable.
- L'architecture (interfaces `IOdyseeAuthApi`, magasin de secrets, résolveur d'identité) est prête et testable avec
  un faux serveur OIDC, sans attendre Odysee.
- Sur la page d'administration, l'administrateur peut lancer et retirer les connexions, sans jamais lire un jeton.
- Les préférences utilisateur du §10 (connexion, déconnexion, mode anonyme) ne sont réalisables qu'**avec un
  administrateur**, ou par la voie 2b si elle est validée sur les clients (ADR-006 §3).

## Vérification

| # | Contrôle | Type | Responsable |
|---|---|---|---|
| V1 | Device Flow complet contre un faux serveur OIDC (succès, `authorization_pending`, `slow_down`, `expired_token`, `access_denied`), renouvellement et révocation | Intégration | expert authentification |
| V2 | Fichier d'Alice copié sous le nom de Bob : déchiffrement refusé | Unitaire | expert sécurité |
| V3 | Droits 0700/0600 **dès la création** (dossiers avant Data Protection, fichiers et temporaires par `UnixCreateMode`, aucune fenêtre observable avec un `umask` 000) ; correction si droits trop larges ; en conteneur, `keys/` en 0700 et non 0755 (valeur du framework seul, constatée en L0.8) | Unitaire (Linux) + conteneur | expert sécurité |
| V3 bis | Droits et ACL réels du dossier `DataPath/odysee` sur le DS923+ (dossier monté) | Humain sur le NAS | humain |
| V3 ter | Data Protection indisponible → authentification désactivée, aucun fichier non chiffré écrit ; après acceptation explicite → JSON 0600 | Unitaire | expert sécurité |
| V4 | Aucun jeton dans les journaux, les réponses d'API d'administration, `PluginConfiguration` ou `CachePath` | Intégration + conteneur (grep) | expert sécurité |
| V5 | Identité : impossible d'agir pour Bob en passant son Id en paramètre, en-tête ou corps, **y compris en tant qu'administrateur** (`userId=<Bob>`) et par clé API → anonyme (RS-M5) | Intégration | expert sécurité |
| V5 bis | RS-M6 : déconnexion pendant un Device Flow en attente et pendant un renouvellement (faux OIDC qui répond après la déconnexion) → aucun fichier de secrets réécrit ; génération incrémentée ; interrogation annulée ; liste de purge exécutée | Intégration | expert authentification |
| V5 ter | RS-F10 : nom Odysee lié affiché après connexion ; aucun e-mail ; texte anti-hameçonnage présent à côté du code | Conteneur | expert tests |
| V6 | Data Protection disponible dans l'image `lscr.io/linuxserver/jellyfin:12.4ubu2604-ls60`. VÉRIFIÉ (L0.8, 2026-11-22) : `DataProtectionProvider.Create` OK, aller-retour correct, autre *purpose* refusé, clé maîtresse en clair (0600) dans un dossier créé en 0755, `DataPath=/config/data/data`. Clé de chiffrement de clés : non testée | Conteneur (L0) | orchestrateur |
| V7 | `SendMessageCommand` affiché par Web, Android et Android TV ; playlist par utilisateur visible de son seul propriétaire | Conteneur + humain (L5-0) | humain |
| V8 | Suppression d'un utilisateur Jellyfin : fichier supprimé | Conteneur | expert tests |
| V9 | Avec le compte de test : forme réelle des réponses du §6, anonymisées en fixtures | Test réel | expert Odysee |
