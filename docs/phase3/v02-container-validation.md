# Validation en conteneur de la v0.2.0 (canaux privés, `ody:`, Abonnements)

Date : 2026-11-24 (22:25) au 2026-11-25 (07:55), Europe/Paris. Branche `feat/v0.2-private-channels`, HEAD `adad904`.
Environnement : `docker/test` (Jellyfin 12.4.0, image `12.4ubu2604-ls60`, arm64). ZIP de dev
`CI=true VERSION=0.2.0 scripts/package.sh` → `artifacts/package/odysee_0.2.0.0.zip` (SHA-256 `bf6fa18c…`), décompressé
dans `config/data/plugins/Odysee_0.2.0.0` (dossier 0755, fichiers 0644). Le dossier `Odysee_0.1.0.0` a été retiré
(copie locale hors dépôt). `PLUGIN_DIR=odysee-dev` dans `docker/test/.env` : le montage de dev est ignoré par Jellyfin.
**État final : v0.2.0.0 installée et `Active`, utilisateurs admin, alice et bob.**

**Mise à jour du 2026-11-25 (07:57-08:00) : D1 corrigé par `69b0ca4`, revalidé en conteneur (scénarios 1, 2 et 5
pour le canal, voir « Revalidation après le correctif D1 »). La v0.2.0.0 issue de `69b0ca4` reste installée et
`Active`.**

Appels Odysee : 4 vidéos distinctes au total, une par utilisateur et par fenêtre de 120 s (budget du plugin, voir 3).
Aucun flux lu au-delà de `Range: bytes=0-1`. Ni mot de passe ni jeton ne figure ici. Les Id sont tronqués.

## Synthèse

