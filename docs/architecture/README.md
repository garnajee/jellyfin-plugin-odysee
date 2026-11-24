# Architecture du plugin Jellyfin Odysee (V1)

- Statut : **proposé**, phase 2, 2026-11-20. À valider par l'orchestrateur, l'expert sécurité et l'auditeur
  indépendant.
- Amendé le 2026-11-20 (revue sécurité) : constats de la revue sécurité de phase 2 intégrés dans les ADR-001 à
  ADR-006 et ADR-008 (§4 bis ci-dessous). Ils portent le préfixe `RS-` pour ne pas être confondus avec les réserves de
  l'audit de phase 0 (E1, M1 à M6, F1 à F11).
- Amendé le 2026-11-22 (résultats L0) : résultats du lot L0 (`docs/phase3/l0-results.md`) et décision humaine du
  2026-11-22 sur « Reprendre » (`docs/decisions.md`) intégrés dans les ADR-001 à ADR-005 et ADR-008 (§4 ter
  ci-dessous).
- Amendé le 2026-11-23 (résultats L7) : essais en conteneur du lot L7 (`docs/playback/README.md`) intégrés dans
  l'ADR-003, avec des retouches de l'ADR-004 §5, de l'ADR-006 §3 et du plan (§4 quater ci-dessous).
- Cible : **Jellyfin 12.4** (`jellyfin/jellyfin@83d0d0e`), `net10.0`, `targetAbi 12.4.0.0`, plugin serveur seul.
- Entrées :
  - [`MASTERPROMPT.md`](../../MASTERPROMPT.md) ;
  - [`docs/phase0/`](../phase0/) (faisabilité, prototype, audit) ;
  - [`docs/odysee/api-inventory.md`](../odysee/api-inventory.md) ;
  - le test Chromium de l'orchestrateur du 2026-11-20 (redirection et saut) ;
  - [`docs/phase3/l0-results.md`](../phase3/l0-results.md) (prototypes de levée de risques du lot L0).
- Format des ADR : Contexte / Décision / Alternatives écartées / Conséquences / Vérification.
- Toute affirmation sur Jellyfin cite un fichier et une ligne (v12.4), sinon elle porte la mention « NON VÉRIFIÉ ».

## 1. Vue d'ensemble

Le plugin expose Odysee dans Jellyfin par deux points d'extension natifs :

- un **canal** (`IChannel`) pour la navigation : « Tendances » et « Récents » ;
- un **fournisseur de recherche interne** (`IInternalSearchProvider`) qui matérialise les résultats d'Odysee dans la
  recherche globale de tous les clients.

La lecture passe **toujours par le relais d'octets natif** de Jellyfin (`/Videos/{id}/stream?static=true`), qui suit
une redirection émise par un point loopback verrouillé du plugin, vers l'URL signée fraîche d'Odysee :

- **aucun transcodage ni remux** : les routes sont bloquées par filtre ;
- **aucun téléchargement complet** ;
- **aucun jeton du plugin dans les URL**.

Jellyfin reste la seule autorité de reprise de lecture. Le plugin empêche seulement les éléments ayant une
progression de disparaître (registre de conservation).

### Principes structurants

1. **Garde financière imposée par le type** : sans `VerifiedFreeClaim`, il n'y a ni URL de flux ni appel RSS ; jamais
   de `get` (ADR-001, ADR-003).
2. **Rien de propre à un utilisateur n'est matérialisé dans un espace partagé** : la base de Jellyfin est commune, et
   un élément n'a qu'un parent (ADR-002).
3. **Aucune URL externe n'est remise au client HTTP de Jellyfin** : les miniatures passent par un récupérateur
   anti-SSRF (ADR-005).
4. **L'identité et les droits viennent de la session Jellyfin**, revérifiés à chaque requête de flux ; jamais d'un
   paramètre d'URL (ADR-003, ADR-004).
5. **Remplaçabilité** : une interface par capacité Odysee (ADR-001).

## 2. Schéma des composants

