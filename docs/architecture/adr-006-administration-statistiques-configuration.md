# ADR-006 — Administration, statistiques, configuration, préférences utilisateur

Amendé le 2026-11-20 (revue sécurité)

Amendé le 2026-11-23 (résultats L7)

- Statut : **proposé** (phase 2, 2026-11-20), amendé par la revue sécurité de phase 2 (RS-H1, RS-M3, RS-M7, RS-F2,
  RS-F3, RS-F10 ; préfixe `RS-`)
- Auteur : architecte Jellyfin
- Références : MASTERPROMPT §9.4, §10 ; `jellyfin12-study.md` §7 ; audit F6.

Conventions : `Fichier.cs Lx` = jellyfin v12.4 (`83d0d0e`).

## Contexte

- **Pages de plugin** : `IHasWebPages` / `PluginPageInfo` (`MediaBrowser.Model/Plugins/PluginPageInfo.cs` L21-26 :
  `EmbeddedResourcePath`, `EnableInMainMenu`…).
  - La **liste** `GET /web/ConfigurationPages` exige `RequiresElevation` (`DashboardController.cs` L49-50).
  - La **ressource** `GET /web/ConfigurationPage?name=` n'a **aucun** `[Authorize]` (L73-78) : elle est servie sans
    authentification et ne doit donc contenir aucune donnée.
  - jellyfin-web 12.4 monte ces pages sous `ConnectionRequired level='admin'`. Aucun mécanisme n'existe pour les
    non-administrateurs, ni sur le Web ni sur Android TV (`jellyfin12-study.md` §7).
- **Politique** `RequiresElevation` : `MediaBrowser.Common/Api/Policies.cs` L16. Utilisable par `[Authorize(Policy=…)]`
  sur un contrôleur de plugin (contrôleurs ajoutés par `AddApplicationPart`, `ApplicationHost.cs` L1010-1021).
- **Configuration du plugin** (`BasePlugin<T>`) : XML sous `PluginConfigurationsPath`, renvoyé à tout administrateur
  par `GET /Plugins/{id}/Configuration` (`jellyfin12-study.md` §8).
- Le prototype n'a pas de page de configuration. Sa configuration contenait le secret HMAC (F6) et des codecs
  supposés obligatoires.

## Décision

### 1. Page d'administration (un seul `PluginPageInfo`, ressource embarquée)

- Page HTML + JS **statique**, sans aucune donnée intégrée. Toutes les données sont chargées par le JS via `ApiClient`
  (jeton administrateur de la session), auprès de l'API d'administration (§2).
- Sections :

| Section | Contenu |
|---|---|
| Général | Activation du plugin ; classification appliquée aux vidéos (A4) ; affichage des contenus payants et réservés aux membres comme indisponibles (A5) ; **alerte** si la clé d'identité est absente ou incohérente (canal désactivé, ADR-002 §1 a), avec les deux issues : restaurer le fichier, ou « Accepter une nouvelle clé » (confirmation qui annonce la perte des reprises Odysee) |
| Cache | Taille maximale (50 à 500 Mo) ; durée de cache des miniatures (1 à 60 min, 15 par défaut) ; occupation actuelle ; bouton « Vider le cache du plugin » |
| Statistiques | §3, actualisées à la demande |
| Dernières erreurs API | Les 50 dernières (§3) |
| Comptes Odysee | Phase 5 : liste des utilisateurs Jellyfin avec leur état (anonyme, connecté, expiré) et le **nom Odysee lié** (RS-F10), boutons « Connecter » (affiche le code Device Flow et l'avertissement anti-hameçonnage) et « Déconnecter » (ADR-004 §2a). Jamais de jeton ni d'e-mail affiché. État « authentification désactivée » si Data Protection est indisponible, avec la case d'acceptation explicite du stockage non chiffré (RS-M7, ADR-004 §3) |
| Avancé | Budget de débit global (claims distincts par fenêtre, durée de la fenêtre), car les valeurs réelles d'Odysee ne sont pas vérifiées (ADR-003 §8) ; plafond global de relais simultanés (défaut 4 ; 2 par utilisateur, fixe) (RS-H1) ; « Autoriser le téléchargement direct des miniatures » (désactivé, RS-F2, ADR-005 §1) ; adresses supplémentaires à refuser par le récupérateur d'images, par exemple l'IP publique du foyer (RS-F3) ; « refuser la lecture si le codec n'a pas pu être vérifié » (ADR-003 §5) ; durée de conservation des éléments vus (30 jours) |
| Aide | Rappel de la politique utilisateur recommandée, sans transcodage ni remux (ADR-003 §6), et de la consommation de bande passante du relais |

- **« Activation »** : un interrupteur interne au plugin, plus rapide qu'une désactivation du plugin par Jellyfin (qui
  exige un redémarrage). Quand il est coupé :
  - `IChannel.IsEnabledFor` renvoie faux (le canal est masqué, `ChannelManager` env. L221-238) ;
  - le fournisseur de recherche ne répond plus (`CanSearch` faux) ;
  - le point de relais refuse toute requête ;
  - les tâches de fond s'arrêtent.

