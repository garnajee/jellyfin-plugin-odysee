# ADR-001 — Structure générale, injection de dépendances, erreurs et journalisation

Amendé le 2026-11-20 (revue sécurité)

Amendé le 2026-11-22 (résultats L0)

- Statut : **proposé** (phase 2, 2026-11-20), amendé par la revue sécurité de phase 2 (RS-M4, RS-M5, RS-F4, RS-F8 ;
  préfixe `RS-` pour la distinguer de l'audit de phase 0), puis par le résultat L0.7 du lot L0
  (`docs/phase3/l0-results.md`)
- Auteur : architecte Jellyfin
- Cible : Jellyfin **v12.4** (`jellyfin/jellyfin@83d0d0e`), `net10.0`, paquets `Jellyfin.Controller`/`Jellyfin.Model` 12.4.0

Convention de citation : sauf mention contraire, `Fichier.cs Lx` désigne `jellyfin/jellyfin` au tag v12.4, lu dans
`.work/jellyfin`. « NON VÉRIFIÉ » signale une affirmation qui n'est confirmée ni par le code lu ni par un test réel.
« Déduit du code » signale une lecture de code sans test d'exécution.

## Contexte

- Le prototype de phase 0 (`src/Jellyfin.Plugin.Odysee/`, 23 fichiers, 2 733 lignes, 165 tests) a validé les
  mécanismes d'intégration dans un conteneur 12.4 (`docs/phase0/prototype-results.md`). Son organisation est plate
  et mélange les rôles :
  - `IOdyseeClient` couvre à la fois le catalogue, la recherche et la résolution ;
  - les réglages passent par le singleton statique `Plugin.Instance` ;
  - le cache mémoire est celui de l'hôte (`AddMemoryCache`, non borné, audit F11) ;
  - un secret HMAC est stocké dans la configuration du plugin (audit F6).
- L'audit (`docs/phase0/audit-phase0.md`) impose des correctifs transverses : SSRF (E1), jetons (M1 à M3),
  journalisation des résolutions RSS, masquage des URL (F4, F5).
- Les API Odysee ne sont pas des API tierces garanties (`docs/odysee/api-inventory.md` §0) : chaque appel doit
  pouvoir être remplacé sans toucher au reste du plugin.
- Points d'extension réellement disponibles en 12.4 :
  - `IPluginServiceRegistrator.RegisterServices(IServiceCollection, IServerApplicationHost)`
    (`MediaBrowser.Controller/Plugins/IPluginServiceRegistrator.cs` L11-18) ;
  - `IChannel` n'est **pas** découvert par `GetExports` : `ChannelManager` reçoit `IEnumerable<IChannel>` par son
    constructeur (`src/Jellyfin.LiveTv/Channels/ChannelManager.cs` L81). Il doit donc être enregistré dans le
    registrateur (prouvé par le prototype, scénario 1) ;
  - `IImageProvider` et `ISearchProvider` **sont** découverts par `GetExports` (`ApplicationHost.cs` L738 et L748),
    puis instanciés avec `ActivatorUtilities` : l'injection par constructeur fonctionne (`ApplicationHost.cs` L312-345,
    cité dans `jellyfin12-study.md` §3.3) ;
  - `IScheduledTask` est découvert par `GetExports<IScheduledTask>(false)` (`ApplicationHost.cs` L424) ;
  - les contrôleurs MVC du plugin sont ajoutés par `AddApplicationPart` (`ApplicationHost.GetApiPluginAssemblies`
    L1010-1021) ;
  - les filtres MVC globaux enregistrés par `Configure<MvcOptions>` sont pris en compte (prototype, scénarios 3 et 4) ;
  - `services.AddHostedService<T>()` est utilisé par l'hôte dans la même collection (`Jellyfin.Server/Startup.cs`
    L153-155). **Utilisation depuis le registrateur d'un plugin : VÉRIFIÉ (L0.7, 2026-11-22)** :
    `StartAsync` appelé à chacun des 4 démarrages du conteneur, juste après `Kestrel is listening`, `StopAsync` appelé
    à l'arrêt, et les abonnements aux événements (`UserDataSaved`, `ItemRemoved`) posés dans `StartAsync`
    fonctionnent (L0.6).
