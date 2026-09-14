# SQL conversation queue timer context isolation

## Contract and repair

The production SQL conversation payload admission gate owns a timer for each
still-waiting operation. Its timeout callback must not inherit the scheduling
request's ambient `AsyncLocal` values, `Activity.Current`, or
`Thread.CurrentPrincipal`. A static callback with explicit state does not by
itself prevent timer execution-context capture.

`ConversationPayloadAdmissionGate` now creates its queue timer inside a short,
synchronous `ExecutionContext.SuppressFlow()` scope. If flow is already
suppressed by the caller, it does not acquire or undo suppression. The owned
scope is disposed even when timer construction throws. No `await`, caller wait
continuation, or timer arming is moved inside that scope. The timer callback,
state object, disabled initial due time, and one-shot period are unchanged.
This follows the repository's existing readiness deadline scheduling pattern
in `AgentReadinessCoordinator.ReadinessDeadline.Start`.

Suppression controls propagation; it does **not** erase synchronous ambient
state. Custom `TimeProvider.CreateTimer` code still sees the caller's current
values while executing synchronously. Providers that explicitly bypass or
undo suppression are outside this contract. The waiting request and its own
continuations can still legitimately retain request context. This is not a
claim of general request-memory, GC, RSS, tracing, or identity isolation.

## Existing queue contracts preserved

- Strict FIFO, weighted byte ownership, queue capacity, and lease idempotence.
- Monotonic deadline checks, early callback rearming, and expiration before
  SQL connection opening. A stale callback cannot revoke a granted lease.
- Original cancellation token and original construction/arming/rearming error
  identity. A false timer `Change` retains the existing fixed failure message.
- Completion and timer/registration cleanup outside the gate lock; timer
  disposal errors cannot mask a granted lease or a primary failure.
- Current SQL statements, local/tenant partitioning, writer ordering, payload
  validation, idempotency, configuration, and fail-closed behavior.

There is no new production dependency, test seam, public endpoint, schema,
metric, timeout budget, or worker. This does not implement job lease expiry,
revocation, fencing, token wiring, or postcommit read-reservation repair.
The Replay tuple remains:

```text
openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec
```

## Frozen executable regression

`SqlServerConversationQueueContextTests` contains 44 cases, all executed from
the integration-test project without a SQL server or filesystem fixtures:

| Family | Cases | Coverage |
| --- | ---: | --- |
| Actual System timer | 2 | Real callback snapshots with normal and already-suppressed callers |
| Queue lifecycle | 16 | Timeout, grant, cancel, early rearm, throwing/false rearm, stale callback, FIFO |
| Initialization failures | 6 | Throwing creation, throwing/false initial arm, exact primary error and caller restoration |
| SQL store admission | 12 | Read, add, idempotent add; local/tenant owners; no SQL open on queue expiry |
| No-timer controls | 8 | Fast path, full queue, precancellation, invalid weight |

Every family covers both normal and already-suppressed callers. Request
canaries are placed in AsyncLocal, Activity and a synthetic principal, then
restored by the fixture. Deterministic timer callbacks execute on an unsafe
ThreadPool work item under only the context actually captured at creation.
A separate provider delegates to the real `TimeProvider.System` timer and
records the actual callback context; it does not simulate that callback.

With the production source still at the parent revision, the frozen tests
reported **18 Failed / 26 Passed**. The normal-flow real System timer test
observed all three request canaries in its callback and failed the absence
assertion. The other 17 regressions reached the unsuppressed-creation assertion
after their lifecycle, error, or no-SQL-open checks; they are not 17 separate
real-timer leak observations. The 18 already-suppressed cases and 8 no-timer
controls passed. The identical test bytes and identities then reported
**44 Passed** after the production repair, with zero freeze revisions or .NET
compilation failures.

These local tests verify callback context, caller flow ownership, cleanup,
capacity recovery and SQL admission without opening SQL. They are not live
SQL, cloud, release-workflow, or deployment acceptance. The five-second test
observation bound is not a production timeout change. Inherited regression,
Gate and audit results are recorded separately in the round evidence.

## Acceptance boundary

For this repair's fully validated round scope only:
`repository/local contract passed; live production acceptance pending`.

Overall repository and live environment acceptance remain unresolved:
`repository/local contract NOT passed; live production acceptance pending`.
Historical unrelated failures, skipped live tests, dependency advisory-feed
freshness and GitHub runner/account availability are not fixed or attested by
this repair. No external source was adopted; the attempted official Microsoft
web lookups returned no usable content during this round.
