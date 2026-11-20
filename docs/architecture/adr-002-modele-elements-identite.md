# ADR-002 — Modèle des éléments, identité, conservation, contenu par utilisateur, recherche, contenus restreints

- Statut : **proposé** (phase 2, 2026-11-20)
- Auteur : architecte Jellyfin
- Références : audit phase 0 (M4, M5, M6), `prototype-results.md` (lignes 2, 8, 9b-9d), `jellyfin12-study.md` §2, §3, §6.

Conventions : `Fichier.cs Lx` = jellyfin v12.4 (`83d0d0e`).

## Contexte

### Mécanique des canaux en v12.4 (lue dans le code)

- **Identité.**
  - Id d'un élément = `GetNewItemId(externalId + channelName + "16", typeof(T))` (`ChannelManager.cs` L941-951) ;
    Id du canal = `GetNewItemId("Channel " + Name, typeof(Channel))` (L604-609).
  - `GetNewItemId` = MD5 de `type.FullName + clé`. La clé est mise en minuscules si les Id sensibles à la casse sont
    désactivés (`LibraryManager.cs` L797-816) : un `claim_id` en hexadécimal minuscule n'est pas affecté.
  - L'Id est **calculable sans secret** (conséquence de sécurité traitée dans ADR-003 §3).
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
    à la création d'un élément de canal (`ChannelManager.cs` L1188-1191).
  - `CleanupUserDataTask` (90 jours) n'a pas de déclencheur par défaut (`jellyfin12-study.md` §6).
- **Nettoyage de la base** : `CleanDatabaseScheduledTask` ne supprime que les éléments dont le `ParentId` est
  renseigné **et** pointe vers un élément absent (`BaseItemRepository.TranslateQuery.cs` L970-973,
  `CleanDatabaseScheduledTask.cs` L47-101). **Un dossier sans parent et ses enfants survivent** (déduit du code).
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

## Décision

### 1. Identité

| Élément | Valeur | Règle |
|---|---|---|
| Nom du canal | `"Odysee"` | **Ne jamais le changer** : il entre dans l'Id de tous les éléments et du canal |
| Type .NET | `Video` (`ContentType = Clip`, `MediaType = Video`) | Ne jamais le changer (même raison) ; apparaît dans la rangée « Vidéos » de la recherche (`jellyfin12-study.md` §3.4) |
| `ChannelItemInfo.Id` donc `ExternalId` | `claim_id` (40 caractères hexadécimaux minuscules) | Stable, et clé des UserData |
| `ProviderIds["Odysee"]` | `claim_id` | Permet de retrouver un élément par claim |
| Id des dossiers fixes | `trending`, `recent` | Constantes publiques |
| Id du dossier de conservation | `retention:<génération>` (§3 bis) | Préfixe constant, suffixe incrémenté à chaque rafraîchissement |
| Id des dossiers de recherche | `search:<empreinte>:<aléa>` (§7) | Jamais le terme en clair |

Un test unitaire fige la formule (valeur attendue pour un `claim_id` donné). Toute modification du nom ou du type fait
échouer la CI.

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
   `CleanDatabaseScheduledTask` (pas de parent, donc jamais « parent mort »).
3. **Contenu du dossier** (`GetChannelItems(FolderId = "retention")`) : les claims du registre **qui ne sont pas en
   base, ou qui sont déjà enfants de `retention`**. Ils sont hydratés par `claim_search` avec `claim_ids`, par lots de
   50, sans appel de flux. Cette règle ne « vole » jamais un élément encore présent dans « Tendances » ou dans une
   recherche (pas de bascule de parent inutile). Un élément déjà enfant de `retention` reste dans le résultat tant
   qu'il est dans le registre, sinon il serait purgé.
4. **Déclencheur** : `ILibraryManager.ItemRemoved` pour un élément Odysee dont le claim est dans le registre. Le plugin
   attend 30 s (anti-rebond), puis lance en tâche de fond `IChannelManager.GetChannelItemsInternal(ParentId =
   retention)`.
   - L'élément est recréé avec le **même Id** et le même `ExternalId` ; ses UserData sont rattachées au rafraîchissement
     (fait cité plus haut).
   - Pendant quelques secondes, l'élément est absent de « Reprendre ».
   - **Jamais d'appel réentrant** depuis `GetChannelItems` (verrou global, L54/L833).
   - Une tâche quotidienne repasse aussi le dossier, pour rattraper un événement manqué, par exemple au redémarrage.
