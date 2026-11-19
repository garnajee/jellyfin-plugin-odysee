# Phase 0 : étude de faisabilité côté Jellyfin 12

- Date : 2026-11-19
- Rôles : architecte Jellyfin et expert API serveur Jellyfin 12
- Cible : Jellyfin **v12.4**, publiée le 2026-10-26, branche `release-12.z`, .NET 10

## Sources

Toutes les sources ont été lues en lecture seule dans un clone local.

| Dépôt | Référence | Commit |
|---|---|---|
| `jellyfin/jellyfin` | tag `v12.4` | `83d0d0e7f76e23e2e085c8ff67d28b772d35967d` (2026-10-26) |
| `jellyfin/jellyfin` | tag `v10.11.11` | pour comparer avec 10.11 |
| `jellyfin/jellyfin-web` | tag `v12.4` | `0a580ce` |
| `jellyfin/jellyfin-androidtv` | tag `v0.20.0` (dernière version, 2026-11-10) | `45c5292` |
| `jellyfin/jellyfin-plugin-template` | `master` | `c93225a` |
| `jellyfin/jellyfin-plugin-opensubtitles` | `master` | `60d2c74` |
| `jellyfin/jellyfin-plugin-kodisyncqueue` | `master` | `a1cdd8d` |
| `jellyfin/jellyfin-plugin-transcodekiller` | `master` | `3a5a503` |

Autres sources :

- notes de version GitHub « 12.0 » (`gh release view v12.0 -R jellyfin/jellyfin`) ;
- API NuGet `api.nuget.org/v3-flatcontainer/...`.

Sauf mention contraire, les chemins `Xxx/...` désignent le dépôt `jellyfin/jellyfin` au tag `v12.4`. Les préfixes `web:`, `atv:` et `template:` désignent respectivement jellyfin-web v12.4, jellyfin-androidtv v0.20.0 et le template.

Conventions d'écriture :

- « **NON VÉRIFIÉ** » : l'affirmation n'a été confirmée ni par le code lu ni par un test réel.
- « **Déduit du code** » : la lecture du code soutient l'affirmation, mais aucun test d'exécution n'a été fait.
- **Aucun test d'exécution n'a été réalisé dans cette phase** : pas de build, pas de conteneur.

---

## Synthèse décisionnelle

1. **`ISearchableChannel` n'existe plus.** L'interface a été supprimée en 10.9. Même en 10.8, elle ne servait qu'à positionner un drapeau `CanSearch`. Elle n'a jamais été appelée pour effectuer une recherche (voir §3).
2. **Nouveauté 12.0 : `ISearchProvider` et `ISearchManager`.** Un plugin peut désormais participer à la recherche globale (`/Items?searchTerm=` et `/Search/Hints`). Deux contraintes fortes s'appliquent :
   - le fournisseur ne renvoie que des **GUID d'éléments déjà présents en BDD** ;
   - un `IExternalSearchProvider` qui renvoie des résultats **remplace** la recherche locale.

   L'approche candidate est donc un `IInternalSearchProvider`, combiné à une **matérialisation à la volée** d'éléments de canal en BDD. Cette matérialisation n'est pas vérifiée et doit faire l'objet d'un prototype en phase 1.
3. **Impossible d'interdire le transcodage via `MediaSourceInfo`.** `SupportsTranscoding` et `SupportsDirectStream` sont réécrits d'après les permissions de l'utilisateur dès qu'un utilisateur est connu. Les flux HLS (`hls`, `applehttp`, `dash`) ne sont **jamais** éligibles à la lecture directe en 12.x. Seules les sources **MP4 progressives** sont donc viables sans transcodage. Il reste trois leviers :
   - la politique utilisateur ;
   - un filtre HTTP côté plugin (NON VÉRIFIÉ) ;
   - l'arrêt du transcodage après son démarrage (modèle TranscodeKiller), qui viole « jamais ».
4. **Aucune page de plugin n'est visible pour un non-administrateur** dans jellyfin-web 12.4. Android TV n'affiche aucune page de plugin. Le seul champ de saisie universel est la recherche globale.
5. **Recommandation : hybride « canal + fournisseur de recherche interne »**, sans bibliothèque `.strm` (voir §10).

---

## 1. Projet, TFM, NuGet, ABI, modèle de plugin

### 1.1 Serveur v12.4

- `global.json` : SDK `10.0.0`, `rollForward: latestMinor`.
- `MediaBrowser.Controller/MediaBrowser.Controller.csproj` :
  - `<TargetFramework>net10.0</TargetFramework>` ;
  - `<PackageId>Jellyfin.Controller</PackageId>` ;
  - `<VersionPrefix>12.4.0</VersionPrefix>`.
- `SharedVersion.cs` : `AssemblyVersion("12.4.0")`.
- `Directory.Packages.props` : `Microsoft.AspNetCore.Authorization` et `Microsoft.Extensions.DependencyInjection` en `10.0.14`.

### 1.2 NuGet publiés (vérifié sur api.nuget.org le 2026-11-19)

- `Jellyfin.Controller` : versions 12.x publiées : `12.0.0-rc1` à `rc7`, `12.0.0`, `12.1.0`, `12.2.0`, `12.3.0`, **`12.4.0`**. La 12.4.0 a été publiée le 2026-10-26.
- `Jellyfin.Model`, `Jellyfin.Common`, `Jellyfin.Extensions`, `Jellyfin.Database.Implementations` : même série, jusqu'à `12.4.0`.
- Nuspec de `jellyfin.controller/12.4.0` :
  - groupe `net10.0` ;
  - dépend de `Jellyfin.Naming`, `Jellyfin.Common`, `Jellyfin.Model` et `Jellyfin.MediaEncoding.Keyframes` en 12.4.0 ;
  - dépend de `Microsoft.Extensions.Configuration.Binder` en 10.0.14.
- **`Jellyfin.Api` n'est pas publié sur NuGet** (HTTP 404). Les helpers `ClaimsPrincipalExtensions` et `InternalClaimTypes` ne sont donc pas référençables (voir §7).

### 1.3 `targetAbi`

- `Emby.Server.Implementations/Plugins/PluginManager.cs` (env. L745-755) : `new LocalPlugin(dir, _appVersion >= targetAbi, manifest)`.
- Le serveur vérifie **uniquement une borne inférieure**. Aucune borne supérieure n'existe.
- Un plugin 10.11 serait donc chargé, puis échouerait au chargement des types : `TypeLoadException` → `Malfunctioned` (`ApplicationHost.GetTypes`, `CreateInstanceSafe`).
- Les notes 12.0, section « Platform », indiquent : « The server now targets .NET 10. Plugins have to be retargeted and rebuilt ».
- Plugins officiels compatibles 12 (lecture des `build.yaml` via `gh api`, 2026-11-19) :

  | Plugin | `targetAbi` | `framework` |
  |---|---|---|
  | opensubtitles | `12.0.0.0` | `net10.0` |
  | kodisyncqueue | `12.0.0.0` | `net10.0` |
  | tvheadend | `12.0.0.0` | `net10.0` |
  | fanart | `12.0.0.0` | `net10.0` |
  | anidb | `12.0.0.0` | `net10.0` |
  | playbackreporting | `12.0.0.0` | `net10.0` |
  | transcodekiller | `12.0.0.0` | `net10.0` |
  | trakt | `12.1.0.0` | `net10.0` |
  | reports | `12.2.0.0` | `net10.0` |

