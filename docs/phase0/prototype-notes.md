# Prototype phase 0 : notes techniques

- Date : 2026-11-19. Branche `proto/phase0-poc`.
- Cible : Jellyfin **v12.4** (`jellyfin/jellyfin@83d0d0e`), paquets NuGet `Jellyfin.Controller` et `Jellyfin.Model` **12.4.0**, `net10.0`.
- Statut : **prototype de faisabilité**. Le code compile et passe ses tests unitaires. Tests en conteneur réalisés ensuite par l'orchestrateur : voir [`prototype-results.md`](prototype-results.md). Audit : [`audit-phase0.md`](audit-phase0.md).

Références de code : sauf mention contraire, les chemins `Xxx/...` désignent `jellyfin/jellyfin` au tag v12.4.

## 1. Arborescence

| Élément | Rôle |
|---|---|
| `Jellyfin.Plugin.Odysee.sln`, `global.json` (SDK 10.0.100, `rollForward: latestFeature`), `Directory.Build.props` | `net10.0`, `Nullable`, `TreatWarningsAsErrors`, `AnalysisMode=AllEnabledByDefault`, StyleCop 1.2.0-beta.556, version 0.0.1.0 |
| `.editorconfig`, `stylecop.json` | Règles d'analyse, allégées pour un prototype (ordre des membres, en-têtes de fichier) |
| `build.yaml` | `guid 06d7b1df-69e7-40e5-af4c-ee7cc61b99a2`, `targetAbi 12.4.0.0`, `framework net10.0` |
| `src/Jellyfin.Plugin.Odysee/` | Plugin. `Jellyfin.Controller`/`Jellyfin.Model` en `ExcludeAssets=runtime`, `Private=false` ; `FrameworkReference Microsoft.AspNetCore.App`, qui fournit aussi `Microsoft.Extensions.Http` et `Caching.Memory` à l'exécution |
| `tests/Jellyfin.Plugin.Odysee.Tests/` | xUnit, aucun accès réseau (gestionnaire HTTP factice) |
| `scripts/build-plugin.sh` | `dotnet publish -c Release`, puis copie dans `artifacts/plugin/` de **la DLL du plugin et de `meta.json` seulement**. Le dossier est vidé sans être supprimé, car c'est un point de montage |

## 1 bis. Écarts assumés par rapport à la demande

| Demande | Implémentation | Raison |
|---|---|---|
| « `resolve` du claim » avant l'URL RSS | `claim_search` avec `claim_ids=[id]`, réponse de moins de 60 s (`OdyseeClient.GetClaimByIdAsync`). `IOdyseeClient.ResolveAsync` existe mais n'est pas utilisé pour la lecture | Le point de redirection ne connaît que le `claim_id`, alors que `resolve` exige une URL `lbry://nom#id`. `claim_search claim_ids` est la méthode d'hydratation du frontend, de Tizen et de Roku (api-inventory §2.1). Elle renvoie les mêmes objets claim (docstring SDK, §2.2) et omet les claims bloqués, ce qui donne un 404. La garde s'applique au claim ainsi obtenu |
| `GET /Odysee/Play/{claimId}` en `[Authorize]` | Gardé, plus une route `/Odysee/Stream/{claimId}` anonyme à jeton HMAC | Voir §3.1 : `[Authorize]` bloque la balise `<video>` du web et le relais `static=true` |
| Filtre `IStartupFilter` ou équivalent | Filtres MVC globaux (`Configure<MvcOptions>`) | Voir §3.4 |
| Version du plugin 0.0.1.0 | `build.yaml` et assembly en `0.0.1.0`, mais `meta.json` en **`0.0.1`** | Délibéré, à cause du montage en lecture seule (voir §6.1). **Ne pas « aligner » ces deux valeurs** |
| Codec `h264`/`aac` seulement si une source est fiable | Codecs vides par défaut, réglables | Aucune source fiable (§3.7). Le premier test de lecture renverra `NoCompatibleStream` tant que les codecs ne sont pas réglés : c'est le comportement attendu, pas un bogue |

## 2. Composants

