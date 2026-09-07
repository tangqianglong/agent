# Retained-reference deletion claim authority

The reaper must bind a deletion claim to the candidate that it requested before
reading a Job, creating a service scope, acquiring a repository lock, invoking Git,
or writing retry/completion/manual-recovery state from that receipt. A matching
Job checkpoint for another returned definition does not authorize substituting it.

## Admission contract

- All twelve immutable definition fields must equal the original candidate by value.
- The candidate must be Pending or DeletionDispatched with non-negative counters
  that can advance without overflow. The returned status must be DeletionDispatched;
  revision and attempt count must each advance by exactly one.
- A claim clears LastFailureCode, has no terminal timestamps, and has matching
  UpdatedAt/DispatchedAt. Its recovery interval equals the interval captured for
  this invocation.
- Claim SQL anchors timestamps in SYSUTCDATETIME. Do not compare its absolute
  timestamps to the worker clock. Database clock skew is not an identity failure.
- After awaiting a claim, original caller cancellation wins over a late receipt,
  including a null compare-and-swap result. An uncancelled null remains a conflict.

A rejected receipt raises the existing integrity exception outside the reaper's
receipt-based reconciliation catch. The sweep records integrity-error and continues
its bounded fair cursor. It must not mark the untrusted identity as ManualRecovery
or synthesize rollback: the SQL claim may already have committed. The durable
dispatch ledger and later recovery remain responsible for that outcome.

## Preserved boundaries

The SQL procedures, SQL store, DB-clock readiness, immutable approval checks,
repository safety validation, mutation lease, compare-and-delete OID check,
post-deletion reconciliation, retries, telemetry labels and Replay tuple are unchanged.
No new operation identity, force delete, local-wall-clock deadline or global retry
rule is introduced. Git object-ID comparison protects a ref value; it does not
replace the application-level binding of a deletion request to its claimed record.

## Verification and remaining acceptance

Same-source tests execute the actual SweepAsync/ReconcileAsync path with typed
store, Job, lock and Git probes. They cover every immutable field, a self-consistent
replacement Job/branch (including a future expiry), state/counter/timestamp drift,
late cancellation, valid pending/recovery claims under database clock skew, null
conflicts, and continuing after a corrupt first candidate. Negative probes assert
zero Job/lock/Git access and zero downstream durable transitions.

These are local contract tests, not real SQL transactions or live Git deletion tests.
They do not resolve the outstanding Windows TLS failures or prove GitHub/Azure/
Kubernetes/SQL/OIDC/Sigstore/GHCR production admission. The independent SQL claim
query and external process boundaries still require live acceptance.

References (captured with verified HTTPS in the classified Round424 research packet):
Microsoft SQL Server OUTPUT-clause documentation; official git/git v2.51.0
Documentation/git-update-ref.adoc and builtin/update-ref.c. No third-party code copied.

Stage: repository/local contract NOT passed; live production acceptance pending.