- **Recommandation :**
  - `targetAbi: "12.4.0.0"` ;
  - `framework: "net10.0"` ;
  - `Jellyfin.Controller` et `Jellyfin.Model` **épinglés en `12.4.0`** avec `<ExcludeAssets>runtime</ExcludeAssets>`.

  Les API utilisées (`ISearchProvider`, canaux) sont identiques de v12.0 à v12.4 (même SHA de blob pour `ISearchProvider.cs` et `IExternalSearchProvider.cs`). Un `targetAbi 12.0.0.0` est donc possible, mais il n'a pas été testé.

### 1.4 Template officiel `jellyfin-plugin-template`

- **Le template n'est pas à jour pour la version 12.**
  - `template:build.yaml` contient `targetAbi: "10.11.0.0"` et `framework: "net9.0"`.
  - Le csproj est en `net9.0`, avec `Jellyfin.Controller`/`Jellyfin.Model` `10.11.5` et `ExcludeAssets=runtime`.
- La PR Renovate #104 « Update Jellyfin to v12 » est ouverte (branche `renovate/major-jellyfin-12.4.0`). Elle ne change **que** les versions de paquets : ni le TFM ni `targetAbi`.
- **Ne pas copier le template tel quel.**
- Modèle de projet actuel recommandé, d'après `jellyfin-plugin-opensubtitles` et `jellyfin-plugin-transcodekiller` :
  - `net10.0`, `Nullable` et `TreatWarningsAsErrors` activés, `AnalysisMode=AllEnabledByDefault` ;
  - analyseurs StyleCop, SerilogAnalyzer et MultithreadingAnalyzer ;
  - pages web en `EmbeddedResource` ;
  - `Directory.Build.props` pour la version.
- Les plugins officiels utilisent `Version="12.*-*"` (version flottante). Nous préférons épingler `12.4.0` pour obtenir des builds reproductibles.
- `kodisyncqueue` ajoute `<FrameworkReference Include="Microsoft.AspNetCore.App" />`, nécessaire pour les contrôleurs ASP.NET.

### 1.5 Changements de l'API plugin entre 10.11 et 12

Sources : notes 12.0, sections « Plugin changes » et « New plugin APIs », et `diff -r` entre v10.11.11 et v12.4.

- `ISearchEngine`/`SearchEngine` sont remplacés par `ISearchManager`/`SearchManager` et `SqlSearchProvider`. **`ISearchProvider` est nouveau** (voir §3).
- `IUserManager.Users`/`UsersIds` deviennent `GetUsers()`/`GetUsersIds()`. `RenameUser`, `ResetPassword` et `ChangePassword` prennent désormais un id.
- Des membres de `IItemRepository` ont été déplacés vers `IItemPersistenceService`, `IItemCountService` et `INextUpService`.
- La signature de `IDtoService.GetBaseItemDtos` a changé.
- Supprimés :
  - `IAuthenticationProvider.HasPassword` ;
  - `DtoExtensions.AddClientFields` ;
  - `AlphanumericComparator` ;
  - les `ISubtitleWriter` ;
  - `SubtitleOptions`.
- `IHasEmbeddedImage` est nouveau. Il est réservé aux plugins intégrés au serveur ; un plugin externe garde `imagePath` dans `meta.json`.
- `LocalPlugin.RestartRequired` est nouveau (`MediaBrowser.Common/Plugins/LocalPlugin.cs`).
- `MediaBrowser.Controller/Channels/*` : **aucun changement de signature** entre v10.11.11 et v12.4. Seuls des commentaires XML ont été ajoutés (vérifié par `diff -ru`).
- `MediaBrowser.Model/Dto/MediaSourceInfo.cs` : identique entre v10.11.11 et v12.4.
- `StreamBuilder.cs` et `MediaInfoHelper.cs` ont changé (voir §5, `ManifestContainers`).
- L'autorisation « legacy » est désactivée par défaut (PR #15559). Les préfixes `/emby` et `/mediabrowser` sont supprimés.

---

## 2. Canaux (`IChannel` et interfaces associées)

### 2.1 Les interfaces existent toujours (`MediaBrowser.Controller/Channels/`, v12.4)

- `IChannel.cs` :
  - propriétés `Name`, `Description`, `DataVersion`, `HomePageUrl`, `ParentalRating` ;
  - méthodes `GetChannelFeatures()`, `IsEnabledFor(string userId)`, `GetChannelImage(ImageType, CancellationToken)`, `GetSupportedChannelImages()` ;
  - méthode `Task<ChannelItemResult> GetChannelItems(InternalChannelItemQuery, CancellationToken)`.
- `InternalChannelItemQuery.cs` : `FolderId` (string), **`Guid UserId`**, `StartIndex?`, `Limit?`, `SortBy?`, `SortDescending`.
  - **Attention :** `ChannelManager` ne renseigne que `UserId`, `SortBy` (null), `SortDescending` (false) et `FolderId` (`src/Jellyfin.LiveTv/Channels/ChannelManager.cs`, env. L866-874).
  - **`StartIndex` et `Limit` ne sont jamais transmis.** Le canal doit renvoyer la liste complète d'un dossier, et la pagination se fait ensuite en BDD.
