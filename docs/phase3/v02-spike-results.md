# Spike v0.2 : un canal Odysee privé par utilisateur (étape 0 du plan v0.2.0)

- Date : 2026-11-24. Agent : expert lecture vidéo. Branche `feat/v0.2-private-channels`.
- Environnement : conteneur `odysee-jellyfin-test`, image `lscr.io/linuxserver/jellyfin:12.4ubu2604-ls60`
  (Jellyfin 12.4.0). Sources lues : jellyfin `v12.4` (`83d0d0e`), jellyfin-web `v12.4`.
- Code d'expérience **jetable** : commit `988bcd7` (`src/Jellyfin.Plugin.Odysee/Spike/`), retiré par `a923dae`.
  - Il remplace `OdyseeChannel` par 3 canaux **synthétiques**, sans aucun appel réseau : `SpikeChannel` ×2
    (même classe, 2 instances) et `SpikeChannelB` (sous-classe distincte, même assembly).
  - Les 3 canaux sont enregistrés par `AddSingleton<IChannel>(sp => new SpikeChannel(slot, nom, …))`.
  - Un `SpikeSlotStore` en mémoire affecte un emplacement à la première requête.
  - `SpikeController` (`/OdyseeSpike/*`, réservé aux administrateurs) pilote les essais : garde, clé de cache,
    renommage, `BlockedChannels` et playlists.
- Racine de chaque canal :
  - dossiers `trending`, `search-x` (« Recherche ») et `kept` (« Conservees »), de type `Container` ;
  - trois dossiers « créateur » : `creator-a` (`Container`), `creator-b` (`MusicArtist`) et `creator-c` (`Series`) ;
  - des vidéos `spk-*`, qui ont le **même `ExternalId` dans chaque canal**.
- Noms des canaux :
  - emplacement 1 : `"Odysee 1"`, puis l'entité est renommée « Odysee » ;
  - emplacement 2 : `"Odysee\u200B"` (espace de largeur nulle) ;
  - emplacement 3 : `"Odysee 3"`.
- Déroulé :
  - conteneur arrêté, puis `docker/test/config` archivé (0600, `/tmp`) ;
  - `Odysee_0.1.0.0` mis de côté, ZIP d'essai `0.2.99.0` installé dans `config/data/plugins/Odysee_0.2.99.0`, puis
    `Loaded plugin: Odysee 0.2.99.0` ;
  - à la fin, archive restaurée telle quelle : `Loaded plugin: Odysee 0.1.0.0` et canal `Odysee`
    `76d3c4b7…` de retour, dossier du plugin identique (`diff -rq`).
- Utilisateurs : alice, bob et admin. Le mot de passe de bob a été réinitialisé par l'API (`POST /Users/{id}/Password`,
  204). La restauration de l'archive a **annulé** cette réinitialisation : bob a retrouvé son ancien mot de passe.
- Appels Odysee : **aucun appel de catalogue** (canaux synthétiques). En revanche, le fournisseur de recherche v0.1.0
  est resté actif :
  - il a renvoyé 0 candidat pour les termes de test (`Spikevid`, `Zorglubcreator`, `Quokkaunique`, `Historique`) ;
  - le journal montre deux `SearchMaterializer: Matérialisation de recherche en échec (ResourceNotFoundException)`,
    car `OdyseeChannel` n'était pas enregistré ;
  - lighthouse a donc **probablement** été interrogé pour ces 4 termes. Le nombre de requêtes est **NON VÉRIFIÉ** :
    le journal Info ne trace pas les requêtes HTTP.
- Aucun secret n'apparaît dans ce document.
- Notation : sauf mention contraire, `Lx` renvoie aux fichiers jellyfin v12.4 (`83d0d0e`).

## Résumé des verdicts

