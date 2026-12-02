# AI design

## Mapping and human approval

Mapping Studio parses the uploaded JSON, XML, CSV, or supported X12 document on the server. It extracts bounded leaf paths, observed scalar types, repetition, and known date formats. It retains the real paths locally. OpenAI receives bounded field references, vetted business hints where available, scalar types, repetition flags, the canonical target schema and required targets. Source IDs that are also exact canonical paths may be sent as their known identifier. Other IDs are opaque. Payload values, arbitrary field names, defaults, party names, secrets, and other partners' records are excluded. For supported X12, the parser already returns canonical data, so field inspection uses local rules.

The mapping response schema requires source references, target paths, restricted operations, confidence, explanations, and missing/ambiguous/warning lists. The SDK requests a strict schema with extra properties disabled. The server applies its own strict JSON reader with duplicate-property rejection and verifies reference membership, operations, compatible scalar types and repetition, target uniqueness and confidence bounds. It recomputes missing required fields locally. The assistant cannot emit mapping defaults, enum tables, conversion factors or executable expressions. A reviewer can enter explicit enum conversions and positive unit factors. Decimal conversion requires ungrouped invariant numbers to avoid interpreting ambiguous monetary separators.

Submitting an assisted draft requires the original sample. The API checks paths against that sample, runs the deterministic rules and validates the canonical output before writing the immutable draft and audit entry. An administrator still makes an explicit approval decision, and can reject drafts or restore an existing approved version. The worker uses SQL-backed mappings and the restricted interpreter for subsequent processing. There is no provider call in the worker.

## Diagnosis

Diagnosis uses server-generated error codes, document type and input format, state, allowlisted processing outcomes, approved mapping operation names and delivery stage. Free-form logs and values are excluded. A rejected SE01 count is distinguished from other X12 structural failures. A duplicate receipt or an unresolved same-partner order reference can produce a deterministic advisory on an existing transaction. This does not change the processing status. Document types rejected at intake return an immediate validation issue and do not create a diagnosis history for a nonexistent transaction.

The diagnosis response supplies a probable cause, supporting error codes, a corrective action, a retry recommendation and confidence. The request-specific structured schema enumerates the exact allowed evidence identifiers and requires one to 30 citations. Stage and processing events supply context. The server independently validates evidence membership, cardinality, confidence and text lengths. Invalid output falls back to rules with a stable rejection code. Requests without supported evidence stay local. The server applies its own replay recommendation guard. A recommendation is separate from authorization and replay eligibility. The provider has no tools and cannot change records, approve mappings or enqueue work. History retains provider, timestamp and the diagnostic result linked to the scoped transaction. An unchanged context, generation, mapping, delivery state and provider/model can reuse a matching result for ten minutes. A hosted-provider failure fallback is eligible for another hosted attempt after cooldown. Schema suggestions are requested by the user and are not cached across requests or partners.

## Providers, limits and security

The OpenAI SDK uses Chat Completions Structured Outputs with a configurable model. Runtime availability represents the last request outcome, including authentication failures, rate limits, timeout and invalid response. There is no billable availability probe. Unavailable requests have labeled offline fallback results and sanitized reasons. The local provider uses exact names, business aliases, types, finite conversions and ambiguity checks. It does not attach numeric confidence to rule-based output.

Defaults allow two concurrent hosted calls, one SDK retry, a 20-second total request budget, 32 KiB of sanitized request data, 32 KiB of structured response content and 3,500 output tokens. These settings use the matching SYNCFORGE_AI variables from the example configuration. There is no waiting queue for hosted calls. Provider errors can trigger a short per-process cooldown. Caller cancellation is propagated. Logs contain operation, state, latency and token counts when available. Raw SDK error bodies, prompts, credentials and completions are excluded from logs. A structured response limit applies after SDK decoding. The output-token cap bounds generation.

