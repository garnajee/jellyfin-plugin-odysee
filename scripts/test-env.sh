#!/usr/bin/env bash
# Pilotage de l'environnement Jellyfin 12.4 de test (docker/test). Jamais de production.
# Usage : scripts/test-env.sh {up|down|reset|logs|bootstrap|smoke|pull}
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
DIR="$ROOT/docker/test"
# `docker compose` (plugin) si fonctionnel, sinon binaire autonome `docker-compose` (cas de ce Mac : plugin cassé).
if docker compose version >/dev/null 2>&1; then DC=(docker compose); else DC=(docker-compose); fi
COMPOSE=("${DC[@]}" -f "$DIR/compose.yml")
BASE_URL="${JELLYFIN_URL:-http://127.0.0.1:8096}"
TOKEN_FILE="$DIR/.env.token"   # ignoré par git (motif .env.*), droits 600
AUTH_HDR='Authorization: MediaBrowser Client="odysee-test-env", Device="test-env", DeviceId="odysee-test-env", Version="1"'

[[ -f "$DIR/.env" ]] && { set -a; . "$DIR/.env"; set +a; }
: "${PUID:=$(id -u)}" "${PGID:=$(id -g)}"
export PUID PGID

log() { printf '[test-env] %s\n' "$*"; }
die() { printf '[test-env] ERREUR : %s\n' "$*" >&2; exit 1; }
api() { # api METHOD PATH [json] [token]
    local m="$1" p="$2" body="${3:-}" tok="${4:-}" h=("$AUTH_HDR")
    [[ -n "$tok" ]] && h=("Authorization: MediaBrowser Client=\"odysee-test-env\", Device=\"test-env\", DeviceId=\"odysee-test-env\", Version=\"1\", Token=\"$tok\"")
    if [[ -n "$body" ]]; then
        curl -sS -X "$m" -H "${h[0]}" -H 'Content-Type: application/json' -d "$body" -w '\n%{http_code}' "$BASE_URL$p"
    else
        curl -sS -X "$m" -H "${h[0]}" -w '\n%{http_code}' "$BASE_URL$p"
    fi
}
expect() { # expect "<sortie api>" code... ; imprime le corps
    local out="$1"; shift; local code="${out##*$'\n'}" c
    for c in "$@"; do [[ "$code" == "$c" ]] && { printf '%s' "${out%$'\n'*}"; return 0; }; done
    die "HTTP $code inattendu (corps non affiché)"
}
wait_up() {
    log "attente de $BASE_URL ..."
    for _ in $(seq 1 90); do
        curl -fsS "$BASE_URL/System/Info/Public" >/dev/null 2>&1 && return 0
        sleep 2
    done
    die "Jellyfin ne répond pas"
}