| Question | Verdict | Conséquence |
|---|---|---|
| S1 N canaux, `IsEnabledFor` | **CONFIRMÉ** (avec contraintes de nommage) | Nom de fournisseur unique par emplacement. Nom affiché « Odysee » obtenu en renommant l'entité. **Aucun fournisseur ne doit s'appeler « Odysee »** |
| S2 Isolation entre utilisateurs | **Partiellement INFIRMÉ** : les requêtes globales sont isolées, l'accès direct par Id fuit | Repli obligatoire : 4 couches (garde, `IHasCacheKey`, `BlockedChannels`, Id opaques), plus un filtre de résultats recommandé |
| S3 Affectation à la première requête | **CONFIRMÉ** | Aucun cache : visible immédiatement, sans redémarrage |
| S4 « Reprendre » (racine, Recherche, Conservées) | **CONFIRMÉ** | L'objectif n°1 du plan est atteint par le canal privé |
| S5 Dossier « Chaîne » et favori | **CONFIRMÉ pour le favori**. **INFIRMÉ** pour la recherche Web avec `Container`. `MusicArtist` **interdit** | Garder `Container`. `Series` est possible, mais avec des réserves |
| S6 Playlist privée par `IPlaylistManager` | **CONFIRMÉ** | Le plugin doit filtrer les Id ajoutés (il ne doit ajouter que ceux de l'emplacement) |
| S7 Coût côté administrateur | **INFIRMÉ** (pas N entrées) | L'administrateur ne voit que son canal ; les canaux non affectés ne sont visibles de personne, sauf par une clé API sans utilisateur |

**Recommandation : GO avec repli** (détails en fin de document).

## S1. Plusieurs `IChannel` du même assembly, un seul visible par utilisateur

**Hypothèse.** `ChannelManager` reçoit `IEnumerable<IChannel>` (`ChannelManager.cs` L81, L92) et filtre la liste par
`IsEnabledFor(userId)` quand la requête porte un utilisateur (L219-237). Plusieurs instances d'une même classe
conviennent donc. Id du canal : `GetNewItemId("Channel " + Name)` (L604-609). Id d'un élément :
`GetNewItemId(externalId + channelName + "16")` (L941-951).

**Commandes et résultats bruts.**

- `GET /Channels` avec la clé API, sans utilisateur : `Total 3`. On obtient `'Odysee\u200B' 1c9822b1…`,
  `'Odysee 1' cb4668a8…` et `'Odysee 3' 10a182b4…`. **Aucun appel** à `IsEnabledFor` (compteur à 0).
- alice, `GET /Channels?userId=alice` : `Total 1`, `'Odysee 1' cb4668a8…`.
- bob : `Total 1`, `'Odysee\u200B' 1c9822b1…`. alice, `GET /UserViews` : `Total 1`, son canal seulement.
- Même `ExternalId`, Id distincts par canal :
  - `trending` vaut `69e72a93…` chez alice et `d4d45e52…` chez bob ;
  - `spk-t1` vaut `8e578c67…` chez alice et `00a314ff…` chez bob.
- Les deux classes (`SpikeChannel` et sa sous-classe `SpikeChannelB`) fonctionnent de la même façon.
- Nom affiché :
  - `"Odysee\u200B"` est renvoyé tel quel (`Name='Odysee\u200B'`, `SortName='odysee\u200B'`). Le rendu
    dans les clients (Android, Android TV, polices sans glyphe pour U+200B) est **NON VÉRIFIÉ** ;
  - renommage de l'entité `Odysee 1` en « Odysee » (`ILibraryManager.UpdateItemAsync`, `MetadataEdit`) : alice voit
    `'Odysee' cb4668a8…`. Ses listages arrivent bien au bon fournisseur (journal `slot=1`). Le nom survit à
    « Actualiser les chaînes » suivi d'un redémarrage. Sa tenue après l'analyse de la médiathèque est **NON VÉRIFIÉE**. `GetChannel` ne réécrit `Name` que
    s'il est vide (L502-505) ;
  - **piège mesuré** : un 4ᵉ nom de fournisseur égal à « Odysee » (emplacement 3 renommé à chaud) fait échouer le
    listage d'alice (`HTTP 500`, journal `GetChannelItems slot=3 user=0868… guard refused`).
    - Cause : `GetChannelProvider` compare aussi `Name` sans tenir compte de la casse, sur les fournisseurs triés
      par nom (L1195-1208). L'entité d'alice, nommée « Odysee », est donc attribuée au fournisseur « Odysee ».
    - Conséquence : l'administrateur (propriétaire de l'emplacement 3) voit alors **deux** canaux
      `'Odysee'` : `76d3c4b7…` (le canal v0.1.0 repris) et `cb4668a8…` (**celui d'alice**).

**Verdict : CONFIRMÉ.**

- Le nom du fournisseur (`IChannel.Name`) doit être unique et stable : il entre dans l'Id du canal et de tous ses
  éléments, par exemple `Odysee-slot-01`.
- Le nom affiché « Odysee », identique pour tous, s'obtient en renommant l'entité `Channel` après sa création.
- Règle impérative : **aucun `IChannel.Name` ne doit être égal, sans tenir compte de la casse, au nom affiché d'une
  entité**. Une collision donne à un utilisateur le canal d'un autre. Un test d'architecture doit le vérifier.
- Le canal v0.1.0 (`76d3c4b7…`, nom « Odysee ») n'est plus listé dès qu'aucun fournisseur ne s'appelle « Odysee ». Ses
  éléments restent en base.
- Repli si le renommage posait problème : « Odysee » + suffixe visible (`Odysee 1`) fonctionne sans aucune
  manipulation. Le caractère invisible est déconseillé : son rendu dans les clients n'est pas vérifié.

## S2. Isolation entre alice et bob

**Hypothèse (lecture du code).**

- `IsEnabledFor` n'est appelé que dans `GetChannelsInternalAsync` (L219-237). Ses résultats alimentent les vues de
  l'utilisateur (`UserViewManager.cs` L118-124), puis les `TopParentIds` de toute requête globale
  (`LibraryManager.AddUserToQuery` L2097-2120).
- La recherche applique le même filtre d'accès (`SearchQueryAccessFilter.cs`).
- En revanche, l'accès direct (`GetItemById(id, user)` puis `IsVisibleStandalone`, `BaseItem.cs` L2075-2083,
  `Channel.cs` L26-45) ne regarde que `BlockedChannels`, `EnabledChannels` et `EnableAllChannels`, jamais
  `IsEnabledFor`.
