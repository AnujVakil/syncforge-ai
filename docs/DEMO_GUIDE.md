# Demo guide

Start a seeded development stack. Open the portal and sign in as the administrator created by setup.

| Scenario | Procedure | Expected result |
| --- | --- | --- |
| A · Retailer sends 850 | Run `scripts/sftp-demo.sh`. When connected, create `/upload/inbound` if this is the first poll, then use the printed upload and rename commands. Check the outbound folder after the next poll. | Purchase order appears in Transactions and a 997 is delivered to SFTP. |
| B · Supplier REST order | `python3 scripts/demo.py B` | HTTP 202, approved seeded mapping, then Processed. |
| C · Warehouse CSV upload | Use the portal upload with `samples/csv/warehouse-shipment.csv` or run `python3 scripts/demo.py C`. | A shipment with two canonical items. |
| D · Malformed carrier XML | `python3 scripts/demo.py D` | Validation Failed with `parse.invalid` and a persisted diagnosis. |
| E · Unfamiliar partner schema | `python3 scripts/demo.py E`, or start Onboard partner and follow Mapping Studio. The CLI prints suggestions and asks for approval of the displayed verified rules. | A new mapping version is approved before deterministic processing. |
| F · Recovery | Run the SQL-backed integration suite as described below. Its recovery test expires a claimed attempt and injects a single synthetic HTTP 503 on the next Blob read. It checks both the outbox recovery and the subsequent exponential retry. | The stale generation does not create another canonical result. |
| G · Duplicate 850 | `python3 scripts/demo.py G` | Both submissions return the same transaction ID. |
| H · Linked 810 | Complete A or G first, then run `python3 scripts/demo.py H`. | Invoice is delivered and its detail page links back to the matching order. |

The 856 and 997 fixtures under `samples/edi` can be uploaded after enabling their document types on a trading partner. Use `python3 scripts/demo.py X` to process the valid XML shipment through the seeded carrier mapping.

For SQL-backed integration verification set `SYNCFORGE_TEST_SQL` to a connection whose user can create and drop a temporary database, and set `SYNCFORGE_TEST_STORAGE=UseDevelopmentStorage=true`. The SQL test uses a temporary database, queue, and blob container. Set `SYNCFORGE_TEST_SFTP_PASSWORD` and `SYNCFORGE_TEST_SFTP_FINGERPRINT` for the transfer test. Its default verification port is 12222. Set `SYNCFORGE_TEST_SFTP_PORT=2222` when testing the Compose SFTP server. The browser suite exercises the running Functions host separately.

## Repeating the local infrastructure audit

Generate a temporary Ed25519 key under a private directory with `ssh-keygen -t ed25519 -f "$key_dir/id"`. For the disposable local test account, use an empty key passphrase. Set `SYNCFORGE_SFTP_AUTHORIZED_KEY` to the public key only and run `docker compose up -d --build sftp`. Use the administrator prompt to run `python3 scripts/audit-live.py --sftp-key "$key_dir/id"`. It expects seeded demo partners and the Rule-based assistant and creates uniquely labeled synthetic records. Revoke the temporary key afterward by unsetting the variable and recreating the SFTP service without removing its volumes.

The recovery test intentionally pauses the selected development SQL container and Azurite, then stops and restores the Functions worker. Run `python3 scripts/audit-recovery.py --sql-container <local-development-sql-container>` against a dedicated local development stack. Both scripts accept `SYNCFORGE_AUDIT_ADMIN_PASSWORD` or prompt without echo. For the remaining scenarios use the SQL-backed xUnit test names and Playwright check in the [verification table](VERIFICATION.md#service-evidence).

For J, set `SYNCFORGE_LIVE_SQL` to the seeded running application's database, and run the filtered integration test `FunctionsExhaustsActualQueueRetriesAndQuarantinesBothPoisonEnvelopes`. It writes only synthetic test metadata and queue messages. For the key transfer and replay checks, provide `SYNCFORGE_TEST_SFTP_KEY` as a local private-key file path and configure the matching public key on the local SFTP account. Stop or serialize the browser and synthetic audit runs while testing deliberate outages. They share the development proxy's API rate-limit partition.

## Five-minute demo

Start the seeded stack and use the generated administrator login. If the transaction list is empty, initialize the synthetic order and failure with `python3 scripts/demo.py B` and `python3 scripts/demo.py D`. Optionally run the SFTP example below to prepare a delivered 997.

1. Open **Overview** and note the current totals. Open **Trading Partners** and inspect a demo partner's document type and transport settings.
2. Open **Document Explorer**, upload `samples/csv/warehouse-shipment.csv` as a Warehouse Shipment, and follow the transaction from acceptance to Processed. Open **original** and **canonical**.
3. In **Transactions**, open the delivered X12 850 and select **outbound** to inspect the 997. The EDI segment view shows the envelope and acknowledgment data.
4. In **Mapping Studio**, load `samples/json/unfamiliar-purchase-order.json` with Purchase Order selected. Inspect the labeled suggestions, apply them, preview the output, save a draft for a synthetic partner, and approve it as administrator. Use a new partner if the exercise must preserve another partner's approved mapping.
5. Open **AI Diagnostics** and request diagnosis on a failed document. To demonstrate a successful processing replay, use an **Awaiting Mapping Approval** transaction after approving its mapping. A malformed XML replay still requires corrected input to succeed. Revisit **Overview** or **Analytics** for updated database-backed metrics.

The Rule-based provider supports this walkthrough offline. For the separately authorized hosted variant, see [secure OpenAI setup](AI_DESIGN.md#enable-and-verify-hosted-openai).
