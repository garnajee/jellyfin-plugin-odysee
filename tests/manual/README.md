# Tests manuels isolés

## `redirect-seek-test.js` — Chromium et URL signées expirées

Simule la voie de lecture Odysee sans aucun appel réseau externe : `/stable` renvoie une 302 vers `/signed?t=…`
qui expire au bout de 20 s (comme l'URL RSS signée d'Odysee, ~10 min en réel). Le navigateur lit
`<video src="/stable">`, attend 30 s puis saute à 280 s.

```bash
cd .work/webtest            # dossier ignoré par git
npm i playwright            # une fois
ffmpeg -f lavfi -i "testsrc2=size=320x240:rate=25:duration=300" -f lavfi -i "sine=duration=300" \
  -c:v libvpx-vp9 -b:v 1M -deadline realtime -cpu-used 8 -c:a libopus test.webm
cp ../../tests/manual/redirect-seek-test.js . && node redirect-seek-test.js "<chemin de Chromium>"
```

Résultat du 2026-11-20 (Chromium 1254) : au saut, Chromium **réutilise l'URL post-redirection** (pas de nouvel
appel à `/stable`) → 403 → `MEDIA_ERR_NETWORK`. Conséquence : la redirection directe ne convient pas au client Web
pour les vidéos de plus de ~10 min ; voir `docs/phase0/prototype-results.md` ligne 9b-web.