- `/Channels/{id}/Items` ne vérifie rien (`ChannelsController.cs` L119-157).

**Préparation.**

- alice : position de 2 min (sur 10) sur `t1`, `s1`, `k1` et `ca1` (`POST /UserItems/{id}/UserData`), et `t2`
  marquée comme vue.
- bob : position sur son propre `t2`.
- Élément propre à alice : son `s2`, renommé « Quokkaunique s2 ».

**Résultats bruts, bob face aux éléments d'alice, sans protection.**

| Requête (jeton de bob) | Résultat |
|---|---|
| `/UserItems/Resume` | `Total 1`, son `t2` seulement |
| `/Items?Recursive=true&Filters=IsPlayed` / `IsResumable` | aucun élément d'alice |
| `/Items?Recursive=true&searchTerm=Spikevid` | 5 éléments, tous de son canal (`Ch=1c9822b1`) |
| `/Search/Hints?searchTerm=Quokkaunique` / `/Items?searchTerm=Quokkaunique` | `Total 0` (alice : `Total 1`). admin, sans `BlockedChannels` : `Total 0` |
| `/Items/{t1 d'alice}` | **200** (titre, Id, canal) |
| `/Items?ids={t1 d'alice}` | **200**, `Total 1` |
| `/Channels/cb4668a8…/Items` (Id du canal **calculable** : MD5 de `"Channel Odysee 1"`) | **200**, les 6 dossiers d'alice |
| `/Channels/cb4668a8…/Items?folderId=69e72a93…` | **200**, `t1`-`t3` d'alice, **servis par le cache de 3 h d'alice, sans appeler le plugin** (aucune ligne `slot=1 user=4ab7…` dans le journal) |
| `/Items?parentId={dossier d'alice}` | **200**, contenu du dossier |
| `/UserItems/{t1 d'alice}/UserData` | 200, mais avec les données de **bob** (position 0) : la position d'alice ne fuit pas |
| `/Search/Hints?searchTerm=Zorglubcreator` | renvoie **`Zorglubcreator Beta` d'alice** (`Ch=cb4668a8`), dossier `MusicArtist` (voir S5) |

