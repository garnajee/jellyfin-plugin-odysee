# Phase 0 : étude de faisabilité côté Odysee

> 2026-11-19. Agents : `odysee-expert` et `auth-expert`. Détail des endpoints et des sources : [`docs/odysee/api-inventory.md`](../odysee/api-inventory.md).
> Tous les tests réels sont **anonymes**, espacés de 1,5 s au moins, et faits avec un User-Agent identifiable. Pour les flux, seulement des requêtes `HEAD` ou `Range: bytes=0-1`. Aucun identifiant, aucun appel d'achat ni d'écriture.

## 1. Verdict

| Besoin | Faisable ? | Moyen | Confiance |
|---|---|---|---|
| Recherche | **Oui** | lighthouse (renvoie des identifiants) puis hydratation par `claim_search` | Élevée (testé) |
| Catalogues tendances, récents, par chaîne, par tags | **Oui** | `claim_search` anonyme | Élevée (testé) |
| Métadonnées (titre, description, miniature, durée, date, tags, langue, chaîne) | **Oui** | `resolve` / `claim_search` | Élevée (testé) |
| Lecture MP4 directe avec Range, sans transcodage | **Oui, sous conditions** | redirection RSS publique `odysee.com/$/rss/media/…` → URL signée (10 min) → MP4 original, 206 OK | Moyenne (testé, mécanisme non documenté) |
| Lecture via `streaming_url` « brut » (`/v6`, `/api/v3`) depuis un serveur | **Non** sans usurper Origin, Referer ou UA | 401 anti-abus | Élevée (testé) |
| HLS multi-qualités | **Non vérifié** | 308 vers `master.m3u8` réservé aux requêtes non marquées | Faible |
| Connexion par compte individuel, sans mot de passe | **Oui, deux voies** | (A) OIDC device flow Keycloak, à condition qu'Odysee fournisse un `client_id` ; (B) lien magique sur `auth_token` legacy | Moyenne (A testé jusqu'à la découverte seulement ; B observé dans un client officiel, non testé) |
| Abonnements, historique, Watch Later, favoris, playlists | **Oui en lecture** | `subscription/list`, `preference_get shared`, `user/view_history`, `file/last_positions` | Moyenne (observé, non testé faute de compte) |
| Commentaires (lecture) | **Oui** | `comment.List` anonyme | Élevée (testé) |
| Contenu payant ou réservé aux membres | Vérifier les droits : oui (source). **Lire depuis le serveur, même avec les droits : NON VÉRIFIÉ, probablement bloqué** (filtre « flagged » indépendant de `hash77`, route RSS → 404) ; à défaut, « non disponible » | `resolve` + `customer/list` / `membership_v2/check` ; `get` signé | Faible |

## 2. Endpoints utilisables
1. **Recherche** : `GET https://lighthouse.odysee.tv/search?s=…&size=…&from=…&claimType=file&mediaType=video&free_only=true&nsfw=false`. La réponse est un tableau `{claimId, name, channel_claim_id}`, paginé par `from`.
2. **Catalogue et métadonnées** : `POST https://api.na-backend.odysee.com/api/v1/proxy` (JSON-RPC 2.0) avec les méthodes `claim_search` et `resolve`, anonymes. Tendances : `order_by:["trending_group","trending_mixed"]` (que le SDK marque comme dépréciés au profit de `trending_score`, qui marche aussi). Récents : `order_by:["release_time"]` + `release_time:"<now"`. Durée : `value.video.duration` ; miniature : `value.thumbnail.url`, à passer par `thumbnails.odycdn.com/optimize/s:W:H/…`.
3. **URL de lecture** : `get` (proxy) **uniquement sur un contenu vérifié gratuit**. Pour un serveur, l'URL réellement lisible est celle de la redirection RSS : `https://odysee.com/$/rss/media/{name}/{claim_id}/{sd6}.{ext}` → 302 vers `player.odycdn.com/v6/streams/…?download=true&magic=…&rss_exp=…&rss_sig=…`.
4. **Commentaires** : `POST https://comments.odysee.tv/api/v2?m=comment.List`.
5. **Filtrage** : `api.odysee.com/geo/blocked_list`, `file/list_blocked`, `file/list_filtered`.
6. **Données d'un compte** (jeton requis, lecture seule) : `subscription/list`, `preference_get {key:"shared"}`, `user/view_history`, `file/last_positions`, `reaction/list`, `customer/list`, `membership_v2/check`.

