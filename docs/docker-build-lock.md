# Docker build lock

Project rule: **only one Docker build at a time**, whatever the agent or terminal.

Every `docker build`, `docker buildx build`, `docker compose build` or `docker compose pull` command
goes through the script:

```bash
scripts/docker-build-lock.sh docker compose -f docker/test/compose.yml build
scripts/docker-build-lock.sh --status   # who holds the lock?
```

## How it works

- The lock is the `.docker-build.lock/` directory at the repository root (ignored by git).
  `mkdir` is atomic on macOS and Linux, without depending on `flock` (absent on macOS).
- The directory contains `pid`, `host`, `since` (UTC) and `command`.
- If the lock is taken, the script waits (polling every 5 s, maximum delay
  `DOCKER_BUILD_LOCK_TIMEOUT`, 3600 s by default) then fails with exit code 75.
- A lock whose PID no longer exists on the same machine is orphaned: it is removed automatically.
- The lock is released when the script exits (success, failure, Ctrl-C).
- The exit code is that of the build command.

The plugin itself is built with `dotnet build` and does not need Docker. Docker is used only
for the Jellyfin test environment.

In CI (GitHub Actions), each job has its own runner; serialization there is ensured by
`concurrency:` at the workflow level.