**Protections essayées.**

1. **`BlockedChannels`** : le plugin l'écrit pour bob avec les Id des emplacements 1 et 3, via
   `user.SetPreference(PreferenceKind.BlockedChannels, …)` puis `IUserManager.UpdateUserAsync`.
   - Résultats : `/Items/{id}` passe à **404**, `/UserItems/{id}/UserData` à **404** et
     `/Items?parentId={canal d'alice}` à **401**.
   - Fuites restantes : `/Items?ids=` (200), `/Channels/{id}/Items` (200) et `/Items?parentId={dossier}` (200).
   - La préférence survit au redémarrage.
   - `UpdatePolicyAsync` n'écrit jamais `BlockedChannels` (seule lecture : `UserManager.cs` L528). Une modification
     de la politique dans le tableau de bord ne l'efface donc pas, mais l'administrateur ne la voit pas non plus.
2. **Garde dans `GetChannelItems` + `IHasCacheKey`** : `GetCacheKey(userId)` renvoie `userId`, et la garde lève une
   exception si `query.UserId` n'est pas le propriétaire de l'emplacement.
   - `/Channels/{alice}/Items` (racine ou dossier) : **500**, avec le journal `guard refused slot=1`.
   - `/Items?parentId={dossier d'alice}` : **200, `Total 0`**.
   - Les éléments d'alice restent intacts (`Total 3`, positions conservées). L'exception empêche la purge
     `deadIds` (L755-776).
   - Sans `IHasCacheKey`, la garde ne sert à rien pendant 3 h : bob reçoit le cache d'alice.
3. Restent ouverts après 1 et 2 :
   - `/Items?ids={Id connu}` (200 pour un dossier ou une vidéo d'alice) ;
   - `/Search/Hints` sur les types « par nom » (`MusicArtist`, voir S5).

**Verdict : partiellement INFIRMÉ.**

- `IsEnabledFor` isole tout ce qui passe par les vues de l'utilisateur : « Reprendre », filtres, recherche SQL et
  rangées d'accueil.
- Il n'isole pas l'accès direct par Id.

**Repli retenu (obligatoire, plusieurs couches).**

1. **Id non calculables.**
   - `ExternalId` des éléments **et de tous les dossiers, fixes compris** = HMAC(clé d'identité, emplacement, …).
   - Le dossier « Tendances » ne doit plus avoir l'`ExternalId` constant `trending`.
   - Le nom du fournisseur (`Odysee-slot-NN`) reste calculable, donc l'Id du canal aussi : la couche 2 est
     indispensable.
2. **Garde + `IHasCacheKey`.**
   - Exception (jamais une liste vide) si `query.UserId` n'est ni vide ni le propriétaire de l'emplacement.
   - Ne pas confondre avec le cas `UserId` vide : tâches et clé API sans utilisateur.
3. **`BlockedChannels`** : tenu par le plugin pour chaque utilisateur, avec les Id de tous les emplacements sauf le
   sien. Il est mis à jour à chaque affectation et à la création d'un utilisateur.
   - **Effet de bord** : une liste non vide **remplace** le contrôle `EnableAllChannels`/`EnabledChannels`
     (`Channel.cs` L28-42).
   - Un utilisateur limité par l'administrateur à certains canaux d'autres plugins y retrouverait donc accès.
   - Mesure : ajouter aussi à `BlockedChannels` les autres canaux que sa politique n'autorise pas (calcul à partir
     de `EnabledChannels`), ou documenter la limite.
4. **Filtre de résultats MVC** (recommandé, **NON TESTÉ**) :
   - il retire de toute réponse `BaseItemDto`, `QueryResult<BaseItemDto>` ou `SearchHintResult` les éléments dont le
     `ChannelId` est un emplacement qui n'appartient pas à l'utilisateur ;
   - il ferme `/Items?ids=`. Le plugin a déjà des filtres MVC globaux (`StreamGuardFilter`, `PlaybackInfoFilter`).

Fuite résiduelle si l'on ne garde que les couches 1 à 3 : l'existence et le titre d'un élément dont on connaît déjà
l'Id. Avec la couche 1, cet Id ne se calcule pas et ne s'obtient par aucune réponse filtrée.

## S3. Affectation d'emplacement à la première requête

**Résultats bruts.**

- `IsEnabledFor` est appelé **à chaque requête** et pour chaque canal : 3 appels par `/Channels`, et autant par
  `/UserViews`, `AddUserToQuery`, etc.
- Compteur : 6 appels après deux `/Channels`, 12 après quatre requêtes. Aucun cache dans `GetChannelsInternalAsync`
  (L152-252).
- `dynamic=false`, admin sans emplacement :
  - `/Channels` : `Total 0`, `/UserViews` : `Total 0`, `/UserItems/Resume` : `Total 0`, sans erreur ;
  - remis à `true`, la requête suivante d'admin l'affecte à l'emplacement 3 et renvoie `'Odysee 3'` **immédiatement**.
- Après un redémarrage, le magasin en mémoire est vide : le premier qui appelle reçoit le premier emplacement libre.
  Le magasin **doit donc être persistant**.
- La tâche « Actualiser les chaînes » appelle `IsEnabledFor` pour chaque utilisateur, et pas `GetChannelItems`
  (aucun dossier n'a d'actualisation automatique).

**Verdict : CONFIRMÉ.**

- `IsEnabledFor` doit être très rapide (dictionnaire en mémoire, thread-safe) et ne jamais lever d'exception (qui vaut
  `false`, L233-236).