```mermaid
flowchart LR
  subgraph Clients["Clients Jellyfin (non modifiés)"]
    W[Web / Android WebView]
    ATV[Android TV]
  end

  subgraph Host["Serveur Jellyfin 12.4 (hôte)"]
    CM[ChannelManager<br/>cache 3 h, purge deadIds]
    SM[SearchManager]
    MIH[PlaybackInfo<br/>MediaInfoHelper]
    REL["Relais static=true<br/>VideosController + NamedClient.Default"]
    PM[ProviderManager<br/>rafraîchissement d'images]
    UDM[(UserData : reprise)]
    LM[(Base : éléments)]
  end

  subgraph Plugin["Plugin Odysee (un seul DLL)"]
    direction TB
    subgraph Entry["Points d'entrée"]
      CH["OdyseeChannel<br/>IChannel + IRequiresMediaInfoCallback<br/>+ IDisableMediaSourceDisplay"]
      SP[OdyseeSearchProvider<br/>IInternalSearchProvider]
      IP[OdyseeImageProvider<br/>IDynamicImageProvider]
      F1["StreamGuardFilter<br/>404 anonyme + refus transcodage + ticket"]
      F2["PlaybackInfoFilter<br/>nettoyage de toute source (copie) + codes d'erreur"]
      RC["/Odysee/Relay/{claimId}<br/>loopback + marqueur par claim + ticket<br/>+ validation du Location"]
      AC["/Odysee/Admin/*<br/>RequiresElevation"]
    end
    subgraph Services
      RET[Conservation<br/>registre + dossier sans parent]
      SF[Dossiers de recherche<br/>empreinte, quota, purge]
      DSF[Fabrique de source dynamique<br/>+ sonde MP4]
      GATE[Portier : budget équitable, concurrence, tickets]
      SUR[Résolveur d'URL signée<br/>cache ≤ 5 min]
      SIF[Récupérateur d'images anti-SSRF]
      AUTH["Auth (phase 5)<br/>Device Flow, magasin de secrets"]
    end
    subgraph Domain["Domaine (pur)"]
      G[ClaimAccessGuard → VerifiedFreeClaim]
      POL[Politique contenu : mature, restreint]
    end
    subgraph Infra["Infrastructure"]
      API["IOdyseeCatalogApi / IOdyseeTextSearchApi<br/>IOdyseeStreamLocator / IOdyseeAuthApi"]
      DC[(Cache disque<br/>CachePath/odysee ≤ 500 Mo)]
      MC[(Cache mémoire borné)]
      SEC[(DataPath/odysee 0700<br/>registre, clé d'identité, clés, secrets 0600)]
      MET[Statistiques + dernières erreurs]
    end
  end

  subgraph Odysee["Odysee (API non contractuelles)"]
    PX[proxy SDK : claim_search, resolve]
    LH[lighthouse]
    RSS["odysee.com/$/rss/media → 302 signée"]
    CDN[player.odycdn.com]
    TH[thumbnails.odycdn.com]
    SSO["sso.odysee.com (client_id en attente)"]
  end

  W & ATV -->|navigation| CM --> CH
  W & ATV -->|recherche| SM --> SP --> SF --> CM
  W & ATV -->|PlaybackInfo| MIH --> F2
  MIH -->|sources dynamiques| CH --> DSF
  W & ATV -->|"stream?static=true + jeton Jellyfin"| F1 --> REL
  REL -->|"GET loopback + marqueur UA"| RC --> GATE --> SUR --> G
  SUR --> API --> RSS
  REL -->|suit la 302| CDN
  PM --> IP --> SIF --> TH
  UDM -. UserDataSaved .-> RET
  LM -. ItemRemoved .-> RET --> CM
  CH & SP --> API --> PX & LH
  DSF -->|"1 à 3 requêtes Range ≤ 4 Mio"| CDN
  AC --> MET & DC
  AUTH -.-> SSO
  AUTH --> SEC
```

## 3. Index des ADR