| # | Scénario | Verdict |
|---|---|---|
| 1 | Migration v0.1.0 et démarrage | Migration : RÉUSSI. Canal visible : ÉCHEC (D1) le 24, **RÉUSSI après `69b0ca4`** (revalidation) |
| 2 | Affectation au premier accès, « Actualiser les chaînes », suppression | Affectation, tâche et purge : RÉUSSI. Canal visible et ouvrable : **RÉUSSI après `69b0ca4`** |
| 3 | Historique et reprise | RÉUSSI (une limite de l'hôte sur les vidéos courtes) |
| 4 | Recherche `ody:`, Chaînes trouvées, cœur et Abonnements | RÉUSSI |
| 5 | Isolation bob et admin contre les Id d'alice | RÉUSSI (canal lui-même : **RÉUSSI après `69b0ca4`**, 200 au propriétaire, 404 identique à un Id inconnu pour les autres) ; `/Sessions` M2 : RÉUSSI (admin, clé API) ; bob avec contrôle à distance : non concluant |
| 6 | E1, clé `slots` illisible | RÉUSSI (échec fermé, puis retour à l'identique) |
| 7 | M1, ancien `slots.json` restauré | RÉUSSI |
| 8 | `POST Odysee/Admin/Slots/Release`, page de configuration | RÉUSSI |
| 9 | Lecture, refus, latence | RÉUSSI (profil Web réel non rejoué, voir 9) |

## Défaut D1 (bloquant) : le canal privé est filtré pour son propre propriétaire

**Statut : CORRIGÉ** par `69b0ca4` (`IsOfCurrentScope` ignore l'entité canal, `item.Id == item.ChannelId` ; test de
non-régression dans `SlotReuseTests.cs`). Revalidé en conteneur le 2026-11-25, voir « Revalidation après le correctif
D1 ». Analyse d'origine conservée ci-dessous.

**Constat.** Après migration, alice, bob et admin reçoivent `{"Items":[],"TotalRecordCount":0}` sur `/Channels` et
sur `/UserViews`, même après l'affectation de leur emplacement (`Stats.PrivateChannels.AssignedSlots` = `[0,1,2]`).
Le propriétaire reçoit 404 sur `GET /Items/{son canal}` et une liste vide sur `/Items?ids={son canal}`. En revanche,
`GET /Channels/{son canal}/Items` (racine et dossiers) répond 200 avec ses éléments : le canal existe et l'hôte le
sert. **Aucun utilisateur ne voit Odysee dans l'interface.**

**Cause probable.**
- L'hôte donne à une entité `Channel` un `ChannelId` égal à son propre `Id` (`ChannelManager.cs` L490, v12.4).
  `DtoService.cs` L1673 recopie ce champ dans le DTO.
- `OdyseeItemLookup.IsForeignDto` (`src/Jellyfin.Plugin.Odysee/Catalog/OdyseeItemLookup.cs` L141-152) calcule
  `inChannel` = emplacement du canal. Il appelle ensuite `IsOfCurrentScope` (L160-180) sur l'entité du canal.
  C'est un dossier sans `ProviderIds["OdyseeChannel"]`, et son `ExternalId` n'est pas celui d'un dossier fixe : la
  fonction renvoie faux, donc l'élément est étranger pour tous, propriétaire compris.
- `IsForeign(BaseItem)` (L106-110) suit le même chemin.
- Le filtre de réponse `PrivateChannelAccessFilter.OnResultExecutionAsync` retire donc le canal des
  `QueryResult<BaseItemDto>` et rend 404 sur un `BaseItemDto` seul.
- L'étape des arguments n'est pas touchée : `IsForeignId` reconnaît directement un Id de canal par `SlotOfChannel`.
  C'est pourquoi `/Channels/{id}/Items` fonctionne.
- Introduit par `ee5a74c` (2026-11-24 22:07, défense M1 e, « portée courante »). Les vérifications en conteneur
  consignées dans l'ADR-002 §9 et §10 (commits `8fca170`, 19:42, et `5d2ff40`, 21:31) sont antérieures à ce commit.
  Elles portent sur l'isolation et ne citent pas explicitement `/Channels` pour le propriétaire.
- `grep -rn 'new Channel' tests` (hors `bin/` et `obj/`) ne trouve aucune entité `Channel` construite dans les
  tests : seulement `ChannelRegistries`, `ChannelCatalog`, etc. Les tests de `IsForeignDto`
  (`SlotReuseTests.cs` L158-159, `CreatorFolderIsolationTests.cs` L68-70) portent sur des vidéos et des dossiers,
  jamais sur le DTO du canal.

**Correction suggérée (appliquée depuis par `69b0ca4`).** Dans `IsOfCurrentScope` et `IsForeignDto`, ne pas vérifier la portée quand
l'élément est le canal lui-même (`item.Id == item.ChannelId`, ou `id == channelId`). Ajouter un test de non-régression
avec une entité `Channel` dont `ChannelId` vaut son `Id`, et refaire les vérifications 1, 2 et 5 en conteneur.

**Impact.** La sécurité n'est pas affaiblie : l'échec est fermé. La fonctionnalité, elle, est inutilisable par
l'interface, la v0.2.0 n'est pas publiable en l'état. Les scénarios suivants ont été menés en calculant l'Id du canal
de chaque emplacement comme le fait l'hôte. `GetNewItemId` (`LibraryManager.cs` L792-817) vaut
`MD5(UTF-16LE("MediaBrowser.Controller.Channels.Channel" + clé))` en Guid, avec clé = `"Channel " + nom du fournisseur`,
mise en minuscules quand `EnableCaseSensitiveItemIds` est faux. Le nom du fournisseur est lu dans `slots.json` (jamais
reproduit ici).

## 1. Migration et démarrage

- Avant : canal partagé `76d3c4…`, 42 éléments, `Odysee 0.1.0.0 Active`.
- Après redémarrage : `Loaded plugin: "Odysee" "0.2.0.0"`, `/Plugins` → `0.2.0.0 Active`.
- Journal du plugin : `Clé "slots" créée.`, puis `Migration vers les canaux Odysee privés : canal partagé v0.1.0
  supprimé (3 éléments)` (dossiers « Odysee retention », Récents, Tendances, puis le canal), puis
  `Canaux Odysee privés renommés « Odysee » : 32`.
- Aucune ligne ERR ou WRN du plugin au démarrage. Les ERR de l'hôte présentes viennent des requêtes de test, en
  404 ou 400 voulus.
- Vérifié : `retention.json` supprimé. Ancien canal et ancienne vidéo : 404. 0 vidéo en base (clé API,
  `includeItemTypes=Video`).
- Canal unique par utilisateur : **ÉCHEC (D1)**, 0 canal listé pour alice, bob et admin.

## 2. Affectation au premier accès

- `carol` créée par `POST /Users/New`. `AssignedSlots` reste `[0,1,2]` après sa création **et** après sa connexion.
- Tâche « Actualiser les chaînes » (`RefreshInternetChannels`) lancée par `POST /ScheduledTasks/Running/{id}` :
  `Completed`, `AssignedSlots` toujours `[0,1,2]`.
- Premier `GET /Channels` de carol : `AssignedSlots` = `[0,1,2,3]` (journal `emplacement 3 affecté`). La liste
  rendue est vide (D1).
- `DELETE /Users/{carol}` : dans la même seconde, `emplacement 3 libéré, purge en attente` puis
  `Emplacement 3 purgé (6 éléments) : de nouveau libre`. `AssignedSlots` = `[0,1,2]`.

## 3. Historique et reprise (alice)

| Origine | Vidéo | `PlaybackInfo` | `Range 0-1` | Position envoyée |
|---|---|---|---|---|
| Tendances | `f05c64…` | DirectStream, `TranscodingUrl` nul | 206, 2 octets, `Content-Range: bytes 0-1/416121352` | 25 % |
| `ody: linux` | `1ca441…` | idem | 206, 2 octets | 30 % |
| Récents | `1afce0…` | idem | 206, 2 octets | 10 % |
| Chaîne « Linux » (dossier de chaîne) | `898b48…` | idem | 206, 2 octets | 20 % |

- Séquence `Sessions/Playing`, puis `Playing/Progress`, puis `Playing/Stopped`, avec le jeton d'alice. Toutes en 204.
- `/UserItems/Resume` d'alice contient Récents (10 %), Recherche (30 %) et Tendances (25 %).
- La vidéo de la chaîne dure 210 s : l'hôte la marque vue (`Played=true`, position 0) au lieu de garder une reprise,
  car `MinResumeDurationSeconds=300` (`/System/Configuration`). C'est une règle de l'hôte, pas du plugin.
- Playlist « Historique Odysee » d'alice : les 4 vidéos, la plus récente d'abord, avec leur progression.
- bob et admin : `Resume` vide, aucune playlist.
- Miniatures pour alice : `Images/Primary` → 200 `image/jpeg` pour les 4 vidéos et pour le dossier de chaîne.
- Budget : la deuxième vidéo, demandée 24 s après la première, a reçu `PlaybackInfo` `RateLimitExceeded` et un flux
  429. Cause : plafond d'un nouveau claim par utilisateur et par fenêtre de 120 s (`RateLimiter.cs` L174-179,
  `RefusedUser`). Elle passe au-delà de la fenêtre. Comportement voulu.
- L'hôte accepte `Sessions/Playing` même pour un élément dont la lecture a été refusée : une progression peut ainsi
  être notée sans lecture. C'est le comportement de l'hôte.
- Remarque : une fois, `ProviderManager: Error in metadata saver` (`IOException`, `playlist.xml` d'« Historique
  Odysee » déjà ouvert). Deux écritures de la playlist se sont chevauchées. Le contenu final est correct. Non
  bloquant, à surveiller.

## 4. Recherche

- Sans préfixe : `/Items?searchTerm=linux` et `/Search/Hints?searchTerm=bitcoin news` donnent 0 résultat.
  `Catalog` et `Search` : 0 appel. `SearchPrefixMiss` passe de 0 à 2.
- `ody: linux` : 20 vidéos, toutes dans le canal d'alice. `SearchChannelsFound` 10. Appels : `Search` 2,
  `Catalog` 2.
- Recherche : « Chaînes trouvées » en tête, 10 dossiers `ChannelFolderItem`. « Chaînes » : 20 dossiers, sans
  nouvel appel.
- Cœur d'alice sur « Linux » (`POST /UserFavoriteItems/{id}`) : « Abonnements » d'alice contient 4 vidéos.
- Côté bob : « Abonnements » 0, « Chaînes » 0, favoris 0. Favoris d'alice : 1.

## 5. Isolation

Pour chaque route, on compare la réponse avec l'Id d'alice et la réponse avec un Guid aléatoire : statut, taille et
empreinte du corps, `traceId` et Id masqués. Comparaison faite avec le jeton de session de bob, puis avec celui
d'admin (jamais la clé API, qui n'est propriétaire de rien).

