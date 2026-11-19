# Rapport de faisabilité — phase 0 (2026-11-19)

Rapport consolidé de l'orchestrateur. Études détaillées :
[`jellyfin12-study.md`](jellyfin12-study.md) · [`odysee-study.md`](odysee-study.md) · [`../odysee/api-inventory.md`](../odysee/api-inventory.md).

**Verdict : faisable SOUS CONDITIONS, pour les contenus gratuits.** La lecture n'est pas encore prouvée
(voir §3). Les contenus payants et réservés aux membres ne sont **pas livrables** en l'état (voir §5).

## 1. Vérifications faites par l'orchestrateur (contre-expertise des agents)

| Affirmation | Vérification | Résultat |
|---|---|---|
| Jellyfin 12.4 = dernière stable, NuGet `Jellyfin.Controller` 12.4.0 publié | `gh api …/releases`, `api.nuget.org` | Confirmé |
| `ISearchProvider` / `IInternalSearchProvider` / `IExternalSearchProvider` existent en v12.4, `ISearchableChannel` supprimé | grep dans les sources v12.4 (`MediaBrowser.Controller/Library/`) | Confirmé |
| `SupportsTranscoding` est recalculé par le serveur (profil client + permissions utilisateur) : le plugin ne peut pas l'imposer | `Jellyfin.Api/Helpers/MediaInfoHelper.cs` L285-305 (v12.4) | Confirmé |
| `streaming_url` Odysee (`player.odycdn.com/v6/streams/…`) refuse un serveur | `HEAD` anonyme → **401** | Confirmé |
| Pièce jointe RSS publique `odysee.com/$/rss/media/{name}/{id}/{sd6}.mp4` → 302 vers URL signée, MP4 original, Range OK | `HEAD` → 302 ; `Range: bytes=0-1` → **206**, `video/mp4`, `Content-Range: bytes 0-1/709141114` | Confirmé |

## 2. Architecture retenue (décision de l'orchestrateur)

- **Canal Jellyfin (`IChannel`) + fournisseur de recherche `IInternalSearchProvider`**, `net10.0`,
  paquets Jellyfin épinglés en 12.4.0, `targetAbi 12.4.0.0`.
  - Le canal porte la navigation : populaires, récents, et plus tard abonnements / playlists par utilisateur.
  - Le fournisseur de recherche alimente la recherche globale (seul champ de saisie disponible sur tous les clients).
- **Repli** si le fournisseur de recherche ne peut pas créer d'éléments à la volée : canal seul ; la recherche
  ne trouve alors que les éléments déjà parcourus.
