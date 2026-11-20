# Plan de mise en œuvre — phases 3 à 8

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
relais » et « fournisseur d'images ». Chaque décision a un repli déjà écrit dans son ADR.

## Lots

### L0 — Prototypes de levée de risques (début de phase 3)

- **Agents** : `backend-developer` (code jetable sur une branche de prototype), `playback-expert` (scénarios),
  orchestrateur (conteneur), humain (clients réels).
- **Fichiers** : branche de prototype seulement ; résultats dans `docs/phase3/l0-results.md`.

| # | Question | Critère d'acceptation | Repli si échec |
|---|---|---|---|
| L0.1 | Source dynamique (`IRequiresMediaInfoCallback`, `MediaSources` vides) | `PlaybackInfo` : une seule source, sans doublon d'Id ; aucun ffprobe ; bouton Lecture affiché sur le Web ; `Fields=MediaSources` sans appel Odysee | Source statique sans jeton (ADR-003 §2) |
| L0.2 | Orientation vers le relais par les drapeaux de réponse (`SupportsDirectPlay=false`, `SupportsDirectStream=true`, `IsRemote=false`, `Path=null`) | Web (Chromium sans interface, local) : requête vers `/Videos/{id}/stream.mp4?Static=true` ; saut après 11 min : 206. Humain : Android, Android TV (2 lecteurs). Relever aussi si un client appelle `PlaybackInfo` depuis une page de détail sans lire | `Path` = relais natif avec `ApiKey` du demandeur (ADR-003 §1) |
| L0.3 | `IAuthorizationService` + politique par défaut appelés depuis un filtre | Utilisateur sans accès distant hors réseau local → refus ; hors planning parental → refus | Réimplémentation des 3 contrôles (ADR-003 §3a) |
| L0.4 | Marqueur User-Agent transmis par le relais natif via `RequiredHttpHeaders` | Le point loopback reçoit le marqueur | Permis + garde loopback seuls |
| L0.5 | `IDynamicImageProvider` + `IDisableMediaSourceDisplay` | Miniature affichée, aucun fournisseur de métadonnées tiers sollicité | Point d'image loopback (ADR-005 §1) |
| L0.6 | Conservation : suppression puis recréation sous un dossier sans parent, avec suffixe de génération (ADR-002 §3 bis) | Même Id, reprise rattachée, présence dans `/UserItems/Resume` ; **seconde recréation moins de 3 h après la première** ; survie à `CleanDatabaseScheduledTask` | Réévaluer : un dossier « Conservés » visible et partagé (fuite) devient un arbitrage humain |
| L0.7 | `AddHostedService` depuis le registrateur | Le service démarre | `IScheduledTask` |
| L0.8 | Data Protection présent dans l'image LinuxServer 12.4 | `DataProtectionProvider.Create` fonctionne | Fichier 0600 non chiffré + Warning |
| L0.9 | Cause du premier appel de recherche presque vide | Journal Debug horodaté qui explique le phénomène | — (l'attente bornée s'applique dans tous les cas) |
| L0.10 | Adresse loopback quand des interfaces précises sont configurées | Le relais atteint le point du plugin | Documenter la configuration requise |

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
  - formule d'Id figée ;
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
  titres `[Payant]`), `RetentionRegistry.cs`, `RetentionService.cs`.
- **Tests d'acceptation** (ADR-002 V2, V3, V7, V8, V9) :
  - « Tendances » et « Récents » sans appel de flux ;
  - un élément regardé, sorti de son dossier, est recréé sous `retention` avec sa reprise ;
  - aucune bascule de parent ;
  - claim payant affiché `[Payant]` avec `NotAllowed`.

### L5 — Recherche (phase 4)

- **Agents** : `library-expert`, `backend-developer` ; relecture par `security-expert`.
- **Fichiers** : `Search/OdyseeSearchProvider.cs`, `SearchMaterializer.cs`, `SearchFolderStore.cs`.
- **Tests d'acceptation** (ADR-002 V4 à V6) :
  - terme absent de la base et du cache des canaux ;
  - quota de 10/50 et purge à 1 h ;
  - attente bornée à 6 s ;
  - recherche par URL `odysee.com`, `lbry://` et `claim_id` ;
  - un utilisateur sans accès au canal n'obtient aucun résultat.

### L6 — Cache disque, cache mémoire, miniatures anti-SSRF (phases 4 et 8)