| ADR | Sujet | Points clés |
|---|---|---|
| [ADR-001](adr-001-structure-generale.md) | Structure générale | Couches, une interface par capacité Odysee, `IPluginServiceRegistrator`, clients HTTP sans redirection, disjoncteur, journalisation sans secret (liste d'expressions interdites étendue, RS-F8), **recherche qui ne lève jamais** (RS-M4), arborescence `src/` |
| [ADR-002](adr-002-modele-elements-identite.md) | Modèle des éléments et identité | **Id non calculables** (`ExternalId` = HMAC du claim sous la clé d'identité, jamais régénérée silencieusement, RS-M3), refus anonymes indiscernables d'un Id inconnu, aucune URL d'éditeur dans les champs produits et `Overview` en texte brut (RS-F1, RS-F7), arborescence commune, **conservation** (registre + dossier sans parent, suffixe de génération contre le cache de 3 h), **contenu par utilisateur** (pas dans l'arbre du canal ; playlists par utilisateur à prototyper), **recherche** (empreinte, quota, quota de nouveaux termes, identité du principal, purge, attente bornée), mature + `OfficialRating`, payants affichés indisponibles |
| [ADR-003](adr-003-lecture.md) | Lecture | **Relais par défaut** (question 302 fermée par le test Chromium), orientation des clients, source dynamique, contrôle d'accès sur le relais natif (route anonyme dans l'hôte, 404 anonyme), point loopback verrouillé par **marqueur par claim et ticket à usage unique** (M1, M2, M3, F10, RS-M1, RS-F4, RS-F5), nettoyage de toute source `PlaybackInfo` sur copie (RS-M2), validation du `Location` (RS-M9), **sonde MP4** exigeant un 206, anti-transcodage par descripteur d'action (F8), codes d'erreur, **budget de débit équitable** (RS-H1), garde durcie (F1, F3) |
| [ADR-004](adr-004-authentification-secrets.md) | Authentification et secrets | Device Flow (bloqué par le `client_id`), lien magique conditionnel, connexion depuis la page d'administration ou par un élément partagé sans secret, secrets par utilisateur chiffrés sous `DataPath` (0700/0600 dès la création, repli non chiffré refusé par défaut, sauvegarde documentée, RS-M7), génération et pierre tombale (RS-M6), identité lue dans le seul principal (RS-M5), nom Odysee lié affiché (RS-F10), données Odysee en lecture seule |
| [ADR-005](adr-005-cache-miniatures-ssrf.md) | Cache, miniatures, SSRF | **Correctif E1** (aucune URL externe pour Jellyfin, récupérateur anti-SSRF, IPv6 en liste blanche, RS-F3), dimensions d'image bornées (RS-M8), pas de repli direct des miniatures par défaut (RS-F2), cache disque LRU ≤ 500 Mo, miniatures 15 min, cache mémoire borné, copies permanentes de Jellyfin bornées |
| [ADR-006](adr-006-administration-statistiques-configuration.md) | Administration, statistiques, configuration | Page et API d'administration, statistiques du §9.4, préférences utilisateur possibles et impossibles |
| [ADR-007](adr-007-interactions-odysee.md) | Interactions Odysee | Matrice interaction × client : aucune interaction active en V1, écritures soumises à arbitrage |
| [ADR-008](adr-008-qualite-tests-ci-packaging.md) | Qualité, tests, CI, empaquetage | Tests unitaires, fixtures et MVC, conteneur scripté, CI avec `concurrency`, CodeQL non disponible sans service payant, SemVer 0.x + `X.Y.Z.0`, ZIP et manifeste |
| [Plan de mise en œuvre](implementation-plan.md) | Phases 3 à 8 | Lots, agents, fichiers, tests d'acceptation, dépendances, questions ouvertes |

## 4. Matrice des exigences : MASTERPROMPT → ADR → statut

Légende :

- **Livrable** : la conception le permet avec un plugin serveur seul ; des tests restent à passer.
- **Partiel** : une partie seulement est possible ; la limite est documentée.
- **Impossible** : impossible avec un plugin serveur seul, ou sans contournement interdit.
- **Bloqué (tiers)** : dépend d'Odysee ou d'une décision humaine.
- « L0 » : dépend des prototypes de levée de risques du plan.