5. **Élagage du registre** (tâche quotidienne). Un claim est conservé si au moins un utilisateur
   (`IUserManager.GetUsers()` + `IUserDataManager.GetUserData`) a sur lui :
   - une reprise en cours ;
   - un « vu » de moins de 30 jours (réglage administrateur) ;
   - un favori Jellyfin.

   Plafond : 2 000 claims, les plus anciens étant retirés en premier. Un claim retiré du registre est purgé du dossier
   au listage suivant. Ses UserData restent détachées, puis rattachées si l'élément réapparaît un jour.
6. **Point d'accès pour l'utilisateur** : la rangée native **« Reprendre »** (par utilisateur, sur tous les clients,
   `prototype-results.md` ligne 9b), plus les filtres natifs « Favoris » et « Vus » des clients qui les proposent.
   **Il n'y a pas de dossier « En cours » navigable dans le canal.** Ce dossier serait commun à tous les utilisateurs :
   - Bob y verrait ce qu'Alice regarde (fuite) ;
   - une version par utilisateur serait purgée par les autres (§2).

   La visibilité, dans « Reprendre », d'un élément dont le parent est le dossier sans parent est **NON VÉRIFIÉE**
   (lot L0, test V2).

### 3 bis. Dossiers rafraîchis à la demande : suffixe de génération (contre le cache de 3 h)

- **Problème** : un rafraîchissement à la demande (conservation, recherche relancée, listes par utilisateur) arrivé
  moins de 3 h après le précédent tombe sur un fichier de cache frais. Il ne recrée rien (fait cité dans le Contexte).
  Sans correction :
  - un élément supprimé une seconde fois ne réapparaîtrait pas dans « Reprendre » ;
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

> Le §5.4 interdit de créer un système de favoris indépendant. Le favori Jellyfin est un mécanisme natif du serveur :
> il n'est pas créé par le plugin, qui s'en sert seulement pour empêcher l'élément de disparaître. Il n'est jamais
> présenté comme un favori Odysee.

### 4. Contenu par utilisateur (abonnements, favoris Odysee, playlists, historique) : conception pour la phase 5 et suivantes

- **En V1 : aucun contenu par utilisateur.** Le mode anonyme seul est disponible en attendant le `client_id`
  (`docs/decisions.md`, 2026-11-19).
