# ADR-002 — Modèle des éléments, identité, conservation, contenu par utilisateur, recherche, contenus restreints

Amendé le 2026-11-20 (revue sécurité)

Amendé le 2026-11-22 (résultats L0)

Amendé le 2026-11-23 (résultats L7)

Amendé le 2026-11-24 (v0.2.0 étape A : un canal privé par utilisateur, §9 ; remplace §1 « nom du canal », §2, le
dossier sans parent du §3 et les dossiers de recherche sans parent du §7)

- Statut : **proposé** (phase 2, 2026-11-20), amendé par la revue sécurité de phase 2 (constats RS-H1, RS-M3,
  RS-M4, RS-M5, RS-M6, RS-F1, RS-F7, RS-F9), puis par les résultats du lot L0 (`docs/phase3/l0-results.md`, L0.6 et
  L0.9) et la décision humaine du 2026-11-22 sur « Reprendre » (`docs/decisions.md`)
- Auteur : architecte Jellyfin
- Références : audit phase 0 (M4, M5, M6), `prototype-results.md` (lignes 2, 8, 9b-9d), `jellyfin12-study.md` §2, §3, §6,
  revue sécurité de phase 2, `docs/phase3/l0-results.md` (lot L0, 2026-11-20 et 2026-11-22).

Conventions : `Fichier.cs Lx` = jellyfin v12.4 (`83d0d0e`). Les constats de la revue sécurité de phase 2 sont
préfixés `RS-` (RS-H1, RS-M1 à RS-M9, RS-F1 à RS-F10) pour ne pas les confondre avec ceux de l'audit de phase 0
(M1 à M6, F1 à F11).

## Contexte

### Mécanique des canaux en v12.4 (lue dans le code)

- **Identité.**
  - Id d'un élément = `GetNewItemId(externalId + channelName + "16", typeof(T))` (`ChannelManager.cs` L941-951) ;
    Id du canal = `GetNewItemId("Channel " + Name, typeof(Channel))` (L604-609).
  - `GetNewItemId` = MD5 de `type.FullName + clé`. La clé est mise en minuscules si les Id sensibles à la casse sont
    désactivés (`LibraryManager.cs` L797-816) : un `claim_id` en hexadécimal minuscule n'est pas affecté.
  - Avec `ExternalId = claim_id` (prototype), l'Id est **calculable sans secret**. Or certaines routes répondent sans
    authentification selon que l'élément existe ou non : `GET /Items/{id}/Images/{type}` (`ImageController.cs`
    L552-553, sans `[Authorize]`) renvoie 200 ou 404, et un Id inconnu sur `/Videos/{id}/stream` lève
    `ResourceNotFoundException` (`StreamingHelpers.cs` L110-111), rendue en 404 `text/plain` « Error processing
    request. » (`ExceptionMiddleware.cs` L93-98, L132). Un Id calculable donne donc un **oracle anonyme** de ce que le
    foyer a regardé ou cherché (revue sécurité, RS-M3). Corrigé au §1.
  - Les clés UserData d'un élément de canal sont `[ExternalId, Id]` (`BaseItem.cs` L1766-1778) : changer la formule
    de l'`ExternalId` orphelinerait toutes les reprises existantes.
- **Un élément = une ligne en base, avec un seul `ParentId`.** Chaque listage d'un dossier réaffecte le parent
  (`forceUpdate` si `ParentId` diffère, `ChannelManager.cs` L1088-1096).
- **Purge par dossier.** Après chaque listage frais, `existingIds = _libraryManager.GetItemIds(query)`, puis
  suppression de tout enfant absent du nouveau résultat (`ChannelManager.cs` L755-776).
  - `query` porte l'utilisateur. `GetItemIds` n'applique alors que `AddUserToQuery` (`LibraryManager.cs` L1910-1918) :
    contrôle parental, tags, bibliothèques. Il n'existe aucun filtrage par propriétaire.
  - `DeleteItem` supprime aussi **récursivement** les enfants d'un dossier, ainsi que le dossier de métadonnées où se
    trouvent les miniatures copiées (`LibraryManager.cs` L553-605).
- **Cache de listage de 3 h** par (canal, utilisateur si `IHasCacheKey`, dossier) (`ChannelManager.cs` L97, L806,
  L905-916). Pendant ces 3 h, le dossier est lu en base, et le canal n'est pas appelé.
  - Le nom du fichier de cache ne dépend que de l'Id du canal, du MD5 de l'`ExternalId` du dossier, de la clé
    `IHasCacheKey`, de `DataVersion` et du tri (`GetChannelDataCachePath`, `ChannelManager.cs` L900-935).
  - Si le fichier a moins de 3 h, `GetChannelItems` renvoie `null` (L810-826, L835-850) : **aucun élément n'est créé
    ni purgé**, et seuls les enfants présents en base sont renvoyés.
  - Un dossier rafraîchi « à la demande » deux fois en moins de 3 h ne voit donc pas son second rafraîchissement.
- **Verrou global** : tous les listages de tous les canaux sont sérialisés (`ChannelManager.cs` L54, L833). Un appel
  réentrant à `GetChannelItemsInternal` **depuis** `IChannel.GetChannelItems` bloquerait donc indéfiniment.
- **Données utilisateur (UserData).**
  - Clés d'un élément de canal : `[ExternalId, Id]` (`BaseItem.cs` L1766-1778).
  - À la suppression d'un élément, ses UserData sont **détachées** (`ItemId = PlaceholderId`,
    `ItemPersistenceService.cs` L94-132), puis **rattachées** quand un élément de même clé est recréé et rafraîchi
    (`ItemPersistenceService.cs` L221-305, appelé par `MetadataService.cs` L317). Le rafraîchissement est mis en file
    à la création d'un élément de canal (`ChannelManager.cs` L1188-1191). **VÉRIFIÉ (L0.6, 2026-11-22)** : élément
    purgé puis recréé sous le dossier sans parent, `PlaybackPositionTicks=30198111270` rattaché après le
    rafraîchissement, reprise effective dans Firefox à 3 019,8 s (Q10 répondue).
  - `CleanupUserDataTask` (90 jours) n'a pas de déclencheur par défaut (`jellyfin12-study.md` §6).
- **Nettoyage de la base** : `CleanDatabaseScheduledTask` ne supprime que les éléments dont le `ParentId` est
  renseigné **et** pointe vers un élément absent (`BaseItemRepository.TranslateQuery.cs` L970-973,
  `CleanDatabaseScheduledTask.cs` L47-101). **Un dossier sans parent et ses enfants survivent.** **VÉRIFIÉ (L0.6,
  2026-11-22)** : dossier et enfant intacts après l'analyse de la médiathèque (post-tâche
  `CleanDatabaseScheduledTask`), « Actualiser les chaînes » et un redémarrage complet.
- **Parent de premier niveau et requêtes utilisateur** (lu dans le code, confirmé par L0.6) :
  - `GetTopParent()` cherche le premier ancêtre `IsTopParent` (`Channel`, `BasePluginFolder`…) (`BaseItem.cs`
    L770-794, L2948-2956). Un élément dont la chaîne de parents ne contient pas le canal a donc `TopParentId = NULL` ;
  - toute requête utilisateur récursive sans `ParentId` ni `ItemIds` (« Reprendre », rangées d'accueil, filtres
    globaux) reçoit `TopParentIds = vues de l'utilisateur` (`LibraryManager.AddUserToQuery` L2097-2120) ;
  - **un élément sous un dossier sans parent est donc exclu de ces requêtes**. VÉRIFIÉ (L0.6, 2026-11-22) : élément
    conservé et élément de dossier de recherche absents de `/UserItems/Resume`, de
    `/Items?Recursive=true&Filters=IsResumable` et de `/Items?Recursive=true&IncludeItemTypes=Video` ; visibles
    seulement par leur Id (`/Items?ids=`, `/Users/{id}/Items/{id}`). Témoin : un élément de « Tendances » écrit par le
    même chemin apparaît dans `/UserItems/Resume`.
- **Événements disponibles** :
  - `IUserDataManager.UserDataSaved` (`IUserDataManager.cs` L20) ;
  - `ILibraryManager.ItemRemoved` (`ILibraryManager.cs` L46) ;
  - `ISessionManager.PlaybackStopped` (`ISessionManager.cs` L37).

  Lecture des données utilisateur : `IUserDataManager.GetUserData(User, BaseItem)` (L47).
- **Contrôle parental** : `ChannelItemInfo.OfficialRating` (`ChannelItemInfo.cs` L39) est copié sur l'élément
  (`ChannelManager.cs` L1039) et évalué par `BaseItem.IsParentalAllowed` (`BaseItem.cs` L1898-1950). La note du canal
  vient de `IChannel.ParentalRating` (`ChannelManager.cs` L499, L523-530).
- **Recherche** :
  - `ItemsController` transmet `HttpContext.RequestAborted` au gestionnaire de recherche (`ItemsController.cs` L370) ;
  - `SearchManager` exécute les fournisseurs internes en parallèle de SQL et ignore leurs exceptions
    (`SearchManager.cs` L78-121, L300-321) ;
  - les résultats d'un fournisseur interne ne sont **pas** filtrés par droits (`jellyfin12-study.md` §3.2).
- **Listes de lecture (playlists) Jellyfin** : visibles par leur seul propriétaire, sauf partage ou `OpenAccess`
  (`Playlist.cs` L234-260). L'API officielle `IPlaylistManager` offre `CreatePlaylist` (L27),
  `AddItemToPlaylistAsync` (L67) et `RemoveItemFromPlaylistAsync` (L75).

### Constats du prototype

- La disparition d'éléments sortis d'un dossier les fait disparaître de « Reprendre » (`prototype-results.md`,
  constats).
- La recherche crée un dossier permanent par terme, sans purge. Le terme est en clair dans `ExternalId`, et l'Id du
  dossier est calculable depuis le terme (audit M5).
- Le premier appel de recherche ne renvoie que les éléments déjà en base (ligne 8).
- Pas de filtre de contenu mature dans la recherche, pas d'`OfficialRating` (M4).
- Les contenus payants et réservés aux membres sont exclus, sans erreur explicite (M6, §5.2/§7.4 non satisfaits).

### Constats du lot L0 (`docs/phase3/l0-results.md`, prototype jetable, Jellyfin 12.4.0 en conteneur)

