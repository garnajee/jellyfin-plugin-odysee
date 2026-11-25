# ADR-003 — Lecture : modèle de source, relais, contrôle d'accès, codec, anti-transcodage, débit, garde financière

Amendé le 2026-11-20 (revue sécurité)

Amendé le 2026-11-22 (résultats L0)

Amendé le 2026-11-23 (résultats L7)

- Statut : **proposé** (phase 2, 2026-11-20), amendé par la revue sécurité de phase 2 (RS-H1, RS-M1, RS-M2, RS-M3,
  RS-M5, RS-M9, RS-F1, RS-F4, RS-F5, RS-F6). Les constats de cette revue portent le préfixe `RS-` ; M1 à M3, F1 à F11
  sans préfixe désignent l'audit de phase 0. La question « redirection 302 ou relais serveur » est **tranchée**
  (§1), d'après le test de l'orchestrateur du 2026-11-20. Amendé ensuite par les résultats du lot L0
  (`docs/phase3/l0-results.md`, L0.1 à L0.4 et L0.10, essais Web du 2026-11-20 et du 2026-11-22). Les vérifications
  L0 portent sur un **prototype jetable** (branche `exp/phase3-l0-risk-prototypes`) : elles valident les mécanismes de
  l'hôte, et doivent être rejouées sur le code du lot L7. Amendé enfin par les résultats du lot L7
  (`docs/playback/README.md`, essais en conteneur du 2026-11-23 sur Jellyfin 12.4, image `12.4ubu2604-ls60`) : voir
  « Amendement L7 » ci-dessous. Les marqueurs « VÉRIFIÉ (L7, 2026-11-23) » portent sur le code du lot L7, et non plus
  sur le prototype.
- Auteur : architecte Jellyfin
- Références : audit phase 0 (M1, M2, M3, F1, F2, F3, F7, F8, F10), `prototype-results.md` (lignes 3 à 9e),
  `jellyfin12-study.md` §5.

Conventions : `Fichier.cs Lx` = jellyfin v12.4 (`83d0d0e`). `web:` = `.work/web-playbackmanager.js` (jellyfin-web
v12.4 `0a580ce`, `src/components/playback/playbackmanager.js`). `atv:` = jellyfin-androidtv v0.20.0, cité d'après
`jellyfin12-study.md` §5.5 (dépôt non recloné dans cette phase).

### Amendement v0.2.0 étape A (2026-11-24) : identité d'un élément Odysee

- Un élément est un élément Odysee si son `ChannelId` est l'un des 32 canaux privés du plugin (ADR-002 §9),
  et non plus l'Id du seul canal « Odysee » (`OdyseeItemLookup.IsOdyseeChannel`, utilisé par `PlaybackGate`,
  `StreamGuardFilter`, `PlaybackInfoFilter`, `DynamicSourceFactory`, `OdyseeImageProvider`, recherche). Le canal partagé
  de v0.1.0 n'en fait plus partie (migré, ADR-002 §9).
- Authenticité : `ExternalId` = HMAC de la **portée** de l'emplacement (emplacement + génération d'affectation) et du
  `claim_id` (`IItemIdentityVerifier.IsAuthentic(externalId, claimId, scope)`). Un élément d'une génération antérieure
  n'est pas authentique : réponse « Id inconnu ».
- Propriétaire : `StreamGuardFilter` traite l'élément du canal privé d'un autre utilisateur comme un Id inconnu
  (raison de journal `not-owner`), en plus du filtre global `PrivateChannelAccessFilter` (ADR-002 §9, couche 4), qui
  s'exécute avant lui (ordre -1000). Le rappel `GetChannelItemMediaInfo` (sans utilisateur) retrouve l'élément par son
  `ExternalId`, unique par emplacement.
- VÉRIFIÉ en conteneur (2026-11-24) : lecture statique et saut (`Range` → 206) par le propriétaire ; bob contre les Id
  d'alice : réponses identiques à un Id inconnu (`/Videos/{id}/stream`, `/Items/{id}/PlaybackInfo`).

### Amendement L7 (2026-11-23) : synthèse

- **§3a, étape 1** : la réponse « Id inconnu » est obtenue en exécutant l'action de l'hôte avec un Id aléatoire
  (`StreamGuardFilter.ReplaceItemId`, `Playback/StreamGuardFilter.cs` L275-277), et non plus en levant
  `ResourceNotFoundException`. Parité vérifiée sur 16 routes ; seul `X-Response-Time-ms` diffère (oracle de temps
  résiduel, risque accepté).
- **§5** : un `moov` de plus de 4 Mio n'est plus un échec de sonde. Les 4 premiers Mio sont analysés ; si la piste
  audio n'est pas atteinte, le résultat porte `AudioAssumed` (AAC supposé).
- **§8** : définition du « claim engagé » ; l'empreinte des statistiques utilise une clé tirée à chaque démarrage.
- **Non implémentés, reportés** : filet `PlaybackStart` (§6) ; option « refuser si le codec n'a pas pu être vérifié »
  (§5, lot L8) ; `OdyseeIdentityResolver` (§3a, §8, ADR-004 §5, lot L9). Pour l'instant, l'identité est lue
  directement dans le claim `Jellyfin-UserId` du principal, avec la même règle (Guid non vide, jamais le `userId` de
  la requête).
- **Bug de l'hôte relevé** (essais de l'orchestrateur, lot L7, non consigné dans `docs/playback/README.md`) :
  `POST PlaybackInfo` appelé par clé API avec un profil de client → 500, attribué par l'orchestrateur à
  `GetUserById(Guid.Empty)` côté hôte (ligne non vérifiée dans `MediaInfoController.cs`). Le corps de la réponse est
  générique : aucune fuite d'information. Le plugin ne le corrige pas (code de l'hôte) ; il n'y a de toute façon ni
  réservation ni appel réseau pour une clé API (§8, RS-M5).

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
   - Amendement RS-M3 : l'`ExternalId` devient un HMAC du claim sous une clé du plugin (ADR-002 §1), si bien que l'Id
     n'est plus calculable ; `StreamGuardFilter` (§3a) reste la protection principale, et tout refus anonyme est
     indiscernable d'un Id inconnu (ADR-002 §1 c).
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
   VÉRIFIÉ (L0.1, 2026-11-22) : 2 dossiers et 40 éléments listés avec `Fields=MediaSources,Path`, aucun appel du
   rappel, seules requêtes Odysee `claim_search`.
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
11. **Chrome for Testing 1254 décode le H.264.** VÉRIFIÉ (L0.2, 2026-11-22) :
    `canPlayType('video/mp4; codecs="avc1.42E01E, mp4a.40.2"') = "probably"`, `MediaSource.isTypeSupported(avc1)`
    vrai, et la vidéo a réellement avancé (19 s, puis 3 019 s après un saut). Le fait admis pendant la préparation de
    L0, selon lequel ce Chromium de test ne décoderait pas le H.264 (d'où une falsification de `canPlayType` prévue
    pour les essais), est **faux** : les essais Web automatisés n'ont besoin d'aucune falsification. Aucun ADR ne
    reprenait cette affirmation ; elle est corrigée ici pour les scénarios des lots L7 et suivants.
12. **Constats L0 sur la lecture Web** (Jellyfin Web 12.4, Chromium et Firefox, VÉRIFIÉ, L0.2, 2026-11-20 et
    2026-11-22) :
    - la page de détail **n'appelle pas** `PlaybackInfo` (0 requête en 3 essais) : réponse à Q11 pour le Web ;
    - le Web n'a émis aucune requête HLS (`master.m3u8`), de sous-titres ni de trickplay pour un élément Odysee ;
    - la session est déclarée `DirectStream` (web : `playMethod = SupportsDirectPlay ? 'DirectPlay' : 'DirectStream'`).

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

Le filtre de résultat `PlaybackInfoFilter` s'applique à **toute** réponse `PlaybackInfo` (GET `Items/{itemId}/PlaybackInfo`
et POST, `MediaInfoController.cs` L72 et suivantes), **y compris les réponses d'erreur**, et à **toute** source d'un
élément Odysee qu'elle contient, quel que soit le jugement de lecture directe (RS-M2).

- **Pourquoi toutes les sources** : la version initiale ne nettoyait que les sources jugées lisibles en direct. Or un
  profil incompatible ou un retour anticipé (`if (info.ErrorCode is not null) return info;`, `MediaInfoController.cs`
  L184-187) renvoie des sources non retouchées : l'adresse loopback (`Path`) et le marqueur
  (`RequiredHttpHeaders`) fuiraient vers le client.