- `Jellyfin.Api` n'est pas publié sur NuGet (`jellyfin12-study.md` §1.2) : l'Id utilisateur se lit dans le claim
  `"Jellyfin-UserId"` (constante recopiée, comme dans le prototype `OdyseePlaybackInfoFilter.cs`).
- La navigation de canal est **synchrone et sérialisée globalement** : `ChannelManager.GetChannelItems` prend un
  verrou unique pour tous les canaux et tous les utilisateurs (`ChannelManager.cs` L54 `AsyncNonKeyedLocker(1)`,
  L833), et `Folder.GetItemsInternal` attend le résultat de façon synchrone (`jellyfin12-study.md` §2.3). Un appel
  Odysee lent bloque donc toute la navigation de canal du serveur.

## Décision

### 1. Un seul assembly, découpé en couches par espaces de noms

Le plugin reste **un seul DLL** (`Jellyfin.Plugin.Odysee.dll`), sans dépendance d'exécution tierce. Il est organisé
en couches ; une couche ne dépend que des couches situées en dessous d'elle.

| Couche (espace de noms) | Rôle | Dépend de |
|---|---|---|
| `Odysee.Abstractions` | Interfaces remplaçables des API Odysee + modèles neutres (`OdyseeClaim`, `ClaimId`, `SdHash`) | rien |
| `Odysee.Http` | Implémentations HTTP : proxy SDK (`claim_search`, `resolve`), lighthouse, pièce jointe RSS, plus tard SSO et `api.odysee.com` | Abstractions |
| `Domain` | Règles pures et testables : garde financière (`ClaimAccessGuard`), politique de contenu (mature, payant), normalisation des tags, identité des éléments | Abstractions |
| `Catalog` | `OdyseeChannel` (`IChannel`, `IRequiresMediaInfoCallback`), dossiers, `ClaimMapper`, service de conservation (ADR-002) | Domain, Abstractions |
| `Search` | `OdyseeSearchProvider` (`IInternalSearchProvider`), matérialisation, dossiers de recherche (quota, purge) | Catalog |
| `Playback` | Fabrique de sources dynamiques, sonde de codec MP4, résolveur d'URL signée, point de relais loopback, portier de lecture (budget, partage équitable, tickets à usage unique), filtres MVC | Domain, Security, Caching |
| `Images` | `OdyseeImageProvider` (`IDynamicImageProvider`), récupérateur d'images anti-SSRF | Security, Caching |
| `Auth` | Phase 5 : Device Flow, lien magique, magasin de secrets par utilisateur | Security |
| `Caching` | Cache disque borné (`CachePath/odysee`), cache mémoire borné propre au plugin | rien |
| `Security` | Garde loopback, limiteurs de débit, rédaction des journaux, validation d'URL et d'IP | rien |
| `Diagnostics` | Compteurs, temps de réponse, anneau des dernières erreurs (ADR-006) | rien |
| `Admin` | Contrôleur d'administration (`RequiresElevation`), page de configuration embarquée | Diagnostics, Caching, Configuration |
| `Configuration` | `PluginConfiguration` (sans secret) et accesseur injectable | rien |

### 2. Client Odysee remplaçable : une interface par capacité

`IOdyseeClient` est scindé en interfaces étroites, pour pouvoir remplacer une voie (par exemple la voie RSS, si
Odysee la retire ou fournit une voie officielle) sans toucher aux autres :

| Interface | Méthodes (V1) | Source (api-inventory) | Statut |
|---|---|---|---|
| `IOdyseeCatalogApi` | `SearchClaimsAsync(ClaimQuery)` (tendances, récents, par chaîne, par Id), `ResolveAsync(lbryUrl)` | §2.2, §3 (D + O + T) | V1 |
| `IOdyseeTextSearchApi` | `SearchAsync(term, from, size)` → Id seulement | §2.1 (O + T) | V1 |
| `IOdyseeStreamLocator` | `LocateAsync(VerifiedFreeClaim)` → URL signée + expiration | §4.3 (O + T), voie RSS | V1 |
| `IOdyseeThumbnailUrlBuilder` | URL de miniature redimensionnée | §1 n° 24 (O, NON VÉRIFIÉ en réel) | V1 |
| `IOdyseeAuthApi` | Device Flow, rafraîchissement, révocation | §5.1 (O + T découverte seule) | Phase 5, bloqué par le `client_id` |
| `IOdyseeUserDataApi` | Abonnements, favoris, historique en lecture seule | §6 (O) | Phase 5 et suivantes |

