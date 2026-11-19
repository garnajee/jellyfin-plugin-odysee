#!/usr/bin/env bash
# Verrou exclusif pour TOUTE opération de build Docker du projet.
#
# Règle du projet : un seul build Docker à la fois, quel que soit l'agent.
# Usage :
#   scripts/docker-build-lock.sh docker build -t foo .
#   scripts/docker-build-lock.sh docker compose -f docker/test/compose.yml build
#   scripts/docker-build-lock.sh --status
#
# Mécanisme : `mkdir` est atomique sur macOS et Linux (pas de dépendance à flock).
# Le dossier de verrou contient le PID, l'hôte, la date et la commande.
# Un verrou dont le PID n'existe plus sur le même hôte est considéré comme orphelin
# et supprimé. Le verrou est libéré à la sortie (succès, échec ou signal).
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
LOCK_DIR="${DOCKER_BUILD_LOCK_DIR:-$REPO_ROOT/.docker-build.lock}"
WAIT_TIMEOUT="${DOCKER_BUILD_LOCK_TIMEOUT:-3600}" # secondes
POLL_INTERVAL=5

info() { printf '[docker-build-lock] %s\n' "$*" >&2; }

lock_owner_alive() {
    local pid host
    pid="$(cat "$LOCK_DIR/pid" 2>/dev/null || true)"
    host="$(cat "$LOCK_DIR/host" 2>/dev/null || true)"
    [[ -z "$pid" ]] && return 1
    # Sur un autre hôte on ne peut pas vérifier : on considère le verrou vivant.
    [[ "$host" != "$(hostname)" ]] && return 0
    kill -0 "$pid" 2>/dev/null
}

show_status() {
    if [[ -d "$LOCK_DIR" ]]; then
        info "verrou détenu :"
        for f in pid host since command; do
            printf '  %-8s %s\n' "$f" "$(cat "$LOCK_DIR/$f" 2>/dev/null || echo '?')" >&2
        done
        lock_owner_alive && info "propriétaire actif" || info "propriétaire absent (verrou orphelin)"
    else
        info "aucun build en cours"
    fi
}

if [[ "${1:-}" == "--status" ]]; then
    show_status
    exit 0
fi

if [[ $# -eq 0 ]]; then
    info "usage : $0 <commande de build docker...> | --status"
    exit 2
fi

waited=0
while ! mkdir "$LOCK_DIR" 2>/dev/null; do
    if ! lock_owner_alive; then
        info "verrou orphelin détecté, suppression"
        rm -rf "$LOCK_DIR"
        continue
    fi
    if (( waited >= WAIT_TIMEOUT )); then
        info "délai d'attente dépassé (${WAIT_TIMEOUT}s)"
        show_status
        exit 75
    fi
    (( waited == 0 )) && { info "un autre build est en cours, attente..."; show_status; }
    sleep "$POLL_INTERVAL"
    waited=$((waited + POLL_INTERVAL))
done

echo "$$" >"$LOCK_DIR/pid"
hostname >"$LOCK_DIR/host"
date -u +%Y-%m-%dT%H:%M:%SZ >"$LOCK_DIR/since"
printf '%q ' "$@" >"$LOCK_DIR/command"
trap 'rm -rf "$LOCK_DIR"; info "verrou libéré"' EXIT
trap 'exit 130' INT TERM

info "verrou obtenu, lancement : $*"
set +e
"$@"
status=$?
set -e
info "build terminé avec le code $status"
exit "$status"
