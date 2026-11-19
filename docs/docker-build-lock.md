# Verrou de build Docker

Règle du projet : **un seul build Docker à la fois**, quel que soit l'agent ou le terminal.

Toute commande `docker build`, `docker buildx build`, `docker compose build` ou `docker compose pull`
passe par le script :

```bash
scripts/docker-build-lock.sh docker compose -f docker/test/compose.yml build
scripts/docker-build-lock.sh --status   # qui détient le verrou ?
```

## Fonctionnement

- Le verrou est le dossier `.docker-build.lock/` à la racine du dépôt (ignoré par git).
  `mkdir` est atomique sur macOS et Linux, sans dépendre de `flock` (absent de macOS).
- Le dossier contient `pid`, `host`, `since` (UTC) et `command`.
- Si le verrou est pris, le script attend (sondage toutes les 5 s, délai maximal
  `DOCKER_BUILD_LOCK_TIMEOUT`, 3600 s par défaut) puis échoue avec le code 75.
- Un verrou dont le PID n'existe plus sur la même machine est orphelin : il est supprimé automatiquement.
- Le verrou est libéré à la sortie du script (succès, échec, Ctrl-C).
- Le code de sortie est celui de la commande de build.

Le plugin lui-même se compile avec `dotnet build` et n'a pas besoin de Docker. Docker sert uniquement
à l'environnement Jellyfin de test.

En CI (GitHub Actions), chaque job a son propre runner ; la sérialisation y est assurée par
`concurrency:` au niveau du workflow.