| Exigence | Réf. | ADR | Statut | Remarque |
|---|---|---|---|---|
| Jellyfin 12 exclusivement, .NET 10 | §1.1, §2 | 001, 008 | **Livrable** | `targetAbi 12.4.0.0`, paquets 12.4.0 épinglés |
| Odysee comme bibliothèque native | §1.2, §5.1 | 002 | **Partiel** | Canal Jellyfin (vue « Chaînes »), pas une médiathèque. Bibliothèque `.strm` écartée en phase 0 |
| Métadonnées (titre, description, chaîne, Id, miniature, date, durée, tags, URL) | §5.1 | 002, 005 | **Livrable** | Miniatures par fournisseur dynamique et redimensionneur Odysee (vérifiés, L0.5) |
| Informations de qualité et d'accès | §5.1 | 002, 003 | **Partiel** | Résolution + codec sondé à la première lecture ; accès indiqué par le titre `[Payant]`/`[Membres]` |
| Identifiants stables, sans doublon | §5.1, §8 | 002 | **Livrable** | Prouvé (prototype 9d) ; formule figée par un test. Depuis RS-M3, stabilité conditionnée à la conservation de `keys/identity.key` (hors sauvegarde native : à sauvegarder à part ; perte détectée, canal désactivé) |
| Populaires, récents | §5.2 | 002 | **Livrable** | Prouvé (prototype 2) |
| Chaînes, playlists publiées | §5.2 | 002, 007 | **Livrable (reporté)** | Contenu public, dossiers fixes partagés, après la V1 |
| Abonnements, historique, favoris Odysee | §5.2, §5.4 | 002, 004 | **Bloqué (tiers)** + **Partiel** | `client_id` requis ; présentation par utilisateur (playlists) à valider (L5-0) |
| Contenus membres / payants | §1.8, §5.2, §7.4 | 002, 003 | **Partiel** | Affichés comme indisponibles, `NotAllowed`, jamais de `get`. **Lecture impossible**, même avec des droits (aucune voie serveur vérifiée) |
| Ne pas présenter un contenu inaccessible comme lisible | §5.2 | 002 | **Partiel** | Titre et description explicites ; le bouton « Lecture » des clients ne peut pas être masqué |
| Recherche globale (titres, tags, chaînes, Id, URL) | §1.3, §5.3 | 002 | **Livrable** dans les limites | Rangée « Vidéos » ; masquée si un autre plugin installe un `IExternalSearchProvider` qui répond ; première recherche bornée à 6 s ; quota de nouveaux termes par utilisateur (RS-H1) ; quotas de dossiers à mesurer (RS-F9) |
| Lecture directe sans téléchargement complet | §1.4, §7.1 | 003 | **Livrable** | Relais d'octets ; sonde ≤ 4 Mio par fichier |
| **Aucun transcodage, jamais** | §1.5, §7.1 | 003 | **Livrable** | Filtre de routes (prouvé, prototype 4) + politique utilisateur documentée + surveillance |
| Erreur explicite si non lisible | §7.1 | 003 | **Partiel** | Codes `NoCompatibleStream`/`NotAllowed`/`RateLimitExceeded` ; textes génériques du client vérifiés sur le Web, suivis d'un second dialogue générique (L0.2) ; affichage sur Android/ATV **NON VÉRIFIÉ** (humain) |
| Éviter le transit par le serveur si une lecture directe sécurisée est possible | §7.3 | 003 | **Impossible** (Web) | Redirection directe cassée après 10 min sur Chromium (test du 2026-11-20). Relais systématique : bande passante du NAS |
| Range, URL signées, renouvellement | §7.3 | 003 | **Livrable** | Re-résolution à chaque requête (prototype 9) |
| Qualité originale | §7.2 | 003 | **Livrable** | MP4 original seulement |
| Choix de qualité, préférence par utilisateur | §7.2, §10 | 003, 006 | **Impossible** | HLS non lisible en direct en 12.x (`StreamBuilder.cs` L29, L722-729) |
| Authentification individuelle | §1.6, §6 | 004 | **Bloqué (tiers)** | Device Flow prêt côté conception ; `client_id` à demander à Odysee (message non envoyé) |
| Mode anonyme | §1.7, §6 | 004 | **Livrable** | Mode par défaut |
| Isolation des comptes et des secrets | §6, §11 | 002, 004 | **Livrable** (conception) | Secrets par utilisateur 0600 dès la création + chiffrement lié à l'utilisateur ; identité lue dans le seul principal, clé API et `userId` d'un tiers traités en anonyme (RS-M5) ; pierre tombale et purge explicite à la déconnexion (RS-M6) |
| Restrictions respectées, paiements protégés | §1.8, §7.4 | 003 | **Livrable** | Garde de type + tests d'espionnage HTTP + mutation |
| Reprise et historique gérés par Jellyfin | §1.9, §8 | 002, 003 | **Livrable** | Prouvé (9b-9d) ; conservation contre la purge vérifiée : même Id, position et reprise conservées (L0.6) |
| Rangée « Reprendre » pour les éléments conservés et les résultats de recherche | §1.9, §8 | 002 §3, §7 | **Partiel** (limitation acceptée) | Ces éléments, sous un dossier sans parent (`TopParentId` nul), n'apparaissent pas dans « Reprendre » (L0.6). Limite **acceptée et documentée** par l'humain le 2026-11-22 plutôt qu'un dossier « En cours » partagé (fuite entre utilisateurs). La reprise fonctionne en rouvrant la vidéo |
| Cache minimal ; miniatures 15 min | §1.10, §9.1 | 005 | **Partiel** | 15 min pour le cache du plugin ; Jellyfin garde sa copie tant que l'élément existe ; pas de repli direct vers l'hôte de l'éditeur par défaut (RS-F2) |
| Cache disque ≤ 500 Mo, LRU, atomique, nettoyage | §9.2, §9.3 | 005 | **Livrable** | Plafond strict |
| Statistiques et erreurs API pour l'administrateur | §9.4 | 006 | **Livrable** | En mémoire |
| Paramètres administrateur | §10 | 006 | **Livrable** | |
| Paramètres utilisateur | §10 | 004, 006 | **Partiel / Impossible** | Aucune interface non administrateur ; connexion par l'administrateur ou par l'élément « Se connecter » (L5-0) |
| Interactions (likes, commentaires, abonnements, playlists) | §5.5 | 007 | **Impossible / Partiel** | Aucune action native extensible ; écritures soumises à l'arbitrage A6 |
| Sécurité : SSRF, redirections, requêtes forgées, débit, secrets, journaux | §11 | 001, 002, 003, 004, 005, 006 | **Livrable** (conception) | E1, M1 à M6, F1 à F11 (phase 0) et RS-H1, RS-M1 à RS-M9, RS-F1 à RS-F10 (revue de phase 2) traités ; risques résiduels documentés (confiance dans le CDN, journaux Debug de l'hôte, oracle d'images si un Id fuit) ; audit à refaire |
| NAS DS923+ : mémoire, CPU, réseau | §12 | 001, 003, 005 | **Partiel** | Caches bornés, disjoncteur ; **bande passante** du relais ; verrou global de navigation de Jellyfin |
| Clients prioritaires (Android, Android TV, Web) | §2 | 003 | **Partiel** | Orientation vers le relais vérifiée sur le Web, Chromium et Firefox, saut tardif compris (L0.2) ; Android et Android TV **NON VÉRIFIÉS** (humain) ; tableau de bord affichant « DirectStream » (relais d'octets, sans remux) |
| Docker de test, builds séquentiels | §13 | 008 | **Livrable** | Verrou existant |
| CI GitHub | §13 | 008 | **Livrable** ; CodeQL **Bloqué (humain)** | Service payant sur dépôt privé |
| ZIP prêt à installer | §16 | 008 | **Livrable** | |
| Dépôt de plugins, catalogue officiel | §16 | 008 | **Bloqué (humain)** / NON VÉRIFIÉ | Manifeste injoignable tant que le dépôt est privé ; règles officielles à étudier |

### Réserves de l'audit de phase 0 → ADR

| Réserve | ADR | Traitement |
|---|---|---|
| **E1** SSRF des miniatures | 005 §1-2 | `ImageUrl` vide, fournisseur dynamique, récupérateur anti-SSRF |
| M1 jeton relais permanent | 003 §2-3 | Plus de `Path` stocké, permis de 60 s, marqueur tiré à chaque démarrage |
| M2 `/Odysee/Play` | 003 §3 | Supprimée |
| M3 jeton client porteur | 003 §3a | Supprimé ; relais natif authentifié et revérifié à chaque requête |
| M4 mature + `OfficialRating` | 002 §5 | Exclusion + note fixe (A4) |
| M5 recherche non bornée | 002 §7 | Empreinte, quota, purge, isolation |
| M6 / §5.2 payants | 002 §6 | Affichés comme indisponibles + `NotAllowed` |
| F1 garde (montant, date, tags Unicode) | 003 §9 | Durcie |
| F2 URL en cache | 003 §3b | Servie seulement sous permis ; garde réévaluée sur un claim de moins de 60 s |
| F3 nom `.`/`..` | 003 §9 | Refusés |
| F4, F5 masquage | 001 §6 | `LogRedactor` + test de journaux |
| F6 secret dans la configuration | 004 §3, 006 §2 | Plus aucun secret dans la configuration |
| F7 jeton émis en erreur | 003 §3 | Sans objet (plus de jeton) |
| F8 sous-titres, pièces jointes | 003 §6 | Refusés par descripteur d'action |
| F9 refus `Lavf` | 003 §6 | Retiré (marqueur + permis) |
| F10 `127.0.0.1` en dur | 003 §4 | Adresse calculée depuis les interfaces d'écoute |
| F11 cache mémoire non borné, 401 en Information | 001 §6, 005 §4 | Cache propre borné ; 401 en Debug |

Note : les traitements de M1 (« permis de 60 s ») et de F2 (« servie seulement sous permis ») sont remplacés par le
ticket à usage unique (RS-M1).

### 4 bis. Constats de la revue sécurité de phase 2 → ADR

| Constat | ADR | Traitement |
|---|---|---|
| **RS-H1** un utilisateur épuise le budget du foyer | 003 §2, §8 ; 002 §7 ; 006 §3 | Seau par utilisateur ≤ max(1, global − 1) ; réservation rendue après 30 s sans flux (sauf RSS déjà appelé) ; déplacement à la première requête de flux **conditionnel à Android et Android TV** (le Web n'appelle pas `PlaybackInfo` sur la page de détail, L0.2) ; 2 relais par utilisateur + plafond global ; limite par (utilisateur, claim) ; quota de nouveaux termes ; refus par empreinte ; test à 2 utilisateurs |
| **RS-M1** permis ambiant, ffmpeg reçoit le marqueur | 003 §3a-3b | Ticket côté serveur à usage unique (10 s) déposé par `StreamGuardFilter`, consommé par le point loopback ; refus par défaut |
| **RS-M2** fuite de `Path`/marqueur, `ApiKey` dans le cache partagé | 003 §1 | Effacement de `Path`, `RequiredHttpHeaders`, `TranscodingUrl` sur toute source Odysee de toute réponse (GET, POST, erreurs), sur une copie ; `ApiKey` seulement sur la copie |
| **RS-M3** Id calculable, oracle anonyme | 002 §1, §1 a-c ; 003 §3a ; 005 §1 ; 006 | `ExternalId` = HMAC du claim (clé de 32 octets, jamais régénérée silencieusement) ; claim retrouvé par `ProviderIds` + vérification HMAC ; refus anonymes = 404 d'un Id inconnu |
| **RS-M4** `SearchManager` journalise le terme | 001 §5-6 ; 002 §7-8 | `SearchAsync` ne lève jamais, liste partielle ; affirmation d'ADR-001 corrigée |
| **RS-M5** `userId` désignable par un administrateur, clé API | 004 §5 ; 002 §7 ; 003 §3a, §8 | `OdyseeIdentityResolver` : claim `Jellyfin-UserId` du principal seul ; sinon anonyme ; même règle pour budget et recherche |
| **RS-M6** écriture après suppression, purge incomplète | 004 §4 ; 002 §4 | Génération et pierre tombale dans l'interface du magasin ; annulation du Device Flow ; liste de purge explicite |
| **RS-M7** droits, fenêtre, repli silencieux, sauvegarde | 004 §3 ; 002 §1 a | 0700 avant Data Protection, `UnixCreateMode` 0600 (temporaires compris), repli non chiffré refusé par défaut, clé de chiffrement de clés facultative hors `DataPath`, sauvegarde et restauration documentées |
| **RS-M8** bombe d'image | 005 §2 | Dimensions lues dans l'en-tête : ≤ 4096 × 4096 et ≤ 16 Mpx, GIF borné |
| **RS-M9** le relais suit toute redirection | 003 §3c, §5 | Validation du `Location` (https, 443, hôtes connus, pas d'identifiants ni d'IP littérale, résolution publique) ; sonde exigeant un 206 avant mise en cache ; confiance résiduelle dans le CDN documentée |
| **RS-F1** URL d'éditeur dans `People`, sonde de l'hôte | 002 §6 bis ; 005 §1 | Aucune URL d'éditeur dans aucun champ (test par réflexion) ; jamais `ISupportsMediaProbe` ; `ContentType = Clip` |
| **RS-F2** vie privée du repli direct des miniatures | 005 §1 ; 006 §1 | Désactivé par défaut, option administrateur |
| **RS-F3** plages IP | 005 §2 | IPv6 en liste blanche `2000::/3` moins les plages spéciales ; plages IPv4 ajoutées ; IP publique du foyer documentée |
| **RS-F4** marqueur renvoyé au CDN, `Path` en Debug | 003 §3b ; 001 §6 | Marqueur `Jellyfin-Plugin-Odysee/x (+url) relay/<HMAC(clé de démarrage, claim, heure)>`, heure courante et précédente ; marqueur transmis jusqu'au CDN après la 302 (L0.4 : 206 observé, transmission déduite de .NET), documenté |
| **RS-F5** proxy inverse local | 003 §3b | Seuls marqueur et ticket protègent, y compris en mode réseau hôte où le contrôle « connexion du serveur à lui-même » ne distingue pas un proxy du même hôte (L0.10) ; nginx par défaut et absence de `KnownProxies` à vérifier (V5 bis, L0.13 non exécuté) |
| **RS-F6** détection d'un élément Odysee | 003 §1, §3a, §6 | Argument d'action `Guid` lié + `item.ChannelId` |
| **RS-F7** `Overview` interprété par le client | 002 §6 bis | Texte brut, `![` et `<` neutralisés ; jellyfin-web 12.4 **NON VÉRIFIÉ** |
| **RS-F8** journaux | 001 §6 | Liste d'expressions interdites étendue ; journaux Debug de l'hôte (« Slow HTTP » avec `ApiKey`, `StreamBuilder`) et entités Studio documentés |
| **RS-F9** quotas de recherche | 002 §7 ; plan L12 | Valeurs provisoires, à mesurer |
| **RS-F10** hameçonnage par code d'appareil | 004 §2a ; 006 §1 | Nom Odysee lié affiché ; avertissement documenté |

Points fermés par la revue (rappel) : E1 pour `ImageUrl` ; route `/Odysee/Play` supprimée ; relais anonyme fermé par
`StreamGuardFilter` ; trickplay non atteignable ; `LiveStreams/Open` non implémenté par les sources dynamiques ;
pièces jointes et sous-titres anonymes, mais sans appel réseau grâce à la règle de réservation ; `/Sessions` sans
fuite ; pas de DLNA en 12.4 (constats de la revue, non re-vérifiés dans ce document).

### 4 ter. Résultats du lot L0 → ADR (`docs/phase3/l0-results.md`)

| Résultat | ADR | Traitement |
|---|---|---|
| L0.1 source dynamique **confirmée** | 003 §2 | `IsRemote=false` dans la source ; `Fields=MediaSources` = `Placeholder` ; rappel aussi appelé par la route de flux (réservation dans l'ordre voulu) ; migration statique → dynamique = effacer les sources enregistrées (déduit) |
| L0.2 orientation vers le relais **confirmée sur le Web** | 003 §1, §7 ; 004 §2b | Éligibilité d'après le `SupportsDirectPlay` du serveur avant réécriture ; « DirectStream » au tableau de bord ; textes d'erreur Web vérifiés ; page de détail sans `PlaybackInfo` (Q11, Web) ; Chrome for Testing 1254 décode le H.264. Android et Android TV : humain |
| L0.3 `IAuthorizationService` **confirmé** | 003 §3a | Guid utilisateur non vide exigé ; raison du refus recalculée pour le journal ; repli « réimplémentation » abandonné |
| L0.4 marqueur **confirmé** | 003 §3b | Marqueur transmis jusqu'au CDN, documenté ; ticket encore à valider (L7) |
| L0.5 fournisseur d'images **confirmé** | 005 §1 | Voie principale retenue, redimensionneur en WebP, repli loopback abandonné |
| L0.6 conservation **confirmée sauf « Reprendre »** | 002 §3, §3 bis, §7 | Limitation acceptée (décision humaine du 2026-11-22) |
| L0.7 `AddHostedService` **confirmé** | 001 §3 | Repli `IScheduledTask` inutile |
| L0.8 Data Protection **confirmé** | 004 §3 | Clé maîtresse en clair : portée réelle documentée, `keys/` en 0700 imposé ; `DataPath=/config/data/data` |
| L0.9 premier appel de recherche **expliqué** | 002 §8 | Attente bornée couvrant le rafraîchissement de création ; entrée « en vol » conservée jusqu'à la fin de la matérialisation |
| L0.10 adresse loopback **confirmée** | 003 §3b, §4 | Interface précise vérifiée ; HTTPS seul non testé ; proxy du même hôte en réseau hôte non distingué |

Non couverts par L0 : L0.11 (vérifié ensuite au lot L5, 2026-11-23), L0.12, L0.13 (partiellement levé au lot L7), Android et Android TV (humain), WebKit, HTTPS seul.

Les marqueurs « VÉRIFIÉ (L0.x, 2026-11-22) » des ADR portent la date du rapport L0 ; les dates des essais
(2026-11-20 ou 2026-11-22) figurent dans `docs/phase3/l0-results.md`.

### 4 quater. Résultats du lot L7 → ADR (`docs/playback/README.md`, 2026-11-23)

| Résultat | ADR | Traitement |
|---|---|---|
| Réponse « Id inconnu » par exécution de l'action de l'hôte avec un Id aléatoire, parité sur 16 routes | 003 §3a | Remplace `ResourceNotFoundException` ; oracle de temps résiduel (`X-Response-Time-ms`, ~5 ms) accepté |
| `moov` de plus de 4 Mio | 003 §5 | 4 premiers Mio analysés ; piste audio non atteinte → `AudioAssumed` (AAC), risque documenté |
| Claim engagé (requête de flux depuis moins de 30 min) | 003 §8 | Hors seau de l'utilisateur, jamais refusé (sauf gel après un 429), inscrit dans la fenêtre du foyer |
| Empreinte des statistiques | 003 §8, 006 §3 | Clé tirée à chaque démarrage, et non la clé d'identité (statistiques non persistées) |
| Non implémentés | 003 §5, §6 ; 004 §5 | Filet `PlaybackStart` reporté ; option « codec non vérifié » → L8 ; `OdyseeIdentityResolver` → L9 |
| Bug de l'hôte | 003 (amendement L7) | `POST PlaybackInfo` par clé API avec profil → 500, corps générique, sans fuite |

VÉRIFIÉ (L7, 2026-11-23) : V1 (Chromium), V3, V4, V5 (conteneur et unitaire), V5 bis (nginx par défaut), V5
quinquies (unitaire, M1), V6, V8 bis, V8 ter (administrateur), V13. Restent NON VÉRIFIÉS : Android et Android TV (V2),
HTTPS seul (V14), nginx avec `KnownProxies`, gel après un vrai 429 d'Odysee, NAS (V10).

## 5. Décisions nécessitant un arbitrage humain

| # | Question | Proposition de l'architecte |
|---|---|---|
| A1 | Accepter que **toute** lecture Odysee passe par le NAS (bande passante sortante égale au débit vidéo) | Oui : c'est la seule voie qui fonctionne sur le Web au-delà de 10 min (preuve) |
| A2 | Si Odysee ne délivre pas de `client_id` : autoriser le repli « lien magique » (jeton legacy, adresse e-mail saisie, reCAPTCHA possible) ? | À décider après la réponse d'Odysee ; prototype avec le compte de test seulement |
| A3 | Option administrateur « redirection directe » (économise la bande passante, casse les sauts tardifs sur le Web, réintroduit un jeton client) | Non en V1 |
| A4 | Classification par défaut des vidéos Odysee (`OfficialRating`) | `PG-13`, réglable |
| A5 | Contenus payants et réservés aux membres : affichés comme indisponibles (par défaut) ou exclus | Affichés comme indisponibles |
| A6 | Autoriser un jour des **écritures** Odysee (like, abonnement, favori, playlist) liées aux gestes natifs (favori Jellyfin) | Non en V1 ; à rediscuter après l'authentification |
| A7 | CodeQL sur dépôt privé (GitHub Code Security, payant) ; activation des alertes Dependabot | CodeQL non ; Dependabot oui si gratuit |
| A8 | **Envoyer le message à Odysee** (`client_id` + confirmation de la voie RSS) | À faire : bloque l'authentification et sécurise la voie de lecture |

## 6. Hors périmètre V1 (documenté)

Variantes de qualité et HLS, lecture des contenus protégés, interactions actives, commentaires, page utilisateur,
directs (livestreams), audio seul, contenus non vidéo.