- **Effacés sur toute source Odysee de toute réponse** : `Path`, `RequiredHttpHeaders`, `TranscodingUrl` (et
  `TranscodingContainer`, `TranscodingSubProtocol`). Ensuite seulement, les drapeaux d'orientation du tableau
  ci-dessous sont posés sur les sources jugées lisibles.
- **Ne jamais modifier une instance partagée** : le rappel dynamique est mis en cache 5 min par `ExternalId` et
  partagé entre utilisateurs (`ChannelManager.cs` L404-416), et `MediaSourceManager` modifie ces instances sur place
  (`MediaSourceManager.cs` L203-224). La réponse normale porte des copies (`MediaInfoHelper.cs` L111-113), mais le filtre
  ne s'y fie pas : il **remplace chaque source Odysee de la réponse par sa propre copie** (sérialisation puis
  désérialisation, comme l'hôte) **avant** toute écriture. Effacer `Path` sur une instance du cache casserait le relais
  pour tous ; y poser un `ApiKey` le ferait fuir entre utilisateurs. VÉRIFIÉ (L0.1, 2026-11-22) : après une réponse
  réécrite (`Path=null`, en-têtes vidés), la requête de flux suivante a reçu la source du cache intacte (marqueur
  présent) ; l'hôte clone bien les sources (`MediaInfoHelper.cs` L114).
- **Éligibilité décidée d'après le serveur, avant réécriture (L0.2).** Le filtre lit la valeur `SupportsDirectPlay`
  **calculée par le serveur** (codecs de la source comparés au profil du client, `MediaInfoHelper.SetDeviceSpecificData`)
  **avant** de la réécrire. Une source est « jugée lisible » si et seulement si cette valeur est vraie ; sinon la
  réponse porte `NoCompatibleStream` (§7), sans `TranscodingUrl`. Lire le drapeau après l'avoir mis à `false`
  transformerait toutes les réponses en `NoCompatibleStream`. VÉRIFIÉ (L0.1, 2026-11-22) sur prototype : profil h264
  → `SupportsDirectPlay=false`, `SupportsDirectStream=true`, `SupportsTranscoding=false`, aucune erreur ; profil sans
  h264 → `NoCompatibleStream`, une source, `TranscodingUrl` construite par le serveur puis effacée par le filtre.
- **Détection d'un élément Odysee (RS-F6)** : par l'argument d'action lié `itemId` de type `Guid`
  (`ActionExecutingContext.ActionArguments`), puis `ILibraryManager.GetItemById` et `item.ChannelId` égal à l'Id du
  canal Odysee. Pas de comparaison de chaînes de route, pas de test sur le nom.

| Champ (réponse `PlaybackInfo` uniquement, sur la copie) | Valeur | Effet visé |
|---|---|---|
| `SupportsDirectPlay` | `false` | Web : `supportsDirectPlay()` renvoie faux (web: L614), donc `enableDirectPlay` est faux |
| `SupportsDirectStream` | `true` | Web : branche `Static: true` (web: L2884-2903), donc relais natif |
| `SupportsTranscoding`, `TranscodingUrl`, `TranscodingContainer` | `false`, `null`, `null` | Aucune URL de transcodage |
| `IsRemote` | `false` | Ancien lecteur ATV : bascule sur `stream?static=true` (fait 6). Déjà faux dans la source dynamique elle-même (§2) |
| `Path` | `null` | Aucun client ne peut lire une adresse loopback ; aucun secret exposé |
| `RequiredHttpHeaders` | vidé | Retire le marqueur de relais (§3) de la réponse |

- Le choix de lecture appartient au client ; le serveur ne peut que l'orienter.
  - **Web : VÉRIFIÉ (L0.2, 2026-11-22)**, Chromium (Chrome for Testing 1254) et Firefox (Playwright
    `firefox-1490`), interface réelle de Jellyfin Web 12.4 : `POST PlaybackInfo`, puis
    `GET /Videos/{id}/stream.mp4?Static=true&mediaSourceId=…&ApiKey=…` avec `Range: bytes=0-` → 206 ; pause de
    690 s puis saut à 3 000 s → nouvelle requête Range → 206, nouvelle résolution RSS côté serveur, lecture reprise.
    Firefox : même séquence, reprise à la position Jellyfin.
  - **Android, Android TV (ancien et nouveau lecteur), ExoPlayer : NON VÉRIFIÉS**, en attente de l'humain (liste de
    vérifications de `l0-results.md`).
- Ordre de validation : Web (fait), Android (WebView de jellyfin-web : déduit, NON VÉRIFIÉ), Android TV (ancien et
  nouveau lecteur), puis lecteur natif Android (ExoPlayer) si présent.
- `SupportsDirectStream=true` pourrait amener un client à demander un remux (`stream` sans `static`) : le filtre de
  garde le refuse (§6). Web : aucune tentative observée (L0.2) ; sur prototype, `stream.mp4` sans `static` → 403 et
  `master.m3u8` → 403. Android et Android TV : à observer (lignes `blocked-route` de la liste humaine).
- **Tableau de bord : « DirectStream ».** Le Web déclare la session en `DirectStream` (fait 12), si bien que le
  tableau de bord de Jellyfin affiche « DirectStream » pour toute lecture Odysee. Il s'agit pourtant d'un relais
  d'octets, **sans remux ni transcodage**. À documenter pour l'administrateur ; le filet de surveillance du §6 ne
  compte que `Transcode`, jamais `DirectStream`.
- **Repli si un client prioritaire refuse ces drapeaux** : `Path` = URL du relais natif avec le jeton du demandeur,
  posé **uniquement sur la copie de la réponse**, jamais sur la source dynamique mise en cache (RS-M2).
  - Forme : `{adresse publique}/Videos/{id}/stream.mp4?static=true&mediaSourceId=…&ApiKey=<jeton de la requête>`.
  - Le jeton est lu par `IAuthorizationContext.GetAuthorizationInfo(HttpRequest)`
    (`MediaBrowser.Controller/Net/IAuthorizationContext.cs` L16-23).
  - Il n'est renvoyé qu'au client qui l'a envoyé ; c'est exactement ce que fait déjà jellyfin-web pour sa branche
    statique (web: L2887-2889).
  - Ce repli n'est **pas** choisi par défaut, car le plugin ne doit manipuler aucun jeton de session s'il peut
    l'éviter. Il est inutile sur le Web (L0.2). Il a été préparé dans le prototype (mode `PathApiKey`) et ne sera
    activé que si Android ou Android TV refuse les drapeaux (essai H8 de la liste humaine).

### 2. Modèle de source : dynamique (`IRequiresMediaInfoCallback`), retenu (VÉRIFIÉ, L0.1)

VÉRIFIÉ (L0.1, 2026-11-22) sur prototype : une seule source, sans doublon d'Id ; aucun ffprobe (fournisseurs
`TrickplayProvider`, `ProbeProvider` et fournisseur d'images exécutés pour 20 éléments neufs, sans fichier
`FFmpeg.*.log` ni processus `ffprobe`) ; `LocationType=Remote`, `Path=null` ; bouton Lecture affiché sur le Web
(Chromium et Firefox) ; listage sans appel du rappel.

- `ChannelItemInfo.MediaSources` reste **vide**, et `OdyseeChannel` implémente `IRequiresMediaInfoCallback`.
  - `item.Path` est nul. La source statique de repli est un `Placeholder`, retiré par `SortMediaSources`
    (`MediaSourceManager.cs` L617-642). La condition de sonde distante (L182-197) court-circuite sur `Placeholder` :
    aucun ffprobe, aucun Id en double.
  - Un élément de canal sans `Path` garde `LocationType.Remote` (`BaseItem.cs` L348-364) : il reste affiché comme
    lisible par les clients.
  - **`Fields=MediaSources` renvoie ce `Placeholder`.** VÉRIFIÉ (L0.1) : une seule source
    `{"Type":"Placeholder","Protocol":"File","Path":null}` (drapeaux normalisés par le serveur). Un client qui lirait
    les sources hors de `PlaybackInfo` ne peut rien en faire. Le Web ne le fait pas ; Android et Android TV :
    **NON VÉRIFIÉS** (humain).