- **L0.6, conservation** : même Id après recréation, reprise rattachée, seconde recréation en moins de 3 h grâce au
  suffixe de génération (`retention:2`, `gen=2`), survie au nettoyage, à l'actualisation des chaînes et au redémarrage.
  **Infirmé sur un seul critère** : l'élément recréé n'apparaît pas dans « Reprendre » (`TopParentId = NULL`, fait
  ci-dessus). Même constat pour tout élément d'un dossier de recherche.
- **Décision humaine du 2026-11-22** (`docs/decisions.md`, dernière ligne) : cette limite est **acceptée et
  documentée**, plutôt qu'un dossier « En cours » partagé qui exposerait à chaque utilisateur ce que regardent les
  autres (option A de L0.6 écartée). Les options C (playlist par utilisateur) et D (dossier enfant du canal, qui
  revient à A) ne sont pas retenues ; C n'a pas été prototypée.
- **L0.9, premier appel de recherche presque vide** : deux causes mesurées (voir §8).

## Décision

### 1. Identité

| Élément | Valeur | Règle |
|---|---|---|
| Nom du canal | `"Odysee"` | **Ne jamais le changer** : il entre dans l'Id de tous les éléments et du canal |
| Type .NET | `Video` (`ContentType = Clip`, `MediaType = Video`) | Ne jamais le changer (même raison) ; apparaît dans la rangée « Vidéos » de la recherche (`jellyfin12-study.md` §3.4). `Clip` : voir §6 bis |
| `ChannelItemInfo.Id` donc `ExternalId` (**RS-M3**) | `hex(HMAC-SHA256(cléIdentité, "odysee:item:" + claim_id))[0..32]` (32 caractères hexadécimaux minuscules) | Stable tant que la clé est stable, clé des UserData, **non calculable sans la clé**. L'Id Jellyfin (`GetNewItemId(ExternalId + "Odysee" + "16")`, `ChannelManager.cs` L941-951) ne l'est donc pas non plus |
| `ProviderIds["Odysee"]` | `claim_id` | Permet de retrouver le claim d'un élément (§1 b). Visible des seuls utilisateurs authentifiés qui voient l'élément |
| Id des dossiers fixes | `trending`, `recent` | Constantes publiques (contenu public, aucun oracle) |
| Id du dossier de conservation | `ExternalId = retention:<génération>` (§3 bis) ; Id Jellyfin du dossier (créé par le plugin, §3) = Guid tiré des 16 premiers octets de `HMAC-SHA256(cléIdentité, "odysee:folder:retention")` | Préfixe constant analysable, suffixe incrémenté à chaque rafraîchissement ; Id non calculable sans la clé |
| Id des dossiers par utilisateur (phase 5, §4) | `u:<HMAC-SHA256(cléIdentité, "odysee:folder:user:" ‖ userId)[0..26] en base32>:<liste>:<génération>` | Préfixe `u:` analysable, partie opaque sous le domaine « dossier » |
| Id des dossiers de recherche | `search:<empreinte>:<aléa>` (§7) | Jamais le terme en clair ; empreinte sous la clé de recherche (§7), distincte de la clé d'identité |

Séparation des domaines : `"odysee:item:"` pour les éléments, `"odysee:folder:"` pour les dossiers, `"odysee:check"`
pour la valeur de contrôle (§1 a). Une même entrée ne produit jamais le même condensat dans deux domaines.

Un test unitaire fige la formule avec une **clé de test fixe** (valeur attendue pour un `claim_id` et une clé donnés).
Toute modification du nom, du type, du domaine ou de la troncature fait échouer la CI.

#### 1 a. Clé d'identité (`DataPath/odysee/keys/identity.key`)

- `DataPath` désigne toujours `IApplicationPaths.DataPath`, résolu à l'exécution : il vaut `/config/data/data` dans
  l'image LinuxServer, et non `/config/data` (VÉRIFIÉ, L0.8, 2026-11-22 ; voir ADR-004, Contexte).
- 32 octets aléatoires (`RandomNumberGenerator`), créés au premier démarrage seulement.
- Dossiers `DataPath/odysee` et `keys/` créés en **0700** avant tout fichier, fichier en **0600** dès la création
  (`UnixCreateMode`, fichier temporaire compris), écriture atomique (temporaire dans le même dossier, vidage, puis
  renommage). Mêmes règles que l'ADR-004 §3 (RS-M7).
- Jamais dans `PluginConfiguration`, jamais journalisée, jamais renvoyée par une API.
- **Jamais régénérée silencieusement.** Une nouvelle clé change tous les `ExternalId`, donc orpheline toutes les
  reprises (`BaseItem.cs` L1766-1778) et crée des doublons. Au démarrage :

  | Situation | Comportement |
  |---|---|
  | Clé absente, aucun élément Odysee en base, aucune valeur de contrôle en configuration | Premier démarrage : clé créée, valeur de contrôle `hex(HMAC(clé, "odysee:check"))[0..16]` (non secrète) écrite dans `PluginConfiguration` |
  | Clé illisible, de mauvaise taille ou aux droits non corrigeables | **Canal désactivé** (`IsEnabledFor` faux, recherche muette, relais refusé), erreur au démarrage, alerte sur la page d'administration (ADR-006) |
  | Clé absente **alors que** des éléments Odysee existent en base ou qu'une valeur de contrôle est configurée (cas d'une restauration : la sauvegarde de Jellyfin ne copie pas `DataPath/odysee`, `BackupService.cs` L407-456, alors que la restauration recopie `Data`, L156) | Même chose : canal désactivé et alerte. L'administrateur restaure le fichier, ou accepte explicitement une nouvelle clé (action d'administration qui annonce la perte des reprises) |
  | Clé présente mais incohérente : valeur de contrôle différente, ou `HMAC(clé, claim)` différent de l'`ExternalId` pour un échantillon de 5 éléments Odysee en base (claim lu dans `ProviderIds["Odysee"]`) | Même chose |

- **Seuls les éléments au nouveau format comptent** pour ces contrôles : un « élément Odysee en base » est un élément
  du canal Odysee dont l'`ExternalId` a la forme nouvelle (32 hexadécimaux minuscules). Les éléments hérités du
  prototype (`ExternalId` = `claim_id` de 40 hexadécimaux) ne déclenchent ni l'alerte de clé absente ni l'échantillon
  de cohérence. Ce sont des restes de l'environnement de test : ils sont purgés au listage suivant (`deadIds`), et leurs
  reprises sont perdues (environnement de test seulement, aucune installation hors test n'existe).
- La clé doit figurer dans la documentation de sauvegarde et de restauration (ADR-004 §3).

#### 1 b. Retrouver le claim depuis l'`ExternalId`

- Le rappel dynamique reçoit `item.ExternalId` (`ChannelManager.cs` L392-393), qui n'est plus le claim. Le plugin
  calcule l'Id Jellyfin par `ILibraryManager.GetNewItemId(externalId + "Odysee" + "16", typeof(Video))`
  (`ILibraryManager.cs` L545), lit l'élément (`GetItemById`, L201), puis `ProviderIds["Odysee"]`.
- Il valide le format du claim (40 hexadécimaux minuscules) et vérifie **en temps constant** que
  `HMAC(clé, "odysee:item:" + claim)` tronqué vaut l'`ExternalId`. Sinon : liste vide, aucun appel réseau.
- Un dictionnaire borné en mémoire (`ExternalId → claim`, rempli au mapping) évite la lecture en base dans le cas
  courant ; il n'est qu'un cache, la vérification HMAC s'applique toujours.
- Même règle pour le fournisseur d'images (ADR-005 §1) et la conservation (§3).

#### 1 c. Refus anonymes indiscernables d'un Id inconnu

- Pour une requête **anonyme** (aucun claim `Jellyfin-UserId`), **tout refus du plugin** sur un élément Odysee
  produit exactement la réponse d'un Id inconnu : le plugin lève `ResourceNotFoundException`
  (`MediaBrowser.Common/Extensions/ResourceNotFoundException.cs` L8), que l'hôte rend en 404 `text/plain`
  (`ExceptionMiddleware.cs` L93-98, L132). Jamais de 401 ni de 403 distinctifs (ADR-003 §3a). **Amendé le
  2026-11-23 (résultats L7)** : pour les routes de flux, le plugin exécute l'action de l'hôte avec un Id aléatoire au
  lieu de lever l'exception, ce qui reproduit la réponse « Id inconnu » propre à chaque route (parité vérifiée sur
  16 routes, ADR-003 §3a).
- Le refus d'un utilisateur authentifié pour défaut de visibilité (`IsVisibleStandalone` faux) suit la même règle.
- Limite : `GET /Items/{id}/Images/{type}` reste anonyme dans l'hôte (`ImageController.cs` L552-553) ; le plugin ne le
  filtre pas, car les clients chargent les images sans jeton. La protection repose sur l'Id non calculable.

### 2. Arborescence du canal : identique pour tous les utilisateurs

- Racine (sans `IHasCacheKey`) : **« Tendances »** et **« Récents »**, 20 éléments chacun. `ChannelManager` ne transmet
  ni `StartIndex` ni `Limit` (`jellyfin12-study.md` §2.1), donc chaque dossier renvoie sa liste complète.
- **Aucun dossier propre à un utilisateur dans l'arborescence du canal**, ni à la racine, ni en dessous. Preuve, par la
  purge décrite plus haut :
  1. le listage de Bob calcule `existingIds` sur les enfants visibles par Bob ;
  2. les dossiers propres à Alice sont visibles par Bob (aucun filtre de propriétaire) ;
  3. ils sont donc absents du résultat de Bob, puis supprimés avec leurs enfants.

  Chaque listage d'un utilisateur effacerait ainsi les dossiers des autres, ce qui détache leurs UserData et efface
  leurs miniatures.
- Sous-dossiers par chaîne Odysee (catalogue public) : plus tard, sous un dossier fixe, s'ils sont partagés par tous.

### 3. Conservation : les éléments ayant une progression ne disparaissent plus

**Mécanisme : registre de conservation + dossier caché sans parent `retention`, reconstitué après chaque suppression.**

1. **Registre** (`RetentionRegistry`, fichier `DataPath/odysee/retention.json`, droits 0600).
   - Il contient une liste de `claim_id` avec leur date de dernière activité. **Aucun Id utilisateur.**
   - Il est alimenté par `IUserDataManager.UserDataSaved` pour les éléments Odysee dont l'état devient « reprise en
     cours » (`PlaybackPositionTicks > 0` et non vu), « vu » ou « favori Jellyfin ».
   - Le plugin ne fait que lire `UserItemData` : il n'écrit jamais dans les UserData et ne modifie jamais la base
     directement.