These controls reduce prompt-injection exposure. A model can still produce misleading advice or plausible but incorrect associations between syntactically valid fields. Use synthetic previews to review domain semantics. The typed assistant has one repeated source level per output list and a limited date grammar. Opaque unknown labels carry less semantic context than a human-provided partner specification. Outbound X12 generation remains scoped to 997. Partner isolation applies to lookups, histories and approved mappings. Hosted usage observations and availability are per API process, and the app has no distributed quota or billing reconciliation. [Official OpenAI Structured Outputs documentation](https://developers.openai.com/api/docs/guides/structured-outputs?api-mode=chat)

## Enable and verify hosted OpenAI

OpenAI is optional for local startup and the public demo design. Keep the demo on the Rule-based provider by leaving `SYNCFORGE_OPENAI_KEY` unset. Compose passes that variable to the server as `AI__ApiKey` only when supplied.

For an authorized hosted SDK retest, use a private Terminal from the repository root with .NET 10. The following diagnosis-only run uses the key from that Terminal and leaves Docker Compose alone.

```bash
(
  set +x
  : "${SYNCFORGE_OPENAI_KEY:?Set the key in this Terminal first}"
  export SYNCFORGE_TEST_OPENAI_KEY="$SYNCFORGE_OPENAI_KEY"
  export SYNCFORGE_TEST_OPENAI_MODEL=gpt-4.1-mini-2025-04-14
  export SYNCFORGE_EVAL_INPUT_USD_PER_MILLION=0.40
  export SYNCFORGE_EVAL_OUTPUT_USD_PER_MILLION=1.60
  dotnet run --project evaluations/SyncForge.AiEval -c Release -- --hosted-diagnosis-smoke
)
unset SYNCFORGE_OPENAI_KEY SYNCFORGE_TEST_OPENAI_KEY
```

The diagnosis-only mode selects one `bad-xml` request, disables SDK retries, and caps output at 1,000 tokens. The full `--hosted-smoke` mode additionally runs the mapping case. New hosted runs require spending authorization.

## Hosted smoke results

Both synthetic cases passed through the shared OpenAI SDK adapter using `gpt-4.1-mini-2025-04-14`. The measured runs were launched from a temporary .NET SDK container. The local portal and the proposed public demo use the offline provider by default. Live hosted execution through a deployed web application remains unverified.

| Case | Observed result | Latency | Input / output / total tokens | Estimated cost |
| --- | --- | ---: | ---: | ---: |
| `po-canonical` | OpenAI. Validation and deterministic preview passed. All 8 expected mappings matched, with zero invalid suggestions, no fallback, and human review required. | 5,121 ms | 547 / 391 / 938 | $0.0008444 |
| `bad-xml`, initial | The OpenAI response failed local validation and the application returned a Rule-based diagnosis. | 1,673 ms | 146 / 127 / 273 | $0.0002616 |
| `bad-xml`, diagnosis-only retest | OpenAI. Validation passed, rubric and evidence each matched 1/1, human review required, no fallback, and no mismatches. | 3,054 ms | 231 / 88 / 319 | $0.0002332 |
| **Total across three requests** | **Two passing hosted cases** | | **924 / 606 / 1,530** | **$0.0013392** |

The earlier raw diagnosis response was unavailable. Its generic fallback covered several predicates, so the exact rejected check is unknown. The response schema previously allowed arbitrary evidence strings. The revised contract enumerates supplied identifiers and reports fixed local rejection codes while preserving deterministic validation, retry classification and fallback. The passing retest verifies the revised contract on the synthetic fixture.

The 8/8 mapping result describes one hosted fixture. The separate 52-case offline evaluation includes deterministic rules and separately scored intercepted SDK fixtures. These exercises do not measure general-purpose model accuracy.

## Evaluation and résumé evidence

Run the local evaluation from the repository root with `dotnet run --project evaluations/SyncForge.AiEval`. The default run cannot make hosted requests. See [evaluation methodology and results](../evaluations/README.md).

| Claim | Implementation and tests | Reproduce and verification status |
| --- | --- | --- |
| AI-assisted B2B partner onboarding and data mapping | [Schema profiling and aliases](../src/SyncForge.Core/SchemaMapping.cs), [OpenAI adapter](../src/SyncForge.Infrastructure/Assistant.cs), [Mapping Studio](../src/SyncForge.Web/src/studio.tsx), [approved execution](../src/SyncForge.Infrastructure/Pipeline.cs). Provider contracts, the synthetic mapping corpus, assisted draft API validation, and Playwright onboarding and rollback cover the implementation. | Run the local evaluation and demo scenario E from the demo guide. Local assistance, approval and deterministic execution verified. Hosted OpenAI mapping passed one synthetic case. X12 inspection and runtime transformations are deterministic. |
| Asynchronous integration with AI-assisted diagnostics and retries | [Queue and timer handlers](../src/SyncForge.Functions/Triggers.cs), [pipeline](../src/SyncForge.Infrastructure/Pipeline.cs), [diagnosis rules](../src/SyncForge.Infrastructure/DiagnosisRules.cs), [scoped diagnosis API](../src/SyncForge.Api/Program.cs). Integration tests cover persistence, reuse, duplicate handling, retry and dead-letter replay, and the browser verifies diagnosis history. | Run demo scenario D and the local integration suite. The local Azure Functions/Azurite/SQL path and offline diagnosis verified. The hosted diagnosis SDK smoke passed after the contract repair. Hosted execution through a deployed web app and production Azure acceptance remain pending. |

## Reliability audit

The local load harness exercises document ingestion and the deterministic worker only. It makes no calls to assistant endpoints. The offline evaluator and controlled SDK tests validate structured data, allowlisted mapping paths and evidence codes, payload redaction, bounded prompts, timeout, cancellation, concurrency, and fallback. Hosted model behavior remains gated by an authorized project key. Approved mappings continue to run without inference calls.
