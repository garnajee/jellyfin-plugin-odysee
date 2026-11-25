# Inventaire des API Odysee (phase 0)

> Rédigé le 2026-11-19 par l'agent `odysee-expert` / `auth-expert`.
> **Aucune de ces API n'est documentée publiquement comme API tierce stable.** Sauf mention contraire, elles ont été *observées dans un client officiel* (code source ouvert d'Odysee). Le fichier `llms.txt` du frontend le dit lui-même : « *Treat this surface as an internal API contract used by official clients; validate behavior against current clients before shipping.* » (`odysee-frontend/llms.txt`, section 8).

## 0. Sources et révisions

| Dépôt | Révision étudiée | Date du commit |
|---|---|---|
| `OdyseeTeam/odysee-frontend` | `b092a747eee79dacd23001716da0aaebdf96b0a6` | 2026-10-14 |
| `OdyseeTeam/odysee-api` (proxy SDK) | `913fc2f2111e3bee70c146fb914dd21680011fff` | 2026-10-16 |
| `OdyseeTeam/player-server` (CDN d'origine des flux) | `b14b5fc2e204f56cc1c2f2a90944289a959c8674` | 2026-04-21 |
| `OdyseeTeam/odysee-tizen` (appli TV officielle) | `b6c63b59ee6e2b6a9d1dfe68b1018225c7e5fbb3` | 2026-03-10 |
| `OdyseeTeam/odysee-roku`, branche `latest-version` | `3afa8e5bf4546aca8d7f2f1fa3b6bfc5b732a453` | 2026-01-14 |
| `OdyseeTeam/oidc-examples` | `74f6d84e36dd33bcce44c389e49af2497dea180a` | 2021-10-13 |
| `OdyseeTeam/lbry-sdk` (fork actif) | `7080e2df69eb0312bb3e24e0c26939aaaeca0aef` | 2026-07-27 |
| `lbryio/lbry-sdk` (amont, figé) | `e7666f489418e96b6d2104974e93915b539235c5` | 2024-08-02 |
| `OdyseeTeam/transcoder` | `b07fca87b389bf9f03ab6f1c118ead0d819eb1bb` | 2026-01-23 |
| `OdyseeTeam/odysee-docs` (aide utilisateur, pas d'API) | `0358edc394c5daa98eb55eedde61a9d291aa481d` | 2026-11-05 |

Légende des statuts :
- **D** = documenté (doc publique ou docstring SDK)
- **O** = observé dans un client officiel (fichier + commit)
- **T** = testé en réel le 2026-11-19, anonymement, ≥ 1,5 s entre requêtes, User-Agent `jellyfin-plugin-odysee-feasibility/0.1 (+https://github.com/garnajee/jellyfin-plugin-odysee)`, depuis une IP résidentielle française (POP CDN77 `parisFR`)
- **NV** = NON VÉRIFIÉ

Abréviations des chemins : `FE` = odysee-frontend, `OAPI` = odysee-api, `PS` = player-server, `TZ` = odysee-tizen.

## 1. Tableau d'inventaire

| # | Endpoint | Rôle | Auth | Statut | Utilisable par le plugin ? | Risque |
|---|---|---|---|---|---|---|
| 1 | `GET https://lighthouse.odysee.tv/search` | Recherche plein texte | aucune | O + T | Oui | Moyen (non documenté) |
| 2 | `GET https://recsys.odysee.tv/search` | Recherche alternative / « related_to » | aucune | O | Optionnel | Moyen |
| 3 | `POST https://api.na-backend.odysee.com/api/v1/proxy?m=claim_search` | Catalogue : tendances, récents, par chaîne, par tags | anonyme OK | D (SDK) + O + T | Oui | Faible-moyen |
| 4 | `POST …/api/v1/proxy?m=resolve` | Métadonnées d'une URL lbry:// | anonyme OK | D + O + T | Oui | Faible-moyen |
| 5 | `POST …/api/v1/proxy?m=get` | Renvoie `streaming_url` | anonyme OK | O + T | **Oui, seulement si le contenu est gratuit (garde obligatoire)** | **Élevé : peut ACHETER** |
| 6 | `https://player.odycdn.com/v6/streams/{claim_id}/{sd6}.mp4` | Flux (original ou redirection HLS) | « flag » anti-abus | O + T | **Non directement (401)** | Élevé |
| 7 | `https://player.odycdn.com/api/v3/streams/free/{name}/{claim_id}/{sd6}.{ext}` | Ancien flux direct | « flag » anti-abus | O + T | **Non (401 en prod)** | Élevé |
| 8 | `GET https://odysee.com/$/rss/media/{name}/{claim_id}/{fichier}` | Pièce jointe RSS publique → redirection signée vers le MP4 | aucune | O + T | **Oui, uniquement pour un claim dont la gratuité a été vérifiée** (seule voie MP4 testée qui fonctionne sans usurpation). ⚠ Le serveur d'Odysee appelle lui-même `get` : sur un claim avec `fee > 0`, cela déclencherait la branche `purchase_create` | Moyen-élevé |
| 9 | `GET https://odysee.com/$/rss/@canal:x` | Flux RSS public d'une chaîne | aucune | O + T | Oui (alternatif) | Faible-moyen |
| 10 | `https://sso.odysee.com/auth/realms/Users/…` (Keycloak OIDC) | Connexion OAuth2 / device flow | client OIDC | O + T (découverte seule) | **Oui, si Odysee enregistre un client** | Moyen (dépend d'Odysee) |
| 11 | `api.odysee.com/user/new`, `user/exists`, `user/signin`, `user_email/resend_token`, `user/me`, `user/signout` | Jeton « legacy » `auth_token` + lien magique | `auth_token` | O | Possible (repli) | Moyen-élevé |
| 12 | `api.odysee.com/subscription/list` | Abonnements | `auth_token` / Bearer | O (TZ) | Oui | Moyen |
| 13 | `preference_get` (proxy SDK, clé `shared`) | Abonnements, Watch Later, Favoris, playlists non publiées | jeton | O | Oui, lecture seule | Moyen-élevé |
| 14 | `api.odysee.com/sync/get` | Blob de synchro de portefeuille | jeton | O | Non recommandé | Élevé |
| 15 | `api.odysee.com/user/view_history`, `file/last_positions` | Historique et positions de lecture | jeton | O | Oui, lecture seule | Moyen |
| 16 | `api.odysee.com/reaction/list` | Réactions (like/dislike) | jeton | O + T (erreur 405 en GET) | Oui, lecture seule | Moyen |
| 17 | `POST https://comments.odysee.tv/api/v2?m=comment.List` | Commentaires | aucune | O + T | Oui, lecture seule | Faible-moyen |
| 18 | `collection_resolve` / `claim_search claim_type=collection` | Playlists publiées | anonyme | D + O | Oui | Faible-moyen |
| 19 | `api.odysee.com/customer/list`, `purchase_list` (SDK) | Achats (lecture) | jeton | O | Oui, lecture seule | Moyen |
| 20 | `api.odysee.com/membership_v2/check`, `membership_perk/check` | Adhésions | jeton | O | Oui, lecture seule | Moyen |
| 21 | `GET https://api.odysee.com/geo/blocked_list` | Liste de géoblocage | aucune | O + T | Oui | Faible |
| 22 | `GET https://api.odysee.com/file/list_blocked`, `file/list_filtered` | Contenus bloqués / filtrés | aucune | O + T (list_blocked) | Oui | Faible |
| 23 | `GET https://api.odysee.com/legal/requirements` | Pays / RGPD de l'appelant | aucune | O + T | Informatif | Faible |
| 24 | `thumbnails.odycdn.com/optimize/s:W:H/quality:Q/plain/{url}` | Redimensionnement des miniatures | aucune | O | Oui | Faible |

Interdits pour le plugin (achat, paiement, écriture) : `purchase_create`, `support_create`, `wallet_send`, `customer/tip`, `comment.Create`, `reaction/react`, `subscription/new|delete`, `preference_set`, `sync/set`, `sync_apply`, `file/view` (écrit une vue), `membership_v2/subscribe`, `channel_sign`… Ils n'ont **pas** été appelés.

---

## 2. Recherche

### 2.1 Lighthouse — `GET https://lighthouse.odysee.tv/search`
- **Provenance** : `FE/.env.defaults` (`SEARCH_SERVER_API=https://lighthouse.odysee.tv/search`, alternative `SEARCH_SERVER_API_ALT=https://recsys.odysee.tv/search`) ; construction de la requête dans `FE/ui/util/query-params.ts` (`getSearchQueryString`), constantes dans `FE/ui/constants/search.ts` ; appel dans `FE/ui/redux/actions/search.ts` (l. ~113-130) ; même hôte dans `TZ/js/config/constants.js` et dans `appConstants.json` de Roku. Commit FE `b092a74`.
- **Statut** : O + **T** (2026-11-19).
- **Paramètres** (source FE) : `s` (texte, entre guillemets si `exact`), `size` (20 par défaut dans le frontend, Tizen 24, Roku 48), `from` (décalage, sert à la pagination), `claimType` (`file`, `channel`, `file,channel`), `mediaType` (`video,audio,text,image,application`, ignoré pour les chaînes), `sort_by` (`release_time`, `^release_time`), `time_filter` (`lasthour|today|thisweek|thismonth|thisyear`), `min_duration`, `max_duration` (en secondes), `nsfw` (`false` pour exclure), `free_only` (`true`), `language`, `related_to` (claim id), `channel_ids`, `exclude_shorts`, `exclude_shorts_duration_lte`, `exclude_shorts_aspect_ratio_lte`, `content_aspect_ratio`, `max_aspect_ratio`, `deboost_same_creator`, `user_id` et `uid` (contexte utilisateur, à ne pas envoyer).
- **Réponse testée** (`?s=linux&size=3&from=0&claimType=file&mediaType=video&free_only=true&nsfw=false`) : HTTP 200, `Content-Type: application/json; charset=utf-8; application/x-www-form-urlencoded`, `access-control-allow-origin: *`, `x-powered-by: lighthouse1`, derrière Cloudflare. Corps = **tableau JSON** d'objets `{ "channel_claim_id": "<40 hex>|null", "claimId": "<40 hex>", "name": "<nom de claim>" }`. Pas de total ni de curseur : la pagination se fait avec `from`/`size` jusqu'à recevoir une page vide ou incomplète.
- **Chaînes, réponse testée le 2026-11-24** (`?s=linux&size=3&from=0&claimType=channel&nsfw=false`) : HTTP 200, même `Content-Type`, même forme ; `channel_claim_id` vaut `null` et `name` commence par `@` (ex. `@Linux`). Hydratation testée par `claim_search` `claim_ids=[<id de chaîne>]` (`page_size 1`, sans filtre de type) : `value_type "channel"`, `value` = `{cover, description, public_key, public_key_id, tags, thumbnail{url}, title}`. Utilisé par la recherche `ody:` (v0.2.0 étape B).
- **Champs renvoyés** : uniquement des identifiants. Il faut **hydrater** ensuite par `claim_search` (`claim_ids=[…]`) ou par `resolve` (`lbry://name#claimId`). C'est ce que font le frontend, Tizen et Roku.
- **Erreurs** : non observées. En cas d'échec, le frontend se replie sur un échec silencieux (`SEARCH_FAIL`).
- **Risques** : non documenté ; l'hôte a déjà changé par le passé (`lighthouse.lbry.com` → `lighthouse.odysee.tv`) ; pas de limite de débit visible dans les en-têtes (pas de `X-RateLimit-*`), mais Cloudflare est devant.

### 2.2 `claim_search` via le proxy SDK
- **Hôte** : `POST https://api.na-backend.odysee.com/api/v1/proxy?m=claim_search` (le `?m=` sert seulement de libellé ; c'est le corps JSON-RPC qui compte). Source : `FE/.env.defaults` (`LBRY_WEB_API`), `FE/ui/lbry.ts` (`apiCall`, l. ~292-330 : `POST`, en-tête `Content-Type: application/json-rpc`, corps `{"jsonrpc":"2.0","method":…,"params":…,"id":…}`). Côté serveur : `OAPI/api/routes.go` (`/api/v1/proxy`) ; `claim_search` figure dans `relaxedMethods` (`OAPI/app/query/const.go` l. 91 et suivantes), donc **utilisable anonymement**.
- **Statut** : D (docstring `jsonrpc_claim_search`, `lbry/extras/daemon/daemon.py` du fork OdyseeTeam `7080e2d`, l. ~2486-2600) + O + **T**.
- **Paramètres utiles** (docstring SDK) : `text`, `claim_ids`, `channel`, `channel_ids`, `not_channel_ids`, `claim_type` (`stream|channel|repost|collection`), `stream_types` (`video`…), `media_types`, `has_source` (exclut les directs sans fichier), `any_tags`, `all_tags`, `not_tags`, `any_languages`, `fee_amount` (ex. `"<=0"`), `release_time` (contraintes `"<ts"`, `">ts"`), `duration`, `limit_claims_per_channel`, `order_by` (`release_time`, `^release_time`, `trending_group`, `trending_mixed`, `trending_score`, `effective_amount`, `creation_timestamp`, `^name`), `page`, `page_size`, `no_totals`, `remove_duplicates`, `include_purchase_receipt`, `include_is_my_output` (ces deux derniers n'ont de sens qu'avec un jeton).
  - **Tendances** : le frontend utilise `order_by: ["trending_group","trending_mixed"]` (`FE/ui/constants/claim_search.ts` l. 30), tout comme Roku. La docstring du SDK marque ces deux champs comme « DEPRECATED - instead please use trending_score ». Testé : les deux fonctionnent.
  - **Récents** : `order_by: ["release_time"]` + `release_time: "<now"` (exclut les vidéos programmées, comme Roku).
  - **Par chaîne** : `channel: "@Odysee"` ou `channel_ids: [...]`.
  - **Par tags** : `any_tags`, `not_tags`.
- **Réponse testée** : HTTP 200, `{"jsonrpc":"2.0","result":{"items":[Claim…],"page":1,"page_size":N,"blocked":{…},"total_items":…,"total_pages":…},"id":1}`. Sans `no_totals`, on obtient `total_items` et `total_pages`, **plafonnés à 10 000 éléments** (vu : `total_items: 10000`, `total_pages: 5000` avec `page_size: 2`). La clé `blocked` indique les éléments filtrés par Odysee.
- **Erreurs** : JSON-RPC `{"error":{"code":-32603,"message":"…"}}` avec HTTP 200. Erreurs transitoires observées : `rpc call resolve() on http://lbrynet-b-33…: EOF`. Il faut donc réessayer avec un délai croissant.
- **Risques** : faibles côté contrat, car c'est l'API SDK LBRY, documentée et stable depuis des années. Le risque tient à l'**hébergement** : le proxy appartient à Odysee et n'a pas de SLA. Le plafond de 2 047 `not_channel_ids` est tronqué côté client (`FE/ui/lbry.ts` `claimSearchParamHook`).

---

## 3. Résolution — `resolve`
- **Hôte** : proxy SDK, méthode `resolve`, présente dans `relaxedMethods`. **Statut** : D (docstring `jsonrpc_resolve`, `daemon.py` l. ~1002) + O + **T**.
- **Paramètres** : `urls` (chaîne ou liste), options `include_purchase_receipt`, `include_is_my_output` (avec jeton seulement).
- **Formes d'URL testées** (claim `ee58d95e7e42ec9479e13b28d57556f9ffb373dc`, « Channel Roundup: May 2026 », chaîne `@Odysee`) — **toutes résolues** :
  - `lbry://@Odysee#8/channel-roundup-may-2026#e` (canonique)
  - `lbry://channel-roundup-may-2026#ee58d95e…` (permanente)
  - `lbry://@Odysee:8/channel-roundup-may-2026:e` (syntaxe `:` d'odysee.com)
  - `channel-roundup-may-2026#ee58d95e…` (sans schéma)
  - URL inexistante → `{"error":{"name":"NOT_FOUND","text":"Could not find claim at \"lbry://…\"."}}` dans l'entrée du dictionnaire (HTTP 200).
- **Conversion des URL odysee.com** : `https://odysee.com/@canal:x/video:y` correspond à `lbry://@canal:x/video:y`. Il suffit de remplacer le préfixe, car le SDK accepte `:` et `#`. Les liens du flux RSS ont la forme `https://odysee.com/<nom>:<claim_id>`, ce qui donne `lbry://<nom>:<claim_id>`. Seule la forme `@canal:x/video:y` a été testée sur cet exemple.
- **Champs de métadonnées** (réponse réelle) :
  - Racine : `claim_id`, `name`, `normalized_name`, `canonical_url`, `permanent_url`, `short_url`, `value_type` (`stream`, `channel`, `repost`, `collection`), `timestamp`, `height`, `confirmations`, `is_channel_signature_valid`, `meta` (`creation_timestamp`, `effective_amount`, `support_amount`, `reposted`…), `signing_channel` (objet claim complet de la chaîne : `claim_id`, `name`, `canonical_url`, `value.title`, `value.thumbnail.url`, `value.cover`, `value.description`…), `txid`, `nout`.
  - `value` : `title`, `description` (Markdown), `thumbnail.url`, `release_time` (**chaîne** contenant un timestamp Unix ; peut manquer, auquel cas on se replie sur `timestamp`), `video.duration` (secondes, entier), `video.width`, `video.height`, `tags[]`, `languages[]`, `license`, `stream_type` (`video`), `source.media_type` (ex. `video/mp4`), `source.sd_hash` (96 hex ; les **6 premiers** caractères servent dans l'URL du flux), `source.size` (chaîne, en octets), `source.name`, `source.hash`, et `fee` (absent si gratuit, sinon `{amount:"1", currency:"LBC"|"USD", address}`).
  - Tags de contrôle (`c:`) à interpréter (`FE/ui/constants/tags.ts`) : `c:members-only`, `c:purchase`, `c:purchase:<prix>`, `c:rental`, `c:rental:<…>`, `c:unlisted`, `c:scheduled:show`, `c:scheduled:hide`, `c:scheduled-livestream`, `c:disable-comments`, `c:disable-download`…
- **Risques** : faibles côté contrat. Attention : le paiement fiat (tags `c:purchase:*`) donne `fee` **absent**, il ne faut donc pas se fier uniquement à `fee`.

---

## 4. Flux vidéo

### 4.1 Méthode `get` du proxy → `streaming_url`
- **Provenance** : `FE/web/src/fetchStreamUrl.js` (`Lbry.get({uri}) → streaming_url`), `FE/ui/redux/actions/file.ts` (`doFileGetForUri`, l. ~155-260) ; serveur : `OAPI/app/query/processors.go` `preflightHookGet` (l. 113-312). `get` n'atteint **pas** le SDK : odysee-api l'intercepte et fabrique l'URL.
- **Statut** : O + **T** (anonyme, sur un claim gratuit uniquement).
- **Paramètres** : `uri` (obligatoire, URL lbry://), `environment` (Stripe, optionnel), `base_streaming_url` (directs), `signature` et `signature_ts` (contenus `c:unlisted`).
- **Réponse testée** : `{"result":{"streaming_url":"https://player.odycdn.com/v6/streams/ee58d95e7e42ec9479e13b28d57556f9ffb373dc/786fca.mp4"}}`. Le chemin est construit par `StreamsV6.StartPath = /v6/streams/%s/%s.mp4` (`OAPI/oapi.yml`) ; l'extension `.mp4` est **en dur**, quel que soit le `media_type`.
- **Logique serveur** (`OAPI processors.go`) :
  - claim libre → URL v6 publique (ou URL Arweave si `Arfleet` est activé) ;
  - tags `c:members-only` / `c:purchase` / `c:rental` / `c:unlisted` / programmé → `checkStreamAccess` (l. 356-476) : si l'accès est accordé, renvoie une **URL signée CDN77** `https://secure.odycdn.com/<hash>/v6/streams/<id>/<sd>.mp4?hash77=<hash>` valable **24 h** (l. 157-165) ;
  - **`fee.amount > 0` sans reçu → `purchase_create` automatique** (l. 215-260). **Un appel `get` authentifié sur un contenu payant en LBC débite le portefeuille de l'utilisateur.** Le frontend l'écrit noir sur blanc : « *The proxy's get RPC can purchase content. Every caller must pass this guard.* » (`FE/ui/util/purchase-protection.ts` l. 1).
- **Erreurs testées** (JSON-RPC, HTTP 200, code `-32603`) :
  - claim `c:members-only` en anonyme → `"authentication required"` (testé sur `8be23103c189…`) ;
  - claim `c:purchase` (fiat) en anonyme → `"authentication required"` (testé sur `5927039051d7…`) ;
  - `uri` absent → `"missing uri parameter for 'get' method"` ;
  - autres messages possibles d'après le code (NV) : `"no access to members-only content"`, `"no access to paid content"`, `"rental expired"`, `"claim release time is in the future, not ready to be viewed yet"`, `"missing required signature param"`.
- **Règle impérative pour le plugin** : appeler `get` **uniquement** après un `resolve` frais montrant `fee` absent ou nul **et** aucun tag protégé, ou un reçu d'achat existant / un accès d'adhésion. Il faut reproduire la garde `createPurchaseProtectedGet`. **Ne jamais appeler `get` sur un claim payant**, même anonymement. Ce test n'a volontairement pas été fait.

### 4.2 Serveur de flux `player.odycdn.com` (player-server derrière CDN77)
- **Routes** (`PS/player/http_routes.go`) : `/v6/streams/:claim_id/:sd_hash` (HEAD/GET), `/v6/streams/:claim_id/:sd_hash/:fragment` (segments HLS), `/api/v3/streams/free/:name/:claim_id/:sd_hash`, `/api/v3/streams/paid/…/:token`, `/api/v4/streams/free/…`, `/v5/streams/start|original|hls/…`, `/content/claims/…`, `/speech/…`.
- **MP4 ou HLS** : sur `/v6/` en **HEAD sans `download`**, si une version transcodée existe, réponse **308** vers `/v6/streams/<claim>/<sd>/…/master.m3u8` (`PS http_handlers.go` `fitForTranscoder` + `getPlaylistURL`) ; en GET, c'est le fichier original qui est servi. Le frontend fait un HEAD et suit la redirection pour détecter le HLS (`FE/ui/util/playback-url.ts` `resolveNonLivestreamSource`). Échelle HLS par défaut (`transcoder/ladder/defaults.yml`) : 1080p (3,5 Mb/s), 720p (2,5 Mb/s), 360p (0,5 Mb/s), 144p (0,1 Mb/s, 15 i/s), segments de 10 s, H.264 profil main. **Aucun manifeste réel n'a été récupéré (NV en réel).**
- **Mécanisme anti-abus « flagged »** (`PS/player/http_handlers.go` l. 65-91 et 138-181) : une requête est **marquée** sauf si `Origin` fait partie d'une liste blanche (`https://odysee.com`, sous-domaines `*.odysee.tv`…), si le `Referer` contient `odysee.com` ou `odysee.tv`, si le User-Agent commence par `LBRY/` ou `Roku/`, si `X-Requested-With: com.odysee.app`, ou si le paramètre `magic=<timestamp Unix>` date de moins de 5 min. Requête marquée → **401 `this content cannot be accessed at the moment`**. Dans le dépôt, `/api/v3/` est exempté (« for now ») ; **en production ce n'est plus le cas** (voir test ci-dessous).
- **Limitation de débit** (`PS/firewall/firewall.go`) : fenêtre de 120 s ; au-delà de `MaxStringsPerIp = 4` claims distincts par IP, l'IP est marquée abusive ; au-delà de 10 → **429 `Try again later`**. En mode `download=true`, la limite tombe à **plus de 2 claims distincts → 429**. S'y ajoutent un plafond de bande passante par ASN (`Retry-After`) et des bannissements d'IP et d'ASN.
- **Contrôle d'accès** (`PS/player/player.go` `VerifyAccess` l. 218-261) : tags protégés sans en-tête de jeton edge → **401** (`ErrEdgeCredentialsMissing`) ; `fee > 0` sans jeton → **402** (`ErrPaidStream`) ; jeton expiré → **410** ; claim bloqué → **403 `this content cannot be accessed`**.
- **En-têtes** : `Access-Control-Allow-Origin: *`, `Access-Control-Expose-Headers: X-Powered-By, X-77-Cache`, `X-Powered-By: <nœud>` ; HEAD → `Cache-Control: no-store`.

### 4.3 Tests réels des flux (claim gratuit `ee58d95e…`, sd `786fca`, 361 921 226 octets)

| Requête | Résultat |
|---|---|
| `HEAD /v6/streams/ee58…/786fca.mp4` (UA identifiable, sans Origin ni Referer) | **401**, `content-length: 45` (= « this content cannot be accessed at the moment »), `server: CDN77-Turbo`, `x-powered-by: eu-p7` |
| `GET` + `Range: bytes=0-1`, même URL | **401** (45 octets d'erreur) |
| `HEAD /api/v3/streams/free/channel-roundup-may-2026/ee58…/786fca.mp4` | **401** (l'exemption v3 du dépôt n'est **pas** active en production) |
| `GET` + `Range: bytes=0-1`, v3 | **401** |
| `HEAD https://odysee.com/$/rss/media/channel-roundup-may-2026/ee58…/786fca.mp4` (sans suivre la redirection) | **302**, `Location: https://player.odycdn.com/v6/streams/ee58…/786fca.mp4?download=true&magic=<ts>&rss_claim=<id>&rss_sd=786fca&rss_exp=<ts+600>&rss_sig=<HMAC>`, `cache-control: no-store`, Cloudflare |
| `HEAD` sur l'URL signée | **200**, `content-type: video/mp4`, `content-length: 361921226`, `accept-ranges: bytes`, `access-control-allow-origin: *`, pas de redirection HLS (car `download=true`) |
| `GET` + `Range: bytes=0-1` sur l'URL signée | **206**, `content-range: bytes 0-1/361921226`, `content-length: 2`, `cache-control: private, no-store` |
| Même URL signée, `Range` sur 2 octets, 206 s puis 434 s après l'émission (`magic` expiré à 300 s ; `x-77-cache: MISS`) | **206** |
| Même URL signée, `Range` sur 2 octets, **634 s** après l'émission (après `rss_exp` = +600 s) | **403 `downloads are currently disabled`** (`x-77-cache: MISS`) |
| RSS media sur claim `c:members-only` ou `c:purchase` | **404** (corps vide) |

- **⚠ Garde anti-achat valable aussi pour cette route** : `rssMediaMiddleware` → `getStreamUrl` → `fetchStreamUrl` → `Lbry.get({uri})` (`FE/web/src/routes.js` l. 31-34 et 168-186, `FE/web/src/fetchStreamUrl.js`). Demander `/$/rss/media/…` pour un claim avec `fee > 0` fait donc exécuter `get` par le serveur d'Odysee, ce qui peut atteindre `purchase_create`. Le plugin ne doit appeler cette URL **qu'après** la même vérification de gratuité que pour `get`. Cela n'a pas été testé sur un claim payant, volontairement.
- **Signature** : `rss_sig = base64url(HMAC-SHA256(secret, "rss-v1\n<claim_id>\n<sd6>\n<rss_exp>"))` (`FE/web/src/routes.js` l. 127-132). **Elle ne lie pas l'URL à l'IP** d'après le code. On peut donc envisager une redirection 302 fraîche vers le client Jellyfin plutôt qu'un relais d'octets. La validation côté CDN reste NV. Le TTL est configurable par Odysee (`RSS_MEDIA_AUTH_TTL_SECONDS`, `config.cjs` l. 52-53).
- **Écart avec le dépôt** : d'après `PS/player/http_handlers.go`, une requête `download=true` dont le `magic` a expiré devrait être marquée et recevoir 403. Or la requête faite 434 s après l'émission (`x-77-cache: MISS`, donc parvenue à l'origine) a obtenu **206**. Le player-server en production diffère donc du dépôt public, et vérifie probablement `rss_sig`/`rss_exp`.
- **Hôte final** : `player.odycdn.com` (CDN77, POP `parisFR`), sans autre redirection.
- **En-têtes requis** : aucun Referer ni Origin pour l'URL signée RSS. L'URL est **signée et expire** : `rss_exp` = maintenant + 600 s (10 min), `magic` valable 5 min (`FE/web/src/routes.js` l. 36-80, `buildRssMediaRedirectUrl` / `addRssMediaAuthParams`). La vérification de `rss_sig` ne figure pas dans le dépôt player-server public, mais le test montre que **`rss_exp` est appliqué en production** : l'URL fonctionne jusqu'à environ 10 min, puis renvoie 403. Toute requête Range émise après expiration (déplacement dans la vidéo, reprise) échoue : il faut obtenir une URL fraîche.
- **CORS** : `*` sur player.odycdn.com.

### 4.4 Autres chemins (non retenus)
- `https://odysee.com/$/stream/:name/:claimId` (`FE/web/src/routes.js` l. ~280) : redirige vers `streaming_url` **sans** `magic`, donc 401 en serveur à serveur (déduit, NV en réel).
- Usurper `Origin: https://odysee.com`, un `Referer` odysee.com, un UA `LBRY/` ou `Roku/`, ou fabriquer soi-même `magic=` : **contournement d'une mesure de sécurité**, interdit par les CGU §5 i) et par nos règles. **Non testé.** À noter : l'appli Roku officielle envoie elle-même `origin: https://odysee.com` (`appConstants.json`, `ACCESS_HEADERS`), mais c'est un client de première partie.

---

## 5. Authentification

### 5.1 Keycloak OIDC — `https://sso.odysee.com/auth/realms/Users`
- **Statut** : O (Roku, oidc-examples, `FE/web/src/routes.js` l. 287-289 : `/$/activate` → `https://sso.odysee.com/auth/realms/Users/device`) + **T** (document de découverte uniquement).
- **Découverte testée** (`/.well-known/openid-configuration`, HTTP 200) :
  - `authorization_endpoint` …`/protocol/openid-connect/auth`
  - `token_endpoint` …`/protocol/openid-connect/token`
  - **`device_authorization_endpoint`** …`/protocol/openid-connect/auth/device`
  - `userinfo_endpoint`, `end_session_endpoint` (…`/logout`), révocation …`/revoke` (cette dernière vue dans Roku)
  - `grant_types_supported` : `authorization_code`, `implicit`, `refresh_token`, `password`, `client_credentials`, **`urn:ietf:params:oauth:grant-type:device_code`**, CIBA
  - PKCE : `plain`, `S256`
  - scopes : `openid profile email offline_access wallet-access internal-apis …`
- **Device flow côté Roku** (`odysee-roku@3afa8e5 MVP-Roku/components/tasks/authTask.brs` l. 99-233) : `POST /auth/device` avec `client_id=odysee-roku` (client **public**, sans secret) → `device_code`, `verification_uri` (`activate.odysee.com` / `odysee.com/$/activate`), `interval`, `expires_in` ; interrogation de `/token` avec `grant_type=urn:ietf:params:oauth:grant-type:device_code` ; renouvellement par `grant_type=refresh_token` ; stockage de `expires_in` et `refresh_expires_in` ; révocation par `/revoke`.
- **Utilisation du jeton** : `Authorization: Bearer <access_token>` sur le proxy SDK (`OAPI/app/wallet/oauth.go` `GetTokenFromRequest`) et sur api.odysee.com (`OAPI/pkg/iapi/iapi.go` l. 25 et 54). **odysee-api rejette tout jeton dont `aud` ne contient pas `odysee-apis`** (`oauth.go` `checkAuthorization` : « *this token is not meant for Odysee APIs* »).
- **Pour un client tiers** : le README d'`oidc-examples` dit « *You will need a client created. Please reach out to the odysee team to get your own client created for your use.* » Il faut donc **un `client_id` enregistré par Odysee** (avec device flow activé et audience `odysee-apis`). Réutiliser `odysee-roku` ou `odysee-roku-unofficial` (vu dans la collection Postman) reviendrait à usurper l'identité d'un autre client : **interdit**. **Aucun appel POST au device endpoint n'a été fait.**
- **Durée de vie des jetons** : fournie par `expires_in` et `refresh_expires_in` (valeurs NV, propres au realm).

### 5.2 Jeton « legacy » `auth_token` + lien magique
- **Statut** : O (`FE/extras/lbryinc/lbryio.ts` l. 89-240 ; `FE/ui/redux/actions/user.ts` l. 410-612 et 761-890 ; `FE/ui/page/signInVerify/view.tsx` ; `TZ/js/services/odyseeApi.js` l. 72-115, 312-356, 814-895, 1006-1044 ; `TZ/js/app.js` l. 3612-3792). **Non testé** (`user/new` crée un utilisateur, et le reste exige un compte réel).
- **Déroulé** :
  1. `POST api.odysee.com/user/new` (`auth_token=''`, `language`, `app_id`) → `{auth_token, id, …}` : jeton **anonyme**.
  2. `POST user/exists` (`auth_token`, `email`) → `{has_password, …}` ; 404 si le compte est inconnu, 412 → passer par le flux e-mail.
  3. Sans mot de passe : `POST user_email/resend_token` (`email`, `only_if_expired=true`) **ou** `user/signin` avec `email` seul. Odysee envoie alors un e-mail contenant un lien `odysee.com/$/verify?auth_token=<jeton demandeur>&email=…&verification_token=…`. L'utilisateur l'ouvre sur **n'importe quel appareil** ; la page appelle `user_email/confirm`, ce qui **authentifie le jeton du demandeur** (« You can now close this tab »). Un reCAPTCHA peut être exigé (`needs_recaptcha=true`).
  4. Le demandeur interroge `user/me` (Tizen : toutes les 5 s) jusqu'à `has_verified_email: true`.
  5. Avec mot de passe : `user/signin` (`email`, `password`). Erreurs : 409 (vérification e-mail en attente), 417 (2FA → e-mail), 400/401/403 (identifiants incorrects).
  6. Déconnexion : `user/signout`.
- **Transport** : `auth_token` en paramètre de requête ou de formulaire (`application/x-www-form-urlencoded`) sur api.odysee.com ; en-tête **`X-Lbry-Auth-Token`** sur le proxy SDK (`FE/ui/constants/token.ts`, `OAPI/app/wallet/wallet.go` l. 42).
- **Durée de vie et renouvellement** : aucune expiration côté client ; le frontend valide le jeton par `user/me` et en recrée un s'il est invalide (`lbryio.ts` `authenticate`). Durée réelle NV.
- **Le mot de passe n'est pas obligatoire** : le lien magique suffit, mais le compte doit déjà exister.

---

## 6. Données utilisateur (lecture seule)

| Donnée | Endpoint (source) | Paramètres | Remarques |
|---|---|---|---|
| Abonnements | `api.odysee.com/subscription/list` (TZ l. 2683 et 2784 ; `llms.txt` §8) | `auth_token` ou Bearer | Le frontend web n'utilise pas cet endpoint : il lit `subscriptions` / `following` dans la préférence partagée. Forme de la réponse NV. |
| Préférence partagée | proxy `preference_get` `{key:"shared"}` (`FE/ui/redux/actions/sync.ts` l. 862-895) | jeton SDK | Contient `subscriptions`, `following`, `tags`, `blocked`, `builtinCollections` (**`watchlater`**, **`favorites`**), `unpublishedCollections` (playlists privées), `editedCollections`, `savedIds` (`FE/ui/redux/setup/sharedState.ts`). ⚠ Le frontend peut appeler `preference_set` juste après la lecture (ajout de valeurs par défaut) ; **le plugin ne doit jamais écrire**. |
| Synchro portefeuille | `api.odysee.com/sync/get` (`FE/extras/lbryinc/redux/actions/sync.ts`) | `hash` | Blob de portefeuille complet, à éviter (données sensibles). |
| Historique | `api.odysee.com/user/view_history` (`FE/ui/redux/actions/content.ts` l. 703) | `page`, `page_size` (500) | Réponse `{items, page, has_more}`. |
| Positions de lecture | `api.odysee.com/file/last_positions` (l. 758) | `claim_ids` (liste séparée par virgules, par lots) | Objet `{claim_id: position}`. L'endpoint d'**écriture** des positions n'a pas été identifié (peut-être `watchman.na-backend.odysee.com`, vu dans les constantes Roku : NV). |
| Réactions | `api.odysee.com/reaction/list` (`FE/ui/redux/actions/reactions.ts`) | `claim_ids` (POST) | Testé en GET : **405**. Écriture (`reaction/react`) interdite. |
| Commentaires | `POST comments.odysee.tv/api/v2?m=comment.List` (`FE/ui/comments.ts`) | `claim_id`, `page`, `page_size`, `top_level`, `sort_by`, `parent_id` | **T** : 200 anonyme ; `result` = `{items, page, page_size, total_items, total_filtered_items, total_pages, has_hidden_comments, has_protected_comments}` ; chaque élément contient `comment_id`, `comment`, `channel_id`, `channel_name`, `channel_url`, `timestamp`, `replies`, `is_pinned`, `is_creator`, `support_amount`, `signature`, `signing_ts`… **`comment.Create` exige `signature` + `signing_ts` produits par `channel_sign`** (`FE/ui/types/comment.d.ts`) : hors périmètre. |
| Playlists publiées | `claim_search claim_type=collection` / `collection_resolve` | `claim_id` | Les éléments sont dans `value.claims[]` (NV en réel). |

## 7. Droits d'accès

- **Contenu payant LBC** (`fee.currency="LBC"`, `amount>0`) : visible dans `resolve`. Pour un utilisateur connecté, l'existence d'un achat se lit via `resolve include_purchase_receipt=true` (champ `purchase_receipt`) ou `purchase_list` (SDK, méthode de portefeuille). **Le plugin doit afficher « payant » et ne jamais lire le flux sans reçu.** Ne jamais appeler `get` ou `purchase_create`.
- **Contenu fiat** (`c:purchase`, `c:purchase:<prix>`, `c:rental`) : `fee` absent ; l'accès se vérifie par `api.odysee.com/customer/list` (`claim_id_filter`, `environment`) (`FE/ui/lbry.ts` l. ~87-95, `hasValidFiatPurchase`). Une fois l'accès obtenu, `get` renvoie une URL signée `secure.odycdn.com` valable 24 h.
- **⚠ Lecture d'un contenu protégé depuis un serveur, même avec les droits : NON VÉRIFIÉ, et probablement bloquée.** Dans `PS@b14b5fc`, le contrôle « flagged » est indépendant de la signature `hash77` : `VerifyAccess` passe, puis `if flagged && !isSpeech → 401`. La route RSS renvoie 404 pour ces claims. On peut vérifier les droits depuis le code source, mais la lecture serveur à serveur de contenus protégés exige probablement une voie officielle d'Odysee. Comme la production diffère déjà du dépôt (§4.3), ce point reste NV et n'est pas déclaré « impossible ».
- **Réservé aux membres** (`c:members-only`) : `get` vérifie côté serveur via `membership_perk/check` (`OAPI processors.go` l. 448-474) ; le frontend utilise `membership_v2/check` (`channel_id`, `claim_ids`). En anonyme : `"authentication required"` (**T**).
- **Non répertorié** (`c:unlisted`) : il faut `signature` et `signature_ts` (lien partagé).
- **Programmé** (`c:scheduled:*` avec `release_time` futur) : `get` renvoie une erreur.
- **Géoblocage** : `GET api.odysee.com/geo/blocked_list` (**T**) → `{data:{videos:{<claim_id|channel_id>:{countries:[{id,trigger,reason,message}] | specials:[…]}}, livestreams:{…}}}` (4 893 entrées vidéo le 2026-11-19) ; il s'applique par claim ou par chaîne (`FE/ui/util/geoRestriction.ts`). Le pays de l'appelant est donné par `legal/requirements` (**T** : `{country:"FR", continent:"EU", gdpr_required:true, …}`). ⚠ Pour un serveur, c'est le pays du **serveur** qui compte.
- **Bloqués / filtrés** : `file/list_blocked` (**T**, liste `outpoints`), `file/list_filtered` (O) ; `claim_search` renvoie aussi une clé `blocked`. Le player-server répond **403** pour les claims bloqués.
- **Contenu mature** : pas de drapeau dédié, seulement des tags (`mature`, `nsfw`…), filtrés côté client (`not_tags`, `nsfw=false`).
- **Réponse du flux sans droits** : 401 (membres / fiat / non répertorié), 402 (payant LBC), 403 (bloqué), 410 (jeton expiré), 429 (abus). La route RSS media renvoie 404.

## 8. Limites de débit observées
- Aucun en-tête `X-RateLimit-*` sur lighthouse, le proxy, api.odysee.com ou comments (Cloudflare est devant tous ces services).
- player-server : limite par IP et par nombre de claims distincts (4 au-delà desquels l'IP est marquée, 10 au-delà desquels on reçoit 429, 2 en mode téléchargement), sur une fenêtre de 120 s, plus un plafond de bande passante par ASN (code de `PS@b14b5fc`, valeurs de production NV).
- Une vingtaine de requêtes à 1,5 s d'intervalle n'ont provoqué aucun 429.