| Cible (Id d'alice) | Routes | bob | admin |
|---|---|---|---|
| vidéo, dossier Tendances, dossier de chaîne, playlist | `/Items/{id}` (404), `/Items?ids=` (200 vide), `/Items?parentId=` (400), `/UserItems/{id}/UserData` (404), `/Items/{id}/Images` (404) | identique | identique |
| canal | les mêmes routes | identique, mais **non probant** : le propriétaire reçoit aussi 404 (D1) | idem |
| canal / dossier | `/Channels/{canal}/Items` et `?folderId=` (400) | identique | identique |
| playlist | `/Playlists/{id}/Items` (404) | identique | identique |
| vidéo | `POST /Items/{id}/PlaybackInfo` (404), `/Videos/{id}/stream` en `Range 0-1` (404) | identique | identique |
| vidéo | `/Items/{id}/Images/Primary` | **200** (5537 octets) contre 404 | idem |

- **F4 vérifié** : `GET /Items/{id}/Images` demande une authentification (anonyme : 401). Le propriétaire reçoit 200,
  avec `Path`. bob et admin reçoivent le même 404 qu'un Id inconnu.
- Rendu `Images/Primary` : servi à qui connaît l'Id, anonyme compris (200). C'est le résidu connu de l'ADR-002 §9.
- **M2 `/Sessions`**, alice en lecture active (`Playing` + `Progress` sans `Stopped`) :
  - clé API et admin voient la session d'alice avec `NowPlayingItem` nul, `PlayState.PositionTicks` nul et
    `NowPlayingQueue` vide ;
  - alice voit son titre et sa position.
- bob avec `EnableRemoteControlOfOtherUsers` activé le temps du test (politique restaurée ensuite, vérifié
  `RC=false`) : l'hôte ne lui liste que sa propre session, car celle d'alice n'est pas pilotable (pas de WebSocket).
  **Non concluant.**
- Clé API : `/Items?recursive=true&limit=0` rend `TotalRecordCount` = 105 alors que la page complète est vide. Le
  nombre d'éléments privés reste visible sans aucun Id : résidu connu (« Total corrigé du seul nombre retiré de la
  page »). Pour bob et admin, l'hôte rend 0.