- Pas besoin d'un repli au démarrage. Il reste utile de **pré-affecter** à la création d'un utilisateur et de
  **libérer** à sa suppression : `IEventConsumer<UserCreatedEventArgs>` et `IEventConsumer<UserDeletedEventArgs>`
  (`Jellyfin.Data/Events/Users/*.cs`, publiés par `UserManager.cs` L365). Cette souscription par un plugin est
  **NON VÉRIFIÉE** en conteneur.
- `IUserManager.OnUserUpdated` existe (`IUserManager.cs` L22). `OnUserCreated` n'existe pas en 12.4.
- Utilisateur sans emplacement (pool plein) : aucun canal Odysee, sans erreur. Il faut l'afficher à l'administrateur.

## S4. « Reprendre » pour les vidéos d'un canal privé

**Résultat brut**, alice, `GET /UserItems/Resume` : `Total 4`.

- `ca1` vient du dossier créateur, `k1` de « Conservees », `s1` de « Recherche » et `t1` de « Tendances ». Tous sont
  dans `Ch=cb4668a8`, avec `Pos=1200000000`.
- Même résultat avec `mediaTypes=Video`, après redémarrage et après l'analyse de la médiathèque.
- bob : `Total 1` (son `t2`). admin : `Total 0`.

**Verdict : CONFIRMÉ.** Toute vidéo sous un dossier enfant du canal privé apparaît dans « Reprendre » de son seul
propriétaire. La cause L0.6 (`TopParentId` nul) disparaît.

## S5. Dossier « Chaîne » (créateur), favori et recherche

**Résultats bruts.**

- Favori : `POST /UserFavoriteItems/{id}` → 200 pour Alpha (`Container`) et Gamma (`Series`).
  - `/Items?Recursive=true&Filters=IsFavorite&ParentId=<canal>` : `Total 2` (Alpha `ChannelFolderItem`, Gamma
    `Series`). Même résultat sans `ParentId`, après redémarrage.
  - bob : `Total 0`.
- Types d'entité :
  - `Container` → `Folder` (affiché `ChannelFolderItem`) ;
  - `MusicArtist` → **entité `MusicArtist`** ;
  - `Series` → `Series` (`ChannelManager.cs` L988-996).