- `IOdyseeStreamLocator` **n'accepte qu'un type `VerifiedFreeClaim`**, que seul `ClaimAccessGuard` peut produire
  (constructeur interne). La règle « jamais d'URL RSS ni de `get` sans garde » est ainsi imposée par le
  compilateur, en plus des tests (invariant financier, `feasibility-report.md` §5).
- Aucune implémentation n'appelle `get`, `purchase_create`, ni aucune méthode d'écriture listée comme interdite dans
  `api-inventory.md` §1. Un test d'architecture vérifie l'absence de ces chaînes dans l'assembly.

### 3. Injection de dépendances

- `PluginServiceRegistrator : IPluginServiceRegistrator` enregistre :
  - les services du plugin en singleton (aucun état par requête n'est nécessaire) ;
  - `IChannel → OdyseeChannel` ;
  - les filtres MVC (`Configure<MvcOptions>`) ;
  - les clients HTTP nommés (§4) ;
  - les services de fond (`AddHostedService`, VÉRIFIÉ, L0.7). Le repli `IScheduledTask` n'est pas nécessaire pour
    ce besoin ; un `IScheduledTask` découvert par `GetExports` (L424) reste possible pour une tâche que
    l'administrateur doit voir ou déclencher dans le tableau de bord.
- `OdyseeSearchProvider` et `OdyseeImageProvider` sont découverts par `GetExports`. Ils n'ont pas besoin d'être
  enregistrés, mais leurs dépendances doivent l'être.
- **Plus de `Plugin.Instance` dans le code métier.** Un `IPluginConfigurationAccessor` lit la configuration (le
  plugin est instancié par `PluginManager`, hors du conteneur de services). Les tests injectent un faux accesseur.
- **Plus de `services.AddMemoryCache()` partagé.** Le plugin crée ses propres `MemoryCache` avec `SizeLimit`
  (ADR-005), pour ne pas dépendre du cache non borné de l'hôte (audit F11).
- `TimeProvider` est injecté partout : les tests d'expiration n'utilisent jamais l'horloge réelle.
- `IHttpContextAccessor` est enregistré par l'hôte (`Jellyfin.Server/Startup.cs` L67). Le fournisseur de recherche
  s'en sert pour lire le principal de la requête (RS-M5, ADR-004 §5). Sa résolution depuis un service découvert par
  `GetExports` est déduite du code ; **VÉRIFIÉE en conteneur le 2026-11-23** (L0.11 : deux utilisateurs obtiennent des dossiers de recherche distincts, une clé API reste anonyme ; journal Debug « identité de recherche », commit `8e9d40a`).
- **Clés du plugin** : un `PluginKeyStore` unique charge la clé d'identité (ADR-002 §1 a) et la clé de recherche
  (ADR-002 §7) sous `DataPath/odysee/keys/`, selon les règles de création de l'ADR-004 §3 (0700/0600, écriture
  atomique). La clé de démarrage du marqueur (ADR-003 §3b) reste en mémoire.

### 4. Clients HTTP sortants

| Client nommé | Usage | Redirections | Délai | Concurrence |
|---|---|---|---|---|
| `odysee-api` | proxy SDK, lighthouse, plus tard SSO et `api.odysee.com` | **aucune** (`AllowAutoRedirect=false`) ; une redirection inattendue est une erreur | 15 s | sémaphore « API » : 2 |
| `odysee-rss` | `HEAD` sur la pièce jointe RSS : lecture du `Location` | aucune | 10 s | sémaphore « flux » : 2 |
| `odysee-media` | Requêtes Range de la sonde MP4 (ADR-003) | aucune | 10 s | sémaphore « flux » |
| `odysee-images` | Miniatures, avec `ConnectCallback` anti-SSRF (ADR-005) | aucune | 10 s | 4 |

- Le User-Agent est identifiable : `Jellyfin-Plugin-Odysee/<version> (+https://github.com/garnajee/jellyfin-plugin-odysee)`.
  Il n'usurpe jamais `Origin`, `Referer`, `LBRY/` ni `Roku/` (interdit, `api-inventory.md` §4.4).
- Le prototype suivait les redirections sur son client principal (`PluginServiceRegistrator.cs`,
  `AllowAutoRedirect = true`). C'est supprimé : aucune réponse Odysee légitime connue n'est une redirection, sauf la
  voie RSS, traitée explicitement.