## 6. E1 : clé `slots` illisible

- Conteneur arrêté, `chmod 000` sur `DataPath/odysee/keys/slots.key` (montage), redémarrage.
- Journal : `[ERR] PluginKeyStore: Clé "slots" indisponible ("UnauthorizedAccessException")` puis
  `[ERR] UserSlotStore: Clé des canaux Odysee privés illisible (Unavailable) : canaux désactivés`. Aucun secret,
  aucun Id d'utilisateur.
- `Stats.PrivateChannels.Available=false`, emplacements conservés `[0,1,3]`. `/Odysee/Admin/Errors` reste vide :
  l'erreur n'est qu'au journal.
- bob **et** alice, sur la vidéo et le dossier d'alice et sur un Guid aléatoire : `/Items/{id}` 404 identique,
  `PlaybackInfo` 404 identique, `/Videos/{id}/stream` 404 identique, `/Channels/{canal}/Items` 400, `/Channels` 0.
  `Stream` : 0 appel Odysee.
- Aucune ligne `Clé "slots" créée`, aucune purge.
- Après restauration des droits (0600, empreinte du fichier inchangée) et redémarrage : `Available=true`, mêmes
  emplacements. Alice retrouve les mêmes Id (racine identique, vidéo `23d64b…` lisible).

## 7. M1 : ancien `slots.json` restauré

