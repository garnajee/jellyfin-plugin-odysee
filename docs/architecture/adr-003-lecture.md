# ADR-003 — Lecture : modèle de source, relais, contrôle d'accès, codec, anti-transcodage, débit, garde financière

- Statut : **proposé** (phase 2, 2026-11-20). La question « redirection 302 ou relais serveur » est **tranchée**
  (§1), d'après le test de l'orchestrateur du 2026-11-20.
- Auteur : architecte Jellyfin
- Références : audit phase 0 (M1, M2, M3, F1, F2, F3, F7, F8, F10), `prototype-results.md` (lignes 3 à 9e),
  `jellyfin12-study.md` §5.

Conventions : `Fichier.cs Lx` = jellyfin v12.4 (`83d0d0e`). `web:` = `.work/web-playbackmanager.js` (jellyfin-web
v12.4 `0a580ce`, `src/components/playback/playbackmanager.js`). `atv:` = jellyfin-androidtv v0.20.0, cité d'après
`jellyfin12-study.md` §5.5 (dépôt non recloné dans cette phase).

## Contexte

### Faits établis

1. **L'URL de lecture Odysee est signée pour environ 10 min.** La voie RSS renvoie une 302 vers
   `player.odycdn.com/v6/streams/…?rss_exp=<+600 s>&rss_sig=…` : 206 à 434 s, 403 à 634 s
   (`api-inventory.md` §4.3). Toute requête Range émise après l'expiration échoue.
2. **Test Chromium de l'orchestrateur (2026-11-20, `.work/webtest/redirect-seek-test.js`)** : Chrome for Testing
   1254 via Playwright, serveur local isolé. `/stable` renvoie une 302 vers `/signed?t=`, qui expire en 20 s ;
   `<video src="/stable">`, lecture, attente de 30 s, saut à 280 s. Journal :
   - `STABLE bytes=0- -> 302`
   - `SIGNED age=0 -> 206`
   - au saut : `SIGNED age=30.3s range=bytes=28606464- -> 403`
   - `video.error.code = 2` (`MEDIA_ERR_NETWORK`)

   **Chromium ne rappelle pas l'URL stable ; il réutilise l'URL obtenue après la redirection.** Une 302 directe vers
   l'URL signée casse donc tout saut ou toute reprise au-delà d'environ 10 min sur Jellyfin Web, et sur tout client
   Chromium ou WebView qui lit `Path` en direct.
3. **Le relais natif `static=true` re-résout à chaque requête.** Avec une requête Range à l'octet 1,5 Go, à t=0 puis à
   t=690 s :
   - URL CDN brute : 206 puis **403** ;
   - relais `static=true` : 206 puis **206** ;
   - URL du plugin suivie avec redirection : 206 puis 206.

   (`prototype-results.md`, ligne 9.) Le relais appelle `state.MediaPath` avec le client `NamedClient.Default`
   (`VideosController.cs` L455-459, `FileStreamResponseHelpers.cs` L29-57). Ce client suit les redirections : son
   `SocketsHttpHandler` garde `AllowAutoRedirect` à sa valeur par défaut, vraie (`Jellyfin.Server/Startup.cs`
   L88-108). Il ne transmet à l'amont **que User-Agent et Range** (`FileStreamResponseHelpers.cs` L38-53).
4. **Le nouveau lecteur Android TV passe toujours par `/Videos/{id}/stream?static=true`**
   (atv: `JellyfinMediaStreamResolver.kt` L31-48). Le relais natif est donc **indispensable** quoi qu'on décide.
5. **Jellyfin Web lit `Path` en direct si `enableDirectPlay`.** `supportsDirectPlay()` (web: L610-631) exige
   `SupportsDirectPlay`, `Protocol === 'Http'` et `!RequiredHttpHeaders.length`. Dans le cas contraire, web
   (L2876-2903) bascule sur `Videos/{id}/stream.{container}?Static=true&ApiKey=…` dès que
   `SupportsDirectPlay || SupportsDirectStream`.
   - Note : `RequiredHttpHeaders` est un `Dictionary<string,string>` côté serveur (`MediaSourceInfo.cs` L109), donc
     un objet JSON. `.length` vaut `undefined` sur un objet : le test passe quel que soit son contenu. **Ce champ ne
     peut pas servir de levier** pour orienter le web.
6. **L'ancien lecteur Android TV** lit l'URL directe si `source.isRemote && source.path != null`, sinon il utilise
   `/Videos/{id}/stream?static=true` (atv: `PlaybackManager.kt` L36-50).