- `OdyseeChannel` n'implémente **jamais** `ISupportsMediaProbe` (ADR-002 §6 bis, RS-F1).
- `GetChannelItemMediaInfo(externalId)` retrouve le claim par l'élément et `ProviderIds["Odysee"]`, avec vérification
  HMAC (ADR-002 §1 b, RS-M3), puis renvoie **une seule source** :
  - `Id` vide (normalisé à l'Id de l'élément) ;
  - `Protocol=Http`, `Container=mp4`, `Path` = URL de relais loopback calculée **à l'exécution** (§4) ;
  - **`IsRemote=false` dans la source elle-même**, et pas seulement dans la réponse (L0.1) : l'adresse loopback n'est
    pas une source Internet, et `MediaInfoHelper.cs` L307 (v12.4) annule la lecture directe d'une source `IsRemote`
    pour un utilisateur ayant `ForceRemoteSourceTranscoding` (déduit du code, non testé) ;
  - `RequiredHttpHeaders["User-Agent"]` = marqueur de relais propre au claim (§3b, RS-F4) ;
  - `MediaStreams` = **codecs réels** issus de la sonde (§5), sinon le repli décrit au §5 ;
  - `RunTimeTicks`, `Size`, `SupportsProbing=false`.
- **Règle de réservation : le rappel n'appelle le réseau que sous réservation.** Le rappel dynamique est appelé sans
  utilisateur, et par plus d'appelants que la seule lecture :
  - `PlaybackInfo` (`MediaInfoHelper.cs` L148) ;
  - l'état de streaming (`StreamingHelpers.cs` L129) ;
  - `GetMediaSource` (`MediaSourceManager.cs` L370-379), lui-même appelé par les rapports de session
    (`SessionManager.cs` L382) et par les sous-titres (`SubtitleController.cs` L355) ;
  - les extracteurs de sous-titres et de pièces jointes.

  **Le rappel est aussi appelé par la route de flux** quand le cache de 5 min a expiré. VÉRIFIÉ (L0.1, 2026-11-22) :
  `GET /Videos/{id}/stream.mp4` de Jellyfin Web 12 min après le premier appel a déclenché un second rappel, et la
  ligne de `StreamGuardFilter` **précède** ce rappel dans le journal. La règle « `StreamGuardFilter` crée la
  réservation » s'applique donc dans l'ordre voulu.

  Certains clients pourraient appeler `PlaybackInfo` depuis une page de détail, sans lire. **Web : non**, VÉRIFIÉ
  (L0.2, 0 requête en 3 essais). **Android et Android TV : NON VÉRIFIÉS** (Q11, humain). Le rappel ne déclenche donc
  la résolution RSS et la sonde (§5) **que si une réservation existe pour ce claim**. Une réservation est créée par le
  filtre d'action exécuté avant `PlaybackInfo` (utilisateur identifié par le principal, `OdyseeIdentityResolver` reporté au lot L9, budget décompté,
  §8) ou par `StreamGuardFilter` (§3a), et vit 30 s. Elle est **rendue** au budget si aucune requête de flux n'arrive
  dans ces 30 s, sauf si la résolution RSS a déjà eu lieu (§8, RS-H1). **Conditionnel (Android, Android TV, en
  attente de l'humain)** : si un de ces clients appelle `PlaybackInfo` sans lire, la réservation et la sonde sont
  déplacées à la **première requête de flux** (`StreamGuardFilter`) ; `PlaybackInfo` ne fait alors plus aucun appel
  réseau et utilise le codec connu ou le repli. Sans réservation, le rappel renvoie la source
  avec le codec déjà connu (`CodecStore`), sinon avec le repli h264/aac, **sans aucun appel réseau**. L'invariant « le
  listage et les analyses ne touchent jamais la voie RSS » est ainsi conservé, et le budget par utilisateur garde son
  sens.
- **Pour un claim refusé par la garde** (payant, réservé aux membres, location, non répertorié, programmé, non MP4) :
  liste **vide**. `MediaInfoHelper` pose alors `NoCompatibleStream` (L103-109), que le filtre remplace par
  `NotAllowed` (§7).
- Le cache de 5 min de Jellyfin est partagé entre utilisateurs. C'est acceptable, car la source ne contient **aucune
  donnée propre à un utilisateur ni aucun secret durable** :
  - le marqueur est propre au claim, change toutes les heures et dépend d'une clé tirée à chaque démarrage (§3b) ;
  - le marqueur seul n'ouvre pas le point loopback : un ticket à usage unique est exigé (§3b, RS-M1) ;
  - l'URL signée n'est jamais dans la source ;
  - le filtre de réponse ne modifie jamais ces instances (§1, RS-M2).
- **Gains** par rapport au modèle statique du prototype :
  1. les codecs réels sont connus **avant** le calcul de lecture directe, ce que le filtre de résultat ne permet pas
     (il s'exécute après `MediaInfoHelper`) ;
  2. plus rien de propre à la lecture n'est écrit sur disque (`channelmediasourceinfos.json`) ;
  3. l'adresse loopback suit la configuration réseau courante ;
  4. le contournement `MediaSourceRevision`/`DateModified` du prototype disparaît.
- **Passage du modèle statique au modèle dynamique** : les sources statiques déjà enregistrées
  (`channelmediasourceinfos.json`) doivent être **effacées**, car elles ne sont réécrites que si `isNew` ou
  `forceUpdate` (`ChannelManager.cs` L1171-1182). Déduit du code ; l'état mixte n'a pas été testé (base remise à zéro
  avant L0.1). Dans l'environnement de test : remise à zéro (`FORCE=1 scripts/test-env.sh reset`, voir
  `docker/test/README.md`). Aucune installation hors test n'existe ; si une migration réelle devenait nécessaire, son
  mécanisme serait à définir (**NON VÉRIFIÉ**).
- **Repli si Android ou Android TV échoue** (par exemple un client qui exige des sources statiques dans
  `Fields=MediaSources`) : modèle statique du prototype.
  - `Path` = URL de relais **sans jeton** ; le marqueur (qui ne peut plus tourner, la source étant stockée) est remplacé par la seule consommation d'un
    ticket (§3a).
  - Codec supposé h264/aac.
  - La sonde se fait dans un filtre d'action **avant** `PlaybackInfo`. En cas de discordance, le filtre de résultat
    réévalue la compatibilité avec `StreamBuilder` (public dans `Jellyfin.Model`) et le profil reçu, puis pose
    `NoCompatibleStream`.

### 3. Contrôle d'accès : relais natif authentifié, ticket à usage unique et point loopback verrouillé (M1, M2, M3, F10 ; RS-M1, RS-M3, RS-M9, RS-F4, RS-F5, RS-F6)

**a. Filtre d'action `StreamGuardFilter` sur `Videos/{id}/stream[.ext]` (GET et HEAD) et sur les actions de la liste
de refus (§6).** Pour chaque requête, donc pour chaque requête Range et à chaque saut, dans l'ordre :

0. **Élément Odysee ?** Par l'argument d'action lié de type `Guid` (`itemId`, `routeItemId` ou `videoId` dans
   `ActionArguments`), puis `item.ChannelId` égal à l'Id du canal Odysee (RS-F6). Sinon, le filtre n'intervient pas.
1. **Requête anonyme** (aucun claim `Jellyfin-UserId`) ou **clé API sans utilisateur** : le critère est un
   **Guid utilisateur non vide**, et non un claim « non vide » : une clé API porte `Jellyfin-UserId =
   00000000000000000000000000000000` (VÉRIFIÉ, L0.3, 2026-11-22 : `isApiKey="True"` avec ce Guid). **Amendé L7** :
   le plugin remplace l'Id de l'élément par un Id aléatoire dans les arguments liés de l'action
   (`StreamGuardFilter.ReplaceItemId`, `Playback/StreamGuardFilter.cs` L275-277), puis laisse l'action de l'hôte
   s'exécuter. La réponse est donc, par construction, celle de l'hôte pour un Id inconnu sur chaque route (statut,
   `Content-Type` et corps propres à la route), au lieu d'un 404 `text/plain` unique obtenu par
   `ResourceNotFoundException`. Le même traitement s'applique à un utilisateur qui ne voit pas l'élément (étape 3).
   **VÉRIFIÉ (L7, 2026-11-23)** sur 16 routes : statut, `Content-Type` et corps identiques, au `traceId` près pour
   les réponses ProblemDetails (`docs/playback/README.md`, « Contrôle d'accès »). **Risque accepté** : seul l'en-tête
   `X-Response-Time-ms` diffère, ce qui laisse un oracle de temps résiduel d'environ 5 ms (mesure de l'orchestrateur
   au lot L7) entre un élément Odysee existant et un Id inconnu ; il ne révèle que l'existence d'un Id, pas son
   contenu. Ce contrôle passe **avant** tout autre, pour qu'aucun
   401 ni 403 ne révèle l'existence de l'élément (RS-M3, ADR-002 §1 c). Cela ferme le trou du fait 7. Historique : le
   prototype L0 répondait 401 dans ce cas ; c'est résolu au lot L7 (V4). VÉRIFIÉ (L0.3) :
   `HttpContext.User` est bien renseigné sur l'action anonyme `GetVideoStream` quand l'`ApiKey` est dans l'URL.
2. **Identité** : déterminée par `OdyseeIdentityResolver` à partir du seul claim `Jellyfin-UserId` du principal
   (ADR-004 §5, RS-M5) ; jamais d'un paramètre `userId`. **Amendé L7** : `OdyseeIdentityResolver` n'est pas
   implémenté (reporté au lot L9) ; l'identité est lue directement dans le principal, selon la même règle.
3. **Visibilité de l'élément** : `item.IsVisibleStandalone(user)` (`BaseItem.cs` L2075-2083, qui inclut
   `Channel.IsChannelVisible` et le contrôle parental par `OfficialRating`, L1898 et suivantes). Refus : réponse
   identique à celle d'un Id inconnu (Id aléatoire, étape 1, amendé L7). Placé **avant** la revérification, pour qu'un utilisateur bloqué (accès distant,
   planning) ne puisse pas distinguer un élément existant d'un Id inconnu par un 403. VÉRIFIÉ (L0.3) : un canal non
   autorisé (`EnableAllChannels=false`) est refusé par `IsVisibleStandalone` (le prototype répondait 403 ; la règle
   reste le 404).
