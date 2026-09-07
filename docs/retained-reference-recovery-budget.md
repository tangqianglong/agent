# Retained-reference SQL recovery and invocation budget

`SqlServerRetainedGitReferenceStore` snapshots `AgentCommitRetentionOptions.CommandTimeoutSeconds` at construction and validates the existing startup range, 1..300 seconds. The same value still configures each SqlCommand. An additional **single cooperative invocation deadline** covers connection opening, SQL commands/result reads, retry backoff and all attempts for all seven public operations. It is not restarted by a deadlock. Validation order at each public entrypoint is unchanged.

Cancellation remains authoritative: a pre-canceled caller does not start work; later caller cancellation preserves the original token and outranks a simultaneous deadline or late receipt/cleanup error. An internal deadline raises the existing store-unavailable exception with an explicit reconciliation requirement. The implementation awaits the owned attempt including reader/command/connection cleanup. It does not race a detached Task or claim a hard wall-clock return bound when a dependency ignores cancellation or disposal stalls.

## Exactly which failures retry

The local policy recognizes only `RetainedGitReferenceStoreUnavailableException` with an **immediate** `SqlException.Number == 1205`, the shape produced by this store's existing core. It keeps the shared policy's four-attempt limit, exponential backoff, jitter and `commit-retention-reaper` telemetry. It does not change the shared detector for other stores. Timeout -2, connection failures, integrity errors, text that looks like 1205, nested wrappers and raw SQL exceptions are not new retry signals. Exhaustion retains the last domain failure unless cancellation/deadline has won.

## Durable retry authority, not a rollback assumption

The unchanged procedures in `sql-server-schema.sql` have different transaction boundaries:

- Registration uses an explicit transaction, an immutable definition and exact replay validation, including workspace identity. Every retry keeps that exact definition. An unknown transport outcome is not retried here.
- Ready-list and health are read-only calls; retry preserves their original inputs.
- Claim and retry/complete/manual transitions use retention ID, **the same expected revision**, and status predicates. The core closes over these immutable inputs; retry never refreshes the revision, generates a new ID or replays Git work.
- Claim's UPDATE and subsequent receipt SELECT have no explicit encompassing transaction. A mutation may have committed before receipt failure. Repeating the same CAS may then yield null or false. That remains a conservative conflict, **not fabricated success and not evidence of rollback**. Transition procedures have the same conservative replay rule. A 1205 failure of a later statement does not prove all earlier autocommitted statements were undone.

The reaper's existing dispatch-recovery, revision fences, claim-receipt admission, lease and Git object-ID CAS remain unchanged. Live SQL races and crash/receipt-loss recovery still require production-environment acceptance.

## Repository evidence and limits

Regression tests invoke all seven actual public methods against a loopback peer that accepts genuine SqlClient PRELOGIN and stalls. Encryption stays enabled; certificate trust bypass is disabled. Managed SqlClient error fixtures exercise wrapped 1205, exhaustion and negative error shapes; typed CAS models exercise a possible committed mutation followed by failed receipt. Those fixtures are **not** a live SQL deadlock or commit proof. Cooperative deadline/cleanup tests verify no late result admission and no detached owned operation.

Official sources reviewed: Microsoft SQL Server error1205, BEGIN TRANSACTION, and SqlClient CommandTimeout/OpenAsync documentation. Snapshots and hashes are retained in the classified Round425 security-and-research directory; no third-party implementation is copied.

Windows TLS24 remains unresolved; the Node candidate is not connected to the main API. Overall status: **repository/local contract NOT passed; live production acceptance pending**.