- **Agents** : `cache-expert` (cache disque et mémoire), `security-expert` (récupérateur, politique d'IP),
  `backend-developer` (fournisseur d'images).
- **Fichiers** : `Caching/DiskCache.cs`, `BoundedMemoryCache.cs`, `Security/IpAddressPolicy.cs`,
  `Images/SafeImageFetcher.cs`, `OdyseeImageProvider.cs`.
- **Tests d'acceptation** (ADR-005 V1 à V9) :
  - table de la politique d'IP ;
  - redirections et reliaison DNS refusées ;
  - **piège SSRF en conteneur sans aucune requête reçue** ;
  - 500 Mo jamais dépassés sous concurrence ;
  - écriture atomique ;
  - expiration à 15 min.

**E1 doit être fermé avant toute installation hors environnement de test.**

### L7 — Lecture (phase 6)

- **Agents** : `playback-expert` (sonde MP4, scénarios), `backend-developer`, `security-expert` (filtre, point
  loopback, budget).
- **Fichiers** : `Playback/DynamicSourceFactory.cs`, `Mp4CodecProbe.cs`, `CodecStore.cs`, `SignedUrlResolver.cs`,
  `RelayController.cs`, `PlaybackGate.cs`, `StreamGuardFilter.cs`, `PlaybackInfoFilter.cs`, `Security/LoopbackGuard.cs`,
  `Security/RateLimiter.cs`. Suppression de `PlayTokenService`, `PlayPathBuilder` et des routes `/Odysee/Play` et
  `/Odysee/Stream`.
- **Tests d'acceptation** (ADR-003 V1 à V11) :
  - relais anonyme → 401 ;
  - point loopback : refus sans marqueur, sans permis, avec en-têtes de transfert ou un `Host` étranger ;
  - routes de transcodage, sous-titres, pièces jointes et trickplay → 403, sans ffmpeg ;
  - sonde : au plus 3 requêtes et 4 Mio, codecs corrects sur les fixtures ;
  - 3ᵉ claim distinct en moins de 120 s → `RateLimitExceeded` ;
  - saut après 11 min : 206 ;
  - reprise inchangée.

### L8 — Administration et statistiques (phases 3 et 8)

- **Agents** : `backend-developer` ; `documentation-expert` (textes de la page) ; relecture par `security-expert`.
- **Fichiers** : `Admin/AdminController.cs`, `Configuration/configPage.html` (`EmbeddedResource`),
  `Diagnostics/PluginMetrics.cs`, `RecentErrors.cs`.
- **Tests d'acceptation** (ADR-006 V1 à V6) : 401/403/200 selon le rôle ; page sans données intégrées ; bornes de
  configuration ; erreurs nettoyées ; interrupteur général.

### L9 — Authentification, testée contre un faux fournisseur OIDC (phase 5)

- **Agents** : `auth-expert`, `security-expert`.
- **Fichiers** : `Odysee/Abstractions/IOdyseeAuthApi.cs`, `Auth/DeviceFlowService.cs`, `UserSecretStore.cs`,
  `OdyseeIdentityResolver.cs`, section « Comptes » de la page d'administration.
- **Tests d'acceptation** (ADR-004 V1 à V5, V8) : Device Flow complet contre un faux serveur ; chiffrement lié à
  l'utilisateur ; droits 0600 ; aucun jeton exposé ; identité impossible à forcer.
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
  - taille des copies d'images de Jellyfin.
- **Acceptation** : pas de dégradation notable de Jellyfin ; caches dans leurs bornes ; résultats consignés.

### L13 — Audit de fin de lots (avant la phase 9)

- **Agent** : `independent-auditor`.
- Revue complète du code et des ADR. Re-test des réserves E1, M1 à M6 et F1 à F11.

## Questions ouvertes

| # | Question | Qui peut répondre | Bloque |
|---|---|---|---|
| Q1 | `client_id` OIDC (Device Flow, audience `odysee-apis`) et confirmation que la voie RSS est acceptable pour un serveur tiers | **Humain → Odysee** (message à envoyer, A8) | L9, mise en service ; pérennité de la lecture |
| Q2 | Comportement de chaque client avec les drapeaux de `PlaybackInfo` ; affichage de `NotAllowed`/`RateLimitExceeded` ; ExoPlayer et la 302 | Orchestrateur (Web sans interface), **humain** (Android, Android TV) | L7 |
| Q3 | En-têtes ajoutés par le proxy inverse DSM ; mode réseau du conteneur sur le DS923+ | **Humain** sur le NAS | Validation du point loopback en production |
| Q4 | Valeurs réelles de limite de débit d'Odysee (claims distincts, fenêtre) | `odysee-expert` (mesure prudente, sans dépasser) ou Odysee | Réglage par défaut du budget |
| Q5 | Liste complète des tags matures ; exhaustivité du filtre | `odysee-expert` | L2, L3 |
| Q6 | Redimensionneur `thumbnails.odycdn.com` : comportement réel | `odysee-expert` | L6 |
| Q7 | La chaîne d'envoi web d'Odysee rend-elle les MP4 faststart ? | `odysee-expert` | Optimisation de la sonde seulement |
| Q8 | Exigences de soumission au catalogue officiel Jellyfin | `documentation-expert` (phase 10) | Phase 10 |
| Q9 | Arbitrages A1 à A7 (README §5) | **Humain** | Valeurs par défaut, CI |
| Q11 | Quels clients appellent `PlaybackInfo` sans lire (page de détail) ? Conditionne la règle de réservation (ADR-003 §2) et la voie de connexion ADR-004 §2b | Orchestrateur (journaux du conteneur), humain | L7, L10 |
| Q10 | Comportement de `MetadataService` (rattachement des UserData) pour un élément de canal recréé | Orchestrateur (L0.6) | L4 |
