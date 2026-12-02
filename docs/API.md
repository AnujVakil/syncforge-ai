# API

Compose serves the API on port 5080. The portal proxies the same API on port 5174. Sign in with the generated development password. Sessions use HttpOnly cookies, and partner changes and mapping decisions require the administrator role. Operator queries and writes are scoped to assigned partner UUIDs.

```bash
BASE=http://localhost:5080
COOKIE=$(mktemp)
chmod 600 "$COOKIE"
read -r -s PASSWORD
jq -n --arg password "$PASSWORD" '{username:"admin",password:$password}' |
  curl -fsS -c "$COOKIE" -H 'Content-Type: application/json' --data-binary @- "$BASE/api/auth/login"
unset PASSWORD
curl -fsS -b "$COOKIE" "$BASE/api/partners"
PARTNER=$(curl -fsS -b "$COOKIE" "$BASE/api/partners" | jq -r '.[] | select(.code=="DEMO-SUPPLY") | .id')
jq -n --arg partnerId "$PARTNER" --rawfile content samples/json/supplier-purchase-order.json \
  '{partnerId:$partnerId,type:"PurchaseOrder",content:$content}' |
  curl -fsS -b "$COOKIE" -H 'Content-Type: application/json' --data-binary @- "$BASE/api/transactions/ingest"
## Keep the cookie for the examples below, then remove it with rm -f "$COOKIE".
```

| Methods | Path |
| --- | --- |
| GET | `/api/health`, `/api/health/storage`, `/api/assistant/status`, `/openapi/v1.json` |
| POST | `/api/auth/login`, `/api/auth/logout` |
| GET | `/api/auth/session`, `/api/dashboard/summary`, `/api/dashboard/trends` |
| GET, POST | `/api/partners` |
| GET, PUT | `/api/partners/{id}` |
| GET | `/api/partners/{id}/guide` |
| POST | `/api/transactions/ingest`, `/api/transactions/upload` |
| GET | `/api/transactions`, `/api/transactions/{id}`, `/api/transactions/{id}/payload` |
| POST | `/api/transactions/{id}/retry`, `/api/transactions/{id}/diagnose` |
| GET, POST | `/api/mappings` |
| POST | `/api/mappings/suggest`, `/api/mappings/preview` |
| POST | `/api/mappings/{id}/approve`, `/reject`, `/rollback` under the same mapping ID |
| GET | `/api/mappings/{id}/history`, `/api/audit-events` |

Uploads use multipart form fields `file`, `partnerId`, and `type`. Ingestion returns 202 with `id`, `status`, and `duplicate`. Transaction lists accept `search`, `partnerId`, `type`, `status`, `from`, `to`, `oldest`, `failedOnly`, `page`, and `size` up to 100. Payloads support `kind=original|canonical|outbound` and `download=true`. Mapping suggestion and preview bodies have `type` and `content`. Preview also requires `rules`. The 422 problem response gives an `issues` array with stable codes, field paths, and messages.

A replay of an outbound delivery dead letter schedules its stored file for redelivery. A processing replay re-enqueues the original payload. The transaction detail exposes the delivery attempt count, failure code, and audit history.

Dashboard summary and trends accept optional `days` (1–90 UTC calendar days including today) and `partnerId` filters. `GET /api/dashboard/partner-counts` returns lifetime counts indexed by visible partner ID. The audit feed accepts `search` (actor, event, partner, or exact subject/correlation UUID), `category`, and `page`. The feed adds partner and transaction context within the caller's scope.

### Infrastructure readiness and X12 attachments

| Route | Behavior |
| --- | --- |
| `GET /api/health` | Public bounded SQL Server query. Returns HTTP 503 during a SQL outage. |
| `GET /api/health/storage` | Authenticated Blob and Queue probes with independent results. |
| `GET /api/health/worker` | Administrator-only dispatcher timestamp and status, due SQL outbox count, and application dead-letter count. |
| `POST /api/transactions/{id}/generate-x12` | Returns a downloadable scoped 850, 856 or 810 for an accessible canonical transaction. Request body supplies sender, recipient, controlNumber, timestamp, and unit. Review the [supported profile](EDI_SUPPORT.md#scoped-outbound-downloads). |

## Workflow examples

Run these requests with the authenticated cookie from the example above, retaining the cookie until the workflow finishes. The placeholders stand for synthetic UUIDs returned by the service.

| Request | Example JSON or query | Successful response |
| --- | --- | --- |
| `POST /api/partners` | `{"name":"Sample Supply","code":"SAMPLE-SUPPLY","type":"Supplier","active":true,"protocol":"Rest","inputFormat":"Json","outputFormat":"Json","documentTypes":["PurchaseOrder"]}` | 201 partner with `id` |
| `GET /api/transactions/{id}` | Use the UUID from ingestion | 200 with `transaction`, `attempts`, `issues`, and `timeline` |
| `GET /api/transactions/{id}/payload` | `?kind=canonical&download=true` | 200 attachment when stored |
| `POST /api/mappings/suggest` | `{"type":"PurchaseOrder","content":"<JSON source document as a string>"}` | 200 with schema fields, targets and labeled `suggestion` |
| `POST /api/mappings/preview` | Same sample with `rules`, for example `{"source":"orderId","target":"orderId","operation":"copy"}` in a complete rules array | 200 canonical JSON or 422 for invalid rules/sample |
| `POST /api/mappings/{id}/approve` | Use a draft mapping UUID and send `{}` as administrator | 200 mapping with its decision state |
| `POST /api/transactions/{id}/diagnose` | Send `{}` for a failed transaction | 200 guidance with provider, evidence and retry recommendation |
| `POST /api/transactions/{id}/retry` | Send `{}` for an eligible failure | 202 with transaction ID |
| `GET /api/health` | No authentication required | 200 `{"status":"Healthy","database":"SQL Server"}` or 503 when SQL is unavailable |

Authentication failures return 401. Administrator-only operations return 403 for normal operators. Scoped resource lookups may return 404 for out-of-scope IDs. Policy or validation errors can return 422, and conflicting writes can return 409.
