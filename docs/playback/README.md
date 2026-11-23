# Lecture des vidéos Odysee (lot L7)

Documentation d'administration et d'essai de la lecture. La conception est dans
[`docs/architecture/adr-003-lecture.md`](../architecture/adr-003-lecture.md). Ce document décrit le code livré au
lot L7 (branche `feat/phase6-playback`) et les résultats des essais en conteneur du 2026-11-23.

## Fonctionnement

- **Toute lecture passe par le serveur Jellyfin** (arbitrage A1). Le client appelle le relais d'octets natif
  `/Videos/{id}/stream.mp4?static=true` avec son propre jeton. Le relais appelle le point loopback du plugin
  `GET /Odysee/Relay/{claimId}`, qui répond par une 302 vers l'URL Odysee signée (environ 10 min de validité).
  Le relais suit cette redirection. Il n'y a **ni transcodage ni remux** : ffmpeg n'est jamais lancé.
- **Bande passante** : chaque lecture consomme sur le serveur un flux sortant égal au débit de la vidéo.
- **Source dynamique** : aucune source n'est enregistrée en base. `Fields=MediaSources` renvoie une source
  `Placeholder` (`Protocol=File`, `Path=null`). La vraie source n'existe que dans la réponse `PlaybackInfo`, et le
  plugin la nettoie : `Path`, `RequiredHttpHeaders` et `TranscodingUrl` sont toujours vides.
- **Codecs** : au premier visionnage, le plugin lit l'en-tête MP4 (`moov`). Il fait au plus 3 requêtes Range et
  lit au plus 4 Mio, sans ffprobe. Le résultat est gardé dans le cache disque (`codecs/`). Si la lecture échoue,
  le plugin suppose h264/aac et refera la lecture au visionnage suivant.
  - Sur une vidéo de plusieurs heures, le `moov` dépasse 4 Mio (mesuré : vidéo de 186 min). Le plugin lit alors
    les premiers 4 Mio, ce qui suffit en général pour la piste vidéo. Si la piste audio se trouve au-delà, elle est
    marquée « supposée AAC ».
- **Reprise** : la position est enregistrée par Jellyfin, comme pour un fichier local. La liste « Reprendre »
  fonctionne pour les éléments de « Tendances » et « Récents ». Elle ne fonctionne pas pour les éléments conservés
  ni pour ceux trouvés par la recherche (limite acceptée, L0.6).

## Ce que voit l'administrateur

- **Tableau de bord : « DirectStream ».** Jellyfin Web déclare toute lecture Odysee en `DirectStream`, alors qu'il
  s'agit d'un relais d'octets, sans remux ni transcodage.
- **User-Agent visible par Odysee.** Le relais transmet au CDN `player.odycdn.com` le User-Agent du point
  loopback :
  `Jellyfin-Plugin-Odysee/<version> (+https://github.com/garnajee/jellyfin-plugin-odysee) relay/<marqueur>`.
  Ce marqueur est propre au claim, change toutes les heures, est dérivé d'une clé tirée à chaque démarrage, et ne
  sert à rien sans ticket.
- **Journaux.** En niveau Debug, `StreamBuilder` (hôte) écrit l'adresse loopback et le claim. Le plugin n'écrit
  jamais l'URL signée, le marqueur ni aucun jeton.
- **Politique utilisateur recommandée** : désactiver le transcodage et le remux vidéo. Ce réglage s'applique aussi
  aux bibliothèques locales.

## Messages d'erreur (Jellyfin Web 12.4, interface en français)

| Situation | Code | Texte affiché |
|---|---|---|
| Contenu payant, réservé aux membres ou en location | `NotAllowed` | « La lecture de ce média n'est pas autorisée. » |
| Budget Odysee du foyer épuisé (2 nouvelles vidéos par 2 min) ou 429 d'Odysee | `RateLimitExceeded` | « Ce média ne peut pas être lu à cause de la limite de débit. » |
| Client incompatible avec les codecs réels | `NoCompatibleStream` | « Ce client n'est pas compatible avec le média et le serveur n'envoie pas de format compatible. » |