7. **`/Videos/{id}/stream` est anonyme en 12.4.**
   - Les actions `GetVideoStream`/`HeadVideoStream` (`VideosController.cs` L314-315, L552) n'ont pas d'`[Authorize]`.
   - `BaseJellyfinApiController` n'en a pas non plus.
   - Il n'existe aucune `FallbackPolicy` ni aucun `AuthorizeFilter` global (grep vide dans tout le dépôt v12.4).
   - L'utilisateur est seulement *facultatif* : `StreamingHelpers.cs` L84-87 lit `httpContext.User.GetUserId()` s'il
     existe. Ce `User` est renseigné par `UseAuthentication` (`Startup.cs` L232) quand la requête porte un jeton.

   Or l'Id d'un élément est un MD5 calculable sans secret serveur : nom du type + clé (`LibraryManager.cs` L797-816),
   clé = `claimId + "Odysee" + "16"` (`ChannelManager.cs` env. L933-962). **Toute personne qui atteint le serveur et
   connaît un claim d'un élément présent en base peut faire relayer la vidéo par le NAS**, ce qui consomme la bande
   passante et le budget de débit Odysee du foyer. Le plugin doit fermer ce trou pour ses propres éléments.
8. **Modèles de source** (`jellyfin12-study.md` §5.4 bis) :
   - **statique** : `ChannelItemInfo.MediaSources`, enregistré dans `channelmediasourceinfos.json`, réécrit seulement
     si `isNew` ou `forceUpdate` (`ChannelManager.cs` L1171-1182) ;
   - **dynamique** : `IRequiresMediaInfoCallback.GetChannelItemMediaInfo(externalId)`, sans utilisateur, mis en cache
     mémoire **5 min par `ExternalId`** et partagé (`ChannelManager.cs` L404-416) ;
   - **jamais les deux à la fois** : `NormalizeMediaSources` est appelé séparément pour chaque liste et donne à
     chacune une source portant l'Id de l'élément, d'où des Id en double.

   Le rappel dynamique n'est appelé que depuis `MediaSourceManager.GetPlaybackMediaSources` (L200). Ses appelants sont
   `PlaybackInfo` (`MediaInfoHelper.cs` L148), l'état de streaming (`StreamingHelpers.cs` L129),
   `MediaSourceManager.cs` L378, l'extraction de sous-titres (`SubtitleEncoder.cs` L128) et l'extraction de pièces
   jointes (`AttachmentExtractor.cs` L71). **Les listes d'éléments n'utilisent que les sources statiques**
   (`DtoService.cs` L410) : l'invariant « aucun appel de flux au listing » tient avec le modèle dynamique.
9. **Les drapeaux de transcodage sont recalculés par le serveur** (`MediaSourceManager.GetStaticMediaSources`
   L405-417, `MediaInfoHelper.SetDeviceSpecificData` L182-345). Le plugin ne peut pas interdire le transcodage au
   niveau de `MediaSourceInfo` : il le bloque sur les routes (filtre MVC, prouvé en conteneur, ligne 4).
10. **Codec inconnu dans les métadonnées Odysee.** lbry-sdk (`.work/lbry-file_analysis.py`, commit `e063dcb`)
    qualifie de « streamable » les vidéos h264, vp8, vp9, av1 ou theora (L144-157) et les audios aac, mp3, flac,
    vorbis ou opus (L190-200).
    - **Le faststart n'est pas garanti.** `verify_or_repair` retourne immédiatement si ni `validate` ni `repair`
      n'est demandé (L372-374). Le faststart n'est vérifié (L178-186) ou corrigé (`-movflags +faststart`, L423) que
      si l'éditeur a activé ces options.
    - La chaîne d'envoi web d'Odysee n'a pas été étudiée : **NON VÉRIFIÉ**.

### Exigences

- §7.1 : aucun transcodage ni remux, jamais, et une erreur explicite en cas d'échec.
- §7.3 : éviter de faire transiter la vidéo par le serveur **si une lecture directe sécurisée est possible**.
- Audit M1 à M3 et F7, F8, F10.
- Invariant financier : jamais de `get` ni d'URL RSS sans garde (`feasibility-report.md` §5).

## Décision

### 1. Voie de lecture : relais serveur par défaut (question 302 / relais fermée)

- **La voie par défaut et unique en V1 est le relais d'octets natif de Jellyfin** :
  `/Videos/{id}/stream[.mp4]?static=true`, appelé par le client avec son propre jeton Jellyfin.
  1. Le relais appelle l'URL stable du plugin, `http://<adresse loopback>/Odysee/Relay/{claimId}`.
  2. Cette URL renvoie une 302 vers l'URL signée fraîche.
  3. Le client HTTP du relais suit la 302 et renvoie les octets au client.
- C'est le cas « lecture directe sécurisée impossible » du §7.3 : la redirection directe échoue sur le Web dès
  10 min (fait 2). Le coût est la bande passante du NAS (un flux sortant par lecture), à documenter pour
  l'administrateur.
- **Ce n'est pas un transcodage** : il n'y a ni ffmpeg ni remux, seulement un relais d'octets (décision du
  2026-11-19, `docs/decisions.md`).
- **Redirection directe vers l'URL signée : reportée, non livrée en V1.** Elle économiserait la bande passante, mais :
  - elle casse les sauts tardifs sur le Web (fait 2) ;
  - elle réintroduit un jeton client dans `Path` (M3).

  Si l'humain la juge utile plus tard, elle ne pourra être qu'une option administrateur explicite, avec avertissement
  (arbitrage A3 du README). Le comportement d'ExoPlayer, qui rouvrirait peut-être l'URI d'origine, est
  **NON VÉRIFIÉ** et doit être testé par l'humain.

