# ADR-007 — Interactions Odysee (likes, commentaires, abonnements, playlists, favoris)

- Statut : **proposé** (phase 2, 2026-11-20)
- Auteur : architecte Jellyfin
- Références : MASTERPROMPT §5.4, §5.5, §2 (« règle fondamentale de compatibilité ») ; `feasibility-report.md` §5 ;
  `jellyfin12-study.md` §7, §11 ; `api-inventory.md` §1, §6.

## Contexte

- **Aucun client Jellyfin prioritaire n'offre de point d'extension permettant à un plugin serveur d'ajouter un bouton,
  une action de menu ou un champ de saisie** (`jellyfin12-study.md` §7 et §11).
  - Pas de page de plugin pour les non-administrateurs.
  - Pas de WebView de plugin sur Android TV.
  - Le seul champ de saisie universel est la recherche globale.
  - L'injection de script dans l'interface web est rejetée, car elle revient à modifier le client.
- **Gestes natifs observables côté serveur**, que tous les clients prioritaires exposent :
  - **favori** (cœur) ;
  - **marquer comme vu ou non vu** ;
  - **ajouter à une playlist Jellyfin**.

  Le serveur voit les deux premiers par `IUserDataManager.UserDataSaved` (`IUserDataManager.cs` L20). Leur présence
  sur Android TV v0.20 et Android : déduite, **NON VÉRIFIÉE** par un test client dans cette phase.
- **Côté Odysee, toute interaction active est une écriture** : `reaction/react`, `comment.Create` (signé par
  `channel_sign`), `subscription/new|delete`, `preference_set`, `file/view`. Ces écritures sont **interdites** au
  plugin par l'inventaire (`api-inventory.md` §1). Le frontend lui-même écrit la préférence partagée juste après
  l'avoir lue : une écriture concurrente du plugin risque d'écraser des données de l'utilisateur.
- **La lecture** (commentaires, abonnements, favoris, playlists publiées) est possible : en anonyme pour les
  commentaires et les playlists publiées, avec un jeton pour le reste (bloqué par le `client_id`, ADR-004).

## Décision

### Matrice interaction × client prioritaire

Légende :

- **P** : possible avec un plugin serveur seul (mécanisme natif existant) ;
- **P\*** : techniquement possible, mais exige une **écriture Odysee** aujourd'hui interdite, donc un **arbitrage
  humain A6** ;
- **I** : impossible avec un plugin serveur seul ;
- **R** : reporté.

| Interaction | Mécanisme envisageable | Android | Android TV | Web | Décision V1 |
|---|---|---|---|---|---|
| **Voir le nombre de likes** | Ajout au texte de la description (`Overview`) au mapping, à partir des données de réaction (`reaction/list`, POST, O) | P (déduit) | P (déduit) | P | **R** : un appel de plus par élément, et une valeur figée pendant 3 h (cache de canal) |
| **Liker / ne plus aimer** | Faire correspondre le favori Jellyfin à `reaction/react` | P\* | P\* | P\* | **Non activé.** Sens différent (le favori Jellyfin n'est pas un like Odysee) et écriture interdite : A6 |
| **Lire les commentaires** | N premiers commentaires (`comment.List`, anonyme, O + T) ajoutés à la description | P (déduit) | P (déduit) | P | **R** (après la V1). Coût : un appel par élément ; texte figé ; volume de texte à borner |
| **Écrire un commentaire / répondre** | Aucun champ de saisie natif ; `comment.Create` exige une signature `channel_sign` (clé de la chaîne de l'utilisateur) | **I** | **I** | **I** | **Impossible**, documenté |
| **Lire les abonnements** | Liste par utilisateur (dossier caché + playlist par utilisateur, ADR-002 §4), jeton requis | P sous réserve L5-0 | P sous réserve L5-0 (affichage des playlists **NON VÉRIFIÉ**) | P sous réserve L5-0 | **R**, phase 5 et suivantes, bloqué par le `client_id` |
| **S'abonner / se désabonner** | Favori Jellyfin posé sur un dossier de chaîne, transformé en `subscription/new|delete` ou `preference_set` | P\* | P\* | P\* | **Non activé** : A6 |
| **Favoris Odysee (lecture)** | `preference_get` → `builtinCollections.favorites`, liste par utilisateur | P sous réserve L5-0 | idem | idem | **R**, phase 5 et suivantes. §5.4 : seuls les favoris Odysee, pas de système parallèle |
| **Favoris Odysee (ajout ou retrait)** | Favori Jellyfin transformé en `preference_set` | P\* | P\* | P\* | **Non activé** : A6 ; risque d'écrasement de la préférence partagée |
| **Playlists publiées (lecture)** | `claim_search claim_type=collection` / `collection_resolve` (anonyme) | P | P | P | **R**, phase 4 et suivantes, sous un dossier fixe partagé (contenu public) |
| **Playlists personnelles privées** | `unpublishedCollections` | **I** (jamais matérialisées : privées, ADR-002 §4) | **I** | **I** | Impossible sans fuite entre utilisateurs |
| **Gérer ses playlists Odysee** | « Ajouter à une playlist » de Jellyfin transformé en écriture Odysee | P\* | P\* | P\* | **Non activé** : A6 |
| **Historique Odysee** | Consultation seulement ; ne remplace jamais la progression Jellyfin (§8) | — | — | — | **R**, aucune présentation native utile identifiée |

### Règles

- **Aucune commande factice** (§5.5) : aucun élément, dossier ou titre ne prétend offrir une action qui n'aboutit pas.
- **Architecture prête pour la suite** : `IOdyseeUserDataApi` (lecture) et, si l'humain les autorise un jour, une
  interface séparée `IOdyseeUserActionsApi` (écriture). Elle serait désactivée par défaut, avec un journal d'audit des
  actions et des tests de non-écrasement de la préférence partagée.
- Aucune interaction n'est déclarée « terminée » dans la matrice des exigences (README) tant qu'elle n'est pas testée
  sur les trois clients prioritaires.

## Alternatives écartées

| Alternative | Raison du rejet |
|---|---|
| Éléments « boutons » dans le canal (« Liker cette vidéo ») | Commandes factices ou détournées ; élément partagé par tous ; contraire au §5.5 |
| Recherche « magique » (`like:<claim>`) | Effet de bord caché d'une recherche ; terme journalisé par Jellyfin |
| Modifier ou injecter du code dans les clients | Interdit (plugin serveur seul) |

## Conséquences

- V1 : **aucune interaction Odysee active**. La lecture des abonnements, des favoris et des playlists est prévue après
  l'authentification. Commentaires et likes en lecture seule sont reportés.
- Le critère §5.5 est **partiel ou impossible** selon l'interaction, comme le documente la matrice.

## Vérification

| # | Contrôle | Type | Responsable |
|---|---|---|---|
| V1 | Inventaire des gestes natifs (favori, vu, playlist) sur Android, Android TV v0.20 et Web 12.4 | Humain sur clients réels | humain |
| V2 | Test d'architecture : aucune méthode d'écriture Odysee appelable sans le drapeau `IOdyseeUserActionsApi` (absent en V1) | Unitaire | expert tests |
