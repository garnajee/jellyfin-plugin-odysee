# Plan de travail — jellyfin-plugin-odysee

Document tenu à jour par l'orchestrateur. Cahier des charges : [`MASTERPROMPT.md`](../MASTERPROMPT.md).

## Faits établis (2026-11-19)

| Sujet | Valeur | Source |
|---|---|---|
| Dernière version Jellyfin stable | v12.4 (2026-10-26) | `gh api repos/jellyfin/jellyfin/releases` |
| Branche de maintenance | `release-12.z` | `gh api repos/jellyfin/jellyfin/branches` |
| Image LinuxServer de test | `lscr.io/linuxserver/jellyfin:12.4ubu2604-ls60` (amd64 + arm64) | Docker Hub `linuxserver/jellyfin` tags |
| SDK local | .NET 10.0.400 (macOS arm64) | `dotnet --list-sdks` |
| Docker local | colima installé, arrêté | `colima status` |
| Dépôt GitHub | `garnajee/jellyfin-plugin-odysee`, PRIVÉ | `gh repo view` |
| Licence | MIT (compatible GPL) | `LICENSE` |

## Phases

| Phase | Statut | Responsables |
|---|---|---|
| 0/1 — Audit et faisabilité | TERMINÉE — audit : validé avec réserves (tests clients réels restants) | architecte, expert API Jellyfin, expert Odysee, expert auth |
| 2 — Architecture | TERMINÉE — ADR amendés (revue sécurité + résultats L0), `docs/architecture/` | architecte, sécurité, auditeur |
| 3 — Socle du plugin | TERMINÉE — L0 (risques), L1 (socle, CI), L2 (garde financière) ; 476 tests | backend, docker, tests |
| 4 — Catalogue et recherche | à faire | bibliothèque, backend |
| 5 — Authentification | à faire | auth, sécurité |
| 6 — Lecture | à faire | lecture vidéo |
| 7 — Interactions | à faire | bibliothèque, auth |
| 8 — Cache et optimisation | à faire | cache, performance |
| 9 — Tests complets | à faire | tests, docker, auditeur |
| 10 — Distribution | à faire | documentation |

## Phase 0 — tâches

- [x] Inspection du dépôt et de l'environnement
- [x] `.gitignore` .NET + spécifique projet
- [x] Agents spécialisés dans `.claude/agents/` (14)
- [x] Verrou de build Docker `scripts/docker-build-lock.sh`
- [x] Étude Jellyfin 12 → `docs/phase0/jellyfin12-study.md`
- [x] Étude Odysee → `docs/odysee/api-inventory.md`, `docs/phase0/odysee-study.md`
- [x] Rapport de faisabilité consolidé → `docs/phase0/feasibility-report.md`
- [x] Décisions humaines bloquantes → `docs/decisions.md`
- [x] Prototype → `docs/phase0/prototype-results.md` (tests clients réels restants)

## Réserves de l'audit phase 0 (à intégrer en phase 2)

- [ ] **E1 SSRF des miniatures** — bloque toute installation hors environnement de test
- [ ] M1 supprimer le jeton relais permanent stocké dans `Path`
- [ ] M2 supprimer ou restreindre `/Odysee/Play`
- [ ] M3 jeton client lié à la session, court ; jamais d'identité Odysee via un paramètre d'URL
- [ ] M4 filtre contenu mature + `OfficialRating`
- [ ] M5 purge / quota des éléments créés par la recherche, conception par utilisateur
- [ ] Disparition des éléments sortis d'un dossier (dossier persistant « En cours »)
- [ ] Stratégie de codec (supposer H.264/AAC ou lire l'en-tête MP4 à la première lecture)
- [ ] Erreur explicite pour contenus payants / membres (§5.2, §7.4)

## Avant de figer l'architecture de lecture

- [x] Test client Web : la 302 casse les sauts tardifs → relais serveur (Chromium + Firefox, L0.2)
- [ ] Tests clients Android et Android TV par l'humain (checklist H1–H10 dans `docs/phase3/l0-results.md`)
- [ ] Vérification sur le NAS : en-têtes ajoutés par le proxy inverse DSM (garde loopback)

## Note sur les agents

Les 14 agents de `.claude/agents/` sont sélectionnables nativement (`subagent_type`).
