# Releasing

1. Make sure `main` is green in CI and `build.yaml` has the new `version` and `changelog`.
2. Tag and push (the tag name is the version, `X.Y.Z` → plugin version `X.Y.Z.0`):
   ```bash
   git tag -a v0.1.0 -m "v0.1.0" && git push origin v0.1.0
   ```
3. The **Release** workflow (`.github/workflows/release.yml`) rebuilds, runs every CI check, packages
   `odysee_X.Y.Z.0.zip` (DLL + `meta.json`), and publishes a GitHub release with the ZIP, its MD5/SHA-256 and the single-version
   `manifest.json` entry.
4. Add the version to the plugin repository manifest and commit it:
   ```bash
   gh release download v0.1.0 -p manifest.json -O /tmp/entry.json
   scripts/update-manifest.py /tmp/entry.json
   git commit -m "chore: add v0.1.0 to plugin manifest" -- manifest.json && git push
   ```

Jellyfin verifies the ZIP with the **MD5** checksum from the manifest (`InstallationManager`, Jellyfin 12.4).

> The repository URL install method (`raw.githubusercontent.com/.../manifest.json`) and the release download
> only work for Jellyfin once the GitHub repository is **public**. Making it public requires the owner's
> explicit approval.
