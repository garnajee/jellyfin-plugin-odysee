# Plan de travail — jellyfin-plugin-odysee

Document tenu à jour par l'orchestrateur. Cahier des charges : [`MASTERPROMPT.md`](../MASTERPROMPT.md).

## Faits établis (2026-11-19)

| Sujet | Valeur | Source |
|---|---|---|
| Dernière version Jellyfin stable | v12.4 (2026-10-26) | `gh api repos/jellyfin/jellyfin/releases` |
| Branche de maintenance | `release-12.z` | `gh api repos/jellyfin/jellyfin/branches` |
| Image LinuxServer de test | `lscr.io/linuxserver/jellyfin:12.4ubu2604-ls60` (amd64 + arm64) | Docker Hub `linuxserver/jellyfin` tags |
| SDK local | .NET 10.0.400 (macOS arm64) | `dotnet --list-sdks` |
| Docker local | colima installé, arrêté | `colima status` |
| Dépôt GitHub | `garnajee/jellyfin-plugin-odysee`, PRIVÉ | `gh repo view` |
| Licence | MIT (compatible GPL) | `LICENSE` |

## Phases

| Phase | Statut | Responsables |
|---|---|---|
| 0/1 — Audit et faisabilité | TERMINÉE — audit : validé avec réserves (tests clients réels restants) | architecte, expert API Jellyfin, expert Odysee, expert auth |
| 2 — Architecture | TERMINÉE — ADR amendés (revue sécurité + résultats L0), `docs/architecture/` | architecte, sécurité, auditeur |
| 3 — Socle du plugin | TERMINÉE — L0 (risques), L1 (socle, CI), L2 (garde financière) ; 476 tests | backend, docker, tests |
| 4 — Catalogue et recherche | TERMINÉE — L3, L4, L5, L6 livrés et testés en conteneur (relecture sécurité de L5 reportée à l'audit L13) | bibliothèque, backend |
| 5 — Authentification | BLOQUÉE — en attente d'un `client_id` OIDC d'Odysee (l'humain doit les contacter) | auth, sécurité |
| 6 — Lecture | L7 livré et testé en conteneur (Web/Chromium) ; essais humains Android/Android TV restants (`docs/playback/README.md`) | lecture vidéo |
| 7 — Interactions | REPORTÉE — aucune écriture Odysee en V1 (A6) ; dépend de l'authentification | bibliothèque, auth |
| 8 — Cache et optimisation | TERMINÉE (L6, L8) ; mesure sur NAS (L12) à faire | cache, performance |
| 9 — Tests complets | EN COURS — audit L13 : v0.1.0 validée avec réserves après correctifs B1/B2 | tests, docker, auditeur |
| 10 — Distribution | EN COURS — release privée v0.1.0 ; dépôt public / catalogue officiel soumis à l'accord humain | documentation |

## Phase 0 — tâches

- [x] Inspection du dépôt et de l'environnement
- [x] `.gitignore` .NET + spécifique projet
- [x] Agents spécialisés dans `.claude/agents/` (14)
- [x] Verrou de build Docker `scripts/docker-build-lock.sh`
- [x] Étude Jellyfin 12 → `docs/phase0/jellyfin12-study.md`
- [x] Étude Odysee → `docs/odysee/api-inventory.md`, `docs/phase0/odysee-study.md`
- [x] Rapport de faisabilité consolidé → `docs/phase0/feasibility-report.md`
- [x] Décisions humaines bloquantes → `docs/decisions.md`
- [x] Prototype → `docs/phase0/prototype-results.md` (tests clients réels restants)

## Réserves de l'audit phase 0 (à intégrer en phase 2)

- [x] **E1 SSRF des miniatures** — fermé côté code (fournisseur d'images + récupérateur anti-SSRF, L4/L6) ; piège réseau en conteneur (V3) encore à jouer
- [x] M1 supprimer le jeton relais permanent stocké dans `Path` (L7 : source dynamique, migration de la base)
- [x] M2 supprimer ou restreindre `/Odysee/Play` (L7 : routes `/Odysee/Play` et `/Odysee/Stream` supprimées)
- [x] M3 jeton client lié à la session, court ; jamais d'identité Odysee via un paramètre d'URL (L7 : session Jellyfin revérifiée à chaque requête, aucun jeton du plugin)
- [x] M4 filtre contenu mature + `OfficialRating`
- [x] M5 purge / quota des éléments créés par la recherche, conception par utilisateur
- [ ] Disparition des éléments sortis d'un dossier (dossier persistant « En cours »)
- [x] Stratégie de codec (L7 : sonde MP4 bornée, 3 requêtes / 4 Mio, cache `codecs/`)
- [x] Erreur explicite pour contenus payants / membres (§5.2, §7.4) — affichés indisponibles, `NotAllowed`

## Avant de figer l'architecture de lecture

- [x] Test client Web : la 302 casse les sauts tardifs → relais serveur (Chromium + Firefox, L0.2)
- [ ] Tests clients Android et Android TV par l'humain (checklist H1–H10 dans `docs/phase3/l0-results.md`)
- [ ] Vérification sur le NAS : en-têtes ajoutés par le proxy inverse DSM (garde loopback)

## Réserves de la revue sécurité L3/L6 (2026-11-23, commit `aa006b1`)

Verdict : fusionnable avec réserves ; aucun constat critique ou élevé ; garde financière sans contournement.

- [x] **M1** contrôle DNS « toutes adresses publiques » du `Location` signé (ADR-003 §3c, test V5 quinquies) — **condition de sortie de L7** (`Security/RedirectTargetValidator.cs`, tests unitaires `RedirectTargetValidatorTests` et `SignedUrlResolverTests`)
- [x] **M2** respect de `Retry-After` après un 429 (gel des appels) — **condition de sortie de L7** (gel du budget de lecture ajouté en L7 : `RateLimiter.Freeze`)
- [x] F1 `rss_exp` hors bornes → exception non typée ; F2 forcer HTTP/2 max dans le récupérateur d'images (HTTP/3 contourne `ConnectCallback`)
- [x] F3 plafond d'entrées du cache disque + taille arrondie au bloc ; F5 refuser les liens symboliques dans le dossier de cache
- [x] F4 WebP/APNG animés bornés ; F6 corps de réponse Odysee bornés (8 Mio) ; F7 chemin/fragment du `Location`, `ScopeId`
- [x] Test permanent du vrai `SocketsHttpHandler` + `ConnectCallback`

## Réserves de la revue sécurité L7 (2026-11-23)

- [x] **F1** sonde sans 206 : plus de source lisible ni de 302 pendant 10 min (`SignedUrlResolver.NoteProbeFailure`, 404 du point loopback)
- [x] **F2** plafond global de 6 résolutions RSS / 120 s, 3 claims engagés par utilisateur, cache négatif de 60 s (`RateLimiterOptions`)
- [x] **F3** garde financière réévaluée sur le claim relu même si l'URL signée vient du cache
- [x] **F4** visibilité de l'élément avant la réservation de budget de `PlaybackInfo` ; compteur global sans utilisateur
- [x] **F5** épuisement des relais : plafond global réglable (1 à 16) et durée de vie maximale d'un bail (15 à 720 min, défaut 240), `RateLimiter.ReapExpiredRelays` (lot L8)
- [ ] **F6** tickets liés au claim seulement (lot L8)
- [x] **F7** risque du mode `PathApiKey` : avertissement affiché dans la page d'administration ; `PublishedServerUrl` non implémenté (lot L8)
- [ ] **F8** oracle temporel résiduel (lot L8)
- [x] I1 test de non-régression : boîte MP4 64 bits proche de `long.MaxValue`

## v0.2.0 — étape A : canaux privés par utilisateur (2026-11-24, branche `feat/v0.2-private-channels`)

- Fait : 32 canaux enregistrés, capacité réglable (`UserChannelSlots`, 2 à 32, 12 par défaut, à chaud) ; noms de
  fournisseur opaques, nom affiché « Odysee » ; `UserSlotStore` persistant (empreintes HMAC, générations) ; Id HMAC par
  portée pour tous les éléments et dossiers ; garde + `IHasCacheKey` ; filtre MVC `PrivateChannelAccessFilter` ;
  racine Abonnements/Chaînes (vides), Tendances, Récents, Recherche, Conservées ; playlist privée « Historique Odysee » ;
  libération + purge à la suppression d'un utilisateur ; migration v0.1.0 (canal partagé supprimé, positions perdues).
  Détails et résidus : ADR-002 §9.
- Non fait (décision) : `BlockedChannels` (désactiverait les restrictions de canaux d'autres plugins).
- À vérifier par l'utilisateur : clients Android / Android TV (nom affiché, playlist, « Reprendre »).

## v0.2.0 — étape B : chaînes, Abonnements, recherche `ody:` (2026-11-24, branche `feat/v0.2-private-channels`)

- Fait : dossier de chaîne (`Container`, Id HMAC par portée, `ProviderIds[OdyseeChannel]`, dernières vidéos gratuites
  par `claim_search channel_ids`) ; registre « Chaînes » par emplacement (`channels-sNN.json`, 0600, 500 au plus,
  favorites jamais évincées, purgé avec l'emplacement) ; « Abonnements » = cœur Jellyfin du propriétaire
  (`IUserDataManager`), lots de 20 chaînes, 50 vidéos, cache 5 min, époque de cache relevée à chaque cœur ;
  recherche globale limitée aux termes préfixés `ody:` (réglable, désactivable), vidéos + chaînes (lighthouse
  `claimType=channel`), sous-dossier « Chaînes trouvées » ; miniature de chaîne par `OdyseeImageProvider` ; nom de la
  chaîne dans la description des vidéos ; compteurs `SearchPrefixMiss`, `SearchChannelsFound`. Détails : ADR-002 §10.
- Vérifié en conteneur (ZIP 0.2.0.0, alice et bob, conteneur restauré ensuite) : voir ADR-002 §10.
- Résidus : rafraîchissement des nouvelles vidéos des chaînes favorites borné par le cache de 3 h de l'hôte ; chaînes
  absentes de la recherche Web (dossiers) ; clients Android / Android TV non vérifiés.

## Réserves de la revue sécurité v0.2 (2026-11-24, branche `feat/v0.2-private-channels`)

- [x] **E1** clé `slots` illisible : isolation en échec fermé (Id de canal déduits des noms enregistrés, éléments
  étrangers pour tous, garde de lecture refusant) — `SlotsKeyUnreadableTests`
- [x] **M1** réutilisation d'un emplacement : affectation annulée si `slots.json` n'est pas écrit, génération tirée au
  hasard, emplacement encore peuplé repassé en purge, registres liés à la portée, éléments hors portée courante
  étrangers pour tous — `SlotReuseTests`
- [x] **M2** `/Sessions` : éléments en cours et file de lecture d'un canal étranger retirés (résidu : WebSocket
  « Sessions », journal d'activité)
- [x] **M3** affectation réservée à la requête interactive d'un utilisateur existant, actif, autorisé par sa politique de
  canaux ; action `POST Odysee/Admin/Slots/Release`. Non fait : libération après longue inactivité (suivi de
  l'activité persistant et réglage de la page d'administration à ajouter ; l'action manuelle couvre le besoin)
- [x] **F1** corps de requête parcourus sur 3 niveaux, tout Guid inspecté quel que soit son nom
- [x] **F2** suppression des registres sous la porte des écritures, emplacement libéré seulement si les deux fichiers
  ont disparu
- [x] **F3** balayage des propriétaires : liste lue sous le verrou, rien libéré si elle est vide ou si plus de
  max(2, 25 %) des emplacements partiraient
- [x] **F4** exemption `Image` limitée au rendu (GET/HEAD d'une route `{imageType}`)
- [ ] F5 (optionnel) `TotalRecordCount` des requêtes « au nom de » d'un administrateur : non fait
- À vérifier en conteneur : affectation au premier `/Channels` d'un utilisateur, refus pendant « Actualiser les
  chaînes », `/Sessions` vu par l'administrateur, `GET /Items/{id}/Images` d'un élément étranger, action de libération.

## v0.3.0 — retours de test de v0.2.0 (2026-11-25, branche `feat/v0.3-ux`)

- Fait : « Abonnements » = un sous-dossier par chaîne favorite (clé `subscription:<claim_id>`, Id HMAC par portée,
  vérifié par le filtre d'accès et le fournisseur d'images, trié par nom, 100 au plus, aucun appel Odysee pour la liste) ;
  désactivation par utilisateur (`DisabledUserIds`, `GET Odysee/Admin/Users`, `POST Odysee/Admin/Users/Disabled` avec
  confirmation de purge ; `UserSlotStore.FindSlot` nul pour un utilisateur désactivé ; libération + purge, playlist
  d'historique comprise ; réactivation = canal neuf) ; réglage `Language` (`en` par défaut, `fr`) pour la page, les
  dossiers, la playlist, les libellés (`DataVersion` = `8-<langue>`, playlist renommée sur place, réécriture des
  vidéos stockées par `StoredItemMaintenance`) ; suppression de la classification PG-13 (A4 abrogée, nettoyage unique
  des vidéos stockées).
- Époque de cache : déjà initialisée depuis l'horloge à chaque démarrage (`UserSlotStore`), aucun changement.
- À vérifier en conteneur : renommage des dossiers et de la playlist après changement de langue ; réécriture des
  vidéos stockées (`[Paid]`, ligne « Channel: ») ; disparition de la note PG-13 sur canal, dossiers, vidéos ;
  sous-dossiers d'Abonnements (miniature, cœur retiré) ; utilisateur désactivé : 404 partout, canal et playlist
  supprimés, réactivation ; page d'administration (sections Langue et Utilisateurs).

## v0.4.0 — optional folders, channel-only search (2026-11-26, branch `feat/v0.4-folders`)

- Done: `ShowTrending` / `ShowRecent` settings (default true, admin page "Folders" section, en/fr). A hidden folder is
  left out of the root (`OdyseeChannel.RootFolders`) and makes no Odysee call, even from a stale copy. The host then
  deletes it with its videos (`ChannelManager` `deadIds`); watched ones come back under "Kept" through the existing
  `RetentionService` path, with the history resynchronized. A plugin-managed `FolderEpoch` (never taken from a request)
  is part of `DataVersion` (`9-<language>-<language epoch>-<folder epoch>`), so the root updates at once. No Id changes.
- Done: `ChannelSearchPrefix` (default `ody-chan:`). It searches channels only: one lighthouse `claimType=channel`
  call, hydration, `ClaimAccessGuard.IsListableChannel`, never a video search. It has its own search folder
  fingerprint (shared quotas, shared 5 min channel cache with `ody:`). Both prefixes accept 2-12 of `[A-Za-z0-9:-]`
  and must not overlap (`ConfigurationValidator.EffectivePrefixes`, page check).
- Spike (`docs/phase3/v04-spike-results.md`): `Series` channel items are found by the Web search, but TMDb and OMDb
  are called with the creator name (`IsMetadataFetcherEnabled` = `!EnableMediaSourceDisplay` for channel items) and
  the series page is empty. Fallback kept: channel folders stay `Container`, `ody-chan:` returns nothing to the global
  search, and its channels appear in Search > Found channels.
- Container validation: `docs/phase3/v04-container-validation.md`.

## v0.4.2 — channel thumbnails in the search, Meilisearch compatibility (2026-11-26, branch `fix/channel-images-meilisearch`)

- Done: channel playlists (`ody-chan:`) get the channel thumbnail before the search answers (`ChannelPlaylistImages`
  through `IProviderManager.SaveImage` + `UpdateToRepositoryAsync`, `ChannelThumbnailSource`: resizer 300x300, safe
  fetcher, disk cache, URL from the channel search only). Saved in the playlist folder (`folder.*`/`poster.*`), deleted
  with it (`IsOwnPlaylistFolder` allowlist). Verified on screen (`.work/captures-v042/`).
- Done: `OdyseeSearchProvider` is an `IExternalSearchProvider` (score 150 - i x 0.01), so the Meilisearch plugin
  (1.12.1.7) no longer drops the Odysee results. Verdict and evidence: `docs/phase3/v042-meilisearch-compat.md`.

## Note sur les agents

Les 14 agents de `.claude/agents/` sont sélectionnables nativement (`subagent_type`).
