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
| 0/1 — Audit et faisabilité | RAPPORT RENDU, décisions humaines attendues | architecte, expert API Jellyfin, expert Odysee, expert auth |
| 2 — Architecture | à faire | architecte, sécurité, auditeur |
| 3 — Socle du plugin | à faire | backend, docker, tests |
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
- [ ] Prototype (élément Odysee dans Jellyfin, lecture directe, absence de transcodage, reprise)

## Note sur les agents

Les agents de `.claude/agents/` deviennent sélectionnables nativement après un redémarrage de Claude Code
(le dossier a été créé pendant la session). En attendant, l'orchestrateur délègue à un agent générique
en lui faisant charger la définition du rôle.