- **Conception retenue pour la suite** (à prototyper au lot L5-0) :
  1. **Matérialisation** : un dossier caché sans parent **par utilisateur et par liste**, avec
     `ExternalId = "u:<empreinte opaque de l'utilisateur>:subs:<génération>"` (HMAC de l'Id utilisateur avec la clé du plugin).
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
- **`OfficialRating`** : chaque élément reçoit une classification fixe, choisie par l'administrateur, et le canal la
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
- **Pour un utilisateur connecté (phase 5) disposant d'un achat ou d'une adhésion** : la lecture reste **impossible**.
  - La lecture serveur à serveur des contenus protégés n'est pas vérifiée et est probablement bloquée
    (`api-inventory.md` §7) ; la voie RSS renvoie 404 pour ces claims (§4.3).
  - Les droits peuvent être *lus* (`customer/list`, `membership_v2/check`), et le message peut le dire (« acheté sur
    Odysee — lecture impossible via Jellyfin »).
  - Exigence §1.8 : **partielle** (affichage et vérification des droits possibles, lecture impossible sans voie
    officielle d'Odysee).

### 7. Cycle de vie des résultats de recherche (M5)

| Aspect | Décision |
|---|---|
| Dossier | Un dossier caché **sans parent par (utilisateur, terme)** : `ExternalId = "search:" + empreinte + ":" + aléa`, avec empreinte = `base32(HMAC-SHA256(clé_recherche, userId ‖ 0x00 ‖ terme_normalisé))[0..26]` et un aléa neuf à chaque création (§3 bis). Id = `GetNewItemId("odysee-search:" + empreinte + ":" + aléa, typeof(Folder))` |
| Terme | **Jamais stocké en base ni sur disque.** Table empreinte → terme en mémoire seulement (durée de vie de 1 h). Après un redémarrage, le dossier sans entrée renvoie une liste vide : ses enfants sont purgés, ce qui est acceptable pour une recherche |
| Clé de recherche | 32 octets aléatoires, `DataPath/odysee/keys/search.key`, droits 0600, jamais dans la configuration. Sans la clé, Bob ne peut pas calculer le dossier d'Alice |
| Éléments | Partagés (métadonnées publiques). **Pas de bascule de parent** : le listage du dossier ne renvoie que les claims **absents de la base**, ou déjà enfants de ce dossier. Le fournisseur renvoie les Id de **tous** les résultats, y compris ceux déjà en base, calculés par la formule du §1 et vérifiés en base |
| Visibilité entre utilisateurs | Le fournisseur ne renvoie les Id qu'à l'utilisateur qui recherche, après `Channel.IsVisible(user)` et `IsParentalAllowed`. Fuite résiduelle documentée : un élément matérialisé reste trouvable par la recherche SQL de Jellyfin pour un autre utilisateur qui voit le canal. Bob peut donc apprendre qu'une vidéo publique X a été matérialisée par quelqu'un. Il ne peut pas connaître le terme |
| Quota | Au plus 20 éléments par dossier ; **10 dossiers par utilisateur, 50 au total** ; éviction du moins récemment utilisé |
| Purge | Tâche de fond toutes les 15 min : suppression (`ILibraryManager.DeleteItem`, API officielle) des dossiers non utilisés depuis plus de 1 h, ce qui purge aussi leurs enfants restés sous ce parent. Les claims du registre de conservation sont recréés sous `retention` par le mécanisme du §3 |
| Miniatures | Supprimées avec l'élément (dossier de métadonnées, `LibraryManager.cs` L557-579) |
| Concurrence | Une seule matérialisation en cours par (utilisateur, terme), partagée par les ~7 requêtes du Web et les ~15 d'Android TV (`jellyfin12-study.md` §3.4). Les réponses Odysee (lighthouse + `claim_search`) sont en cache 5 min **par terme**, communes à tous les utilisateurs, pour ne pas multiplier les appels |
| `CanSearch` | Repris du prototype : terme de 3 caractères ou plus, `Video` demandé ou aucun type, `MediaTypes` vide ou `Video`, `ParentId` vide ou égal au canal |
| Score | ≤ 40, pour ne pas écraser les correspondances locales (SQL : 100/80/75/50) |
| Recherche par URL ou par Id | Si le terme est une URL `odysee.com/...`, une URL `lbry://...` ou un `claim_id` de 40 caractères hexadécimaux, `resolve` ou `claim_search claim_ids` remplace lighthouse (§5.3 : « identifiants, URL ») |

### 8. Premier appel de recherche presque vide : attente bornée

- **Cause probable** (déduite du code, à confirmer au lot L0 avec des horodatages en Debug) :
  - le fournisseur attend la matérialisation avec le jeton d'annulation de la requête HTTP (`ItemsController.cs` L370) ;
  - si le client abandonne (frappe suivante, délai), l'attente est annulée et le fournisseur renvoie une liste vide,
    car `SearchManager` intercepte l'exception (L314-321) ;
  - la matérialisation continue en arrière-plan et profite à l'appel suivant.
- **Décision** :
  1. Le fournisseur attend la matérialisation partagée **au plus 6 s** (réglage technique de 2 à 10 s). Il ignore
     l'annulation de la requête pour ne pas perdre le travail, mais pas pour rendre la main.
  2. À l'échéance, il renvoie les Id **déjà disponibles** : résultats déjà en base, et éléments créés au fil de l'eau,
     grâce à une matérialisation incrémentale qui publie les Id au fur et à mesure.
  3. La matérialisation se termine en arrière-plan et met son résultat en cache 5 min.
  4. Compteurs « recherche servie partiellement » et « durée de matérialisation » (ADR-006).
- Le délai de 6 s reste sous l'attente observée sur le Web (résultats en 2 à 3 s au troisième appel, ligne 8). La
  matérialisation de 20 éléments est bornée par les délais Odysee (15 s) et par le disjoncteur (ADR-001 §5).

## Alternatives écartées

| Alternative | Raison du rejet |
|---|---|
| Dossier « En cours » navigable par utilisateur dans le canal | Purgé par les listages des autres (§2) |
| Dossier « En cours » navigable commun | Fuite entre utilisateurs (ce que regarde chacun) |
| Remettre les éléments vus dans « Tendances » pour éviter leur purge | Pollue une liste publique ; reste purgé quand ils n'y figurent plus |
| Réparer depuis `GetChannelItems` (appel réentrant) | Blocage sur le verrou global `ChannelManager` L54/L833 |
| Écrire dans les UserData ou dans la base | Interdit (§8 MASTERPROMPT) et inutile : le rattachement natif suffit |
| Dossier de recherche par terme commun à tous, terme en clair (prototype) | M5 : terme en base, dossier calculable, aucune purge |
| Cacher les contenus payants (prototype) | §5.2/§7.4 : l'utilisateur ne sait pas pourquoi le contenu manque. Conservé seulement comme option administrateur |
| Bibliothèque `.strm` | Écartée en phase 0 (ffprobe à chaque lecture, aucun contenu par utilisateur) |

## Conséquences

- La reprise survit aux sorties de « Tendances » et à la purge des recherches, avec une absence de quelques secondes
  dans « Reprendre » pendant la recréation. Le registre est une donnée du plugin, sans Id utilisateur.
- Le registre et la clé de recherche sont deux nouveaux fichiers sous `DataPath/odysee/`, à documenter pour la
  sauvegarde et la désinstallation.
- Les contenus par utilisateur dépendent d'un mécanisme (playlists par utilisateur) dont l'affichage sur Android TV
  n'est pas vérifié. S'il ne convient pas, les abonnements resteront **impossibles** à présenter nativement par
  utilisateur.
- La fuite résiduelle (existence d'éléments publics matérialisés) est documentée dans le modèle de menaces.

## Vérification

| # | Contrôle | Type | Responsable |
|---|---|---|---|
| V1 | Formule d'Id figée (valeur attendue) ; nom de canal et type inchangés | Unitaire | expert tests |
| V2 | Élément regardé à 30 %, sorti de « Tendances » (listage forcé sans lui) : supprimé, puis recréé sous `retention` en moins de 60 s, même Id, `PlaybackPositionTicks` conservé, présent dans `/UserItems/Resume`. **Recommencer moins de 3 h après** (seconde recréation, suffixe de génération) | Conteneur (script) | orchestrateur |
| V2 bis | Recherche purgée puis relancée moins de 3 h après : résultats non vides | Conteneur | orchestrateur |
| V3 | Dossier sans parent et enfants intacts après `CleanDatabaseScheduledTask`, « Actualiser les chaînes » et un redémarrage | Conteneur | expert Docker |
| V4 | Recherche : aucun terme dans la base (`grep` de la base SQLite et de `CachePath/channels`) ; l'Id de dossier ne se calcule pas sans la clé | Conteneur + unitaire | expert sécurité |
| V5 | Quota et purge : 11ᵉ recherche d'un utilisateur, éviction ; dossier inactif depuis 1 h supprimé ; élément en cours de reprise recréé sous `retention` | Unitaire + conteneur | backend |
| V6 | Premier appel : résultats Odysee au premier `/Items?searchTerm=` si la matérialisation tient en 6 s ; mesure de la cause (journal Debug horodaté) | Conteneur | orchestrateur |
| V7 | Pas de bascule de parent : un claim présent dans « Tendances » et dans une recherche reste dans « Tendances » | Conteneur | orchestrateur |
| V8 | Contenu mature : fixture de claim taggé `NSFW` avec U+200B, refusé ; `OfficialRating` présent ; un utilisateur limité à `PG` ne voit ni le canal ni les éléments de recherche | Unitaire + conteneur | expert sécurité |
| V9 | Claim payant (fixture réelle anonymisée) dans une recherche : titre `[Payant]`, `PlaybackInfo` → `NotAllowed`, **zéro** requête RSS ni `get` (gestionnaire HTTP espion) | Intégration | expert sécurité |
| V10 | Prototype L5-0 : playlist par utilisateur visible de son seul propriétaire sur Web, Android et Android TV | Conteneur + humain | expert bibliothèque, humain |
