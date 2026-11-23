# ADR-005 — Cache, miniatures et protection SSRF (correctif E1)

Amendé le 2026-11-20 (revue sécurité)

Amendé le 2026-11-22 (résultats L0)

- Statut : **proposé** (phase 2, 2026-11-20), amendé par la revue sécurité de phase 2 (RS-M3, RS-M8, RS-F1, RS-F2,
  RS-F3 ; préfixe `RS-` pour la distinguer de l'audit de phase 0), puis par le résultat L0.5 du lot L0
  (`docs/phase3/l0-results.md`)
- Auteur : architecte Jellyfin
- Références : audit phase 0 **E1** (bloquant hors environnement de test), F11 ; MASTERPROMPT §9, §11 ;
  `api-inventory.md` §1 n° 24.

Conventions : `Fichier.cs Lx` = jellyfin v12.4 (`83d0d0e`).

## Contexte

### Comment Jellyfin traite une miniature distante (lu dans le code)

1. **Au listage.** `ChannelItemInfo.ImageUrl` devient le chemin de l'image principale (`ChannelManager.cs`
   L1133-1137, `SetImagePath`).
   - L'élément est ensuite créé ou mis à jour. La mise à jour passe par `RunMetadataSavers`, puis
     `UpdateImagesAsync` (`LibraryManager.cs` L2795-2803, L2556-2600).
   - Toute image non locale est considérée comme « à rafraîchir » (`ImageNeedsRefresh`, L2532-2553) et **copiée**
     par `ConvertImageToLocal` (L2584, L3751-3800).
2. **À l'affichage.** `ImageController` appelle aussi `ConvertImageToLocal` pour toute image non locale
   (`ImageController.cs` L1894-1897).
3. **`ConvertImageToLocal`** découpe le chemin sur `|` (`LibraryManager.cs` L3753) et télécharge chaque URL avec
   `ProviderManager.SaveImage` (`ProviderManager.cs` L190-215).
   - Le client utilisé est `NamedClient.Default`, sans aucune validation d'adresse, avec `AllowAutoRedirect` par
     défaut, donc vrai (`Jellyfin.Server/Startup.cs` L88-108).
   - **D'où E1** : un éditeur Odysee peut mettre une URL de miniature qui pointe, directement ou par redirection, vers
     le réseau local (interface DSM, routeur…). Le NAS fait alors ce GET au listage, avant même tout affichage.
4. **Copie permanente.** L'image est enregistrée dans le dossier de métadonnées interne de l'élément (`ImageSaver.cs`
   L562, `GetInternalMetadataPath`). Ce dossier n'est supprimé **qu'avec l'élément** (`LibraryManager.cs` L557-579).
   - Les vignettes redimensionnées vont dans `ImageCachePath` (`CachePath/images`, `IApplicationPaths.cs` L38).
   - `DeleteCacheFileTask` supprime les fichiers de `CachePath` vieux de plus de 30 jours (`DeleteCacheFileTask.cs`
     L83-87).
5. **Fournisseurs d'images.**
   - `IImageProvider`, dont `IDynamicImageProvider` (`MediaBrowser.Controller/Providers/IDynamicImageProvider.cs`
     L11-28), est découvert par `GetExports` (`ApplicationHost.cs` L738).
   - Le rafraîchissement mis en file à la création d'un élément de canal (`ChannelManager.cs` L1188-1191) appelle les
     fournisseurs, mais **pour un élément de canal**, un fournisseur n'est actif que si
     `!item.EnableMediaSourceDisplay` (`BaseItemManager.cs` L58-62, et L37 pour les métadonnées).
   - `EnableMediaSourceDisplay` est faux seulement si le canal implémente `IDisableMediaSourceDisplay`
     (`ChannelManager.cs` L100, `BaseItem.cs` L491-497).
   - Le fournisseur dynamique doit donc s'accompagner de `IDisableMediaSourceDisplay` sur le canal.
   - **VÉRIFIÉ (L0.5, 2026-11-22)** sur prototype : avec `IDisableMediaSourceDisplay`, le fournisseur dynamique est
     appelé pour chacun des 20 éléments neufs pendant le rafraîchissement de création ; après 25 s, 20 éléments sur 20
     ont `ImageTags.Primary` ; `EnableMediaSourceDisplay=false` dans les DTO.
