# Verification

The acceptance environment uses Docker Desktop on Apple Silicon, SQL Server 2025 Developer under AMD64 emulation, a separate Azure Functions worker, Azurite, and OpenSSH. Acceptance on a Microsoft-supported SQL host and live Azure remains pending.

## Reproduce the checks

From the repository root:

```bash
dotnet restore SyncForge.slnx
dotnet build SyncForge.slnx --no-restore -c Release
dotnet test SyncForge.slnx --no-build -c Release
dotnet run --project evaluations/SyncForge.AiEval --no-build -c Release
dotnet list SyncForge.slnx package --vulnerable --include-transitive
```

In `src/SyncForge.Web`, run `npm ci`, `npm run lint`, `npm test`, `npm run build`, and `npm audit --audit-level=high`. The production build includes TypeScript. Run `npx playwright install chromium` and `npm run test:e2e` against the seeded running stack. Supply the generated administrator and operator passwords via `SYNCFORGE_E2E_PASSWORD` and `SYNCFORGE_E2E_OPERATOR_PASSWORD`.

The real-service tests require local SQL, Storage and SFTP configuration. See the [fixture and test variables](DEMO_GUIDE.md#repeating-the-local-infrastructure-audit) and the [CI recipe](../.github/workflows/ci.yml). Use disposable fixtures and an isolated database with permission to create and remove test databases. Compile both templates with `bicep build infrastructure/azure/storage.bicep` and `bicep build infrastructure/azure/worker.bicep`.

## Service evidence

| Workflow | Evidence |
| --- | --- |
| Mixed formats | Local JSON order, XML and CSV shipment, and X12 850/856/810/997 processing. Approved XML, CSV, and JSON mappings produced outputs matching canonical preview data. |
| SFTP | Password and temporary Ed25519 authentication, an incorrect host-key rejection, 850 archive and 997 delivery, and byte-identical replay after delivery retry exhaustion. |
| Outbox and queue | Real SQL and Azurite integration tested interrupted publication and duplicate delivery. Concurrent workers produced one canonical result, and competing replay requests yielded a single acceptance. Five actual dequeue attempts routed invalid messages to private poison quarantine. |
| Recovery | SQL outage returned HTTP 503. Blob and Queue interruption surfaced in health checks. A document accepted while the worker was stopped processed after restart. A marker in the isolated SQL volume survived restart and recreation. |
| Access and safety | Direct API checks enforced partner scope. Live CSV validation rejected excessive columns without retry. Browser coverage exercised all ten main pages, session expiry, mapping approval, scoped operation, and manual replay. |
| AI | The 52-case offline evaluator and SDK contract tests exercised mapping, diagnosis, validation, and fallback. The reported 100% mapping precision and recall apply to the curated local corpus. Hosted mapping passed and the diagnosis-only retest passed after tightening the response contract. The original failed diagnosis remains in the record. See the [hosted results](AI_DESIGN.md#hosted-smoke-results). |

See [measured load tests](PERFORMANCE.md) and [security controls](SECURITY.md).

## Container findings

The local image scan recorded the following critical/high advisory counts. The counts are scanner findings and do not establish runtime exposure.

| Image | Critical / high | Remaining scope |
| --- | ---: | --- |
| API | 0 / 0 | Lower-severity package advisories |
| Azurite | 0 / 0 | Lower-severity advisories after the 3.38 upgrade and available Alpine updates |
| Web | 0 / 1 | Alpine musl CVE-2026-107891 |
| SFTP | 0 / 2 | Alpine musl CVE-2026-107891 and OpenSSH CVE-2026-123158 |
| Functions | 13 / 181 | Findings attributed to the Ubuntu Linux source package for installed headers. Docker supplies the runtime kernel. Review host exposure separately. |
| SQL Server | 0 / 0 | Lower-severity package advisories in the local AMD64 image |

The local web and SFTP images already apply Alpine updates from their release branch. Recheck the available fixed versions before switching branches or exposing these services.

## Publication candidate results

| Suite | Passed | Failed | Skipped |
| --- | ---: | ---: | ---: |
| xUnit unit | 34 | 0 | 0 |
| xUnit integration | 26 | 0 | 1 |
| Vitest and Testing Library | 11 | 0 | 0 |
| Chromium Playwright | 10 | 0 | 0 |
| Total | 81 | 0 | 1 |

The sole skip was `LiveOpenAiReturnsBothStructuredResults`. The paid test was intentionally excluded from this regression by withholding the key. The independently executed hosted SDK smoke results are recorded in [AI design](AI_DESIGN.md#hosted-smoke-results). The .NET Release build, TypeScript, frontend lint and production build, both Bicep templates, the offline evaluator, and workflow syntax validation passed locally. npm and NuGet reported no package advisories. The fresh-tree setup check generated three local login credentials, created an owner-readable environment file, and validated the Compose configuration. Live migration and integration checks used the existing local services and isolated test databases. The local counts above describe the publication candidate. See [GitHub Actions](https://github.com/AnujVakil/syncforge-ai/actions) for hosted results by commit.