Dans les trois cas, Jellyfin Web affiche ensuite un second dialogue générique : « Il y a eu une erreur lors de
l'exécution de la requête. Veuillez réessayer plus tard. » Ce comportement vient du client (relevé en L0.2) et le
plugin ne peut pas transmettre de message libre.

## Budget de débit (ADR-003 §8)

Les règles suivantes s'appliquent par défaut. Elles sont codées en dur ; un réglage d'administration est prévu au
lot L8.

- **Foyer** : 2 claims distincts résolus par la voie RSS sur 120 s glissantes.
- **Par utilisateur** : max(1, global − 1) nouveau claim, soit 1 avec la valeur par défaut.
- **Réservation sans flux** : rendue après 30 s, sauf si la résolution RSS a déjà été faite.
- **Claim lu dans les 30 dernières minutes** : il ne consomme pas le seau de l'utilisateur. Sa re-résolution
  (saut ou reprise après expiration de l'URL signée) est inscrite au budget du foyer, car Odysee la compte.
- **429 d'Odysee** : budget gelé jusqu'à la fin de `Retry-After`, 120 s par défaut.
- **Relais simultanés** : 2 par utilisateur, 4 au total.
- **Requêtes de flux** : 120 par minute et par couple (utilisateur, claim).
- **`PlaybackInfo` Odysee** : 30 par minute et par utilisateur.

## Contrôle d'accès

- **Requête anonyme, par clé API ou d'un utilisateur qui ne voit pas l'élément** : l'action de l'hôte s'exécute
  avec un Id aléatoire. La réponse est donc exactement celle d'un Id inconnu. Vérifié en conteneur sur 16 routes :
  statut, `Content-Type` et corps identiques, au `traceId` près pour les réponses ProblemDetails. Seul l'en-tête
  `X-Response-Time-ms` diffère.
- **Utilisateur authentifié** :
  - politique d'autorisation de l'hôte (accès distant, planning parental) ;
  - HLS, remux, audio, sous-titres, pièces jointes, trickplay, `/Items/{id}/File` et `/Download` → 403 ;
  - élément indisponible → 403 ;
  - budget dépassé → 429.
- **Point loopback** :
  - conditions cumulatives : connexion locale, aucun en-tête de transfert, `Host` égal à l'adresse d'écoute,
    marqueur valide (heure courante ou précédente) et ticket à usage unique déposé par la requête de flux autorisée ;
  - tout échec renvoie 404 sans détail.
  - Un nginx placé sur le même hôte en configuration par défaut passe les trois premiers contrôles : seuls le
    marqueur et le ticket l'arrêtent (vérifié, voir plus bas).

## Essais en conteneur du 2026-11-23 (Jellyfin 12.4, image `12.4ubu2604-ls60`)

### Lecture Web (Chromium, Chrome for Testing 1254, sans falsification de `canPlayType`)

| Essai | Résultat |
|---|---|
| Démarrage d'une vidéo de 64 min | `POST PlaybackInfo` : une source, `DP=false`, `DS=true`, `Path=null`, en-têtes vides. Puis `stream.mp4?Static=true`, `Range: bytes=0-` → 206. Lecture effective (`t=17,5 s`, `readyState=4`). Sonde : h264 High 1280x720 + aac (2 requêtes, 1,6 Mo). URL signée réutilisée par le relais, sans seconde résolution |
| Pause de 690 s, puis saut à 3 000 s | Range `bytes=326893568-` → **206**, lecture à `t=3019,9 s`. Côté serveur, dans l'ordre : `StreamGuardFilter` (ticket déposé), rappel (cache de 5 min expiré, codecs connus, aucun appel réseau), résolution RSS par le point loopback, puis 302 |
| Reprise | Position enregistrée par Jellyfin : 3 019 s. L'élément figure dans `/UserItems/Resume`. Le bouton Reprendre envoie `StartTimeTicks=30198322720`, puis Range → 206, lecture à `t=3036 s` |

### Migration et modèle de source

| Essai | Résultat |
|---|---|
| Migration sur l'ancienne base (80 éléments du modèle statique) | `80 Path effacés, 80 sources enregistrées supprimées`. En base, `Path` est NULL pour les 81 vidéos. `PlaybackInfo` renvoie une seule source, sans Id en double |
| Base remise à zéro, listage de 40 éléments avec `Fields=MediaSources,Path` | 40 sources `Placeholder`, aucun appel du rappel, aucune résolution RSS |

### Contrôle d'accès et anti-transcodage

| Essai | Résultat |
|---|---|
| Relais anonyme et par clé API | Réponse identique à celle d'un Id inconnu (voir « Contrôle d'accès ») |
| Point loopback (depuis le conteneur) | Refusé dans chaque cas : sans marqueur, avec un marqueur forgé, avec `X-Forwarded-For`, avec un `Host` étranger, avec un claim invalide, depuis l'hôte (passerelle Docker) |
| Point loopback avec un marqueur valide mais sans ticket | Marqueur capturé sur la boucle locale (`tcpdump` dans un conteneur Alpine partageant le réseau, jamais affiché), puis rejoué : 404, journal `refus ("ticket")`. Le ticket avait été consommé par la requête de flux d'origine (206) |
| Planning parental hors plage (bob) | Flux → 403, raison journalisée `parental-schedule`, aucun appel Odysee. Planning retiré ensuite |
| 3ᵉ relais simultané d'alice (deux téléchargements lents en cours) | 429. Après l'abandon des deux clients : 206 (le bail est bien rendu en fin de réponse) |
| Anciennes routes `/Odysee/Play` et `/Odysee/Stream` | 404 |
| nginx par défaut sur le même hôte (Alpine, espace réseau partagé avec Jellyfin, `proxy_pass` seul) | Refusé par le marqueur. Avec un `X-Forwarded-For` envoyé par le client : refusé par l'en-tête de transfert |
| Routes de transcodage, sous-titres, pièces jointes, trickplay, fichier (alice) | 403. Aucun processus ffmpeg ni ffprobe, aucun journal `FFmpeg.*` |

