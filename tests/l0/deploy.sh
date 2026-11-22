#!/usr/bin/env bash
# L0: build the experimental plugin from this worktree and drop it into the MAIN repo's mounted artifacts/plugin/
# (emptied, never deleted: read-only bind mount). meta.json keeps version 0.0.1 (!= assembly 0.0.1.0, see
# prototype-notes §6.1). Then restart via the main repo's scripts/test-env.sh (down/up/smoke).
set -euo pipefail
WT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
MAIN="${MAIN:-/Users/jean/Documents/projets/mon-github/jellyfin-plugin-odysee}"
PUB="$WT/artifacts/publish"
OUT="$MAIN/artifacts/plugin"
rm -rf "$PUB"
dotnet publish "$WT/src/Jellyfin.Plugin.Odysee/Jellyfin.Plugin.Odysee.csproj" -c Release -o "$PUB" --nologo -p:TreatWarningsAsErrors=false -v q
extra="$(find "$PUB" -maxdepth 1 -name '*.dll' ! -name Jellyfin.Plugin.Odysee.dll | wc -l | tr -d ' ')"
[[ "$extra" == "0" ]] || { echo "extra DLLs published" >&2; exit 1; }
[[ -d "$OUT" ]] || { echo "missing $OUT" >&2; exit 1; }
find "$OUT" -mindepth 1 -delete
cp "$PUB/Jellyfin.Plugin.Odysee.dll" "$OUT/"
cat > "$OUT/meta.json" <<EOF
{
  "category": "Channel",
  "changelog": "L0 experiments (phase 3)",
  "description": "L0 throwaway prototype. Free content only, direct MP4 relay, no transcoding.",
  "guid": "06d7b1df-69e7-40e5-af4c-ee7cc61b99a2",
  "name": "Odysee",
  "overview": "L0 prototype",
  "owner": "garnajee",
  "targetAbi": "12.4.0.0",
  "timestamp": "$(date -u +%Y-%m-%dT%H:%M:%SZ)",
  "version": "0.0.1",
  "status": "Active",
  "autoUpdate": false,
  "assemblies": [ "Jellyfin.Plugin.Odysee.dll" ]
}
EOF
ls -la "$OUT"
shasum -a 256 "$OUT/Jellyfin.Plugin.Odysee.dll"
if [[ "${RESTART:-1}" == "1" ]]; then
  "$MAIN/scripts/test-env.sh" down
  "$MAIN/scripts/test-env.sh" up
  "$MAIN/scripts/test-env.sh" smoke
fi
