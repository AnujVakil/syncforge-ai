#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
umask 077
if [[ -e .env ]]; then
  echo 'Using existing .env. Run scripts/start.sh to start the stack.' >&2
  exit 1
fi
if [[ "$(uname -sm)" != "Linux x86_64" && -z "${SYNCFORGE_SQL:-}" && "${SYNCFORGE_ALLOW_SQL_EMULATION:-0}" != 1 ]]; then
  echo 'Set SYNCFORGE_SQL to a reachable SQL Server connection string and rerun.' >&2
  exit 1
fi
admin="Sf!$(openssl rand -hex 16)"
operator="Sf!$(openssl rand -hex 16)"
sql="Sf!$(openssl rand -hex 16)"
sftp="Sf!$(openssl rand -hex 16)"
: "${SYNCFORGE_SQL:=Server=sql,1433;Database=SyncForge;User ID=sa;Password=$sql;Encrypt=True;TrustServerCertificate=True}"
if [[ "$SYNCFORGE_SQL" == *"'"* || "$SYNCFORGE_SQL" == *$'\n'* ]]; then
  echo 'Enter the SQL connection directly in .env if it contains quotes or newlines.' >&2
  exit 1
fi
dotnet build src/SyncForge.Api/SyncForge.Api.csproj >&2
admin_hash=$(printf '%s\n' "$admin" | dotnet run --no-build --project src/SyncForge.Api -- --hash-password)
operator_hash=$(printf '%s\n' "$operator" | dotnet run --no-build --project src/SyncForge.Api -- --hash-password)
cat > .env <<ENV
SYNCFORGE_SQL_PASSWORD='$sql'
SYNCFORGE_SQL='$SYNCFORGE_SQL'
SYNCFORGE_ADMIN_HASH='$admin_hash'
SYNCFORGE_OPERATOR_HASH='$operator_hash'
SYNCFORGE_SFTP_PASSWORD='$sftp'
SYNCFORGE_SFTP_FINGERPRINT=''
ENV
printf 'Save these generated development passwords.\nadmin     %s\noperator  %s\nexchange  %s\n' "$admin" "$operator" "$sftp"
