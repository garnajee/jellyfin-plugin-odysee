# Plan de mise en œuvre — phases 3 à 8

Amendé le 2026-11-20 (revue sécurité)

Amendé le 2026-11-22 (résultats L0)

Amendé le 2026-11-23 (résultats L7)

- Amendements : tests d'acceptation des lots L0, L2, L4 à L9 et L12, nouvelles vérifications L0.4 bis et L0.11 à
  L0.13, questions Q12 à Q16 (constats `RS-` de la revue sécurité de phase 2, README §4 bis).
- Amendements du 2026-11-22 : lot L0 terminé pour L0.1 à L0.10 (`docs/phase3/l0-results.md`), tests d'acceptation de
  L4, L5, L7 et L9 ajustés, questions Q2, Q6, Q10, Q11 et Q13 mises à jour (README §4 ter).
- Amendements du 2026-11-23 : statut du lot L7 (`docs/playback/README.md`), reports vers L8 et L9, état de L0.13
  (README §4 quater).
- Statut : **proposé** (phase 2, 2026-11-20). L'orchestrateur attribue les lots et valide chaque rapport.
- Règles communes :
  - aucun build Docker hors de `scripts/docker-build-lock.sh`, ni sans demande de l'orchestrateur ;
  - aucun commit ni push par les agents ;
  - un test non exécuté n'est jamais déclaré réussi.
- Agents (`.claude/agents/`) : `jellyfin-architect`, `jellyfin-api-expert`, `odysee-expert`, `backend-developer`,
  `playback-expert`, `library-expert`, `auth-expert`, `cache-expert`, `security-expert`, `test-expert`,
  `docker-expert`, `performance-expert`, `documentation-expert`, `independent-auditor`.

## Vue des dépendances

```mermaid
flowchart TD
  L0[L0 Prototypes de levée de risques] --> L7
  L0 --> L4
  L0 --> L6
  L1[L1 Socle et CI] --> L2[L2 Domaine et garde]
  L1 --> L3[L3 Clients Odysee + fixtures]
  L2 --> L3
  L3 --> L4[L4 Catalogue + conservation]
  L4 --> L5[L5 Recherche]
  L1 --> L6[L6 Cache disque + images anti-SSRF]
  L3 --> L6
  L4 --> L7[L7 Lecture]
  L2 --> L7
  L6 --> L7
  L1 --> L8[L8 Administration + statistiques]
  L7 --> L8
  L1 --> L9[L9 Authentification avec faux OIDC]
  L9 --> L10[L10 Listes par utilisateur]
  L4 --> L10
  L10 --> L11[L11 Interactions : documentation et lecture seule]
  L7 --> L12[L12 Performance NAS]
  L5 --> L12
  L8 --> L13[L13 Audit de fin de lots]
  L12 --> L13
```