4. **Revérification Jellyfin** par `IAuthorizationService.AuthorizeAsync(User, <DefaultPolicy>)`, en réutilisant
   la politique par défaut de l'hôte (`ApiServiceCollectionExtensions.cs` L63-68, `DefaultAuthorizationHandler.cs`
   L41-93) :
   - utilisateur existant et non désactivé ;
   - **accès distant** (`EnableRemoteAccess` hors réseau local) ;
   - **planning parental** (`IsParentalScheduleAllowed`).

   Ce code n'est pas recopié : il est appelé tel quel (politique obtenue par
   `IAuthorizationPolicyProvider.GetDefaultPolicyAsync()`). Refus : 403. **VÉRIFIÉ (L0.3, 2026-11-22)** avec un
   second utilisateur standard, résultats identiques à ceux d'un point `[Authorize]` natif :
   - utilisateur normal dans le réseau local → autorisé ;
   - planning parental hors plage → refus (`succeeded=False`), planning effacé → autorisé ;
   - `EnableRemoteAccess=false` avec IP dans le réseau local → autorisé ; même réglage avec `LocalNetworkSubnets`
     excluant l'IP → refus ; le changement de `LocalNetworkSubnets` s'applique **sans redémarrage**.

   **Le repli « réimplémentation » est abandonné.** Un échec de la politique (`context.Fail()`) ne renseigne
   **aucune** `FailedRequirements` (VÉRIFIÉ, L0.3) : pour journaliser la raison précise (accès distant ou planning),
   le filtre la **recalcule** lui-même, à titre de diagnostic seulement, avec `INetworkManager.IsInLocalNetwork` et
   `UserEntityExtensions.IsParentalScheduleAllowed` (`Jellyfin.Data/UserEntityExtensions.cs` L148). La décision reste
   celle d'`IAuthorizationService`.
5. **Action autorisée** : seules les quatre actions `Videos.*Stream*` avec `static=true` passent ; toute action de la
   liste de refus (§6), ou `static` absent : 403.
6. **Débit** (§8) : limite par (utilisateur, claim), concurrence des relais par utilisateur et globale, budget.
7. **Ticket à usage unique (RS-M1)** : dépôt en mémoire d'un crédit `(claimId, empreinte d'utilisateur,
   expiration = maintenant + 10 s)`, juste avant l'exécution de l'action. Magasin borné : au plus 4 tickets en attente
   par claim et 64 au total, le plus ancien étant retiré en cas de dépassement. **VÉRIFIÉ (L7, 2026-11-23)** en
   conteneur : un marqueur valide capturé sur la boucle locale puis rejoué sans ticket → 404, journal
   `refus ("ticket")`, le ticket ayant été consommé par la requête de flux d'origine (206). V5 ter (action absente de
   la liste de refus) reste couvert par les tests d'intégration seulement.

Ce filtre règle M3 **sans aucun jeton du plugin** : l'identité et les droits sont ceux de la session Jellyfin,
revérifiés à chaque requête. Si l'accès distant est retiré, si le planning parental se ferme ou si l'utilisateur est
désactivé, la requête suivante échoue. L'identité Odysee n'est **jamais** choisie par un paramètre d'URL. En V1, la
lecture est toujours anonyme côté Odysee (voie RSS).

**Pourquoi un ticket plutôt que le permis de 60 s (RS-M1).** Le permis initial était une autorisation **ambiante** :
pendant 60 s, toute requête au point loopback portant le marqueur passait. Or le marqueur est transmis à ffmpeg par
l'hôte (`EncodingHelper.GetUserAgentParam`, `EncodingHelper.cs` L523-525, `-user_agent`) : toute action de l'hôte
oubliée dans la liste de refus du §6 aurait pu faire lire la source par ffmpeg pendant la durée du permis. La sécurité
dépendait donc de l'exhaustivité de la liste. Avec le ticket, **le refus est la règle par défaut** : seule une action
que `StreamGuardFilter` a explicitement autorisée dépose un crédit.

- Le ticket **ne peut pas être transmis** au point loopback : le relais ne transmet que `User-Agent` et `Range`
  (`FileStreamResponseHelpers.cs` L38-53), et la source (donc `Path`) est en cache 5 min et partagée
  (`ChannelManager.cs` L404-416). C'est donc un **crédit côté serveur, par claim**.
- Il est consommé presque aussitôt : l'action externe fait le GET loopback **de façon synchrone** pendant son
  exécution (`VideosController.cs` L455-459, puis `FileStreamResponseHelpers.cs` L35-57).
- Le point loopback consomme atomiquement le ticket valide le plus ancien de ce claim. Un ticket non consommé expire
  au bout de 10 s et est compté (statistique « tickets expirés »).
- Course résiduelle : un processus local qui connaît le marqueur du claim et de l'heure pourrait consommer le ticket
  pendant les quelques millisecondes qui séparent le dépôt de la consommation ; la requête légitime échoue alors
  (404 amont, compté). Ce cas suppose déjà un accès local et la connaissance du marqueur.
- La notion de « claim chaud » (URL signée en cache, §8) ne sert plus qu'au budget ; elle n'ouvre plus le point.

**b. Point loopback `GET /Odysee/Relay/{claimId}`** (`[AllowAnonymous]`, car le relais natif n'envoie aucune
authentification). Il ne répond 302 que si **toutes** les conditions suivantes sont réunies ; sinon 404 sans
détail :

| Contrôle | Pourquoi |
|---|---|
| `claimId` = 40 caractères hexadécimaux minuscules | Validation d'entrée |
| **Connexion locale** : `RemoteIpAddress` de boucle locale (y compris `::ffff:127.0.0.1`) **ou** égale à `Connection.LocalIpAddress` (connexion du serveur à lui-même quand Kestrel n'écoute pas sur la boucle locale, F10) | Seul le serveur peut appeler. VÉRIFIÉ (L0.4 et L0.10) : `loopback=True` en configuration par défaut ; `remote=local=172.25.0.2`, `self=True` avec une interface précise. **Ne distingue pas** un proxy inverse du même hôte en mode réseau hôte (voir RS-F5 ci-dessous) |
| **`Host`** = l'adresse et le port calculés au §4 | Rejette une requête relayée par un proxy sous un autre nom |
| **Aucun en-tête de transfert** : `X-Forwarded-*`, `X-Original-*` (posés par `UseForwardedHeaders` quand `KnownProxies` est renseigné), `X-Real-IP`, `Forwarded`, `Via`, `X-Client-IP`, `True-Client-IP`, `CF-Connecting-IP` | Filet contre un proxy inverse sur le même hôte, **sans valeur de garantie** (voir RS-F5 ci-dessous) |
| **Marqueur de relais (RS-F4)** (transmission VÉRIFIÉE, L0.4, 2026-11-20 : marqueur reçu à chaque requête du relais natif, `uaIsMarker=True`, plus de 10 occurrences dont celles de Jellyfin Web ; le prototype utilisait un marqueur aléatoire par démarrage, la forme HMAC par claim et par heure se valide au lot L7) : `User-Agent` exactement égal à `Jellyfin-Plugin-Odysee/<version> (+https://github.com/garnajee/jellyfin-plugin-odysee) relay/<m>`, avec `m = base64url(HMAC-SHA256(cléDeDémarrage, "odysee:relay:" + claimId + ":" + h))[0..22]`, `h` = numéro d'heure UTC. Valeurs acceptées : heure courante **et** heure précédente (la source peut rester 5 min en cache). `cléDeDémarrage` : 32 octets tirés à chaque démarrage, en mémoire seulement. Comparaison en temps constant | Le marqueur est injecté par la source dynamique dans `RequiredHttpHeaders["User-Agent"]`, que le relais transmet (`EncodingHelper.cs` L7518/L7528, puis `FileStreamResponseHelpers.cs` L38-43). Il garde la forme du User-Agent identifiable du plugin (ADR-001 §4) |
| **Ticket à usage unique** consommé pour ce claim (§3a, RS-M1) | Le point ne sert qu'à une requête de flux que `StreamGuardFilter` vient d'autoriser |
| **Garde financière** réévaluée sur un claim de moins de 60 s avant toute résolution RSS (§9) ; l'URL signée en cache n'est servie que contre un ticket (F2) | Invariant financier |
| **Validation de la cible (RS-M9)** avant d'émettre la 302 : voir §3c | Le client du relais suit toute redirection et renvoie au client le statut et le corps amont |

- **Marqueur transmis jusqu'au CDN après la 302 (RS-F4, L0.4).** Le client du relais conserve l'en-tête `User-Agent`
  quand il suit la redirection : seule l'autorisation est retirée par .NET (déduit du comportement de .NET). Observé
  (L0.4, 2026-11-22) : le relais a suivi la 302 et le CDN a répondu **206** à une requête dont l'User-Agent était le
  marqueur ; l'en-tête n'a pas été capturé côté CDN (L0.4 bis partiel). **Odysee voit donc le marqueur**
  (`player.odycdn.com`), et le CDN accepte un User-Agent arbitraire (observé). Le marqueur est conçu pour que cette
  fuite soit sans conséquence : propre à un claim, valable au plus 2 h, dérivé d'une clé qui change à chaque
  démarrage, utile seulement sur la boucle locale et inutile sans ticket. Il reste un User-Agent identifiable honnête
  (aucune usurpation). À documenter pour l'administrateur.
- **Journaux de l'hôte (RS-F4)** : `StreamBuilder` journalise `Path` en Debug (`StreamBuilder.cs` L736-741,
  L1443-1451), donc l'adresse loopback et le claim. Ni le marqueur ni un secret n'y figurent. Documenté.
