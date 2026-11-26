#!/usr/bin/env bash
# PROTOTYPE phase 0
# Builds the plugin (Release) and drops ONLY these into artifacts/plugin/:
#   - Jellyfin.Plugin.Odysee.dll
#   - meta.json
# artifacts/plugin/ is mounted read-only by docker/test/compose.yml on
# /config/data/plugins/Odysee_0.0.1.0: the folder is emptied but never deleted (mount point).
#
# Expected format (jellyfin v12.4, Emby.Server.Implementations/Plugins/PluginManager.cs):
#   - one sub-folder per plugin in <PluginsPath>; meta.json read by LoadManifest (L720-757);
#   - "assemblies" = allow-list of the DLLs loaded (TryGetPluginDlls, L893-940);
#   - targetAbi: lower bound only (_appVersion >= targetAbi).
#
# WARNING version: CreatePluginInstance (L633-653) rewrites meta.json (SaveManifest) when
# manifest.Version == the assembly version ("0.0.1.0"); on a READ-ONLY mount, the IOException
# is not caught by SaveManifest (only ArgumentException is, L372-385) and the plugin goes to
# Malfunctioned. So we write version "0.0.1" (not "0.0.1.0") so that no write is attempted.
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
  echo "ERROR: $DLL missing from $PUBLISH_DIR" >&2
  exit 1
fi

# Check: any other published DLL would be a dependency not provided by Jellyfin, to be reviewed.
EXTRA_DLLS="$(find "$PUBLISH_DIR" -maxdepth 1 -name '*.dll' ! -name "$DLL" -exec basename {} \; | sort || true)"
if [[ -n "$EXTRA_DLLS" ]]; then
  echo "ERROR: extra DLLs published (dependencies to validate before copying them):" >&2
  echo "$EXTRA_DLLS" >&2
  exit 1
fi

echo "==> Preparing $OUT_DIR (emptied, folder kept)"
mkdir -p "$OUT_DIR"
case "$OUT_DIR" in
  "$ROOT"/artifacts/plugin) ;;
  *) echo "ERROR: unexpected output path: $OUT_DIR" >&2; exit 1 ;;
esac
find "$OUT_DIR" -mindepth 1 -delete

cp "$PUBLISH_DIR/$DLL" "$OUT_DIR/"

TIMESTAMP="$(date -u +%Y-%m-%dT%H:%M:%SZ)"
cat > "$OUT_DIR/meta.json" <<EOF
{
  "category": "Channel",
  "changelog": "Prototype phase 0",
  "description": "Phase 0 feasibility prototype. Free content only, direct MP4 playback, no transcoding.",
  "guid": "$PLUGIN_GUID",
  "name": "$PLUGIN_NAME",
  "overview": "Browse and play free Odysee videos (prototype)",
  "owner": "garnajee",
  "targetAbi": "$TARGET_ABI",
  "timestamp": "$TIMESTAMP",
  "version": "$MANIFEST_VERSION",
  "status": "Active",
  "autoUpdate": false,
  "assemblies": [ "$DLL" ]
}
EOF

echo "==> Contents of $OUT_DIR"
ls -la "$OUT_DIR"
if command -v shasum >/dev/null 2>&1; then
  shasum -a 256 "$OUT_DIR/$DLL"
elif command -v sha256sum >/dev/null 2>&1; then
  sha256sum "$OUT_DIR/$DLL"
fi
echo "OK. Expected log line at Jellyfin startup: "Loaded plugin: $PLUGIN_NAME $MANIFEST_VERSION""