### 2. API d'administration

Contrôleur `[Authorize(Policy = Policies.RequiresElevation)]`, route `Odysee/Admin` :

| Méthode | Route | Effet |
|---|---|---|
| GET | `Odysee/Admin/Stats` | Statistiques (§3) |
| GET | `Odysee/Admin/Errors` | Dernières erreurs (§3) |
| POST | `Odysee/Admin/Cache/Clear` | Vide le cache disque et les caches mémoire du plugin |
| POST | `Odysee/Admin/Search/Purge` | Supprime tous les dossiers de recherche (ADR-002 §7) |
| POST | `Odysee/Admin/IdentityKey/Reset` | Accepte une nouvelle clé d'identité après alerte (confirmation explicite dans le corps ; refusé si la clé courante est saine) ; réactive le canal (ADR-002 §1 a) |
| GET | `Odysee/Admin/Users` | Phase 5 : états de connexion et nom Odysee lié, sans jeton |
| POST | `Odysee/Admin/Users/{userId}/Connect` et `/Disconnect` | Phase 5 : Device Flow et déconnexion (ADR-004) |

- Les réglages passent par l'API native `/Plugins/{id}/Configuration`. `Plugin.UpdateConfiguration` **valide et
  borne** chaque valeur (cache ≤ 500 Mo, durée de 1 à 60 min, budget ≥ 1). Une valeur invalide est ramenée dans ses
  bornes avec un Warning.
- `PluginConfiguration` **ne contient aucun secret** : pas de clé HMAC, pas de clé de recherche, pas de jeton
  (ADR-004 §3). Un champ `ConfigVersion` permet de migrer la configuration (le prototype avait `PlayTokenSecret`, qui
  est ignoré puis effacé à la première sauvegarde).

### 3. Statistiques et erreurs (§9.4)

- Collectées par `PluginMetrics` (compteurs atomiques) et `RecentErrors` (anneau de 50 entrées), **en mémoire
  seulement**. Elles sont remises à zéro au redémarrage, ce qui est affiché sur la page.

| Mesure | Détail |
|---|---|
| Cache disque | Octets utilisés, limite, nombre d'entrées (miniatures, codecs), succès et défauts de cache, évictions, fichiers `.tmp` nettoyés |
| Cache mémoire | Entrées, taille estimée |
| Éléments Odysee en base | Par catégorie : dossiers fixes, conservation, recherche. Sert d'indicateur pour les copies d'images de Jellyfin (ADR-005 §5) |
| Appels Odysee par capacité (catalogue, recherche, flux/RSS, miniatures, plus tard authentification) | Nombre, échecs, **temps de réponse p50/p95** sur 1 h glissante, état du disjoncteur |
| Résolutions RSS | Total, en cache ou nouvelles, refus de la garde (preuve que le listage ne touche pas la voie RSS, `prototype-results.md` ligne 2) |
| Débit | Refus par budget global, par seau d'utilisateur, par (utilisateur, claim), par concurrence des relais ; réservations rendues ; 429 reçus d'Odysee. **Refus ventilés par empreinte d'utilisateur** (HMAC sous une clé tirée à chaque démarrage, en mémoire seulement, 8 caractères, ADR-003 §8 amendé le 2026-11-23, RS-H1 ; statistiques non persistées) : l'administrateur repère un compte qui épuise le budget sans que les statistiques contiennent d'Id ni de nom |
| Lecture | Relais actifs (par utilisateur et au total), refus du point loopback (avec raison : marqueur, ticket absent ou expiré, cible de redirection refusée), tickets expirés, codecs sondés ou supposés, sondes sans 206, sessions Odysee en `Transcode` détectées (ADR-003 §6, attendu : 0) |
| Sécurité | Routes de transcodage refusées, miniatures refusées par la politique SSRF ou par les dimensions (RS-M8), état de la clé d'identité |
| Recherche | Matérialisations, réponses partielles (attente bornée dépassée), dossiers purgés, refus du quota de nouveaux termes par empreinte d'utilisateur (RS-H1), nombre de dossiers par utilisateur (mesure RS-F9) |