### 5. Gestion des erreurs

- **Hiérarchie typée** : `OdyseeApiException` avec un `Kind` parmi `Transport`, `Timeout`, `Http(status)`,
  `JsonRpc(code)`, `Parse`, `RateLimited(retryAfter)`, `CircuitOpen`. Les messages d'exception ne contiennent jamais
  d'URL complète, de jeton ni de corps de réponse brut.
- **Réessais** : un seul réessai, avec délai aléatoire de 200 à 800 ms, et uniquement pour une **lecture
  idempotente** sur erreur transitoire (transport, 502/503/504, erreur JSON-RPC `EOF` observée dans
  `api-inventory.md` §2.2). **Jamais** de réessai automatique sur la voie RSS ni sur un 429.
- **Disjoncteur par capacité** (catalogue, recherche, flux) : après 5 échecs consécutifs, ouvert pendant 60 s, puis
  une requête d'essai. Il protège la navigation, sérialisée par le verrou global de `ChannelManager` (L54, L833) :
  sans disjoncteur, une panne d'Odysee coûterait jusqu'à 15 s à chaque dossier ouvert par n'importe quel utilisateur.
- **Comportement par point d'entrée** :
  - **canal** : en cas d'échec, l'exception **remonte** (comportement du prototype conservé). Une liste vide ferait
    supprimer les éléments existants du dossier (`deadIds`, `ChannelManager.cs` L755-776), donc les faire sortir
    de « Reprendre » : recréés sous le dossier de conservation, ils gardent leur reprise mais n'y apparaissent plus
    (ADR-002 §3, L0.6) ;
  - **recherche** : `SearchAsync` **ne lève jamais**, annulation comprise ; en cas d'échec ou d'annulation, il renvoie la
    liste partielle disponible (parfois vide) et incrémente un compteur (RS-M4). **Correction** : la version initiale
    s'appuyait sur l'interception par `SearchManager` ; or celle-ci (`SearchManager.cs` L319-323, `catch (Exception)`,
    qui inclut `OperationCanceledException`) journalise en Warning **avec le terme en clair** (L321). Laisser
    remonter une exception, même d'annulation, ferait donc journaliser le terme ;
  - **contrôleurs et filtres du plugin** : code HTTP précis (401, 403, 404, 429, 502, 503) et message court en texte,
    sans détail interne ; **exception** : pour une requête anonyme sur un élément Odysee, tout refus est le 404 d'un Id
    inconnu (ADR-002 §1 c, RS-M3) ;
  - **`PlaybackInfo`** : un code `PlaybackErrorCode` (`NotAllowed`, `NoCompatibleStream`, `RateLimitExceeded`,
    `MediaBrowser.Model/Dlna/PlaybackErrorCode.cs` L11-21) plutôt qu'un échec du lecteur (ADR-003).
- Chaque erreur Odysee alimente `Diagnostics` (compteur, dernière erreur horodatée, sans donnée privée, ADR-006).

### 6. Journalisation

- `ILogger<T>` uniquement, avec des messages structurés. Les niveaux sont fixés ainsi :

  | Événement | Niveau |
  |---|---|
  | Démarrage, configuration chargée, purge exécutée | Information |
  | Erreur Odysee, disjoncteur ouvert, budget de débit épuisé | Warning, avec au plus 1 message par minute et par catégorie pour éviter d'inonder le journal |
  | **Chaque résolution RSS** (Id du claim, statut, durée, URL masquée) | **Debug**, plus le compteur `rss_resolutions_total` (prototype-results, ligne 2) |
  | Refus d'accès 401/403 sur les routes du plugin (audit F11) | Debug, plus un compteur |
  | Requête refusée par la garde financière | Information, sans donnée utilisateur |

- **Rédaction obligatoire** par un `LogRedactor` unique, testé :
  - les URL signées sont réduites à `schéma://hôte/chemin?***` (prototype `OdyseeUrls.Mask`) ;
  - le segment de hachage CDN est en plus remplacé par `***` pour `secure.odycdn.com/<hash>/…` (audit F4) ;
  - ne sont **jamais** journalisés : `rss_sig`, `hash77`, `auth_token`, `access_token`, `refresh_token`, `device_code`,
    `user_code`, en-tête `Authorization`, adresse e-mail.