- **Écarté : bibliothèque `.strm`** (ffprobe à chaque lecture, URL figées sur disque, aucun contenu par utilisateur).
- **Transcodage** :
  - le remux ffmpeg est **interdit** au même titre que le transcodage pour les éléments Odysee ;
  - le relais d'octets de Jellyfin (`/Videos/{id}/stream?static=true`, sans ffmpeg) est **autorisé** : ce n'est
    pas un transcodage, mais il consomme la bande passante du NAS (le nouveau lecteur Android TV l'utilise toujours) ;
  - garde-fou à prototyper : filtre ASP.NET du plugin refusant les routes de transcodage/HLS pour les éléments Odysee ;
  - recommandation documentée : politique utilisateur sans transcodage ni remux. **Attention : cette politique
    s'applique aussi aux bibliothèques locales de l'utilisateur.**

## 3. Point central : URL signées de 10 minutes

L'URL de lecture obtenue via RSS expire en **~10 minutes** (mesuré : 206 à 434 s, 403 à 634 s pour une nouvelle requête).
Toute reprise, avance rapide ou reconnexion au-delà de ce délai frappe une URL morte.

- Modèle A (URL stockée en base au listing) : **exclu**.
- Modèle B (URL résolue à la lecture, cache Jellyfin de 5 min) : règle le démarrage, pas les sauts ultérieurs.
- Piste : **point de redirection stable du plugin** (`/Odysee/Play/{claimId}`) qui renvoie une 302 vers une URL
  fraîchement signée à chaque requête. Il doit être **authentifié** (sinon n'importe qui ferait interroger
  Odysee par le NAS : abus et limite de débit).
- À prouver en prototype : avance rapide au-delà de 15 min sur Web et sur le nouveau lecteur Android TV ;
  le relais `static=true` suit-il une redirection et re-résout-il la source à chaque requête ?

## 4. Contraintes réelles d'exploitation

- **Limite de débit Odysee par IP** : ~2 claims distincts en 120 s en mode flux, sinon 429. Le NAS et tous les
  clients du foyer partagent la même IP publique. Invariant : **le listing, la recherche et les analyses ne touchent
  jamais les URL RSS ou de flux ; seule une lecture effective le fait.**
- **Seul le MP4 progressif est viable** : depuis Jellyfin 12.0, une source HLS/DASH n'est jamais lue en direct
  (`StreamBuilder.ManifestContainers`). Choix de qualité : le MP4 original seulement ; pas de variantes en V1.
- **Erreur de lecture explicite (§7.1)** : quand le client ne sait pas lire le MP4 et que le transcodage est coupé,
  Jellyfin ne renvoie pas d'erreur propre. Prototype : un filtre peut-il réécrire `PlaybackInfo` avec
  `ErrorCode = NoCompatibleStream` ? Sinon : **limitation**.
- **API Odysee non documentées** : lighthouse, proxy SDK, RSS, SSO sont observés dans les clients officiels, sans
  contrat. Chaque appel passe par une abstraction remplaçable.

## 5. Exigences non satisfaites à ce stade

| Exigence | État | Raison |
|---|---|---|
| Contenus payants (§1.8, §7.4) | **Non livrable** | Lecture par un serveur non vérifiée et probablement bloquée ; `get` avec jeton utilisateur sur un claim payant déclencherait un **achat**. Le prototype les **exclut du catalogue** ; l'affichage « indisponible » avec erreur explicite (§5.2, §7.4) reste à concevoir. |
| Contenus réservés aux membres | **Non livrable** | Même raison ; vérification des droits possible, lecture non. Exclus du catalogue dans le prototype. |
| Connexion individuelle Odysee (§6) | **Bloquée par un tiers** | Voie propre : OAuth Device Flow (`sso.odysee.com`, sans mot de passe) mais il faut un `client_id` délivré par Odysee. Repli : lien magique par e-mail (non documenté, reCAPTCHA possible). |
| Page de réglages utilisateur (§10) | **Impossible nativement** | Aucune page de plugin visible des non-administrateurs (Web, Android TV). Pistes : code de connexion affiché via le canal, contrôleur `[Authorize]`. |
| Interactions (likes, commentaires, abonnements) | **Non exposables** | Aucun bouton natif extensible dans les clients. Lecture des commentaires possible plus tard ; écriture : non. |
| Variantes de qualité | **Non livrable** | HLS exclu (voir §4). |

Invariant de sécurité financière : **ne jamais appeler `get` (directement ou via RSS) sur un claim `fee > 0` ou
réservé aux membres, ni avec un jeton utilisateur** ; vérification par `resolve` avant toute construction d'URL.

## 6. Prototype — ordre par risque

1. Rafraîchissement de l'URL signée lors des sauts > 15 min (Web, Android TV) via un point de redirection authentifié.
2. `IInternalSearchProvider` crée-t-il réellement des éléments à la recherche ?
3. Enregistrement du filtre bloquant transcodage/remux + réécriture de `PlaybackInfo` en erreur.
4. Identité des éléments dans des dossiers par utilisateur ; visibilité en base partagée de tout élément propre à un utilisateur.

Environnement : colima + `lscr.io/linuxserver/jellyfin:12.4ubu2604-ls60` (arm64 en local, amd64 en CI).
Contenus : gratuits et anonymes uniquement.

## 7. Décisions humaines requises

1. Accepter de construire la lecture sur la pièce jointe RSS publique d'Odysee en attendant une confirmation d'Odysee.
2. Contacter Odysee (`client_id` OIDC pour le Device Flow, confirmation de la voie RSS).
3. Fournir plus tard un compte Odysee de test dédié (lien magique, données utilisateur).