#### Orienter chaque client vers le relais

Le filtre de résultat `PlaybackInfoFilter` réécrit chaque source d'un élément Odysee **jugée lisible en direct par
le serveur** :

| Champ (réponse `PlaybackInfo` uniquement) | Valeur | Effet visé |
|---|---|---|
| `SupportsDirectPlay` | `false` | Web : `supportsDirectPlay()` renvoie faux (web: L614), donc `enableDirectPlay` est faux |
| `SupportsDirectStream` | `true` | Web : branche `Static: true` (web: L2884-2903), donc relais natif |
| `SupportsTranscoding`, `TranscodingUrl`, `TranscodingContainer` | `false`, `null`, `null` | Aucune URL de transcodage |
| `IsRemote` | `false` | Ancien lecteur ATV : bascule sur `stream?static=true` (fait 6) |
| `Path` | `null` | Aucun client ne peut lire une adresse loopback ; aucun secret exposé |
| `RequiredHttpHeaders` | vidé | Retire le marqueur de relais (§3) de la réponse |

- Le choix de lecture appartient au client ; le serveur ne peut que l'orienter. Le comportement de chaque client avec
  ces drapeaux est **NON VÉRIFIÉ** et constitue le test bloquant du lot L0.
- Ordre de validation : Web, Android (WebView de jellyfin-web : déduit, NON VÉRIFIÉ), Android TV (ancien et nouveau
  lecteur), puis lecteur natif Android (ExoPlayer) si présent.
- `SupportsDirectStream=true` pourrait amener un client à demander un remux (`stream` sans `static`) : le filtre de
  garde le refuse (§6), et le test doit le révéler.
- **Repli si un client prioritaire refuse ces drapeaux** : `Path` = URL du relais natif avec le jeton du demandeur.
  - Forme : `{adresse publique}/Videos/{id}/stream.mp4?static=true&mediaSourceId=…&ApiKey=<jeton de la requête>`.
  - Le jeton est lu par `IAuthorizationContext.GetAuthorizationInfo(HttpRequest)`
    (`MediaBrowser.Controller/Net/IAuthorizationContext.cs` L16-23).
  - Il n'est renvoyé qu'au client qui l'a envoyé ; c'est exactement ce que fait déjà jellyfin-web pour sa branche
    statique (web: L2887-2889).
  - Ce repli n'est **pas** choisi par défaut, car le plugin ne doit manipuler aucun jeton de session s'il peut
    l'éviter.

### 2. Modèle de source : dynamique (`IRequiresMediaInfoCallback`), sous condition du lot L0

- `ChannelItemInfo.MediaSources` reste **vide**, et `OdyseeChannel` implémente `IRequiresMediaInfoCallback`.
  - `item.Path` est nul. La source statique de repli est un `Placeholder`, retiré par `SortMediaSources`
    (`MediaSourceManager.cs` L617-642). La condition de sonde distante (L182-197) court-circuite sur `Placeholder` :
    aucun ffprobe, aucun Id en double.
  - Un élément de canal sans `Path` garde `LocationType.Remote` (`BaseItem.cs` L348-364) : il reste affiché comme
    lisible par les clients.
- `GetChannelItemMediaInfo(claimId)` renvoie **une seule source** :
  - `Id` vide (normalisé à l'Id de l'élément) ;
  - `Protocol=Http`, `Container=mp4`, `Path` = URL de relais loopback calculée **à l'exécution** (§4) ;
  - `RequiredHttpHeaders["User-Agent"]` = marqueur de relais (§3) ;
  - `MediaStreams` = **codecs réels** issus de la sonde (§5), sinon le repli décrit au §5 ;
  - `RunTimeTicks`, `Size`, `SupportsProbing=false`.
- **Règle de réservation : le rappel n'appelle le réseau que sous réservation.** Le rappel dynamique est appelé sans
  utilisateur, et par plus d'appelants que la seule lecture :
  - `PlaybackInfo` (`MediaInfoHelper.cs` L148) ;
  - l'état de streaming (`StreamingHelpers.cs` L129) ;
  - `GetMediaSource` (`MediaSourceManager.cs` L370-379), lui-même appelé par les rapports de session
    (`SessionManager.cs` L382) et par les sous-titres (`SubtitleController.cs` L355) ;
  - les extracteurs de sous-titres et de pièces jointes.

  De plus, certains clients appellent peut-être `PlaybackInfo` depuis une page de détail, sans lire (**NON VÉRIFIÉ**,
  lot L0.2). Le rappel ne déclenche donc la résolution RSS et la sonde (§5) **que si une réservation existe pour ce
  claim**. Une réservation est créée par le filtre d'action exécuté avant `PlaybackInfo` (utilisateur authentifié,
  budget décompté, §8) ou par `StreamGuardFilter` (§3a), et vit 30 s. Sans réservation, le rappel renvoie la source
  avec le codec déjà connu (`CodecStore`), sinon avec le repli h264/aac, **sans aucun appel réseau**. L'invariant « le
  listage et les analyses ne touchent jamais la voie RSS » est ainsi conservé, et le budget par utilisateur garde son
  sens.
