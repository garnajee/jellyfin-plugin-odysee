# ADR-008 — Qualité, tests, CI, versionnement, empaquetage et manifeste

Amendé le 2026-11-20 (revue sécurité)

Amendé le 2026-11-22 (résultats L0)

- Statut : **proposé** (phase 2, 2026-11-20)
- Auteur : architecte Jellyfin (structure de la solution, `Directory.Build.props`, `build.yaml`)
- Références : MASTERPROMPT §13, §15, §16, §18 ; `prototype-notes.md` §1, §4, §6.1 ; `docs/docker-build-lock.md`.

Conventions : `Fichier.cs Lx` = jellyfin v12.4 (`83d0d0e`).

## Contexte

- **Prototype** :
  - `Directory.Build.props` : `net10.0`, `Nullable`, `TreatWarningsAsErrors`, `AnalysisMode=AllEnabledByDefault`,
    StyleCop ;
  - `global.json` : SDK 10.0.100 avec `rollForward: latestFeature` ;
  - tests xUnit, sans réseau (165 tests) ;
  - `scripts/build-plugin.sh` dépose seulement le DLL et `meta.json`.
- **Chargement des plugins** :
  - `targetAbi` n'est qu'une **borne inférieure** (`PluginManager.cs` L745-755 : `_appVersion >= targetAbi`) ;
  - `meta.json` est réécrit au chargement si `manifest.Version == instance.Version.ToString()` ou si l'Id diffère
    (`PluginManager.cs` L633-653). Sur un montage en lecture seule, l'`IOException` n'est pas interceptée et le plugin
    passe en `Malfunctioned` (`prototype-notes.md` §6.1).
- **Champs du `meta.json` d'un plugin installé** (`MediaBrowser.Common/Plugins/PluginManifest.cs` L33-123) :
  `category`, `changelog`, `description`, `guid`, `name`, `overview`, `owner`, `targetAbi`, `timestamp`, `version`,
  `status`, `autoUpdate`, `imagePath`, `assemblies`.
- **Manifeste de dépôt** : tableau de `PackageInfo` (`MediaBrowser.Model/Updates/PackageInfo.cs` L29-81 : `name`,
  `description`, `overview`, `owner`, `category`, `guid`, `versions`, `imageUrl`). Chaque version est un `VersionInfo`
  (`VersionInfo.cs` L17-75 : `version`, `changelog`, `targetAbi`, `sourceUrl`, `checksum`, `timestamp`).
  - L'installation vérifie **MD5 en hexadécimal**, sans tenir compte de la casse (`InstallationManager.cs` L586-594).
  - Elle extrait ensuite le ZIP dans le dossier cible (L615).
