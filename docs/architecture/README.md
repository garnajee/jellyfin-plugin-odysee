# Architecture du plugin Jellyfin Odysee (V1)

- Statut : **proposé**, phase 2, 2026-11-20. À valider par l'orchestrateur, l'expert sécurité et l'auditeur
  indépendant.
- Cible : **Jellyfin 12.4** (`jellyfin/jellyfin@83d0d0e`), `net10.0`, `targetAbi 12.4.0.0`, plugin serveur seul.
- Entrées :
  - [`MASTERPROMPT.md`](../../MASTERPROMPT.md) ;
  - [`docs/phase0/`](../phase0/) (faisabilité, prototype, audit) ;
  - [`docs/odysee/api-inventory.md`](../odysee/api-inventory.md) ;
  - le test Chromium de l'orchestrateur du 2026-11-20 (redirection et saut).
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
      F1["StreamGuardFilter<br/>auth + refus transcodage + permis"]
      F2["PlaybackInfoFilter<br/>orientation relais + codes d'erreur"]
      RC["/Odysee/Relay/{claimId}<br/>loopback + marqueur + permis"]
      AC["/Odysee/Admin/*<br/>RequiresElevation"]
    end
    subgraph Services
      RET[Conservation<br/>registre + dossier sans parent]
      SF[Dossiers de recherche<br/>empreinte, quota, purge]
      DSF[Fabrique de source dynamique<br/>+ sonde MP4]
      GATE[Portier : budget de débit, permis]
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
      SEC[(DataPath/odysee<br/>registre, clés, secrets 0600)]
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
| [ADR-001](adr-001-structure-generale.md) | Structure générale | Couches, une interface par capacité Odysee, `IPluginServiceRegistrator`, clients HTTP sans redirection, disjoncteur, journalisation sans secret, arborescence `src/` |
| [ADR-002](adr-002-modele-elements-identite.md) | Modèle des éléments et identité | Id stables, arborescence commune, **conservation** (registre + dossier sans parent, suffixe de génération contre le cache de 3 h), **contenu par utilisateur** (pas dans l'arbre du canal ; playlists par utilisateur à prototyper), **recherche** (empreinte, quota, purge, attente bornée), mature + `OfficialRating`, payants affichés indisponibles |
| [ADR-003](adr-003-lecture.md) | Lecture | **Relais par défaut** (question 302 fermée par le test Chromium), orientation des clients, source dynamique, contrôle d'accès sur le relais natif (route anonyme dans l'hôte), point loopback verrouillé (M1, M2, M3, F10), **sonde MP4**, anti-transcodage par descripteur d'action (F8), codes d'erreur, **budget de débit**, garde durcie (F1, F3) |
| [ADR-004](adr-004-authentification-secrets.md) | Authentification et secrets | Device Flow (bloqué par le `client_id`), lien magique conditionnel, connexion depuis la page d'administration ou par un élément partagé sans secret, secrets par utilisateur chiffrés sous `DataPath` (0600), isolation, données Odysee en lecture seule |
| [ADR-005](adr-005-cache-miniatures-ssrf.md) | Cache, miniatures, SSRF | **Correctif E1** (aucune URL externe pour Jellyfin, récupérateur anti-SSRF), cache disque LRU ≤ 500 Mo, miniatures 15 min, cache mémoire borné, copies permanentes de Jellyfin bornées |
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
| Métadonnées (titre, description, chaîne, Id, miniature, date, durée, tags, URL) | §5.1 | 002, 005 | **Livrable** | Miniatures par fournisseur dynamique (L0) |
| Informations de qualité et d'accès | §5.1 | 002, 003 | **Partiel** | Résolution + codec sondé à la première lecture ; accès indiqué par le titre `[Payant]`/`[Membres]` |
| Identifiants stables, sans doublon | §5.1, §8 | 002 | **Livrable** | Prouvé (prototype 9d) ; formule figée par un test |
| Populaires, récents | §5.2 | 002 | **Livrable** | Prouvé (prototype 2) |
| Chaînes, playlists publiées | §5.2 | 002, 007 | **Livrable (reporté)** | Contenu public, dossiers fixes partagés, après la V1 |
| Abonnements, historique, favoris Odysee | §5.2, §5.4 | 002, 004 | **Bloqué (tiers)** + **Partiel** | `client_id` requis ; présentation par utilisateur (playlists) à valider (L5-0) |
| Contenus membres / payants | §1.8, §5.2, §7.4 | 002, 003 | **Partiel** | Affichés comme indisponibles, `NotAllowed`, jamais de `get`. **Lecture impossible**, même avec des droits (aucune voie serveur vérifiée) |
| Ne pas présenter un contenu inaccessible comme lisible | §5.2 | 002 | **Partiel** | Titre et description explicites ; le bouton « Lecture » des clients ne peut pas être masqué |
| Recherche globale (titres, tags, chaînes, Id, URL) | §1.3, §5.3 | 002 | **Livrable** dans les limites | Rangée « Vidéos » ; masquée si un autre plugin installe un `IExternalSearchProvider` qui répond ; première recherche bornée à 6 s |
| Lecture directe sans téléchargement complet | §1.4, §7.1 | 003 | **Livrable** | Relais d'octets ; sonde ≤ 4 Mio par fichier |
| **Aucun transcodage, jamais** | §1.5, §7.1 | 003 | **Livrable** | Filtre de routes (prouvé, prototype 4) + politique utilisateur documentée + surveillance |
| Erreur explicite si non lisible | §7.1 | 003 | **Partiel** | Codes `NoCompatibleStream`/`NotAllowed`/`RateLimitExceeded` ; texte générique côté client ; affichage sur Android/ATV à vérifier (L0) |
| Éviter le transit par le serveur si une lecture directe sécurisée est possible | §7.3 | 003 | **Impossible** (Web) | Redirection directe cassée après 10 min sur Chromium (test du 2026-11-20). Relais systématique : bande passante du NAS |
| Range, URL signées, renouvellement | §7.3 | 003 | **Livrable** | Re-résolution à chaque requête (prototype 9) |
| Qualité originale | §7.2 | 003 | **Livrable** | MP4 original seulement |
| Choix de qualité, préférence par utilisateur | §7.2, §10 | 003, 006 | **Impossible** | HLS non lisible en direct en 12.x (`StreamBuilder.cs` L29, L722-729) |
| Authentification individuelle | §1.6, §6 | 004 | **Bloqué (tiers)** | Device Flow prêt côté conception ; `client_id` à demander à Odysee (message non envoyé) |
| Mode anonyme | §1.7, §6 | 004 | **Livrable** | Mode par défaut |
| Isolation des comptes et des secrets | §6, §11 | 002, 004 | **Livrable** (conception) | Secrets par utilisateur 0600 + chiffrement lié à l'utilisateur ; identité côté serveur |
| Restrictions respectées, paiements protégés | §1.8, §7.4 | 003 | **Livrable** | Garde de type + tests d'espionnage HTTP + mutation |
| Reprise et historique gérés par Jellyfin | §1.9, §8 | 002, 003 | **Livrable** | Prouvé (9b-9d) ; conservation contre la purge (L0) |
| Cache minimal ; miniatures 15 min | §1.10, §9.1 | 005 | **Partiel** | 15 min pour le cache du plugin ; Jellyfin garde sa copie tant que l'élément existe |
| Cache disque ≤ 500 Mo, LRU, atomique, nettoyage | §9.2, §9.3 | 005 | **Livrable** | Plafond strict |
| Statistiques et erreurs API pour l'administrateur | §9.4 | 006 | **Livrable** | En mémoire |
| Paramètres administrateur | §10 | 006 | **Livrable** | |
| Paramètres utilisateur | §10 | 004, 006 | **Partiel / Impossible** | Aucune interface non administrateur ; connexion par l'administrateur ou par l'élément « Se connecter » (L5-0) |
| Interactions (likes, commentaires, abonnements, playlists) | §5.5 | 007 | **Impossible / Partiel** | Aucune action native extensible ; écritures soumises à l'arbitrage A6 |
| Sécurité : SSRF, redirections, requêtes forgées, débit, secrets, journaux | §11 | 001, 003, 004, 005 | **Livrable** (conception) | E1, M1 à M3, F1 à F11 traités ; audit à refaire |
| NAS DS923+ : mémoire, CPU, réseau | §12 | 001, 003, 005 | **Partiel** | Caches bornés, disjoncteur ; **bande passante** du relais ; verrou global de navigation de Jellyfin |
| Clients prioritaires (Android, Android TV, Web) | §2 | 003 | **Partiel** (L0) | Orientation vers le relais à vérifier sur chaque client |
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