- Restauré : la copie prise juste après la migration, avant toute affectation (`Slots: []`), conteneur arrêté.
- Au premier accès d'un utilisateur après le redémarrage, le journal montre, pour chacun des emplacements 0, 1 et 2 :
  `l'emplacement libre N contient encore des lignes ; purge avant toute affectation`.
- Cet utilisateur était admin, connecté par un navigateur Firefox au même moment. Il a reçu l'emplacement 3, vide.
- Purges : 0 (11 éléments), 1 (7), 2 (7).
- bob, premier de nous deux, reçoit l'emplacement **0, l'ancien d'alice**. Racine aux nouveaux Id (`088de6…` au lieu
  de `371541…` pour Tendances), 0 vidéo. Les anciens Id d'alice (vidéos, dossiers) rendent 404 pour bob comme pour
  alice. Alice reçoit l'emplacement 1 avec une nouvelle génération.
- Conséquence voulue : alice perd ses positions de lecture. Son ancienne playlist « Historique Odysee » (vide) lui
  reste et n'est plus liée à son emplacement (`Playlist` nul dans `slots.json`) ; elle n'est visible de personne
  d'autre.

## 8. Action d'administration et page de configuration

- `POST /Odysee/Admin/Slots/Release` :
  - anonyme : 401 ;
  - alice : 403 ;
  - admin sans `Confirm` : 400 « Confirmation required. » ; admin avec une mauvaise confirmation : 400 ;
  - admin avec `{"Slot":3,"Confirm":"RELEASE_PRIVATE_CHANNEL_SLOT"}` : **204**. Cible : l'emplacement d'un
    utilisateur jetable, `dave` ;
  - admin sur un emplacement libre : 404 « No assigned private channel slot at this index. ».
- Après le 204 : journal `libéré par un administrateur`, `Purging` 1, puis `Emplacement 3 purgé` au passage de la
  maintenance suivante.
- `/web/ConfigurationPage?name=Odysee` : 200 (32 973 octets), champs `odySlots`, `odySearchOn` et `odySearchPrefix`
  présents, avec leurs libellés.
- La page n'offre pas de bouton de libération : l'action passe par l'API seule. Pas de capture d'écran.

## 9. Lecture

- `PlaybackInfo` avec le profil mp4/h264 du lot L7 : une source, `SupportsDirectStream=true`,
  `SupportsTranscoding=false`, `TranscodingUrl` nul, `Path` nul, aucun en-tête requis.
- Profil incompatible (webm/vp8) : `ErrorCode=NoCompatibleStream`, aucune source lisible ni transcodable.
- Profil Web réel (Chromium) : non rejoué, car la lecture par l'interface dépasserait `Range 0-1`. Le relais lui-même
  est vérifié par les 206 du 3.
- Matrice de refus (`.work/l7/deny.sh`, `Range 0-1`) sur une vidéo d'alice :
  - alice : `stream?static=true` et `stream.mp4?static=true` en 206, `HEAD` en 200 ; toutes les routes de
    transcodage ou annexes en **403** (HLS master, main, live, `stream.mp4?VideoCodec`, Audio, universal,
    sous-titres, pièces jointes, Trickplay, `File`, `Download`). Journal :
    `StreamGuardFilter: Route refusée … (transcodage)`.
  - anonyme et clé API : même statut que pour un Id inconnu (404, 401 ou 400 selon la route). Corps identiques une
    fois le `traceId` retiré.
- Latence, alice avec 64 vidéos privées, 5 mesures, la première à froid :