### Erreurs et budget

| Essai | Résultat |
|---|---|
| Élément indisponible (simulé : étiquette `odysee:indisponible` posée par l'API d'administration, puis retirée) | `NotAllowed`, aucune source, aucun appel réseau. Flux → 403 |
| Budget, trois utilisateurs en moins de 120 s | alice, claim B : accepté. alice, deuxième claim : `RateLimitExceeded` (seau). bob, claim C : accepté. admin, claim D : `RateLimitExceeded` (budget global). Aucune résolution RSS pour les refus |
| `PlaybackInfo` d'un administrateur avec `userId=bob` (RS-M5) | Aucune réservation, aucun appel réseau |

### Points non couverts

- **nginx avec `KnownProxies` renseigné** : non joué.
- **HTTPS seul** : non joué.
- **Firefox** : non rejoué au lot L7.
- **Mode réseau hôte (`network_mode: host`) avec le proxy du NAS** : à vérifier sur le NAS (V10).
- **Gel du budget après un 429 réel d'Odysee** : non provoqué volontairement, pour ne pas bloquer le budget du foyer.
  Il est couvert par les tests unitaires.

## Essais humains Android et Android TV (à faire avant la clôture du lot)

La liste H1 à H10 de [`docs/phase3/l0-results.md`](../phase3/l0-results.md) s'applique, avec les adaptations
suivantes au code du lot L7.

