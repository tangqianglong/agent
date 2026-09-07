# CodingAgent.LlmTokenReservationRecovery

Production boundary for releasing a held LLM token reservation only after an approved,
proven pre-dispatch request-side failure. The command is **dry-run by default**. It never
runs ad-hoc SQL and its only database command is the stored procedure
`agent.ReleaseAgentLlmPreDispatchTokenReservation`. It does not settle provider usage,
refund an unknown provider outcome, or migrate legacy held rows.

## Usage

```text
dotnet run --project tools/CodingAgent.LlmTokenReservationRecovery -- \
  --approval-envelope <absolute-canonical-json-path> \
  --approval-envelope-sha256 <lowercase-sha256> \
  [--publisher-attestation <absolute-canonical-json-path>]
```

Dry-run validates the canonical approval envelope, hash, recovery invariants, approval
window, and publisher policy. It does not read a connection string, contact SQL Server,
or publish evidence. Its plan explicitly reports `databaseCalled:false` and never reports
an applied result.

Apply is explicit and additionally requires a protected-workflow attestation and a new
evidence path:

```text
... --apply \
  --publisher-attestation <absolute-canonical-json-path> \
  --evidence <absolute-new-json-path>
```

## Fixed replay tuple

- Transport: `openai-transport/v8`
- Handler: `semantic-kernel-json/v10`
- Replay manifest SHA-256: `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`

The approval schema is
`coding-agent.llm-token-reservation-recovery-approval/v1`. JSON is strict canonical UTF-8:
no BOM, whitespace, trailing newline, comments, duplicate/unknown/reordered properties,
noncanonical GUIDs or timestamps. Timestamps use UTC with exactly seven fractional digits,
for example `2026-08-27T12:00:00.0000000Z`.

## Eligible recovery only

The only supported failure pairs are exact and case-sensitive:

```text
local_request_buffer_admission / request_buffer_unavailable
local_request_body_limit       / request_body_too_large
```

Both represent a definitive local rejection before any provider dispatch. Network/provider
uncertainty, missing or invalid usage, usage above reservation, settlement failures, any
other failure pair, and legacy held rows remain held or in manual recovery. There is no
automatic migration or bulk-release path.

## Stable input-file boundary

Approval and publisher-attestation paths must be canonical absolute paths. On Windows and
Linux, the loader opens regular files without following the leaf and rejects symlink,
junction/reparse-point, device, or linked parent components. It verifies the canonical path
against the opened handle, captures handle identity, length, modification time, and change
time, reads two identical snapshots through the same handle, and confirms identity and
bytes through a second no-follow handle. Same-content path replacement is therefore still
rejected by identity drift. Unsupported operating systems fail closed.

## Protected publisher policy

A local publisher is never authorized for apply. The canonical publisher attestation schema
is `coding-agent.llm-token-reservation-recovery-publisher-attestation/v1`, publisher value
`github-protected-workflow/v1`. It binds repository, workflow ref, workflow commit SHA,
GitHub run id/attempt, protected environment, approval-envelope SHA-256, recovery id, and a
maximum 900-second issuance window.

`macSha256` is lowercase HMAC-SHA-256 over the canonical attestation object with the final
`macSha256` property omitted. Apply fails closed unless these dedicated variables exist and
match the attestation:

- `CODING_AGENT_LLM_TOKEN_RESERVATION_RECOVERY_PUBLISHER_HMAC_KEY` (base64, 32-64 bytes;
  protected-environment secret)
- `CODING_AGENT_LLM_TOKEN_RESERVATION_RECOVERY_TRUSTED_REPOSITORY`
- `CODING_AGENT_LLM_TOKEN_RESERVATION_RECOVERY_TRUSTED_WORKFLOW_REF`
- `CODING_AGENT_LLM_TOKEN_RESERVATION_RECOVERY_TRUSTED_ENVIRONMENT`

The SQL connection is read only for authorized apply from the independent variable:

- `CODING_AGENT_LLM_TOKEN_RESERVATION_RECOVERY_CONNECTION_STRING`

No variable value or connection string is printed.

## Production artifact publication

The production CI publishes this tool as an isolated framework-dependent artifact only after
the repository gate passes on a default-branch push. The artifact validator requires the
exact reviewed file and dependency closure, rejects apphosts, configuration/data files,
sibling dependency manifests, unexpected first-party assemblies, symlinks/reparse points,
hard links, stale validation evidence, noncanonical help text, and ASP.NET, Semantic Kernel,
OpenAI, OpenTelemetry, application, infrastructure, worker, archive, or retention runtime
dependency drift.