- **Plugins officiels** : CI par les workflows réutilisables de `jellyfin/jellyfin-meta-plugins` (`build.yaml`,
  `test.yaml`, `scan-codeql.yaml` d'opensubtitles, `.work/jellyfin-plugin-opensubtitles/.github/workflows/`), avec un
  `version` entier dans `build.yaml`. Les conditions d'entrée dans le catalogue officiel n'ont pas été étudiées :
  **NON VÉRIFIÉ**, à faire en phase 10.
- **Dépôt GitHub** : `private: true`, `security_and_analysis: null`
  (`gh api repos/garnajee/jellyfin-plugin-odysee`, 2026-11-20). Sur un dépôt privé, l'analyse de code CodeQL exige
  GitHub Advanced Security / Code Security, un **service payant** : autorisation humaine nécessaire (§15).
  L'activation éventuelle n'est pas visible par l'API : **NON VÉRIFIÉ**, à confirmer par l'humain dans les réglages.
- **`Jellyfin.Api` n'est pas publié sur NuGet** (`jellyfin12-study.md` §1.2). Les contrôleurs réels de Jellyfin ne
  peuvent donc pas être hébergés dans un test.

## Décision

### 1. Structure de la solution

```
Jellyfin.Plugin.Odysee.sln
Directory.Build.props        net10.0, Nullable, TreatWarningsAsErrors, AnalysisMode=All, StyleCop,
                             Deterministic, ContinuousIntegrationBuild en CI, version issue de $(Version)
Directory.Packages.props     gestion centralisée des versions (Jellyfin.* épinglés 12.4.0)
global.json                  SDK 10.0.100, rollForward latestFeature (inchangé)
build.yaml                   métadonnées du paquet (guid, targetAbi, framework, artifacts)
src/Jellyfin.Plugin.Odysee/
tests/Jellyfin.Plugin.Odysee.Tests/              unitaires
tests/Jellyfin.Plugin.Odysee.IntegrationTests/   fixtures + hôte MVC de test
tests/fixtures/odysee/                           réponses réelles anonymisées
scripts/build-plugin.sh, scripts/package.sh, scripts/container-tests/*.sh
```

- **Restauration verrouillée** : `packages.lock.json` + `RestoreLockedMode=true` en CI, pour un build reproductible
  (§18).
- **Aucune dépendance d'exécution tierce** (ADR-001). Les dépendances de test sont libres de licence restrictive :
  xUnit, `Microsoft.AspNetCore.Mvc.Testing`, coverlet. FluentAssertions 8 est écartée à cause de sa licence
  commerciale.

### 2. Stratégie de test

| Niveau | Contenu | Outils | Où |
|---|---|---|---|
| **Unitaires** | Domaine (garde, normalisation, identité), sonde MP4, politique d'IP, cache disque (système de fichiers temporaire), limiteurs (`FakeTimeProvider`), rédaction des journaux, mapping, matrice des routes. Objectif : 95 % des lignes sur `Domain`, `Security` et `Playback/Mp4CodecProbe` ; 80 % au global | xUnit, faux `HttpMessageHandler` | CI |
| **Intégration (fixtures)** | Clients Odysee rejoués sur des **réponses réelles anonymisées** : `claim_search` gratuit, payant LBC, `c:purchase`, `c:members-only`, mature, mal formé ; lighthouse ; en-têtes 302 RSS ; `comment.List`. Un gestionnaire HTTP **espion** prouve l'absence d'appel RSS ou `get` sur les claims protégés | xUnit | CI |
| **Intégration MVC** | `WebApplicationFactory` / `TestServer` hébergeant les contrôleurs et filtres **du plugin**, plus de **faux contrôleurs** portant les noms de contrôleur et d'action de Jellyfin 12.4 (`Videos.GetVideoStream`, `DynamicHls.GetMasterHlsVideoPlaylist`…), puisque `Jellyfin.Api` n'est pas sur NuGet. Couvre : refus des routes, `static=true`, authentification exigée, point loopback (IP, `Host`, en-têtes, marqueur par claim et par heure, ticket à usage unique), réécriture de `PlaybackInfo` sur toutes les sources et sur une copie (RS-M2), 404 anonyme identique à un Id inconnu (RS-M3), API d'administration (`RequiresElevation` simulé) | `Microsoft.AspNetCore.Mvc.Testing` | CI |
| **Garde-fou de dérive** | Un fichier de données liste les noms réels de contrôleurs et d'actions de 12.4, avec leur ligne source. Un script de vérification, lancé à chaque montée de version de Jellyfin, compare cette liste au code de la nouvelle version | Script + test | À chaque montée de version |
| **Conteneur scripté** | Scénarios de bout en bout (ADR-002 à ADR-006, colonne « Vérification ») sur `lscr.io/linuxserver/jellyfin:12.4ubu2604-ls60` : chargement, navigation, conservation, recherche, refus des routes, piège SSRF, relais et sauts après 11 min, budget de débit, administration. Scripts `curl` + `jq` en Bash, avec journal de résultats | `scripts/container-tests/` | Local, **orchestrateur uniquement**, via `scripts/docker-build-lock.sh` |
| **Clients réels** | Web, Android, Android TV (ancien et nouveau lecteur) : orientation vers le relais, sauts, messages d'erreur, reprise à la bonne position des éléments conservés (leur absence de « Reprendre » est une limitation acceptée, ADR-002 §3). Web vérifié par navigateur sans interface au lot L0 (Chromium, qui décode le H.264, et Firefox) ; Android et Android TV par l'humain (liste de `docs/phase3/l0-results.md`) | Humain (`docs/decisions.md`, 2026-11-20) | Humain |
| **Mutation** | Garde financière et politique d'IP (Stryker.NET), au moins avant chaque version | Manuel | Expert tests |

- Les fixtures sont capturées par l'expert Odysee avec un script dédié (délai ≥ 1,5 s, User-Agent identifiable), puis
  **anonymisées** : suppression de tout jeton, signature `rss_sig`, `hash77`, adresse de portefeuille et identifiant
  d'utilisateur. Chaque fichier porte sa date de capture et sa source.

### 3. CI GitHub Actions

Fichier `.github/workflows/ci.yml` :

```yaml
on: { push: {}, pull_request: {} }
concurrency: { group: ci-${{ github.ref }}, cancel-in-progress: true }
permissions: { contents: read }
```

| Étape | Échec si |
|---|---|
| `actions/setup-dotnet` (version de `global.json`) | — |
| `dotnet restore --locked-mode` | Écart avec `packages.lock.json` |
| `dotnet format --verify-no-changes` | Style non conforme |
| `dotnet build -c Release -warnaserror` (analyseurs .NET + StyleCop) | Moindre avertissement |
| `dotnet test` (unitaires + intégration) avec couverture coverlet et seuils | Test en échec ou seuil non atteint |
| `dotnet list package --vulnerable --include-transitive` | Toute vulnérabilité signalée (analyse du texte de sortie) |
| Test d'architecture « un seul DLL publié » (aucune autre DLL dans `publish/`) | DLL inattendue |
| `scripts/package.sh` : ZIP + `meta.json` + MD5 + SHA-256 | — |
| `actions/upload-artifact` du ZIP | **Seulement si toutes les étapes précédentes ont réussi** |

- **CodeQL : non activé** tant que l'humain n'a pas autorisé un service payant (arbitrage A7). En remplacement :
  analyseurs .NET en mode `All`, `--vulnerable`, et alertes Dependabot. Celles-ci sont gratuites sur les dépôts privés
  d'après la documentation GitHub, **NON VÉRIFIÉ** ici : activation à confirmer par l'humain.
- **Pas de build Docker en CI** : la règle du build unique (§13) vaut pour la machine locale, gérée par le verrou. Un
  test en conteneur en CI (image tirée, aucun build) pourra être ajouté plus tard, sans appel réseau vers Odysee
  (faux Odysee). Ce n'est pas dans le premier lot.
- La CI ne publie rien : ni version, ni paquet, ni page. La publication est une autorisation humaine (§15).

### 4. Versionnement

| Élément | Règle |
|---|---|
| Étiquette Git | `vX.Y.Z`, SemVer, en **0.x** jusqu'à la première version stable validée par l'humain |
| Version Jellyfin du plugin (assembly, `build.yaml`, `meta.json`, `VersionInfo.version`) | `X.Y.Z.0` (4 parties), dérivée de l'étiquette en CI (`-p:Version=X.Y.Z.0`) |
| `targetAbi` | `12.4.0.0` (borne inférieure, version minimale vérifiée). Le baisser à `12.0.0.0` exigerait de tester sur 12.0 (`jellyfin12-study.md` §1.3) |
| Paquets Jellyfin | Épinglés à `12.4.0`, `ExcludeAssets=runtime` (inchangé) |
| Montée de version de Jellyfin | Lancement du garde-fou de dérive (§2), relecture des points cités dans les ADR, tests en conteneur |
| Note de version (`changelog`) | Tenue dans `build.yaml`, reprise dans `meta.json` et dans le manifeste |

- **Fin du contournement de version du prototype** : `meta.json` portait `0.0.1` contre `0.0.1.0` pour l'assembly,
  afin d'éviter la réécriture sur un montage en lecture seule.
  - Dans le ZIP de version, `version` vaut `X.Y.Z.0`, comme l'assembly : c'est le format attendu.
  - La documentation exige un dossier de plugins **inscriptible**, puisque Jellyfin réécrit `meta.json`
    (L633-653).
  - L'environnement de test peut garder le contournement, mais seulement là.

### 5. ZIP et manifeste de dépôt

- **ZIP** : à plat, contenant `Jellyfin.Plugin.Odysee.dll`, `meta.json` (`guid`, `name` « Odysee », `version`,
  `targetAbi`, `owner`, `category` « Channel », `overview`, `description`, `changelog`, `timestamp`, `status`
  « Active », `autoUpdate`, `assemblies: ["Jellyfin.Plugin.Odysee.dll"]`) et éventuellement une image.
  - Aucune autre DLL : les dépendances sont fournies par l'hôte (`prototype-notes.md` §4).
  - Taille attendue : moins de 1 Mo.
- **Installation manuelle** (documentation, phase 10) :
  1. décompresser dans `<PluginsPath>/Odysee_X.Y.Z.0/` (chemin réel indiqué par le tableau de bord, jamais supposé) ;
  2. redémarrer Jellyfin.
- **Manifeste de dépôt** `manifest.json` : `[ { guid, name, description, overview, owner, category, imageUrl,
  versions: [ { version, changelog, targetAbi, sourceUrl, checksum (MD5 hexadécimal du ZIP), timestamp (ISO 8601) } ] } ]`.
  Il est généré par `scripts/package.sh` à partir de `build.yaml`.
  - **Limite** : tant que le dépôt est privé, `sourceUrl` et le manifeste ne sont pas joignables par Jellyfin. Seule
    l'installation manuelle est possible. Une publication (Pages, version publique) exige une autorisation humaine.
- **Catalogue officiel Jellyfin** : exigences de soumission à étudier en phase 10 (**NON VÉRIFIÉ**). Le plugin ne
  sera jamais présenté comme « officiel » avant acceptation (§16).

## Alternatives écartées

| Alternative | Raison du rejet |
|---|---|
| Workflows réutilisables `jellyfin-meta-plugins` + `jprm` | Faits pour des dépôts de l'organisation jellyfin et une version entière ; dépendance externe à la CI. Leur format de ZIP et de manifeste est reproduit à la place. À reconsidérer pour une soumission officielle |
| Héberger les vrais contrôleurs de Jellyfin dans les tests | `Jellyfin.Api` absent de NuGet |
| Tests contre Odysee réel en CI | Non déterministes, limite de débit partagée, CGU ; réservés aux captures de fixtures et aux tests en conteneur ponctuels |
| CodeQL sur dépôt privé sans autorisation | Service payant (§15) |

## Conséquences

- Builds reproductibles ; artefact produit seulement quand tout est vert (§13).
- La validation réelle des filtres repose sur le conteneur (orchestrateur) et sur les clients (humain) : la CI couvre
  la logique, pas l'intégration dans l'hôte.
- La distribution par dépôt de plugins attend une décision de publication de l'humain.

## Vérification

| # | Contrôle | Type | Responsable |
|---|---|---|---|
| V1 | Pipeline CI vert sur une branche ; artefact absent si un test est volontairement cassé | CI | expert tests |
| V2 | ZIP installé manuellement dans un dossier inscriptible : `Active`, `meta.json` réécrit sans erreur | Conteneur | expert Docker |
| V3 | MD5 du manifeste identique à celui calculé par `InstallationManager` (test avec un dépôt local servi en HTTP dans le réseau Docker) | Conteneur | expert Docker |
| V4 | Deux builds identiques donnent le même DLL (déterministe) | CI | expert tests |
| V5 | `dotnet list package --vulnerable` intégré et bloquant | CI | expert sécurité |