- Recherche :

| Requête (alice, `searchTerm=Zorglubcreator`) | Alpha (`Container`) | Beta (`MusicArtist`) | Gamma (`Series`) |
|---|---|---|---|
| `/Search/Hints` | absent (`Folder` exclu, `SearchManager.cs` L392) | présent | présent |
| `/Items?Recursive=true&searchTerm=` (aucun type) | présent | présent | présent |
| Recherche Web 12.4 : `IncludeItemTypes=Movie,Series,Episode,Playlist,MusicAlbum,Audio,TvChannel,PhotoAlbum,Photo,AudioBook,Book,BoxSet` (`web:src/apps/legacy/features/search/utils/search.ts` L125-139) | **absent** | absent | **présent** |

- `MusicArtist` :
  - **appel à MusicBrainz** sur le nom du créateur (`[ERR] ArtistMetadataService: Error in MusicBrainz for
    Zorglubcreator Beta`) : fuite vers un tiers ;
  - **fuite entre utilisateurs** dans `/Search/Hints` : bob reçoit le Beta d'alice (`Ch=cb4668a8`). Les types « par
    nom » échappent au filtre de bibliothèques (`SearchQueryAccessFilter.cs`, `IncludeItemsByName`).
- `Series` : aucun appel TMDB observé dans le journal pour Gamma (fournisseur TMDB actif par défaut : **NON VÉRIFIÉ**
  pour un élément de canal). L'élément est présenté comme une série (rangée « Séries » de la recherche Web).

**Verdict.**

- **CONFIRMÉ** pour le favori et pour le filtre `IsFavorite` (par utilisateur, persistant).
- **INFIRMÉ** pour « la chaîne est trouvée par la recherche Web » avec `Container` : aucun type `Folder` n'est demandé
  par le client Web, et `/Search/Hints` exclut `Folder`.
- **`MusicArtist` est interdit** (tiers et fuite).

**Repli.**

- Garder `Container`. Les chaînes trouvées par `ody:` s'affichent dans le dossier « Recherche » du canal privé (le
  fournisseur de recherche ne renvoie que des vidéos).
- Option `Series` : la chaîne apparaît dans la recherche Web et dans les favoris (types `Series`), avec un rendu de
  série. Il faut d'abord vérifier en conteneur qu'aucun fournisseur de métadonnées (TMDB, TVDB) n'est appelé sur un
  élément de canal, et l'affichage Android TV. **NON VÉRIFIÉ** : à trancher dans l'étape 3.

## S6. Playlist privée créée par le plugin (`IPlaylistManager`)

Interface (`MediaBrowser.Controller/Playlists/IPlaylistManager.cs`, v12.4) :

- `CreatePlaylist(PlaylistCreationRequest)` (L27), avec `Name`, `ItemIdList`, `MediaType = Jellyfin.Data.Enums.MediaType.Video`,
  `UserId`, `Users = []` et `Public = false` (`PlaylistCreationRequest.cs` L16-41) ;
- `AddItemToPlaylistAsync(Guid, IReadOnlyCollection<Guid>, int? position, Guid userId)` (L67) ;
- `RemoveItemFromPlaylistAsync(string playlistId, IEnumerable<string> entryIds)` (L75) ;
- `MoveItemAsync(string playlistId, string entryId, int newIndex, Guid callingUserId)` (L98) ;
- `GetPlaylists(Guid userId)` (L41).

Implémentation : `Emby.Server.Implementations/Playlists/PlaylistManager.cs` (`LinkedChild.Create` avec `ItemId`,
L216-262).

**Résultats bruts.**