| Composant | Fichier | Ce qu'il fait |
|---|---|---|
| `Plugin` | `Plugin.cs` | `BasePlugin<PluginConfiguration>`, Id fixe. Génère au premier démarrage le secret HMAC (32 octets aléatoires, jamais journalisé). Incrémente `MediaSourceRevision` quand les codecs déclarés changent |
| `PluginConfiguration` | `Configuration/` | `AssumedVideoCodec`, `AssumedAudioCodec` (vides par défaut, voir §4.1), `PlayTokenSecret`, `PlayTokenLifetimeHours` (8 h), `MediaSourceRevision` |
| `PluginServiceRegistrator` | `PluginServiceRegistrator.cs` | Deux `HttpClient` nommés, `Odysee` et `OdyseeNoRedirect` (`AllowAutoRedirect=false`) : User-Agent `Jellyfin-Plugin-Odysee/0.0.1 (+https://github.com/garnajee/jellyfin-plugin-odysee)`, délai de 15 s, gestionnaire `OdyseeThrottleHandler` (sémaphore global, 2 requêtes simultanées). Enregistre aussi `IChannel` et les filtres MVC globaux |
| `IOdyseeClient` / `OdyseeClient` | `Odysee/` | Abstraction remplaçable, cache mémoire de 5 min. `claim_search` pour les tendances (`order_by [trending_group, trending_mixed]`) et les récents (`order_by [release_time]`, `release_time "<now"`). Filtres côté Odysee : `claim_type [stream]`, `stream_types [video]`, `media_types [video/mp4]`, `has_source true`, `fee_amount "<=0"`, `not_tags [c:members-only, c:purchase, c:rental, c:unlisted, mature, nsfw, porn, xxx]`. Sur-échantillonnage ×3, passage par la garde, puis troncature à 20. Méthodes `resolve`, recherche lighthouse puis enrichissement par `claim_search claim_ids` (ordre lighthouse conservé), et `GetClaimByIdAsync` avec âge maximal |
| `ClaimAccessGuard` | `Odysee/ClaimAccessGuard.cs` | **Garde financière**, qui refuse par défaut en cas de doute. Refusé si : `fee` présent avec un montant > 0 ou illisible ; tag `c:members*`, `c:purchase`, `c:purchase:*`, `c:rental`, `c:rental:*` ou `c:unlisted` (le paiement fiat laisse `fee` absent, d'où les tags) ; `release_time` dans le futur ; pas `value_type=stream`, pas `stream_type=video`, pas `media_type=video/mp4`, ou `sd_hash` invalide ; `claim_id` qui n'est pas 40 caractères hexadécimaux minuscules |
| `OdyseeUrls` | `Odysee/OdyseeUrls.cs` | URL RSS `https://odysee.com/$/rss/media/{name}/{claimId}/{sd6}.mp4`. Liste blanche de redirection : https, port par défaut, pas d'identifiants dans l'URL, hôte `player.odycdn.com` ou `secure.odycdn.com`. Lecture de `rss_exp`. `Mask()` remplace la requête par `?***` dans les journaux |
| `OdyseeStreamResolver` | `Odysee/OdyseeStreamResolver.cs` | Claim de moins de 60 s, **garde**, puis seulement ensuite URL RSS, `HEAD` sans suivre la redirection, validation du `Location`, et cache jusqu'à `min(5 min, rss_exp − 90 s)` |
| `OdyseeChannel` (`IChannel`) | `Catalog/OdyseeChannel.cs` | Racine avec deux dossiers, « Tendances » (`trending`) et « Récents » (`recent`), de 20 éléments gratuits chacun. Dossiers cachés `search:<terme>` réservés à la recherche. En cas d'échec Odysee, l'exception remonte volontairement, car un résultat vide ferait purger les éléments existants (`deadIds`, `ChannelManager.cs` L755-776) |
| `ClaimMapper` | `Catalog/ClaimMapper.cs` | `ChannelItemInfo`. **Id = claim_id** (devient `ExternalId`), type `Media`/`Video`/`Clip`, titre, description suivie de l'URL odysee.com, miniature distante (https seulement), dates, durée, tags hors `c:*`, chaîne dans `Studios`, `ProviderIds["Odysee"]`, `HomePageUrl`. **Source statique unique** (pas de source dynamique, pas d'`ISupportsMediaProbe`) : `Path` = point de redirection du plugin, `Protocol=Http`, `IsRemote=true`, `Container=mp4`, `SupportsDirectPlay=true`, `SupportsTranscoding/DirectStream/Probing=false`. **Un flux vidéo est toujours déclaré** (dimensions si connues) ; le flux audio ne l'est que si son codec est configuré |
| `PlayTokenService`, `PlayPathBuilder` | `Playback/` | Jetons HMAC-SHA256 : jeton client `(claim, utilisateur, expiration)` et jeton relais `(claim)`. Comparaison à temps constant |
| `OdyseePlayController` | `Api/OdyseePlayController.cs` | `GET/HEAD /Odysee/Play/{claimId}` en **`[Authorize]`**, et `GET/HEAD /Odysee/Stream/{claimId}` anonyme **à jeton**. Réponses : 302 vers l'URL signée avec `Cache-Control: no-store` ; 403 avec un message clair si le contenu est payant, réservé aux membres, en location, non répertorié, programmé ou non MP4 ; 404 s'il est introuvable ; 502 en cas d'échec Odysee ou de redirection hors liste blanche ; 401 pour un jeton absent, invalide ou expiré. User-Agent `Lavf*` (ffmpeg/ffprobe) : 403 |
| `OdyseeTranscodeGuardFilter` | `Filters/` | Filtre d'action MVC global. 403 pour les éléments du canal Odysee sur `Videos|Audio/{id}/master.m3u8`, `main.m3u8`, `live.m3u8`, `hls1/…`, `hls/…`, `Audio/{id}/universal`, et `…/stream[.ext]` **sans** `static=true` |
| `OdyseePlaybackInfoFilter` | `Filters/` | Filtre de résultat MVC global sur `Items/{id}/PlaybackInfo` (GET et POST) pour les éléments Odysee : `TranscodingUrl=null`, `TranscodingContainer=null`, `SupportsTranscoding=false`, `SupportsDirectStream=false`. `ErrorCode=NoCompatibleStream` si aucune source n'est en lecture directe. `Path` est remplacé par l'URL client à jeton |
| `OdyseeSearchProvider` | `Search/` | `IInternalSearchProvider`, découvert par `GetExports<ISearchProvider>()` (`ApplicationHost.cs` L748). Voir §3.3 |
| `StreamRouteMatcher`, `OdyseeItemLookup` | `Filters/` | Correspondance pure des routes, testée. Identifie les éléments par `item.ChannelId == GetNewItemId("Channel Odysee", typeof(Channel))` (`ChannelManager.cs` L604-609) |