L0 et L1 peuvent démarrer en parallèle. **L0 conditionne** les choix « source dynamique », « orientation vers le
relais » et « fournisseur d'images ». Chaque décision a un repli déjà écrit dans son ADR. Au 2026-11-22, ces trois
choix sont confirmés (sur le Web pour l'orientation) ; seuls les essais Android et Android TV peuvent encore activer
un repli (ADR-003 §1, §2).

## Lots

### L0 — Prototypes de levée de risques (début de phase 3)

- **Agents** : `backend-developer` (code jetable sur une branche de prototype), `playback-expert` (scénarios),
  orchestrateur (conteneur), humain (clients réels).
- **Fichiers** : branche de prototype seulement ; résultats dans `docs/phase3/l0-results.md`.
- **Statut : terminé pour L0.1 à L0.10 (2026-11-20 et 2026-11-22)**, voir
  [`docs/phase3/l0-results.md`](../phase3/l0-results.md) et le tableau des résultats sous la liste. Le code du
  prototype est jetable (branche `exp/phase3-l0-risk-prototypes`) et ne doit pas être fusionné ; les vérifications
  sont à rejouer sur le code des lots concernés.

| # | Question | Critère d'acceptation | Repli si échec |
|---|---|---|---|
| L0.1 | Source dynamique (`IRequiresMediaInfoCallback`, `MediaSources` vides) | `PlaybackInfo` : une seule source, sans doublon d'Id ; aucun ffprobe ; bouton Lecture affiché sur le Web ; `Fields=MediaSources` sans appel Odysee | Source statique sans jeton (ADR-003 §2) |
| L0.2 | Orientation vers le relais par les drapeaux de réponse (`SupportsDirectPlay=false`, `SupportsDirectStream=true`, `IsRemote=false`, `Path=null`) | Web (Chromium sans interface, local) : requête vers `/Videos/{id}/stream.mp4?Static=true` ; saut après 11 min : 206. Humain : Android, Android TV (2 lecteurs). Relever aussi si un client appelle `PlaybackInfo` depuis une page de détail sans lire : **si oui, la réservation et la sonde passent à la première requête de flux** (ADR-003 §2, §8, RS-H1) | `Path` = relais natif avec `ApiKey` du demandeur, posé sur la copie de la réponse seulement (ADR-003 §1, RS-M2) |
| L0.3 | `IAuthorizationService` + politique par défaut appelés depuis un filtre | Utilisateur sans accès distant hors réseau local → refus ; hors planning parental → refus | Réimplémentation des 3 contrôles (ADR-003 §3a) |
| L0.4 | Marqueur User-Agent transmis par le relais natif via `RequiredHttpHeaders` | Le point loopback reçoit le marqueur ; le ticket déposé par `StreamGuardFilter` est consommé par le GET loopback de la même requête (RS-M1) | Ticket + garde loopback seuls |
| L0.4 bis | RS-F4 : le marqueur est-il renvoyé au CDN quand le relais suit la 302 ? | Serveur de test jouant le CDN derrière la 302 : User-Agent reçu consigné | — (le marqueur est conçu pour que cette fuite soit sans effet ; documenter le résultat) |
| L0.5 | `IDynamicImageProvider` + `IDisableMediaSourceDisplay` | Miniature affichée, aucun fournisseur de métadonnées tiers sollicité | Point d'image loopback (ADR-005 §1) |
| L0.6 | Conservation : suppression puis recréation sous un dossier sans parent, avec suffixe de génération (ADR-002 §3 bis) | Même Id, reprise rattachée, présence dans `/UserItems/Resume` ; **seconde recréation moins de 3 h après la première** ; survie à `CleanDatabaseScheduledTask` | Réévaluer : un dossier « Conservés » visible et partagé (fuite) devient un arbitrage humain |
| L0.7 | `AddHostedService` depuis le registrateur | Le service démarre | `IScheduledTask` |
| L0.8 | Data Protection présent dans l'image LinuxServer 12.4 ; protection du trousseau par une clé de chiffrement de clés hors `DataPath` (RS-M7) | `DataProtectionProvider.Create` fonctionne ; API de protection du trousseau disponible sous Linux | **Authentification désactivée** ; JSON 0600 non chiffré seulement après acceptation explicite de l'administrateur (RS-M7) |
| L0.9 | Cause du premier appel de recherche presque vide | Journal Debug horodaté qui explique le phénomène | — (l'attente bornée s'applique dans tous les cas) |
| L0.10 | Adresse loopback quand des interfaces précises sont configurées | Le relais atteint le point du plugin | Documenter la configuration requise |
| L0.11 | RS-M5 : `IHttpContextAccessor` résolu dans le fournisseur de recherche découvert par `GetExports`, `HttpContext.User` disponible pendant `SearchAsync` | Le principal est lu ; un `userId` d'un autre utilisateur est détecté | Recherche toujours traitée en anonyme (aucun dossier par utilisateur) |
| L0.12 | RS-F8 : noms placés dans `Studios` : entités Studio créées, survivent-elles à la purge des éléments ? sont-elles journalisées ? | Constat consigné | Ne plus remplir `Studios` (chaîne seulement dans l'`Overview`) |
| L0.13 | RS-F5 : nginx par défaut sur le même hôte, avec et sans `KnownProxies` | Requête externe vers `/Odysee/Relay/{claim}` refusée dans tous les cas (ADR-003 V5 bis) | — (bloquant pour L7 ; nginx par défaut vérifié au lot L7, `KnownProxies` non joué) |

**Résultats du lot L0** (détail et journaux dans `docs/phase3/l0-results.md`) :

| # | Résultat | Suite |
|---|---|---|
| L0.1 | **Confirmé** | ADR-003 §2 retenu ; repli statique non nécessaire sur le Web |
| L0.2 | **Confirmé sur le Web** (Chromium, Firefox ; saut tardif → 206 ; page de détail sans `PlaybackInfo`) | Android, Android TV : **en attente de l'humain** (liste H1 à H10). Repli `PathApiKey` prêt, non activé |
| L0.3 | **Confirmé** | Repli « réimplémentation » abandonné ; Guid utilisateur non vide exigé |
| L0.4 | **Confirmé** pour le marqueur ; le ticket à usage unique n'a **pas** été testé (le prototype utilisait le permis de 60 s) | Ticket à valider au lot L7 |
| L0.4 bis | **Partiel** : CDN en 206 avec le marqueur comme User-Agent ; en-tête non capturé côté CDN | Documenté (ADR-003 §3b) |
| L0.5 | **Confirmé** | Point d'image loopback abandonné |
| L0.6 | **Confirmé sauf « présent dans `/UserItems/Resume` »** | Décision humaine du 2026-11-22 : limitation acceptée et documentée (ADR-002 §3) |
| L0.7 | **Confirmé** | `IScheduledTask` inutile pour ce besoin |
| L0.8 | **Confirmé** pour Data Protection ; clé de chiffrement de clés non testée | Portée réelle du chiffrement documentée, `keys/` en 0700 (ADR-004 §3) ; clé de chiffrement de clés à tester au lot L9 |
| L0.9 | **Expliqué** (deux causes mesurées) | ADR-002 §8 corrigé ; mécanisme à valider au lot L5 |
| L0.10 | **Confirmé** ; HTTPS seul non testé | HTTPS seul à vérifier au lot L7 |
| L0.11 | **Non exécuté** | À vérifier au début du lot L5 (repli : recherche toujours anonyme) |
| L0.12 | **Non exécuté** | À vérifier au lot L4 (repli : ne plus remplir `Studios`) |
| L0.13 | **Non exécuté** en L0 | **Partiellement levé au lot L7 (2026-11-23)** : nginx par défaut sur le même hôte refusé par le marqueur (et par l'en-tête de transfert si le client envoie `X-Forwarded-For`). Avec `KnownProxies` renseigné : **NON VÉRIFIÉ**, reste ouvert |

### L1 — Socle, structure, CI (phase 3)

- **Agents** :
  - `jellyfin-architect` : solution, `Directory.Build.props`, `Directory.Packages.props`, `build.yaml` ;
  - `backend-developer` : squelette des couches, DI, configuration, journalisation, statistiques ;
  - `test-expert` : CI et projets de test.
- **Fichiers** :
  - `Jellyfin.Plugin.Odysee.sln`, `Directory.Build.props`, `Directory.Packages.props`, `packages.lock.json`,
    `build.yaml` ;
  - `.github/workflows/ci.yml`, `scripts/package.sh` ;
  - `src/.../Plugin.cs`, `PluginServiceRegistrator.cs`, `Configuration/*`, `Security/LogRedactor.cs`,
    `Diagnostics/*`, `Odysee/Abstractions/*` ;
  - `tests/Jellyfin.Plugin.Odysee.IntegrationTests/`.
- **Tests d'acceptation** :
  - CI verte ; artefact absent si un test est cassé ;
  - test d'architecture des dépendances entre couches ;
  - test de `LogRedactor` ;
  - `PluginConfiguration` ne contient aucune propriété secrète (test de réflexion) ;
  - chargement en conteneur (`Active`).

### L2 — Domaine et garde financière (phase 3)

- **Agents** : `backend-developer` ; relecture par `security-expert`.
- **Fichiers** : `Domain/ClaimAccessGuard.cs`, `VerifiedFreeClaim.cs`, `TagNormalizer.cs`, `ContentPolicy.cs`,
  `ItemIdentity.cs` ; tests repris du prototype et étendus.
- **Tests d'acceptation** (ADR-003 V9, ADR-002 V1 et V8) :
  - F1 (montant négatif, date illisible, U+200B), F3 (`.`, `..`) ;
  - tags matures normalisés ;
  - formule d'Id figée **avec une clé de test fixe** : `ExternalId = hex(HMAC-SHA256(clé, "odysee:item:" + claim))[0..32]`,
    domaines `odysee:item:`/`odysee:folder:` distincts (ADR-002 §1, RS-M3). Le code actuel de
    `Domain/ItemIdentity.cs` et de `ClaimMapper` (prototype : `ExternalId = claim_id`) doit être aligné ;
  - test de mutation manuel : le prix désactivé fait échouer les tests.

### L3 — Clients Odysee remplaçables et fixtures réelles (phase 4)

- **Agents** : `odysee-expert` (capture et anonymisation des fixtures, liste complète des tags matures, test du
  redimensionneur de miniatures) ; `backend-developer` (implémentation).
- **Fichiers** : `Odysee/Http/SdkProxyClient.cs`, `LighthouseClient.cs`, `RssStreamLocator.cs`, `OdyseeHttpErrors.cs` ;
  `tests/fixtures/odysee/*.json`.
- **Tests d'acceptation** :
  - rejeu des fixtures ;
  - un gestionnaire HTTP espion prouve **zéro** appel RSS ou `get` pour les claims payants, membres, location, non
    répertoriés et programmés ;
  - aucune redirection suivie ;
  - réessai unique, disjoncteur (ADR-001 V3).

### L4 — Catalogue et conservation (phase 4)

- **Agents** : `library-expert` (conception détaillée), `backend-developer`.
- **Fichiers** : `Catalog/OdyseeChannel.cs`, `FolderCatalog.cs`, `ClaimMapper.cs` (`OfficialRating`, pas d'`ImageUrl`,
  titres `[Payant]`, pas de `People`, `Overview` en texte brut), `RetentionRegistry.cs`, `RetentionService.cs`,
  `Security/PluginKeyStore.cs` (clé d'identité).
- **Tests d'acceptation** (ADR-002 V1 bis, V1 ter, V2, V3, V7, V8, V9, V11, V12) :
  - clé d'identité : création 0600, absence ou incohérence → canal désactivé sans régénération (RS-M3) ; une base du
    prototype (`ExternalId` de 40 hexadécimaux) ne déclenche pas l'alerte et ses éléments sont purgés au listage
    suivant ;
  - claim retrouvé par `ProviderIds` + vérification HMAC ; `ExternalId` forgé → aucune source ;
  - test par réflexion « aucune URL d'éditeur » ; pas d'`ISupportsMediaProbe` ; `ContentType = Clip` (RS-F1) ;
  - `Overview` en texte brut (RS-F7) ;
  - « Tendances » et « Récents » sans appel de flux ;
  - un élément regardé, sorti de son dossier, est recréé sous `retention` avec le même Id et sa reprise ; la lecture
    rouverte repart de la bonne position ; l'élément est **absent** de `/UserItems/Resume` (limitation acceptée,
    ADR-002 §3 point 6 : le test signale tout changement de ce comportement) ; seconde recréation moins de 3 h après
    la première (suffixe de génération) ;
  - L0.12 (entités Studio) vérifié en conteneur, ou `Studios` laissé vide ;
  - chemins lus dans `IApplicationPaths` (`DataPath` = `/config/data/data` dans l'image de test, jamais supposé) ;
  - aucune bascule de parent ;
  - claim payant affiché `[Payant]` avec `NotAllowed`.

### L5 — Recherche (phase 4)

- **Agents** : `library-expert`, `backend-developer` ; relecture par `security-expert`.
- **Fichiers** : `Search/OdyseeSearchProvider.cs`, `SearchMaterializer.cs`, `SearchFolderStore.cs`.
- **Tests d'acceptation** (ADR-002 V4 à V6, V13 à V15) :
  - terme absent de la base et du cache des canaux ;
  - `SearchAsync` ne lève jamais, annulation comprise, et rend une liste partielle ; aucun Warning de l'hôte avec le
    terme (RS-M4) ;
  - identité lue dans le principal seul ; administrateur avec `userId=<Bob>`, clé API → anonyme (RS-M5) ;
  - quota de nouveaux termes par utilisateur (RS-H1) ;
  - quota de 10/50 et purge à 1 h ;
  - L0.11 vérifié en conteneur avant le reste du lot (sinon recherche toujours traitée en anonyme) ;
  - attente bornée à 6 s **couvrant le rafraîchissement de création** : au premier appel, les éléments renvoyés sont
    visibles dans la réponse de recherche (et non 1 à 3 sur 20, L0.9) ;
  - client qui abandonne à 0,5 s : aucun Warning `Search provider "Odysee" failed` de l'hôte, matérialisation
    poursuivie, entrée « en vol » conservée jusqu'à sa fin, appel suivant servi sans nouvelle série d'appels Odysee
    (ADR-002 V6, V17) ;
  - élément de recherche lu partiellement : reprise conservée en le rouvrant, absent de « Reprendre » (limitation
    acceptée, documentée) ;
  - recherche par URL `odysee.com`, `lbry://` et `claim_id` ;
  - un utilisateur sans accès au canal n'obtient aucun résultat.

### L6 — Cache disque, cache mémoire, miniatures anti-SSRF (phases 4 et 8)

- **Agents** : `cache-expert` (cache disque et mémoire), `security-expert` (récupérateur, politique d'IP),
  `backend-developer` (fournisseur d'images).
- **Fichiers** : `Caching/DiskCache.cs`, `BoundedMemoryCache.cs`, `Security/IpAddressPolicy.cs`,
  `Images/SafeImageFetcher.cs`, `OdyseeImageProvider.cs`.
- **Tests d'acceptation** (ADR-005 V1 à V9, V2 bis à V2 quater) :
  - table de la politique d'IP, IPv6 en liste blanche `2000::/3` et nouvelles plages IPv4 (RS-F3) ;
  - dimensions d'image bornées dans l'en-tête, GIF borné (RS-M8) ;
  - aucun repli direct vers l'hôte de l'éditeur par défaut (RS-F2) ;
  - redirections et reliaison DNS refusées ;
  - **piège SSRF en conteneur sans aucune requête reçue** ;
  - 500 Mo jamais dépassés sous concurrence ;
  - écriture atomique ;
  - expiration à 15 min.

**E1 doit être fermé avant toute installation hors environnement de test.**

### L7 — Lecture (phase 6)

- **Statut (2026-11-23)** : code livré, essais en conteneur du 2026-11-23 consignés dans `docs/playback/README.md`
  et intégrés dans l'ADR-003 (« Amendement L7 », marqueurs « VÉRIFIÉ (L7, 2026-11-23) »). **Lot non clos** : essais
  humains Android et Android TV (H1 à H10) à faire. Restent **NON VÉRIFIÉS** : Android et Android TV, HTTPS seul,
  nginx avec `KnownProxies`, gel du budget après un vrai 429 d'Odysee (tests unitaires seulement), NAS (V10, L12),
  Firefox non rejoué. Non implémentés et reportés : filet `PlaybackStart` (ADR-003 §6), option « refuser si le codec
  n'a pas pu être vérifié » (L8), `OdyseeIdentityResolver` (L9).

- **Agents** : `playback-expert` (sonde MP4, scénarios), `backend-developer`, `security-expert` (filtre, point
  loopback, budget).
- **Fichiers** : `Playback/DynamicSourceFactory.cs`, `Mp4CodecProbe.cs`, `CodecStore.cs`, `SignedUrlResolver.cs`,
  `RelayController.cs`, `PlaybackGate.cs`, `RelayTicketStore.cs`, `RelayMarker.cs`, `StreamGuardFilter.cs`,
  `PlaybackInfoFilter.cs`, `Security/LoopbackGuard.cs`, `Security/RateLimiter.cs`, `Security/RedirectTargetValidator.cs`. Suppression de `PlayTokenService`, `PlayPathBuilder` et des routes `/Odysee/Play` et
  `/Odysee/Stream`.
- **Tests d'acceptation** (ADR-003 V1 à V11, V5 bis à V5 sexies, V8 bis, V8 ter) :
  - relais anonyme ou par clé API → **réponse identique à celle d'un Id inconnu** (Id aléatoire, amendé L7), y compris sur les actions refusées (RS-M3) ;
  - point loopback : refus sans marqueur, avec le marqueur d'un autre claim ou d'une heure trop ancienne, **sans
    ticket** ou avec un ticket expiré ou consommé, avec en-têtes de transfert ou un `Host` étranger (RS-M1, RS-F4) ;
  - une action absente de la liste de refus n'obtient aucun ticket (RS-M1) ;
  - `PlaybackInfo` GET et POST, erreurs comprises : aucune source Odysee avec `Path`, `RequiredHttpHeaders` ou
    `TranscodingUrl` ; source en cache inchangée ; `ApiKey` jamais visible d'un autre utilisateur (RS-M2) ;
  - `Location` invalide → pas de 302 ; sonde sans 206 → pas de mise en cache (RS-M9) ;
  - test à deux utilisateurs (`FakeTimeProvider`) : seau ≤ max(1, global − 1), réservation rendue après 30 s,
    3 spectateurs d'un même claim sans 429, 2 relais par utilisateur et plafond global (RS-H1) ;
  - nginx par défaut sur le même hôte : refus (L0.13, RS-F5), y compris conteneur en mode réseau hôte ;
  - éligibilité : décision d'après le `SupportsDirectPlay` calculé par le serveur avant réécriture (profil compatible →
    `SupportsDirectStream=true` ; incompatible → `NoCompatibleStream`, ADR-003 V12) ;
  - source dynamique avec `IsRemote=false` ; `Fields=MediaSources` = `Placeholder` sans appel du rappel ;
  - rappel déclenché par la route de flux après expiration du cache de 5 min : réservation de `StreamGuardFilter`
    avant le rappel (ADR-003 V13) ;
  - clé API (Guid utilisateur vide) et requête anonyme → réponse identique à celle d'un Id inconnu (le prototype
    répondait 401) ;
    raison d'un refus de la politique (accès distant, planning) recalculée et journalisée ;
  - ticket à usage unique consommé par le GET loopback de la même requête (non couvert par L0) ;
  - adresse loopback avec interface précise (vérifiée en L0.10) et HTTPS seul (non testé) ;
  - environnement de test remis à zéro avant le premier essai du modèle dynamique (sources statiques enregistrées,
    `docker/test/README.md`) ; essais Web sans falsification de `canPlayType` (Chromium décode le H.264) ;
  - documentation : « DirectStream » au tableau de bord, marqueur visible du CDN, textes d'erreur Web et second
    dialogue générique ;
  - essais humains Android et Android TV (liste H1 à H10 de `l0-results.md`) avant la clôture du lot ;
  - routes de transcodage, sous-titres, pièces jointes et trickplay → 403, sans ffmpeg ;
  - sonde : au plus 3 requêtes et 4 Mio, codecs corrects sur les fixtures ;
  - 3ᵉ claim distinct en moins de 120 s → `RateLimitExceeded` ;
  - saut après 11 min : 206 ;
  - reprise inchangée.

### L8 — Administration et statistiques (phases 3 et 8)

- **Agents** : `backend-developer` ; `documentation-expert` (textes de la page) ; relecture par `security-expert`.
- **Fichiers** : `Admin/AdminController.cs`, `Configuration/configPage.html` (`EmbeddedResource`),
  `Diagnostics/PluginMetrics.cs`, `RecentErrors.cs`.
- **Tests d'acceptation** (ADR-006 V1 à V8) : 401/403/200 selon le rôle ; page sans données intégrées ; bornes de
  configuration ; erreurs nettoyées ; interrupteur général ; refus ventilés par empreinte d'utilisateur sans Id ni nom
  (RS-H1) ; alerte et réinitialisation explicite de la clé d'identité (RS-M3).
- **Reports du lot L7** : option « refuser la lecture si le codec n'a pas pu être vérifié » (ADR-003 §5), réglage
  d'administration du budget de débit (ADR-003 §8).

### L9 — Authentification, testée contre un faux fournisseur OIDC (phase 5)

- **Report du lot L7** : extraire `OdyseeIdentityResolver` (ADR-004 §5) ; la lecture lit pour l'instant le claim
  `Jellyfin-UserId` directement dans le principal.

- **Agents** : `auth-expert`, `security-expert`.
- **Fichiers** : `Odysee/Abstractions/IOdyseeAuthApi.cs`, `Auth/DeviceFlowService.cs`, `UserSecretStore.cs`,
  `OdyseeIdentityResolver.cs`, section « Comptes » de la page d'administration.
- **Tests d'acceptation** (ADR-004 V1 à V5, V3 ter, V5 bis, V5 ter, V8) : Device Flow complet contre un faux serveur ;
  chiffrement lié à l'utilisateur ; droits 0700/0600 dès la création, temporaires compris, `keys/` en 0700 en
  conteneur (le framework seul le crée en 0755, L0.8) ; clé de chiffrement de clés facultative testée (non couverte
  par L0.8) ; Data Protection absent →
  authentification désactivée sauf acceptation explicite (RS-M7) ; aucun jeton exposé ; identité impossible à forcer,
  même par un administrateur ou une clé API (RS-M5) ; déconnexion pendant un Device Flow ou un renouvellement en vol →
  aucun fichier réécrit, purge explicite (RS-M6) ; nom Odysee lié affiché (RS-F10).
- **Dès L1/L9 (avant le `client_id`)** : l'interface du magasin de secrets porte la génération et la pierre tombale
  (RS-M6).
- **Mise en service réelle** : **bloquée** par le `client_id` (A8). Test réel avec le compte de test dédié dès qu'il
  sera fourni.

### L10 — Listes par utilisateur (phases 5 et 7)

- **Agents** : `library-expert`, `auth-expert` ; humain pour les clients.
- **L5-0, prototype** : playlist par utilisateur (visibilité, affichage sur Web, Android et Android TV), élément
  partagé « Se connecter » + `SendMessageCommand` (ADR-004 §2b).
- **Ensuite** : abonnements et favoris Odysee en lecture seule (ADR-004 §6). Dossiers par utilisateur avec suffixe de génération (ADR-002 §3 bis).
- **Tests d'acceptation** : ADR-002 V10, ADR-004 V7 ; la liste d'Alice est invisible pour Bob.

### L11 — Interactions (phase 7)

- **Agents** : `documentation-expert`, `library-expert`.
- **Livrable** : documentation de la matrice de l'ADR-007, inventaire humain des gestes natifs (ADR-007 V1). Aucune
  écriture Odysee sans arbitrage A6. Le résumé des commentaires en lecture seule est optionnel, après la V1.

### L12 — Performance et environnement NAS (phase 8)

- **Agents** : `performance-expert`, `docker-expert`.
- **Mesures** :
  - mémoire au repos et en charge (5 utilisateurs, 3 recherches simultanées, 2 lectures) ;
  - débit sortant du relais ;
  - effet du verrou global de navigation lors d'une panne Odysee simulée (disjoncteur) ;
  - taille des copies d'images de Jellyfin ;
  - **quotas de recherche** (RS-F9) : dossiers réellement créés par session de recherche sur le Web et Android TV,
    coût en base, pertinence de 10 par utilisateur et 50 au total ;
  - concurrence des relais : comptage des relais actifs par `Response.OnCompleted`, plafond global par défaut (RS-H1).
- **Acceptation** : pas de dégradation notable de Jellyfin ; caches dans leurs bornes ; résultats consignés.

### L13 — Audit de fin de lots (avant la phase 9)

- **Agent** : `independent-auditor`.
- Revue complète du code et des ADR. Re-test des réserves E1, M1 à M6 et F1 à F11 (phase 0) et des constats RS-H1,
  RS-M1 à RS-M9, RS-F1 à RS-F10 (revue de phase 2).

## Questions ouvertes

| # | Question | Qui peut répondre | Bloque |
|---|---|---|---|
| Q1 | `client_id` OIDC (Device Flow, audience `odysee-apis`) et confirmation que la voie RSS est acceptable pour un serveur tiers | **Humain → Odysee** (message à envoyer, A8) | L9, mise en service ; pérennité de la lecture |
| Q2 | Comportement de chaque client avec les drapeaux de `PlaybackInfo` ; affichage de `NotAllowed`/`RateLimitExceeded` ; ExoPlayer et la 302 | **Web répondu** (L0.2 : relais natif, saut tardif 206, textes d'erreur relevés) ; **humain** pour Android et Android TV | L7 |
| Q3 | En-têtes ajoutés par le proxy inverse DSM ; mode réseau du conteneur sur le DS923+ | **Humain** sur le NAS | Validation du point loopback en production |
| Q4 | Valeurs réelles de limite de débit d'Odysee (claims distincts, fenêtre) | `odysee-expert` (mesure prudente, sans dépasser) ou Odysee | Réglage par défaut du budget |
| Q5 | Liste complète des tags matures ; exhaustivité du filtre | `odysee-expert` | L2, L3 |
| Q6 | Redimensionneur `thumbnails.odycdn.com` : comportement réel | **Partiellement répondu** (L0.5 : 200 `image/webp`, 6 à 54 Kio) ; hôte de redirection et URL hostile : `odysee-expert` | L6 |
| Q7 | La chaîne d'envoi web d'Odysee rend-elle les MP4 faststart ? | `odysee-expert` | Optimisation de la sonde seulement |
| Q8 | Exigences de soumission au catalogue officiel Jellyfin | `documentation-expert` (phase 10) | Phase 10 |
| Q9 | Arbitrages A1 à A7 (README §5) | **Humain** | Valeurs par défaut, CI |
| Q11 | Quels clients appellent `PlaybackInfo` sans lire (page de détail) ? Conditionne la règle de réservation (ADR-003 §2) et la voie de connexion ADR-004 §2b | **Web répondu** (L0.2) : la page de détail n'appelle pas `PlaybackInfo` (0 requête en 3 essais). Android et Android TV : **en attente de l'humain** (essai H2) | L7, L10 |
| Q10 | Comportement de `MetadataService` (rattachement des UserData) pour un élément de canal recréé | **Répondu** (L0.6) : UserData rattachées après le rafraîchissement, même Id, reprise effective | — |
| Q12 | RS-F7 : jellyfin-web 12.4 interprète-t-il l'`Overview` (Markdown, HTML, DOMPurify) comme la 10.11 ? | Orchestrateur (lecture du code jellyfin-web 12.4, navigateur sans interface) | Confort seulement (le texte brut s'applique dans tous les cas) |
| Q13 | RS-F4 : `SocketsHttpHandler` recopie-t-il `User-Agent` vers la cible d'une redirection ? | **Partiellement répondu** (L0.4) : CDN en 206 avec le marqueur, recopie déduite du comportement de .NET ; capture côté CDN non faite | Documentation (faite, ADR-003 §3b) |
| Q14 | RS-F9 : valeurs réelles des quotas de recherche | `performance-expert` (L12) | Réglage par défaut |
| Q15 | RS-M7 : ACL Synology sur le dossier monté `DataPath` | **Humain** sur le NAS | Documentation d'installation |
| Q16 | RS-M3 : procédure de sauvegarde de `DataPath/odysee` (clé d'identité) à intégrer au guide d'installation | `documentation-expert` | Phase 9 |
