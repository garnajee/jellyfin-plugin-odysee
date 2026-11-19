# Environnement Jellyfin 12.4 de test

Local uniquement (colima sur Mac arm64, Docker sur CI). Jamais de lien avec le NAS ou la production.
Image épinglée : `lscr.io/linuxserver/jellyfin:12.4ubu2604-ls60` (Jellyfin 12.4.0).

## Usage

```bash
colima start --cpu 4 --memory 6          # runtime local
cp docker/test/.env.example docker/test/.env   # puis choisir les mots de passe de test
scripts/test-env.sh pull                 # via scripts/docker-build-lock.sh
scripts/test-env.sh up                   # http://127.0.0.1:8096 (loopback uniquement)
scripts/test-env.sh bootstrap            # assistant, admin, alice, jeton API
scripts/test-env.sh smoke                # version, /Plugins, journaux
scripts/test-env.sh logs | down
FORCE=1 scripts/test-env.sh reset        # supprime docker/test/config/
```

`bootstrap` écrit le jeton API de test dans `docker/test/.env.token` (ignoré par git, droits 600).
Seuls ses 4 premiers caractères sont affichés. Les scripts utilisent `docker compose`, ou à défaut
`docker-compose` (le plugin CLI est cassé sur ce Mac).

## Chemins vérifiés (image 12.4ubu2604-ls60, arm64)

Source : `/etc/s6-overlay/s6-rc.d/svc-jellyfin/run` de l'image et journaux réels du démarrage.

| Élément | Chemin dans le conteneur |
|---|---|
| Config (`JELLYFIN_CONFIG_DIR`) | `/config` |
| Données (`JELLYFIN_DATA_DIR`, journal « Program data path ») | `/config/data` |
| Cache (`JELLYFIN_CACHE_DIR`, journal « Cache path ») | `/config/cache` |
| Journaux (`JELLYFIN_LOG_DIR`) | `/config/log` |
| Plugins (constaté : dossier existant) | `/config/data/plugins` |

Montage du plugin : `artifacts/plugin/` (dépôt) -> `/config/data/plugins/Odysee_0.0.1.0` en lecture seule.
`PluginManager` (v12.4) ne scanne que les sous-dossiers de nom `*.*` (donc avec un point) et lit la version
après le dernier `_` ; `artifacts/plugin/` doit contenir la DLL et idéalement `meta.json`. Le nom du dossier
se change via `PLUGIN_DIR` dans `.env`. Un changement de plugin demande `scripts/test-env.sh down && up`.
Ligne de journal attendue : `Loaded plugin: Odysee <version>`.

## Verrou de build

Tout `pull`/`build` Docker passe par `scripts/docker-build-lock.sh` (un seul à la fois), voir
`docs/docker-build-lock.md`. `test-env.sh pull` le fait déjà.