## 3. Flux vidéo : résultats des tests réels
Claim gratuit testé : `ee58d95e7e42ec9479e13b28d57556f9ffb373dc` (@Odysee, « Channel Roundup: May 2026 », MP4 de 362 Mo).

- `get` anonyme → `streaming_url = https://player.odycdn.com/v6/streams/<id>/786fca.mp4`.
- `HEAD` et `GET Range 0-1` sur cette URL, et sur `/api/v3/streams/free/…` : **401** « this content cannot be accessed at the moment ». C'est le filtre anti-abus du player-server, qui n'accepte qu'un `Origin` ou `Referer` odysee.com, un UA `LBRY/` ou `Roku/`, `X-Requested-With: com.odysee.app`, ou `magic=<ts>` de moins de 5 min (`player-server@b14b5fc player/http_handlers.go` l. 65-181). L'exemption `/api/v3/` présente dans le dépôt **n'est pas active en production**.
- **Voie RSS** (le mécanisme qu'Odysee publie lui-même dans ses flux RSS publics de chaîne, destinés aux applis de podcast tierces) : `HEAD https://odysee.com/$/rss/media/…/786fca.mp4` → **302** vers une URL `player.odycdn.com` signée (`rss_exp` = +600 s). Sur cette URL : `HEAD` → **200**, `Content-Type: video/mp4`, `Content-Length: 361921226`, `Accept-Ranges: bytes`, `Access-Control-Allow-Origin: *` ; `GET Range: bytes=0-1` → **206**, `Content-Range: bytes 0-1/361921226`. Aucun Referer ni Origin n'est nécessaire. Hôte final : `player.odycdn.com` (CDN77). Une requête Range envoyée 434 s après l'émission (après l'expiration de `magic`, `x-77-cache: MISS`) répond encore **206**. À 634 s, après `rss_exp`, la réponse devient **403 `downloads are currently disabled`**. La durée de vie réelle de l'URL est donc d'**environ 10 min**, et `rss_exp` est appliqué en production (ce qui diffère du dépôt public).
- Contenus `c:members-only` / `c:purchase` : `get` anonyme → `"authentication required"` ; route RSS → 404.

