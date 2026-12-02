# SyncForge AI browser demonstration

[Open the public browser demo](https://anujvakil.github.io/syncforge-ai/)

The browser demo is a separate Vite mode for the public GitHub Pages portfolio. It reuses the React operations workspace and uses a browser-local service. Visitors can explore all ten workspace sections without an account. Use synthetic documents only.

## Try a workflow

- In Document Explorer, choose a synthetic example or upload a local file. Inspect the original and canonical JSON, then download either payload.
- In Mapping Studio, load the unfamiliar supplier order. Inspect the rule-based suggestions, preview the transformed JSON, save a draft and approve it for the selected partner.
- In Failed Transactions, inspect the seeded malformed shipment and request a rule-based diagnosis. A replay creates a new local attempt and runs the validation again. A missing-mapping transaction can succeed on replay after a compatible mapping is approved.
- Open Settings to reset local documents, mappings and partner edits to the synthetic starting state. Dashboard and analytics values reflect this workspace, including its synthetic activity and local timing.

## Scope and privacy

The supported X12 subset translates a single fixed-width ISA interchange with one group and transaction, using the repository's 004010 examples for 850, 856, 810 and 997. The browser parser checks the envelope and required canonical fields. The browser also supports JSON objects, XML element content without DTDs or entities, and tabular CSV with quoted fields. The browser subset has its own validation and rule implementation. The full application has broader EDI and partner-specific behavior.

Local files are limited to 128 KiB, with additional limits on document structure, workspace size, documents, mappings and attempts. Workspace state uses local browser storage and persists across reloads. Reset clears that state and restores synthetic records. The demo makes no API calls or external requests for document processing. No analytics or credentials are configured.

Processing, validation, canonical transformation, mapping review, local replay, activity summaries and downloads operate on real browser-local data. The synthetic onboarding and replay sequence demonstrates the enterprise workflow. It performs no remote trading-partner exchange. SQL Server, ASP.NET Core, Azure Functions, Azure Queue and Blob Storage, SFTP, and hosted OpenAI remain available through the [full application source and installation](../README.md). The [hosted SDK evidence](VERIFICATION.md) applies to that implementation.

## Build and verify

From the repository root:

```sh
cd src/SyncForge.Web
npm ci
npm run build:demo
npx playwright install chromium
npx playwright test --config playwright.demo.config.ts
```

The build writes `dist-demo`, with separate landing and workspace entries. Workspace routes are fragments under `/syncforge-ai/demo/` so refreshing or opening a direct link works on static hosting. To check an existing Pages deployment, set `SYNCFORGE_DEMO_URL` to the site root including its trailing slash before running Playwright. The original `npm run build` and Docker instructions still use the normal API-backed mode.