## 3. Réponses aux questions du prototype

### 3.1 Point de redirection, `Path` et authentification (risque n° 1)

**`[Authorize]` seul ne suffit pas.** Deux constats, déduits du code et non testés :

1. **Web en lecture directe** : jellyfin-web v12.4 `playbackmanager.js` L2876-2878 fait `mediaUrl = mediaSource.Path` sans ajouter de jeton. La balise `<video>` n'envoie aucun en-tête `Authorization`, donc `[Authorize]` répond 401.
   - Le web n'ajoute `ApiKey` qu'aux URL `/Videos/{id}/stream…` (L2884-2901).
2. **Relais `static=true`** (nouveau lecteur Android TV, hôtes sans `RemoteVideo`) : `FileStreamResponseHelpers.GetStaticRemoteStreamResult` (L29-55) appelle `state.MediaPath` avec le client `NamedClient.Default`. Il ne transmet que **User-Agent et Range**, donc aucune authentification.
   - Ce client suit les redirections : `SocketsHttpHandler` par défaut (`Startup.cs` L88-93), où `AllowAutoRedirect` vaut vrai par défaut en .NET.

**Solution implémentée : deux routes.**

| Route | Utilisée par | Contrôle |
|---|---|---|
| `/Odysee/Play/{claimId}` | Clients qui envoient l'en-tête Jellyfin (tests manuels, futurs clients) | `[Authorize]` : politique par défaut de Jellyfin (utilisateur actif, accès distant, horaires parentaux) |
| `/Odysee/Stream/{claimId}?u=&e=&s=` | `<video>` web, ancien lecteur Android TV (URL directe) | Jeton client HMAC lié à (claim, utilisateur, expiration à 8 h), plus un utilisateur existant et non désactivé. **Ce jeton n'est jamais stocké** : il n'est inséré dans `Path` que dans la **réponse** PlaybackInfo, par le filtre de résultat |
| `/Odysee/Stream/{claimId}?r=` | Relais `static=true` du serveur lui-même | Jeton relais HMAC (claim seul) **et** connexion directe en boucle locale : `RemoteIpAddress` de boucle locale, sans `X-Forwarded-For`, `X-Original-For`, `X-Real-IP`, `Forwarded` ni `X-Forwarded-Host` |

