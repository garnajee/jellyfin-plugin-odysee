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