- **Pour un claim refusé par la garde** (payant, réservé aux membres, location, non répertorié, programmé, non MP4) :
  liste **vide**. `MediaInfoHelper` pose alors `NoCompatibleStream` (L103-109), que le filtre remplace par
  `NotAllowed` (§7).
- Le cache de 5 min de Jellyfin est partagé entre utilisateurs. C'est acceptable, car la source ne contient **aucune
  donnée propre à un utilisateur ni aucun secret durable** :
  - le marqueur tourne à chaque démarrage ;
  - l'URL signée n'est jamais dans la source.
- **Gains** par rapport au modèle statique du prototype :
  1. les codecs réels sont connus **avant** le calcul de lecture directe, ce que le filtre de résultat ne permet pas
     (il s'exécute après `MediaInfoHelper`) ;
  2. plus rien de propre à la lecture n'est écrit sur disque (`channelmediasourceinfos.json`) ;
  3. l'adresse loopback suit la configuration réseau courante ;
  4. le contournement `MediaSourceRevision`/`DateModified` du prototype disparaît.
- **Repli si L0 échoue** (par exemple un client qui exige des sources statiques dans `Fields=MediaSources`) : modèle
  statique du prototype.
  - `Path` = URL de relais **sans jeton** ; le marqueur est remplacé par la seule vérification de permis (§3).
  - Codec supposé h264/aac.
  - La sonde se fait dans un filtre d'action **avant** `PlaybackInfo`. En cas de discordance, le filtre de résultat
    réévalue la compatibilité avec `StreamBuilder` (public dans `Jellyfin.Model`) et le profil reçu, puis pose
    `NoCompatibleStream`.

### 3. Contrôle d'accès : relais natif authentifié, permis court et point loopback verrouillé (M1, M2, M3, F10)

**a. Filtre d'action `StreamGuardFilter` sur `Videos/{id}/stream[.ext]` (GET et HEAD) pour un élément Odysee.**
Pour chaque requête, donc pour chaque requête Range et à chaque saut, dans l'ordre :

1. `static=true` est obligatoire ; sinon 403 (§6).
2. **Un utilisateur authentifié est obligatoire** : claim `Jellyfin-UserId` non vide. Une requête anonyme reçoit 401,
   ce qui ferme le trou du fait 7. Une clé API d'administration sans utilisateur reçoit aussi 401 (documenté).
3. **Revérification Jellyfin** par `IAuthorizationService.AuthorizeAsync(User, <DefaultPolicy>)`, en réutilisant
   la politique par défaut de l'hôte (`ApiServiceCollectionExtensions.cs` L63-68, `DefaultAuthorizationHandler.cs`
   L41-93) :
   - utilisateur existant et non désactivé ;
   - **accès distant** (`EnableRemoteAccess` hors réseau local) ;
   - **planning parental** (`IsParentalScheduleAllowed`).

   Ce code n'est pas recopié : il est appelé tel quel. Le fonctionnement de l'appel programmatique est déduit du
   code, **NON VÉRIFIÉ** (L0). En repli : réimplémenter ces trois tests avec `INetworkManager.IsInLocalNetwork` et
   `UserEntityExtensions.IsParentalScheduleAllowed` (`Jellyfin.Data/UserEntityExtensions.cs` L148).
4. **Visibilité de l'élément** : `item.IsVisibleStandalone(user)` (`BaseItem.cs` L2075-2083, qui inclut
   `Channel.IsChannelVisible` et le contrôle parental par `OfficialRating`, L1898 et suivantes).
5. **Budget de débit** par utilisateur et par claim (§8).
6. **Permis** : enregistrement en mémoire de `(claimId, expiration = maintenant + 60 s)`, renouvelé à chaque requête.

Ce filtre règle **M3 sans aucun jeton du plugin** : l'identité et les droits sont ceux de la session Jellyfin,
revérifiés à chaque requête. Si l'accès distant est retiré, si le planning parental se ferme ou si l'utilisateur est
désactivé, la requête suivante échoue. L'identité Odysee n'est **jamais** choisie par un paramètre d'URL. En V1, la
lecture est toujours anonyme côté Odysee (voie RSS).

**b. Point loopback `GET /Odysee/Relay/{claimId}`** (`[AllowAnonymous]`, car le relais natif n'envoie aucune
authentification). Il ne répond 302 que si **toutes** les conditions suivantes sont réunies ; sinon 404 sans
détail :