cmd_pull() { "$ROOT/scripts/docker-build-lock.sh" "${COMPOSE[@]}" pull; }
cmd_up() {
    # config/data/plugins doit exister avant le montage imbriqué du plugin (sinon il échoue après un reset).
    mkdir -p "$DIR/config/data/plugins" "$ROOT/artifacts/plugin"
    "${COMPOSE[@]}" up -d
    wait_up
}
cmd_down() { "${COMPOSE[@]}" down; }
cmd_logs() { "${COMPOSE[@]}" logs "${@:---tail=200}"; }
cmd_reset() {
    [[ "${FORCE:-}" == "1" ]] || die "reset supprime $DIR/config ; relancer avec FORCE=1"
    "${COMPOSE[@]}" down
    rm -rf "$DIR/config" 2>/dev/null || docker run --rm -v "$DIR:/w" --entrypoint rm lscr.io/linuxserver/jellyfin:12.4ubu2604-ls60 -rf /w/config
    rm -f "$TOKEN_FILE"
    log "config/ supprimé"
}
cmd_bootstrap() {
    : "${ADMIN_PASSWORD:?définir ADMIN_PASSWORD dans docker/test/.env}" "${ALICE_PASSWORD:?définir ALICE_PASSWORD dans docker/test/.env}"
    wait_up
    local wiz; wiz="$(curl -fsS "$BASE_URL/System/Info/Public" | jq -r .StartupWizardCompleted)"
    if [[ "$wiz" == "false" ]]; then
        log "assistant de démarrage : configuration"
        expect "$(api POST /Startup/Configuration '{"ServerName":"odysee-test","UICulture":"fr","MetadataCountryCode":"FR","PreferredMetadataLanguage":"fr"}')" 204 >/dev/null
        expect "$(api GET /Startup/User)" 200 >/dev/null   # force la création de l'utilisateur initial
        expect "$(api POST /Startup/User "$(jq -nc --arg p "$ADMIN_PASSWORD" '{Name:"admin",Password:$p}')")" 204 >/dev/null
        expect "$(api POST /Startup/Complete)" 204 >/dev/null
        log "assistant terminé, admin créé"
    else
        log "assistant déjà terminé"
    fi
    local auth tok
    auth="$(expect "$(api POST /Users/AuthenticateByName "$(jq -nc --arg p "$ADMIN_PASSWORD" '{Username:"admin",Pw:$p}')")" 200)"
    tok="$(jq -r .AccessToken <<<"$auth")"
    # utilisateur standard alice
    if expect "$(api GET /Users '' "$tok")" 200 | jq -e 'map(select(.Name=="alice"))|length>0' >/dev/null; then
        log "alice existe déjà"
    else
        expect "$(api POST /Users/New "$(jq -nc --arg p "$ALICE_PASSWORD" '{Name:"alice",Password:$p}')" "$tok")" 200 >/dev/null
        log "utilisateur alice créé"
    fi
    # jeton API dédié aux tests
    local key
    key="$(expect "$(api GET /Auth/Keys '' "$tok")" 200 | jq -r '.Items[]|select(.AppName=="odysee-test")|.AccessToken' | head -1)"
    if [[ -z "$key" ]]; then
        expect "$(api POST '/Auth/Keys?app=odysee-test' '' "$tok")" 204 >/dev/null
        key="$(expect "$(api GET /Auth/Keys '' "$tok")" 200 | jq -r '.Items[]|select(.AppName=="odysee-test")|.AccessToken' | head -1)"
    fi
    [[ -n "$key" ]] || die "jeton API introuvable"
    ( umask 077; printf 'JELLYFIN_API_TOKEN=%s\n' "$key" >"$TOKEN_FILE" )
    log "jeton API enregistré dans docker/test/.env.token (${key:0:4}...)"
}
cmd_smoke() {
    local info ver
    info="$(curl -fsS "$BASE_URL/System/Info/Public")" || die "serveur injoignable"
    ver="$(jq -r .Version <<<"$info")"
    log "System/Info/Public : version=$ver"
    [[ "$ver" == 12.4.* ]] || die "version attendue 12.4.x, obtenu $ver"
    [[ -f "$TOKEN_FILE" ]] || die "pas de jeton : lancer bootstrap"
    local tok; tok="$(sed -n 's/^JELLYFIN_API_TOKEN=//p' "$TOKEN_FILE")"
    log "GET /Plugins :"
    expect "$(api GET /Plugins '' "$tok")" 200 | jq -r '.[]|"  - \(.Name) \(.Version) [\(.Status)]"'
    log "journaux (chargement de plugin) :"
    local lines; lines="$("${COMPOSE[@]}" logs --no-color --no-log-prefix 2>&1 | grep -E 'Loaded plugin' || true)"
    printf '%s\n' "${lines:-  (aucune ligne)}" | sed 's/^/  /'
    if grep -qiE "Loaded plugin: Odysee" <<<"$lines"; then log "plugin Odysee : chargé"; else log "plugin Odysee : ABSENT des journaux (non bloquant)"; fi
}

case "${1:-}" in
    up) cmd_up ;; down) cmd_down ;; reset) cmd_reset ;; logs) shift; cmd_logs "$@" ;;
    bootstrap) cmd_bootstrap ;; smoke) cmd_smoke ;; pull) cmd_pull ;;
    *) echo "usage : $0 {pull|up|down|reset|logs|bootstrap|smoke}" >&2; exit 2 ;;
esac
