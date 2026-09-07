# Reviewed SQL Server image identity for CI

Both the production validation service and release quality-gate service use the
same reviewed SQL Server 2022 CU26 image as the existing Kubernetes SQL tooling:

```text
mcr.microsoft.com/mssql/server:2022-CU26-ubuntu-22.04@sha256:ba4c8329f48fb8f02e1416be6a930ebfd71268caee78aa985f3af4315e457c89
```

The explicit tag is descriptive; execution remains pinned to the full manifest
digest. This is not a change to the already-pinned deployment tooling images,
SQL credentials, license selection, encryption, connection or test requirements.

## Why the CI reference changed

On 2026-09-07, hosted production-ci run 34103329273 failed during SQL service
initialization, before checkout. Its previous digest
`sha256:0730f3689a6dcc33beaf8f466376ac056d7483a2272dcbd3bcc36d3a6df05437`
returned `MANIFEST_UNKNOWN`. A separate official MCR request also returned HTTP
404. The old prefix-only workflow assertions still passed; a well-formed digest
is not evidence that the registry contains that manifest.

The two CI services are now aligned with the already-reviewed deployment image,
not changed to a mutable `2022-latest` reference or an invented replacement hash.
The new regression cases inspect the actual SQL service declarations and both
Kubernetes SQL tooling declarations. The existing workflow assertions now require
the complete approved identity instead of accepting any digest after a prefix.

## Official content-identity evidence, 2026-09-07

- Explicit CU26 tag and exact digest requests returned HTTP 200 and the same
  760 manifest bytes. SHA-256 of those bytes equals the pinned digest; the
  `Docker-Content-Digest` response header agrees.
- The manifest is Docker distribution schema v2. Its config descriptor is
  3,370 bytes with digest
  `sha256:90488d58c6a5c19f24ff716e14330b85b5b26ee54b44a36ea24e6206533e7edd`.
  Independently retrieved config bytes match both length and digest.
- Config identity is `linux/amd64`, Microsoft SQL Server `16.0.4265.3` on Ubuntu
  `22.04`. No local image layers or extra source-version copies were downloaded
  to establish these metadata checks.

Official upstream inputs:

```text
https://mcr.microsoft.com/v2/mssql/server/manifests/2022-CU26-ubuntu-22.04
https://mcr.microsoft.com/v2/mssql/server/manifests/sha256:ba4c8329f48fb8f02e1416be6a930ebfd71268caee78aa985f3af4315e457c89
https://mcr.microsoft.com/v2/mssql/server/blobs/sha256:90488d58c6a5c19f24ff716e14330b85b5b26ee54b44a36ea24e6206533e7edd
https://learn.microsoft.com/en-us/sql/linux/quickstart-install-connect-docker?view=sql-server-ver17
```

## Upgrade and acceptance boundaries

A future update must review the release, resolve its exact official manifest,
hash the response bytes, verify config identity/platform, and update the affected
references and exact-identity regression tests together. Never repair an unavailable
digest by dropping the digest suffix, skipping the SQL service/tests, disabling TLS,
accepting another registry, or treating the unit tests as a live registry check.

These dated metadata observations are not a signature verification, full layer
availability or vulnerability scan, service readiness result, SQL migration test,
or production acceptance. Registry availability can change. The actual hosted
image pull/container initialization and subsequent readiness/tests remain separate
evidence. A successful source push or local contract cannot substitute for them.