| Contrôle | Pourquoi |
|---|---|
| `claimId` = 40 caractères hexadécimaux minuscules | Validation d'entrée |
| **Connexion locale** : `RemoteIpAddress` de boucle locale (y compris `::ffff:127.0.0.1`) **ou** égale à `Connection.LocalIpAddress` (connexion du serveur à lui-même quand Kestrel n'écoute pas sur la boucle locale, F10) | Seul le serveur peut appeler |
| **`Host`** = l'adresse et le port calculés au §4 | Rejette une requête relayée par un proxy sous un autre nom |
| **Aucun en-tête de transfert** : `X-Forwarded-*`, `X-Original-*` (posés par `UseForwardedHeaders` quand `KnownProxies` est renseigné), `X-Real-IP`, `Forwarded`, `Via`, `X-Client-IP`, `True-Client-IP`, `CF-Connecting-IP` | Un proxy inverse sur le même hôte. Note : avec `KnownProxies` vide, Jellyfin ne traite aucun en-tête de transfert (`ApiServiceCollectionExtensions.cs` L171-175), donc l'IP vue est celle du proxy local |
| **Marqueur de relais** : `User-Agent` égal à une valeur aléatoire de 32 octets **tirée à chaque démarrage**, gardée en mémoire seulement. Elle est injectée par la source dynamique dans `RequiredHttpHeaders["User-Agent"]`, que le relais transmet (`EncodingHelper.cs` L7518/L7528, puis `FileStreamResponseHelpers.cs` L38-43) | Un proxy local ne connaît pas cette valeur. Elle n'est ni dans la base, ni dans la configuration, ni dans les réponses client (retirée au §1) |
| **Permis actif** pour ce claim (§3a) | Le point ne sert que pendant qu'un utilisateur autorisé lit ce claim |
| Budget par claim (§8) | Limite les abus |
| **Garde financière** réévaluée sur un claim de moins de 60 s avant toute résolution RSS (§9) ; l'URL signée en cache n'est servie que si un permis est actif (F2) | Invariant financier |

Conséquences :

- **M1 réglé** : plus aucun jeton permanent n'est stocké dans `Path`, ni même aucun `Path` en base (§2).
- **M2 réglé** : la route `/Odysee/Play` est **supprimée**, comme la route `/Odysee/Stream` à jeton client.
- **F7 sans objet** : aucun jeton n'est émis.
- Le secret HMAC disparaît de la configuration (F6).

### 4. Adresse du point loopback (F10)

Elle est calculée à l'exécution, à chaque construction de source :

1. Interfaces d'écoute : `INetworkManager.GetAllBindInterfaces(false)` (`MediaBrowser.Common/Net/INetworkManager.cs`
   L38). C'est exactement ce que Kestrel écoute (`Jellyfin.Server/Extensions/WebHostBuilderExtensions.cs` L43, L80-85).
2. Si la liste est vide ou contient « toutes les interfaces », on prend `127.0.0.1`, ou `[::1]` si IPv4 est
   désactivé.
3. Si elle contient une adresse de boucle locale, on prend celle-là.
4. Sinon, on prend la première adresse d'écoute. Le contrôle « connexion du serveur à lui-même » du §3b couvre ce cas.
5. On complète avec le port HTTP (`IServerApplicationHost.HttpPort`) et la `BaseUrl` de la configuration réseau.

- Le prototype mettait `127.0.0.1` en dur (`OdyseeChannel.MapClaims`). Ce n'est plus le cas.
- Cas non couvert : HTTP désactivé, HTTPS seul. Kestrel écoute toujours le port HTTP d'après L85 (déduit du code) ;
  à confirmer au lot L0.

### 5. Stratégie de codec : sonde MP4 limitée au premier visionnage, mise en cache

**Décision : lire l'en-tête MP4 (atome `moov`) par 1 à 3 requêtes Range bornées, sur l'URL signée déjà résolue,
au premier `PlaybackInfo` d'un claim. Le résultat est mis en cache.** Le parseur est écrit en C# dans le plugin :
ni ffprobe ni ffmpeg.