- **Ce qui protège réellement le point (RS-F5)** : **seuls le marqueur et le ticket**. Les contrôles d'IP, de `Host` et
  d'en-têtes de transfert ne sont qu'un filet :
  - un nginx configuré **par défaut** devant Jellyfin sur le même hôte se connecte depuis la boucle locale, réécrit
    `Host` en adresse amont (`$proxy_host`, par exemple `127.0.0.1:8096`) et n'ajoute aucun en-tête de transfert tant
    que l'administrateur ne les configure pas (comportement par défaut de `proxy_set_header` d'après la documentation
    nginx) : il passe les trois premiers contrôles. **VÉRIFIÉ (L7, 2026-11-23)** : nginx par défaut (`proxy_pass`
    seul) dans l'espace réseau de Jellyfin, refusé par le marqueur ; avec un `X-Forwarded-For` envoyé par le client,
    refusé par l'en-tête de transfert. La configuration avec `KnownProxies` renseigné reste **NON VÉRIFIÉE** ;
  - **sans `KnownProxies`**, Jellyfin ne traite aucun en-tête de transfert (`ApiServiceCollectionExtensions.cs`
    L171-175, `ForwardedHeaders.None`) : `RemoteIpAddress` est l'adresse du proxy, souvent la boucle locale. Les
    en-têtes `X-Forwarded-*` restent présents et sont refusés par le point ; s'ils sont absents, seule la paire
    marqueur + ticket arrête la requête ;
  - avec `KnownProxies` renseigné, `UseForwardedHeaders` remplace l'IP par celle du client réel et retire
    `X-Forwarded-For` en le recopiant dans `X-Original-For` : la requête externe n'est plus locale ;
  - **conteneur en mode réseau hôte** (`network_mode: host`, cas probable sur le NAS) : un proxy inverse du même hôte
    se connecte de l'IP de l'hôte vers l'IP de l'hôte, donc `RemoteIpAddress == LocalIpAddress` et le contrôle
    « connexion du serveur à lui-même » le **laisse passer** (déduit de L0.10, où `self=True` pour une connexion
    `172.25.0.2 → 172.25.0.2`). Dans ce cas, **seuls le marqueur et le ticket protègent** le point, l'absence
    d'en-têtes de transfert restant un filet.

  Ces quatre cas sont des vérifications explicites (V5 bis, L0.13 non exécuté, et V10 sur le NAS).

**c. Validation de la redirection et confiance résiduelle dans le CDN (RS-M9).** Le client `NamedClient.Default` du
relais suit les redirections (`Jellyfin.Server/Startup.cs` L88-108, `AllowAutoRedirect` par défaut) et renvoie au
client le **statut et le corps amont** (`FileStreamResponseHelpers.cs` L57-96). Avant d'émettre la 302, le point
valide donc le `Location` obtenu par la voie RSS :

- URL absolue, schéma `https`, port 443 (implicite ou explicite) ;
- hôte dans la liste fermée des hôtes RSS connus (`OdyseeUrls.AllowedRedirectHosts` du prototype :
  `player.odycdn.com`, observé, `api-inventory.md` §4.3 ; `secure.odycdn.com`, cité au §4.1) ;
- pas d'identifiants (`user:pass@`), pas d'**IP littérale**, pas de caractère de contrôle ;
- résolution DNS de l'hôte : **toutes** les adresses doivent être publiques selon la politique d'IP de l'ADR-005 §2.
  Limite : le client de l'hôte refait sa propre résolution (pas d'épinglage possible), si bien qu'une reliaison DNS
  entre les deux reste théoriquement possible sur un hôte Odysee ; accepté, car l'hôte est sous le contrôle d'Odysee.

Tout échec : 404 sans détail côté loopback, Warning limité, statistique. **Confiance résiduelle documentée** : une
fois la 302 émise, le relais suit sans contrôle une éventuelle **seconde** redirection du CDN et renvoie son contenu.
Le plugin ne peut pas l'empêcher sans écrire son propre relais (écarté) ; la sonde (§5) exige un 206 direct, ce qui
détecte un CDN qui redirige, et le claim n'est alors pas mis en cache.

Conséquences :

- **M1 réglé** : plus aucun jeton permanent n'est stocké dans `Path`, ni même aucun `Path` en base (§2). **RS-M1
  réglé** : plus d'autorisation ambiante, un ticket par requête autorisée.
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
- **VÉRIFIÉ (L0.10, 2026-11-22)** avec une interface précise (`LocalNetworkAddresses=["172.25.0.2"]`, puis
  redémarrage) : Kestrel n'écoute que sur `172.25.0.2` ; depuis le conteneur, `127.0.0.1:8096` est refusé (une adresse
  en dur **échoue**) ; l'algorithme choisit la première interface (`http://172.25.0.2:8096`) ; le point loopback
  reçoit la requête avec `self=True`, puis RSS 302 et **206**. Configuration par défaut (`::`) : `127.0.0.1`.
- Cas non couvert : HTTP désactivé, HTTPS seul. Kestrel écoute toujours le port HTTP d'après L85 (déduit du code) ;
  **non testé en L0 ni en L7, NON VÉRIFIÉ**, reporté au lot L12 (performance et NAS) ou à une demande de
  l'administrateur.

### 5. Stratégie de codec : sonde MP4 limitée au premier visionnage, mise en cache

**Décision : lire l'en-tête MP4 (atome `moov`) par 1 à 3 requêtes Range bornées, sur l'URL signée déjà résolue,
au premier `PlaybackInfo` d'un claim. Le résultat est mis en cache.** Le parseur est écrit en C# dans le plugin :
ni ffprobe ni ffmpeg.

