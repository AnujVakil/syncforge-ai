# Data model

| SQL table | Responsibility |
| --- | --- |
| TradingPartners | Unique partner code, business metadata, enabled types, protocol, endpoint profile name, validation paths, and row version. A filtered unique index protects non-null SFTP profile keys. |
| IntegrationTransactions | Partner/type/content-hash identity, current state, lease, generation, business reference, Blob paths, and delivery attempt/dead-letter state |
| MappingVersions | Immutable rule body and lifecycle state for a partner, input format, and document type |
| ProcessingAttempts | Unique transaction/generation/attempt records for timeline and diagnosis |
| OutboxMessages | Persisted queue work, eligibility time, and dispatch timestamp |
| AuditEvents | Actor, subject, action, and time |
| AiDiagnoses | Provider, structured guidance, related transaction, and timestamp |

Partner endpoint credentials live in the worker configuration. Blob references and structured validation findings are transaction columns. Mapping approvals have an audit entry and a version state. A filtered unique index protects active mapping selection. Transaction lists project metadata and use indexed state/time queries. Onboarding submissions are marked as test transactions and excluded from production deduplication and SFTP delivery. Delivery output, canonical output, and original inputs have separate Blob paths. SQL row versions guard updates. Decimal quantities and monetary values live in the canonical documents.

Canonical order lines carry product, quantity, and unit price. Shipments carry order linkage and line quantities. Invoices carry order linkage and a decimal amount. Optional canonical properties retain null when a source does not supply them. X12 acknowledgment payloads reference group and transaction control numbers.

The existing schema stores delivery state and payload references on the transaction. Mapping rules and decisions use mapping versions and audit records. Queue quarantine and dispatch heartbeat use private Blob objects. These operations add no migration to the four existing SQL migrations. Transaction, outbox event, and receive audit commit together in SQL after the original object is written to Blob. An interrupted SQL commit can leave an unreferenced original object. Payload storage and queue publishing have independent failure boundaries.

## Relationships and processing state

```mermaid
erDiagram
    TradingPartners ||--o{ IntegrationTransactions : owns
    TradingPartners ||--o{ MappingVersions : owns
    IntegrationTransactions ||--o{ ProcessingAttempts : records
    IntegrationTransactions ||--o{ OutboxMessages : schedules
    IntegrationTransactions ||--o{ AiDiagnoses : receives
```

Business tables use GUID primary keys. Audit events use a numeric primary key and a polymorphic subject identifier. Operator grants are configured partner UUIDs and are resolved by the API, with no grants table. An outbox message carries the transaction ID and generation. The worker atomically moves an eligible Received or Queued generation to Processing and records an attempt in the same SQL transaction. A successful processing attempt ends in Processed or Delivery Pending. SFTP delivery transitions Delivery Pending to Delivered or, after exhaustion, Dead Lettered. Failed validation or unavailable mapping are distinct states. A replay of failed processing increments the generation. A delivery replay retains the existing output.