The validated payload is uploaded as a one-day staging artifact. A separate
`production-artifact` environment job downloads it by immutable artifact ID with digest
verification, reruns the validator, requires byte-identical staging/revalidation evidence,
constructs a canonical SHA-256 subject manifest and in-toto predicate, requests a GitHub
artifact attestation, validates the returned bundle and predicate, verifies the exact
repository/workflow/commit/ref identity with a checksum-pinned GitHub CLI, and only then
uploads the 14-day attested publication. The transient staging artifact is deleted by its
immutable ID; only HTTP 204 or already-absent HTTP 404 is accepted.

This supply-chain attestation proves the released tool payload and publishing workflow. It
is **not** the short-lived command publisher attestation consumed by `--apply`. A production
recovery Job must still issue the canonical HMAC-protected publisher attestation immediately
before execution, use the dedicated operator credential, and run from an independently
verified digest-pinned container. Neither a local artifact validation report nor a GitHub
artifact download authorizes SQL mutation.
## SQL identities and immutable authority

Runtime, recovery operator, auditor, and migration/restore writer are separate trust
domains. The application runtime is denied procedure execution and access to
`agent.AgentLlmTokenReservationRecoveries`. The dedicated
`coding_agent_llm_token_reservation_operator` has only `EXECUTE` on the reviewed procedure
and no direct `SELECT` or DML on run-attempt, operation, dispatch, or recovery tables. The
`coding_agent_llm_token_ledger_auditor` has exact `SELECT` on those four authority tables and
must not execute the recovery procedure or hold mutation/impersonation capability.

The procedure uses a serializable transaction and lock-time revalidation of the run,
operation, dispatch, fencing tokens, hashes, failure pair, reservation before/after values,
and approval window. A fresh success atomically decrements the run reserved counters,
changes the dispatch token-accounting state from Held to Released, and inserts immutable
recovery evidence. Released reservations are excluded from Held exposure and the run
reserved aggregate. Every Released dispatch must have exactly one matching recovery row;
the read-only ledger auditor v2 validates that relationship and the per-run recovery chain.

## Evidence and retry boundary

Before contacting SQL Server, apply validates the final evidence path, proves that it does
not exist, and binds the existing parent directory's handle identity. After SQL returns
success or exact idempotency, the command publishes canonical evidence using a
same-directory temporary regular file created with `CreateNew`, durable flush, and an
atomic no-overwrite rename. It revalidates parent and target state after temporary creation,
before the move, and after the move; the published file must retain the temporary file's
identity and contain the expected bytes. Temporary cleanup also verifies the owned identity
before deletion. Evidence contains the approval hash and database-returned `WasApplied`,
`RecoveryId`, and `AppliedAt` values.

If SQL committed but evidence publication conflicts or fails, exit code 7 explicitly
requires manual reconciliation. The command never retries the database mutation after that
boundary. Preserve the database row, failed path/temporary artifact, approval, attestation,
and run metadata; use the independent four-table auditor before any separately approved
custody repair.

An exact replay with the same `RecoveryId` and complete approval envelope returns the
existing `AppliedAt` with `WasApplied=false`. That committed fact remains idempotently
readable even after the original approval expires. A fresh apply rechecks expiry after
acquiring the database locks, so an approval that expires while waiting is rejected with
SQL error 51360.

## Exit codes

| Code | Category | Meaning |
| ---: | --- | --- |
| 0 | success | Dry-run plan validated, or apply/evidence publication completed |
| 2 | usage | Missing, duplicate, malformed, or unknown CLI option |
| 3 | source | Approval/attestation/connection source missing or invalid |
| 4 | conflict | Approval hash mismatch or SQL 51361-51368 ledger/recovery conflict |
| 5 | policy | Publisher policy failure or SQL 51356-51360 policy/approval failure |
| 6 | database | Other SQL, execution/contract/result failure, or unknown cancellation outcome |
| 7 | publication | Evidence preflight conflict, or post-commit publication failure requiring reconciliation |

## Canonical property order

The approval envelope must contain exactly these properties in this order:

```text
schemaVersion, recoveryContractVersion, transportVersion, handlerVersion,
replayManifestSha256, recoveryId, runAttemptId, operationId, dispatchNo,
operationInputHash, requestHash, expectedRunAttemptFencingToken,
expectedDispatchFencingToken, reservedInputTokens, reservedOutputTokens,
reservedTotalTokens, runReservedInputTokensBefore, runReservedOutputTokensBefore,
runReservedTotalTokensBefore, runReservedInputTokensAfter,
runReservedOutputTokensAfter, runReservedTotalTokensAfter, failureClass,
errorCode, approvalEvidenceSha256, changeTicketSha256, actorSha256,
approvalIssuedAt, approvalExpiresAt
```

