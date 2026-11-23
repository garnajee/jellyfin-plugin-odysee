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

**Après un `reset`** : faire `up` et `bootstrap`, puis un **second** `scripts/test-env.sh down && scripts/test-env.sh up`.
Sans ce second redémarrage, le montage imbriqué du plugin (`/config/data/plugins/Odysee_*`) n'apparaît pas dans le
conteneur (constaté le 2026-11-20, lot L0 ; cause exacte non étudiée).
Vérifier ensuite la ligne `Loaded plugin: Odysee <version>`.

**Avant le premier essai du modèle de source dynamique** (ADR-003 §2) sur une base qui a connu le modèle statique du
prototype : faire un `reset`. Les sources statiques déjà enregistrées (`channelmediasourceinfos.json`) ne sont
réécrites que si l'élément est nouveau ou mis à jour de force (`ChannelManager.cs` L1171-1182, v12.4), et
fausseraient les essais.

`bootstrap` écrit le jeton API de test dans `docker/test/.env.token` (ignoré par git, droits 600).
Seuls ses 4 premiers caractères sont affichés. Les scripts utilisent `docker compose`, ou à défaut
`docker-compose` (le plugin CLI est cassé sur ce Mac).

## Chemins vérifiés (image 12.4ubu2604-ls60, arm64)

Source : `/etc/s6-overlay/s6-rc.d/svc-jellyfin/run` de l'image, journaux réels du démarrage et
`docs/phase3/l0-results.md` (L0.8).

| Élément | Chemin dans le conteneur |
|---|---|
| Config (`JELLYFIN_CONFIG_DIR`) | `/config` |
| Données du programme (`JELLYFIN_DATA_DIR`, journal « Program data path », `IApplicationPaths.ProgramDataPath`) | `/config/data` |
| **`IApplicationPaths.DataPath`** (données des plugins sous `DataPath/odysee/…`) | **`/config/data/data`** (constaté le 2026-11-22, lot L0.8 : trousseau Data Protection créé sous `/config/data/data/…`). Le code lit toujours `IApplicationPaths.DataPath` et ne suppose jamais ce chemin |
| Cache (`JELLYFIN_CACHE_DIR`, journal « Cache path ») | `/config/cache` |
| Journaux (`JELLYFIN_LOG_DIR`) | `/config/log` |
| Plugins (constaté : dossier existant) | `/config/data/plugins` |

Montage du plugin : `artifacts/plugin/` (dépôt) -> `/config/data/plugins/Odysee_0.0.1.0` en lecture-écriture,
comme une installation réelle : Jellyfin réécrit `meta.json` au chargement, et un montage en lecture seule fait
échouer le plugin (`docker/test/compose.yml`, commit `3f6764e`).
`PluginManager` (v12.4) ne scanne que les sous-dossiers de nom `*.*` (donc avec un point) et lit la version
après le dernier `_` ; `artifacts/plugin/` doit contenir la DLL et idéalement `meta.json`. Le nom du dossier
se change via `PLUGIN_DIR` dans `.env`. Un changement de plugin demande `scripts/test-env.sh down && up`.
Ligne de journal attendue : `Loaded plugin: Odysee <version>`.

## Verrou de build

Tout `pull`/`build` Docker passe par `scripts/docker-build-lock.sh` (un seul à la fois), voir
`docs/docker-build-lock.md`. `test-env.sh pull` le fait déjà.