| Étape | Détail |
|---|---|
| Déclenchement | Dans `GetChannelItemMediaInfo`, si `CodecStore` n'a pas d'entrée pour `(claimId, sdHash)` **et** si une réservation liée à un utilisateur existe pour ce claim (§2, règle de réservation) |
| Budget | La résolution RSS est comptée dans le budget global (§8), puis réutilisée immédiatement par le relais : **aucun claim distinct en plus** (la limite Odysee porte sur les claims distincts par IP et par fenêtre de 120 s, `api-inventory.md` §4.2) |
| Statut exigé (RS-M9) | Chaque lecture de sonde exige une réponse **206** directe de l'hôte validé au §3c (client `odysee-media` sans redirection). Un 3xx, un 200 ou tout autre statut fait échouer la sonde **et** empêche la mise en cache de l'URL signée : le claim n'est pas relayé tant qu'une résolution suivante n'a pas donné un 206 |
| Lecture 1 | `Range: bytes=0-65535`. Analyse des boîtes de premier niveau (`ftyp`, `moov`, `mdat`, `free`…) |
| Lecture 2, si `mdat` précède `moov` (fichier non faststart) | Taille de `mdat` (32 ou 64 bits) donne le décalage de la boîte suivante ; `Range` de 64 Kio à ce décalage |
| Lecture 3, si `moov` dépasse | Suite de `moov`, **plafonnée à 4 Mio au total** (`Mp4CodecProbe.MaxBytes`, `Playback/Mp4CodecProbe.cs` L87) ; analyse incrémentale jusqu'au `stsd` de chaque piste. **Amendé L7** : si le `moov` dépasse 4 Mio (mesuré sur une vidéo de 186 min, `docs/playback/README.md`), les 4 premiers Mio sont analysés ; la piste vidéo y figure en général. Si la piste audio n'est pas atteinte, le résultat porte `AudioAssumed = true` et l'audio est supposé AAC (`Mp4CodecProbe.cs` L22, L34) |
| Extraction | `hdlr` (`vide`/`soun`), entrée d'échantillon `stsd` : `avc1`/`avc3` → h264 (profil et niveau dans `avcC`), `hvc1`/`hev1` → hevc (profondeur), `vp09` → vp9, `av01` → av1, `mp4a` + `esds` (OTI 0x40/0x66-0x68 → aac, 0x69/0x6B → mp3), `Opus`, `fLaC`, `ac-3`, `ec-3` ; largeur, hauteur, nombre de canaux |
| Résultat | `MediaStreams` réels. Le serveur décide alors de la lecture directe avec le profil du client : en cas d'incompatibilité, pas de lecture directe, donc `NoCompatibleStream` (§7), avec une **cause précise** journalisée et visible par l'administrateur |
| Cache | `CodecStore` sous `CachePath/odysee/codecs/` (JSON de moins de 1 Kio par `sdHash`, compté dans les 500 Mo, ADR-005), sans expiration fonctionnelle (un `sdHash` est immuable), mais purgé par la politique LRU |
| Échec de la sonde (budget épuisé, piste vidéo absente des 4 premiers Mio, boîte inconnue, réseau) | Repli **h264/aac supposés**, marqués « non vérifiés » dans les statistiques ; nouvelle sonde au visionnage suivant. Option administrateur « refuser la lecture si le codec n'a pas pu être vérifié » (désactivée par défaut) : **non implémentée au lot L7, reportée au lot L8** |

- **Pourquoi pas « supposer H.264/AAC » seul** : un fichier HEVC, VP9 ou AV1 ferait échouer le lecteur avec une erreur
  générique, ou bien serait relayé pour rien (le §7.1 exige une erreur explicite). lbry-sdk accepte VP9 et AV1 en MP4
  (fait 10).
- **Pourquoi pas ffprobe** : il lancerait ffmpeg sur la source distante, ce qui est exactement ce que le filtre doit
  empêcher. Il peut aussi lire plusieurs Mo de façon non bornée.
- **Pourquoi c'est conforme** : au plus 4 Mio + 128 Kio sont lus une seule fois par fichier, loin d'un
  « téléchargement complet », et rien n'est stocké en dehors des métadonnées de codec.
- **Risque de `AudioAssumed` (amendé L7)** : si la piste audio réelle n'est pas de l'AAC (Opus, AC-3, E-AC-3, FLAC
  dans un MP4 dont le `moov` dépasse 4 Mio), le serveur peut décider à tort d'une lecture directe et le client échouer
  avec une erreur générique au lieu de `NoCompatibleStream`. Accepté : cas limité aux vidéos très longues, aucun transcodage déclenché, et l'administrateur voit le résultat
  comme non vérifié. L'option du lot L8 permettra de refuser ces lectures.

### 6. Anti-transcodage : filtre par descripteur d'action (F8)

`StreamGuardFilter` identifie l'élément par l'argument d'action lié de type `Guid` (`itemId`, `routeItemId` ou
`videoId`) et `item.ChannelId` (RS-F6), puis, s'il s'agit d'un élément Odysee, applique une **liste de refus par
contrôleur et action** (`ControllerActionDescriptor`). Cette liste est plus robuste que la correspondance de chemins
du prototype. Depuis RS-M1, elle n'est plus la seule barrière : une action absente de la liste n'obtient pas de ticket
(§3a), donc ne peut pas atteindre le point loopback. Le refus **ne dépend pas de l'authentification** ; pour une
requête anonyme, il prend la forme de la réponse d'un Id inconnu (§3a, étape 1, amendé L7) :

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
  exige de toute façon le marqueur et un ticket à usage unique (§3a).
