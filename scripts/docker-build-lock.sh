#!/usr/bin/env bash
# Exclusive lock for ANY Docker build operation of the project.
#
# Project rule: only one Docker build at a time, whatever the agent.
# Usage :
#   scripts/docker-build-lock.sh docker build -t foo .
#   scripts/docker-build-lock.sh docker compose -f docker/test/compose.yml build
#   scripts/docker-build-lock.sh --status
#
# Mechanism: `mkdir` is atomic on macOS and Linux (no dependency on flock).
# The lock folder holds the PID, the host, the date and the command.
# A lock whose PID no longer exists on the same host is considered orphaned
# and removed. The lock is released on exit (success, failure or signal).
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
LOCK_DIR="${DOCKER_BUILD_LOCK_DIR:-$REPO_ROOT/.docker-build.lock}"
WAIT_TIMEOUT="${DOCKER_BUILD_LOCK_TIMEOUT:-3600}" # seconds
POLL_INTERVAL=5

info() { printf '[docker-build-lock] %s\n' "$*" >&2; }

lock_owner_alive() {
    local pid host
    pid="$(cat "$LOCK_DIR/pid" 2>/dev/null || true)"
    host="$(cat "$LOCK_DIR/host" 2>/dev/null || true)"
    [[ -z "$pid" ]] && return 1
    # On another host we cannot check: the lock is considered alive.
    [[ "$host" != "$(hostname)" ]] && return 0
    kill -0 "$pid" 2>/dev/null
}

show_status() {
    if [[ -d "$LOCK_DIR" ]]; then
        info "lock held:"
        for f in pid host since command; do
            printf '  %-8s %s\n' "$f" "$(cat "$LOCK_DIR/$f" 2>/dev/null || echo '?')" >&2
        done
        lock_owner_alive && info "owner active" || info "owner gone (orphaned lock)"
    else
        info "no build in progress"
    fi
}

if [[ "${1:-}" == "--status" ]]; then
    show_status
    exit 0
fi

if [[ $# -eq 0 ]]; then
    info "usage: $0 <docker build command...> | --status"
    exit 2
fi

waited=0
while ! mkdir "$LOCK_DIR" 2>/dev/null; do
    if ! lock_owner_alive; then
        info "orphaned lock detected, removing"
        rm -rf "$LOCK_DIR"
        continue
    fi
    if (( waited >= WAIT_TIMEOUT )); then
        info "wait timeout exceeded (${WAIT_TIMEOUT}s)"
        show_status
        exit 75
    fi
    (( waited == 0 )) && { info "another build is in progress, waiting..."; show_status; }
    sleep "$POLL_INTERVAL"
    waited=$((waited + POLL_INTERVAL))
done

echo "$$" >"$LOCK_DIR/pid"
hostname >"$LOCK_DIR/host"
date -u +%Y-%m-%dT%H:%M:%SZ >"$LOCK_DIR/since"
printf '%q ' "$@" >"$LOCK_DIR/command"
trap 'rm -rf "$LOCK_DIR"; info "lock released"' EXIT
trap 'exit 130' INT TERM

info "lock acquired, running: $*"
set +e
"$@"
status=$?
set -e
info "build finished with code $status"
exit "$status"