- **`Path` stocké en base** (`channelmediasourceinfos.json`, partagé, visible par tout utilisateur via `Fields=MediaSources`, `DtoService.cs` L410) : `http://127.0.0.1:{HttpPort}{BaseUrl}/Odysee/Stream/{claimId}?r=<jeton relais>`.
  - Il est **stable**, ne contient **ni URL signée ni jeton expirant**, et ne sert à rien hors de la boucle locale.
- **Compromis** :
  - (a) Le jeton relais est permanent par claim, mais il n'ouvre rien de plus qu'une redirection vers un contenu gratuit, et uniquement depuis 127.0.0.1.
  - (b) Si un proxy inverse tourne dans **le même espace réseau** que Jellyfin (réseau hôte) **sans** en-têtes de transfert, le trafic externe paraît venir de la boucle locale. Un attaquant qui aurait lu un `Path` stocké (donc un utilisateur Jellyfin) pourrait alors faire interroger Odysee par le serveur.
  - (c) Le jeton client vaut 8 h : une pause plus longue fait échouer la reprise jusqu'au prochain PlaybackInfo.
  - (d) L'adresse publique est reconstruite depuis la requête PlaybackInfo (`Scheme://Host + PathBase`). Derrière un proxy https sans `KnownProxies`, le schéma peut être `http`, ce qui provoque un blocage pour contenu mixte côté navigateur.
- **Pourquoi pas `ApiKey=<jeton Jellyfin>` dans `Path`** : la requête accepte bien `ApiKey` hors mode legacy (`AuthorizationContext.cs` L103-106), mais insérer le jeton de session complet de l'utilisateur dans une URL serait plus risqué qu'un jeton limité à un claim et à une durée.

### 3.2 Modèle de source

- Le modèle retenu est une source **statique seule** : pas d'`IRequiresMediaInfoCallback`, pas d'`ISupportsMediaProbe`, donc pas d'Id en double (`jellyfin12-study.md` §5.4 bis).
- Les sources ne sont réécrites en base que si `isNew` ou `forceUpdate` (`ChannelManager.cs` L1175-1185). Un changement de codec dans la configuration :
  - incrémente `MediaSourceRevision` ;
  - change `DataVersion`, donc le chemin du cache de 3 h ;
  - ajoute la révision en secondes à `DateModified`, ce qui force `forceUpdate` (L1075-1080, `info.DateModified > item.DateModified`).

  Ce mécanisme est NON VÉRIFIÉ en conteneur.

### 3.3 Recherche : peut-on créer les éléments à la recherche ? (risque n° 2)

L'approche implémentée a été choisie après lecture de `SearchManager.cs`, `ItemsController.cs` L353-375, `ChannelManager.cs` L709-780 et L933-1197, et `LibraryManager.cs` L2090-2121. Elle se déroule ainsi :

1. `CanSearch` est strict : utilisateur présent, terme d'au moins 3 caractères, aucun `IncludeItemTypes` ou bien `Video` présent, `Video` non exclu, `MediaTypes` vide ou contenant `Video`, `ParentId` vide ou égal au canal.
2. Contrôle d'accès dans le fournisseur, car `SearchManager` ne filtre pas les fournisseurs internes : `Channel.IsVisible(user)`.
3. Une seule matérialisation à la fois par terme (`Lazy<Task>` partagée, plus un verrou global), avec un cache des Id de 5 min : le web lance environ 7 requêtes en parallèle, Android TV environ 15.
4. Création, si besoin, d'un `Folder` **sans parent**, avec `ChannelId` = canal, `ExternalId = "search:<terme>"`, un nom neutre (« Odysee search ») et l'Id `GetNewItemId("odysee-search:<terme>", typeof(Folder))`, via `ILibraryManager.CreateItem(folder, null)`.
5. Appel à `IChannelManager.GetChannelItemsInternal(new InternalItemsQuery(user){ ChannelIds=[canal], ParentId=dossier })`. C'est le seul point d'entrée public qui crée des éléments de canal. Il appelle `OdyseeChannel.GetChannelItems(FolderId="search:<terme>")`, puis `GetChannelItemEntityAsync`, qui fait `CreateItem` et `SaveMediaSources`.
6. Renvoi des Id avec un score modéré (≤ 40), pour ne pas écraser les correspondances SQL (100/80/75/50).