- **Filet de sécurité observé** (**non implémenté au lot L7, reporté** ; la liste de refus, le ticket et les essais
  V6 sans ffmpeg couvrent le risque en attendant) : un abonnement à `ISessionManager.PlaybackStart` (`ISessionManager.cs` L27) journalise
  en Warning et compte toute session Odysee dont `PlayMethod` vaut `Transcode`, ce qui ne devrait jamais arriver
  (`DirectStream`, affiché pour toute lecture Odysee par le Web, §1, n'est pas compté). Il ne tue aucun processus : le modèle TranscodeKiller laisse démarrer ffmpeg, ce qui viole « jamais »
  (`jellyfin12-study.md` §5.6 c).
- **Documentation administrateur** : politique utilisateur recommandée, sans transcodage ni remux
  (`UserPolicy.cs` L144). Préciser qu'elle s'applique aussi aux bibliothèques locales.

### 7. Erreurs explicites (§7.1, §7.4)

| Situation | Réponse `PlaybackInfo` | Message affiché par jellyfin-web 12.4 (interface en français) |
|---|---|---|
| Profil client incompatible avec les codecs sondés | `ErrorCode = NoCompatibleStream`, aucune `TranscodingUrl` | « Erreur de lecture — Ce client n'est pas compatible avec le média et le serveur n'envoie pas de format compatible. » VÉRIFIÉ (L0.2, 2026-11-22) |
| Claim payant, réservé aux membres, en location, non répertorié ou programmé (garde) | `ErrorCode = NotAllowed` (`PlaybackErrorCode.cs` L11) | « Erreur de lecture — La lecture de ce média n'est pas autorisée. » VÉRIFIÉ (L0.2, 2026-11-22). Texte générique : la raison précise figure dans le titre et la description de l'élément (ADR-002 §6) |
| Budget de débit épuisé | `ErrorCode = RateLimitExceeded` (L21) | « Erreur de lecture — Ce média ne peut pas être lu à cause de la limite de débit. » VÉRIFIÉ (L0.2, 2026-11-22) |
| Odysee indisponible ou en erreur | `NoCompatibleStream` + journal Warning + statistiques | Même texte que la première ligne (déduit : même code d'erreur, cas non joué en L0) |

- **Second dialogue générique** : dans les trois cas, jellyfin-web affiche ensuite un second dialogue, « Il y a eu une
  erreur lors de l'exécution de la requête. Veuillez réessayer plus tard. », et n'émet aucune requête de flux.
  VÉRIFIÉ (L0.2, 2026-11-22). Comportement du client, hors du contrôle du plugin : à documenter.
- Conditions de l'essai : les codes ont été **forcés** par un réglage d'expérience du prototype sur un claim gratuit ;
  aucun claim payant n'a été touché.
- Affichage de ces codes par Android et Android TV : **NON VÉRIFIÉ** (humain, essai H7 de la liste de `l0-results.md`).
- Le client ne peut pas recevoir un message libre du plugin : la limitation est documentée.

### 8. Limitation de débit et partage équitable (RS-H1)

**Constat de la revue (RS-H1)** : avec les règles initiales, un seul compte pouvait épuiser le budget du foyer. La
limite par utilisateur (1 nouveau claim par 30 s, soit 4 par 120 s) dépassait le budget global (2 par 120 s) ; la
réservation était décomptée dès `PlaybackInfo`, même sans lecture, et la sonde RSS partait dès ce `PlaybackInfo` ;
la limite de 120 requêtes par minute était **par claim**, donc partagée entre spectateurs. Scénario : un compte lance
un nouveau claim toutes les 60 s, et tous les autres reçoivent `RateLimitExceeded` ; trois spectateurs d'un même
claim se bloquent mutuellement (429).

| Niveau | Règle par défaut | Effet si dépassé |
|---|---|---|
| **Global, foyer** (même IP publique que tous les appareils) | Au plus **2 claims distincts nouvellement résolus par la voie RSS sur 120 s glissantes**, d'après `api-inventory.md` §4.2 (`download=true` → 429 au-delà de 2). **Amendé L7** : la re-résolution d'un claim **engagé** (définition ci-dessous) est inscrite dans la fenêtre du foyer, car Odysee la compte, mais n'est jamais refusée. Réglage technique administrateur, car les valeurs de production ne sont pas vérifiées | `RateLimitExceeded` au `PlaybackInfo` ; 429 au filtre de flux |
| **Seau par utilisateur** | Au plus **max(1, global − 1)** nouveaux claims par utilisateur sur la même fenêtre glissante (1 avec le réglage par défaut). Un utilisateur ne peut donc jamais occuper seul tout le budget dès que le global vaut 2 ou plus | `RateLimitExceeded` |
| `PlaybackInfo` par utilisateur | 30 `PlaybackInfo` Odysee par minute | `RateLimitExceeded` |
| **Concurrence des relais** | **2 relais actifs par utilisateur** et un **plafond global réglable** (défaut : 4). Un relais est compté du début de l'action de flux jusqu'à la fin de la réponse (`HttpContext.Response.OnCompleted`). **VÉRIFIÉ (L7, 2026-11-23)** : 3ᵉ relais simultané d'un utilisateur → 429, puis 206 après l'abandon des deux clients (bail rendu en fin de réponse) | 429 au filtre de flux |
| **Par (utilisateur, claim)** | 120 requêtes de flux par minute (les sauts produisent des rafales de Range), comptées par `StreamGuardFilter`. Remplace la limite par claim, partagée entre spectateurs. Le point loopback n'a plus de limite propre : il est borné par les tickets (§3a) | 429 |
| 429 reçu d'Odysee | Respect de `Retry-After` (ou 120 s), budget global gelé, Warning, statistiques | `RateLimitExceeded` |

- **Réservation au `PlaybackInfo`** : un filtre d'action exécuté avant `PlaybackInfo` réserve un créneau, dans le seau
  de l'utilisateur et dans le budget global, si le claim n'est pas déjà actif (réservé, résolu dans la fenêtre ou
  engagé ; `TryReserve` → `Admission.AlreadyActive`, `Security/RateLimiter.cs` L122-138). L'utilisateur reçoit
  ainsi une erreur claire avant de lancer le lecteur.
- **Claim engagé (amendé L7)** : claim dont la dernière requête de flux date de moins de 30 min
  (`RateLimiter.EngagedFor`, `Security/RateLimiter.cs` L22). Un claim engagé ne consomme pas le seau de
  l'utilisateur et n'est jamais refusé par le budget (`CanResolve`, L184-198) ; seul le gel consécutif à un 429
  d'Odysee bloque sa re-résolution. Sa re-résolution (saut ou reprise après expiration de l'URL signée) est inscrite
  dans la fenêtre glissante du foyer (`RecordResolution`, L201-224), car Odysee la compte : elle peut donc faire
  refuser un **nouveau** claim d'un autre utilisateur dans la même fenêtre. Accepté : c'est le coût réel chez Odysee.
  - **Restitution** : si aucune requête de flux de cet utilisateur pour ce claim n'arrive dans les 30 s, la
    réservation est rendue au seau et au budget, **sauf si la résolution RSS a déjà été faite** (le coût est alors
    engagé chez Odysee).
  - **Conditionnel (Android, Android TV, en attente de l'humain)** : le Web n'appelle pas `PlaybackInfo` sans lire
    (VÉRIFIÉ, L0.2) ; si Android ou Android TV le fait, la réservation et la sonde passent à la première requête de
    flux (§2).
- **Identité pour le budget (RS-M5)** : l'utilisateur est celui du claim `Jellyfin-UserId` du principal
  (`OdyseeIdentityResolver`, ADR-004 §5 ; non implémenté au lot L7, reporté au lot L9, identité lue directement dans
  le principal), jamais le `userId` de la requête, qu'un administrateur peut faire désigner
  un autre utilisateur (`MediaInfoController.cs` L77, L151-167 ; `RequestHelpers.cs` L67-85). Clé API sans utilisateur
  ou `userId` différent du principal : traité en anonyme, donc **aucune réservation** ni appel réseau.
- **Statistiques de refus par empreinte d'utilisateur** (HMAC de l'Id utilisateur, 8 caractères) : l'administrateur
  voit qu'un même compte provoque les refus, sans Id ni nom dans les statistiques (ADR-006 §3). **Amendé L7** : la clé
  HMAC est tirée à chaque démarrage, en mémoire seulement (`Playback/PlaybackGate.cs` L50), et non la clé d'identité.
  Accepté : les statistiques ne sont pas persistées, donc une empreinte n'a pas à rester stable d'un démarrage à
  l'autre ; la clé d'identité n'a ainsi aucun usage supplémentaire.
- Les autres appareils du foyer (navigateur sur odysee.com) consomment le même budget à l'insu du plugin : un 429 réel
  reste possible. Il est géré comme ci-dessus.
- L'URL signée est mise en cache `min(5 min, rss_exp − 90 s)`, comme dans le prototype, et **partagée entre
  utilisateurs** pour un même claim (elle n'est pas liée à un utilisateur, `api-inventory.md` §4.3), seulement après
  validation du `Location` (§3c) et, quand une sonde a lieu, seulement si elle a obtenu un 206 (§5, RS-M9).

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
- Le plugin n'a plus aucun secret persistant pour la lecture (clé du marqueur et clé d'empreinte des statistiques en
  mémoire seulement, amendé L7). La clé d'identité
  persistante (ADR-002 §1 a) sert à masquer les Id, pas à autoriser une lecture.
- Le contrôle d'accès est plus strict que pour les éléments locaux de Jellyfin (relais anonyme permis par l'hôte) :
  les éléments Odysee exigent une session.
- **Risque principal** : les drapeaux de la réponse `PlaybackInfo` dépendent du comportement des clients. VÉRIFIÉ sur
  le Web (L0.2) ; Android et Android TV **NON VÉRIFIÉS**. Le repli « `Path` avec `ApiKey` » est prêt.
- Le tableau de bord affiche « DirectStream » pour les lectures Odysee alors qu'il n'y a aucun remux (§1) : à
  documenter.

## Vérification