| Route | Temps |
|---|---|
| `/UserItems/Resume` | 18 à 49 ms |
| `/Channels/{canal}/Items` (racine) | 9 à 12 ms |
| `/Channels/{canal}/Items` (Tendances) | 10 à 20 ms |
| `/UserViews` | 14 à 38 ms |
| `/Items/Latest` | 8 à 27 ms |

## Revalidation après le correctif D1 (2026-11-25, 07:57-08:00)

HEAD `69b0ca4`. `CI=true VERSION=0.2.0 scripts/package.sh` → `odysee_0.2.0.0.zip` (SHA-256 `4f0fecc7…`), DLL
SHA-256 `9e209af6…` identique à `artifacts/package/publish`. Contenu de `Odysee_0.2.0.0` remplacé par `unzip -o`
(dossier 0755, fichiers 0644), `docker restart odysee-jellyfin-test`, `/System/Info/Public` 200, journal
`Loaded plugin: "Odysee" "0.2.0.0"`, `/Plugins` → `0.2.0.0 Active`. Emplacements : `AssignedSlots` = `[0,1,3]`
(alice = 1, d'après le journal), `Available=true`. Jetons de session neufs pour admin, alice et bob.

**1. Un canal par utilisateur.**

| Utilisateur | `/Channels?userId=` | `/UserViews` | `GET /Items/{son canal}` |
|---|---|---|---|
| alice | 1 canal « Odysee » `4f1917…` | « Odysee » `4f1917…` + Playlists | 200, `Type=Channel` |
| bob | 1 canal « Odysee » `ef7a50…` | « Odysee » `ef7a50…` | 200, `Type=Channel` |
| admin | 1 canal « Odysee » `4398b6…` | « Odysee » `4398b6…` | 200, `Type=Channel` |

Trois Id distincts. Accès au canal d'un autre, comparé à un Guid aléatoire (statut, taille, empreinte du corps sans
`traceId` ni Id) :

| Appelant → cible | `/Items/{id}` | `/Items?ids=` | `/Channels/{id}/Items` | Verdict |
|---|---|---|---|---|
| bob → alice, admin | 404 | 200 vide | 400 | identique |
| admin → alice, bob | 404 | 200 vide | 400 | identique |
| alice → bob, admin | 404 | 200 vide | 400 | identique |
| clé API → les trois, sans `userId` | 400 (hôte, `ArgumentNullException`) | 200 vide | 400 | identique |
| clé API → les trois, `userId` = admin (`/Items/{id}` et `/Users/{u}/Items/{id}`) | 404 | non rejoué | non rejoué | identique |
| alice → son canal (référence) | 200 | 200, 1 élément | 200 | différent, attendu |

Avec la clé API, même le canal d'admin donne 404 quand `userId` = admin : la clé n'est propriétaire de rien
(conception, voir 5).

**2. Ouverture et lecture.**
- `/Channels/{canal}/Items` (racine) pour alice, bob et admin : Abonnements, Chaînes, Conservées, Récents,
  Recherche, Tendances.
- Tendances d'alice : 22 vidéos. Vidéo `d86f5f…` (1949 s) : `PlaybackInfo` (profil mp4 de `common.sh`) → une
  source, `SupportsDirectStream=true`, `SupportsDirectPlay=false`, `SupportsTranscoding=false`, `TranscodingUrl` nul,
  `Path` nul, aucun en-tête requis, `hevc/Main` + `aac/LC`.
- `/Videos/{id}/stream?static=true` en `Range: bytes=0-1` : **206**, 2 octets, `Content-Type: video/mp4`,
  `Content-Range: bytes 0-1/711212268`. Journal : `StreamGuardFilter: Flux Odysee autorisé`, puis
  `RelayController: Point loopback Odysee : 302`.

**3. Accès croisé aux Id courants d'alice** (dossier Tendances `6d09f3…`, vidéo `d86f5f…`), bob puis admin :
`/Items/{id}` 404, `/Items?ids=` 200 vide, `/Items?parentId=` 400, `PlaybackInfo` 404, `stream` en `Range 0-1`
404 : **identiques** à un Guid aléatoire. Alice, en référence : 200 sur le dossier.