- Création pour alice avec `t1` et `s1` : 200, `Id c1c57a05…`.
  - Le serveur crée `data/data/playlists/Historique Odysee/playlist.xml`, avec `OwnerUserId` = alice,
    `<PlaylistItems />` vide (les éléments de canal n'ont pas de `Path`) et `<Shares />`.
- Ajout de `k1` en position 0 : 200.
- **Ajout d'un élément de bob dans la playlist d'alice : 200, accepté.**
- Retrait par `entryId` : 200. `PlaylistItemId` vaut ici l'Id de l'élément.
- Déplacement de `s1` à l'index 0 : 200.
- Ordre final : `s1`, `k1`, `t1`, chacun avec `pos=1200000000` et `PlayedPercentage=20`. La barre de progression est
  disponible (`UserData` par élément).
- `/Items?IncludeItemTypes=Playlist&Recursive=true` : alice `Total 1`, bob `Total 0`, admin `Total 0`.
- `/Items/{playlist}` : bob **404**. `/Playlists/{id}/Items` : bob **404**, admin **404**.
- Persistance : 3 éléments après redémarrage, après l'analyse de la médiathèque, et après
  `POST /Items/{id}/Refresh?metadataRefreshMode=FullRefresh&replaceAllMetadata=true`.

**Verdict : CONFIRMÉ.**

- Le plugin peut tenir une playlist privée par utilisateur, absente des vues des autres utilisateurs, y compris de
  celles de l'administrateur (essai fait avec `userId` = l'administrateur). Un administrateur peut toujours interroger
  l'API **au nom** d'un autre utilisateur (`userId=alice`, `RequestHelpers.GetUserId` L77-84) : non testé ici, c'est
  le modèle de confiance de Jellyfin. Elle survit
  au redémarrage, à l'analyse et à l'actualisation forcée, malgré un `playlist.xml` sans éléments.
- Obligation pour le plugin : **n'ajouter que des Id de l'emplacement de l'utilisateur**, car `AddItemToPlaylistAsync`
  ne vérifie pas que l'élément appartient à son canal.
- Le nom du dossier de la playlist apparaît en clair sur le disque (`playlists/Historique Odysee`). Il vaut mieux un
  nom neutre, sans terme de recherche ni titre.
- Rendu dans les clients Android et Android TV : **NON VÉRIFIÉ**.

## S7. Coût côté administrateur

**Résultats bruts.**

- `/Channels` avec le **jeton de session** de l'administrateur et sans `userId` : `Total 1` (son emplacement).
  `RequestHelpers.GetUserId` remplace un `userId` absent par l'utilisateur authentifié (L67-85).
- La page d'accès d'un utilisateur dans le tableau de bord Web appelle `getChannels()` sans paramètre
  (`web:src/apps/dashboard/features/users/api/useChannels.ts` L8-19).
- `/Channels?userId=alice` par l'administrateur : le canal d'alice.
- Seule une clé API sans utilisateur liste les N canaux, emplacements libres compris (`Total 3`).
- Administrateur sans emplacement : 0 canal.

