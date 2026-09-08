# SQL conversation payload queue deadline

Round536, 2026-09-08. This adds a finite queue residence policy on top of
round535's waiting-count limit. It is NOT a deadline for SQL execution or cleanup.

## Configuration and ownership

`AgentConversations:MaxPayloadQueueWaitMilliseconds` defaults to 30000. Only
1 through 120000 milliseconds are accepted. Zero does not disable the deadline;
invalid configuration fails startup. The store captures the value immutably and
rejects a gate with a different byte, queue-count, or deadline policy. The host
passes its injected `TimeProvider` to the gate. Existing constructor overloads
retain the finite default. These are policy defaults, not benchmark-derived sizes.

Immediately granted requests and queue-full rejections create no timer. An admitted
waiter records a monotonic timestamp. Its one-shot timer starts disabled, is owned
before it is armed, and is cleaned up on terminal completion. A synchronous caller
cancellation during registration cannot leave a new timer behind. Cancellation
registration disposal runs outside the gate lock because it may wait for a callback.

Both dispatch and timer callbacks check cancellation and elapsed queue time under
the same ownership lock. New admissions also dispatch/prune expired heads before
checking queue capacity. A delayed callback cannot permit expired work to acquire
bytes. An early callback re-arms the remaining time, rounded upward to milliseconds.
Timestamp checks use elapsed time rather than UTC, so UTC jumps do not move the
queue deadline. Strict FIFO/no-barging and count bounds remain; head-of-line
blocking is still possible until an earlier waiter is granted, canceled, or expired.

Timeout removes WAITING ownership only. It never releases executing bytes or
revokes a granted lease, even with a stale timer or later caller cancellation.
Exactly-once lease release and caller cancellation token identity are preserved.
Timer creation/arming failures roll back queue ownership and surface the original
infrastructure error. A false `Change` result faults the waiter rather than leaving
it stuck. Rearm errors do not escape timer callbacks. Timer-disposal errors are
suppressed so they cannot hide/leak an already granted lease or replace a primary
failure; registration disposal still runs. No automatic retry is added.

## HTTP classification

Only the distinct internal `ConversationPayloadAdmissionTimeoutException` is
translated by conversation GET and POST to a bounded static 503 ProblemDetails:

- Type: `urn:coding-agent:problem:conversation-payload-admission-timeout`
- Code: `conversation_payload_admission_timeout`
- `Retry-After: 5`, an advisory delay, not a recovery guarantee
- Canonical request correlation ID
- Static detail instructing clients to reuse their Idempotency-Key on a write retry

Expiration occurs before this operation opens SQL. Generic `TimeoutException`,
SQL persistence errors, ambiguous writes, caller cancellation, authorization,
validation, and idempotency conflicts are not reclassified by these catches.
Round535's separate queue-full response is unchanged.

## Local regression evidence

45 additive tests cover captured configuration/host validation, mismatched gate
policy, no fast-path/full-rejection timers, monotonic boundaries and UTC jumps,
delayed callbacks at each queue position, new-admission/release expiration checks,
early callback rearming and rearm failures, stale callbacks after grant, token
identity, timer initialization/cleanup errors, 32-iteration release/cancellation
races, and an actual System timer. Real SQL conversation memory is exercised with
a no-network sentinel for read/write/idempotent paths and actual TestServer routes.
The HTTP tests prove no SQL open occurs on queue timeout; they do not contact SQL.

With API/config scaffolding but no deadline enforcement or timeout route catches,
the final frozen fixture produced 27 failures and 18 controls; 255 inherited related
tests passed. Implementation passed all 300 related tests. Disabling ONLY the shared
expiration decision, while preserving the timers/count/cancellation/routes, produced
15 new failures and 30 controls; all 255 inherited tests still passed. Exact source
bytes were restored and all 300 passed again. The earlier 42-test preparation red
is retained; three additional timer-failure tests were added before freezing.
Verify-only format subsequently found 12 whitespace diagnostics in new fixture
object/dictionary initializers; the earlier whitespace-only preparation command
had made no change. Only those new-fixture layouts were formatted. Exact non-whitespace
bytes, quoted literals, and comments were verified unchanged. Original frozen and
failed-format receipts remain. Reconstructed pre-enforcement scaffold hashes matched
the original red inputs, then red/green/mutation/restored-green all reran with the
exact formatted fixture, preserving every test name/outcome and all inherited rows.
No inherited tests or exclusions changed. Final Gate and raw-outcome comparisons
are recorded separately in repository status and the classified evidence directory.

API behavior was checked against Microsoft's official TimeProvider.CreateTimer,
TimeProvider.GetElapsedTime, and CancellationTokenRegistration.Dispose references.
No upstream implementation or dependency was copied. Retrieval metadata is retained
in round536's classified local evidence; it is not production attestation.

## Boundaries and remaining acceptance

Timer delivery and task continuations depend on scheduling; this is not a hard
real-time upper bound on HTTP latency or instantaneous resource reclamation. An
already granted operation, hung provider disposal, or SQL transaction cleanup may
still hold its lease. There is no new SQL command/cleanup deadline, distributed
queue, fleet memory guarantee, total process RSS guarantee, or queue telemetry.
Request bodies, pre-admission cloning, timer context, and other allocations are
outside the payload-byte reservation contract. No deployed load sizing, actual
SQL fault recovery, or live infrastructure acceptance is claimed.

Replay identities, SQL statements, writers, transactions, read limits, dependency
lockfiles, and inherited fail-closed contracts remain unchanged. The separate denied
round533 postcommit read-reservation gap remains unfixed. Fourteen protected inherited
Unit failures and hosted/live blockers remain. Overall status:

**repository/local contract NOT passed; live production acceptance pending**
