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

**Après un `reset`** : créer `docker/test/config/data/plugins` avant `up`
(`mkdir -p docker/test/config/data/plugins`). Sans ce dossier, le montage imbriqué du plugin
(`/config/data/plugins/Odysee_*`) échoue : `mkdirat .../config/data/plugins: no such file or directory`, constaté le
2026-11-23. C'est la cause du « second `down`/`up` » observé au lot L0. Lancer ensuite `up` puis `bootstrap`, et
vérifier la ligne `Loaded plugin: Odysee <version>`.

Le `reset` supprime aussi `config/logging.json`. Pour les journaux Debug du plugin, recréer ce fichier avec
`"Jellyfin.Plugin.Odysee": "Debug"` sous `Serilog.MinimumLevel.Override`, puis redémarrer le conteneur.

`bootstrap` ne crée que `admin` et `alice`. Un second utilisateur standard (`bob`) se crée par l'API
d'administration (`POST /Users/New`), avec un mot de passe aléatoire gardé hors du dépôt (fichier 0600 sous `/tmp`).

**Modèle de source dynamique** (ADR-003 §2, lot L7) : au premier démarrage, le plugin migre une base qui a connu le
modèle statique du prototype. Il remet `Path` à null et supprime `channelmediasourceinfos.json` pour chaque vidéo
Odysee, puis note `SourceModelVersion=1` dans sa configuration. Vérifié en conteneur le 2026-11-23 sur 80 éléments.
Un `reset` n'est donc plus nécessaire pour cette raison.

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

## Tester l'installation d'un ZIP publié (ADR-008 V2)

Jellyfin supprime au démarrage les anciennes versions d'un même plugin. Le montage de développement
(`PLUGIN_DIR`, par défaut `Odysee_0.0.1.0`) fausse ce tri et peut faire supprimer le dossier installé.
Pour tester un ZIP comme une vraie installation :

```bash
sed -i '' 's/^PLUGIN_DIR=.*/PLUGIN_DIR=odysee-dev/' docker/test/.env   # nom sans point : ignoré par Jellyfin
scripts/test-env.sh down
mkdir -p docker/test/config/data/plugins/Odysee_0.1.0.0
unzip -o artifacts/package/odysee_0.1.0.0.zip -d docker/test/config/data/plugins/Odysee_0.1.0.0
scripts/test-env.sh up
```

Vérifié le 2026-11-24 : `Odysee 0.1.0.0 Active`, canal listé.
