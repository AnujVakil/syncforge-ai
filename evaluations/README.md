# Synthetic assistant evaluation

The versioned corpus in [cases.json](cases.json) contains 52 cases. It includes 25 schema cases across JSON, XML, CSV and four X12 fixtures, 17 diagnosis contexts, six invalid deterministic rule cases and four invalid mocked SDK response cases. Each mapping case provides acceptable source alternatives per canonical target, expected missing and ambiguous sets, and the human-review requirement. Cases without all required fields remain reviewable without fabricated business values.

Run the corpus from the repository root.

```bash
dotnet run --project evaluations/SyncForge.AiEval
```

Precision is the fraction of suggested target/source pairs matching an acceptable reference. Recall is the fraction of expected targets matched with an accepted source. Invalid suggestion rate measures returned paths and operations against the local compatibility check. Missing and ambiguous detection use exact case-level set agreement. A diagnosis rubric checks the offline category, retry recommendation and cited evidence. Preview cases apply a complete mapping twice and check the canonical output and repeatability. The three adversarial egress checks intercept SDK requests and look for canaries from untrusted field names or processing events. SDK fixtures are scored separately from the offline benchmark and never call OpenAI.

See [the measured local result](results/rule-based.json). The corpus is curated around representative integration cases and the documented rule vocabulary. High scores on this corpus do not estimate accuracy on unseen partners or novel attacks. Local timings include parsing, application checks and process warm-up. They are measurements from one run, rather than a load test.

| Measured check | Local result |
| --- | --- |
| Mapping precision and recall | 113 of 113 expected picks, 100% for both |
| Invalid mapping suggestions | 0 of 113 |
| Missing-field and ambiguity sets | 25 of 25 exact matches for each |
| Deterministic canonical previews | 16 of 16 |
| Diagnosis category, replay guidance and evidence | 17 of 17 |
| Review requirement | 42 of 42 mapping and diagnosis outcomes |
| Invalid deterministic rules and mocked SDK outputs | 6 of 6 and 4 of 4 rejected, respectively |
| Adversarial egress probes | 3 of 3 canaries withheld |

The explicit hosted smoke runs only two synthetic cases and never runs the full corpus remotely. It reports provider usage and observed latency where available. The optional SYNCFORGE_EVAL_INPUT_USD_PER_MILLION and SYNCFORGE_EVAL_OUTPUT_USD_PER_MILLION settings can provide current uncached list rates for the observed model. An estimate is omitted without both rates, complete usage, and a single observed model. Use `--hosted-diagnosis-smoke` for one `bad-xml` request with zero retries and a 1,000-output-token cap. [Hosted results](../docs/AI_DESIGN.md#hosted-smoke-results) record the passing mapping and diagnosis cases, the earlier diagnosis fallback, and usage across all three requests.