| Étape | Détail |
|---|---|
| Déclenchement | Dans `GetChannelItemMediaInfo`, si `CodecStore` n'a pas d'entrée pour `(claimId, sdHash)` **et** si une réservation liée à un utilisateur existe pour ce claim (§2, règle de réservation) |
| Budget | La résolution RSS est comptée dans le budget global (§8), puis réutilisée immédiatement par le relais : **aucun claim distinct en plus** (la limite Odysee porte sur les claims distincts par IP et par fenêtre de 120 s, `api-inventory.md` §4.2) |
| Lecture 1 | `Range: bytes=0-65535`. Analyse des boîtes de premier niveau (`ftyp`, `moov`, `mdat`, `free`…) |
| Lecture 2, si `mdat` précède `moov` (fichier non faststart) | Taille de `mdat` (32 ou 64 bits) donne le décalage de la boîte suivante ; `Range` de 64 Kio à ce décalage |
| Lecture 3, si `moov` dépasse | Suite de `moov`, **plafonnée à 4 Mio au total** ; analyse incrémentale jusqu'au `stsd` de chaque piste |
| Extraction | `hdlr` (`vide`/`soun`), entrée d'échantillon `stsd` : `avc1`/`avc3` → h264 (profil et niveau dans `avcC`), `hvc1`/`hev1` → hevc (profondeur), `vp09` → vp9, `av01` → av1, `mp4a` + `esds` (OTI 0x40/0x66-0x68 → aac, 0x69/0x6B → mp3), `Opus`, `fLaC`, `ac-3`, `ec-3` ; largeur, hauteur, nombre de canaux |
| Résultat | `MediaStreams` réels. Le serveur décide alors de la lecture directe avec le profil du client : en cas d'incompatibilité, pas de lecture directe, donc `NoCompatibleStream` (§7), avec une **cause précise** journalisée et visible par l'administrateur |
| Cache | `CodecStore` sous `CachePath/odysee/codecs/` (JSON de moins de 1 Kio par `sdHash`, compté dans les 500 Mo, ADR-005), sans expiration fonctionnelle (un `sdHash` est immuable), mais purgé par la politique LRU |
| Échec de la sonde (budget épuisé, 4 Mio dépassés, boîte inconnue, réseau) | Repli **h264/aac supposés**, marqués « non vérifiés » dans les statistiques ; nouvelle sonde au visionnage suivant. Option administrateur « refuser la lecture si le codec n'a pas pu être vérifié » (désactivée par défaut) |

- **Pourquoi pas « supposer H.264/AAC » seul** : un fichier HEVC, VP9 ou AV1 ferait échouer le lecteur avec une erreur
  générique, ou bien serait relayé pour rien (le §7.1 exige une erreur explicite). lbry-sdk accepte VP9 et AV1 en MP4
  (fait 10).
- **Pourquoi pas ffprobe** : il lancerait ffmpeg sur la source distante, ce qui est exactement ce que le filtre doit
  empêcher. Il peut aussi lire plusieurs Mo de façon non bornée.
- **Pourquoi c'est conforme** : au plus 4 Mio + 128 Kio sont lus une seule fois par fichier, loin d'un
  « téléchargement complet », et rien n'est stocké en dehors des métadonnées de codec.

### 6. Anti-transcodage : filtre par descripteur d'action (F8)

`StreamGuardFilter` identifie l'élément par les valeurs de route `itemId`, `routeItemId` ou `videoId`, puis, s'il
s'agit d'un élément Odysee, applique une **liste de refus par contrôleur et action** (`ControllerActionDescriptor`).
Cette liste est plus robuste que la correspondance de chemins du prototype :

