#!/usr/bin/env bash
# PROTOTYPE phase 0
# Compile le plugin (Release) et dépose dans artifacts/plugin/ UNIQUEMENT :
#   - Jellyfin.Plugin.Odysee.dll
#   - meta.json
# artifacts/plugin/ est monté en lecture seule par docker/test/compose.yml sur
# /config/data/plugins/Odysee_0.0.1.0 : le dossier est vidé mais jamais supprimé (point de montage).
#
# Format attendu (jellyfin v12.4, Emby.Server.Implementations/Plugins/PluginManager.cs) :
#   - un sous-dossier par plugin dans <PluginsPath> ; meta.json lu par LoadManifest (L720-757) ;
#   - "assemblies" = liste blanche des DLL chargées (TryGetPluginDlls, L893-940) ;
#   - targetAbi : borne inférieure seulement (_appVersion >= targetAbi).
#
# ATTENTION version : CreatePluginInstance (L633-653) réécrit meta.json (SaveManifest) quand
# manifest.Version == version de l'assembly ("0.0.1.0") ; sur un montage en LECTURE SEULE, l'IOException
# n'est pas interceptée par SaveManifest (seul ArgumentException l'est, L372-385) et le plugin passe en
# Malfunctioned. On écrit donc version "0.0.1" (≠ "0.0.1.0") pour qu'aucune écriture ne soit tentée.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
PROJECT="$ROOT/src/Jellyfin.Plugin.Odysee/Jellyfin.Plugin.Odysee.csproj"
PUBLISH_DIR="$ROOT/artifacts/publish"
OUT_DIR="$ROOT/artifacts/plugin"
DLL="Jellyfin.Plugin.Odysee.dll"

PLUGIN_GUID="06d7b1df-69e7-40e5-af4c-ee7cc61b99a2"
PLUGIN_NAME="Odysee"
MANIFEST_VERSION="0.0.1"
TARGET_ABI="12.4.0.0"

echo "==> dotnet publish (Release)"
rm -rf "$PUBLISH_DIR"
dotnet publish "$PROJECT" -c Release -o "$PUBLISH_DIR" --nologo

if [[ ! -f "$PUBLISH_DIR/$DLL" ]]; then
  echo "ERREUR : $DLL absent de $PUBLISH_DIR" >&2
  exit 1
fi

# Contrôle : toute autre DLL publiée serait une dépendance non fournie par Jellyfin à examiner.
EXTRA_DLLS="$(find "$PUBLISH_DIR" -maxdepth 1 -name '*.dll' ! -name "$DLL" -exec basename {} \; | sort || true)"
if [[ -n "$EXTRA_DLLS" ]]; then
  echo "ERREUR : DLL supplémentaires publiées (dépendances à valider avant de les copier) :" >&2
  echo "$EXTRA_DLLS" >&2
  exit 1
fi

echo "==> Préparation de $OUT_DIR (vidé, dossier conservé)"
mkdir -p "$OUT_DIR"
case "$OUT_DIR" in
  "$ROOT"/artifacts/plugin) ;;
  *) echo "ERREUR : chemin de sortie inattendu : $OUT_DIR" >&2; exit 1 ;;
esac
find "$OUT_DIR" -mindepth 1 -delete

cp "$PUBLISH_DIR/$DLL" "$OUT_DIR/"

TIMESTAMP="$(date -u +%Y-%m-%dT%H:%M:%SZ)"
cat > "$OUT_DIR/meta.json" <<EOF
{
  "category": "Channel",
  "changelog": "Prototype phase 0",
  "description": "Prototype de faisabilité phase 0. Contenus gratuits uniquement, lecture directe MP4, aucun transcodage.",
  "guid": "$PLUGIN_GUID",
  "name": "$PLUGIN_NAME",
  "overview": "Parcourir et lire les vidéos gratuites d'Odysee (prototype)",
  "owner": "garnajee",
  "targetAbi": "$TARGET_ABI",
  "timestamp": "$TIMESTAMP",
  "version": "$MANIFEST_VERSION",
  "status": "Active",
  "autoUpdate": false,
  "assemblies": [ "$DLL" ]
}
EOF

echo "==> Contenu de $OUT_DIR"
ls -la "$OUT_DIR"
if command -v shasum >/dev/null 2>&1; then
  shasum -a 256 "$OUT_DIR/$DLL"
elif command -v sha256sum >/dev/null 2>&1; then
  sha256sum "$OUT_DIR/$DLL"
fi
echo "OK. Ligne de journal attendue au démarrage de Jellyfin : « Loaded plugin: $PLUGIN_NAME $MANIFEST_VERSION »"