6. **Chemins** : `IApplicationPaths.CachePath` (L74) et `DataPath` (L32) sont résolus à l'exécution. Ils ne doivent
   jamais être supposés (§9.2 : l'image LinuxServer place les chemins selon sa configuration). Exemple VÉRIFIÉ
   (L0.8, 2026-11-22) : `DataPath` vaut `/config/data/data` dans l'image LinuxServer, et non `/config/data`
   (ADR-004, Contexte).

### Conséquence pour l'exigence « miniatures 15 min »

Jellyfin **garde sa propre copie** de toute image affichée, tant que l'élément existe. Ce comportement ne peut pas être
désactivé par un plugin (`ImageController.cs` L1894-1897 copie toute image non locale). La durée de 15 min ne peut
donc s'appliquer qu'au **cache du plugin**. La copie de Jellyfin est **bornée par la durée de vie des éléments**
(purges de l'ADR-002). L'exigence est **partielle** et doit être documentée comme telle.

## Décision

### 1. Plus aucune URL de miniature externe n'est remise à Jellyfin

- `ChannelItemInfo.ImageUrl` reste **toujours vide**. Jellyfin ne télécharge donc jamais lui-même une URL fournie
  par un éditeur Odysee. **E1 est corrigé à la source.**
- La règle vaut pour **tous** les champs produits, pas seulement `ImageUrl` : `People[].ImageUrl` passerait aussi par
  `ConvertImageToLocal` (ADR-002 §6 bis, RS-F1).
- **Voie principale** : `OdyseeImageProvider : IDynamicImageProvider`. **Confirmée : VÉRIFIÉ (L0.5, 2026-11-22)** sur
  prototype (fournisseur appelé, image affichée, aucun fournisseur tiers, aucun ffprobe).
  - `Supports(item)` : élément du canal Odysee (`ChannelId`) dont `ProviderIds["Odysee"]` est un `claim_id` valide et
    dont l'`ExternalId` vaut le HMAC de ce claim sous la clé d'identité (ADR-002 §1 b, RS-M3).
  - `GetSupportedImages` : `Primary`.
  - `GetImage` : récupère l'URL de miniature du claim (cache mémoire des claims, sinon `claim_search claim_ids`,
    sans appel de flux), puis la télécharge **par le récupérateur sûr (§2)**, et renvoie
    `DynamicImageResponse { HasImage, Stream, Format }`.
  - Le canal implémente `IDisableMediaSourceDisplay`, pour activer les fournisseurs (fait 5). Effet de bord :
    `EnableMediaSourceDisplay=false` dans les DTO, si bien que le Web masque le bloc d'informations techniques de la
    source. C'est acceptable.
  - Effet de bord possible : les fournisseurs de *métadonnées* distants (L37) deviennent eux aussi actifs pour ces
    éléments `Video`. **Sans effet observé : VÉRIFIÉ (L0.5, 2026-11-22)**. Fournisseurs exécutés pour 20 éléments
    neufs : `TrickplayProvider`, `ProbeProvider` et le fournisseur du plugin seulement ; aucune ligne de journal de
    TMDb, OMDb, MusicBrainz ni AudioDB, alors que ces plugins sont actifs ; aucun fichier `FFmpeg.*.log` ni processus
    `ffprobe` (ADR-003 §2).
  - Jellyfin garde sa copie permanente sous `…/metadata/channels/<canal>/<élément>/poster.jpg` et la sert en
    `image/jpeg` (`GET /Items/{id}/Images/Primary` → 200, L0.5).
- **Voie de repli (abandonnée, L0.5)** : elle n'était prévue que si le rafraîchissement n'appelait pas le
  fournisseur, ce que L0.5 a infirmé. Le point d'image loopback **n'est pas implémenté**. Description conservée pour
  mémoire : `ImageUrl` pointait vers un point du plugin, `http://<adresse loopback>/Odysee/Image/{claimId}` (adresse
  calculée comme dans ADR-003 §4).
  - Jellyfin y fait son GET, et le point applique le récupérateur sûr.
  - Protections du point :
    - connexion locale et absence d'en-têtes de transfert (mêmes règles que ADR-003 §3b, sans marqueur, car
      `SaveImage` n'envoie pas d'en-têtes choisis) ;
    - claim présent en base comme élément Odysee ;
    - limite de 60 requêtes par minute ;
    - réponse 404 sans détail en cas de refus.
  - Risque résiduel faible : un appelant local peut faire récupérer la miniature d'un claim, avec le même
    récupérateur sûr.
