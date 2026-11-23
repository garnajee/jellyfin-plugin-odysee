# Journal des décisions

| Date | Décision | Décideur | Contexte |
|---|---|---|---|
| 2026-11-19 | Architecture : canal `IChannel` + `IInternalSearchProvider`, repli canal seul, pas de `.strm` | Orchestrateur | [rapport de faisabilité](phase0/feasibility-report.md) §2 |
| 2026-11-19 | Remux ffmpeg interdit comme le transcodage ; relais d'octets `static=true` autorisé | Orchestrateur | §2 |
| 2026-11-19 | Lecture construite sur la pièce jointe RSS publique d'Odysee (URL signée ~10 min), derrière une abstraction remplaçable, en attendant une confirmation d'Odysee | **Humain** | §3, §7.1 |
| 2026-11-19 | L'humain contacte Odysee (`client_id` OIDC Device Flow + confirmation voie RSS) ; message préparé dans [`odysee/contact-odysee-draft.md`](odysee/contact-odysee-draft.md). En attendant : mode anonyme seul | **Humain** | §5, §7.2 |
| 2026-11-19 | Un compte Odysee de test dédié sera fourni au moment de la phase authentification (jamais commité) | **Humain** | §7.3 |
| 2026-11-19 | Contenus payants et réservés aux membres : exclus du catalogue dans le prototype (non affichés), jamais de `get` sur ces claims ; l'erreur explicite exigée par §5.2/§7.4 reste à concevoir (audit M6) | Orchestrateur (exigence non satisfaite, pas un choix de périmètre) | §5 |
| 2026-11-20 | Le serveur de test reste cloisonné (127.0.0.1 uniquement, pas d'exposition au réseau local). Les tests sur clients réels (Web, Android, Android TV) sont faits par l'humain ; l'orchestrateur se limite aux tests isolés (dont navigateur sans interface en local) | **Humain** | Tests clients |
| 2026-11-20 | Le message à Odysee n'est pas encore envoyé : connexion individuelle et confirmation de la voie RSS toujours en attente | **Humain** | §7.2 |
| 2026-11-20 | **A1** Toute lecture passe par le relais du serveur Jellyfin (bande passante du NAS) : seule voie qui tient sur le Web au-delà de ~10 min (test Chromium isolé) — cas « lecture directe sécurisée impossible » du §7.3 | Orchestrateur | ADR-003, `tests/manual/` |
| 2026-11-20 | **A3** Pas d'option « redirection directe » en V1 (sauts tardifs cassés sur le Web) | Orchestrateur | ADR-003 |
| 2026-11-20 | **A4** Classification par défaut des éléments Odysee : `PG-13` ; contenus tagués mature exclus | Orchestrateur | ADR-002, audit M4 |
| 2026-11-20 | **A5** Contenus payants / réservés aux membres **affichés comme indisponibles** avec message explicite, jamais de `get` (conforme §5.2/§7.4) | Orchestrateur | ADR-002 |
| 2026-11-20 | **A6** Aucune écriture Odysee (like, abonnement, commentaire, favori) en V1 : aucun bouton natif exploitable côté clients | Orchestrateur | ADR-007 |
| 2026-11-20 | **A7** Pas de CodeQL (payant sur dépôt privé) ; Dependabot (gratuit) activé | Orchestrateur | ADR-008 |
| 2026-11-20 | **A2** Pas de repli « lien magique » : l'humain a choisi la voie Device Flow via Odysee (2026-11-19). À reconsidérer seulement sur demande | Humain (choix du 2026-11-19) | ADR-004 |
| 2026-11-22 | Revue sécurité phase 2 intégrée (amendements `RS-*`) : Ids d'éléments par HMAC à clé persistée (oracle de présence M3), ticket de relais à usage unique, budget équitable par utilisateur, identité lue uniquement depuis la session. Valeurs par défaut validées : 6 nouveaux termes de recherche / 10 min / utilisateur (20 anonyme), 4 relais simultanés, tickets 4 par claim / 64 au total, GIF ≤ 100 images, Overview ≤ 4 000 caractères (réglables, à mesurer au lot L12) | Orchestrateur | ADR-001 à 006 |
| 2026-11-22 | L0.6 : les vidéos conservées (sorties de « Tendances ») ou trouvées par la recherche gardent leur position et la reprise, mais **n'apparaissent pas dans « Reprendre »** (dossier sans parent, `TopParentId` nul). Limite **acceptée et documentée** plutôt qu'un dossier « En cours » partagé qui exposerait à chaque utilisateur ce que regardent les autres | **Humain** | `docs/phase3/l0-results.md` |
