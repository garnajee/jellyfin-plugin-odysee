#!/usr/bin/env bash
# Empaquetage du plugin (ADR-008 §5) : ZIP à plat (DLL + meta.json), sommes MD5 et SHA-256, manifeste de dépôt.
#
#   scripts/package.sh            version lue dans build.yaml
#   VERSION=0.2.0 scripts/package.sh   (ou 0.2.0.0) : version imposée, par exemple depuis l'étiquette vX.Y.Z en CI
#
# Sortie : artifacts/package/ (JAMAIS artifacts/plugin/, monté par l'environnement Docker de test).
# Contrôle : le dossier publié ne doit contenir qu'une seule DLL (dépendances fournies par Jellyfin).
# Horodatage : SOURCE_DATE_EPOCH, sinon date du dernier commit : ZIP reproductible pour un commit donné.
# Le manifeste n'est pas joignable par Jellyfin tant que le dépôt est privé (ADR-008 §5) ; sourceUrl est indicatif.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
PROJECT="$ROOT/src/Jellyfin.Plugin.Odysee/Jellyfin.Plugin.Odysee.csproj"
OUT_DIR="$ROOT/artifacts/package"
PUBLISH_DIR="$OUT_DIR/publish"
STAGE_DIR="$OUT_DIR/stage"
DLL="Jellyfin.Plugin.Odysee.dll"
REPO_URL="https://github.com/garnajee/jellyfin-plugin-odysee"

command -v python3 >/dev/null || { echo "ERREUR : python3 requis" >&2; exit 1; }
command -v zip >/dev/null || { echo "ERREUR : zip requis" >&2; exit 1; }

# Lecture de build.yaml (sous-ensemble : scalaires entre guillemets, liste « artifacts », bloc « changelog: |- »).
read_meta() {
  python3 -I - "$ROOT/build.yaml" <<'PY'
import json, re, sys
meta, key, block = {}, None, None
for raw in open(sys.argv[1], encoding="utf-8"):
    line = raw.rstrip("\n")
    if block is not None:
        if line.startswith("  ") or line == "":
            meta[block].append(line[2:])
            continue
        block = None
    if not line or line.lstrip().startswith("#"):
        continue
    m = re.match(r'^([A-Za-z]+):\s*\|-\s*$', line)
    if m:
        block = m.group(1); meta[block] = []; continue
    m = re.match(r'^([A-Za-z]+):\s*"(.*)"\s*$', line)
    if m:
        meta[m.group(1)] = m.group(2); key = None; continue
    m = re.match(r'^([A-Za-z]+):\s*$', line)
    if m:
        key = m.group(1); meta[key] = []; continue
    m = re.match(r'^\s+-\s*"(.*)"\s*$', line)
    if m and key:
        meta[key].append(m.group(1)); continue
    raise SystemExit("build.yaml : ligne non reconnue : " + line)
for k, v in list(meta.items()):
    if isinstance(v, list) and k == "changelog":
        meta[k] = "\n".join(v).strip()
print(json.dumps(meta))
PY
}

META_JSON="$(read_meta)"
meta() { python3 -I -c 'import json,sys; print(json.loads(sys.argv[1])[sys.argv[2]])' "$META_JSON" "$1"; }

VERSION="${VERSION:-$(meta version)}"
VERSION="${VERSION#v}"
if [[ "$VERSION" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]; then
  VERSION="$VERSION.0"
fi
if [[ ! "$VERSION" =~ ^[0-9]+\.[0-9]+\.[0-9]+\.0$ ]]; then
  echo "ERREUR : version invalide « $VERSION » (attendu X.Y.Z ou X.Y.Z.0)" >&2
  exit 1
fi
TAG="v${VERSION%.0}"

EPOCH="${SOURCE_DATE_EPOCH:-$(git -C "$ROOT" log -1 --format=%ct 2>/dev/null || date +%s)}"
TIMESTAMP="$(python3 -I -c 'import sys,datetime; print(datetime.datetime.fromtimestamp(int(sys.argv[1]), datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"))' "$EPOCH")"
ZIP_NAME="odysee_${VERSION}.zip"

echo "==> Version $VERSION ($TAG), horodatage $TIMESTAMP"
case "$OUT_DIR" in
  "$ROOT"/artifacts/package) ;;
  *) echo "ERREUR : chemin de sortie inattendu : $OUT_DIR" >&2; exit 1 ;;
esac
rm -rf "$OUT_DIR"
mkdir -p "$PUBLISH_DIR" "$STAGE_DIR"

echo "==> dotnet publish (Release)"
dotnet publish "$PROJECT" -c Release -o "$PUBLISH_DIR" --nologo -p:Version="$VERSION"

if [[ ! -f "$PUBLISH_DIR/$DLL" ]]; then
  echo "ERREUR : $DLL absent de $PUBLISH_DIR" >&2
  exit 1
