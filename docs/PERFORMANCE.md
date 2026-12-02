# Local performance verification

The benchmark runs through the loopback portal, ASP.NET Core, Azure Functions, Azurite, and OpenSSH. The Mac runs arm64, SQL Server 2025 runs under AMD64 emulation, and Docker Engine 28.5.1 has approximately 7.65 GiB of VM memory. Use the seeded development stack and run one benchmark at a time. The harness prompts for the local administrator password, or reads `SYNCFORGE_AUDIT_ADMIN_PASSWORD` from the environment.

```bash
for clients in 1 5 10; do
  python3 scripts/audit-load.py --clients "$clients" --documents 20
done
```

Each run sends five JSON purchase orders, five XML shipments, five CSV shipments, and five X12 850 purchase orders. The X12 receipts also exercise SFTP acknowledgment delivery. Four byte-identical resubmissions check deduplication. The harness issues 12 transaction-list and 12 dashboard-summary reads at each concurrency level. Request acceptance is measured at the HTTP boundary. End-to-end latency includes up to two seconds of observation delay, the outbox timer, queue processing, and the SFTP poll on an approximately 20-second schedule. The backlog measurement is the largest observed due SQL outbox count. The underlying queue depth is tracked separately by the storage service and was not sampled by this harness.

The endpoint now collects delivery counts and measured duration by transaction state in the existing aggregation, and combines the two partner counts. Its normal successful summary path uses three SQL commands instead of six. The retry count remains an independent attempt query. The SQL claim now uses an atomic eligibility transition and a short transaction to persist the processing attempt. This change addresses correctness before throughput. No database index or schema migration was introduced.


## Measured results

Each row represents one run of 20 unique documents. “After” was collected while other audit activity was in progress. “Final” is the serial run after updating the container images, before the final integration and browser suites. Latencies are milliseconds. P99 is omitted for these small samples.

| Build | Clients | Accept P50 / P95 | Accept req/s | End-to-end P50 / P95 | Complete docs/s | List P50 / P95 | Dashboard P50 / P95 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Before | 1 | 28.23 / 262.47 | 15.72 | 7089.65 / 15273.6 | 1.24 | 8.39 / 24.58 | 9.58 / 23.06 |
| Before | 5 | 23.78 / 284.3 | 67.69 | 4351.11 / 18754.3 | 1.06 | 15.07 / 63.73 | 13.96 / 14.96 |
| Before | 10 | 57.23 / 235.33 | 84.78 | 8396.87 / 20603.4 | 0.97 | 17.65 / 100.28 | 23.01 / 30.44 |
| After | 1 | 25.11 / 72.56 | 20.72 | 12839.8 / 16882.9 | 1.14 | 11.64 / 26.07 | 9.67 / 49.79 |
| After | 5 | 51.55 / 327.76 | 42 | 8830.89 / 19385.6 | 1.03 | 56.77 / 96.3 | 45.83 / 70.12 |
| After | 10 | 249.58 / 431.12 | 32.11 | 5007.13 / 19801.9 | 1.01 | 52.4 / 225.71 | 32.52 / 126.7 |
| Final | 1 | 18.39 / 55.4 | 28.08 | 69810.6 / 88098.6 | 0.23 | 5.64 / 25.95 | 8.51 / 36.47 |
| Final | 5 | 19.95 / 208.01 | 72.14 | 4297.58 / 18562.1 | 1.07 | 17.75 / 85.78 | 7.98 / 11.21 |
| Final | 10 | 27 / 178.93 | 111.26 | 8356.02 / 20685.7 | 0.97 | 20.62 / 109.96 | 21.25 / 109.83 |

Each run completed 15 Processed and five Delivered transactions, with zero processing retries and no failed documents. All four duplicate resubmissions returned the original identifiers. The largest observed due outbox count was 20 in each run. A post-change Docker sample showed approximately 1.19 GiB for SQL, 527 MiB for Functions, 134 MiB for API, 104 MiB for Azurite, 9 MiB for nginx, and 4 MiB for SFTP. This was a snapshot during the verification run, independent of the latency summary.

The dashboard reduction is directly attributable to the query shape. Compare the measured HTTP responses independently. These were short runs against a small development database that continued accumulating synthetic records, with uncontrolled cache warmth and timer phase. The mixed-format completion tail remains sensitive to the SFTP poll. The results do not establish a steady-state capacity, an isolated SQL speedup, or a production throughput claim. Twenty concurrent clients were left untested.

The final one-client run exercised a cold Functions host immediately after the storage image replacement. The portal readiness endpoint responded before the dispatcher resumed. Worker logs show a gap between timer firings at 18:00:25 and 18:01:35 UTC. That run's end-to-end P95 was 88.1 seconds. The subsequent warm runs had P95s of 18.6 and 20.7 seconds at five and ten clients. Treat healthy API readiness and a current dispatcher heartbeat as separate signals when measuring a warmed stack.
