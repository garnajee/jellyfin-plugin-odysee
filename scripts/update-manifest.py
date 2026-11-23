#!/usr/bin/env python3
"""Merge a released version into the root plugin-repository manifest.json.

Usage:
    scripts/update-manifest.py <manifest-entry.json>      # file produced by scripts/package.sh / the release asset
    gh release download vX.Y.Z -p manifest-entry.json -O /tmp/entry.json && scripts/update-manifest.py /tmp/entry.json

The root manifest keeps its own name/description/overview (English); only the version entry is taken from the
release. Versions are de-duplicated and sorted newest first, as Jellyfin expects.
"""
import json
import sys
from pathlib import Path

ROOT_MANIFEST = Path(__file__).resolve().parent.parent / "manifest.json"
REQUIRED = ("version", "changelog", "targetAbi", "sourceUrl", "checksum", "timestamp")


def version_key(entry):
    return tuple(int(part) for part in entry["version"].split("."))


def main():
    if len(sys.argv) != 2:
        sys.exit(__doc__)
    release = json.loads(Path(sys.argv[1]).read_text(encoding="utf-8"))
    root = json.loads(ROOT_MANIFEST.read_text(encoding="utf-8"))
    if release[0]["guid"] != root[0]["guid"]:
        sys.exit("ERROR: plugin GUID mismatch between release entry and root manifest")

    new = release[0]["versions"][0]
    missing = [key for key in REQUIRED if not new.get(key)]
    if missing:
        sys.exit(f"ERROR: release entry is missing {', '.join(missing)}")
    if not new["sourceUrl"].startswith("https://github.com/garnajee/jellyfin-plugin-odysee/releases/download/"):
        sys.exit("ERROR: unexpected sourceUrl")

    versions = [v for v in root[0]["versions"] if v["version"] != new["version"]]
    versions.append({key: new[key] for key in REQUIRED})
    root[0]["versions"] = sorted(versions, key=version_key, reverse=True)
    ROOT_MANIFEST.write_text(json.dumps(root, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(f"manifest.json: {new['version']} added ({len(versions)} version(s))")


if __name__ == "__main__":
    main()