**Ce qui n'est PAS garanti (à tester) :**

- **Visibilité** :
  - Les éléments ont un parent sans parent ; leur `TopParentId` est donc probablement ce dossier, pas le canal.
  - La recherche par `ItemIds` saute le filtre `TopParentIds` (`AddUserToQuery`, L2097-2104).
  - `IsVisibleStandalone` passe par `Channel.IsChannelVisible` (`BaseItem.cs` L2075-2083), sans chaîne de parents.
  - Ce raisonnement est déduit du code et NON VÉRIFIÉ.
- **Nettoyage** : une tâche de maintenance pourrait supprimer des dossiers ou éléments sans parent. NON VÉRIFIÉ.
- **Bascule de parent** : un claim déjà présent dans « Tendances » qui apparaît dans une recherche change de `ParentId` (`forceUpdate`, L1090-1096). Il peut alors disparaître de « Tendances » jusqu'au prochain rafraîchissement de ce dossier.
- **Cache de 3 h** : `GetChannelItems` ne rappelle pas le canal pendant 3 h pour un même dossier et lit la base à la place. Une recherche répétée renvoie donc les mêmes résultats pendant 3 h.
- **Ordre** : `GetItemsResult` trie selon la base, pas selon la pertinence lighthouse. Le score donne l'ordre lighthouse, mais la fusion avec SQL peut le modifier.
- **Confidentialité** : le terme recherché est stocké en base (`ExternalId` du dossier) et l'Id du dossier est dérivé du terme. Ce dossier n'est jamais listé, mais un utilisateur qui connaît le terme pourrait calculer son Id.
- **Latence** : la première recherche d'un terme coûte lighthouse + `claim_search` + 20 `CreateItem`, sous le délai de 15 s par requête.
- **`IExternalSearchProvider` tiers** : s'il renvoie des résultats, il masque les nôtres (`SearchManager.cs` L110-113).

**Repli si le scénario 8 montre des résultats invisibles** (par exemple à cause du dossier sans parent ou du `TopParentId`) : passer à `ParentId = canal` pour le dossier de recherche. Les coûts sont connus :
- le dossier devient visible à la racine du canal pour tous les utilisateurs, et le terme apparaît s'il sert de nom ;
- il est purgé, avec ses éléments, par les `deadIds` au prochain rafraîchissement de la racine (toutes les 3 h ou au premier parcours).

Dernier repli : canal seul. La recherche ne trouve alors que les éléments déjà parcourus, via `SqlSearchProvider` (rapport §2).

### 3.4 Garde-fou transcodage (risque n° 3)