| # | Contrôle | Type | Responsable |
|---|---|---|---|
| V1 | Web (Chromium et Firefox) : avec les drapeaux du §1, la requête vidéo part vers `/Videos/{id}/stream.mp4?Static=true…` ; saut au-delà de 11 min : 206 ; textes d'erreur du §7. VÉRIFIÉ (L0.2, 2026-11-22) sur prototype : Chrome for Testing 1254 et Firefox, saut à 3 000 s après 690 s de pause → 206, textes du §7 relevés. **VÉRIFIÉ (L7, 2026-11-23)** sur le code du lot L7, Chromium seul (Chrome for Testing 1254, sans falsification de `canPlayType`) : démarrage 206, pause de 690 s puis saut à 3 000 s (au-delà de 11 min) → 206, reprise à la position enregistrée (`StartTimeTicks`, Range → 206). Firefox non rejoué au lot L7 | Navigateur sans interface (local) puis humain | orchestrateur, humain |
| V2 | Android TV, ancien et nouveau lecteur, et Android : lecture, saut au-delà de 11 min, affichage de `NotAllowed`/`NoCompatibleStream`/`RateLimitExceeded`, `PlaybackInfo` sur la page de détail (Q11), méthode affichée dans le tableau de bord. **NON VÉRIFIÉ** (liste H1 à H10 de `l0-results.md`) | Humain sur appareils réels | humain |
| V3 | Modèle dynamique : pas de doublon de source, pas de ffprobe, `LocationType=Remote`, bouton Lecture affiché, `Fields=MediaSources` = `Placeholder` sans appel du rappel, `IsRemote=false` dans la source. VÉRIFIÉ (L0.1, 2026-11-22) sur prototype. **VÉRIFIÉ (L7, 2026-11-23)** : migration de 80 éléments (`Path` effacés, sources enregistrées supprimées), une seule source sans doublon ; 40 `Placeholder` avec `Fields=MediaSources,Path`, sans appel du rappel ni résolution RSS | Conteneur | orchestrateur |
| V4 | `/Videos/{id}/stream?static=true` anonyme ou par clé API (Guid utilisateur vide) pour un élément Odysee : **réponse identique** (statut, `Content-Type`, corps) à celui d'un Id inconnu, y compris sans `static=true` et sur les actions refusées (RS-M3) ; utilisateur sans accès distant hors réseau local : 403 ; hors planning parental : 403 ; élément non visible : 404. Refus 403 d'accès distant et de planning : VÉRIFIÉ (L0.3, 2026-11-22) sur prototype. **VÉRIFIÉ (L7, 2026-11-23)** : relais anonyme et par clé API → réponse identique à celle d'un Id inconnu sur 16 routes (au `traceId` près ; seul `X-Response-Time-ms` diffère, oracle de temps résiduel accepté, §3a) ; hors planning parental → 403, raison `parental-schedule`, aucun appel Odysee. Accès distant hors réseau local : non rejoué en L7 (VÉRIFIÉ L0.3 seulement) | Conteneur + unitaire | expert sécurité |
| V5 | Point loopback : refus sans marqueur, avec le marqueur d'un autre claim ou d'une heure antérieure à la précédente, **sans ticket**, avec un ticket expiré (> 10 s) ou déjà consommé, avec `X-Forwarded-For`/`X-Original-For`/`Via`, avec un `Host` étranger, depuis une IP non locale. **VÉRIFIÉ (L7, 2026-11-23)** en conteneur : refus sans marqueur, avec un marqueur forgé, avec `X-Forwarded-For`, avec un `Host` étranger, avec un claim invalide, depuis la passerelle Docker, et marqueur valide rejoué **sans ticket** (404, `refus ("ticket")`) ; les autres cas par les tests unitaires (`RelayMarkerAndTicketTests` : heure courante et précédente acceptées, plus ancienne refusée ; ticket consommé une fois ; ticket expiré après 10 s) | Unitaire (`FakeTimeProvider`) + conteneur | expert sécurité |
| V5 bis | RS-F5 : nginx par défaut sur le même hôte (sans `KnownProxies`, sans en-têtes ajoutés) → une requête externe vers `/Odysee/Relay/{claim}` est refusée par le seul couple marqueur + ticket ; même essai avec `KnownProxies` renseigné et avec en-têtes `X-Forwarded-*`. **VÉRIFIÉ (L7, 2026-11-23)** pour nginx par défaut sur le même hôte (refus par le marqueur ; avec `X-Forwarded-For` : refus par l'en-tête de transfert). Avec `KnownProxies` : **NON VÉRIFIÉ** | Conteneur | expert sécurité |
| V5 ter | RS-M1 : une action de l'hôte absente de la liste de refus (simulée par un contrôleur de test qui lance une lecture de la source avec le marqueur) n'obtient pas de 302 : aucun ticket | Intégration | expert sécurité |
| V5 quater | RS-M2 : `PlaybackInfo` GET et POST, avec profil compatible, profil incompatible, `ErrorCode` posé (retour anticipé L184-187) et repli `ApiKey` : aucune source Odysee de la réponse ne contient `Path`, `RequiredHttpHeaders` ni `TranscodingUrl` ; la source du cache de 5 min est **inchangée** après la réponse (instance comparée avant/après) et une seconde réponse pour un autre utilisateur ne contient pas l'`ApiKey` du premier | Intégration + conteneur | expert sécurité |
| V5 quinquies | RS-M9 : `Location` en `http`, port 8443, hôte inconnu, `user:pass@`, IP littérale, nom résolu en adresse privée → aucune 302 ; sonde recevant un 302 ou un 200 → échec, URL non mise en cache. **VÉRIFIÉ (L7, 2026-11-23)**, y compris le contrôle DNS « toutes adresses publiques » (réserve M1, condition de sortie de L7) : tests unitaires `RedirectTargetValidatorTests` et `SignedUrlResolverTests`, d'après `docs/PLAN.md` (commit `38a6770`) | Unitaire | expert sécurité |
| V5 sexies | RS-F4 : le User-Agent reçu par le CDN (serveur de test qui joue le CDN derrière une 302) contient-il le marqueur ? Résultat consigné. **Partiel (L0.4, 2026-11-22)** : CDN réel en 206 avec le marqueur comme User-Agent, transmission déduite du comportement de .NET ; capture côté CDN non faite | Conteneur (L0.4 bis) | orchestrateur |
| V6 | Routes du §6 : 403 pour un élément Odysee, inchangées pour un élément local, aucun processus ffmpeg. **VÉRIFIÉ (L7, 2026-11-23)** pour l'élément Odysee : transcodage, sous-titres, pièces jointes, trickplay, fichier → 403, aucun ffmpeg ni ffprobe ; anciennes routes `/Odysee/Play` et `/Odysee/Stream` → 404. Élément local : non consigné dans `docs/playback/README.md` | Conteneur (script) | expert tests |
| V7 | Sonde MP4 : fixtures (faststart, non faststart, `moov` > 64 Kio, HEVC, VP9, AV1, Opus) ; plafond de 4 Mio respecté ; nombre de requêtes ≤ 3 | Unitaire (fichiers d'en-tête tronqués) | expert lecture vidéo |
| V8 | Budget : 3ᵉ claim distinct en moins de 120 s → `RateLimitExceeded` sans appel RSS ; 429 Odysee → gel. **VÉRIFIÉ (L7, 2026-11-23)** en conteneur pour le budget (voir V8 bis). Gel après un vrai 429 d'Odysee : **NON VÉRIFIÉ** en conteneur (non provoqué, pour ne pas bloquer le budget du foyer), couvert par les tests unitaires | Unitaire (`FakeTimeProvider`) | backend |
| V8 bis | RS-H1, **deux utilisateurs** (`FakeTimeProvider`) : A lance un nouveau claim toutes les 60 s pendant 10 min ; B obtient un nouveau claim dans chaque fenêtre de 120 s ; A est refusé au-delà de son seau. Réservation sans requête de flux rendue après 30 s (sauf résolution RSS faite). 3 spectateurs d'un même claim avec des rafales de sauts : aucun 429. 3ᵉ relais simultané d'un utilisateur → 429 ; plafond global respecté. Refus comptés par empreinte d'utilisateur. **VÉRIFIÉ (L7, 2026-11-23)** en conteneur, trois utilisateurs en moins de 120 s : alice B acceptée, alice 2ᵉ claim refusée (seau), bob C accepté, admin D refusé (budget global), aucune résolution RSS pour les refus ; 3ᵉ relais simultané d'alice → 429, puis 206 après l'abandon des deux clients | Unitaire + conteneur | backend |
| V8 ter | RS-M5 : `PlaybackInfo` d'un administrateur avec `userId=<Bob>` et par clé API → budget de Bob intact, aucune réservation. **VÉRIFIÉ (L7, 2026-11-23)** en conteneur pour l'administrateur avec `userId=bob` : aucune réservation, aucun appel réseau. Par clé API : **NON VÉRIFIÉ en conteneur**, masqué par le bug de l'hôte (`POST PlaybackInfo` avec profil → 500, voir « Amendement L7 ») ; absence de réservation par conception seulement (§8), aucun test dédié repéré | Intégration + conteneur | expert sécurité |
| V9 | Garde : montant négatif, `release_time` illisible, tag avec U+200B, nom `..` → refus ; mutation test (désactiver le contrôle de prix → tests rouges) | Unitaire | expert sécurité |
| V10 | NAS DS923+ derrière le proxy inverse DSM : en-têtes réellement ajoutés, mode réseau du conteneur (`network_mode: host` ou pont), refus du point loopback depuis l'extérieur par le seul couple marqueur + ticket | Humain sur le NAS | humain |
| V11 | Appel programmatique de `IAuthorizationService` avec la politique par défaut. VÉRIFIÉ (L0.3, 2026-11-22) : résultats identiques à un point `[Authorize]` natif, `FailedRequirements` vide en cas d'échec | Conteneur (L0) | orchestrateur |
| V12 | Éligibilité (L0.2) : le filtre lit le `SupportsDirectPlay` calculé par le serveur avant réécriture ; profil compatible → `SupportsDirectStream=true`, aucune erreur ; profil incompatible → `NoCompatibleStream`, aucune `TranscodingUrl`. VÉRIFIÉ (L0.1, 2026-11-22) sur prototype ; à rejouer sur le code du lot L7 | Intégration + conteneur | expert lecture vidéo |
| V13 | Rappel déclenché par la route de flux après expiration du cache de 5 min : la réservation de `StreamGuardFilter` précède le rappel, la résolution RSS a lieu sous réservation. Ordre VÉRIFIÉ (L0.1, 2026-11-22) sur prototype. **VÉRIFIÉ (L7, 2026-11-23)** : saut après 690 s de pause → `StreamGuardFilter` (ticket déposé), rappel (cache expiré, codecs connus, aucun appel réseau), résolution RSS par le point loopback, 302, 206 | Conteneur | expert lecture vidéo |
| V14 | Adresse loopback (§4) : interface précise → première interface, relais 206 (VÉRIFIÉ, L0.10, 2026-11-22, sur prototype) ; HTTPS seul (**NON VÉRIFIÉ**, ni en L0 ni en L7) | Conteneur | expert Docker |