- **Journal à suivre** :
  `docker exec odysee-jellyfin-test sh -c 'tail -f $(ls -t /config/log/log_*.log | head -1)' | grep -E "Odysee\.(Playback|Security)|Rappel dynamique|Point loopback|Flux Odysee|PlaybackInfo Odysee"`
- **H2 (Q11)** : vérifier si une ligne `Rappel dynamique` ou une réservation apparaît en ouvrant la page de détail
  sans lancer la lecture. Si oui, il faut déplacer la réservation à la première requête de flux (ADR-003 §2,
  conditionnel).
- **H3 et H5** : relever les lignes `Flux Odysee autorisé`, `Point loopback Odysee : 302` et toute ligne
  `Route refusée` (tentative de HLS ou de remux).
- **H7** : le forçage d'erreur du prototype n'existe plus. Procéder ainsi :
  - `NotAllowed` : poser l'étiquette `odysee:indisponible` sur un élément par l'API d'administration
    (`POST /Items/{id}`), puis la retirer ;
  - `RateLimitExceeded` : lancer 2 nouvelles vidéos en moins de 2 minutes avec le même compte ;
  - `NoCompatibleStream` : ne peut être obtenu qu'avec un profil client incompatible.
- **H8** (seulement si H3 ou H4 échoue) : passer `PlaybackPathMode` à `PathApiKey` dans la configuration du
  plugin, refaire H3 à H5, puis remettre `Flags`.
- **Débit Odysee** : au plus 2 vidéos différentes par tranche de 2 minutes pour tout le foyer.

## Constats complémentaires du lot L7 (2026-11-23, conteneur Jellyfin 12.4)

- **Oracle de temps résiduel** : pour une route refusée, la réponse est identique à celle d'un Id inconnu (statut,
  `Content-Type`, corps), seul l'en-tête `X-Response-Time-ms` diffère : ~8,8 ms pour un élément Odysee contre ~3,8 ms
  pour un Id inconnu. Risque accepté (l'Id d'élément n'est pas calculable sans la clé d'identité, ADR-002 §1).
- **Bug de l'hôte** : `POST /Items/{id}/PlaybackInfo` appelé avec une clé API (Guid utilisateur vide) et un profil
  client renvoie 500 (`GetUserById(Guid.Empty)` côté Jellyfin). Corps générique, aucune donnée ne fuit ; masque le test
  V8 ter par clé API.

## Limites et risques résiduels

Corrigés après la revue de sécurité L7 (voir `docs/PLAN.md`) : une sonde sans 206 retire la source lisible et le 302
pendant 10 min (F1) ; plafond global de 6 résolutions RSS par 120 s même pour un claim actif, 3 claims engagés par
utilisateur, cache négatif de 60 s (F2) ; garde financière réévaluée même quand l'URL signée vient du cache (F3) ;
visibilité vérifiée avant la réservation de budget de `PlaybackInfo`, compteur global pour les appels sans utilisateur
(F4). Les valeurs sont regroupées dans `RateLimiterOptions` (réglables au lot L8).

Restent ouverts, à régler au lot L8 :

- **F5, épuisement des relais** : un compte authentifié (ou plusieurs) peut occuper les 4 relais globaux
  (2 par utilisateur) et priver les autres de lecture. Pas de priorité ni de quota par foyer au-delà de ces plafonds.
- **F6, tickets liés au claim seulement** : un ticket à usage unique est lié au claim, pas à l'utilisateur ni à la
  requête de flux qui l'a déposé ; une requête loopback portant le marqueur du claim peut le consommer.
- **F7, mode `PathApiKey`** : le jeton de l'utilisateur figure dans le chemin du média (`ApiKey=` dans l'URL de la
  source) ; il peut apparaître dans les journaux du proxy inverse ou de l'hôte. Mode non recommandé par défaut.
- **F8, oracle temporel** : voir « Constats complémentaires » ci-dessus (~8,8 ms contre ~3,8 ms).