- **(a) Refus des routes : implémenté** par un filtre MVC global (`Configure<MvcOptions>` dans `IPluginServiceRegistrator`), plutôt que par un `IStartupFilter`. Raisons :
  - un `IStartupFilter` s'insère avant `app.UseBaseUrlRedirection()` et `app.Map(BaseUrl)` (`Startup.cs` L173-177), donc avant le routage et l'authentification ;
  - le filtre MVC voit le chemin sans `BaseUrl` et s'applique à toutes les routes de streaming, qui sont toutes des contrôleurs MVC.

  Le relais `stream?static=true` reste autorisé (décision de l'orchestrateur). Le fonctionnement réel dans l'hôte Jellyfin est **NON VÉRIFIÉ** : prise en compte de `MvcOptions` configurées depuis le plugin, et ordre par rapport à `AddJellyfinApi`.
- **(b) Réécriture de `PlaybackInfo` : implémentée** sans réécrire de JSON brut. `ActionResult<PlaybackInfoResponse>` est converti en `ObjectResult` avant les filtres de résultat, donc le filtre modifie l'objet. Limites :
  - seul l'appel `PlaybackInfo` est couvert ;
  - les clients qui lisent les sources ailleurs (`/Items/{id}?Fields=MediaSources`) voient le `Path` stocké, en boucle locale, et ne peuvent pas lire ;
  - l'affichage de `NoCompatibleStream` par le client est **NON VÉRIFIÉ**.
- `Items/{id}/Download` est bloqué nativement par Jellyfin pour une source Http (`Video.CanDownload` → `IsFileProtocol`, constat d'audit). Non couvert : l'extraction de sous-titres (`Videos/{id}/{mediaSourceId}/Subtitles/...`, ffmpeg sur la source distante). Aucun flux de sous-titres n'est déclaré, mais ces routes ne sont pas bloquées.

### 3.5 Analyses serveur et invariant « listing sans RSS »

L'invariant est : le listing, la recherche et les analyses ne touchent jamais les URL RSS ou de flux ; seule une lecture effective le fait. Il tient si les points suivants se confirment (déduit du code, NON VÉRIFIÉ) :

- `ProbeProvider` ne sonde que si `IsFileProtocol` ou `EnableRemoteContentProbe` (`MediaBrowser.Providers/MediaInfo/ProbeProvider.cs` L322). `EnableRemoteContentProbe` n'est posé qu'à la lecture, en l'absence de flux vidéo (`MediaSourceManager.cs` L182-197) ; on en déclare toujours un.
- `VideoImageProvider` (L126), `EmbeddedImageProvider` (L237) et `TrickplayProvider` (L56) exigent `IsFileProtocol`.
- Les tâches `TrickplayImagesTask`, `ChapterImagesTask` et `MediaSegmentExtractionTask` filtrent `SourceTypes=[Library]`.
- Défense supplémentaire : les deux routes refusent un User-Agent `Lavf*`. Le User-Agent réel de ffprobe dans Jellyfin est NON VÉRIFIÉ.

### 3.6 Identité des éléments et contenu par utilisateur (risque n° 4)

- Id Jellyfin = `GetNewItemId(claimId + "Odysee" + "16", typeof(Video))`. Il est stable tant que le nom du canal (`OdyseeConstants.ChannelName`, **ne jamais le changer**) et le type `Clip`/`Video` restent les mêmes.
- Il n'y a **pas** de dossier par utilisateur dans ce prototype : les dossiers Tendances et Récents sont communs, sans `IHasCacheKey`. Le risque n° 4 n'est donc testable qu'en partie : persistance et visibilité partagée des éléments, purge `deadIds`.

### 3.7 Codec

Odysee ne publie pas le codec dans ses métadonnées. Le code de lbry-sdk (`OdyseeTeam/lbry-sdk`, `lbry/file_analysis.py`, dernier commit sur le fichier `e063dcb`, L144-196) qualifie de « streamable » les vidéos **h264, vp8, vp9, av1 ou theora** et les pistes audio **aac, mp3, flac, vorbis ou opus**.

- Il n'existe donc **aucune source fiable** garantissant du H.264/AAC : la valeur par défaut est **inconnue** (`AssumedVideoCodec`/`AssumedAudioCodec` vides).
- Conséquence déduite du code : `ContainerHelper.ContainsContainer(listeDuProfil, "")` renvoie `false` pour une liste positive (`MediaBrowser.Model/Extensions/ContainerHelper.cs` L63-68). Avec un codec inconnu, **la lecture directe est refusée** par les profils qui listent leurs codecs. Le filtre PlaybackInfo renvoie alors `NoCompatibleStream`.
- Option proposée pour les tests (et piste V1) : configurer `h264`/`aac` en assumant le risque, puis observer les échecs. Plus tard : analyser l'atome `moov` par une requête Range limitée, à la lecture uniquement (coût : une requête de flux de plus, soumise à la limite de débit).

## 4. Vérifié par compilation et tests

- `dotnet build` de la solution : 0 avertissement, 0 erreur, avec `TreatWarningsAsErrors` et `AnalysisMode=AllEnabledByDefault`. Toutes les interfaces Jellyfin utilisées existent avec ces signatures dans les paquets 12.4.0 : `IChannel`, `ChannelItemInfo`, `MediaSourceInfo`, `IInternalSearchProvider`, `SearchProviderQuery`, `SearchResult`, `IChannelManager.GetChannelItemsInternal`, `ILibraryManager.CreateItem` et `GetNewItemId`, `IServerApplicationHost.GetLocalApiUrl`, `IPluginServiceRegistrator`, `PlaybackInfoResponse`.
- `dotnet test` : 165 tests, tous réussis, sans réseau. Ils couvrent :
  - la garde financière (prix, tags fiat, membres, non répertorié, programmé, type de média, identifiants) ;
  - le mapping claim vers `ChannelItemInfo` (Id stable, source statique, flux déclarés) ;
  - l'URL RSS, la liste blanche de redirection et le masquage ;
  - le résolveur (HEAD sans redirection, cache 5 min / `rss_exp`, **RSS jamais appelé pour un claim payant ou réservé aux membres**, erreurs 404/502) ;
  - le client (corps JSON-RPC, recherche lighthouse puis enrichissement, nombres tolérants, cache, limite de 2 requêtes simultanées) ;
  - les jetons HMAC, la détection de boucle locale (dont `::ffff:127.0.0.1`), la réécriture de PlaybackInfo, l'éligibilité à la recherche et la correspondance des routes.
- Test de mutation manuel : avec le contrôle de prix de la garde désactivé, 9 tests échouent. Les tests détectent donc bien la régression. Le fichier a été restauré.
- `scripts/build-plugin.sh` : `artifacts/plugin/` contient `Jellyfin.Plugin.Odysee.dll` et `meta.json`, et aucune autre DLL n'est publiée.

## 5. NON VÉRIFIÉ : scénarios à jouer en conteneur

Préalable pour les scénarios de lecture : régler `AssumedVideoCodec=h264` et `AssumedAudioCodec=aac` **avant** le premier parcours du canal. Le plugin n'a **pas de page de configuration**. Deux méthodes :

- `GET /Plugins/06d7b1df-69e7-40e5-af4c-ee7cc61b99a2/Configuration` avec un jeton administrateur, modifier les deux champs, puis `POST` du document complet au même chemin. `UpdateConfiguration` incrémente alors `MediaSourceRevision`. **Toujours renvoyer `PlayTokenSecret` vide ou inchangé** : une valeur vide conserve le secret actuel.
- Ou bien, Jellyfin arrêté, éditer `/config/data/plugins/configurations/Jellyfin.Plugin.Odysee.xml` puis redémarrer. Cette voie contourne `UpdateConfiguration` : **incrémenter `MediaSourceRevision` à la main**, sinon les sources déjà stockées ne sont pas réécrites.

Garder une passe avec les codecs vides pour le scénario 7.

1. **Chargement** : journal `Loaded plugin: Odysee 0.0.1`, plugin `Active`, aucune erreur `SaveManifest` sur le montage en lecture seule (voir §6.1). Le canal « Odysee » apparaît dans les vues.
2. **Navigation** : Tendances et Récents affichent 20 éléments chacun, avec titre, miniature, durée et description. Aucune requête vers `odysee.com/$/rss` ni `player.odycdn.com` pendant le listing ; vérifier par les journaux en niveau Debug ou par capture réseau. Id stables d'un rafraîchissement à l'autre.
3. **Web, lecture directe** (question centrale du risque n° 1) :
   - `PlaybackInfo` renvoie `Path = http(s)://<hôte>/Odysee/Stream/<claim>?u=&e=&s=`, `TranscodingUrl` nul, `SupportsDirectPlay` vrai ;
   - la balise `<video>` reçoit une 302 vers `player.odycdn.com`, puis 206 ;
   - **avance rapide après plus de 11 min de lecture ou de pause** (au-delà de `rss_exp`, environ 10 min) : **noter dans DevTools > Réseau l'URL réellement visée par la requête Range de l'avance rapide**. Deux issues possibles :
     - **elle revient vers `/Odysee/Stream/...`** : le point stable fonctionne sur le web, et une URL fraîche est obtenue (cache ≤ 5 min, `rss_exp − 90 s`) ;
     - **elle part directement vers l'URL CDN mémorisée après la redirection et reçoit 403** (comportement probable du chargeur média de Chromium, NON VÉRIFIÉ) : la lecture directe web **ne peut pas** dépasser `rss_exp` par conception. Seuls le relais `static=true` et les lecteurs qui rouvrent l'URL d'origine (ExoPlayer, à vérifier) profitent du point stable ;
   - noter aussi le comportement de Firefox si possible.
4. **Relais `static=true`** (`/Videos/{id}/stream.mp4?static=true&ApiKey=…`, comme le nouveau lecteur Android TV) :
   - le relais appelle `http://127.0.0.1:8096/Odysee/Stream/<claim>?r=` et est accepté (boucle locale, `::ffff:127.0.0.1` compris) ;
   - il suit la 302 en https et transmet `Range` après la redirection ;
   - l'avance rapide au-delà de 15 min fonctionne ;
   - vérifier que `RemoteIpAddress` vaut bien 127.0.0.1 dans le conteneur (Jellyfin écoute sur 0.0.0.0).
5. **Android TV** (ancien et nouveau lecteur) : lecture et avance rapide au-delà de 15 min.
6. **Sécurité des routes** :
   - `/Odysee/Stream/<claim>?r=<jeton>` depuis l'hôte, hors conteneur : 401 ;
   - jeton client modifié ou expiré : 401 ;
   - `/Odysee/Play/<claim>` sans en-tête : 401, et avec en-tête : 302 ;
   - User-Agent `Lavf/…` : 403.
7. **Garde-fou transcodage** : pour un élément Odysee, `GET /Videos/{id}/master.m3u8`, `/main.m3u8`, `/live.m3u8`, `/hls1/main/0.ts` et `/stream` (sans `static`) renvoient **403**, et ffmpeg n'est jamais lancé (journaux `FFmpeg`, dossier `transcodes`). Les mêmes routes restent utilisables pour un élément local. Avec les codecs vides, ou un profil client qui refuse le MP4, PlaybackInfo renvoie `ErrorCode=NoCompatibleStream` : vérifier ce qu'affichent le web et Android TV. Vérifier aussi que l'enregistrement de `MvcOptions` depuis le plugin est bien pris en compte.
8. **Recherche** :
   - `/Items?searchTerm=linux&mediaTypes=Video&recursive=true` et `/Search/Hints?searchTerm=linux` renvoient des éléments Odysee dans la rangée Vidéos du web et d'Android TV ;
   - les éléments sont lisibles ;
   - une seule matérialisation pour les requêtes parallèles ;
   - le dossier « Odysee search » n'apparaît pas dans le canal ;
   - le dossier et les éléments survivent aux tâches planifiées (nettoyage, rafraîchissement des canaux) ;
   - observer la bascule de parent avec Tendances ;
   - un utilisateur sans accès au canal n'obtient aucun résultat Odysee.
9. **Changement de codec** après un premier listing : les sources stockées sont réécrites (`channelmediasourceinfos.json`) au prochain parcours.
10. **Claims protégés** : `/Odysee/Play/<claim c:members-only>` et `/Odysee/Play/<claim c:purchase>` renvoient 403, **sans aucune requête vers `odysee.com/$/rss`** (capture réseau). Ne jamais tester un claim `fee > 0` en dehors de cette vérification.
11. **Limite de débit** : lire 3 vidéos différentes en moins de 2 min et observer les 429 éventuels de `player.odycdn.com` (`download=true`, limite de 2 claims, api-inventory §4.2).

## 6. Risques et points bloquants connus

1. **Montage `:ro` et `SaveManifest`.**
   - `PluginManager.CreatePluginInstance` (L633-653) réécrit `meta.json` si `manifest.Version == instance.Version.ToString()`. La condition, sans `!`, semble inversée.
   - Elle le réécrit aussi si l'Id diffère. Sans `meta.json`, l'Id est MD5(nom), donc il diffère toujours.
   - `SaveManifest` n'intercepte que `ArgumentException` (L372-385). Une `IOException` sur un montage en lecture seule remonte, fait passer le plugin en `Malfunctioned`, et `ChangePluginState` retente une écriture.
   - **Contournement appliqué** : `meta.json` porte `version "0.0.1"`, différente de `"0.0.1.0"` (version de l'assembly), avec le même Id et `status "Active"`. Aucune écriture n'est alors tentée. À vérifier au scénario 1 ; à défaut, monter le dossier en lecture-écriture.
2. **Lecture directe web et `rss_exp`** : le navigateur peut réutiliser l'URL CDN obtenue après la redirection pour les requêtes Range suivantes, d'où un 403 après environ 10 min. Le point stable ne protégerait alors que le relais `static=true`. Issue décisive du scénario 3.
3. **Secret HMAC lisible par les administrateurs** : `PlayTokenSecret` est dans la configuration du plugin, exposée par `GET /Plugins/{id}/Configuration` à tout administrateur ou clé API administrateur. Risque faible (un administrateur contrôle déjà le serveur), mais contraire à « ne jamais exposer de jeton ». Phase 1 : le déplacer sous `DataPath/odysee/`, fichier en droits 600.
4. Tous les comportements d'exécution du §5.
5. Le codec est inconnu (§3.7).
6. Les API Odysee ne sont pas documentées (lighthouse, RSS) ; la voie RSS dépend d'Odysee.
7. Navigation synchrone de Jellyfin : la latence Odysee (jusqu'à 15 s par requête, 2 en parallèle) bloque l'affichage.
