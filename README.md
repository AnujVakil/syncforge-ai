# SyncForge AI

**AI-Assisted B2B & EDI Integration Platform**

[Explore the interactive browser demo](https://anujvakil.github.io/syncforge-ai/)

The GitHub Pages demo processes synthetic documents in your browser and needs no login or installation. The full enterprise application runs with the local stack below and includes SQL Server, Azure Functions, SFTP, and hosted OpenAI integration. See the [browser demo guide](docs/BROWSER_DEMO.md).

## Overview

SyncForge AI centralizes electronic document exchange between businesses, suppliers, carriers, and logistics partners. It validates incoming documents, converts partner-specific formats into canonical records, and gives operators a transaction history for troubleshooting and delivery recovery. Included demonstrations use synthetic trading partner data.

## Key features

- Partner onboarding, scoped operator access, and administrator-controlled mapping approval and rollback.
- REST and SFTP intake for JSON, XML, CSV, and a documented ANSI X12 004010 subset covering 850, 856, 810, and 997.
- Canonical document conversion, SQL Server persistence, private payload storage, and asynchronous Azure Functions processing.
- A transactional outbox, duplicate detection, bounded retries, poison quarantine, dead letters, and eligible transaction replay.
- Reviewed mapping suggestions, evidence-based diagnosis, and an operations portal for transaction and service monitoring.

## Getting started

Clone the repository to get started.

```bash
git clone https://github.com/AnujVakil/syncforge-ai.git
cd syncforge-ai
```

Prerequisites are the .NET 10 SDK, Docker with Compose v2, Bash, OpenSSL, and Python 3 for the demo scripts. Node 22.12 or newer is needed for frontend development outside Docker.

On Linux x86-64, use the included SQL Server Developer container.

```bash
scripts/setup.sh
scripts/start.sh
curl -fsS http://localhost:5080/api/health
```

Run setup in a private terminal and store the generated administrator, operator, and SFTP passwords in a password manager. Sign in at the portal with the generated `admin` credentials. Startup applies migrations and seeds synthetic partners and reviewed mappings. Use `python3 scripts/demo.py B` to send a sample order, or follow the web-first [demo guide](docs/DEMO_GUIDE.md#five-minute-demo). On Apple Silicon, provide a connection to a SQL Server instance running on a supported host. The connection must be reachable from Docker and the account must have permission to create or migrate the development database. The local Functions image is published for Linux x64, so Docker Desktop must provide x64 container support for that service. Microsoft supports SQL Server Linux containers on Intel and AMD x86-64 hosts. [Microsoft SQL Server container requirements](https://learn.microsoft.com/sql/linux/install-upgrade/quickstart-install-docker)

```bash
read -r -s SYNCFORGE_SQL
export SYNCFORGE_SQL
scripts/setup.sh
unset SYNCFORGE_SQL
scripts/start.sh
```

| Service | Local address |
| --- | --- |
| Operations portal | [http://localhost:5174](http://localhost:5174) |
| API health | [http://localhost:5080/api/health](http://localhost:5080/api/health) |
| OpenAPI | [http://localhost:5174/openapi/v1.json](http://localhost:5174/openapi/v1.json) after sign-in |
| SFTP | `exchange@127.0.0.1:2222` |
| Functions host | `http://localhost:7071` |

If the default portal port is occupied, set `SYNCFORGE_WEB_PORT` in `.env` before starting. Use the matching portal URL for the browser tests and demo scripts.

The generated `.env` carries `SYNCFORGE_SQL`, development password hashes, and SFTP credentials. Set `SYNCFORGE_OPENAI_KEY` and optionally `SYNCFORGE_OPENAI_MODEL` to enable OpenAI. The AI design guide includes a silent key prompt and an opt-in live smoke test. With the key omitted, the portal uses labeled rule-based assistance. The worker pins the locally generated SFTP host key. `OTEL_EXPORTER_OTLP_ENDPOINT` enables OTLP export when set in the API or worker environment.

Useful commands from the repository root:

```bash
docker compose run --rm api --migrate
docker compose run --rm api --seed
docker compose logs -f api worker
docker compose --profile local-sql down
```

The shutdown command retains named volumes. For a fresh external SQL demo, point the development configuration at a new database.

## AI capabilities

Mapping Studio extracts source schema, offers typed suggestions, and validates a sample preview before a reviewer approves a version. The worker runs the approved rules without inference. Failure diagnosis uses bounded transaction, validation and attempt evidence. OpenAI assistance is optional and the offline provider is labeled Rule-based.

## Product screenshots

Captured in Chromium from the running local stack with synthetic demonstration data.

![SyncForge AI operations overview](docs/screenshots/overview.png)

<details>
<summary>View seven more product screens</summary>

| Screen | Preview |
| --- | --- |
| Transactions | ![Transaction records](docs/screenshots/transactions.png) |
| Transaction detail | ![X12 segment inspector](docs/screenshots/transaction-edi.png) |
| Trading Partners | ![Partner directory](docs/screenshots/trading-partners.png) |
| Partner onboarding | ![Synthetic partner setup](docs/screenshots/partner-onboarding.png) |
| Mapping Studio | ![Schema and mapping workspace](docs/screenshots/mapping-studio.png) |
| AI Diagnostics | ![Diagnostic work queue](docs/screenshots/ai-diagnostics.png) |
| Analytics | ![Operational analytics](docs/screenshots/analytics.png) |

</details>

## System architecture

```mermaid
flowchart LR
    Browser[React portal] --> API[ASP.NET Core API]
    REST[REST and browser uploads] --> API
    SFTP[SFTP partner] <--> Worker[Azure Functions isolated worker]
    Inbox[Blob inbox] --> Worker
    API --> SQL[(SQL Server)]
    API --> Blob[(Payload blobs)]
    API --> AI[Mapping and diagnosis]
    AI --> OpenAI[Optional OpenAI SDK]
    AI --> Rules[Offline rules]
    API -->|Scoped metrics and history| Browser
    SQL -->|Due outbox rows| Worker
    Worker -->|Leases and results| SQL
    Worker --> Parse[Deterministic parsing and transformation]
    Worker --> Blob
    Worker -->|Dispatch pending outbox| Queue[Azure Queue Storage]
    Queue -->|Process document| Worker
```

## Business workflows

An example 850 arrives in the SFTP inbox. The worker archives the received file after storing it and committing the receipt and outbox row. Queue delivery triggers X12 parsing and canonical validation. The worker stores the canonical order and generates a 997. A separate SFTP delivery attempt sends the stored acknowledgment and records the outcome. See the [transaction lifecycle](docs/ARCHITECTURE.md).

- **Onboard a supplier.** Define its format and document types, review a suggested mapping, preview canonical output, and approve the version before activation.
- **Link a shipment or invoice.** Process a supported X12 856 or 810 and resolve its purchase order within the same partner scope.
- **Recover a failed transaction.** Review validation and attempt evidence, request a diagnosis, and replay eligible work. Delivery replay reuses the stored acknowledgment.

## Technology stack

| Layer | Technologies |
| --- | --- |
| Frontend | React, TypeScript, Vite, Tailwind CSS, TanStack Query, React Router, Recharts |
| Backend and database | C#, ASP.NET Core, EF Core, SQL Server |
| Processing and storage | Azure Functions isolated worker, Azure Queue and Blob Storage, Azurite, OpenTelemetry |
| Integration and AI | REST, SFTP with SSH.NET, ANSI X12, JSON, XML, CSV, optional OpenAI SDK, deterministic rules |
| Tests and infrastructure | xUnit, Vitest, Testing Library, Playwright, Docker Compose, Bicep, GitHub Actions |

| Directory | Contents |
| --- | --- |
| `src/SyncForge.Core` | Canonical types, format parsing, X12, and deterministic mapping |
| `src/SyncForge.Infrastructure` | SQL model and migrations, payload storage, outbox, SFTP, telemetry, and AI |
| `src/SyncForge.Api` | Authenticated API, operations queries, and synthetic seed |
| `src/SyncForge.Functions` | Timer, queue, poison-queue, SFTP, and Blob triggers |
| `src/SyncForge.Web` | Operations portal and browser test configuration |
| `tests`, `e2e` | Backend and live browser test suites |
| `samples`, `scripts` | Synthetic documents, bootstrap, and demo workflows |
| `infrastructure`, `.github/workflows` | Compose images, Azure storage Bicep, and CI |

## Demo walkthrough

Run `scripts/sftp-demo.sh` for the X12 850 inbound and 997 outbound exchange. Run `python3 scripts/demo.py B` for REST ingestion, `D` for malformed XML diagnosis, or `E` for mapping review and approval. Use the [demo guide](docs/DEMO_GUIDE.md) for all scenarios. The 004010 samples are under [samples/edi](samples/edi).

## Engineering design

The API commits a receipt and its outbox entry in SQL Server. The worker claims a processing generation transactionally, validates and transforms the stored document, and records the result. Duplicate intake resolves to the existing transaction. Retry schedules, poison quarantine, and dead-letter replay support recovery from transient failures. Authorization scopes transaction, payload, and audit queries to assigned partners. See [architecture](docs/ARCHITECTURE.md) and [security](docs/SECURITY.md).

## Testing and evaluation

Local regression recorded **81 passed, zero failures, and one intentionally skipped paid smoke test**. The **52-case offline evaluation** passed separately. Hosted OpenAI SDK smoke testing passed **8/8 expected mappings** on one synthetic mapping case and passed evidence and rubric validation on one synthetic diagnosis retest. [Verification report](docs/VERIFICATION.md) · [AI design and hosted results](docs/AI_DESIGN.md#hosted-smoke-results)

To live-edit the frontend, stop the Compose web service, leave the API running, then run `npm ci && npm run dev` in `src/SyncForge.Web`. To run the API directly, stop the Compose API, set `ConnectionStrings__Sql` to a host-reachable connection, and provide `ASPNETCORE_ENVIRONMENT=Development`, `ASPNETCORE_URLS=http://localhost:5080`, and `Auth__AdministratorHash`. Run `dotnet run --project src/SyncForge.Api`. The Compose worker can continue polling the same SQL server and Azurite services.

```bash
dotnet build SyncForge.slnx
dotnet test SyncForge.slnx
cd src/SyncForge.Web
npm ci
npm run lint
npm test
npm run build
npx playwright install chromium
npm run test:e2e
```

For live Playwright tests, set `SYNCFORGE_E2E_PASSWORD` to the generated administrator password. The xUnit service tests run when their `SYNCFORGE_TEST_*` variables are set. See [verification evidence](docs/VERIFICATION.md) for service-backed test commands, counts, and the hosted OpenAI skip.

## Performance

Across nine bounded local runs, 180 synthetic documents completed and 36 duplicate submissions returned their existing transaction IDs. The dashboard summary uses three SQL commands, down from six. HTTP latency was mixed and cold dispatcher recovery reached an 88.1-second completion P95. See the [measured runs](docs/PERFORMANCE.md).

## Documentation

- [Architecture and transaction lifecycle](docs/ARCHITECTURE.md)
- [API endpoints and requests](docs/API.md)
- [Persistence model](docs/DATA_MODEL.md)
- [X12 support and sample assumptions](docs/EDI_SUPPORT.md)
- [AI design and human review](docs/AI_DESIGN.md)
- [Security and production preparation](docs/SECURITY.md)
- [Demo procedures](docs/DEMO_GUIDE.md)
- [Azure resource template](docs/AZURE_DEPLOYMENT.md)
- [Performance measurements](docs/PERFORMANCE.md)
- [Test verification](docs/VERIFICATION.md)
- [Troubleshooting](docs/TROUBLESHOOTING.md)

## Known limitations

Docker Compose is the verified local deployment. The [Azure templates and public demo plan](docs/AZURE_DEPLOYMENT.md) cover storage, a Functions worker, and a proposed controlled web environment. Public hosting and live Azure acceptance remain unverified. See [GitHub Actions](https://github.com/AnujVakil/syncforge-ai/actions) for hosted CI results.

X12 supports one interchange, group, and transaction within its documented segment subset. Mapping supports one repeated source level per output list. SQL Server ran under x64 emulation on Apple Silicon. Acceptance on a Microsoft-supported host remains pending. The [security guide](docs/SECURITY.md) records open container advisories. Hosted OpenAI mapping and diagnosis passed one synthetic SDK case each. Hosted inference through a deployed web application remains unverified. Local startup and the proposed public demo work without an OpenAI key.

## License

[MIT](LICENSE).
