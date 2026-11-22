# Lot L0 — résultats des prototypes de levée de risques (phase 3)

- Dates des essais : 2026-11-20 (L0.1, L0.2, L0.4, L0.5, L0.7, L0.8, début de L0.3) et 2026-11-22 (suite de L0.3,
  L0.6, L0.9, L0.10, erreurs Web, Firefox). Le conteneur est resté démarré entre les deux sessions.
- Agent : expert lecture vidéo (`playback-expert`), worktree isolé. Le code d'expérience est **jetable** : il compile
  avec `-p:TreatWarningsAsErrors=false` (les analyseurs signalent des avertissements sur `src/**/L0/`), et les
  165 tests unitaires existants passent. **Ne pas fusionner ce code dans `main`** : il ne sert qu'à répondre aux
  questions de L0.
- Environnement : `lscr.io/linuxserver/jellyfin:12.4ubu2604-ls60` (Jellyfin 12.4.0), colima arm64, conteneur
  `odysee-jellyfin-test`. Base remise à zéro le 2026-11-20 (`FORCE=1 scripts/test-env.sh reset`, puis `bootstrap`).
  Les éléments du prototype portaient des sources statiques déjà enregistrées (`channelmediasourceinfos.json`), qui ne
  sont réécrites que si `isNew` ou `forceUpdate` : sans cette remise à zéro, L0.1 aurait été faussé.
- Contenus : gratuits uniquement. Toutes les lectures ont porté sur **un seul claim** de 100 min
  (`8cf53aab39c01b0becebef827da3f4039c7daf53`, élément `f616ce4b60d887639b5da5cc1338cef7`), donc une seule
  résolution RSS distincte, hors des nouvelles résolutions du même claim. Aucun claim payant n'a été touché : les codes
  d'erreur ont été forcés par un réglage d'expérience.
- Secrets : aucun jeton, mot de passe ni `rss_sig` n'apparaît ici. `ApiKey=***` partout.

## Code d'expérience (worktree)