The publisher attestation must contain exactly these properties in this order:

```text
schemaVersion, publisher, repository, workflowRef, workflowSha256, runId,
runAttempt, protectedEnvironment, approvalEnvelopeSha256, recoveryId,
issuedAt, expiresAt, macSha256
```

All GUIDs are lowercase `D` format. All SHA-256 values are 64 lowercase hexadecimal
characters. The approval lifetime is positive and no greater than exactly 86,400 seconds;
the approval must already be issued and not yet expired when both the CLI and SQL boundary
check it.

## Live production acceptance still required

Repository tests do not replace live validation. Before production acceptance, verify the
procedure compiles on the target SQL Server/Azure SQL SKU; operator direct-table denial plus
procedure execution; runtime denial; trigger caller/ownership-chain behavior; auditor
four-table SELECT-only access; concurrent same/different RecoveryId calls; same-dispatch
conflict; recovery-evidence insert rollback; approval expiry during lock wait;
deadlock/timeout/retry and unknown-outcome handling; full backup/restore; provider-side
reconciliation; protected-environment reviewer/no-bypass and secret custody; and Linux,
Kubernetes/CSI, and external evidence-custody races.

Current status: `repository/local contract passed; live production acceptance pending`.

The replay tuple remains frozen: Transport `openai-transport/v8`, Handler
`semantic-kernel-json/v10`, SHA-256
`bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`.

## Runtime SQL permission gate

Authorized apply creates a non-pooled connection with application name
`CodingAgent.LlmTokenReservationRecovery`. After the connection opens, and before the
mutation command is created, the current operator identity must pass
`SqlServerLlmTokenReservationRecoveryPermissionValidator`.

The exact database effective-role allowlist is `public` plus
`coding_agent_llm_token_reservation_operator`. On editions supporting SERVER scans, the
server-role allowlist is exactly `public`. Engine editions `1/2/3/4/8` require capability
`1`; Azure SQL Database edition `5` requires capability `0`. Unknown, null, or inconsistent
capabilities fail closed, as do execution-context differences between
`ORIGINAL_LOGIN()`/`SUSER_SNAME()` or `USER_NAME()`/`CURRENT_USER`.

The 60-second validation command has exactly nine result sets: identity, database roles,
server roles, permission manifest, USER impersonation, LOGIN impersonation, metadata
visibility, unexpected executable `agent` procedure inventory, and elevated server
permissions. The executable-procedure inventory is generated dynamically from
`sys.procedures`; the reviewed release procedure is the only allowed executable procedure.
Broad database/schema mutation, DDL, DML, EXECUTE, metadata visibility, impersonation,
elevated server permission, and protected table/column permissions are rejected.

A determined violation becomes `policy_error: OperatorPermissionContractViolation` with
exit code 5. An inconclusive connection, SQL, timeout, engine, or result-protocol state
becomes `database_error: OperatorPermissionValidationIndeterminate` with exit code 6. No
connection string, query text, credential, or raw SQL message is emitted.

The reviewed procedure must return exactly one result set and one row with exactly these
columns and CLR types: `WasApplied`/`bool`, `RecoveryId`/`Guid`, and
`AppliedAt`/`DateTimeOffset`. Additional rows/result sets, schema or type drift, nulls,
recovery-id mismatch, and a default timestamp fail closed.


## Round 162 corrected publication verification

The published help text is part of the reviewed production payload. It must explicitly state that apply requires a canonical `github-protected-workflow/v1` publisher attestation, that `local/v1` is never authorized, that only `CODING_AGENT_LLM_TOKEN_RESERVATION_RECOVERY_CONNECTION_STRING` supplies the apply connection, and that evidence is published only after the database result has been validated. The help path is side-effect free: it does not read environment variables or create a database instance.

The corrected repository/local artifact contains `48 files`, `24 dependency libraries`, and `13,041,930 bytes`. Its entrypoint SHA-256 is `d71f337411086840366cc0ca7eebafe6ba39d54c4468460a7d81653629619503`; canonical help SHA-256 is `f0b1247c540ee11dfe7012161426e67b92fc47a7fa875ddaff2e71cc7aae9b70`. Initial tree identities, stable no-follow reads, dependency closure, and a final complete-tree confirmation are all required before a new validation report may be created.

A successful local isolation report is not permission to apply. Production still requires the protected publication attestation chain, an independently verified digest-pinned Docker image, a fresh apply-time HMAC publisher attestation, the dedicated SQL operator identity, live SQL/Kubernetes tests, and immutable reconciliation evidence. Current status remains `repository/local contract passed; live production acceptance pending`.
