#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
known=$(mktemp)
trap 'rm -f "$known"' EXIT
docker compose exec -T sftp cat /keys/ssh_host_ed25519_key.pub | sed 's/^/[127.0.0.1]:2222 /' > "$known"
echo 'At the sftp> prompt, paste the following commands. Use the generated exchange password.'
printf '%s\n' 'put samples/edi/PurchaseOrder-retail.edi /upload/inbound/PurchaseOrder-retail.edi.part' \
  'rename /upload/inbound/PurchaseOrder-retail.edi.part /upload/inbound/PurchaseOrder-retail.edi' 'ls /upload/outbound'
sftp -P 2222 -o "UserKnownHostsFile=$known" -o StrictHostKeyChecking=yes exchange@127.0.0.1