2. **Dossier `retention`** : `Folder` **sans parent**, `ChannelId` = canal Odysee, `ExternalId = "retention:<n>"`
   (génération, voir §3 bis), nom neutre. Il est créé par `ILibraryManager.CreateItem(folder, null)`, comme le dossier de recherche du prototype, qui
   s'est montré visible et lisible en conteneur (ligne 8). Il est invisible dans la navigation, et protégé de
   `CleanDatabaseScheduledTask` (pas de parent, donc jamais « parent mort »). VÉRIFIÉ (L0.6, 2026-11-22) : enfant
   recréé avec `ParentId` = dossier `retention`, dossier et enfant intacts après nettoyage et redémarrage.
3. **Contenu du dossier** (`GetChannelItems(FolderId = "retention")`) : les claims du registre **qui ne sont pas en
   base, ou qui sont déjà enfants de `retention`**. Ils sont hydratés par `claim_search` avec `claim_ids`, par lots de
   50, sans appel de flux. Cette règle ne « vole » jamais un élément encore présent dans « Tendances » ou dans une
   recherche (pas de bascule de parent inutile). Un élément déjà enfant de `retention` reste dans le résultat tant
   qu'il est dans le registre, sinon il serait purgé.
4. **Déclencheur** : `ILibraryManager.ItemRemoved` pour un élément Odysee dont le claim est dans le registre. Le plugin
   attend 30 s (anti-rebond), puis lance en tâche de fond `IChannelManager.GetChannelItemsInternal(ParentId =
   retention)`.
   - L'élément est recréé avec le **même Id** et le même `ExternalId` (HMAC du claim sous la clé d'identité, §1 ; le
     registre ne contient que des `claim_id`, l'`ExternalId` est recalculé) ; ses UserData sont rattachées au
     rafraîchissement (fait cité plus haut). Si la clé d'identité est absente ou incohérente (§1 a), la conservation
     est suspendue avec le canal.
   - **L'élément recréé n'apparaît plus dans « Reprendre »** (ni dans les autres requêtes utilisateur récursives),
     de façon durable et non plus « pendant quelques secondes » : son `TopParentId` est nul (Contexte, L0.6). Limite
     acceptée par l'humain le 2026-11-22 (point 6).
   - **Jamais d'appel réentrant** depuis `GetChannelItems` (verrou global, L54/L833).
   - Une tâche quotidienne repasse aussi le dossier, pour rattraper un événement manqué, par exemple au redémarrage.
5. **Élagage du registre** (tâche quotidienne). Un claim est conservé si au moins un utilisateur
   (`IUserManager.GetUsers()` + `IUserDataManager.GetUserData`) a sur lui :
   - une reprise en cours ;
   - un « vu » de moins de 30 jours (réglage administrateur) ;
   - un favori Jellyfin.

   Plafond : 2 000 claims, les plus anciens étant retirés en premier. Un claim retiré du registre est purgé du dossier
   au listage suivant. Ses UserData restent détachées, puis rattachées si l'élément réapparaît un jour.
6. **Point d'accès pour l'utilisateur : limitation acceptée (L0.6, décision humaine du 2026-11-22).**
   - **Ce que la conservation garantit** : le même Id, la progression (`PlaybackPositionTicks`) et la reprise. Quand
     l'utilisateur rouvre la vidéo, par la recherche globale ou par tout chemin qui la désigne par son Id, la lecture
     repart de la position enregistrée par Jellyfin. VÉRIFIÉ (L0.6, 2026-11-22).
   - **Ce qu'elle ne garantit pas** : un élément conservé (sorti de « Tendances » ou de « Récents ») ou trouvé par la
     recherche **n'apparaît pas dans la rangée « Reprendre »**. VÉRIFIÉ (L0.6, 2026-11-22), cause dans le Contexte.
     Un élément encore présent dans « Tendances » ou « Récents » y apparaît normalement (`prototype-results.md`
     ligne 9b, témoin de L0.6).
   - Les filtres globaux « Favoris » et « Vus » reposent sur le même type de requête récursive : ces éléments en sont
     **très probablement exclus aussi** (déduit du même filtre `TopParentIds` ; absence observée dans
     `Filters=IsResumable` et `IncludeItemTypes=Video`, filtres « Favoris » et « Vus » eux-mêmes **NON VÉRIFIÉS**).
     Ils ne sont donc pas présentés comme points d'accès.
   - **Il n'y a pas de dossier « En cours » navigable dans le canal.** Ce dossier serait commun à tous les
     utilisateurs : Bob y verrait ce qu'Alice regarde (fuite, raison du choix humain) ; une version par utilisateur
     serait purgée par les autres (§2).
   - La limite figure dans la documentation utilisateur et dans la matrice des exigences (README §4).

### 3 bis. Dossiers rafraîchis à la demande : suffixe de génération (contre le cache de 3 h)

- **Problème** : un rafraîchissement à la demande (conservation, recherche relancée, listes par utilisateur) arrivé
  moins de 3 h après le précédent tombe sur un fichier de cache frais. Il ne recrée rien (fait cité dans le Contexte).
  Sans correction :
  - un élément conservé supprimé une seconde fois ne serait pas recréé (sa reprise resterait détachée) ;
  - une recherche purgée puis relancée dans les 3 h serait vide.
- **Décision** : l'`ExternalId` de ces dossiers porte un **suffixe de génération**, et le canal analyse les préfixes
  (`retention:`, `search:`, `u:`) en ignorant le suffixe.
  - **Conservation** : avant chaque rafraîchissement, `ExternalId` passe de `retention:<n>` à `retention:<n+1>`, par
    l'API officielle (`folder.UpdateToRepositoryAsync`). L'Id du dossier ne change pas, le nom du fichier de cache
    change. Le compteur `n` est persisté dans le registre.
  - **Recherche** : `search:<empreinte>:<aléa>`, avec un nouvel aléa à chaque création de dossier. La correspondance
    (utilisateur, terme) → dossier reste en mémoire (§7).
  - **Listes par utilisateur** (§4) : même traitement.
- **Écarté** : un compteur dans `IHasCacheKey`. Il invaliderait le cache de **tous** les dossiers, y compris
  « Tendances », d'où des purges et des recréations en série.
- Les anciens fichiers de cache, petits, sont supprimés par `DeleteCacheFileTask` au bout de 30 jours
  (`DeleteCacheFileTask.cs` L83-87).
- **VÉRIFIÉ (L0.6, 2026-11-22)** pour la conservation : seconde suppression 4 min après la première, recréation par
  `retention:2` (`gen=2`), même Id. Le contrôle inverse (sans suffixe, recréation bloquée par le cache de 3 h) n'a pas
  été rejoué : il reste **déduit du code** (Contexte).

> Le §5.4 interdit de créer un système de favoris indépendant. Le favori Jellyfin est un mécanisme natif du serveur :
> il n'est pas créé par le plugin, qui s'en sert seulement pour empêcher l'élément de disparaître. Il n'est jamais
> présenté comme un favori Odysee.

### 4. Contenu par utilisateur (abonnements, favoris Odysee, playlists, historique) : conception pour la phase 5 et suivantes

- **En V1 : aucun contenu par utilisateur.** Le mode anonyme seul est disponible en attendant le `client_id`
  (`docs/decisions.md`, 2026-11-19).