- **Termes de recherche** : le plugin ne journalise que leur empreinte (8 premiers caractères d'un HMAC). Jellyfin
  journalise lui-même le terme en Debug (`SearchManager.cs` L312-316) : hors du contrôle du plugin, à documenter. Le
  Warning de l'hôte qui contient le terme (L321) n'est émis que si le fournisseur lève : le plugin ne lève jamais
  (§5, RS-M4).
- **Journaux de l'hôte hors du contrôle du plugin (RS-F4, RS-F8)**, à documenter pour l'administrateur (ne pas
  activer le niveau Debug en production, ou traiter ces journaux comme sensibles) :
  - « Slow HTTP Response » en Debug journalise l'URL complète, donc un éventuel `ApiKey=` de la chaîne de requête
    (`ResponseTimeMiddleware.cs` L51-58) ;
  - `StreamBuilder` journalise `Path` en Debug (`StreamBuilder.cs` L736-741, L1443-1451), donc l'adresse loopback et
    le claim lu ;
  - les noms de chaîne placés dans `Studios` deviennent des entités Studio en base, qui peuvent survivre à la purge des
    éléments et révéler les chaînes matérialisées, y compris par une recherche (persistance et journalisation de leur
    création par l'hôte : **NON VÉRIFIÉ**, vérification L0.12).
- **Test automatique** : les tests d'intégration capturent tous les journaux (fournisseur de journaux de test) et
  échouent si l'une des expressions interdites apparaît. Liste étendue (RS-F8) : `rss_sig=`, `rss_exp=`, `hash77=`,
  `Bearer `, `auth_token=`, `access_token`, `refresh_token`, `ApiKey=`, `api_key=` (insensible à la casse),
  `device_code`, `user_code`, le préfixe du marqueur de relais `relay/` suivi de sa valeur (ADR-003 §3b), toute valeur
  de clé du plugin encodée (hexadécimal ou base64), un terme de recherche de la fixture, un e-mail.

### 7. Arborescence cible

```
src/Jellyfin.Plugin.Odysee/
  Plugin.cs, PluginServiceRegistrator.cs, OdyseeConstants.cs
  Configuration/        PluginConfiguration.cs, IPluginConfigurationAccessor.cs, configPage.html (EmbeddedResource)
  Odysee/Abstractions/  IOdyseeCatalogApi.cs, IOdyseeTextSearchApi.cs, IOdyseeStreamLocator.cs, Models/*.cs
  Odysee/Http/          SdkProxyClient.cs, LighthouseClient.cs, RssStreamLocator.cs, OdyseeHttpErrors.cs
  Domain/               ClaimAccessGuard.cs, VerifiedFreeClaim.cs, ContentPolicy.cs, TagNormalizer.cs, ItemIdentity.cs
  Catalog/              OdyseeChannel.cs, FolderCatalog.cs, ClaimMapper.cs, RetentionRegistry.cs, RetentionService.cs
  Search/               OdyseeSearchProvider.cs, SearchMaterializer.cs, SearchFolderStore.cs
  Playback/             DynamicSourceFactory.cs, Mp4CodecProbe.cs, CodecStore.cs, SignedUrlResolver.cs,
                        RelayController.cs, PlaybackGate.cs, RelayTicketStore.cs, RelayMarker.cs,
                        StreamGuardFilter.cs, PlaybackInfoFilter.cs
  Images/               OdyseeImageProvider.cs, SafeImageFetcher.cs
  Auth/                 (phase 5) DeviceFlowService.cs, UserSecretStore.cs, OdyseeIdentityResolver.cs
  Caching/              DiskCache.cs, BoundedMemoryCache.cs
  Security/             LoopbackGuard.cs, RateLimiter.cs, LogRedactor.cs, IpAddressPolicy.cs, PluginKeyStore.cs,
                        RedirectTargetValidator.cs
  Diagnostics/          PluginMetrics.cs, RecentErrors.cs
  Admin/                AdminController.cs
tests/Jellyfin.Plugin.Odysee.Tests/              unitaires (sans réseau)
tests/Jellyfin.Plugin.Odysee.IntegrationTests/   fixtures JSON réelles anonymisées, hôte MVC de test (ADR-008)
tests/fixtures/odysee/                           réponses réelles anonymisées
```

**Réutilisé du prototype** (refactorisé, non jeté) :

| Élément du prototype | Devient | Changement |
|---|---|---|
| `ClaimAccessGuard` + 165 tests | `Domain/ClaimAccessGuard` | Durci (F1, F3, mature), produit `VerifiedFreeClaim` |
| `ClaimMapper` | `Catalog/ClaimMapper` | Sources dynamiques, `OfficialRating`, pas d'`ImageUrl` (ADR-003, ADR-005) |
| `OdyseeClient` | `SdkProxyClient` + `LighthouseClient` | Scindé, sans redirection |
| `OdyseeUrls` | `RssStreamLocator` + `LogRedactor` | Liste blanche conservée |
| `OdyseeStreamResolver` | `SignedUrlResolver` | Cache conservé, budget de débit ajouté |
| `StreamRouteMatcher` + filtres | `StreamGuardFilter` | Correspondance par descripteur d'action plutôt que par chemin (ADR-003) |
| `OdyseeSearchProvider` | `Search/*` | Attente bornée, quota, purge, empreinte du terme (ADR-002) |
| `OdyseeRequestThrottle` | `Security/RateLimiter` | Concurrence + budget par fenêtre |

**Supprimé** : `PlayTokenService`, `PlayPathBuilder`, la route `/Odysee/Play`, la route `/Odysee/Stream` à jeton, le
secret HMAC dans la configuration, `AssumedVideoCodec`/`AssumedAudioCodec` comme réglages obligatoires (ADR-003).

## Alternatives écartées

- **Plusieurs assemblies** (un par couche) : chaque DLL doit être listé dans `build.yaml` et dans le ZIP, et les
  risques de chargement augmentent. Les espaces de noms et un test d'architecture (dépendances interdites)
  suffisent.
- **Bibliothèques tierces à l'exécution** (Polly, Refit, etc.) : elles devraient être embarquées dans le ZIP, avec un
  risque de conflit de versions avec l'hôte. Les réessais et le disjoncteur décrits ici tiennent en moins de
  200 lignes testées.
- **Garder `IOdyseeClient` monolithique** : remplacer la voie RSS obligerait à toucher le catalogue et la recherche.
- **`IStartupFilter` ou middleware** pour les gardes : écarté dès le prototype, car il s'insère avant le routage et
  l'authentification (`Jellyfin.Server/Startup.cs` L173-177, `prototype-notes.md` §3.4).

## Conséquences

- La structure du prototype change fortement, mais ses éléments testés (garde, mapping, URL, résolveur, filtres)
  sont repris.
- La garde financière devient une contrainte de type : un développeur ne peut pas obtenir d'URL de flux sans passer
  par elle.
- Le disjoncteur peut afficher une erreur de canal pendant 60 s après une panne brève d'Odysee. C'est voulu, car cela
  protège les autres utilisateurs du serveur.
- `AddHostedService` depuis un plugin fonctionne (VÉRIFIÉ, L0.7) : les services de fond (conservation, purge des
  recherches, balayage du cache) s'appuient dessus.

## Vérification

| Contrôle | Type | Responsable |
|---|---|---|
| Test d'architecture : aucune référence de `Domain`/`Odysee.Abstractions` vers `Microsoft.AspNetCore`/`MediaBrowser.Controller` | Unitaire (réflexion) | expert tests |
| Aucune chaîne `"get"` de méthode JSON-RPC, `purchase_create`, `preference_set`… dans l'assembly | Unitaire | expert tests |
| `IOdyseeStreamLocator` n'est appelable qu'avec `VerifiedFreeClaim` | Compilation + unitaire | backend |
| Disjoncteur, réessai unique, absence de réessai sur 429 et RSS | Unitaire (`HttpMessageHandler` factice + `FakeTimeProvider`) | backend |
| Aucun secret ni URL signée dans les journaux capturés, avec la liste étendue du §6 (RS-F8) | Intégration | expert sécurité |
| `SearchAsync` ne lève jamais, même avec un jeton annulé (RS-M4) | Unitaire | backend |
| `AddHostedService` depuis le registrateur démarre bien dans Jellyfin 12.4. VÉRIFIÉ (L0.7, 2026-11-22) sur prototype : `StartAsync` à chaque démarrage, `StopAsync` à l'arrêt ; à rejouer sur le code du lot L1/L4 | Conteneur (lot 0) | orchestrateur / expert Docker |
| Chargement du plugin, `Active`, aucun `Malfunctioned` | Conteneur | expert Docker |