**4. `/Sessions` (M2).** Alice en lecture active (`Playing` 204, `Playing/Progress` 204 à 20 %, sans `Stopped`) :
- admin (jeton de session) et clé API : session d'alice avec `NowPlayingItem` nul, `PlayState.PositionTicks` nul,
  `NowPlayingQueue` vide ;
- alice : son élément `d86f5f…` et sa position (3 898 000 000 ticks) ;
- bob : ne voit que sa propre session.
`Playing/Stopped` envoyé ensuite (204).

**5. Journal depuis le redémarrage.** Aucune ligne WRN, ERR ou FTL émise par le plugin, aucun cadre
`Jellyfin.Plugin.Odysee` dans une pile d'exception. Les 35 ERR présentes viennent toutes de
`ExceptionMiddleware` de l'hôte pour les requêtes de test en 400 ou 404 voulues (Guid aléatoires, Id d'autrui,
clé API sans `userId`). Seules WRN : démarrage de l'hôte (`StartupCheck`, `NetworkManager`).

**Appels Odysee** (`/Odysee/Admin/Stats` en fin de revalidation, compteurs remis à zéro au redémarrage) :
`Catalog` 2, `Search` 0, `Stream` 1 (résolution RSS de la vidéo), `Thumbnails` 0, `Auth` 0 ; `CodecProbes` 1
(`DynamicSourceFactory` : 2 requêtes, 626 905 octets, sur un fichier de 711 Mo) ; `RelayRedirects` 2 (les deux
`Range 0-1`). Aucune lecture complète.

## Commandes (sans secret)

Assistants : `.work/l7/jf.sh` (jetons dans `/tmp`, 0600) et `/tmp/v2/*.sh` (hors dépôt).

```bash
CI=true VERSION=0.2.0 scripts/package.sh
scripts/test-env.sh down; mkdir -m 0755 docker/test/config/data/plugins/Odysee_0.2.0.0
unzip -q artifacts/package/odysee_0.2.0.0.zip -d docker/test/config/data/plugins/Odysee_0.2.0.0
chmod 0644 docker/test/config/data/plugins/Odysee_0.2.0.0/*; scripts/test-env.sh up
jf.sh a GET /Odysee/Admin/Stats | jq .PrivateChannels
jf.sh u alice GET "/Channels?userId=$ALICE"                       # D1 : liste vide
jf.sh u alice GET "/Channels/$CANAL/Items?userId=$ALICE"          # 200
jf.sh a POST /ScheduledTasks/Running/<id RefreshInternetChannels>
jf.sh u alice POST "/Items/$V/PlaybackInfo?userId=$ALICE" "$P_OK"
curl -H 'Range: bytes=0-1' "$JF/Videos/$V/stream?static=true&mediaSourceId=$V"   # 206
```

Piège rencontré : `cp` est un alias interactif sur ce Mac. Une restauration de `slots.json` n'a pas eu lieu au
premier essai ; utiliser `/bin/cp -f`.

## Résidus et suites

1. **D1** : corrigé par `69b0ca4` et revalidé en conteneur (scénarios 1, 2 et 5 pour le canal). Clos.
2. Rendu `Images/Primary` exempté : servi à qui connaît l'Id, anonyme compris (connu, ADR-002 §9).
3. Clé API : `TotalRecordCount` avec `limit=0` révèle le nombre d'éléments privés (connu).
4. `/Sessions` pour un non-administrateur avec contrôle à distance : non concluant, faute de session pilotable.
5. Écritures concurrentes de `playlist.xml` d'« Historique Odysee » (`IOException` unique, contenu correct).
6. E1 : l'erreur de clé n'apparaît pas dans `/Odysee/Admin/Errors`, seulement au journal.
7. Hôte : vidéos de moins de 300 s jamais dans « Reprendre » (marquées vues) ; `Sessions/Playing` accepté sans
   lecture.
8. NON VÉRIFIÉ : profil Web réel rejoué, Android, Android TV.