**Verdict : INFIRMÉ (le coût redouté n'existe pas).**

- L'administrateur ne voit pas N entrées. Les canaux non affectés ne sont visibles de personne dans les clients.
- Contrepartie : l'éditeur d'accès du tableau de bord ne montre que le canal de l'administrateur. Les restrictions par
  canal se gèrent donc par le plugin (`BlockedChannels`), pas par l'interface.
- Les N entités `Channel` existent en base dès le premier `/Channels`, ainsi que leurs dossiers de métadonnées.

## Impact sur le plan v0.2.0

1. **Étape 1 (canaux privés)** :
   - nom de fournisseur `Odysee-slot-NN` ; entité renommée « Odysee » à la création ;
   - test d'architecture : aucun `IChannel.Name` égal, sans tenir compte de la casse, à un nom affiché ;
   - `UserSlotStore` persistant (sans lui, un redémarrage redistribue les emplacements : fuite immédiate) ;
   - `IsEnabledFor` en mémoire, sans exception ;
   - pré-affectation et libération par `IEventConsumer<UserCreatedEventArgs>` / `<UserDeletedEventArgs>` (à vérifier
     au début de l'étape 1).
2. **Sécurité (nouvelle sous-étape de 1)** : les quatre couches de S2.
   - `ExternalId` HMAC par emplacement pour **tous** les dossiers.
   - Garde avec exception + `IHasCacheKey`.
   - `BlockedChannels` tenu à jour, avec son effet de bord traité.
   - Filtre de résultats MVC.
   - Ajouter des tests de non-régression en conteneur : les 11 requêtes du tableau S2, avec le jeton de bob.
3. **Réutilisation d'un emplacement** (manque du plan) :
   - quand un utilisateur supprimé libère son emplacement, le nouveau propriétaire **hérite de toutes les lignes en
     base** sous ce canal (Recherche, Conservées, Chaînes de l'ancien) ;
   - d'après S2 et S4, ces lignes entrent dans ses recherches et ses filtres (`TopParentIds`) ;
   - il faut donc supprimer les enfants du canal avant de réaffecter, et/ou mettre une **génération d'affectation**
     dans le HMAC des `ExternalId`. Sans elle, le nouveau propriétaire obtient les mêmes Id pour les mêmes claims.
4. **Formule d'`ExternalId`** :
   - d'après S1, un même `ExternalId` donne déjà des Id Jellyfin distincts par canal, puisque le nom du fournisseur
     entre dans le condensat ;
   - mettre l'emplacement dans le HMAC n'apporte donc pas d'opacité supplémentaire. Ce qui compte, c'est un HMAC
     pour **tous** les dossiers (plus de `trending` constant) et la génération d'affectation du point 3 ;
   - option à vérifier (**NON VÉRIFIÉ**) : garder la formule v0.1.0 pour les vidéos. Les UserData (clé `ExternalId`)
     se rattacheraient alors sans migration, si `GetUserData` les résout par clé pour un élément d'un autre canal.
5. **Migration v0.1.0** :
   - le canal v0.1.0 (« Odysee », `76d3c4b7…`) disparaît des listes dès qu'aucun fournisseur ne porte ce nom. Ses
     éléments et leurs UserData (clés `ExternalId`) restent en base ;
   - un élément recréé dans un canal privé avec le **même `ExternalId`** retrouve les UserData de l'utilisateur
     (rattachement par clé, ADR-002, constat L0.6). Mais un `ExternalId` qui dépend de l'emplacement n'est plus le
     même : il faut une migration explicite (copie des UserData) ou accepter la perte ;
   - **ne jamais réutiliser « Odysee » comme nom de fournisseur** (piège S1) ;
   - le nettoyage du canal orphelin est à concevoir : `DeleteItem` du canal et des enfants.
6. **Étape 2 (historique)** : la playlist par `IPlaylistManager` est validée. Filtrer les Id par emplacement ; nom de
   playlist neutre.
7. **Étape 3 (chaînes)** : `Container` et pas `MusicArtist`. La recherche Web ne trouvera pas les chaînes : les
   présenter dans le dossier « Recherche » ou « Chaînes » du canal privé. Option `Series` à vérifier.
8. **Étape 4 (`ody:`)** : le fournisseur de recherche doit éviter les types « par nom ». Ses candidats passent par le
   filtre d'accès (`SearchManager.cs` L130-170). Les éléments d'un autre emplacement sont donc filtrés, sauf les types
   « par nom ».

## Recommandation

**GO avec repli** pour le canal privé par utilisateur.

- Le cœur de la proposition est vérifié en conteneur : un canal par utilisateur, « Reprendre » pour toutes les vidéos
  (Recherche et Conservées comprises), favoris par utilisateur, playlist privée.
- L'isolation n'est **pas** fournie par `IsEnabledFor` seul. Le GO dépend de la mise en place des couches de S2, à
  vérifier par la revue sécurité avant `v0.2.0` :
  - Id opaques par emplacement ;
  - garde + `IHasCacheKey` ;
  - `BlockedChannels` ;
  - filtre de résultats.
- Repli si la revue sécurité refuse le risque résiduel (accès direct par Id) : playlists privées seules (historique,
  abonnements) dans un canal partagé, sans « Reprendre » pour les vidéos de recherche. Cette option est déjà validée
  par S6.