| Fichier | Rôle |
|---|---|
| `src/Jellyfin.Plugin.Odysee/Catalog/OdyseeChannel.cs` | `IRequiresMediaInfoCallback` + `IDisableMediaSourceDisplay`. `MediaSources` vides, `ImageUrl` nul. Rappel **sans aucun appel réseau** : une source `Http`/`mp4`, avec `Path` = relais loopback calculé, `RequiredHttpHeaders["User-Agent"]` = marqueur, `IsRemote=false` et codecs h264/aac supposés. Dossier `retention:<n>` |
| `src/Jellyfin.Plugin.Odysee/L0/L0Runtime.cs` | Marqueur aléatoire de 32 octets tiré à chaque démarrage, permis de 60 s, cache des claims listés, codes d'erreur forcés, adresse du relais (ADR-003 §4) |
| `src/Jellyfin.Plugin.Odysee/L0/L0Filters.cs` | `L0PlaybackInfoFilter` : drapeaux de l'ADR-003 §1 (mode `Flags`), repli `PathApiKey`, erreurs forcées. `L0StreamGuardFilter` : `static` obligatoire, utilisateur requis, `IAuthorizationService` + politique par défaut, `IsVisibleStandalone`, permis |
| `src/Jellyfin.Plugin.Odysee/L0/L0RelayController.cs` | `GET/HEAD /Odysee/Relay/{claimId}` (boucle locale ou connexion du serveur à lui-même, marqueur, aucun en-tête de transfert, permis), puis 302. Points d'administration `/Odysee/L0/State`, `/Odysee/L0/Retention/Refresh` et `/Odysee/L0/Delete/{itemId}` (même appel que la purge `deadIds`) |
| `src/Jellyfin.Plugin.Odysee/L0/L0ImageProvider.cs` | `IDynamicImageProvider`. Ne télécharge **que** par le redimensionneur `thumbnails.odycdn.com` (aucune URL d'éditeur n'est appelée directement par le serveur) |
| `src/Jellyfin.Plugin.Odysee/L0/L0HostedService.cs` | `AddHostedService` (L0.7), sonde Data Protection (L0.8), abonnement à `UserDataSaved` et `ItemRemoved` |
| `src/Jellyfin.Plugin.Odysee/L0/L0Retention.cs` | Registre (claims, génération) et recréation en tâche de fond sous le dossier sans parent |
| `src/Jellyfin.Plugin.Odysee/Odysee/OdyseeRequestThrottle.cs` | Journalise **chaque** requête HTTP vers Odysee (`L0-ODYSEE-HTTP`, hôte, chemin et méthode RPC, sans requête ni `Location`) |
| `src/Jellyfin.Plugin.Odysee/Search/OdyseeSearchProvider.cs` | Journal horodaté `L0-SEARCH` (début, annulation du jeton, matérialisation, retour) |
| `tests/l0/*.sh`, `*.js`, `*.py` | Scripts rejouables : `deploy.sh`, `jf.sh` (API sans afficher les secrets), `setconf.sh`, `l01-*.sh`, `l03-authz.sh`, `l05-images.sh`, `l06-retention.sh`, `l09-*.sh`, `l10-bind.sh`, `web.sh`/`web-l02.js` (Playwright, interface Jellyfin réelle), `web-errors.sh`, `codec.sh`, `itemid.py` (formule d'Id), `dbinspect.py` |
| `tests/l0/logging.json` | Surcharges Debug (`MediaBrowser.Providers`, `Emby.Server.Implementations.Library`, `Jellyfin.LiveTv.Channels`) copiées dans `docker/test/config/` |

## Synthèse

| # | Question | Verdict | Conséquence |
|---|---|---|---|
| L0.1 | Source dynamique | **CONFIRMÉ** | ADR-003 §2 retenu. Trois précisions à ajouter (voir L0.1) |
| L0.2 | Orientation vers le relais par les drapeaux | **CONFIRMÉ sur le Web** (Chromium et Firefox), saut tardif → 206. Android et Android TV : **NON TESTÉ** (humain) | ADR-003 §1 retenu pour le Web. Le repli `PathApiKey` est prêt dans le prototype |
| L0.3 | `IAuthorizationService` depuis un filtre | **CONFIRMÉ** | Pas de réimplémentation. Corriger le test « utilisateur non vide » (clé API = Guid vide) |
| L0.4 | Marqueur User-Agent par `RequiredHttpHeaders` | **CONFIRMÉ** | Le marqueur suit la 302 jusqu'au CDN Odysee (à documenter) |
| L0.5 | `IDynamicImageProvider` + `IDisableMediaSourceDisplay` | **CONFIRMÉ** | ADR-005 §1 (voie principale) retenu. Le redimensionneur Odysee répond |
| L0.6 | Conservation sous un dossier sans parent | **INFIRMÉ sur le critère « présent dans Reprendre »**. Confirmé pour : même Id, reprise rattachée, seconde recréation en moins de 3 h, survie au nettoyage, à l'actualisation des chaînes et au redémarrage | **Arbitrage humain requis** (ADR-002 §3 et §7). Voir les options |
| L0.7 | `AddHostedService` | **CONFIRMÉ** | `IScheduledTask` inutile pour ce besoin |
| L0.8 | Data Protection dans l'image | **CONFIRMÉ** | Clé maîtresse en clair sur disque (0600) : à documenter dans ADR-004 |
| L0.9 | Premier appel de recherche presque vide | **EXPLIQUÉ** : deux causes mesurées | L'attente bornée de l'ADR-002 §8 ne suffit pas seule |
| L0.10 | Adresse loopback avec interface précise | **CONFIRMÉ** (algorithme de l'ADR-003 §4) | Le `127.0.0.1` en dur du prototype échoue dans ce cas |

## L0.1 — Source dynamique (`IRequiresMediaInfoCallback`, `MediaSources` vides)

**Hypothèse.** Il y a une seule source, sans doublon d'Id ; aucun ffprobe ; le bouton Lecture est affiché ; le listage
avec `Fields=MediaSources` ne déclenche aucun appel Odysee.

**Expérience.**

- `bash tests/l0/l01-listing.sh` : parcours du canal et de « Tendances » par alice, avec `Fields=MediaSources,Path`.
- `bash tests/l0/l05-images.sh` : création de 20 éléments neufs dans « Récents », puis lecture du journal des
  fournisseurs.
- `bash tests/l0/l01-playbackinfo.sh f616ce4b60d887639b5da5cc1338cef7` : `PlaybackInfo` en POST avec un profil
  h264, en POST avec un profil sans h264, puis en GET.

**Résultat brut.**

- Listage : 20 éléments, `LocationType=Remote`, `Path=null`. `MediaSources` contient une seule source
  `{"Type":"Placeholder","Protocol":"File","Path":null,"DP":true,"DS":true,"TC":true}` (valeurs normalisées par le
  serveur). Le journal ne contient **aucune** ligne `L0-CALLBACK` pendant les listages (2 dossiers, 40 éléments), et
  les seules requêtes Odysee sont `claim_search` (`L0-ODYSEE-HTTP ... rpc="claim_search"`).
- `PlaybackInfo` POST, profil h264 :
  `{"ErrorCode":null,"N":1,"Ids":["f616ce4b60d887639b5da5cc1338cef7"],"Protocol":"Http","Path":null,"IsRemote":false,"DP":false,"DS":true,"TC":false,"TUrl":null,"Hdrs":{},"Codecs":["h264","aac"]}`.
- Profil sans h264 : `ErrorCode=NoCompatibleStream`, une source, `TranscodingUrl=null`. Le serveur avait construit une
  `TranscodingUrl` avant le filtre (`before=... TC=True turl=SET`) ; le filtre l'a effacée.
- Le rappel n'a été appelé qu'**une fois** (`L0-CALLBACK #1`, sur `POST /Items/.../PlaybackInfo`). Les `PlaybackInfo`
  suivants et la requête de flux ont réutilisé le cache de 5 min de `ChannelManager`.
- La requête de flux qui suit a reçu une source **intacte** : marqueur présent (`uaIsMarker=True`). La réécriture de
  la réponse (`Path=null`, en-têtes vidés) ne pollue pas le cache, car `MediaInfoHelper` clone les sources avant de
  les renvoyer (`MediaInfoHelper.cs` L114, v12.4 `83d0d0e`, sérialisation puis désérialisation).
- Fournisseurs exécutés pour 20 éléments neufs (Debug `MediaBrowser.Providers`) : `TrickplayProvider`,
  `ProbeProvider` et `L0ImageProvider`, 20 fois chacun. Aucun fichier `FFmpeg.*.log`, aucun processus `ffprobe`.
- Bouton Lecture : visible sur la page de détail du Web (Chromium et Firefox, `play button visible: true`). La lecture
  démarre (voir L0.2).

**Verdict : CONFIRMÉ.**

**Impact sur les ADR.**

- ADR-003 §2 est retenu.
- Mettre `IsRemote=false` **dans la source dynamique elle-même**, et pas seulement dans la réponse. Vu le code,
  `MediaInfoHelper.cs` L307 (v12.4) annule la lecture directe d'une source `IsRemote` pour un utilisateur ayant
  `ForceRemoteSourceTranscoding` (déduit, non testé). L'adresse loopback n'est pas une source Internet.
- Documenter que `Fields=MediaSources` renvoie une source `Placeholder` (`Protocol=File`, `Path=null`). Un client qui
  lirait les sources hors de `PlaybackInfo` ne peut rien en faire ; c'est à vérifier sur Android et Android TV.
- Le rappel est aussi appelé par la **route de flux** quand le cache de 5 min a expiré. Exemple :
  `L0-CALLBACK #2 ... request="GET" "/Videos/.../stream.mp4" client="Jellyfin Web"`, 12 min après le premier appel.
  Dans le journal, `L0-GUARD` précède ce rappel. La règle de réservation (« `StreamGuardFilter` crée la réservation »)
  fonctionne donc dans l'ordre voulu.

## L0.2 — Orientation vers le relais (`SupportsDirectPlay=false`, `SupportsDirectStream=true`, `IsRemote=false`, `Path=null`)

**Hypothèse.** jellyfin-web demande `/Videos/{id}/stream.mp4?Static=true` ; un saut après plus de 11 min reçoit 206.

**Expérience.** Playwright pilote l'interface réelle de Jellyfin : connexion d'alice par le formulaire, page de détail
(8 s d'attente), clic sur Lecture. Le script relève les requêtes et réponses
(`bash tests/l0/web.sh <moteur> f616ce4b60d887639b5da5cc1338cef7 [attente] [cible]`).

- Chromium (Chrome for Testing 1254) : lecture simple, puis lecture, pause de **690 s** et saut à 3 000 s.
- Firefox (Playwright `firefox-1490`) : lecture simple.

**Résultat brut (Chromium, saut tardif).**

```
16.0s [play]  REQ POST /Items/f616…/PlaybackInfo body: AutoOpenLiveStream=true StartTimeTicks=0 profileHasMp4H264=true
16.3s [play]  REQ GET  /Videos/f616…/stream.mp4?Static=true&mediaSourceId=f616…&deviceId=…&ApiKey=*** Range=bytes=0-
      [play]  RES 206  Content-Range=bytes 0-2259356876/2259356877
35.9s [play]  video state: readyState=4 paused=false t=19.13 dur=6026.2 err=null
      [paused] (690 s)
726.1s [seek] REQ GET  /Videos/f616…/stream.mp4?Static=true&…&ApiKey=*** Range=bytes=1145012224-
727.7s [seek] RES 206  Content-Range=bytes 1145012224-2259356876/2259356877
747.8s [seek] video state: readyState=4 paused=false t=3019.9 err=null
```

Côté serveur, au moment du saut (2026-11-20 09:02:26), le premier signe datait de 08:48:28 :

- `L0-GUARD ... client="Jellyfin Web" range="bytes=1145012224-"`, puis `AuthorizeAsync succeeded=True` ;
- `L0-CALLBACK #2`, puis `L0-RELAY ... uaIsMarker=True permit=True` ;
- `HEAD odysee.com/$/rss/media/... -> 302` (nouvelle résolution) ;
- `L0-GUARD done status=206`.

**Autres relevés.**

- Firefox : même séquence. Reprise à la position Jellyfin (`StartTimeTicks=30198111270`), puis requête
  `Range=bytes=1151107072-` → 206, `t=3019.8`.
- **Page de détail sans lecture : aucun `PlaybackInfo`** sur le Web (0 requête dans la phase « detail », 3 essais).
  Cela répond à Q11 pour le Web.
- Aucune requête HLS, `master.m3u8`, sous-titres ou trickplay n'a été émise par le Web pour cet élément.
- La session est déclarée en `DirectStream` (web: `playMethod = SupportsDirectPlay ? 'DirectPlay' : 'DirectStream'`).
  Le tableau de bord affiche donc « DirectStream ». Il s'agit pourtant d'un relais d'octets, sans remux.
- **Correction d'un fait admis** : Chrome for Testing 1254 **décode le H.264**.
  - `bash tests/l0/codec.sh` renvoie `canPlayType('video/mp4; codecs="avc1.42E01E, mp4a.40.2"') = "probably"` et
    `MediaSource.isTypeSupported(avc1) = true`.
  - La vidéo a réellement avancé (`t` de 19 s, puis 3 019 s).
  - La falsification de `canPlayType` prévue pour ces essais était donc inutile. Elle est conservée sous le nom de
    moteur `chromium-spoof`.
- Requête de flux anonyme (sans `ApiKey`) → **401**. `stream.mp4` sans `static` → **403**. `master.m3u8` → **403**.

**Erreurs explicites sur le Web.** `bash tests/l0/web-errors.sh …` force chaque code pour le claim par
`L0ForceErrors`. Textes affichés par jellyfin-web 12.4 (interface en français) :

| Code | Texte affiché |
|---|---|
| `NotAllowed` | « Erreur de lecture — La lecture de ce média n'est pas autorisée. » |
| `RateLimitExceeded` | « Erreur de lecture — Ce média ne peut pas être lu à cause de la limite de débit. » |
| `NoCompatibleStream` | « Erreur de lecture — Ce client n'est pas compatible avec le média et le serveur n'envoie pas de format compatible. » |

Dans les trois cas, un **second** dialogue générique suit : « Il y a eu une erreur lors de l'exécution de la requête.
Veuillez réessayer plus tard. » Aucune requête de flux n'est émise.

**Verdict : CONFIRMÉ pour le Web** (Chromium et Firefox), y compris le saut après expiration de l'URL signée.
Android et Android TV : **NON TESTÉ**, voir la liste de vérifications pour l'humain.

**Impact sur les ADR.**

- ADR-003 §1 est retenu.
- Le filtre doit décider de l'éligibilité d'après la valeur `SupportsDirectPlay` **calculée par le serveur**, avant de
  la réécrire. Sinon, toutes les réponses deviennent `NoCompatibleStream`.
- Documenter « DirectStream » dans le tableau de bord.
- Corriger le fait sur Chromium et le H.264.
- ADR-003 §7 : les textes ci-dessus sont désormais vérifiés pour le Web, et le second dialogue générique doit être
  documenté.

## L0.3 — `IAuthorizationService` + politique par défaut appelés depuis un filtre

**Expérience.** `bash tests/l0/l03-authz.sh` avec un second utilisateur standard, `bob`. Son mot de passe est tiré au
hasard et conservé dans `/tmp/l0-bob.env` (0600). Pour chaque cas, le script envoie une requête Range `static` avec
l'`ApiKey` de bob, puis appelle un point `[Authorize]` natif pour comparaison. La politique est obtenue par
`IAuthorizationPolicyProvider.GetDefaultPolicyAsync()`, puis évaluée par `IAuthorizationService.AuthorizeAsync(User, policy)`.

| Cas | Flux Odysee (filtre) | Point `[Authorize]` natif | Journal |
|---|---|---|---|
| Normal (passerelle Docker 172.25.0.1 = réseau local) | 206 | 200 | `succeeded=True` |
| Clé API d'administration (sans utilisateur) | **401** | — | `userId="00000000000000000000000000000000" isApiKey="True"` puis `DENY 401 no-user` |
| Planning parental hors plage (fenêtre 10 h-11 h à 8 h) | **403** | 403 | `succeeded=False`, `DENY 403 default-policy` |
| Planning effacé | 206 | 200 | — |
| `EnableRemoteAccess=false`, IP dans le réseau local | 206 | 200 | `inLocalNetwork=True` |
| `EnableRemoteAccess=false`, `LocalNetworkSubnets=["10.99.0.0/24"]` (la passerelle devient distante) | **403** | 403 | `inLocalNetwork=False succeeded=False` |
| Accès distant réactivé, toujours hors réseau local | 206 | 200 | — |
| Canal non autorisé (`EnableAllChannels=false`) | **403** | 200 | `DENY 403 not-visible` (`IsVisibleStandalone`) |
| Requête anonyme (L0.2) | **401** | — | `authenticated=False` |

- `HttpContext.User` est bien renseigné sur l'action anonyme `GetVideoStream` quand l'`ApiKey` est dans l'URL
  (`authenticated=True userId=...`).
- Le changement de `LocalNetworkSubnets` s'applique **sans redémarrage**. Il a été remis à `[]` après l'essai.

**Verdict : CONFIRMÉ.**

**Impact sur les ADR.**

- ADR-003 §3a :
  - remplacer « claim `Jellyfin-UserId` non vide » par « **Guid non vide** » : une clé API porte la valeur
    `000…0` ;
  - un échec de `context.Fail()` ne renseigne **aucune** `FailedRequirements`. Pour journaliser la raison précise
    (accès distant ou planning), le filtre doit la recalculer lui-même ;
  - le repli « réimplémentation » est inutile.

## L0.4 — Marqueur User-Agent transmis par le relais natif

**Résultat brut.**

```
L0-RELAY "GET" claim=8cf5… remote="127.0.0.1" local="127.0.0.1" loopback=True self=True host="127.0.0.1:8096"
         uaIsMarker=True uaLen=64 forwarded=[""] permit=True range="bytes=0-1023"
```

Le marqueur est reçu à chaque requête (plus de 10 occurrences, dont celles émises par Jellyfin Web via le relais). Le
relais a suivi la 302, et le CDN a répondu 206 alors que l'User-Agent était le marqueur aléatoire.

**Verdict : CONFIRMÉ.**

**Impact sur les ADR.**

- Le client HTTP du relais conserve l'en-tête User-Agent quand il suit la redirection. C'est déduit du comportement
  de .NET : seule l'autorisation est retirée. Le 206 du CDN est observé, mais l'en-tête n'a pas été capturé côté CDN.
  **Odysee voit donc le marqueur.** Ce n'est pas grave, puisqu'il change à chaque démarrage et ne sert qu'à la boucle
  locale, mais l'ADR-003 §3b doit le mentionner.
- Le CDN accepte un User-Agent arbitraire, ce qui est **observé**.

## L0.5 — `IDynamicImageProvider` + `IDisableMediaSourceDisplay`

**Résultat brut (`bash tests/l0/l05-images.sh`).**

- 20 éléments neufs : `L0ImageProvider` est appelé pour chacun pendant le rafraîchissement de création. Après 25 s,
  20 éléments sur 20 ont `ImageTags.Primary`.
- `GET /Items/{id}/Images/Primary` → 200 `image/jpeg`. La copie permanente de Jellyfin est enregistrée sous
  `/config/data/metadata/channels/<canal>/<élément>/poster.jpg`.
- Fournisseurs exécutés : `TrickplayProvider`, `ProbeProvider` et `L0ImageProvider`. **Aucun fournisseur tiers**
  (TMDb, OMDb, MusicBrainz, AudioDB : aucune ligne de journal), alors que ces plugins sont actifs.
- DTO : `EnableMediaSourceDisplay=false`.
- Redimensionneur : `https://thumbnails.odycdn.com/optimize/s:390:220/quality:85/plain/<url>` → 200 `image/webp`
  (6 à 54 Kio) pour des miniatures hébergées sur `thumbs.odycdn.com` et `thumbnails.lbry.com`. Cela répond en partie
  à Q6. L'hôte de redirection éventuel et le comportement sur une URL hostile n'ont pas été testés.

**Verdict : CONFIRMÉ.** La voie principale de l'ADR-005 §1 est retenue ; le point d'image loopback de repli est
inutile.

## L0.6 — Conservation : suppression, puis recréation sous un dossier sans parent avec suffixe de génération

**Expérience (`bash tests/l0/l06-retention.sh`).**

1. Alice a une reprise sur `f616…` à 3 019,8 s, issue de la lecture Web de L0.2. Le registre a été alimenté par
   `UserDataSaved` (`reason=PlaybackProgress ... keep=True`, `registry += 8cf5…`). L'élément est enfant de
   « Tendances » et figure dans `/UserItems/Resume` (index 0).
2. Le claim est exclu de « Tendances » (`L0ExcludeClaimIds`), puis `DataVersion` est incrémentée et « Tendances » est
   relistée par alice. Il s'agit donc du **vrai chemin de purge** `deadIds`.
3. Seconde suppression à 21:06, **4 min après la première**, par `/Odysee/L0/Delete` : même appel que la purge
   (`DeleteItem(item, {DeleteFileLocation=false}, parent, false)`).
4. Ont suivi l'analyse de la médiathèque (dont la post-tâche `CleanDatabaseScheduledTask`), « Actualiser les
   chaînes » et un redémarrage complet (`down`/`up`).

**Résultat brut.**

| Contrôle | Résultat |
|---|---|
| Purge réelle | `Removing item ... Id: f616ce4b-…`, puis `L0-RETENTION ItemRemoved ... oldParent=00000000-…` (le `ParentId` est déjà effacé dans l'événement) |
| Recréation (5 s d'anti-rebond) | `refresh(ItemRemoved) gen=1 children=1 ids=[f616ce4b…]` |
| Même Id | **oui** (`f616ce4b60d887639b5da5cc1338cef7`), `ParentId=66830cf9…` (dossier `retention`) |
| Reprise rattachée (Q10) | **oui** : `PlaybackPositionTicks=30198111270` après le rafraîchissement. Firefox reprend à 3 019,8 s |
| Présent dans `/UserItems/Resume` | **NON** : `[]`, alors que l'index était 0 avant la purge. Absent aussi de `/Items?Recursive=true&Filters=IsResumable` et de `/Items?Recursive=true&IncludeItemTypes=Video` (40 vidéos renvoyées, sans celle-ci). Visible seulement par son Id (`/Items?ids=`, `/Users/{id}/Items/{id}`) |
| Seconde recréation en moins de 3 h | **oui** : `folder "retention:2" -> 1 items`, `gen=2`. Le suffixe de génération contourne bien le cache de 3 h. Le contrôle sans suffixe n'a pas été rejoué (comportement du cache déduit du code, ADR-002) |
| `CleanDatabaseScheduledTask` | dossier et enfant intacts |
| « Actualiser les chaînes » | intacts |
| Redémarrage | intacts ; registre rechargé (`Generation=1`, 2 claims) |

**Cause de l'absence dans « Reprendre »** (lue dans la base, copie de `jellyfin.db` analysée par
`tests/l0/dbinspect.py`) :

- élément recréé : `TopParentId = NULL`, `AncestorIds = [dossier retention]` ;
- dossier « Tendances » : `TopParentId = canal`, `AncestorIds = [canal]`.

`GetTopParent()` cherche le premier parent `IsTopParent`, c'est-à-dire `Channel`, `BasePluginFolder`… (`BaseItem.cs`
L770-794, L2948-2956). Une chaîne de parents sans canal donne donc `NULL`. Or toute requête utilisateur récursive sans
`ParentId` ni `ItemIds`, comme « Reprendre » ou les rangées d'accueil, reçoit
`TopParentIds = vues de l'utilisateur` (`LibraryManager.AddUserToQuery` L2097-2120). L'élément est exclu.

Le même essai a été fait sur un élément de **dossier de recherche** (`cf1b…`, `TopParentId = NULL` en base), avec
une reprise posée par `POST /UserItems/{id}/UserData` : il est absent de `/UserItems/Resume`.

Contrôle par le **même** chemin d'écriture, sur un élément de « Tendances » (`c40af2b1…`) : il **apparaît** dans
`/UserItems/Resume`. L'écart vient donc bien du parent, et non du chemin d'écriture. **Toute vidéo regardée depuis la
recherche globale n'apparaît donc pas dans « Reprendre »**, prototype compris.

Les deux reprises factices ont été remises à 0 après l'essai.

**Verdict : INFIRMÉ** sur le critère « présence dans `/UserItems/Resume` ». Le reste du mécanisme est confirmé.

**Impact sur les ADR : arbitrage humain requis** (ADR-002 §3, §3 bis et §7). Options relevées. Seule l'option A
s'appuie sur un comportement déjà observé ; les options C et D n'ont **pas** été testées.

- **A.** Dossier « En cours » **visible** à la racine du canal, enfant du canal et renvoyé par le listage de la racine.
  - Ses enfants auraient `TopParentId = canal`, comme ceux de « Tendances », et apparaîtraient dans « Reprendre ».
  - Le dossier est partagé : Bob voit ce qu'Alice a commencé. C'est la fuite déjà identifiée par l'ADR-002.
- **B.** Accepter la limite : la reprise fonctionne quand on rouvre la vidéo (position conservée), mais les éléments
  conservés ou trouvés par la recherche n'apparaissent pas dans « Reprendre ». Il faut le documenter.
- **C.** Playlist Jellyfin par utilisateur, « Odysee — En cours » (`IPlaylistManager`, visible de son seul
  propriétaire). Les éléments d'une playlist sont lus par Id, ce qui contournerait le filtre `TopParentIds`
  (déduit, **NON VÉRIFIÉ**). Il faudrait un nouveau prototype, à rapprocher de L10 / L5-0.
- **D.** Matérialiser la recherche et la conservation **sous** un dossier enfant du canal. Les éléments retrouveraient
  `TopParentId = canal`. Mais ce dossier doit être renvoyé par la racine (sinon `deadIds` le supprime avec ses
  enfants), ce qui revient à l'option A.

## L0.7 — `AddHostedService` depuis le registrateur

`L0-HOSTED StartAsync called` est relevé à chaque démarrage (4 démarrages), juste après `Main: Kestrel is listening`.
`StopAsync` est appelé à l'arrêt (`L0-HOSTED StopAsync called`). Les abonnements aux événements posés dans
`StartAsync` fonctionnent (L0.6). **Verdict : CONFIRMÉ.**

## L0.8 — Data Protection dans l'image LinuxServer 12.4

```
L0-DP DataProtectionProvider.Create OK: roundtrip=True crossUserPurpose="refused (good)"
      keyDir="/config/data/data/odysee-l0/keys" dirMode="755"
      files=["key-2e1ef502-….xml mode=600 encrypted=False"] runtime="10.0.0.0"
```

**Verdict : CONFIRMÉ.**

**Impact sur ADR-004.**

- Le chiffrement par *purpose* propre à l'utilisateur fonctionne : un autre *purpose* est refusé.
- Le **fichier de clé maîtresse est en clair** (`encrypted=False`, aucun chiffreur XML configuré). Le framework l'a
  créé en 0600, mais le dossier est en 0755 (umask). Quiconque lit `DataPath/odysee/keys` peut donc tout déchiffrer.
  La protection ne vaut que contre la copie d'un fichier de secrets **sans** le trousseau. À écrire tel quel, et à
  compléter par un `chmod 0700` du dossier.
- **`IApplicationPaths.DataPath` vaut `/config/data/data` dans cette image**, et non `/config/data`, qui est
  `ProgramDataPath`. `docker/test/README.md` et les ADR qui citent `DataPath/odysee/...` doivent le préciser.
  Aucun chemin ne doit jamais être supposé.

## L0.9 — Cause du premier appel de recherche presque vide

**Expérience.** `bash tests/l0/l09-search.sh <terme> [délai]` et `bash tests/l0/l09-visibility.sh <terme>`, avec un
terme neuf à chaque fois.

**Résultat brut, première cause : abandon du client.** Avec `curl --max-time 0.5` (terme « herboristerie ») :

```
20:58:14.292 L0-SEARCH #7 start ... alreadyCancelled=False
20:58:14.292 L0-SEARCH #7 inflight "CREATED" / materialize start
20:58:14.706 L0-ODYSEE-HTTP GET lighthouse.odysee.tv/search -> 200
20:58:14.785 L0-SEARCH #7 wait aborted by OperationCanceledException after 492 ms
20:58:14.785 Search provider "Odysee" failed for term "herboristerie"        (Warning de SearchManager -> liste vide)
20:58:15.118 L0-ODYSEE-HTTP claim_search -> 200
20:58:15.727 L0-SEARCH materialize end ... total 1434 ms                       (la matérialisation continue)
20:58:15.833 L0-SEARCH #8 inflight "CREATED" ...                               (le finally du prototype a retiré l'entrée)
20:58:15.836 L0-SEARCH #8 return 20 ids after 3 ms                             (cache de 3 h du dossier)
```

**Seconde cause, sans abandon.** Les éléments neufs restent invisibles tant que leur rafraîchissement de création
n'est pas fait.

- Termes « apiculture », « fromagerie » et « boulangerie » : le fournisseur renvoie **20 Id** dès le premier appel
  (`return 20 ids after 1365–2097 ms`, `Provider "Odysee" returned 20 candidates`). Pourtant, `/Items` ne montre que
  **1 à 3** éléments.
- Par la suite : 5, puis 7, 9, 18 et enfin 20 éléments, en 6 à 20 s, au rythme du rafraîchissement de création
  (images posées au même rythme).
- Les 20 éléments sont pourtant en base dès le premier appel : 20 enfants par `ParentId`, avec la clé
  d'administration. Ils sont aussi visibles par alice avec `ParentId=<dossier>` et par
  `/Users/{alice}/Items/{id}`.
- Seule la requête utilisateur `/Items?ids=…`, depuis la racine de l'utilisateur (celle de la recherche), les masque
  avant le rafraîchissement. La colonne ou le prédicat exact n'a pas été identifié : **NON VÉRIFIÉ** (la copie de la
  base ne contenait pas l'état intermédiaire).

**Verdict : phénomène EXPLIQUÉ** par deux causes mesurées :

1. l'annulation de la requête HTTP interrompt l'attente du fournisseur (OCE avalée par `SearchManager`, donc liste
   vide) ;
2. même sans annulation, les éléments créés ne sont visibles dans la requête de recherche qu'après leur
   rafraîchissement de création, d'où 1 à 3 éléments sur 20 au premier appel.

**Impact sur ADR-002 §8.**

- L'attente bornée de 6 s doit aussi couvrir le **rafraîchissement** des éléments renvoyés. Par exemple : rafraîchir
  soi-même les éléments créés (images comprises) avant de rendre la main, ou au moins les mettre en file en priorité
  haute. Sinon, le premier appel restera presque vide même dans les 6 s. Le mécanisme exact est à valider au lot L5.
- Défaut du prototype à ne pas reproduire : le `finally` retire l'entrée « en vol » alors que la matérialisation
  continue.
- Le Warning `Search provider "Odysee" failed` est normal en cas d'abandon du client et ne doit pas être compté comme
  une erreur.

## L0.10 — Adresse loopback quand des interfaces précises sont configurées

**Expérience.** `bash tests/l0/l10-bind.sh '["172.25.0.2"]'` : `LocalNetworkAddresses` réduit à l'adresse eth0 du
conteneur, puis redémarrage. Ensuite `l01-playbackinfo.sh`, puis restauration à `["::"]` et redémarrage.

**Résultat brut.**

- `Kestrel is listening on "172.25.0.2"`.
- Depuis le conteneur : `127.0.0.1:8096` → connexion refusée (code 000), alors que `172.25.0.2:8096` → 200. Une
  adresse `127.0.0.1` en dur, comme dans le prototype de phase 0, **échoue** dans ce cas.
- `L0-RELAYADDR binds=["172.25.0.2"] rule="first-bind" -> "http://172.25.0.2:8096"`.
- `L0-RELAY remote="172.25.0.2" local="172.25.0.2" loopback=False self=True host="172.25.0.2:8096" uaIsMarker=True permit=True`,
  puis RSS 302 et **206**.
- Configuration par défaut (`::`) : `rule="any-interface" -> "http://127.0.0.1:8096"`.

**Verdict : CONFIRMÉ.** L'algorithme de l'ADR-003 §4, avec le contrôle « connexion du serveur à lui-même », fonctionne.
Le cas « HTTPS seul » n'a **pas** été testé.

**Impact sur ADR-003 §3b.** Avec `network_mode: host`, un proxy inverse du même hôte se connecte lui aussi de l'IP de
l'hôte vers l'IP de l'hôte, donc `self=True`. Le contrôle « connexion locale » ne le distingue pas : la protection
repose alors sur le marqueur, le permis et l'absence d'en-têtes de transfert. C'est à écrire, et à vérifier sur le
NAS (V10).

## Corrections d'ADR nécessaires

1. **ADR-002 §3 et §3 bis (conservation)** : le point d'accès « Reprendre » ne fonctionne pas pour un élément sous un
   dossier sans parent (`TopParentId = NULL`, filtre `TopParentIds` de `AddUserToQuery`). **Arbitrage humain** entre
   les options A, B, C et D (L0.6). Les autres affirmations sont confirmées : même Id, rattachement des UserData (Q10),
   suffixe de génération, survie au nettoyage et au redémarrage.
2. **ADR-002 §7 (recherche)** : les éléments regardés depuis la recherche n'apparaissent pas dans « Reprendre » (même
   cause). À documenter, ou à traiter avec la décision du point 1.
3. **ADR-002 §8** : l'attente bornée doit couvrir le rafraîchissement de création des éléments renvoyés (L0.9,
   seconde cause). Ne pas retirer l'entrée « en vol » dans le `finally`.
4. **ADR-003 §1** :
   - éligibilité d'après la valeur `SupportsDirectPlay` du serveur, avant réécriture ;
   - « DirectStream » affiché dans le tableau de bord ;
   - comportement Web vérifié (Chromium, Firefox) ;
   - corriger le fait « Chromium sans H.264 » : Chrome for Testing 1254 décode le H.264.
5. **ADR-003 §2** :
   - `IsRemote=false` dans la source dynamique ;
   - source `Placeholder` (`Protocol=File`) visible par `Fields=MediaSources` ;
   - rappel aussi appelé par la route de flux après expiration du cache de 5 min (le filtre passe avant : ordre
     correct) ;
   - le passage du modèle statique au modèle dynamique exige que les sources statiques déjà enregistrées soient
     effacées. C'est **déduit** de `ChannelManager.cs` L1171-1182 (réécriture seulement si `isNew` ou `forceUpdate`) ;
     l'état mixte n'a pas été testé, la base ayant été remise à zéro avant L0.1.
6. **ADR-003 §3a** :
   - « Guid utilisateur non vide » (une clé API porte `Jellyfin-UserId = 000…0`) ;
   - `FailedRequirements` vide sur échec : raison à recalculer pour le journal ;
   - repli « réimplémentation » abandonné.
7. **ADR-003 §3b** :
   - le marqueur User-Agent suit la 302 jusqu'au CDN Odysee ;
   - le contrôle « connexion du serveur à lui-même » ne distingue pas un proxy du même hôte en mode réseau hôte.
8. **ADR-003 §4** : vérifié avec une interface précise ; HTTPS seul non testé.
9. **ADR-003 §7** : textes Web vérifiés (en français), suivis d'un second dialogue générique. Android et Android TV
   restent NON VÉRIFIÉS.
10. **ADR-004** :
    - Data Protection disponible ;
    - clé maîtresse non chiffrée sur disque (0600, dossier 0755) : documenter la portée réelle du chiffrement et
      imposer `chmod 0700` ;
    - `DataPath` = `/config/data/data` dans l'image LinuxServer.
11. **ADR-005 §1** : voie principale confirmée, aucun fournisseur tiers, pas de ffprobe ; le redimensionneur Odysee
    répond en `image/webp`. Le repli loopback devient inutile.
12. **ADR-001** : `AddHostedService` confirmé.
13. **`docker/test/README.md`** : après une remise à zéro, il faut un second `down`/`up` pour que le montage imbriqué
    du plugin apparaisse (constaté le 2026-11-20). `DataPath` réel : `/config/data/data`.

## Liste de vérifications pour l'humain (Android, Android TV)

### Préparation (orchestrateur)

Les scripts sont dans le worktree
`/Users/jean/Documents/projets/mon-github/jellyfin-plugin-odysee/.claude/worktrees/agent-a3bcc8043f395d697`, appelé
`$WT` ci-dessous ; ce worktree peut disparaître après fusion. Au 2026-11-22, le conteneur exécute déjà la DLL L0
(montée depuis `artifacts/plugin/` du dépôt principal).

1. Si une autre version a été chargée entre-temps : `bash $WT/tests/l0/deploy.sh`.
2. Rendre le serveur joignable. Le conteneur n'écoute que sur `127.0.0.1:8096`.
   - Sans modifier le compose : appareil en USB, puis `adb reverse tcp:8096 tcp:8096`, et serveur
     `http://127.0.0.1:8096` dans l'application. Par ADB réseau (`adb connect`), `adb reverse` est **NON VÉRIFIÉ**.
   - Sinon, publier le port sur le réseau local, ce qui modifie `docker/test/compose.yml` et demande l'accord de
     l'orchestrateur.
3. Suivre le journal pendant les essais :
   `docker exec odysee-jellyfin-test sh -c 'tail -f $(ls -t /config/log/log_*.log | head -1)' | grep -E "L0-(PLAYBACKINFO|CALLBACK|GUARD|RELAY)|blocked-route"`.
4. Vidéos de test :
   - pour H3 à H6, une vidéo **longue (plus de 30 min) de « Tendances » ou de « Récents »**, par exemple
     `c40af2b1919f2a80ecea40c9c61c5064` (25 min) ou une plus longue, si elle est toujours listée ;
   - `f616ce4b60d887639b5da5cc1338cef7` (100 min) se trouve désormais sous le dossier `retention`. Elle n'apparaîtra
     **jamais** dans « Reprendre » (L0.6) : ne l'utiliser que pour H10.
   - **Au plus 2 vidéos différentes par tranche de 2 minutes.**

### Pour chaque lecteur

Lecteurs à tester :

- Android : lecteur intégré (ExoPlayer) **et** lecteur Web (réglage « Lecteur vidéo » de l'application ; nom exact du
  menu NON VÉRIFIÉ) ;
- Android TV : nouveau lecteur **et** ancien lecteur, si l'option existe en 0.20.x (NON VÉRIFIÉ).

| # | Action | À noter |
|---|---|---|
| H1 | Se connecter avec alice, ouvrir Odysee, puis « Tendances » | Les miniatures s'affichent-elles ? Le bouton Lecture est-il présent ? |
| H2 | Ouvrir la **page de détail** d'une vidéo, attendre 10 s **sans** lire | Une ligne `L0-CALLBACK` ou `L0-PLAYBACKINFO` apparaît-elle ? (Q11, règle de réservation) |
| H3 | Lancer la lecture | Ligne `L0-PLAYBACKINFO client="<nom du client>"` (valeurs avant et après) ; puis `L0-GUARD "GET" ... range=...` (relais natif `stream?static=true`) **ou** son absence ; toute ligne `blocked-route` (tentative de HLS ou de remux) ; dans Tableau de bord → Activité, la méthode affichée (DirectPlay, DirectStream ou Transcode) |
| H4 | La vidéo démarre-t-elle ? Le son est-il présent ? | Message d'erreur exact, s'il y en a un (photo) |
| H5 | Mettre en pause **plus de 11 min**, puis sauter au-delà de 30 min | `L0-GUARD ... range="bytes=<grand>-"` puis `status=206` ; la lecture reprend-elle ? |
| H6 | Arrêter vers 30 %, revenir à l'accueil | La vidéo (de « Tendances » ou de « Récents ») est-elle dans « Reprendre » ? La reprise repart-elle de la bonne position ? |
| H7 | Erreurs : `bash $WT/tests/l0/setconf.sh '.L0ForceErrors="<claim>=NotAllowed"'`, puis Lecture ; refaire avec `RateLimitExceeded` et `NoCompatibleStream`, puis remettre `""` | Texte exact affiché (photo) ; l'application reste-t-elle utilisable ? |
| H8 | Uniquement si H3 ou H4 échoue : `bash $WT/tests/l0/setconf.sh '.L0PlaybackMode="PathApiKey"'`, puis refaire H3 à H5, et remettre `"Flags"` | Le repli de l'ADR-003 §1 (`Path` = relais natif avec `ApiKey`) fonctionne-t-il sur ce lecteur ? |
| H9 | Lire un résultat de la recherche globale | Lecture possible ? Présent dans « Reprendre » après arrêt ? (absence attendue, voir L0.6) |
| H10 | Lire `f616…` (élément conservé, trouvé par la recherche « Mike Wood ») | La lecture reprend-elle à environ 50 min, position enregistrée par Jellyfin ? L'élément reste-t-il absent de « Reprendre » (attendu) ? |

### À rapporter

Pour chaque lecteur : version de l'application, puis résultat de H1 à H10 avec les lignes de journal correspondantes,
en masquant tout `ApiKey`.

## Points non couverts

- Android, Android TV et ExoPlayer : humain (liste ci-dessus).
- WebKit (Safari) : non joué.
- HTTPS seul (ADR-003 §4) : non testé.
- Prédicat SQL exact qui masque les éléments non rafraîchis (L0.9) : NON VÉRIFIÉ.
- Options C et D de L0.6 : non prototypées.
- Contrôle « sans suffixe de génération » (cache de 3 h) : déduit du code, non rejoué.