- **Format d'une erreur** : horodatage UTC, capacité, type (`Timeout`, `Http 503`, `JsonRpc -32603`…), opération
  symbolique (`claim_search`, `lighthouse.search`, `rss.head`, `image.fetch`), message nettoyé par `LogRedactor`.
  **Jamais** : paramètres, terme de recherche, URL signée, jeton, Id ou nom d'utilisateur.

### 4. Préférences utilisateur (§10) : possibles et impossibles

| Préférence demandée | Statut | Comment / pourquoi |
|---|---|---|
| Connexion Odysee | **Partielle** | Lancée depuis la page d'administration (ADR-004 §2a), ou par l'élément partagé « Se connecter » si le prototype L5-0 la valide sur les clients (§2b). Bloquée en V1 par le `client_id` |
| Déconnexion | **Partielle** | Même mécanisme |
| Mode anonyme | **Livrable** | Mode par défaut : tout utilisateur non connecté est anonyme |
| Préférence de qualité | **Impossible / sans objet** | Une seule qualité (MP4 original). HLS non lisible en direct en 12.x (ADR-003) |
| Contrôle parental et accès au canal | **Livrable (natif)** | Réglages Jellyfin de l'administrateur : classification maximale, canaux autorisés (`EnableAllChannels`/`EnabledChannels`) |
| Page de réglages pour un non-administrateur | **Impossible** | Aucun mécanisme dans jellyfin-web 12.4 ni Android TV (`jellyfin12-study.md` §7) |

## Alternatives écartées

| Alternative | Raison du rejet |
|---|---|
| Statistiques persistées sur disque | Inutile pour l'usage visé ; une écriture de plus sur le NAS |
| Erreurs dans le journal d'activité de Jellyfin | Visible plus largement, et risque d'y faire entrer des données privées |
| Données intégrées au HTML de la page | La ressource est servie sans authentification (`DashboardController.cs` L73-78) |
| Nombreux réglages techniques (délais, tailles de page, durées de cache mémoire) | §10 : « Ne propose pas de paramètres inutiles ». Ce sont des constantes testées |

## Conséquences

- L'administrateur dispose de tout le §9.4 et de tout le §10 côté administrateur.
- Les préférences utilisateur restent limitées par l'absence d'interface non administrateur : limitation documentée.
- Les statistiques disparaissent au redémarrage : c'est assumé et affiché.

## Vérification

| # | Contrôle | Type | Responsable |
|---|---|---|---|
| V1 | `GET /Odysee/Admin/Stats` : 401 sans jeton, 403 avec un utilisateur standard, 200 avec un administrateur | Intégration + conteneur | expert sécurité |
| V2 | La ressource `web/ConfigurationPage?name=Odysee` ne contient aucune donnée | Conteneur | expert sécurité |
| V3 | Bornes de configuration (600 Mo ramenés à 500, durée 0 ramenée à 1) | Unitaire | backend |
| V4 | Aucune donnée privée dans `RecentErrors` (fixtures d'erreurs contenant des URL signées et des jetons) | Unitaire | expert sécurité |
| V5 | Interrupteur coupé : canal masqué, recherche muette, relais refusé | Conteneur | expert tests |
| V6 | Page affichée et fonctionnelle dans jellyfin-web 12.4 (navigateur sans interface) | Conteneur | orchestrateur |
| V7 | Statistiques de refus par empreinte : aucune donnée ne contient d'Id ni de nom d'utilisateur ; l'empreinte est stable pour un même utilisateur | Unitaire | expert sécurité |
| V8 | Clé d'identité manquante : alerte affichée, canal désactivé ; `IdentityKey/Reset` refusé sans confirmation et quand la clé est saine | Intégration + conteneur | expert sécurité |
