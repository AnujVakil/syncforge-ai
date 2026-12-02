#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
docker compose version >/dev/null
docker info --format '{{.ServerVersion}}' >/dev/null || { echo 'Start Docker Desktop or the Docker daemon before starting SyncForge.' >&2; exit 1; }
test -f .env || { echo 'Run scripts/setup.sh first.' >&2; exit 1; }
if grep -q 'Server=sql,1433;' .env; then
  docker compose --profile local-sql up -d --wait sql
fi
docker compose up -d --build azurite sftp
fingerprint=''
for ((attempt=0; attempt<15; attempt++)); do
  fingerprint=$(docker compose exec -T sftp ssh-keygen -lf /keys/ssh_host_ed25519_key.pub 2>/dev/null | awk '{print $2}') || true
  if [[ "$fingerprint" == SHA256:* ]]; then break; fi
  sleep 1
done
if [[ "$fingerprint" != SHA256:* ]]; then
  echo 'The SFTP service did not generate its SSH host key. Check docker compose logs sftp.' >&2
  exit 1
fi
SYNCFORGE_SFTP_FINGERPRINT="$fingerprint" docker compose build api worker web
docker compose run --rm api --seed
SYNCFORGE_SFTP_FINGERPRINT="$fingerprint" docker compose up -d --no-build --force-recreate --no-deps api worker web

binding="$(docker compose port web 8080)"
port="${binding##*:}"
if ! curl -fsS --retry 12 --retry-delay 2 --retry-all-errors --max-time 5 "http://localhost:$port/api/health"; then
  echo 'The portal could not reach a healthy API. Inspect docker compose logs api web worker.' >&2
  exit 1
fi
printf '\nSyncForge is ready at http://localhost:%s\n' "$port"
