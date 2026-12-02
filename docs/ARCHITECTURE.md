# Architecture

The HTTP API and Functions worker share SQL metadata, restricted mapping logic, and Blob Storage. The API returns HTTP 202 after storing the original and committing the transaction and outbox row in one SQL write. A timer dispatches due work to Azure Queue Storage. Compose caps idle queue polling at five seconds for local demonstrations. Azurite provides the local Blob and Queue services.

The outbox is at-least-once. Dispatch can send again if the worker stops before marking the row sent. SQL row versions guard the processing claim. Queue messages identify a transaction and a generation, so obsolete messages become harmless after a replay or retry. An expired lease is recovered by the dispatch timer. Blob names are deterministic for a given transaction and attempt generation; the SFTP outbound name is stable across delivery attempts, and a temporary name is promoted after upload. The worker acknowledges queue messages only once its invocation returns successfully.

A document moves through Received, Queued, and Processing. A valid document becomes Processed, or Delivery Pending and then Delivered for SFTP. Missing mappings park the record in Awaiting Mapping Approval. A corrected mapping can be approved and the record manually replayed. Validation failures remain visible without automatic retries. Process-time network and storage failures get bounded exponential retries, while the poison queue and exhaustion can mark a record Dead Lettered.

Business transformations use a closed set of operations. Approved mapping versions are deterministic, auditable, previewable, and replayable without AI provider availability. SQL and Blob Storage intentionally do not use a distributed transaction. A successful Blob write followed by a failed SQL commit can leave an unreferenced blob, which warrants a production retention and reconciliation policy.

Processing emits a structured correlation scope, the `document.process` activity, and the `syncforge.processing.duration` histogram. The portal reports database results and API/SQL connectivity. The development stack does not bundle an OTLP collector.

## Outbound delivery

SFTP delivery has a separate durable attempt count and due time on the transaction. SQL row versions reserve an attempt before transport. Connection failures and retryable transfer errors back off, with a maximum of four attempts. Configuration, host-key, permission, or missing-output errors can dead-letter immediately. The API shows the delivery error code and the audit timeline records retries and the dead letter. Manual replay resets the delivery schedule and reuses the existing outbound bytes and filename. A rejected 997 retains its document-validation result after redelivery.

SFTP retries use a temporary file followed by rename and check the stable final filename before sending. This mitigates duplicate files after interruption. A remote party that consumes and removes an output before SQL records delivery can invalidate the existence check. Exactly-once remote business delivery requires a partner-side receipt or deduplication policy.

The Functions host retries invalid queue envelopes up to five dequeue attempts with a 20-second visibility delay. Exhausted messages reach the poison queue. The poison function stores the decoded envelope bytes privately at `operations/poison/{SHA256}.txt`. A valid transaction identity and matching generation can mark a still-queued or received record dead-lettered and create an audit event. The application logs the hash and correlation ID without logging the envelope. Authorized storage operators can inspect quarantine with their storage tooling.

The dispatch timer writes a private heartbeat after outbox dispatch and lease recovery succeed. The Settings page shows the administrator the heartbeat timestamp, a stale state after 30 seconds, due outbox rows, and application dead letters. The heartbeat measures dispatcher progress. The SQL probe executes a query, and the storage probe checks Blob and Queue independently. SFTP delivery health is reflected in partner-correlated warnings and delivery attempt outcomes.

A queue consumer now claims an eligible Received or Queued generation with one conditional SQL update, committing the new lease and attempt together before reading storage. Dispatch can update Received to Queued concurrently. A competing consumer, obsolete generation, or already claimed row cannot acquire a second lease. The outer delivery model remains at least once. A crash before commit leaves the message eligible; a crash after commit can leave it Processing until lease recovery. The existing ten-minute lease bounds that recovery delay. Processing and SFTP retry schedules add up to 25% positive jitter to the existing exponential base. New acknowledgment blobs are scoped by processing generation, with a stable transaction-level SFTP filename. Older committed blob references remain valid. Unreferenced Blob writes are possible across the SQL/storage boundary.

## SFTP purchase order sequence

```mermaid
sequenceDiagram
    participant Partner as Partner SFTP
    participant Worker as Azure Functions
    participant Blob as Private Blob Storage
    participant SQL as SQL Server
    participant Queue as Azure Queue Storage
    participant Portal as API and portal
    Partner->>Worker: Poll completed 850 upload
    Worker->>Blob: Store original bytes
    Worker->>SQL: Commit receipt, audit, and outbox
    Worker->>Partner: Archive inbound file
    Worker->>Queue: Publish eligible outbox work
    Queue->>Worker: Trigger document processing
    Worker->>SQL: Claim eligible generation and log attempt
    Worker->>Blob: Store canonical order and 997
    Worker->>SQL: Set Delivery Pending
    Worker->>Partner: Deliver 997 via temporary filename and rename
    Worker->>SQL: Record delivery outcome
    Portal->>SQL: Read scoped status and operational metrics
```