- **Conception retenue pour la suite** (à prototyper au lot L5-0) :
  1. **Matérialisation** : un dossier caché sans parent **par utilisateur et par liste**, avec
     `ExternalId = "u:<empreinte opaque de l'utilisateur>:subs:<génération>"` (HMAC de l'Id utilisateur sous la clé
     d'identité, domaine `"odysee:folder:user:"`, §1).
     - Sa purge ne touche que ses propres enfants.
     - Les éléments sont partagés : ce sont des métadonnées publiques Odysee.
     - Un même claim présent chez Alice et chez Bob change de parent à chaque listage. S'il est purgé d'un dossier, il
       est recréé au listage suivant de l'autre, et sa reprise est conservée grâce au rattachement par `ExternalId` et
       au registre de conservation.
     - Ce mouvement de parents est **accepté** et mesuré au prototype.
  2. **Navigation** : une **playlist Jellyfin par utilisateur**, appartenant à cet utilisateur (« Odysee —
     Abonnements »), maintenue par le plugin via `IPlaylistManager`. Elle n'est visible que de son propriétaire
     (`Playlist.cs` L234-260).
     - L'appartenance d'Alice à ses abonnements n'est ainsi jamais exposée à Bob.
     - Les clients prioritaires affichent les playlists dans leurs vues natives : **NON VÉRIFIÉ** pour Android TV.
  3. **Jamais de contenu privé matérialisé** : collections non publiées, contenus `c:unlisted`, historique Odysee
     brut. Tout élément en base est visible par tous ceux qui voient le canal (`jellyfin12-study.md` §2.3).
  4. **Conséquence sur la reprise** : la progression reste par utilisateur (UserData), indépendante du dossier ou de la
     playlist qui a fait entrer l'élément en base. Elle survit aux changements de parent grâce au registre (§3).
  5. **Purge à la déconnexion ou à la suppression de l'utilisateur (RS-M6)** : liste explicite, exécutée après le
     passage de la pierre tombale du magasin de secrets (ADR-004 §4) :
     - la ou les playlists Odysee de l'utilisateur (`IPlaylistManager`) ;
     - ses dossiers `u:` (`ILibraryManager.DeleteItem`, enfants compris) ;
     - ses dossiers de recherche (§7) et ses entrées empreinte → terme ;
     - ses entrées de caches indexées par son empreinte (ADR-004 §5) et ses compteurs de quota.
- **Écarté** : un `FolderId` propre à l'utilisateur sous un dossier commun, avec `IHasCacheKey` (purge croisée, §2).

### 5. Contenu mature (M4)

- **Exclu par défaut partout**, et ce n'est pas réglable par un utilisateur.
  - Catalogue : `claim_search not_tags`, avec la liste matures du frontend (`FE/ui/constants/tags.ts`). Le prototype
    n'en reprenait qu'une partie (`mature`, `nsfw`, `porn`, `xxx`) ; la liste complète est à recopier par l'expert
    Odysee, son exhaustivité est **NON VÉRIFIÉE**.
  - Recherche : `nsfw=false` côté lighthouse (`api-inventory.md` §2.1).
  - **Défense en profondeur** : la garde réévalue les tags normalisés (ADR-003 §9) au mapping et à la lecture.
- **Limite documentée** : seuls les tags du claim sont vus. Une chaîne entière marquée mature, ou une vidéo mal
  marquée, passe le filtre.
- **Note v0.3.0 (2026-11-25) : A4 abrogée par l'utilisateur.** Plus aucune `OfficialRating` n'est posée (vidéos,
  dossiers, canal : `ParentalRating = GeneralAudience`, soit une note nulle, `ChannelManager.cs` L523-532, v12.4) ; le
  réglage est supprimé. L'hôte ne recopie `OfficialRating` que sur un élément NOUVEAU (`ChannelManager.cs` L1027-1040) :
  les éléments déjà en base sont nettoyés une fois par `StoredItemMaintenance`. Conséquence : un profil qui bloque les
  « éléments non classés » ne voit pas le contenu Odysee. Le paragraphe ci-dessous est historique.
- **`OfficialRating`** (historique, v0.1-v0.2) : chaque élément reçoit une classification fixe, choisie par l'administrateur, et le canal la
  même `ParentalRating`.
  - Raison : un contenu non noté dépend du réglage « bloquer les éléments non notés » de chaque utilisateur, alors
    qu'une note permet au parent de restreindre l'accès par l'âge maximal habituel.
  - **Valeur par défaut proposée : `PG-13`** (contenu généré par des tiers, non modéré). C'est l'**arbitrage humain A4**.
  - Les éléments de recherche, sans parent dans la navigation, portent leur propre note : ils ne dépendent d'aucun
    héritage.

### 6. Contenus payants, réservés aux membres, en location : affichés comme indisponibles

- **Décision** : quand un tel claim apparaît dans un résultat (recherche, et plus tard chaînes ou abonnements), il est
  **affiché comme indisponible** plutôt que caché :
  - titre préfixé `[Payant]`, `[Membres]` ou `[Location]` ;
  - première ligne de la description : « Contenu payant sur Odysee : lecture impossible dans Jellyfin. Aucun achat
    n'est jamais effectué par Jellyfin. », suivie du lien odysee.com ;
  - tag `odysee:indisponible` ;
  - **aucune source de lecture** : le rappel dynamique renvoie une liste vide après la garde (ADR-003 §2), sans jamais
    appeler `get` ni la voie RSS ;
  - `PlaybackInfo` renvoie `NotAllowed` (ADR-003 §7).
- C'est la meilleure réponse possible au §5.2/§7.4 avec les clients natifs. Le bouton « Lecture » reste affiché par les
  clients (le serveur ne peut pas le masquer), mais il produit une erreur explicite, et le titre annonce
  l'indisponibilité avant le clic.
- « Tendances » et « Récents » gardent `fee_amount "<=0"` et `not_tags c:*` côté requête : ces listes servent à
  découvrir du contenu lisible. Réglage administrateur « Afficher les contenus payants et réservés aux membres comme
  indisponibles » (activé par défaut ; désactivé, ils sont exclus comme dans le prototype) : **arbitrage A5**.
- `c:unlisted` (non répertorié) et les contenus programmés restent **exclus**. Un contenu non répertorié ne doit pas
  être exposé, et un contenu programmé n'a pas encore d'existence publique.
- Le lien odysee.com de la description est **construit par le plugin** à partir du nom et du `claim_id` validés
  (garde, ADR-003 §9), jamais recopié d'un champ de l'éditeur (§6 bis).
- **Pour un utilisateur connecté (phase 5) disposant d'un achat ou d'une adhésion** : la lecture reste **impossible**.
  - La lecture serveur à serveur des contenus protégés n'est pas vérifiée et est probablement bloquée
    (`api-inventory.md` §7) ; la voie RSS renvoie 404 pour ces claims (§4.3).
  - Les droits peuvent être *lus* (`customer/list`, `membership_v2/check`), et le message peut le dire (« acheté sur
    Odysee — lecture impossible via Jellyfin »).
  - Exigence §1.8 : **partielle** (affichage et vérification des droits possibles, lecture impossible sans voie
    officielle d'Odysee).

### 6 bis. Champs produits : aucune URL d'éditeur, texte brut, pas de sonde de l'hôte (RS-F1, RS-F7)

- **Aucune URL fournie par un éditeur dans aucun champ produit** (`ChannelItemInfo` et `MediaSourceInfo`), et pas
  seulement dans `ImageUrl` (ADR-005 §1). En particulier `People` : `PersonInfo.ImageUrl` serait recopiée sur l'entité
  Personne (`LibraryManager.cs` L3915-3921, appelé par `ChannelManager.cs` L1165-1167), puis téléchargée par
  `ConvertImageToLocal` via `GET /Persons/{name}/Images/{type}`, route anonyme (`ImageController.cs` L1176-1177) : c'est
  E1 par une autre porte. Le plugin ne remplit **pas** `People` en V1 ; la chaîne Odysee va dans `Studios` (texte).
- **Test par réflexion** : il parcourt toutes les propriétés de type `string`, collection de `string` ou objet imbriqué
  (`PersonInfo`, `MediaSourceInfo`, `MediaStream`) des objets produits par `ClaimMapper` à partir d'une fixture dont
  **chaque** champ texte de l'éditeur contient une URL piège (`https://piege.invalid/…`), et échoue si la chaîne piège
  apparaît ailleurs que dans la liste blanche :
  - `Overview`, après conversion en texte brut (ci-dessous), où l'URL n'est qu'un texte non cliquable ;
  - aucune autre exception. Le lien odysee.com construit par le plugin (§6) et `HomePageUrl` (si renseigné, construit
    par le plugin à partir du `claim_id`, jamais de l'éditeur) ne contiennent jamais la chaîne piège.
- **`ISupportsMediaProbe` : jamais.** Sa présence ferait enregistrer des sources et sonder l'élément par l'hôte
  (`ChannelManager.cs` L1016, L1177), donc ffprobe sur une source distante. Un test d'architecture vérifie que
  `OdyseeChannel` ne l'implémente pas.
- **`ContentType = Clip`** (`ChannelMediaContentType`, donc type `Video`, `ChannelManager.cs` L1006-1012) : pas de
  `Movie` ni d'`Episode`, que les fournisseurs de métadonnées tiers chercheraient à identifier (ils sont actifs pour un
  élément de canal quand `EnableMediaSourceDisplay` est faux, `BaseItemManager.cs` L36-37, L58-62).
- **`Overview` en texte brut (RS-F7)** : jellyfin-web 10.11 rend l'`Overview` en Markdown avec HTML autorisé puis
  DOMPurify (`itemDetails/index.js` L896, d'après la revue) ; le comportement de jellyfin-web 12.4 est
  **NON VÉRIFIÉ**. Le plugin convertit donc la description en texte brut :
  - suppression des balises et des entités HTML décodées puis réencodées en texte ;
  - neutralisation de `![` (image Markdown, qui provoquerait un GET du navigateur vers un hôte de l'éditeur) et de
    `<` (remplacé par `‹` ou échappé) ;
  - liens Markdown `[texte](url)` réduits à `texte (url)` non interprétables ;
  - longueur bornée (4 000 caractères).

### 7. Cycle de vie des résultats de recherche (M5)

| Aspect | Décision |
|---|---|
| Dossier | Un dossier caché **sans parent par (utilisateur, terme)** : `ExternalId = "search:" + empreinte + ":" + aléa`, avec empreinte = `base32(HMAC-SHA256(clé_recherche, userId ‖ 0x00 ‖ terme_normalisé))[0..26]` et un aléa neuf à chaque création (§3 bis). Id = `GetNewItemId("odysee-search:" + empreinte + ":" + aléa, typeof(Folder))` |
| Terme | **Jamais stocké en base ni sur disque.** Table empreinte → terme en mémoire seulement (durée de vie de 1 h). Après un redémarrage, le dossier sans entrée renvoie une liste vide : ses enfants sont purgés, ce qui est acceptable pour une recherche |
| Clé de recherche | 32 octets aléatoires, `DataPath/odysee/keys/search.key`, droits 0600 (créée sous les règles de l'ADR-004 §3, RS-M7), jamais dans la configuration. Sans la clé, Bob ne peut pas calculer le dossier d'Alice. **Distincte de la clé d'identité (§1 a)** : les dossiers de recherche sont éphémères, si bien que cette clé peut être régénérée sans dommage (les dossiers existants sont purgés), alors que la clé d'identité ne doit jamais l'être |
| Éléments | Partagés (métadonnées publiques). **Pas de bascule de parent** : le listage du dossier ne renvoie que les claims **absents de la base**, ou déjà enfants de ce dossier. Le fournisseur renvoie les Id de **tous** les résultats, y compris ceux déjà en base, calculés par la formule du §1 (HMAC sous la clé d'identité, puis `GetNewItemId`) et vérifiés en base |
| Utilisateur (RS-M5) | Déterminé **uniquement** par `OdyseeIdentityResolver` (ADR-004 §5) à partir du claim `Jellyfin-UserId` du principal de la requête, et non de `SearchProviderQuery.UserId`. Celui-ci vient du paramètre `userId` (`ItemsController.cs` L263-265, L360-363), qu'un administrateur peut faire désigner un autre utilisateur (`RequestHelpers.cs` L67-85) ; une clé API donne `Guid.Empty`. Si `SearchProviderQuery.UserId` diffère du principal, ou si la requête vient d'une clé API ou est anonyme : recherche traitée en **anonyme** (aucun dossier par utilisateur, quotas de l'anonyme). Le principal est lu par `IHttpContextAccessor` (enregistré par l'hôte, `Startup.cs` L67 ; résolution depuis un fournisseur découvert par `GetExports` : déduite du code, **NON VÉRIFIÉE**, L0.11). En repli, sans contexte HTTP : recherche anonyme |
| Visibilité entre utilisateurs | Le fournisseur ne renvoie les Id qu'à l'utilisateur qui recherche, après `Channel.IsVisible(user)` et `IsParentalAllowed`. Fuite résiduelle documentée : un élément matérialisé reste trouvable par la recherche SQL de Jellyfin pour un autre utilisateur qui voit le canal. Bob peut donc apprendre qu'une vidéo publique X a été matérialisée par quelqu'un. Il ne peut pas connaître le terme |
| Quota | Au plus 20 éléments par dossier ; **10 dossiers par utilisateur, 50 au total** ; éviction du moins récemment utilisé. Ces valeurs sont provisoires et **à mesurer** (RS-F9, lot L12) : nombre de dossiers réellement créés par une session de recherche Web et Android TV, coût en base |
| Quota de nouveaux termes (RS-H1) | Au plus **6 nouveaux termes par utilisateur et par 10 min** (un terme déjà en cache 5 min ne compte pas) et 20 pour l'anonyme pris globalement ; au-delà, le fournisseur ne renvoie que les résultats déjà en base, sans appel Odysee, et compte un refus par empreinte d'utilisateur (ADR-006 §3). Empêche un compte d'épuiser le budget API du foyer par des recherches en rafale |
| Purge | Tâche de fond toutes les 15 min : suppression (`ILibraryManager.DeleteItem`, API officielle) des dossiers non utilisés depuis plus de 1 h, ce qui purge aussi leurs enfants restés sous ce parent. Les claims du registre de conservation sont recréés sous `retention` par le mécanisme du §3 |
| « Reprendre » (L0.6) | **Limitation acceptée** (décision humaine du 2026-11-22) : un élément matérialisé par la recherche a `TopParentId = NULL` et n'apparaît pas dans « Reprendre », même après une lecture partielle. Sa progression et sa reprise sont conservées (rouvrir la vidéo depuis la recherche reprend à la bonne position). VÉRIFIÉ (L0.6, 2026-11-22, élément `cf1b…` d'un dossier de recherche, reprise posée par `POST /UserItems/{id}/UserData`) |
| Miniatures | Supprimées avec l'élément (dossier de métadonnées, `LibraryManager.cs` L557-579) |
| Concurrence | Une seule matérialisation en cours par (utilisateur, terme), partagée par les ~7 requêtes du Web et les ~15 d'Android TV (`jellyfin12-study.md` §3.4). Les réponses Odysee (lighthouse + `claim_search`) sont en cache 5 min **par terme**, communes à tous les utilisateurs, pour ne pas multiplier les appels |
| `CanSearch` | Repris du prototype : terme de 3 caractères ou plus, `Video` demandé ou aucun type, `MediaTypes` vide ou `Video`, `ParentId` vide ou égal au canal |
| Erreurs (RS-M4) | `SearchAsync` **ne lève jamais**, annulation comprise : `SearchManager` intercepte `Exception`, y compris `OperationCanceledException`, et journalise en Warning **avec le terme** (`SearchManager.cs` L319-323). Le fournisseur intercepte tout, renvoie la liste partielle disponible (§8) et compte l'erreur |
| Score | ≤ 40, pour ne pas écraser les correspondances locales (SQL : 100/80/75/50) |
| Recherche par URL ou par Id | Si le terme est une URL `odysee.com/...`, une URL `lbry://...` ou un `claim_id` de 40 caractères hexadécimaux, `resolve` ou `claim_search claim_ids` remplace lighthouse (§5.3 : « identifiants, URL ») |

### 8. Premier appel de recherche presque vide : attente bornée couvrant le rafraîchissement de création

- **Causes : VÉRIFIÉ (L0.9, 2026-11-22)**, deux causes mesurées avec des horodatages (`l0-results.md` L0.9) :
  1. **Abandon du client.** Le fournisseur attend la matérialisation avec le jeton d'annulation de la requête HTTP
     (`ItemsController.cs` L370). Avec `curl --max-time 0.5`, l'attente est interrompue après 492 ms par une
     `OperationCanceledException`, que `SearchManager` avale (`SearchManager.cs` L319-323) : Warning
     `Search provider "Odysee" failed for term "…"` et liste vide. La matérialisation continue (fin à 1 434 ms) et
     profite à l'appel suivant (20 Id en 3 ms).
  2. **Éléments créés mais pas encore rafraîchis.** Sans abandon, le fournisseur renvoie **20 Id** dès le premier appel
     (1,4 à 2,1 s), mais la requête utilisateur `/Items?ids=…` de la recherche n'en montre que **1 à 3**. Les autres
     apparaissent au rythme du rafraîchissement de création (5, 7, 9, 18 puis 20 éléments en 6 à 20 s). Ils sont
     pourtant en base et visibles par `ParentId` ou par `/Users/{id}/Items/{id}`. Le prédicat exact qui les masque
     n'a pas été identifié : **NON VÉRIFIÉ**.
- **Décision** :
  1. Le fournisseur attend la matérialisation partagée **au plus 6 s** (réglage technique de 2 à 10 s). Il ignore
     l'annulation de la requête pour ne pas perdre le travail, mais pas pour rendre la main : à l'annulation, il
     **rend la liste partielle sans lever** (RS-M4), pour que le terme n'apparaisse pas dans le Warning de l'hôte.
     Le Warning `Search provider "Odysee" failed` observé en L0.9 vient de ce que le prototype laissait remonter
     l'exception d'annulation : c'est **exactement le comportement interdit par RS-M4** (V13), et non un comportement
     normal à tolérer.
  2. **L'attente bornée couvre aussi le rafraîchissement de création des éléments renvoyés** (L0.9, seconde cause) :
     un élément n'est rendu « disponible » qu'une fois rafraîchi (images comprises), sinon la requête de recherche ne
     le montre pas. Mécanisme à valider au lot L5 : rafraîchir soi-même les éléments créés avant de rendre la main
     (par l'API officielle du gestionnaire de fournisseurs), ou au minimum les mettre en file en priorité haute.
     Sans cela, le premier appel restera presque vide même dans les 6 s.
  3. À l'échéance, il renvoie les Id **déjà disponibles** : résultats déjà en base, et éléments créés **et
     rafraîchis** au fil de l'eau, grâce à une matérialisation incrémentale qui publie les Id au fur et à mesure.
  4. **L'entrée « en vol » (matérialisation partagée par utilisateur et terme) n'est jamais retirée tant que la
     matérialisation continue**, en particulier pas dans un `finally` du fournisseur qui rend la main ou qui est
     annulé. Défaut du prototype observé en L0.9 : l'entrée était retirée à l'abandon du client alors que la
     matérialisation se poursuivait, si bien qu'un appel suivant pouvait relancer une seconde matérialisation. Elle
     est retirée par la matérialisation elle-même, à sa fin (succès, échec ou délai Odysee).
  5. La matérialisation se termine en arrière-plan et met son résultat en cache 5 min.
  6. Compteurs « recherche servie partiellement » et « durée de matérialisation » (ADR-006).
- Le délai de 6 s reste sous l'attente observée sur le Web (résultats en 2 à 3 s au troisième appel, ligne 8). La
  matérialisation de 20 éléments est bornée par les délais Odysee (15 s) et par le disjoncteur (ADR-001 §5).

## 9. Canaux privés par utilisateur (v0.2.0, étape A)

Sources : `docs/phase3/v02-spike-results.md` (S1 à S7, conteneur), jellyfin v12.4 (`83d0d0e`). Plan :
`bright-munching-wall.md` (décisions de l'utilisateur : historique par utilisateur invisible des autres, couvrant toutes
les vidéos regardées).

**Modèle.**
- Le plugin enregistre toujours **32** `IChannel` (`ItemIdentity.MaxSlots`), un par emplacement
  (`PluginServiceRegistrator`). La capacité réglable `UserChannelSlots` (2 à 32, 12 par défaut) ne limite que les
  **nouvelles** affectations, à chaud, sans redémarrage. Réduire la capacité ne retire jamais un emplacement affecté.
  Raison de ne pas enregistrer seulement N canaux : un canal sans fournisseur est effacé avec tous ses éléments par
  la tâche de l'hôte après l'analyse de la médiathèque (`ChannelPostScanTask.cs` L44-95).
- `IsEnabledFor(userId)` n'est vrai que pour le propriétaire de l'emplacement (`ChannelManager.cs` L219-237). Il affecte
  le premier emplacement libre à la première requête d'un utilisateur (S3), et seulement si (revue sécurité v0.2, M3,
  `SlotAssignment`) : l'utilisateur existe (`IUserManager.GetUserById`), n'est pas désactivé, a accès au canal de
  l'emplacement selon sa politique de canaux (même règle que `Channel.IsVisible`, `Channel.cs` L28-42), et c'est le
  principal de la requête interactive en cours. Jamais depuis une tâche de fond (« Actualiser les chaînes ») ni pour un
  Guid quelconque : `HttpContext` se propage aux tâches lancées depuis une requête, seule l'égalité du principal
  compte. Même règle pour la recherche `ody:`. Pool plein : pas de canal Odysee pour cet utilisateur, sans erreur ;
  l'état est affiché à l'administrateur (`/Odysee/Admin/Stats`, `PrivateChannels`, avec les index des emplacements
  affectés). `POST /Odysee/Admin/Slots/Release` (`RequiresElevation`, `{"Slot":n,"Confirm":"RELEASE_PRIVATE_CHANNEL_SLOT"}`,
  aucun Id ni nom d'utilisateur) passe un emplacement en purge. Libération automatique après une longue inactivité :
  non faite (voir `docs/PLAN.md`).
- `UserSlotStore` (`DataPath/odysee/slots.json`, 0600, écriture atomique) : propriétaire = empreinte
  `HMAC(clé slots, "odysee:slot-owner:" + userId)`, jamais l'Id en clair ; génération d'affectation par emplacement,
  **tirée au hasard** à chaque affectation (16 précédentes gardées pour le recensement de la clé d'identité), jamais
  +1. Une affectation dont `slots.json` n'a pu être écrit est annulée (sinon, après un redémarrage, le suivant
  recevrait la même portée). Un emplacement libre dont le canal contient encore des lignes repasse en purge au lieu
  d'être affecté (sonde de la maintenance ; sonde en échec : aucune affectation).
  Fichier illisible, fichier absent alors que la clé `slots` existe, ou clé `slots` recréée : tous les emplacements
  passent en purge avec une génération neuve (jamais de redistribution, qui donnerait à un utilisateur le canal d'un
  autre, ni de génération qui repartirait de 1). Les noms de fournisseur sont aussi enregistrés dans `slots.json` :
  une clé `slots` illisible désactive les canaux sans changer leurs noms (sinon la tâche de l'hôte effacerait les
  canaux devenus sans fournisseur). Échec FERMÉ (revue v0.2, E1) : les Id de canal sont alors déduits de ces noms
  enregistrés, tout élément de ces canaux est étranger pour TOUS (filtre) et reste reconnu comme élément Odysee (garde
  de lecture : refus), aucune portée n'est rendue.
- Libération : événement `IEventConsumer<UserDeletedEventArgs>` (publié par `UserManager.cs` L415, résolu dans le
  conteneur par `EventManager.cs` L46-52) **et** balayage toutes les 5 min des utilisateurs existants. Le balayage lit
  la liste des utilisateurs sous le verrou du magasin et ne libère rien si elle est vide (hôte pas prêt) ou si plus de
  max(2, 25 %) des emplacements affectés partiraient d'un coup (alerte sans donnée personnelle + erreur récente ;
  libération manuelle possible). L'emplacement passe en `Purging` ; la maintenance supprime TOUS les éléments du canal
  par `ILibraryManager.DeleteItem` (même procédé que `ChannelPostScanTask.CleanChannel`), les registres
  (`retention-sNN.json`, `channels-sNN.json`) et les recherches en mémoire, puis le rend libre **seulement si les
  deux fichiers de registre ont bien disparu** (sinon nouvel essai au passage suivant). La suppression d'un registre
  prend la porte de ses écritures ; un registre est lié à la portée de son emplacement (champ `Scope`) : contenu d'une
  autre portée ou sans portée vidé, écriture ignorée si l'emplacement a été libéré ou réaffecté entre-temps. La
  playlist de l'utilisateur supprimé est supprimée par l'hôte (`UserController.cs` L164).

**Identité (remplace §1 pour les canaux privés).**

| Élément | Valeur |
|---|---|
| Nom de fournisseur (`IChannel.Name`) | `odysee-` + 20 hex de `HMAC(clé slots, "odysee:channel-name:" + emplacement)`. Jamais « Odysee » (piège S1 : `GetChannelProvider` compare aussi les noms sans casse, `ChannelManager.cs` L1195-1208). Test : `PrivateChannelTests.ProviderNames_AreOpaque_Unique_StableAndNeverTheDisplayName` |
| Nom affiché | « Odysee » : l'entité `Channel` est renommée par `ILibraryManager.UpdateItemAsync` et son champ `Name` verrouillé (`LockedFields`). `GetChannel` ne réécrit `Name` que s'il est vide (L502-505) |
| Portée | `s<emplacement>g<génération>` (`ItemIdentity.SlotScope`) |
| `ExternalId` d'une vidéo | `HMAC(cléIdentité, "odysee:slot-item:" + portée + ":" + claim_id)[0..32]` |
| `ExternalId` de TOUS les dossiers (fixes compris) | `HMAC(cléIdentité, "odysee:slot-folder:" + portée + ":" + clé)[0..32]`, clés `subscriptions`, `creators`, `trending`, `recent`, `search`, `kept`. Plus aucun Id constant (`trending`) |

Un nouvel occupant change de génération, donc de tous les Id : il n'hérite d'aucune ligne, même si la purge a échoué.
Défense en profondeur (revue v0.2, M1 e) : un élément du canal dont l'`ExternalId` ne se vérifie pas pour la portée
COURANTE (vidéo, dossier de chaîne, dossier fixe) est étranger pour tous, propriétaire compris.

**Racine du canal privé** : Abonnements, Chaînes (vides à l'étape A, remplis à l'étape B), Tendances, Récents,
Recherche, Conservées. Toute vidéo a le canal privé pour `TopParentId` : elle apparaît dans « Reprendre » de son seul
propriétaire, quelle que soit son origine (S4). Plus aucun dossier sans parent.
- **Recherche** : un seul dossier « Recherche » ; il liste l'union des recherches vivantes de l'utilisateur (mémoire,
  1 h), la plus récente d'abord. Le terme n'est jamais en base (aucun dossier par terme). Une recherche exige une
  identité de session égale à l'utilisateur demandé (plus de recherche anonyme). `SearchPurgeService` relit le dossier
  quand l'ensemble des recherches vivantes d'un emplacement change.
- **Conservées** (§3 adapté) : un registre par emplacement (`retention-sNN.json`), alimenté par les seules données du
  propriétaire ; une vidéo regardée qui sort de sa liste est recréée sous « Conservées » (même `ExternalId`, donc même
  Id et UserData rattachées).
- **Cache de 3 h** : `IHasCacheKey` = utilisateur + époque de l'emplacement. Le plugin incrémente l'époque avant chacun
  de ses listages de fond (remplace le suffixe de génération du §3 bis).
- **Historique** : playlist Jellyfin privée « Historique Odysee » par utilisateur (`IPlaylistManager`, S6) : toutes
  les vidéos du canal privé commencées ou vues, la plus récente d'abord (200 au plus). Mise à jour 10 s après
  `UserDataSaved`, reconstruite au démarrage puis toutes les 6 h. N'y sont ajoutés que des éléments du canal de
  l'emplacement (S6 : l'hôte accepte l'élément d'un autre utilisateur).

**Isolation : quatre couches (S2).**
1. Id non calculables (ci-dessus).
2. Garde du canal : un listage demandé par un autre utilisateur lève une exception (jamais de liste vide, qui
   purgerait les éléments du propriétaire) ; `UserId` vide accepté (tâches de l'hôte).
3. `BlockedChannels` : **non appliqué** (décision). Une liste non vide remplace le contrôle `EnableAllChannels` /
   `EnabledChannels` (`Channel.cs` L28-42) : un utilisateur limité à certains canaux d'autres plugins y retrouverait
   accès, et l'éditeur d'accès du tableau de bord ne le montre pas (S7). La couche 4 couvre les routes que
   `BlockedChannels` couvrait, et davantage.
4. Filtre MVC global `PrivateChannelAccessFilter` (ordre -1000, avant les filtres de lecture) : tout argument lié
   portant l'Id d'un canal privé, d'un dossier ou d'un élément dont le principal n'est pas le propriétaire est remplacé
   par un Id aléatoire, d'où exactement la réponse de l'hôte pour un Id inconnu ; les réponses `BaseItemDto`,
   `QueryResult<BaseItemDto>`, `SearchHintResult` et `SessionInfoDto` (`/Sessions` : `NowPlayingItem`,
   `NowViewingItem`, `PlaylistItemId`, `PlayState` remplacé par un état vide, entrées de `NowPlayingQueue`) sont
   filtrées. Clé API
   et anonyme ne sont propriétaires de rien. Corps de requête de l'hôte parcourus sur 3 niveaux (collections de DTO
   comprises) : toute propriété `Guid`, liste de `Guid` ou `string[]` de Guid, quel que soit son nom
   (`PlayRequestDto.PlayingQueue`, `PlaybackProgressInfo.NowPlayingQueue[].Id`…) ; corps de réglages (`*Policy`,
   `*Configuration`, `*Options`) jamais modifiés.
   VÉRIFIÉ en conteneur (2026-11-24) : bob contre les Id d'alice, réponses identiques à un Id inconnu sur
   `/Items/{id}`, `/Items?ids=`, `/Items?parentId=` (dossier et canal), `/Channels/{id}/Items` (racine et dossier),
   `/UserItems/{id}/UserData`, `/Users/{id}/Items/{id}`, `/Items/{id}/PlaybackInfo`, `/Videos/{id}/stream`,
   `/Items/{id}/Similar`, `/Items/{id}/Ancestors`.

**Résidus.**
- Contrôleur `Image` : seul le RENDU (GET/HEAD d'une route portant `{imageType}`, anonyme dans l'hôte) est exempté ;
  qui connaît l'Id d'un élément obtient sa miniature, comme en v0.1.0. L'Id n'est obtenable par aucune réponse filtrée.
  Les écritures d'image et `GET /Items/{id}/Images` (qui expose `ImageInfo.Path`) passent par le filtre (le caractère
  authentifié de cette dernière route est NON VÉRIFIÉ dans les sources de l'hôte ; à confirmer en conteneur).
- Un administrateur garde le pouvoir de Jellyfin d'agir **au nom** d'un utilisateur par des moyens hors API (base,
  fichiers) ; par l'API, son principal n'est propriétaire que de son propre canal.
- Les Guid feuilles (arguments ou propriétés) dont le nom contient `user`, `session`, `device`, `livestream`, `tuner`
  ou `provider` ne sont pas inspectés ; une chaîne isolée ne l'est que si son nom finit par `Id`/`Ids`. Au-delà de
  3 niveaux de corps : non inspecté.
- Notifications WebSocket : `LibraryChangedNotifier.FilterItem` ne transmet que les éléments `SourceType.Library`
  (`LibraryChangedNotifier.cs` L355-367) : aucun élément de canal n'est notifié aux autres utilisateurs (VÉRIFIÉ par
  lecture).
- Messages WebSocket « Sessions » (tableau de bord) et journal d'activité de l'administrateur (« lecture démarrée ») :
  hors MVC, non filtrables par le plugin ; ils peuvent montrer le titre de la vidéo qu'un autre utilisateur regarde
  (NON VÉRIFIÉ en conteneur). La réponse HTTP `/Sessions`, elle, est filtrée.
- Clé `slots` perdue ET `slots.json` sans noms enregistrés : les canaux ne sont plus reconnus (aucun Id calculable) ;
  avec les noms (cas normal), l'isolation reste fermée.
- `slots.json` restauré depuis une sauvegarde plus ancienne : non détecté en soi ; les générations tirées au hasard,
  la sonde des lignes restantes avant affectation, les registres liés à la portée et la vérification de portée des
  éléments empêchent l'héritage, mais un propriétaire restauré peut retrouver un emplacement depuis réaffecté puis
  purgé (ses lignes ont disparu).
- Total des résultats (`TotalRecordCount`) : corrigé du seul nombre d'éléments retirés de la page.

**Migration v0.1.0 → v0.2.0** (`PrivateChannelMaintenance`, une fois, `UserChannelMigrationVersion`) : suppression
par l'API de l'hôte du canal partagé « Odysee » (`76d3c4b7…`), de ses éléments et de ses dossiers sans parent
(`retention:`, `search:`), et du registre partagé `retention.json`. Les positions de lecture des anciennes vidéos sont
perdues (`ExternalId` différent) ; pas de migration par utilisateur.

## 10. Chaînes, Abonnements, recherche `ody:` (v0.2.0, étape B)

Sources : spike S5 (`docs/phase3/v02-spike-results.md`), jellyfin v12.4 (`83d0d0e`), api-inventory §2.1 (lighthouse
`claimType=channel`, testé le 2026-11-24) et §2.2. Plan : `bright-munching-wall.md` §3-4.

**Modèle.**
- **Chaîne** = dossier ordinaire du canal privé (`ChannelItemType.Folder`, `ChannelFolderType.Container` → entité
  `Folder`). `MusicArtist` interdit (S5 : appel MusicBrainz, fuite par `/Search/Hints`) ; `Series` écarté (rendu de
  série, fournisseurs TMDB/TVDB non vérifiés).
- `ExternalId` = `HMAC(cléIdentité, "odysee:slot-folder:" + portée + ":channel:" + claim_id)[0..32]`
  (`ItemIdentity.CreatorFolderKey`) ; sous-dossier « Chaînes trouvées » : clé `search-channels`. Mêmes règles que §9 :
  non calculable, change avec la génération de l'emplacement.
- Nom = titre de la chaîne nettoyé (`TextSanitizer.SanitizeLine` : ni balise ni URL), à défaut `@nom`, à défaut
  « Chaîne Odysee ». `ProviderIds["OdyseeChannel"]` = claim_id de la chaîne : clé DISTINCTE de celle des vidéos
  (`Odysee`), qu'aucun composant de lecture, de conservation ou d'historique ne lit. `ImageUrl` jamais renseignée :
  miniature servie par `OdyseeImageProvider` (redimensionneur d'Odysee, récupérateur anti-SSRF) après vérification de
  l'Id externe de dossier de chaîne (`IItemIdentityVerifier.IsAuthenticChannelFolder`).
- Contenu d'une chaîne : `claim_search` `channel_ids=[id]`, `order_by release_time`, `fee_amount "<=0"`, garde sur
  chaque claim (`FolderCatalog.GetChannelVideosAsync`), cache mémoire borné de 5 min, jamais d'appel de flux ni RSS.
- Garde d'une chaîne (`ClaimAccessGuard.IsListableChannel`) : claim_id valide, `value_type "channel"`, nom `@…` valide,
  tags lisibles, ni mature, ni `c:unlisted`, ni `c:private`.

**Dossier « Chaînes ».** Registre par emplacement `DataPath/odysee/channels-sNN.json` (0600, écriture atomique, 500 au
plus, éviction de la plus anciennement rencontrée parmi les NON favorites ; fichier illisible mis de côté). Il est
alimenté par les chaînes signataires des vidéos listées dans le canal de l'emplacement (`signing_channel`) et par les
chaînes trouvées par `ody:`. Lister « Chaînes » ne fait AUCUN appel Odysee. Le registre est supprimé avec l'emplacement
(`PrivateChannelMaintenance`) : le prochain occupant n'hérite ni des chaînes ni des favoris.

**Favori et « Abonnements ».**
- Le favori est le cœur Jellyfin (`IsFavorite`, par utilisateur) sur le dossier de la chaîne ; aucun système de favoris
  parallèle. Le registre garde seulement un REFLET du cœur (protection contre l'éviction et mémoire quand le dossier
  n'est pas en base, par exemple supprimé par `deadIds` puis recréé : l'hôte rattache alors les UserData par
  `ExternalId`, `BaseItem.GetUserDataKeys` et `ItemPersistenceService` v12.4).
- Lecture : `IUserDataManager.GetUserData(propriétaire, dossier)` pour chaque chaîne connue (`ChannelFavoritesHost`) ;
  dossier absent : dernière valeur connue. Suivi : `UserDataSaved` sur un dossier de chaîne authentique du propriétaire
  → reflet mis à jour et époque de cache de l'emplacement relevée (sinon le cache de listage de 3 h de l'hôte figerait
  « Abonnements »).
- Contenu : `claim_search` `channel_ids` par lots de 20, `order_by release_time`, gratuits, garde, fusion par date
  décroissante, 50 vidéos au plus, 100 chaînes favorites au plus (5 requêtes), cache 5 min (clé : empreinte des chaînes
  triées). Une chaîne dé-favorisée sort de la liste au listage suivant ; ses vidéos regardées passent dans « Conservées »
  (§3, §9) : vérifié par lecture seulement (`RetentionService.OnUserDataSaved` et `OnItemRemoved` suivent tout élément
  non-dossier du canal de l'emplacement, quel que soit son dossier ; `RetentionCatalog.GetEntriesAsync` ne dépend que
  du registre et de la présence), non exercé en conteneur pour « Abonnements » ou un dossier de chaîne. Listage de l'hôte sans utilisateur : propriétaire de l'emplacement, sinon exception (jamais de liste vide).

**Recherche `ody:`.**
- `OdyseeSearchProvider.CanSearch` est faux sauf si le terme commence par le préfixe (`ody:` par défaut, réglable :
  2 à 8 caractères parmi lettres ASCII, chiffres et `:` en v0.2-v0.3, 2 à 12 avec `-` depuis v0.4.0 ; insensible à la casse, espaces tolérés). Sans préfixe :
  aucun appel Odysee, aucune entrée, aucun quota consommé (vérifié de nouveau dans `SearchAsync`). Le terme utile est
  ce qui suit le préfixe (3 caractères au moins) ; empreintes, cache et quotas portent sur lui. Réglage
  `OdyseeSearchEnabled` faux : aucune recherche Odysee du tout (jamais de retour à la recherche sans préfixe).
- Avec préfixe : vidéos (lighthouse `claimType=file`, inchangé) et, en parallèle, chaînes (lighthouse
  `claimType=channel`, 10 au plus, hydratées par `claim_search claim_ids` et gardées). Un échec de la recherche de
  chaînes n'affecte pas les vidéos. Le fournisseur ne rend que des vidéos ; les chaînes trouvées entrent au registre et
  dans le sous-dossier « Chaînes trouvées » (toujours présent en tête de « Recherche », mémoire seulement, 1 h), où l'on
  peut poser le cœur. La recherche Web ne remonte pas les dossiers (S5) : limite documentée.
- Inchangé : terme jamais stocké ni journalisé, quotas, annulation, identité de session obligatoire.
- Compteurs : `SearchPrefixMiss` (requêtes sans préfixe ignorées ; le client Web en lance ~7 par saisie),
  `SearchChannelsFound`.

**Isolation.** Les nouveaux Id sont des éléments du canal de l'emplacement (`ChannelId`) : `PrivateChannelAccessFilter`
les couvre comme les autres (tests `CreatorFolderIsolationTests`).

**Vérifié en conteneur (2026-11-24, ZIP de dev 0.2.0.0, alice et bob, conteneur restauré ensuite à l'identique :
`Loaded plugin: Odysee 0.1.0.0`, canal `76d3c4b7…`, dossier du plugin identique).**
- Sans préfixe (`/Items?searchTerm=linux`, `searchTerm=bitcoin news`, `/Search/Hints`) : `Search` 0 appel,
  `Catalog` 0 appel, `SearchPrefixMiss` 3.
- `ody: linux` : 20 vidéos (description avec « Chaîne : … »), 10 chaînes (`SearchChannelsFound` 10), 2 appels
  lighthouse et 2 `claim_search`. « Recherche » contient « Chaînes trouvées » (10 dossiers) ; « Chaînes » 20 dossiers,
  sans appel Odysee.
- alice pose le cœur sur la chaîne « Linux » : « Abonnements » d'alice = 4 vidéos ; « Abonnements » de bob vide,
  favoris de bob 0. Cœur retiré : « Abonnements » d'alice vide au listage suivant.
- bob contre les Id d'alice (dossier de chaîne, « Chaînes trouvées », « Abonnements ») : réponses identiques à un Id
  inconnu (statut, corps au `traceId` près) sur `/Items/{id}`, `/Items?ids=`, `/Items?parentId=`,
  `/Channels/{canal d'alice}/Items?folderId=`, `/UserItems/{id}/UserData`, `/Users/{bob}/Items/{id}`,
  `POST /UserFavoriteItems/{id}` (404). Exception connue (§9, résidu) : `/Items/{id}/Images/Primary` (contrôleur
  `Image` exempté) rend la miniature du dossier de chaîne à qui connaît son Id.
- Lecture : `PlaybackInfo` (DirectStream, pas de transcodage), `Range: bytes=0-1` → 206, 2 octets ; reprise à 25 %
  visible dans « Reprendre » d'alice seulement. Total de la session : 2 appels lighthouse, 5 `claim_search`, 1
  résolution RSS.

**Résidus.**
- Nouvelles vidéos d'une chaîne favorite : visibles au plus tard à l'expiration du cache de listage de 3 h de l'hôte
  (le cœur, lui, relit tout de suite).
- Première création de nombreux dossiers de chaînes : une miniature par dossier, `claim_search` par chaîne si l'URL
  n'est plus en mémoire (5 min) ; borné par le débit Odysee du plugin.
- `/Items/{id}/Images/Primary` : voir ci-dessus (même résidu que §9). Ce 200 montre aussi que la miniature d'un
  dossier de chaîne est bien servie de bout en bout.
- L'époque de cache des emplacements vit en mémoire : après un redémarrage, elle repart de 0 et le cache disque de 3 h
  de l'hôte écrit sous l'époque 0 peut resservir un « Abonnements » ancien jusqu'à 3 h (un cœur posé ensuite relève
  l'époque et corrige).
- La ligne « Chaîne : … » de la description n'atteint que les vidéos créées après la mise à jour : l'hôte n'écrit
  `Overview` qu'à la création (`ChannelManager.cs` L1027-1033, v12.4).
- Réglages `OdyseeSearchEnabled` et `SearchPrefix` (page d'administration) : testés unitairement, NON VÉRIFIÉS en
  conteneur.
- Android / Android TV : rendu des dossiers de chaînes et du cœur NON VÉRIFIÉ.

### v0.4.0 note (2026-11-26): optional folders and channel-only search

- Ids unchanged. Hiding "Trending" or "Recent" (`ShowTrending`, `ShowRecent`) only leaves the folder out of the root.
  Its external Id (`HMAC(…, "trending"|"recent")`) stays the same, so showing it again recreates the same Jellyfin
  Id. The host deletes the hidden folder and its videos; watched ones are recreated under "Kept" with the same Ids
  (§9, retention).
- `DataVersion` = `9-<language>-<language epoch>-<folder epoch>`: `FolderEpoch` is plugin-managed and grows at each
  visibility change, so the 3 h listing cache never hides the change.
- `ody-chan:` searches channels only. Its search folder fingerprint uses its own HMAC domain
  (`odysee:search-folder-channels:`), never shared with `ody:` for the same term. The term key (Odysee cache) is the
  same.
- `Series` is still not used for channels. Spike v0.4 (`docs/phase3/v04-spike-results.md`): TMDb and OMDb are called
  on the creator name, and the type is part of the Jellyfin Id (`GetNewItemId(key, type)`), so switching would change
  existing Ids.

## Alternatives écartées

| Alternative | Raison du rejet |
|---|---|
| Dossier « En cours » navigable par utilisateur dans le canal | Purgé par les listages des autres (§2) |
| Dossier « En cours » navigable commun (option A de L0.6) | Fuite entre utilisateurs (ce que regarde chacun). Seule option qui aurait rendu les éléments conservés visibles dans « Reprendre » ; **écartée par l'humain le 2026-11-22** au profit de la limitation documentée (§3 point 6) |
| Playlist Jellyfin « Odysee — En cours » par utilisateur (option C de L0.6) | Contournement du filtre `TopParentIds` déduit, **NON VÉRIFIÉ**, non prototypé ; non retenue par la décision du 2026-11-22. Pourrait être réexaminée avec le prototype L5-0 (playlists par utilisateur, §4) |
| Matérialiser conservation et recherche sous un dossier enfant du canal (option D de L0.6) | Ce dossier doit être renvoyé par la racine, sinon `deadIds` le purge avec ses enfants : revient à l'option A (fuite) |
| Remettre les éléments vus dans « Tendances » pour éviter leur purge | Pollue une liste publique ; reste purgé quand ils n'y figurent plus |
| Réparer depuis `GetChannelItems` (appel réentrant) | Blocage sur le verrou global `ChannelManager` L54/L833 |
| Écrire dans les UserData ou dans la base | Interdit (§8 MASTERPROMPT) et inutile : le rattachement natif suffit |
| Dossier de recherche par terme commun à tous, terme en clair (prototype) | M5 : terme en base, dossier calculable, aucune purge |
| Cacher les contenus payants (prototype) | §5.2/§7.4 : l'utilisateur ne sait pas pourquoi le contenu manque. Conservé seulement comme option administrateur |
| Bibliothèque `.strm` | Écartée en phase 0 (ffprobe à chaque lecture, aucun contenu par utilisateur) |

## Conséquences

- La reprise (position et Id) survit aux sorties de « Tendances » et à la purge des recherches (VÉRIFIÉ, L0.6).
  **Limitation acceptée** (décision humaine du 2026-11-22) : les éléments conservés et les résultats de recherche
  n'apparaissent pas dans la rangée « Reprendre » ; l'utilisateur les retrouve par la recherche, et la lecture reprend
  à la bonne position. Le registre est une donnée du plugin, sans Id utilisateur.
- Le registre, la clé de recherche et la **clé d'identité** sont des fichiers sous `DataPath/odysee/`, à documenter
  pour la sauvegarde et la désinstallation. La sauvegarde native de Jellyfin ne les copie pas (`BackupService.cs`
  L407-456) : **perdre la clé d'identité orpheline toutes les reprises Odysee**. Le plugin le détecte et désactive le
  canal plutôt que de régénérer la clé (§1 a).
- Le `claim_id` n'est plus lisible dans l'`ExternalId` ; il reste dans `ProviderIds["Odysee"]`. Tout code qui
  supposait `ExternalId == claim_id` (prototype : `ClaimMapper`, `ItemIdentity`) doit être revu.
- Les contenus par utilisateur dépendent d'un mécanisme (playlists par utilisateur) dont l'affichage sur Android TV
  n'est pas vérifié. S'il ne convient pas, les abonnements resteront **impossibles** à présenter nativement par
  utilisateur.
- La fuite résiduelle (existence d'éléments publics matérialisés) est documentée dans le modèle de menaces.

## Vérification

| # | Contrôle | Type | Responsable |
|---|---|---|---|
| V1 | Formule d'Id figée avec une clé de test fixe (valeur attendue pour un claim et une clé) ; domaines `odysee:item:`/`odysee:folder:` distincts ; nom de canal et type inchangés | Unitaire | expert tests |
| V1 bis | Clé d'identité : créée en 0600 sous des dossiers 0700 ; absente avec des éléments Odysee en base, tronquée, ou incohérente avec l'échantillon → canal désactivé, alerte, **aucune** nouvelle clé écrite ; premier démarrage → clé + valeur de contrôle ; base du prototype (éléments à `ExternalId` de 40 hexadécimaux seulement, aucune clé) → premier démarrage normal, anciens éléments purgés au listage suivant | Unitaire + conteneur | expert sécurité |
| V1 ter | Rappel dynamique avec un `ExternalId` forgé (claim valide mais HMAC faux) → liste vide, zéro appel réseau | Unitaire | expert sécurité |
| V1 quater | Anonyme : `/Videos/{id}/stream` sur un élément Odysee existant et sur un Id inconnu → réponses identiques (statut, `Content-Type`, corps) ; même chose pour chaque action refusée par le plugin | Conteneur | expert sécurité |
| V2 | Élément regardé à 30 %, sorti de « Tendances » (listage forcé sans lui) : supprimé, puis recréé sous `retention` en moins de 60 s, même Id, `PlaybackPositionTicks` conservé, lecture rouverte à la bonne position ; **absent** de `/UserItems/Resume` (limitation acceptée, §3 point 6 : le test échoue si ce comportement change sans que la documentation soit revue). **Recommencer moins de 3 h après** (seconde recréation, suffixe de génération). VÉRIFIÉ (L0.6, 2026-11-22) sur prototype : même Id, `PlaybackPositionTicks=30198111270` rattaché, reprise Firefox à 3 019,8 s, absence de `/UserItems/Resume`, `retention:2` 4 min après la première recréation ; à rejouer sur le code du lot L4 | Conteneur (script) | orchestrateur |
| V2 bis | Recherche purgée puis relancée moins de 3 h après : résultats non vides. Non joué en L0 | Conteneur | orchestrateur |
| V3 | Dossier sans parent et enfants intacts après `CleanDatabaseScheduledTask`, « Actualiser les chaînes » et un redémarrage. VÉRIFIÉ (L0.6, 2026-11-22) sur prototype : intacts, registre rechargé au redémarrage ; à rejouer sur le code du lot L4 | Conteneur | expert Docker |
| V4 | Recherche : aucun terme dans la base (`grep` de la base SQLite et de `CachePath/channels`) ; l'Id de dossier ne se calcule pas sans la clé | Conteneur + unitaire | expert sécurité |
| V5 | Quota et purge : 11ᵉ recherche d'un utilisateur, éviction ; dossier inactif depuis 1 h supprimé ; élément en cours de reprise recréé sous `retention` | Unitaire + conteneur | backend |
| V6 | Premier appel : résultats Odysee **visibles** (rafraîchis) au premier `/Items?searchTerm=` si la matérialisation et le rafraîchissement tiennent en 6 s ; client qui abandonne à 0,5 s → aucun Warning de l'hôte, l'appel suivant réutilise la matérialisation en vol (une seule série d'appels Odysee). Cause mesurée : VÉRIFIÉ (L0.9, 2026-11-22), deux causes (abandon du client, éléments non rafraîchis) | Conteneur | orchestrateur |
| V7 | Pas de bascule de parent : un claim présent dans « Tendances » et dans une recherche reste dans « Tendances » | Conteneur | orchestrateur |
| V8 | Contenu mature : fixture de claim taggé `NSFW` avec U+200B, refusé ; `OfficialRating` présent ; un utilisateur limité à `PG` ne voit ni le canal ni les éléments de recherche | Unitaire + conteneur | expert sécurité |
| V9 | Claim payant (fixture réelle anonymisée) dans une recherche : titre `[Payant]`, `PlaybackInfo` → `NotAllowed`, **zéro** requête RSS ni `get` (gestionnaire HTTP espion) | Intégration | expert sécurité |
| V10 | Prototype L5-0 : playlist par utilisateur visible de son seul propriétaire sur Web, Android et Android TV | Conteneur + humain | expert bibliothèque, humain |
| V11 | RS-F1 : test par réflexion sur la fixture « URL piège dans chaque champ » ; `People` vide ; `OdyseeChannel` n'implémente pas `ISupportsMediaProbe` ; `ContentType = Clip` | Unitaire | expert sécurité |
| V12 | RS-F7 : `Overview` contenant `![x](https://piege.invalid/a.png)`, `<img src=…>`, `<script>`, entités HTML → texte brut sans `![` ni `<` ; affichage dans jellyfin-web 12.4 sans requête vers l'hôte piège | Unitaire + navigateur sans interface | expert sécurité |
| V13 | RS-M4 : `SearchAsync` avec un jeton déjà annulé, un client Odysee qui lève, un délai dépassé → aucune exception, liste partielle ; aucun Warning de `SearchManager` contenant le terme dans les journaux capturés | Unitaire + conteneur | backend |
| V14 | RS-M5 : recherche par un administrateur avec `userId=<Bob>`, par une clé API, en anonyme → traitée en anonyme, aucun dossier ni quota de Bob touché | Intégration + conteneur | expert sécurité |
| V15 | RS-H1 : 7ᵉ nouveau terme d'un utilisateur en 10 min → pas d'appel Odysee, refus compté ; les autres utilisateurs ne sont pas affectés | Unitaire (`FakeTimeProvider`) | backend |
| V16 | RS-M6 : déconnexion d'un utilisateur → playlists, dossiers `u:`, dossiers de recherche et entrées de cache de cet utilisateur supprimés, ceux des autres intacts | Conteneur | expert tests |
| V17 | §8 (L0.9) : jeton annulé pendant la matérialisation → l'entrée « en vol » reste présente jusqu'à la fin de la matérialisation ; un second appel concurrent attend la même matérialisation (un seul `claim_search`) ; un élément créé n'est publié qu'après son rafraîchissement | Unitaire (`FakeTimeProvider`) + conteneur | backend |