**Conséquences pour l'architecture** (à valider par `playback-expert` et `jellyfin-architect`) :
- L'URL expire (environ 10 min, mesuré). Une lecture longue avec des déplacements risque d'échouer si le client Jellyfin garde l'URL. Il faut soit un **proxy HTTP dans le plugin** qui réobtient une URL signée à chaque requête Range après expiration (en relayant les octets sans transcodage), soit une redirection 302 fraîche par requête vers un endpoint du plugin. Le relais d'octets consomme la bande passante du NAS.
- D'après le code, la signature RSS (`HMAC(secret, "rss-v1\n<claim>\n<sd>\n<exp>")`, `web/src/routes.js` l. 127-132) **ne contient pas l'IP**. Le plugin pourrait donc renvoyer au client Jellyfin une redirection 302 fraîche plutôt que relayer les octets ; chaque client porterait alors la limite par IP sur sa propre adresse. Validation côté CDN NV.
- Sécurité : la route RSS media appelle `get` côté Odysee. Elle ne doit être appelée **qu'après** vérification de la gratuité du claim (voir §5).
- `download=true` active une limite plus stricte : **plus de 2 claims distincts par IP en 120 s → 429** (`firewall.go`). Tous les utilisateurs d'un même serveur Jellyfin partagent la même IP. Il ne faut **jamais** sonder un flux pendant la navigation dans le catalogue, seulement au lancement de la lecture.
- Le format est le fichier **original** (`source.media_type`, en pratique `video/mp4` H.264/AAC pour l'essentiel des contenus vus). Pas de choix de qualité. Les sources non MP4 (mkv, webm…) doivent passer en lecture directe ou être signalées incompatibles, **sans transcodage**.

## 4. Authentification recommandée
1. **Recommandée : OAuth 2.0 Device Authorization Grant (RFC 8628)** sur `https://sso.odysee.com/auth/realms/Users` (Keycloak). La découverte (testée) annonce `device_authorization_endpoint`, le grant `device_code`, `refresh_token`, PKCE S256 et `offline_access`. C'est la méthode de l'appli Roku officielle (client public `odysee-roku`, sans secret), et odysee.com publie la page `/$/activate` qui redirige vers la page de saisie du code. Avantages : **aucun mot de passe ne transite par Jellyfin**, jetons à durée limitée avec renouvellement et révocation, connexion possible depuis un téléphone. Cela convient aux clients TV et Android : le plugin affiche un code, l'utilisateur va sur `odysee.com/$/activate`.
   **Bloquant** : odysee-api exige `aud` contenant `odysee-apis`, et Odysee demande aux tiers de solliciter la création d'un client (README `oidc-examples`). **Il faut obtenir d'Odysee un `client_id` dédié** (ex. `jellyfin-plugin-odysee`) avec le device flow activé. Réutiliser `odysee-roku` est exclu.
2. **Repli : lien magique sur `auth_token` legacy** (`user/new` → `user/exists` → `user_email/resend_token` → l'utilisateur clique le lien reçu par e-mail sur n'importe quel appareil → interrogation de `user/me` jusqu'à `has_verified_email`). **Pas de mot de passe requis**, mais le compte doit déjà exister et un reCAPTCHA peut être demandé sur la page de vérification. Utilisé par l'appli Tizen officielle (`odysee-tizen@b6c63b5`). Inconvénients : API interne non documentée, jeton sans expiration connue, et `user/new` crée un utilisateur anonyme Odysee par connexion. **Non testé.**
3. **Identifiant et mot de passe** (`user/signin` ou grant `password`) : techniquement pris en charge, mais **à ne pas implémenter** sans validation humaine. Ce n'est pas nécessaire, puisque les deux voies précédentes s'en passent.
- Stockage : un jeton par `UserId` Jellyfin, jamais journalisé (le `auth_token` passe en paramètre de requête sur api.odysee.com : **masquer les URL dans les journaux**).

## 5. Ce qui est impossible ou à proscrire
- Lire `streaming_url` directement depuis le serveur ou le client Jellyfin (401). Les contournements (usurper `Origin`/`Referer` odysee.com, un UA `LBRY/` ou `Roku/`, ou forger `magic=`) violent les CGU §5 i) (« *Circumvent or attempt to circumvent any filtering, security measures…* ») et nos règles.
- Appeler `get` sur un contenu dont `fee > 0` : **odysee-api déclenche `purchase_create` et débite le portefeuille** (`odysee-api@913fc2f app/query/processors.go` l. 187-260). Il faut une garde stricte équivalente à `ui/util/purchase-protection.ts`. **La même garde vaut pour la route RSS media**, qui appelle `get` côté serveur Odysee (`web/src/routes.js` l. 168-186 → `fetchStreamUrl.js`).
- Lire depuis le serveur un contenu protégé (membres, fiat, non répertorié) même avec les droits : NON VÉRIFIÉ, et probablement refusé par le filtre « flagged ».
- Acheter, s'abonner à une adhésion, commenter, réagir, s'abonner, écrire des préférences ou des positions : hors périmètre (et l'écriture de commentaires exige `channel_sign`).
- Lire un contenu payant, réservé aux membres, non répertorié ou programmé sans droits : refusé par le serveur (401/402/403). Il doit être marqué indisponible dans Jellyfin.
- Prendre en charge le HLS ou les variantes de qualité : non vérifié, et probablement inaccessible sans requête « non marquée ».
- Garantir un service stable : aucune de ces API n'a de contrat public.

## 6. Conditions d'utilisation
`odysee-frontend@b092a74 web/page/tos/view.tsx`, « Last Updated: February 2025 » :
- §5 a) interdit d'utiliser les Services d'une manière qui pourrait « *overburden or impair the functioning of the Services* » : il faut un cache et un débit faible.
- §5 c) « *Cheat or utilize unauthorized exploits* » ; §5 i) interdit le contournement des mesures de sécurité ou de filtrage.
- §5 f) interdit de collecter des informations sur les utilisateurs sans leur consentement.
- §4 b-c : les achats lient l'utilisateur au créateur. Le plugin ne doit jamais acheter.
- §6 : interdiction de reprendre les marques ou le « framing » sans accord. Ne pas présenter le plugin comme officiel (§7 a).
- **Aucune clause n'interdit explicitement les clients tiers, l'accès automatisé ou le scraping**, et `robots.txt` est `Allow: /`. Le dépôt publie même un `llms.txt` qui documente l'intégration des clients. Il n'existe toutefois **aucune licence d'API** : l'accès est toléré, pas garanti.
- Limites de débit observées : aucun en-tête de quota. Côté flux, la limite de player-server s'applique par IP et par claim (§3). Notre test de 20 requêtes à 1,5 s d'intervalle n'a provoqué aucun 429.

