# Central operator revocation lookup deadline

`AgentCommandApprovalOperator.QueryTimeoutSeconds` (1–30 seconds, default 5)
now supplies one cooperative cancellation budget for the SQL revocation source.
The source constructor independently enforces the same bounds as startup.

## Boundary

- The budget starts before the serialization semaphore wait, not after admission.
- A single linked token covers the queue, SQL connection open, command and all
  result reads. The existing SQL command timeout remains enabled as well.
- Successful gate admission and query completion recheck cancellation; accepted
  ledger publication also checks before advancing the rollback high-watermark.
- Deadline cancellation without caller cancellation is source-unavailable:
  existing authentication/controller handling returns 503, and readiness is
  Unhealthy. It never becomes a credential rejection (401) or an allow result.
- Caller cancellation takes precedence when observed, and is surfaced with the
  original caller token even if SqlClient reports an internal token.
- Only a caller that acquired the semaphore releases it. The real query and its
  resource disposal remain awaited. No task is detached or raced with a separate
  timeout-return task; no retry, cache, parallel query or stale fallback is added.

This is cooperative cancellation, **not an absolute wall-clock guarantee**.
Driver cleanup, scheduling or uncooperative I/O can delay completion. Cancellation
observations are not atomic with return/publication, nor a transaction with a
subsequent decision-store operation. Do not infer that an already committed
operator decision was rolled back. The gate remains held until query cleanup
settles, preserving serial rollback detection rather than admitting overlapping
queries after a cosmetic timeout.

## Regression coverage

`OperatorRevocationDeadlineTests` includes 15 cases: invalid/valid timeout bounds,
one/eight queued waiters, pre-entry and queued caller cancellation, actual
middleware/health/grant fail-closed paths, and real SqlClient waiting on a local
TCP peer that accepts and verifies a TDS PRELOGIN header but sends no response.
The latter measures deadline and caller cancellation, then consecutive timed-out
opens to verify gate recovery and a fresh per-call budget. Test cleanup closes
local peers and awaits the owned tasks before disposing their sources.

The loopback peer has no SQL server, TLS session or credentials for a real system.
Tests use an ephemeral loopback port, isolated test-only login values, disabled
pooling/retry, and retained encryption/certificate verification. They do **not**
constitute live SQL/TLS/OIDC acceptance. Existing real-SQL skipped tests remain.

## Disposal lifecycle regression — unresolved (2026-09-10, round581)

`OperatorRevocationDisposalTests` adds six fresh-process probes. Current production
still disposes its serialization semaphore immediately, even when admitted calls
are using or waiting on it. On unchanged production, four probes fail:

- Real SqlClient stalled at local TDS PRELOGIN: disposal during caller cancellation
  or the query deadline replaces the intended exception with
  `ObjectDisposedException` from semaphore release.
- One/eight queued calls: after disposal the controlled holder cannot release the
  semaphore; queue accounting remains one/eight at probe exit. The probe does not
  claim an unbounded-time observation of every waiter's eventual state.

Idle disposal and repeated invalid/pre-canceled input controls pass. Every probe
is an owned fresh process that the parent awaits/reaps, containing the broken
queue lifecycle rather than leaving outstanding tasks in the main test host.
Only synthetic loopback PRELOGIN is used; no SQL server or real authority is
accessed. The normal cold-telemetry entry point gains an explicit test-only probe
route; no production initialization or transport replacement is introduced.

The intended safety requirement is to close new admission without destroying a
gate still owned by existing calls, reject queued query dispatch after closure,
preserve actual query/cancellation cleanup, and dispose resources after quiescence.
Successful authority publication must also remain fail-closed across disposal.
**The production fix was blocked by execution policy and was not applied.** These
are deliberately failing regression tests, not green acceptance evidence. They
must not be skipped, weakened or treated as a completed lifecycle repair. No
alternate path/tool implementation was attempted after the denial.

## References

- Microsoft.Data.SqlClient `SqlCommand.CommandTimeout`: network-read budget is
  associated with command execution and individual read invocations, not a total
  source-call deadline.
- Microsoft.Data.SqlClient `SqlConnection.OpenAsync(CancellationToken)`: connection
  establishment has a distinct cancellation boundary.

- The pinned .NET v10.0.0 `SemaphoreSlim` implementation documents disposal as
  requiring other operations to have completed, and clears async waiter links.
  Normal-TLS retrieval of the primary source was recorded alongside current
  runtime probe evidence. This is explanatory reference, not runtime attestation:
  `https://raw.githubusercontent.com/dotnet/runtime/v10.0.0/src/libraries/System.Private.CoreLib/src/System/Threading/SemaphoreSlim.cs`.

Official reference snapshots and round-specific verification evidence are kept
under the classified generated archive, not inside the source repository.

Overall acceptance remains: **repository/local contract NOT passed; live
production acceptance pending**. The latest historical full .NET run has 20 TLS
failures and 532 NotExecuted tests, separate from the four new local disposal
regression failures. No full-suite rerun or production repair occurred here. The
independent Node candidate remains unadopted; live acceptance is incomplete.
