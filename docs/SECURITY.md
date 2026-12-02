# Security

Development users have configurable ASP.NET Core password hashes, cookie sessions, and distinct administrator and operator permissions. The API limits request rate and body size, checks browser mutation origins, and uses restricted CORS. XML parsing prohibits DTDs and disables external resolvers. Database access uses EF parameterization. Payload storage uses generated keys, and SFTP profiles validate remote filenames and pin the server host key. SSH password and private-key settings remain in worker configuration.

Use synthetic data in the development stack. For production, replace development accounts with an identity provider, enforce TLS and private endpoints, issue dedicated machine credentials, move secrets to a managed vault, and define retention, malware scanning, and outbound delivery policy. Review SFTP delivery and Blob provisioning under multi-instance concurrency, and attach an OTLP collector and operational alerting. The Compose Azurite key is a public emulator credential.

## Partner access

Administrator accounts can manage all partners. An operator accesses only the immutable partner UUIDs configured in `Auth__OperatorPartners`. Named operators use `Auth__Operators__{username}__Hash` and `Auth__Operators__{username}__Partners` with comma-separated UUIDs. An empty grant yields no partner records. Compose explicitly enables the seeded `DEMO-*` code shortcut. Leave `Auth__AllowDemoPartnerCodes` disabled for UUID-only authorization. Grants apply to partner guides, ingestion and uploads, transactions and downloads, diagnosis and replay, mapping versions and history, dashboards, and audit records.

Workers run as trusted service identities. Each SFTP partner requires a distinct profile key. Configure distinct accounts or partner-specific directory trees for the profiles. The Blob inbox is a trusted infrastructure boundary, so issue Blob credentials only to trusted internal producers. The API has no partner-scoped Blob credential issuer.

## Final local audit

CSV exports prefix formula-like text (including leading whitespace and spreadsheet-significant delimiters) with an apostrophe and escape CSV quotes. Numeric JSON values remain numeric in the export. Canonical and original payloads retain their source values. CSV parsing bounds columns to 256, data cells to 100,000, and data rows to 10,000 inside the 1 MiB payload envelope. Spreadsheet behavior varies by import mode and client.

A protected request returning 401 clears the portal session and cached business data, and polled requests use an abortable deadline. The client delays polling after 429 and does not automatically replay failed mutations. Authorization is enforced by the API and SQL filters, including cross-partner reads, downloads, replay, mapping history, and audit events.

Compose binds its public-facing services to loopback and runs the API with the image's non-root application user. Review runtime privileges separately for nginx, the Functions base image and the chrooted OpenSSH server. Production deployments need shared protected Data Protection keys across API replicas, TLS, dedicated service and partner identities, and deployment-specific retention and alerting. Frontend and NuGet audit findings and container scanner coverage are recorded in the implementation report.

The reverse proxy denies framing and suppresses outgoing referrers. Successful API responses and API payload downloads set `Cache-Control: no-store`. Container scans still report Alpine musl, OpenSSH and Functions kernel-source advisories. The [implementation report](VERIFICATION.md#container-findings) records their scope and the updated images.