## 7. Risques globaux
| Risque | Gravité | Atténuation |
|---|---|---|
| API internes non documentées (proxy, api.odysee.com, lighthouse, routes RSS) qui peuvent changer sans préavis | Élevée | Couche client isolée, tests de contrat, hôtes configurables, dégradation propre |
| La voie RSS media (seule lecture serveur testée) n'est pas un contrat public ; Odysee peut la restreindre (secret `RSS_MEDIA_AUTH_SECRET`, TTL configurable) | Élevée | Demander à Odysee une voie officielle ; prévoir une désactivation |
| Expiration de l'URL signée (environ 10 min, 403 ensuite) pendant la lecture | Élevée | Proxy ou redirection rafraîchie par le plugin |
| Limitation 429 par IP partagée (plus de 2 claims distincts en 120 s en `download=true`) | Moyenne-élevée | Pas de sondage de flux hors lecture ; nombre de lectures simultanées limité ; message clair |
| Achat involontaire via `get` | **Critique** | Garde obligatoire et tests unitaires dédiés |
| Device flow dépendant d'un `client_id` qu'Odysee doit fournir | Moyenne | Repli sur le lien magique (validation humaine) ; démarche auprès d'Odysee |
| Géoblocage évalué sur le pays du serveur, pas de l'utilisateur | Faible | Appliquer `geo/blocked_list` avec le pays du serveur |
| Instabilité du backend (erreurs `EOF` transitoires vues sur le proxy) | Moyenne | Nouvelles tentatives avec délai croissant, cache |
| Dépréciation de `trending_group/mixed` | Faible | Utiliser `trending_score` en repli |
| Sondage des médias ou scan de bibliothèque Jellyfin demandant les flux de nombreux claims → 429 | Élevée | À traiter par `playback-expert` / `jellyfin-architect` : aucune requête de flux avant une lecture explicite |

**Re-test d'expiration** (fait) : 206 à T+434 s, 403 à T+634 s. L'URL signée RSS expire bien après environ 10 min (§3).

## 8. Tâches restantes
- Obtenir l'accord de l'orchestrateur ou de l'humain pour : (a) contacter Odysee afin de demander un `client_id` OIDC (device flow) et la confirmation que la voie RSS media est acceptable pour un client tiers ; (b) télécharger un `master.m3u8` (quelques Ko) pour vérifier le HLS ; (c) tester le lien magique avec un compte de test dédié.
- Tester avec un vrai jeton (compte de test) les formes de réponse de `subscription/list`, `preference_get shared`, `user/view_history`, `file/last_positions`, `customer/list` et `membership_v2/check`.
- Identifier l'endpoint d'écriture des positions de lecture (`watchman` ?), si un jour la synchro de reprise vers Odysee est voulue.
- Mesurer la proportion de sources non MP4.
