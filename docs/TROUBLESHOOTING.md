# Troubleshooting

| Symptom | What to inspect |
| --- | --- |
| API health returns 503 | Verify the database DNS name, port, TLS, migration permissions, and connection from inside the API container. |
| Transactions stay Received | Inspect the Functions host, dispatch timer, SQL connectivity, and Azurite queue permissions. |
| Worker will not start on Apple Silicon | Verify x64 container support or run the worker on an x64 host reachable by SQL and Storage. SQL Server's supported local container architecture is Linux x86-64. |
| Transaction awaits mapping approval | Preview the relevant input format, approve a version for that partner/type/format, and replay. |
| SFTP transfers are absent | Verify the partner is active, the profile name matches, and the pinned server fingerprint matches the private development host key. Upload with a .part name then rename. |
| Malformed document was archived by SFTP | Archive means transport acceptance. The original is preserved and later validation failures appear in the portal. Errors found before ingestion go in the SFTP error folder. |
| OpenAI suggestions are labeled Rule-based | Check API key, supported model, request timeout, and server-side validation logs. |
| Local web posts return 403 | Use `http://localhost:5174` or configure the API allowlist for your actual origin. |

For a disposable Apple Silicon demo, Docker Desktop x64 emulation can be tried with `SYNCFORGE_ALLOW_SQL_EMULATION=1 scripts/setup.sh` and then `scripts/start.sh`. Microsoft’s SQL Server support applies to Linux x86-64 hosts. Use the remote SQL connection option for supported operation. [Microsoft SQL Server container requirements](https://learn.microsoft.com/sql/linux/install-upgrade/quickstart-install-docker)

### Infrastructure interruptions

- `/api/health` returns HTTP 503 when its bounded SQL probe cannot complete. Check the SQL container or server and the configured connection target. Under Apple Silicon use an existing supported x86-64 SQL Server when emulation is unstable.
- Authenticated `/api/health/storage` reports Blob and Queue status independently. After Azurite resumes, the dispatcher retries due outbox events.
- A stale dispatcher heartbeat with growing due-outbox count indicates the worker or a dependency needs attention. Inspect `docker compose logs worker` and correlate with the transaction ID or quarantine digest. Resume a stopped local worker with `docker compose start worker`.
- For SFTP dead letters, verify connectivity and the pinned host-key fingerprint in the partner profile, then replay the failed delivery. The worker sends the stored bytes using the stable outbound name.

A signed-in user's read polling has its own request budget. If a single user exhausts it, the API returns 429 for additional reads in that window. Sign-in and writes keep their separate IP-based limits.

The portal cancels stale fetches, reports a timed-out request after 45 seconds, and backs off periodic polling for one minute after HTTP 429. Check the transaction or audit history before resubmitting a write that timed out. After a protected request returns HTTP 401, sign in again. A transaction whose worker stopped after taking its lease can remain Processing until the ten-minute lease expires and the dispatcher reschedules it.
