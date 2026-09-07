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

## References

- Microsoft.Data.SqlClient `SqlCommand.CommandTimeout`: network-read budget is
  associated with command execution and individual read invocations, not a total
  source-call deadline.
- Microsoft.Data.SqlClient `SqlConnection.OpenAsync(CancellationToken)`: connection
  establishment has a distinct cancellation boundary.

Official reference snapshots and round-specific verification evidence are kept
under the classified generated archive, not inside the source repository.

Overall acceptance remains: **repository/local contract NOT passed; live
production acceptance pending**. The previously observed 24 Windows TLS failures
and the unconnected Node candidate are not resolved by this change.