| Contrôleur.action (v12.4) | Décision |
|---|---|
| `Videos.GetVideoStream`/`HeadVideoStream`/`GetVideoStreamByContainer`/`HeadVideoStreamByContainer` (L314, L552) | Autorisé **seulement** avec `static=true` et après les contrôles du §3a ; sinon 403 |
| `DynamicHls.*` (L164 `live.m3u8`, L404 `master.m3u8`, L745 `main.m3u8`, L1086 `hls1/...`, équivalents `Audio`), `HlsSegment.*` | 403 |
| `Audio.*` (L88, L252), `UniversalAudio.*` (L92) | 403 |
| `Subtitle.GetSubtitle`, `GetSubtitleWithTicks`, `GetSubtitlePlaylist` (L208, L294, L337), `SearchRemoteSubtitles`, `DownloadRemoteSubtitles`, `UploadSubtitle`, `DeleteSubtitle` (L91-L419) | 403 (extraction ffmpeg sur source distante) |
| `VideoAttachments.GetAttachment` (`Videos/{videoId}/{mediaSourceId}/Attachments/{index}`, L50) | 403 |
| `Trickplay.*` (L50, L79) | 403 |
| `Library.GetFile` (L109), `Library.GetDownload` (L669, déjà bloqué nativement par `Video.CanDownload` → `IsFileProtocol`) | 403 |
| **Règle générique** : toute autre action portant un attribut dont le nom de type est `ProducesVideoFileAttribute`, `ProducesAudioFileAttribute` ou `ProducesFileAttribute` (lu par réflexion, car `Jellyfin.Api` n'est pas sur NuGet) | 403 |

- Le refus de User-Agent `Lavf*` (audit F9) est retiré : il gênait des clients mpv/ffmpeg légitimes. Le point loopback
  exige de toute façon le marqueur et un permis.
- **Filet de sécurité observé** : un abonnement à `ISessionManager.PlaybackStart` (`ISessionManager.cs` L27) journalise
  en Warning et compte toute session Odysee dont `PlayMethod` vaut `Transcode`, ce qui ne devrait jamais arriver. Il
  ne tue aucun processus : le modèle TranscodeKiller laisse démarrer ffmpeg, ce qui viole « jamais »
  (`jellyfin12-study.md` §5.6 c).
- **Documentation administrateur** : politique utilisateur recommandée, sans transcodage ni remux
  (`UserPolicy.cs` L144). Préciser qu'elle s'applique aussi aux bibliothèques locales.

### 7. Erreurs explicites (§7.1, §7.4)

| Situation | Réponse `PlaybackInfo` | Message (jellyfin-web) |
|---|---|---|
| Profil client incompatible avec les codecs sondés | `ErrorCode = NoCompatibleStream`, aucune `TranscodingUrl` | clé `PlaybackErrorNoCompatibleStream` (web: L641-643) |
| Claim payant, réservé aux membres, en location, non répertorié ou programmé (garde) | `ErrorCode = NotAllowed` (`PlaybackErrorCode.cs` L11) | clé `PlaybackError.NotAllowed` (web: L642) : texte générique, contenu exact de la traduction **NON VÉRIFIÉ**. La raison précise figure dans le titre et la description de l'élément (ADR-002 §6) |
| Budget de débit épuisé | `ErrorCode = RateLimitExceeded` (L21) | clé `PlaybackError.RateLimitExceeded`, **NON VÉRIFIÉE** |
| Odysee indisponible ou en erreur | `NoCompatibleStream` + journal Warning + statistiques | générique |

- Affichage de ces codes par Android et Android TV : **NON VÉRIFIÉ** (lot L0, humain).
- Le client ne peut pas recevoir un message libre du plugin : la limitation est documentée.

### 8. Limitation de débit

| Niveau | Règle par défaut | Effet si dépassé |
|---|---|---|
| **Global, foyer** (même IP publique que tous les appareils) | Au plus **2 claims distincts nouvellement résolus par la voie RSS sur 120 s glissantes**, d'après `api-inventory.md` §4.2 (`download=true` → 429 au-delà de 2). Les re-résolutions d'un claim déjà actif sont gratuites. Réglage technique administrateur, car les valeurs de production ne sont pas vérifiées | `RateLimitExceeded` au `PlaybackInfo` ; 429 sur le point loopback |
| Par utilisateur | 1 nouveau claim par 30 s et 30 `PlaybackInfo` Odysee par minute | `RateLimitExceeded` |
| Par claim | 120 requêtes par minute sur le point loopback (les sauts produisent des rafales de Range) | 429 |
| 429 reçu d'Odysee | Respect de `Retry-After` (ou 120 s), budget global gelé, Warning, statistiques | `RateLimitExceeded` |

- **Réservation au `PlaybackInfo`** : un filtre d'action exécuté avant `PlaybackInfo` réserve un créneau si le claim
  n'est pas déjà « chaud » (URL signée en cache ou permis actif). L'utilisateur reçoit ainsi une erreur claire avant
  de lancer le lecteur.
- Les autres appareils du foyer (navigateur sur odysee.com) consomment le même budget à l'insu du plugin : un 429 réel
  reste possible. Il est géré comme ci-dessus.
- L'URL signée est mise en cache `min(5 min, rss_exp − 90 s)`, comme dans le prototype, et **partagée entre
  utilisateurs** pour un même claim (elle n'est pas liée à un utilisateur, `api-inventory.md` §4.3).

### 9. Garde financière durcie (F1, F3)

`ClaimAccessGuard` (refus par défaut en cas de doute) ajoute aux règles du prototype :

- **F1 montant** : `fee` présent impose un montant lisible et **exactement égal à 0** (`decimal`). Un montant négatif,
  illisible ou un objet sans montant est refusé (le prototype acceptait `amount <= 0`).
- **F1 date** : `release_time` présent mais illisible est refusé (`Scheduled`/`Invalid`) ; date future refusée.
- **F1 tags** : normalisation Unicode **NFKC**, suppression des caractères de format (catégorie `Cf`, dont les espaces
  de largeur nulle), suppression des espaces de début et de fin, minuscules invariantes, puis comparaison :
  - tags et préfixes `c:members*`, `c:purchase*`, `c:rental*`, `c:unlisted*` ;
  - `c:scheduled*` avec une date future ;
  - tags matures (ADR-002 §5).
- **F3 nom** : nom de claim refusé s'il vaut `.` ou `..`, s'il est vide, s'il contient `/`, `\`, `%`, `?`, `#` ou un
  caractère de contrôle. Il est encodé comme segment de chemin dans l'URL RSS.
- `sd_hash` : exactement 96 caractères hexadécimaux. `claim_id` : 40 caractères hexadécimaux minuscules.
- La garde est la **seule** fabrique de `VerifiedFreeClaim` (ADR-001 §2). Elle est appelée :
  1. au mapping (défense en profondeur) ;
  2. dans `GetChannelItemMediaInfo` ;
  3. au point loopback, avant toute résolution RSS, sur un claim de moins de 60 s.

## Alternatives écartées

| Alternative | Raison du rejet |
|---|---|
| 302 directe vers l'URL signée (`Path` client = point du plugin) | Saut ou reprise au-delà de 10 min cassés sur Chromium (test du 2026-11-20) ; exige un jeton client dans `Path` (M3) |
| Relais d'octets écrit par le plugin (`/Odysee/Stream` qui recopie les octets) | Le relais natif fait déjà la même chose avec l'authentification Jellyfin. Un relais du plugin devrait lui-même gérer Range, la contre-pression et les annulations, et le Web ne lui enverrait aucune authentification (web: L2876-2878) |
| `RequiredHttpHeaders` non vide pour forcer le relais Web | Inopérant : `.length` d'un objet JSON vaut `undefined` (fait 5) |
| Jeton relais HMAC permanent dans `Path` (prototype) | M1 : permanent, visible de tout utilisateur par `Fields=MediaSources` |
| Jeton client `u/e/s` de 8 h (prototype) | M3 : porteur, sans revérification de l'accès distant ni du planning parental |
| Source statique + source dynamique | Id de source en double (fait 8) |
| `IMediaSourceProvider` (sources dynamiques pour tout élément) | Combiné aux sources statiques : même problème de doublons ; aucun avantage sur le rappel de canal |
| Supposer H.264/AAC sans sonde | Erreurs génériques sur HEVC, VP9 ou AV1 (contraire au §7.1) |
| Sonde ffprobe | Lance ffmpeg sur la source distante ; lecture non bornée |
| Tuer le transcodage après démarrage (TranscodeKiller) | ffmpeg démarre quand même : viole « jamais » |
| HLS Odysee (variantes de qualité) | HLS non éligible à la lecture directe en 12.x (`StreamBuilder.cs` L29, L722-729) : exigerait un remux |

## Conséquences

- **Bande passante du NAS** : chaque lecture Odysee passe par le serveur (débit égal à celui de la vidéo, souvent
  2 à 8 Mb/s). Elle doit figurer dans la documentation d'installation et dans les statistiques (nombre de relais
  actifs).
- **Qualité** : seul l'original MP4 est proposé, sans choix de qualité (§7.2 : « non livrable », `feasibility-report.md`
  §5). Le §7.2 « meilleure qualité si l'original n'est pas accessible » est sans objet : si le MP4 n'est pas
  accessible, c'est une erreur.