- `ChannelItemInfo.cs` :
  - champs généraux : `Id` (devient l'`ExternalId`), `Name`, `Type`, `MediaType`, `ContentType`, `FolderType`, `ImageUrl`, `Overview` ;
  - dates et durée : `RunTimeTicks`, `DateCreated`, `DateModified`, `PremiereDate` ;
  - métadonnées : `People`, `Tags`, `Genres`, `Studios`, `ProviderIds` ;
  - lecture : **`MediaSources`**, `IsLiveStream`, `HomePageUrl`, `Etag`.
- `IRequiresMediaInfoCallback.cs` : `Task<IEnumerable<MediaSourceInfo>> GetChannelItemMediaInfo(string id, CancellationToken)`.
  - Le paramètre `id` est l'`ExternalId`. **Aucun utilisateur n'est transmis.**
  - `ChannelManager.GetChannelItemMediaSourcesInternal` (env. L404-416) met le résultat en cache mémoire **5 minutes par `ExternalId`, partagé entre tous les utilisateurs**.
- `ISupportsLatestMedia.cs` : la méthode `GetLatestMedia(...)` n'est **jamais appelée**.
  - Le seul appelant du nom est `UserLibraryController.GetLatestMedia`, sans rapport.
  - `ChannelManager` n'utilise l'interface que comme drapeau (env. L187, L588, L632).
  - `RefreshLatestChannelItems` parcourt simplement la racine et les sous-dossiers.
- `ISupportsMediaProbe.cs` : interface marqueur. Si elle est présente et que l'élément a un chemin, le serveur ne sauvegarde pas les `MediaSources` fournies et sonde le média (ffprobe) (env. L1016, L1177-1184).
- `IHasCacheKey.cs` : `string? GetCacheKey(string? userId)`. La clé est ajoutée au nom du fichier de cache (env. L911-914), ce qui permet de séparer les listes par utilisateur.
- Autres interfaces présentes : `ISupportsDelete`, `IHasFolderAttributes`, `IDisableMediaSourceDisplay`.
- **`ISearchableChannel` n'existe pas en v12.4.** `ChannelSearchInfo.cs` subsiste, sans aucun usage (grep vide).

### 2.2 Enregistrement

- `ChannelManager` reçoit `IEnumerable<IChannel>` par injection de dépendances dans son constructeur (`ChannelManager.cs` L81). Il est enregistré par `src/Jellyfin.LiveTv/Extensions/LiveTvServiceCollectionExtensions.cs` L33.
- `IChannel` n'est **pas** découvert par `GetExports<>` (`ApplicationHost.FindParts`, L720-749).
- Le plugin doit donc l'enregistrer dans `IPluginServiceRegistrator.RegisterServices(IServiceCollection, IServerApplicationHost)` (`MediaBrowser.Controller/Plugins/IPluginServiceRegistrator.cs`) : `services.AddSingleton<IChannel, OdyseeChannel>()`.

### 2.3 Persistance et identifiants

- **Les éléments de canal sont persistés en BDD.** `GetChannelItemEntityAsync` (env. L966-1197) appelle `_libraryManager.CreateItem(item, parentFolder)` ou `UpdateToRepositoryAsync`, avec `ChannelId`, `ParentId` et `ExternalId = info.Id`.
- Les `MediaSources` sont sauvegardées dans `<InternalMetadataPath>/.../channelmediasourceinfos.json` (`SaveMediaSources`, env. L344-367).
  - Conséquence : **une URL de flux contenant un jeton serait écrite sur disque et partagée entre utilisateurs.** Il ne faut jamais y mettre de secret.
- **Calcul des Id** (env. L933-962, L604-609) :
  - `Id = _libraryManager.GetNewItemId(info.Id + channel.Name + "16", typeof(T))` ;
  - Id du canal = `GetNewItemId("Channel " + Name, typeof(Channel))`.

  Les Id sont stables tant que les éléments suivants restent inchangés :
  - l'`Id` Odysee ;
  - le `Name` du canal ;
  - le type .NET choisi (`Video`, `Movie`, `Episode`… selon `ContentType`).

  Renommer le canal ou changer de `ContentType` change **tous** les Id.
- **Purge :** à chaque rafraîchissement d'un dossier, les éléments de ce parent absents du nouveau résultat sont **supprimés** (`deadIds`, env. L741-768).
- **Cache fichier :** 3 h (`CacheLength`, L97), stocké dans `CachePath/channels/<channelId>/<version>/<hash>.json`.
  - Si le cache est frais, le canal n'est pas appelé et le résultat vient de la BDD (`query` par parent).
  - Sans `IHasCacheKey`, le cache est commun à tous les utilisateurs.
- **Pièges :**
  - **Élément présent dans deux dossiers :** un même claim est une seule ligne en BDD, avec un seul `ParentId`. Son parent bascule à chaque listing (`forceUpdate` sur `ParentId`). Pendant la fenêtre de cache, l'élément peut disparaître de l'autre dossier.
  - **Listes par utilisateur :** les dossiers propres à un utilisateur (abonnements, playlists privées) doivent avoir un **`FolderId` propre à l'utilisateur** (par exemple `subs:<userId>`). Sinon, le listing d'un utilisateur purge ce qu'un autre voit.
  - **Confidentialité :** les éléments matérialisés sont **visibles par toute personne qui voit le canal** (via `/Items/{id}` et la recherche SQL, voir §3). Il ne faut jamais matérialiser de contenu privé d'un utilisateur.
- **Navigation synchrone :** `Folder.GetItemsInternal` et `Channel.GetItemsInternal` appellent `GetChannelItemsInternal(...).GetAwaiter().GetResult()` (`MediaBrowser.Controller/Entities/Folder.cs` L1106-1123, `Channel.cs`). La latence Odysee s'applique donc directement à la navigation.
- **Visibilité :**
  - `Channel.IsVisible(user)` vérifie `BlockedChannels`, `EnableAllChannels` et `EnabledChannels`.
  - `IChannel.IsEnabledFor(userId)` filtre la liste des canaux (`GetChannelsInternalAsync`, env. L221-238).

---

## 3. Recherche globale (question décisive)

### 3.1 `ISearchableChannel` : code mort, puis supprimé

- L'interface est présente en v10.8.13 (`gh api .../ISearchableChannel.cs?ref=v10.8.13`). Absente en v10.9.11, v10.10.7, v10.11.11 et v12.4 (HTTP 404 ou grep vide).
- En v10.8.13, son seul usage était `CanSearch = provider is ISearchableChannel` (`Emby.Server.Implementations/Channels/ChannelManager.cs` L590). Le `SearchEngine` de 10.8 n'interrogeait pas les canaux.
- **Aucun chemin, ni en 10.x ni en 12.x, n'interroge un canal en direct lors d'une recherche.**

### 3.2 Chemins de recherche en v12.4

- `Jellyfin.Api/Controllers/SearchController.cs` (`[Authorize]`, L30) : `/Search/Hints` appelle `_searchManager.GetSearchHintsAsync(...)` (L104).
- `Jellyfin.Api/Controllers/ItemsController.cs` L353-375 : si `searchTerm` est fourni, le contrôleur appelle `_searchManager.GetSearchResultsAsync(...)` avec `Limit = limit*3`. Ensuite :
  - les Id renvoyés deviennent `ItemIds`, chargés en BDD par `folder.GetItems(query)` ;
  - si aucun résultat n'est trouvé, le contrôleur revient à `SearchTerm` en SQL (L447).
- `Emby.Server.Implementations/Library/Search/SearchManager.cs` :
  - `AddParts` trie par `Priority` et sépare `IExternalSearchProvider` et `IInternalSearchProvider` (L57-69).
  - `GetSearchResultsAsync` (L78-121) interroge les deux familles en parallèle. **Si les fournisseurs externes renvoient au moins un résultat, seuls ces résultats sont retournés** (L110-113). Les résultats internes, y compris SQL, ne sont utilisés que lorsque les fournisseurs externes ne renvoient rien.
  - Fournisseurs internes : les scores sont fusionnés (le meilleur score par Id, `CollectFromProvidersAsync` L266-297), puis limités à `Limit ?? 100`.
  - Les fournisseurs externes sont filtrés selon les droits de l'utilisateur (`FilterByUserAccessAsync`, L123-175). Les fournisseurs internes doivent filtrer eux-mêmes, comme le fait `SqlSearchProvider.ApplyUserAccessFilter`.
  - `GetSearchHintsAsync` (L178-264) recharge les éléments par `_libraryManager.GetItemList(new InternalItemsQuery(user){ ItemIds = ... })`.
  - Toute exception d'un fournisseur est journalisée et ignorée (L319-323).
- `SqlSearchProvider.cs` : `IInternalSearchProvider`, `Priority 100`, requête `CleanName`/`OriginalTitle`/`SortName` sur `BaseItems`. Scores : 100 (exact), 80, 75, 50.
- **Conclusion :** `/Search/Hints` et `/Items?searchTerm=` interrogent **uniquement la BDD**, plus les fournisseurs enregistrés. Ils n'interrogent jamais un canal en direct.

### 3.3 Point d'extension : `ISearchProvider` (nouveau en 12.0)

- Les notes 12.0 le confirment : « Search providers, letting plugins extend or replace how search results are produced ».
- `MediaBrowser.Controller/Library/ISearchProvider.cs` :
  - `string Name`, `MetadataPluginType Type`, `int Priority` ;
  - `Task<IReadOnlyList<SearchResult>> SearchAsync(SearchProviderQuery, CancellationToken)` ;
  - `bool CanSearch(SearchProviderQuery)`.
- `IExternalSearchProvider.cs` : `IAsyncEnumerable<SearchResult> SearchAsync(...)`. `IInternalSearchProvider.cs` : interface marqueur.
- `SearchResult.cs` : `(Guid ItemId, float Score)`. **Uniquement des Id.**
- `SearchProviderQuery.cs` : `SearchTerm`, `Guid? UserId`, `IncludeItemTypes`, `ExcludeItemTypes`, `MediaTypes`, `Limit`, `ParentId`.
- **Découverte :** `ApplicationHost.FindParts` L748 appelle `Resolve<ISearchManager>().AddParts(GetExports<ISearchProvider>())`.
  - Il suffit d'une classe publique concrète dans l'assembly du plugin.
  - Elle est instanciée par `ActivatorUtilities.CreateInstance(ServiceProvider, type)` (`CreateInstanceSafe`, L312-345). **L'injection par constructeur fonctionne** pour les services enregistrés.
- **Stabilité :** le blob de `ISearchProvider.cs` est identique de v12.0 à v12.4. Le blob de `SearchManager.cs` n'a changé qu'en v12.1 : déduplication des versions alternatives dans `FilterByUserAccessAsync`, sans impact sur l'API.

### 3.4 Conséquences pour Odysee

- **Les résultats doivent exister en BDD avant d'être renvoyés.** Un fournisseur Odysee doit donc, pendant `SearchAsync` :
  1. interroger Odysee ;
  2. **matérialiser** les résultats comme éléments en BDD ;
  3. renvoyer leurs Id.
- **Création des éléments :** `GetChannelItemEntityAsync` est `private`. Le seul point d'entrée public est `IChannelManager.GetChannelItemsInternal(InternalItemsQuery, ...)`.
  - Il prend le `FolderId` dans `parentItem.ExternalId`, où `parentItem` est un dossier **déjà en BDD**.
  - Piste à prototyper (**NON VÉRIFIÉ**) :
    1. créer via `ILibraryManager.CreateItem` un `Folder` de canal (`ChannelId` = canal Odysee, `ExternalId = "search:<hash du terme>"`) sous un dossier « Recherches » ;
    2. appeler `GetChannelItemsInternal` avec `ParentId` = ce dossier, ce qui déclenche notre `GetChannelItems(FolderId="search:…")` et la persistance ;
    3. renvoyer les Id.
  - Piège : la purge `deadIds` du dossier parent supprimerait les dossiers de recherche que la racine ne liste pas (voir §2.3).
  - **Aucune méthode propre n'a été vérifiée.**
- **Utiliser `IInternalSearchProvider`, pas `IExternalSearchProvider`.**
  - Un fournisseur externe qui renvoie des résultats masque toute la bibliothèque locale de l'utilisateur dans la recherche.
  - Un fournisseur interne est fusionné avec SQL. Il faut des scores modérés (≤ 50) pour ne pas écraser les correspondances locales.
  - Risque : si un autre plugin installe un fournisseur externe qui renvoie des résultats, les résultats Odysee disparaissent.
- **Contrôle d'accès :** pour un fournisseur interne, `SearchManager` ne filtre pas, et la requête aval avec `ItemIds` saute `TopParentIds` (`LibraryManager.AddUserToQuery`, L2090-2121). Le fournisseur doit vérifier lui-même `Channel.IsVisible(user)` et `IsEnabledFor`.
- **Volume de requêtes :**
  - Web : la page de recherche attend un délai de 500 ms (`web:src/apps/legacy/routes/search.tsx` L22). Elle lance environ 7 requêtes `/Items?searchTerm=` en parallèle (`web:src/apps/legacy/features/search/api/*.ts`).
  - Android TV : une requête par type de rangée, environ 15 types, `limit=25` (`atv:.../ui/search/SearchViewModel.kt` L24-37, `SearchRepository.kt`).
  - Il faut donc **un `CanSearch` strict** : ne répondre que si `IncludeItemTypes` est vide ou contient `Video`/`Movie`/`Episode`, ou si `MediaTypes` contient `Video`. Il faut aussi **un cache et une déduplication par (utilisateur, terme)**.
- **Rangée où apparaissent les éléments :** les éléments de canal de type `Video` (`ChannelMediaContentType.Clip`) apparaissent dans la rangée « Vidéos ».
  - Web : `useVideoSearch.ts` utilise `mediaTypes=[Video]` et `excludeItemTypes=[Movie,Episode,TvChannel]`.
  - Android TV : même cas particulier, `SearchRepository.kt` L44-49.
- **Bonus (déduit du code) :** les éléments de canal **déjà matérialisés** par une navigation antérieure sont déjà trouvés par `SqlSearchProvider`.
  - Leur `TopParentId` est le canal (`ItemPersistenceService.cs` L342 et `BaseItem.IsTopParent`, L774, `Channel` = top parent).
  - Les canaux font partie des vues utilisateur quand `IncludeExternalContent` est actif (`UserViewManager.cs` L118-127).
- **Autre point d'extension :** aucun autre point d'extension de recherche n'a été trouvé (grep `ISearch*`). `ISimilarItemsProvider` concerne les recommandations, pas la recherche.

---

## 4. Alternative bibliothèque native

- **`.strm`** (`MediaBrowser.Controller/Entities/BaseItem.cs` L1263-1274) : si `IsShortcut` est vrai, la source prend `Path = ShortcutPath`, `IsRemote = true` et `Protocol = Http`. Les chemins locaux sont refusés.
- **`MediaSourceManager.GetPlaybackMediaSources`** (`Emby.Server.Implementations/Library/MediaSourceManager.cs` L182-197) : pour **chaque** `.strm`, ou si aucun flux vidéo n'est connu, une lecture déclenche `RefreshMetadata` avec `EnableRemoteContentProbe = true`. C'est un ffprobe distant à chaque lecture.
- **Points d'extension disponibles** (`ApplicationHost.FindParts` L731-745, via `GetExports`) :
  - `IItemResolver`, `IResolverIgnoreRule`, `ILibraryPostScanTask` ;
  - `IMetadataProvider`, `IImageProvider` (dont `IRemoteImageProvider`), `IExternalId`, `IExternalUrlProvider` ;
  - **`IMediaSourceProvider`** : sources dynamiques au moment de la lecture, pour n'importe quel élément.
- **Avantages :**
  - recherche SQL native et vues « bibliothèque » standard ;
  - métadonnées via les fournisseurs ;
  - pas de cache de canal de 3 h.
- **Inconvénients :**
  - Le contenu est **partagé par tous les utilisateurs** qui ont accès à la bibliothèque.
  - L'administrateur doit créer la bibliothèque.
  - Il faut écrire et maintenir des fichiers sur disque, ce qui va à l'encontre de « pas de téléchargement complet » mais reste acceptable puisqu'un `.strm` ne contient qu'une URL.
  - Les URL sont figées dans le fichier.
  - Un ffprobe distant est lancé à chaque lecture.
  - L'indexation passe par des scans.
  - **Pas de contenu par utilisateur.**
  - La recherche ne porte que sur ce qui est déjà écrit. Le problème de matérialisation est le même, en plus lourd : fichier, puis scan.
- **Éléments `BaseItem` créés directement par le plugin, sans canal :** c'est possible via `ILibraryManager.CreateItem`. En revanche, il faut un `TopParentId` présent dans les vues de l'utilisateur pour passer les filtres d'accès. Le canal fournit ce mécanisme gratuitement.

---

## 5. Lecture directe et transcodage

### 5.1 `MediaSourceInfo` (`MediaBrowser.Model/Dto/MediaSourceInfo.cs`, v12.4)

- Champs : `Protocol`, `Id`, `Path`, `Container`, `Size`, `IsRemote`, `RunTimeTicks`, `Bitrate`, `MediaStreams`, `RequiredHttpHeaders`, `TranscodingUrl`, `TranscodingContainer`, `TranscodingSubProtocol`, `RequiresOpening`, `RequiresClosing`, `LiveStreamId`, `IsInfiniteStream`, `ETag`, `TranscodeReasons`…
- Drapeaux de lecture : `SupportsTranscoding`, `SupportsDirectStream`, `SupportsDirectPlay`, `SupportsProbing`.
- Le constructeur (L16-28) initialise `SupportsTranscoding`, `SupportsDirectStream`, `SupportsDirectPlay` et `SupportsProbing` à `true`.

### 5.2 Le plugin ne contrôle pas ces drapeaux

- `MediaSourceManager.GetStaticMediaSources` (L405-417) écrase les drapeaux dès qu'un utilisateur est connu :
  - `SupportsTranscoding = user.HasPermission(EnableVideoPlaybackTranscoding)` ;
  - `SupportsDirectStream = user.HasPermission(EnablePlaybackRemuxing)`.
- `GetPlaybackMediaSources` applique la même règle aux sources dynamiques (L213-226).
- `MediaInfoHelper.SetDeviceSpecificData` (`Jellyfin.Api/Helpers/MediaInfoHelper.cs` L182-345) :
  - recalcule `SupportsDirectPlay = (PlayMethod == DirectPlay)` et `SupportsTranscoding` (L277-305) ;
  - force `EnableDirectStream = false` sauf si `ForceDirectStream` (« direct-stream http streaming is currently broken ») ;
  - avec `ForceRemoteSourceTranscoding` et `IsRemote`, force le transcodage (L307-319).
- **Conclusion :** au niveau `MediaSourceInfo`, le plugin **ne peut pas** interdire le transcodage ni le remux.

### 5.3 HLS non éligible à la lecture directe (nouveau en 12.0)

- `MediaBrowser.Model/Dlna/StreamBuilder.cs` L29 : `ManifestContainers = "hls,applehttp,dash"`.
- L722-729 : `isEligibleForDirectPlay = false` si `Container` est l'un de ces conteneurs.
- La constante est absente en v10.11.11 et présente de v12.0 à v12.4. Elle correspond à la PR #17768 (« unplayable direct played manifests »).
- De plus, `SupportsDirectStream(path, Http)` renvoie `false` si l'URL contient `.m3u` (`MediaSourceManager.cs` L282-301).
- Une source HLS distante ne peut donc être lue qu'en **remux ou transcodage ffmpeg** (`TranscodingUrl`), ce qui est **interdit par le cahier des charges**.
- **Seules les sources MP4 progressives (HTTP Range) sont viables.** La disponibilité d'URL MP4 stables côté Odysee relève de `odysee-expert` (NON VÉRIFIÉ ici).

### 5.4 Échec de lecture : pas d'erreur propre

- `PlaybackErrorCode.NoCompatibleStream` n'est posé **que si aucune source n'est trouvée** (`MediaInfoHelper.GetPlaybackInfo`, L103-109).
- Une source dont le profil client empêche la lecture directe, avec transcodage interdit, est renvoyée avec tous les drapeaux à `false` et sans `TranscodingUrl`.
- **L'échec est géré par le client** (déduit du code, NON VÉRIFIÉ en test). Le web affiche une erreur générique.
- Pour un élément de canal sans source sauvegardée, `BaseItem.GetMediaSources` (L1180-1213) se replie sur `GetVersionInfo` (L1221-1247). Celui-ci produit une source avec `Id = item.Id` et `Path = item.Path`. Si `Path` est vide, la source devient `Type = Placeholder`. La liste statique n'est donc jamais vide.

### 5.4 bis Interaction entre sources statiques et dynamiques

Ce point est déduit du code et **NON VÉRIFIÉ**. C'est le premier test de la phase 1.

`GetPlaybackMediaSources` (L177-235) prend d'abord les sources statiques, puis ajoute les sources dynamiques (`IRequiresMediaInfoCallback`). Il trie ensuite avec `SortMediaSources`, qui **écarte les sources `Placeholder`** (L617-642). `item.Path` vaut `MediaSources[0]?.Path` (`ChannelManager` env. L1117-1131).

**Modèle A, statique seul.** `ChannelItemInfo.MediaSources` contient une URL MP4 stable, sans jeton, avec `Path` non nul et `MediaStreams` renseignés. Il n'y a pas d'`IRequiresMediaInfoCallback`.
- C'est le modèle le plus simple.
- Limite : les sources sauvegardées ne sont réécrites que si `isNew` ou `forceUpdate`, c'est-à-dire si `DateModified`, le parent ou d'autres champs changent (env. L1172-1185). Une URL de CDN modifiée reste périmée jusque-là.

**Modèle B, dynamique seul.** `MediaSources` reste vide et les URL sont résolues à la lecture par `IRequiresMediaInfoCallback`.
- `item.Path` est nul. La source statique de repli est donc un `Placeholder` : la condition L183 (`mediaSources[0].Type != Placeholder && …`) court-circuite avant `item.Path.EndsWith(".strm")`, donc pas de NRE. Le tri retire ensuite le `Placeholder`, et seules les sources dynamiques restent.
- Limites :
  - pas de contexte utilisateur ;
  - cache global de 5 minutes ;
  - les `MediaStreams` doivent être fournis dans la source dynamique.

**À proscrire : statique et dynamique ensemble.** `NormalizeMediaSources` (L418-446) est appelé séparément sur chaque liste. Chacune attribue `Id = itemId` à sa première source sans Id, ce qui produit **deux sources avec le même Id** et un comportement indéterminé côté client.

**Sonde distante.** Si la première source statique, non `Placeholder`, ne contient aucun flux vidéo, chaque lecture déclenche un refresh avec sonde distante (L182-197). Le plugin doit donc **fournir `MediaStreams`** (codec vidéo et audio, résolution) et **ne pas implémenter `ISupportsMediaProbe`**.

### 5.5 URL directe ou proxy serveur

- **Web** (`web:src/components/playback/playbackmanager.js`) :
  - `supportsDirectPlay()` (L611-630) donne au lecteur `mediaSource.Path`, c'est-à-dire l'URL Odysee directe, si toutes ces conditions sont réunies :
    - `SupportsDirectPlay` ;
    - `Protocol === 'Http'` ;
    - `RequiredHttpHeaders` vide ;
    - `IsRemote` est faux, ou l'hôte prend en charge `RemoteVideo`. `RemoteVideo` est absent sur Tizen, webOS et Opera TV (`web:src/components/apphost.js` L266-268).
  - Si `SupportsDirectStream` et `SupportsTranscoding` sont tous deux faux, c'est accepté d'office. Sinon, `isHostReachable` répond vrai pour une source distante.
  - À défaut, le web utilise `/Videos/{id}/stream.{container}?Static=true` (L2884-2903).
- **Android TV** :
  - Ancien lecteur (`atv:app/.../ui/playback/PlaybackManager.kt` L36-50) : `source.isRemote && source.path != null` donne l'URL directe. Sinon `/Videos/{id}/stream?static=true`.
  - Nouveau lecteur (`atv:playback/jellyfin/.../JellyfinMediaStreamResolver.kt` L31-48) : **toujours** `/Videos/{id}/stream?static=true`, donc un proxy serveur.
  - Lequel des deux lecteurs est actif par défaut : NON VÉRIFIÉ.
- **Proxy serveur `static=true`** :
  - `Jellyfin.Api/Controllers/VideosController.cs` L456-459 : si `InputProtocol == Http`, le serveur appelle `FileStreamResponseHelpers.GetStaticRemoteStreamResult`.
  - Il fait un relais d'octets, **sans ffmpeg** (`Jellyfin.Api/Helpers/FileStreamResponseHelpers.cs` L29-80).
  - Seuls **`User-Agent` et `Range`** sont transmis à l'amont. Les autres `RequiredHttpHeaders` sont perdus.
  - Ce n'est pas un transcodage, mais la bande passante du NAS est consommée.

### 5.6 Comment interdire le transcodage (y compris le remux)

| Option | Effet | Limite |
|---|---|---|
| a. **Politique utilisateur** : `EnableVideoPlaybackTranscoding = EnableAudioPlaybackTranscoding = EnablePlaybackRemuxing = false`, `ForceRemoteSourceTranscoding = false` (`MediaBrowser.Model/Users/UserPolicy.cs` L144, `PermissionKind`) | Seul levier natif fiable | Global à l'utilisateur, pas propre au plugin. À documenter |
| b. **Filtre ASP.NET dans le plugin** : `IStartupFilter` ou middleware enregistré dans `IPluginServiceRegistrator`. Il refuse les routes de transcodage (`/Videos/{id}/master.m3u8`, `/main.m3u8`, `/hls1/...`, `/stream` sans `static=true`, `/Audio/...` équivalents) pour les éléments `ChannelId == Odysee`. Il peut aussi réécrire la réponse `PlaybackInfo` pour retirer `TranscodingUrl` | Préventif | **NON VÉRIFIÉ**, prototype phase 1. La faisabilité technique est soutenue par `Program.cs` L178-181 (`appHost.Init(services)` dans le même conteneur que l'hôte web) |
| c. **Arrêt après démarrage**, modèle officiel `jellyfin-plugin-transcodekiller` : `ISessionManager.PlaybackProgress` puis `ITranscodeManager.KillTranscodingJobs` | Fonctionne | **ffmpeg démarre quand même**, ce qui viole « jamais ». Uniquement en filet de sécurité |

---

## 6. Suivi de lecture

- **Clés UserData :** `BaseItem.GetUserDataKeys` (L1766-1780) renvoie pour un élément de canal `[ExternalId, Id]`.
- **Progression :**
  - `ISessionManager` expose les événements `PlaybackStart`, `PlaybackProgress` et `PlaybackStopped` (`MediaBrowser.Controller/Session/ISessionManager.cs` L27-37).
  - `SessionManager.OnPlaybackProgress` (L971-1000) appelle `UpdatePlayState`, puis `SaveUserData`.
  - `OnPlaybackStopped` (L1176-1203) suit le même schéma.
- **Reprise :** `Video.SupportsPlayedStatus = true` et `SupportsPositionTicksResume = true` sauf pour certains `ExtraType`.
  - `UserDataManager.UpdatePlayState` (L455-490) **a besoin de `RunTimeTicks`**, à fournir dans `ChannelItemInfo.RunTimeTicks`.
  - Il applique `MinResumePct`, `MaxResumePct` et `MinResumeDurationSeconds`.
- **Persistance et cohérence entre clients :** l'état est stocké en BDD, table `UserData`, par utilisateur et par élément. Il est donc commun à tous les clients (déduit du code).
- **Survie à la purge :** à la suppression d'un élément, `ItemPersistenceService` (L119-132) **détache** les UserData : `ItemId = PlaceholderId`, `RetentionDate = now`.
  - Elles sont **rattachées** quand un élément de même clé (`ExternalId`) est recréé (L225-305).
  - La tâche `CleanupUserDataTask` supprime les UserData détachées depuis plus de 90 jours. Elle **n'a pas de déclencheur par défaut** (`Emby.Server.Implementations/ScheduledTasks/Tasks/CleanupUserDataTask.cs` L54-75).
  - La reprise survit donc à la purge des dossiers de canal, à condition que l'`ExternalId` reste stable.

---

## 7. Interface utilisateur et autorisation

- **Pages de plugin (`IHasWebPages`, `MediaBrowser.Model/Plugins/IHasWebPages.cs`, `PluginPageInfo`)** : champs `Name`, `DisplayName`, `EmbeddedResourcePath`, `EnableInMainMenu`, `MenuSection`, `MenuIcon`.
  - `Jellyfin.Api/Controllers/DashboardController.cs` L49-50 : la **liste** `GET /web/ConfigurationPages` exige `[Authorize(Policy = Policies.RequiresElevation)]`, donc un administrateur.
  - `GET /web/ConfigurationPage?name=` (L73-94) **n'a pas d'attribut `[Authorize]`**. La ressource est donc servie sans authentification : ne jamais y mettre de donnée sensible.
- **jellyfin-web 12.4** : la route `configurationpage` est montée sous `<ConnectionRequired level='admin' />` (`web:src/apps/dashboard/routes/routes.tsx` L18-50). Le menu des plugins (`EnableInMainMenu`) ne se trouve que dans le tiroir du tableau de bord (`web:src/apps/dashboard/components/drawer/sections/PluginDrawerSection.tsx`).
  - **Aucun mécanisme de page ou de menu de plugin pour les non-administrateurs** : grep vide dans `apps/legacy`, `apps/modern` et `components/router`.
- **Liens personnalisés (12.0, « Custom links can be added to the Modern layout »)** : il s'agit de `menuLinks` dans le `config.json` de jellyfin-web (`web:src/types/webConfig.ts` L18, `apps/modern/components/AppToolbar/userViews/UserViewNav.tsx` L64-83).
  - Le fichier est configuré par l'administrateur sur le serveur, pas par le plugin.
  - Il pourrait pointer vers une page HTML servie par un contrôleur du plugin, hors de l'application monopage. L'obtention du jeton de l'utilisateur dans cette page n'est pas vérifiée : **NON VÉRIFIÉ**.
- **Injection de script dans l'index web** (exemple tiers `jellyfin-binge-buddy`, `IStartupFilter` et middleware) : **rejetée**, car elle revient à modifier le client.
- **Contrôleur ASP.NET de plugin pour utilisateurs authentifiés : possible.**
  - Les assemblies contenant un `ControllerBase` sont ajoutées par `AddApplicationPart` (`ApplicationHost.GetApiPluginAssemblies`, L1010-1021 ; `Jellyfin.Server/Extensions/ApiServiceCollectionExtensions.cs` L160).
  - Un simple `[Authorize]` applique la `DefaultPolicy` (`ApiServiceCollectionExtensions.cs` L65-67, `DefaultAuthorizationRequirement`), qui vérifie :
    - qu'il s'agit d'un utilisateur authentifié ;
    - qu'il n'est pas désactivé ;
    - l'accès distant ;
    - l'horaire parental.
  - Les politiques nommées se trouvent dans `MediaBrowser.Common/Api/Policies.cs`, par exemple `RequiresElevation`.
- **UserId courant :** les helpers `ClaimsPrincipalExtensions.GetUserId` et `InternalClaimTypes.UserId = "Jellyfin-UserId"` sont dans `Jellyfin.Api`, qui n'est pas sur NuGet. Deux méthodes restent :
  - `IAuthorizationContext.GetAuthorizationInfo(HttpRequest)` (`MediaBrowser.Controller/Net/IAuthorizationContext.cs` L16-23), qui renvoie `AuthorizationInfo.UserId` ;
  - la lecture directe du claim `"Jellyfin-UserId"`.
- **Android TV v0.20.0 :**
  - pas de page de plugin ni de WebView : grep `ConfigurationPage`/`WebView` vide ;
  - les canaux sont parcourus comme des dossiers via `/Items?parentId=` (`atv:.../ui/browsing/GenericFolderFragment.kt`) ;
  - pas de champ de recherche propre à un canal ; seule la recherche globale existe.
- **Jellyfin Android** (jellyfin-android) : c'est un conteneur WebView de jellyfin-web. Le comportement est probablement identique au web, mais **NON VÉRIFIÉ** (dépôt non cloné).
- **Seul champ de saisie universel : la recherche globale**, via `ISearchProvider` (voir §3).

---

## 8. Chemins et stockage

- `MediaBrowser.Common/Configuration/IApplicationPaths.cs` : `ProgramDataPath`, `DataPath`, `CachePath`, `PluginsPath`, `PluginConfigurationsPath`, `TempDirectory`, `ImageCachePath`…
- `Emby.Server.Implementations/AppBase/BaseApplicationPaths.cs` :
  - `DataPath = <ProgramData>/data` ;
  - `PluginsPath = <ProgramData>/plugins` ;
  - `PluginConfigurationsPath = <PluginsPath>/configurations` ;
  - `ImageCachePath = <CachePath>/images`.
- `BasePlugin<T>` :
  - `ConfigurationFilePath = PluginConfigurationsPath/<Assembly>.xml` (`BasePluginOfT.cs` L131) ;
  - `DataFolderPath = PluginsPath/<NomAssembly>[_<version>]` (L49-57), c'est-à-dire **le dossier d'installation du plugin**, probablement remplacé lors d'une mise à jour (NON VÉRIFIÉ).
- **Données par utilisateur :** aucune API dédiée. Recommandation :
  - stocker sous `DataPath/odysee/users/<userId>.json` (ou une petite BDD), protégé, jamais journalisé ;
  - **ne pas** utiliser `PluginConfiguration`, lisible par les administrateurs via l'API et servie en XML ;
  - **ne pas** utiliser `DataFolderPath`.
- Le cache disque peut aller sous `CachePath/odysee/`, et le cache de canal natif se trouve sous `CachePath/channels/`.

---

## 9. Changements notables de 12.0 pour les plugins

Source : notes de version GitHub « 12.0 ». Le blog n'a pas été consulté (NON VÉRIFIÉ).

- Passage à .NET 10 : les plugins doivent être recompilés.
- Désinstaller les plugins avant la migration.
- Fournisseurs de recherche (`ISearchProvider`), fournisseurs de similarité, `IComicProvider`, API de lots dans `IUserDataManager`/`ILibraryManager`, `ILocalizationManager.GetServerLocalizedString`.
- Autorisation legacy désactivée par défaut. `/emby` et `/mediabrowser` supprimés.
- `GetItems` devient asynchrone et applique `recursive` avec `includeItemTypes`.
- Les plugins désactivés ne sont plus réactivés au redémarrage.
- Les contrôleurs HLS sont masqués dans la spécification OpenAPI.
- Correctif « unplayable direct played manifests » (PR #17768) : HLS n'est plus lu directement (voir §5.3).

---

## 10. Recommandation d'architecture

**Choix recommandé : hybride « canal + `IInternalSearchProvider` ».** La bibliothèque `.strm` est écartée.

| Critère | Canal seul | Bibliothèque `.strm` | **Hybride (canal + recherche)** |
|---|---|---|---|
| Recherche globale | Uniquement ce qui a déjà été navigué | Uniquement ce qui a été écrit puis scanné | Odysee en direct, via matérialisation (prototype) |
| Listes par utilisateur | Oui, avec `FolderId` par utilisateur et `IHasCacheKey` | Non | Oui |
| Sonde ffprobe à la lecture | Évitable en fournissant `MediaStreams` | **À chaque lecture** | Évitable |
| Installation par l'administrateur | Aucune | Bibliothèque et dossier à créer | Aucune |
| Reprise de lecture | Oui (UserData par `ExternalId`) | Oui | Oui |
| Fichiers sur disque | Non | Oui | Non |

Limites communes à toutes les options : transcodage non maîtrisable par `MediaSourceInfo`, HLS exclu, pas d'interface utilisateur hors recherche et navigation.

**Repli :** si le prototype de matérialisation échoue, on passe au **canal seul**. La recherche globale ne couvre alors que le contenu déjà parcouru, via `SqlSearchProvider`. La bibliothèque `.strm` reste écartée dans tous les cas : sonde ffprobe à chaque lecture, pas de contenu par utilisateur, et administration à prévoir.

---

## 11. Limitations connues d'un plugin serveur seul

1. Pas de page ni de menu de plugin pour les non-administrateurs, ni sur le web, ni sur Android TV. L'interface de connexion à Odysee par utilisateur reste à concevoir (`auth-expert`).
2. Pas de champ de recherche dans un canal. Seule la recherche globale existe.
3. La recherche ne renvoie que des éléments en BDD : la matérialisation est nécessaire (NON VÉRIFIÉ). Elle ajoute de la latence et des requêtes en rafale (web : 7, Android TV : environ 15).
4. Un `IExternalSearchProvider` d'un autre plugin peut masquer les résultats Odysee.
5. Les éléments matérialisés sont partagés : tout utilisateur qui voit le canal voit leurs métadonnées.
6. `IRequiresMediaInfoCallback` ne connaît pas l'utilisateur, et son cache de 5 minutes est global. Les droits Odysee par utilisateur, comme les contenus payants ou réservés aux membres, ne sont pas contrôlables à la lecture : il faut les exclure en amont.
7. Le transcodage et le remux ne peuvent pas être interdits par le plugin via `MediaSourceInfo`. Il faut la politique utilisateur et un filtre HTTP (NON VÉRIFIÉ). L'arrêt après démarrage n'est qu'un filet de sécurité.
8. HLS, applehttp et DASH ne peuvent pas être lus directement en 12.x. Seul le MP4 progressif fonctionne, si le client sait décoder les codecs. Sinon, l'erreur s'affiche côté client et n'est pas un `NoCompatibleStream` propre.
9. Certains clients passent par le proxy `static=true` du serveur (nouveau lecteur Android TV, hôtes sans `RemoteVideo`), ce qui consomme la bande passante du NAS. Seuls `User-Agent` et `Range` sont transmis.
10. Navigation de canal synchrone, sans pagination transmise au canal, avec un cache de 3 h et une purge par dossier.
11. Les Id dépendent du nom du canal et du type d'élément : il ne faut jamais les changer après publication.
12. Les URL de flux sont persistées sur disque (`channelmediasourceinfos.json`, cache JSON) : aucun jeton ne doit figurer dans les URL.
13. Il faut choisir entre des sources statiques (URL stable, réécrite seulement sur `forceUpdate`) et des sources dynamiques (sans utilisateur, cache de 5 minutes). Il ne faut jamais combiner les deux, car cela produit des Id en double (§5.4 bis).

---

## Rapport obligatoire

### 1. Objectif

Étudier la faisabilité côté Jellyfin 12.4 : modèle de projet, canaux, recherche, alternative bibliothèque, lecture directe sans transcodage, suivi de lecture, interface utilisateur et chemins.

### 2. Travail effectué

- Clonage en lecture seule de jellyfin v12.4, v10.11.11, jellyfin-web v12.4, jellyfin-androidtv v0.20.0, du template et de 3 plugins officiels.
- Interrogation de NuGet et de l'API GitHub.
- Lecture et grep du code, puis rédaction de ce document.

### 3. Fichiers créés ou modifiés

`docs/phase0/jellyfin12-study.md`, seul fichier créé.

### 4. Tests exécutés

Aucun : ni build, ni exécution, ni Docker.

### 5. Résultats des tests

Sans objet. Toutes les conclusions de comportement sont déduites du code. Celles qui ne sont pas confirmées sont marquées NON VÉRIFIÉ.

### 6. Problèmes rencontrés

- Le template officiel n'est pas migré vers la version 12.
- `ISearchableChannel` est absent.
- `Jellyfin.Api` n'est pas publié sur NuGet.

### 7. Risques identifiés

- Matérialisation à la volée des résultats de recherche non prouvée.
- Impossible d'interdire le transcodage au niveau du plugin.
- HLS exclu.
- Contenu partagé entre utilisateurs.
- Absence de contexte utilisateur à la lecture.
- Sources statiques et dynamiques combinées, qui produisent des Id en double.
- URL statiques périmées.

### 8. Tâches restantes (phase 1)

- Prototyper :
  - (0) les modèles de source A (statique) et B (dynamique) du §5.4 bis ;
  - (a) un `IInternalSearchProvider` qui matérialise les résultats via `IChannelManager.GetChannelItemsInternal` ;
  - (b) un filtre anti-transcodage (`IStartupFilter`) ;
  - (c) la lecture directe MP4 sur web, Android TV (les deux lecteurs) et Android.
- Faire confirmer par `odysee-expert` l'existence d'URL MP4 progressives stables sans jeton.
- Faire concevoir par `auth-expert` un flux de connexion sans page utilisateur.

### 9. Recommandation de l'agent

Hybride « canal + `IInternalSearchProvider` », avec `targetAbi 12.4.0.0`, `net10.0` et des paquets épinglés en 12.4.0. Sources MP4 progressives uniquement, avec `MediaStreams` et `RunTimeTicks` renseignés. Politique utilisateur sans transcodage documentée, et filtre HTTP en garde-fou. La bibliothèque `.strm` est écartée.