- **Taille** : la miniature est demandée **redimensionnée** au redimensionneur d'Odysee,
  `https://thumbnails.odycdn.com/optimize/s:<L>:<H>/quality:85/plain/<url>` (`api-inventory.md` n° 24 : observé dans le
  frontend). **VÉRIFIÉ en réel (L0.5, 2026-11-22)** : `s:390:220/quality:85` → 200 `image/webp`, 6 à 54 Kio, pour des
  miniatures hébergées sur `thumbs.odycdn.com` et `thumbnails.lbry.com` ; le fournisseur du prototype ne passait que
  par lui (aucune URL d'éditeur appelée par le serveur). Réponse partielle à Q6 : l'hôte de redirection éventuel et
  le comportement sur une URL hostile (adresse privée, hôte inexistant) ne sont **pas testés** ; le récupérateur sûr
  (§2) s'applique donc aussi aux réponses du redimensionneur.
  - Effets : moins d'octets dans les copies permanentes de Jellyfin ; le NAS ne parle qu'à un hôte Odysee connu ; c'est
    Odysee qui va chercher l'URL arbitraire.
  - **Pas de repli direct par défaut (RS-F2)** : en cas d'échec du redimensionneur, pas d'image (l'élément reste sans
    miniature, nouvel essai au rafraîchissement suivant). Télécharger directement l'URL de l'éditeur révélerait
    l'adresse IP publique du foyer et l'activité de visionnage à un hôte arbitraire choisi par l'éditeur. Option
    administrateur « Autoriser le téléchargement direct des miniatures » (désactivée par défaut, avec cet
    avertissement) ; si elle est activée, le téléchargement passe **toujours** par le récupérateur sûr.

### 2. Récupérateur d'images anti-SSRF (`SafeImageFetcher`)

| Règle | Détail |
|---|---|
| Schéma | `https` uniquement |
| Port | 443 (port par défaut) uniquement |
| Forme de l'URL | Absolue, longueur ≤ 2 048 ; pas d'identifiants (`user:pass@`) ; pas de caractère `\|` ni de caractère de contrôle ; **IP littérale refusée** dans l'hôte |
| Résolution DNS puis connexion | `SocketsHttpHandler.ConnectCallback` du plugin : `Dns.GetHostAddressesAsync`, filtrage de **chaque** adresse, puis connexion de la socket **à l'adresse validée** (pas de seconde résolution, donc pas de reliaison DNS entre contrôle et connexion) |
| Adresses refusées, IPv4 | `0.0.0.0/8`, `10/8`, `100.64/10`, `127/8`, `169.254/16`, `172.16/12`, `192.0.0/24`, `192.0.2/24`, `192.88.99/24`, `192.168/16`, `198.18/15`, `198.51.100/24`, `203.0.113/24`, `224/4`, `240/4`, `255.255.255.255`, et (RS-F3) `192.31.196.0/24` (AS112), `192.52.193.0/24` (AMT), `192.175.48.0/24` (AS112, délégation directe) |
| Adresses IPv6 : **liste blanche (RS-F3)** | Seul l'espace unicast global `2000::/3` est accepté (tout le reste est refusé : `::`, `::1`, `::/96`, `fc00::/7`, `fe80::/10`, `fec0::/10`, `ff00::/8`, `64:ff9b::/96`, `64:ff9b:1::/48`…). Dans `2000::/3`, sont refusés : `2001::/32` (Teredo), `2001:2::/48` (tests de performance), `2001:10::/28` et `2001:20::/28` (ORCHID), `2001:db8::/32` et `3fff::/20` (documentation), `2002::/16` (6to4). `5f00::/16` (SRv6), hors de `2000::/3`, est refusé de fait et figure dans la table de tests |
| IP publique du foyer | Un nom résolu vers l'**IP publique du foyer** passe le contrôle « adresse publique » et peut atteindre, par épingle NAT, les services exposés par le routeur (interface DSM, redirections de ports). Documenté ; réglage administrateur facultatif « adresses supplémentaires à refuser » (IP publique ou plages du FAI) |
| IPv4 mappée | `::ffff:a.b.c.d` est ramenée en IPv4, puis contrôlée par la liste IPv4 |
| Proxy | `UseProxy = false` : un proxy d'environnement résoudrait le nom lui-même et contournerait le contrôle |
| Redirections | `AllowAutoRedirect = false`. Au plus 2 redirections suivies **manuellement**, chacune revalidée par toutes les règles ci-dessus |
| Réponse | Statut 200 ; `Content-Type` parmi `image/jpeg`, `image/png`, `image/webp`, `image/gif` ; **signature binaire vérifiée** (`FF D8 FF`, `89 50 4E 47`, `RIFF....WEBP`, `GIF8`) ; SVG refusé |
| **Dimensions (RS-M8)** | Lues dans l'en-tête, sans décoder l'image : PNG `IHDR`, JPEG premier marqueur `SOFn`, WebP `VP8 `/`VP8L`/`VP8X`, GIF descripteur d'écran logique et descripteur de chaque image. Refus si largeur ou hauteur > **4096**, si largeur × hauteur > **16 Mpx** (16 × 1024 × 1024 = 16 777 216 pixels, soit exactement 4096 × 4096), ou si les dimensions sont illisibles. **GIF borné** : chaque image du GIF respecte les mêmes limites, et au plus 100 images (parcours des blocs dans le tampon de 5 Mio). Raison : une « bombe d'image » (PNG de 30000 × 30000 compressé en quelques Ko) serait décodée par l'encodeur d'images de Jellyfin, qui n'applique pas cette borne |
| Taille et durée | `Content-Length` ≤ 5 Mio **et** lecture du flux interrompue au-delà de 5 Mio ; délai total de 10 s ; décompression automatique désactivée |
| Divers | Pas de cookies (`UseCookies = false`), pas d'authentification, User-Agent du plugin ; concurrence de 4 téléchargements |
| Journal | Refus en Debug, avec l'hôte et la raison, sans l'URL complète ; compteur `image_fetch_refused_total` |

Le prototype ne vérifiait que `https` (`ClaimMapper.IsHttpsUrl`). Il est remplacé.

### 3. Cache disque du plugin

| Aspect | Décision |
|---|---|
| Emplacement | `Path.Combine(IApplicationPaths.CachePath, "odysee")`, résolu à l'exécution. Sous-dossiers : `images/`, `codecs/` (ADR-003 §5) |
| Contenu | Miniatures (octets et métadonnées : type, date, taille) et résultats de sonde de codec. **Jamais de vidéo, jamais d'octets de flux, jamais d'URL signée, jamais de donnée d'authentification** |
| Limite | Réglage administrateur de 50 à 500 Mo, **plafond strict de 500 Mo** (refusé au-delà, côté contrôleur et côté chargement de la configuration). Défaut proposé : **200 Mo** |
| Comptabilité | Index en mémoire `clé → (taille, dernier accès, expiration)`, reconstruit au démarrage par un parcours du dossier. Total protégé par un verrou unique |
| Éviction | Avant toute écriture : suppression des entrées expirées, puis **LRU** jusqu'à `total + nouveau ≤ limite`. Un fichier de plus d'un dixième de la limite n'est pas mis en cache (servi sans être conservé) |
| Expiration | Miniatures : **15 min** par défaut (réglage administrateur de 1 à 60 min, MASTERPROMPT §10). Codecs : pas d'expiration, LRU seulement |
| Écriture atomique | Écriture dans `<final>.<guid>.tmp` du même dossier, vidage sur disque, puis `File.Move(tmp, final, overwrite: true)` (renommage atomique sur un même système de fichiers) |
| Fichiers incomplets | Tous les `*.tmp` sont supprimés au démarrage ; ceux de plus de 10 min, à chaque balayage |
| Concurrence | Verrou par clé (une seule récupération pour plusieurs demandes simultanées) ; lecteurs en `FileShare.Read \| FileShare.Delete` ; un fichier disparu, supprimé par l'éviction ou par `DeleteCacheFileTask` de Jellyfin, est traité comme un défaut de cache |
| Balayage | Toutes les 5 min (service de fond ou `IScheduledTask`, ADR-001 §3) : expiration, `*.tmp`, recalcul de la taille réelle si l'écart dépasse 1 % |
| Nettoyage manuel | Action administrateur « Vider le cache » (ADR-006) : vide `CachePath/odysee` et les caches mémoire du plugin. Ne touche pas aux copies d'images de Jellyfin (documenté) |

### 4. Cache mémoire du plugin (F11)

- Instance `MemoryCache` **propre au plugin**, avec `SizeLimit`. Le cache partagé de l'hôte n'est plus utilisé.
- Chaque entrée déclare une taille approximative en octets ; plafond de 16 Mio.

| Données | Durée |
|---|---|
| Claims hydratés (métadonnées publiques) | 5 min ; 60 s pour la garde à la lecture, ADR-003 §9 |
| Réponses lighthouse et `claim_search` par terme | 5 min |
| URL signées | `min(5 min, rss_exp − 90 s)`, **mémoire uniquement** |
| Tickets de relais (ADR-003 §3a) | 10 s, magasin borné (4 par claim, 64 au total) |
| Empreinte → terme de recherche | 1 h, ADR-002 §7 |

- Les données d'authentification (phase 5) ne passent **jamais** par ces caches : elles restent dans le magasin de
  secrets (ADR-004), lu à la demande.

### 5. Copies d'images de Jellyfin : bornées, documentées

- Elles vivent tant que l'élément existe, puis sont supprimées avec lui. Les éléments Odysee sont bornés par l'ADR-002 :
  - 2 dossiers × 20 éléments ;
  - au plus 2 000 éléments conservés ;
  - au plus 50 dossiers de recherche × 20 éléments.
- Avec des miniatures redimensionnées à 390 × 220 (6 à 54 Kio en WebP à la sortie du redimensionneur, L0.5 ; taille de
  la copie JPEG de Jellyfin non mesurée, estimation d'environ 30 Kio **NON VÉRIFIÉE**), le pire cas est d'environ
  90 Mo **hors** du budget du plugin. Ce chiffre est exposé dans les statistiques (nombre d'éléments Odysee
  en base) et dans la documentation.

## Alternatives écartées

| Alternative | Raison du rejet |
|---|---|
| Garder l'`ImageUrl` Odysee (prototype) | E1 : GET non validé du NAS vers une URL choisie par un éditeur, avec redirections suivies |
| Valider l'URL au mapping puis la remettre à Jellyfin | La résolution DNS et les redirections ont lieu plus tard, dans le client de Jellyfin (reliaison DNS, redirection vers le réseau local) |
| `ImageUrl` = chemin local du cache du plugin | Jellyfin lit alors notre fichier ; à son expiration (15 min), l'image casse (« not found », `LibraryManager.cs` L2603-2611) |
| Pas de miniatures | Dégrade fortement l'intégration native (§5.1 demande la miniature) |
| Liste blanche stricte d'hôtes d'images | Les éditeurs utilisent des hôtes variés ; le redimensionneur d'Odysee joue ce rôle, et le contrôle d'IP couvre le repli |
| Supprimer les copies de Jellyfin après 15 min | Il faudrait toucher aux images des éléments par des voies non prévues ; l'image disparaîtrait des clients |

## Conséquences

- **E1 corrigé** sans dépendre du comportement réseau de Jellyfin. La correction est vérifiable par des tests
  unitaires (politique d'IP) et en conteneur (serveur piège sur le réseau Docker).
- Des miniatures peuvent apparaître avec un léger retard au premier listage (rafraîchissement en file).
- Exigence « miniatures 15 min » : **partielle** (vraie pour le cache du plugin ; copie de Jellyfin bornée par la vie
  des éléments). Exigence « 500 Mo max » : **livrable** pour le cache du plugin.
- Le redimensionneur d'Odysee devient une dépendance de plus, non documentée, derrière `IOdyseeThumbnailUrlBuilder`
  (remplaçable).

## Vérification

| # | Contrôle | Type | Responsable |
|---|---|---|---|
| V1 | Politique d'IP : table de cas (chaque plage refusée, `::ffff:10.0.0.1`, `64:ff9b::a00:1`, IP publique acceptée) | Unitaire | expert sécurité |
| V2 | Récupérateur : redirection vers `http://`, vers `https://10.0.0.1`, vers un nom résolu en `127.0.0.1` → refus ; réponse de 6 Mio → coupée ; `text/html` → refus ; signature PNG falsifiée → refus | Unitaire (`ConnectCallback` et DNS injectables) | expert sécurité |
| V2 bis | RS-M8 : PNG 30000 × 30000 de quelques Ko, JPEG 5000 × 3000, WebP `VP8X` 8192 × 8192, GIF de 101 images ou d'une image interne trop grande, en-tête tronqué → refus ; 4096 × 4096 et 3840 × 2160 → acceptés ; 4097 × 1 → refusé | Unitaire | expert sécurité |
| V2 ter | RS-F3 : table IPv6 (chaque plage refusée de `2000::/3`, `5f00::1`, `3fff::1`, `2001:2::1`, adresse globale acceptée) et nouvelles plages IPv4 | Unitaire | expert sécurité |
| V2 quater | RS-F2 : redimensionneur en échec → pas d'image et **aucune** requête vers l'hôte d'origine (option désactivée) | Unitaire | backend |
| V3 | **E1 de bout en bout** : claim fictif dont la miniature pointe vers un serveur piège du réseau Docker → **aucune** requête reçue par le piège | Conteneur | expert sécurité, orchestrateur |
| V4 | `ImageUrl` toujours vide dans les `ChannelItemInfo` produits | Unitaire | backend |
| V5 | Fournisseur dynamique appelé pour un élément de canal avec `IDisableMediaSourceDisplay` ; image affichée ; aucun fournisseur de métadonnées tiers sollicité. VÉRIFIÉ (L0.5, 2026-11-22) sur prototype : 20/20 images, aucun fournisseur tiers, aucun ffprobe ; à rejouer sur le code du lot L6 | Conteneur (L0) | orchestrateur |
| V6 | Cache disque : écriture atomique (arrêt brutal au milieu de l'écriture → aucun fichier final corrompu), `*.tmp` nettoyés, plafond jamais dépassé sous 8 écritures parallèles, LRU correct, expiration à 15 min (`FakeTimeProvider`) | Unitaire + intégration (système de fichiers temporaire) | expert cache |
| V7 | Configuration à 600 Mo → refusée ou ramenée à 500 | Unitaire | backend |
| V8 | Aucun fichier du cache ne contient `rss_sig`, `hash77` ou un jeton (grep) | Conteneur | expert sécurité |
| V9 | Redimensionneur Odysee : réponse réelle, type, taille ; hôte de redirection ; URL hostile. **Partiel (L0.5, 2026-11-22)** : 200 `image/webp`, 6 à 54 Kio ; redirection et URL hostile non testées | Test réel ponctuel | expert Odysee |
