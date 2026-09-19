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

## Disposal lifecycle regression — closed (2026-09-19)

`OperatorRevocationDisposalTests` keeps six fresh-process probes for the lifecycle
race. The source now closes admission under a dedicated lifetime lock, counts every
call that crossed the public entry boundary, and defers `SemaphoreSlim.Dispose()`
until all admitted owners and queued callers have settled. A queued caller that
acquires the gate after closure releases it and fails with `ObjectDisposedException`
before entering SQL; an already admitted SQL operation keeps its original caller
cancellation or deadline semantics. Disposal remains synchronous, idempotent and
does not wait for, cancel or detach an owned query.

This closes the four former failures:

- Real SqlClient stalled at local TDS PRELOGIN now preserves caller cancellation or
  source-unavailable deadline instead of replacing it with a gate-disposal exception.
- One/eight queued calls drain after the current holder releases the gate, never
  cross the closed query-admission barrier, settle queue telemetry exactly once and
  allow the semaphore to be disposed only after quiescence.
- New calls after disposal fail before database access. Idle and repeated concurrent
  disposal dispose the gate immediately and safely.

Current post-repair evidence is 6/6 frozen probes passing, ten consecutive probe
rounds passing (60/60), and the broader operator-revocation selection passing
47 tests with one real-SQL configured test skipped. The skipped test is not counted
as live SQL acceptance. The probes still use only an ephemeral loopback PRELOGIN
peer and contain every operation in an awaited child process. No assertion, timeout,
fail-closed outcome or telemetry requirement was weakened.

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

The former generated archive was deleted by the user and is not restored or
referenced as current evidence. Current verification is represented by the repository
contracts and the bounded command results recorded in the delivery plan.

Overall acceptance remains: **repository/local contract passed; live production
acceptance pending**. The disposal repair and local regressions do not constitute
real SQL/TLS/OIDC, target Collector or production rollout acceptance.