- **Reprise** : inchangée, gérée par Jellyfin (prototype, lignes 9b-9d). Le relais re-résout à chaque requête, donc
  la reprise fonctionne après expiration de l'URL signée.
- Le plugin n'a plus aucun secret persistant pour la lecture.
- Le contrôle d'accès est plus strict que pour les éléments locaux de Jellyfin (relais anonyme permis par l'hôte) :
  les éléments Odysee exigent une session.
- **Risque principal** : les drapeaux de la réponse `PlaybackInfo` dépendent du comportement des clients
  (NON VÉRIFIÉ). Le repli « `Path` avec `ApiKey` » est prêt.

## Vérification

| # | Contrôle | Type | Responsable |
|---|---|---|---|
| V1 | Web (Chromium et Firefox) : avec les drapeaux du §1, la requête vidéo part vers `/Videos/{id}/stream.mp4?Static=true…` ; saut au-delà de 11 min : 206 | Navigateur sans interface (local) puis humain | orchestrateur, humain |
| V2 | Android TV, ancien et nouveau lecteur, et Android : lecture, saut au-delà de 11 min, affichage de `NotAllowed`/`NoCompatibleStream`/`RateLimitExceeded` | Humain sur appareils réels | humain |
| V3 | Modèle dynamique : pas de doublon de source, pas de ffprobe, `LocationType=Remote`, bouton Lecture affiché | Conteneur | orchestrateur |
| V4 | `/Videos/{id}/stream?static=true` anonyme pour un élément Odysee : 401 ; utilisateur sans accès distant hors réseau local : 403 ; hors planning parental : 403 | Conteneur + unitaire | expert sécurité |
| V5 | Point loopback : refus sans marqueur, sans permis, avec `X-Forwarded-For`/`X-Original-For`/`Via`, avec un `Host` étranger, depuis une IP non locale | Unitaire + conteneur | expert sécurité |
| V6 | Routes du §6 : 403 pour un élément Odysee, inchangées pour un élément local, aucun processus ffmpeg | Conteneur (script) | expert tests |
| V7 | Sonde MP4 : fixtures (faststart, non faststart, `moov` > 64 Kio, HEVC, VP9, AV1, Opus) ; plafond de 4 Mio respecté ; nombre de requêtes ≤ 3 | Unitaire (fichiers d'en-tête tronqués) | expert lecture vidéo |
| V8 | Budget : 3ᵉ claim distinct en moins de 120 s → `RateLimitExceeded` sans appel RSS ; 429 Odysee → gel | Unitaire (`FakeTimeProvider`) | backend |
| V9 | Garde : montant négatif, `release_time` illisible, tag avec U+200B, nom `..` → refus ; mutation test (désactiver le contrôle de prix → tests rouges) | Unitaire | expert sécurité |
| V10 | NAS DS923+ derrière le proxy inverse DSM : en-têtes réellement ajoutés, refus du point loopback depuis l'extérieur | Humain sur le NAS | humain |
| V11 | Appel programmatique de `IAuthorizationService` avec la politique par défaut | Conteneur (L0) | orchestrateur |
