# Audit indépendant — phase 0 (2026-11-19)

Auditeur : agent `independent-auditor`, sur le commit `909f87b` (avant l'ajout des tests de reprise et de garde
financière, commit `300c924`). Lecture intégrale du code et des documents, contre-vérification dans les sources
Jellyfin v12.4, sonde jetable sur la garde (22 claims piégés), 165 tests unitaires relancés (tous réussis).

**Verdict : VALIDÉ AVEC RÉSERVES pour passer en phase 2 (architecture).** Aucun constat critique.

| Gravité | Id | Constat | Correctif / suite |
|---|---|---|---|
| **Élevé** | E1 | **SSRF par l'URL de miniature** fournie par n'importe quel éditeur Odysee : seul `https` est vérifié ; Jellyfin découpe le chemin d'image sur `\|` (`LibraryManager.cs` L3753, vérifié par l'orchestrateur) et suit les redirections. Un éditeur peut faire envoyer des GET par le NAS vers le réseau local (DSM, routeur…) | Point d'image du plugin `/Odysee/Image/{claimId}` : pas de redirection suivie, résolution DNS et refus des IP privées/loopback/link-local, pas de `\|`, taille/durée bornées, cache 15 min. **Bloque toute installation hors environnement de test** |
| Moyen | M1 | Jeton relais `r` permanent (HMAC du seul claim) stocké dans `Path`, accepté depuis la boucle locale : un proxy inverse sur le même hôte sans en-têtes de transfert le rend utilisable de l'extérieur | Ne plus stocker de jeton permanent (sources résolues à la lecture), exiger `Host` loopback, compléter les en-têtes refusés, limite de débit par claim |
| Moyen | M2 | `/Odysee/Play/{claimId}` accepte n'importe quel claim, sans contrôle de visibilité du canal ni limite de débit | Supprimer la route, ou exiger l'élément visible pour l'utilisateur + limite par utilisateur |
| Moyen | M3 | Jeton client `u/e/s` porteur de 8 h sans re-vérifier accès distant ni planning parental ; dangereux en phase 5 si `u` choisit l'identité Odysee | Jeton lié à la session/appareil, court, renouvelé ; **jamais d'identité Odysee choisie par un paramètre d'URL** |
| Moyen | M4 | La recherche ne filtre pas le contenu mature ; pas d'`OfficialRating` | `not_tags` dans l'hydratation, `OfficialRating` |
| Moyen | M5 | Recherche : un dossier permanent + 20 éléments par terme, sans purge ; terme stocké en base ; résultats de A trouvables par B ; miniatures enregistrées en permanence | Purge, quota, conception par utilisateur en phase 2 |
| Moyen | M6 | Documents en avance sur le code (voir corrections ci-dessous) | Corrigé dans ce commit |
| Faible | F1 | Garde : montant négatif accepté, `release_time` illisible accepté, tag avec espace de largeur nulle accepté | `amount == 0`, refus si date illisible, normalisation des tags |
| Faible | F2 | URL signée en cache (≤ 5 min) servie sans réévaluer la garde | Atténué (la route RSS renvoie 404 pour les claims protégés) |
| Faible | F3 | Nom de claim `..` modifie le chemin RSS | Refuser `.` et `..` |
| Faible | F4–F5 | Hash CDN non masqué ; jetons dans le message Debug « Slow HTTP » de Jellyfin et dans les journaux du proxy | Masquage, jetons courts |
| Faible | F6 | Secret HMAC : repli silencieux sur clé éphémère, pas de longueur minimale ; les secrets Odysee par utilisateur ne devront **pas** aller dans la configuration du plugin | Stockage dédié sous `DataPath` |
| Faible | F7–F11 | Jeton émis même en erreur ; routes sous-titres/pièces jointes non bloquées ; refus de l'UA `Lavf*` peut gêner des clients mpv/ffmpeg ; adresse de relais `127.0.0.1` en dur ; claim mal formé fait échouer toute la page ; `IMemoryCache` non borné ; 401 journalisés en Information | Phase 2 |

**Points vérifiés sans contournement** : garde appelée avant toute URL RSS (construite à un seul endroit) ;
comparaison des routes insensible à la casse ; pas de contournement par `MediaSourceId` ; `/Items/{id}/Download`
bloqué nativement (`Video.CanDownload` → `IsFileProtocol`) ; liste blanche de redirection stricte ;
`FixedTimeEquals` ; aucun secret suivi par git ; 0 jeton dans les journaux de test.

**Tests non couverts** : actions `Stream`/`Play` de bout en bout, filtres MVC en intégration, en-têtes
`X-Forwarded-Host/Proto`, fixtures JSON réelles de claims protégés, filtre mature, SSRF des miniatures, routes
de sous-titres, limitation de débit.

## Corrections de documents faites à la suite de l'audit (M6)

- Contenus payants / membres : le prototype les **exclut du catalogue** (ils ne sont pas affichés) ; l'exigence
  §5.2/§7.4 d'une erreur explicite pour un contenu inaccessible **reste à satisfaire** (les documents disaient
  « affichés comme indisponibles »).
- `/Items/{id}/Download` : bloqué nativement, pas « non couvert ».
- Reprise de lecture : testée après l'audit (commit `300c924`, lignes 9b–9d de `prototype-results.md`).
- « 0 ligne `rss/media` dans les journaux » : déjà requalifié comme non probant (commit `300c924`).