fi
EXTRA_DLLS="$(find "$PUBLISH_DIR" -maxdepth 1 -name '*.dll' ! -name "$DLL" -exec basename {} \; | sort || true)"
if [[ -n "$EXTRA_DLLS" ]]; then
  echo "ERREUR : DLL supplémentaires publiées (le ZIP ne doit contenir que $DLL) :" >&2
  echo "$EXTRA_DLLS" >&2
  exit 1
fi

cp "$PUBLISH_DIR/$DLL" "$STAGE_DIR/"
python3 -I - "$META_JSON" "$VERSION" "$TIMESTAMP" "$STAGE_DIR/meta.json" <<'PY'
import json, sys
meta, version, timestamp, path = json.loads(sys.argv[1]), sys.argv[2], sys.argv[3], sys.argv[4]
# Champs de MediaBrowser.Common/Plugins/PluginManifest.cs (v12.4, L33-123).
manifest = {
    "category": meta["category"],
    "changelog": meta["changelog"],
    "description": meta["description"],
    "guid": meta["guid"],
    "name": meta["name"],
    "overview": meta["overview"],
    "owner": meta["owner"],
    "targetAbi": meta["targetAbi"],
    "timestamp": timestamp,
    "version": version,
    "status": "Active",
    "autoUpdate": False,
    "imagePath": "",
    "assemblies": meta["artifacts"],
}
with open(path, "w", encoding="utf-8") as f:
    json.dump(manifest, f, ensure_ascii=False, indent=2)
    f.write("\n")
PY

echo "==> ZIP $ZIP_NAME"
# Dates de fichiers fixées et attributs supplémentaires exclus (-X) : ZIP reproductible pour un même contenu.
TOUCH_TIME="$(python3 -I -c 'import sys,datetime; print(datetime.datetime.fromtimestamp(int(sys.argv[1]), datetime.timezone.utc).strftime("%Y%m%d%H%M.%S"))' "$EPOCH")"
TZ=UTC touch -t "$TOUCH_TIME" "$STAGE_DIR/$DLL" "$STAGE_DIR/meta.json"
(cd "$STAGE_DIR" && TZ=UTC zip -q -X -D "$OUT_DIR/$ZIP_NAME" "$DLL" meta.json)

if command -v md5sum >/dev/null 2>&1; then
  MD5="$(md5sum "$OUT_DIR/$ZIP_NAME" | cut -d' ' -f1)"
else
  MD5="$(md5 -q "$OUT_DIR/$ZIP_NAME")"
fi
if command -v sha256sum >/dev/null 2>&1; then
  SHA256="$(sha256sum "$OUT_DIR/$ZIP_NAME" | cut -d' ' -f1)"
else
  SHA256="$(shasum -a 256 "$OUT_DIR/$ZIP_NAME" | cut -d' ' -f1)"
fi
echo "$MD5  $ZIP_NAME" > "$OUT_DIR/$ZIP_NAME.md5"
echo "$SHA256  $ZIP_NAME" > "$OUT_DIR/$ZIP_NAME.sha256"

# Manifeste de dépôt : tableau de PackageInfo / VersionInfo (MediaBrowser.Model/Updates, v12.4) ;
# checksum = MD5 hexadécimal du ZIP (InstallationManager.cs L586-594).
python3 -I - "$META_JSON" "$VERSION" "$TIMESTAMP" "$MD5" "$REPO_URL/releases/download/$TAG/$ZIP_NAME" "$OUT_DIR/manifest.json" <<'PY'
import json, sys
meta, version, timestamp, md5, source_url, path = json.loads(sys.argv[1]), *sys.argv[2:]
manifest = [{
    "guid": meta["guid"],
    "name": meta["name"],
    "description": meta["description"],
    "overview": meta["overview"],
    "owner": meta["owner"],
    "category": meta["category"],
    "imageUrl": meta.get("imageUrl", ""),
    "versions": [{
        "version": version,
        "changelog": meta["changelog"],
        "targetAbi": meta["targetAbi"],
        "sourceUrl": source_url,
        "checksum": md5,
        "timestamp": timestamp,
    }],
}]
with open(path, "w", encoding="utf-8") as f:
    json.dump(manifest, f, ensure_ascii=False, indent=2)
    f.write("\n")
PY

rm -rf "$STAGE_DIR"
SIZE="$(wc -c < "$OUT_DIR/$ZIP_NAME" | tr -d ' ')"
echo "==> Contenu de $OUT_DIR"
ls -la "$OUT_DIR"
unzip -l "$OUT_DIR/$ZIP_NAME"
echo "MD5    $MD5"
echo "SHA256 $SHA256"
if (( SIZE > 1048576 )); then
  echo "ERREUR : ZIP de $SIZE octets, plus de 1 Mio (ADR-008 §5)" >&2
  exit 1
fi
echo "OK : $ZIP_NAME ($SIZE octets)"
