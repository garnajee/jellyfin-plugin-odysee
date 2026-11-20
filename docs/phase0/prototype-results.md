# Résultats du prototype en conteneur — phase 0 (2026-11-19)

Exécutés par l'orchestrateur sur `lscr.io/linuxserver/jellyfin:12.4ubu2604-ls60` (colima, arm64), plugin
compilé depuis le commit `748bbb1`, codecs de test `h264`/`aac` réglés avant le premier parcours.
Appels réels vers Odysee, contenus gratuits uniquement. Détail des composants : [`prototype-notes.md`](prototype-notes.md).

| # | Scénario | Résultat | Preuve |
|---|---|---|---|
| 1 | Chargement du plugin, dossier monté en lecture seule | **OK** | Journal `Loaded plugin: Odysee 0.0.1`, `/Plugins` → `Active` |
| 2 | Navigation canal (Tendances, Récents) sans aucune requête RSS | **OK (navigation) / absence de RSS non prouvée en conteneur** | 20 éléments, métadonnées (titre, durée, ProviderIds `Odysee`=claim_id). Le plugin ne journalise pas ses appels RSS : l'absence de ligne dans les journaux n'est **pas une preuve**. Garantie actuelle : revue de code + tests unitaires (le canal n'appelle pas le résolveur). Phase 2 : journaliser chaque résolution (URL masquée) et compter dans les statistiques |
| 2b | `Path` stocké en base sans URL signée | **OK** | `http://127.0.0.1:8096/Odysee/Stream/{claimId}?r=…` |
| 3 | `PlaybackInfo` (utilisateur standard, profil MP4/H.264) | **OK** | `SupportsDirectPlay=true`, `SupportsTranscoding=false`, `TranscodingUrl=null`, `Path` = URL à jeton (`u`,`e`,`s`) |
| 3b | `PlaybackInfo` avec un profil client incapable de lire le MP4 | **OK côté serveur** | `ErrorCode=NoCompatibleStream`, aucune `TranscodingUrl`. **Affichage côté client NON VÉRIFIÉ** (l'étude indique un message générique sur le Web) |
| 4 | Routes de transcodage/remux pour un élément Odysee | **OK** | `master.m3u8`, `main.m3u8`, `stream.mp4?VideoCodec=…`, `stream` sans `static` → **403** ; aucun processus ffmpeg lancé |
| 5 | `/Odysee/Play/{claimId}` authentifié | **OK** | 302 vers `player.odycdn.com/v6/streams/…` fraîchement signé ; 401 sans authentification |
| 6 | Relais serveur `static=true` | **OK** | 206, `video/mp4`, `Content-Range` correct |
| 7 | Route interne `?r=` appelée hors loopback du conteneur | **OK (refusée)** | 401 |
| 8 | Recherche globale (`/Search/Hints`, `/Items?searchTerm=`) | **OK avec limite** | Résultats Odysee dans la recherche native en 2–3 s. **Premier appel pour un terme : seuls les éléments déjà en base** ; création en arrière-plan ; 3ᵉ appel : 21 résultats |
| 9 | Saut au-delà de l'expiration de l'URL signée (~10 min) | **OK côté serveur** | `Range` à l'octet 1,5 Go, à t=0 puis t=690 s : URL CDN brute 206 → **403** ; relais `static=true` 206 → **206** ; URL à jeton du plugin (suivie avec redirection) 206 → **206**. Reste à vérifier : un navigateur réutilise-t-il l'URL CDN obtenue après la 302 pour ses sauts suivants ? (test client Web) |
| 9b-web | Navigateur Chromium : saut après expiration de l'URL signée, en lecture directe via 302 | **ÉCHEC (constat)** | Simulation locale isolée (`tests/manual/redirect-seek-test.js`, Chromium 1254) : au saut, Chromium réutilise l'URL post-redirection → 403 → `MEDIA_ERR_NETWORK`. La voie Web doit passer par le relais serveur (validé ligne 9) |
| 9b | Reprise de lecture via Jellyfin (alice) | **OK** | `Sessions/Playing` → `Progress` → `Stopped` à 30 % : `UserData.PlaybackPositionTicks=18000000000`, élément présent dans `/UserItems/Resume` |
| 9c | Isolation de la progression entre utilisateurs | **OK** | Même élément, admin : `PlaybackPositionTicks=0` |
| 9d | Identifiant stable et progression après redémarrage du serveur | **OK** | Après `down`/`up` : même `Id`, même `ProviderIds`, position conservée, toujours dans « Reprendre » |
| 9e | Garde financière de bout en bout (`/Odysee/Play`, alice) | **OK** | Claim payant (10 LBC) → **403** `(Paid)` ; claim `c:members-only` → **403** `(MembersOnly)` ; claim inexistant / Id invalide → 404. Le motif du refus prouve que la garde a tranché ; l'absence d'appel RSS repose sur les tests unitaires (voir ligne 2) |
| 10 | Clients réels (Jellyfin Web, Android, Android TV) | **NON TESTÉ** | Nécessite un humain devant les clients |
| 11 | Dossiers par utilisateur / isolation | **NON COUVERT** par le prototype | Phase 2 (architecture) |

## Constats à reporter en phase 2

Voir aussi l'audit complet : [`audit-phase0.md`](audit-phase0.md) (E1 SSRF des miniatures, M1 jeton relais permanent,
M2 route `/Odysee/Play` trop permissive, M3 jeton client porteur, M4 contenu mature, M5 recherche non bornée).

- **Disparition des éléments sortis d'un dossier** : Jellyfin supprime les éléments de canal qui ne figurent plus
  dans un dossier (cache de 3 h). Une vidéo qui quitte « Tendances » peut disparaître de « Reprendre ». La phase 2
  doit prévoir un dossier persistant (ex. « En cours / Historique ») qui garde les éléments regardés.
- **Garde loopback de la route `?r=`** : sur la cible réelle (DS923+, LinuxServer), le mode `network_mode: host` et le
  proxy inverse intégré de DSM sont courants ; des requêtes externes peuvent alors arriver depuis 127.0.0.1. À vérifier
  **sur le NAS** (en-têtes de transfert ajoutés par DSM ?), pas sur colima. Risque potentiellement élevé.
- **Clients qui lisent `MediaSources` hors `PlaybackInfo`** : ils reçoivent le chemin `127.0.0.1` et ne peuvent pas lire.
  À inclure dans les tests clients.
- **Routes de téléchargement et de sous-titres non bloquées** pour les éléments Odysee.
- **Secret HMAC dans la configuration du plugin**, lisible par les administrateurs via l'API : à déplacer sous `DataPath`.
- **Codecs vides par défaut** : en l'état, rien n'est lisible sans réglage. Supposer H.264 à tort (fichier HEVC/VP9)
  ferait échouer le client avec une erreur générique, contraire au §7.1. Décision de stratégie de codec nécessaire
  avant de figer l'architecture de lecture.
- Recherche : attendre la création des éléments (délai borné) au premier appel au lieu de répondre avec la base seule.
- Les listes d'éléments (`/Items?Fields=MediaSources`) exposent `SupportsTranscoding=true` (valeur normalisée par
  Jellyfin) ; seule la réponse `PlaybackInfo` est réécrite. Sans conséquence observée (routes de transcodage bloquées),
  mais à garder en tête pour les clients qui ne passent pas par `PlaybackInfo`.
- Codec réel inconnu côté métadonnées Odysee : décision nécessaire (supposer H.264/AAC, ou sonder une seule fois
  l'en-tête MP4 à la première lecture, sans téléchargement complet).
