# Command-approval expiry recovery budget

The SQL expiry store now uses `AgentCommandApprovalExpiry:CommandTimeoutSeconds` (1..60,
existing default 15) as **one cooperative whole-call budget** for each list or expire/requeue
invocation. Constructor validation matches startup validation and snapshots the configured
value. Existing per-command driver timeouts remain in place. A sweep can contain many calls;
this is not a total sweep deadline.

## Restore only the intended deadlock retry

The existing SQL core converts SqlClient failures into domain exceptions. The shared retry
policy recognizes only a directly thrown `SqlException`, so its original use around the expiry
core did not retry the wrapped deadlock failures. The expiry store now owns a policy with the
same default attempt/delay/jitter limits and a narrow detector: an immediate
`CommandApprovalExpiryUnavailableException.InnerException` must be a `SqlException` whose
`Number` is exactly 1205. A successful retry returns the original result; exhaustion preserves
the final domain failure. Existing retry telemetry retains its component and cardinality.

No message parsing, arbitrary inner-exception traversal, general exception unwrapping or
change to the global retry policy is made. Other SQL numbers, timeout/disconnect errors,
integrity/conflict failures and cancellation do not authorize retry. Microsoft documents
1205 as a transaction chosen as a deadlock victim and rolled back. This does not turn other
uncertain failures into rollback evidence.

## One owned operation, one cancellation budget

The timer is created outside the retry policy. Connection open, execution, reads, result-set
validation, attempt cleanup and retry backoff receive the same linked token. The wrapper
awaits the real policy and core rather than racing or detaching SQL work. Providers that delay
cancellation or disposal can still exceed the configured wall-clock budget. After cleanup,
a late result cannot escape cancellation observed at the completion boundary. Original caller
cancellation wins over the internal timer and cleanup failure; internal expiry maps to the
existing unavailable exception. This is cooperative cancellation, not forced termination.

The list cursor, page size and immutable expiry candidate are reused unchanged by retries.
SQL procedures, parameter binding, transaction/idempotency rules, cursor ordering and receipt
validation are unchanged. A transition might have committed before a timeout or disconnect;
no timeout-triggered replay is added, and no new OperationId or execution identity is created.
The existing durable reaper must reconcile from its SQL authority on a later sweep. A timeout
does not establish that an approval remains pending or that a job was not requeued.

## Verification boundary

The regression suite exercises the real public SQL methods against local TCP peers that
accept actual TDS PRELOGIN and then stall, with TLS verification still enabled. These peers
never claim a successful SQL login. It also exercises the production private retry/deadline
wrapper with managed SqlClient error fixtures, immutable candidate identity, exact retry
classification, four-attempt exhaustion, caller cancellation, shared-token lifetime and
awaited delayed cleanup. These fixtures are not real SQL deadlock victims or committed SQL
transactions. Live deadlock/requeue/idempotent receipt and SQL cleanup timing acceptance remain
required. The existing Windows TLS failures and external production admission are not solved
by this change.

Official references: Microsoft.Data.SqlClient CommandTimeout/OpenAsync and SQL Server error
1205; default-verified HTTPS captures and URLs are in the Round423 research archive.

**repository/local contract NOT passed; live production acceptance pending**
