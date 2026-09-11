# LLM execution budget scope lifetime

`AgentExecutionBudget` is an in-process call-admission budget. Its ambient state
flows into captured execution contexts and child tasks. Ending the owning run
must close that shared state, not merely clear one caller's ambient slot.

## Contract

- `BeginRun` installs a distinct run identity, limit, count, and parent-state
  reference. The existing nonpositive-limit clamp to one is retained.
- Consume, close, and snapshot are synchronized by one short per-state lock, with
  no asynchronous work or external callbacks inside the critical section.
- A closed state rejects **new admission** with `ObjectDisposedException`, even
  when it was already exhausted. A live exhausted state still throws
  `AgentBudgetExceededException`. Counts increment only on admission and never
  transiently exceed the configured limit.
- Captured closed states retain their existing snapshot identity/count. Neither
  consume nor snapshot silently turns them into the no-scope/unbudgeted mode.
- Disposal always closes its own state. It restores the ambient slot only if
  that context still points to that state; out-of-order ancestor disposal must
  not overwrite the current independent run. Explicit restoration skips closed
  ancestors. An ancestor closed concurrently after the restoration check still
  rejects admission; observing it in a snapshot does not reopen it.
- Closure is shared across contexts, while ambient restoration is context-local.
  Repeated disposal in another context can still restore that context's slot.
  It cannot overwrite an unrelated later run.
- A nested run has its own identity and budget, not hierarchical cancellation.
  An explicit independent child run can remain live when its parent closes.
  Existing no-scope calls remain no-ops for compatibility.

## Client behavior and recovery boundary

The unchanged `SemanticKernelJsonClient` consumes this budget before provider
submission. In the durable path, admission also precedes `AuthorizeDispatchAsync`.
The new real-client tests use the actual budget and client with an in-memory
journal/provider fixture. A task released only after scope closure must cause
zero chat submissions and zero dispatch authorizations, with retry counts zero
and three. Healthy live-scope controls still dispatch once.

Routing and operation-creation work may precede budget admission; this contract
is **not** a guarantee of zero preparatory work. Legacy failure handling wraps
the lifecycle exception in its existing `InvalidOperationException`; the durable
path surfaces `ObjectDisposedException`. Neither path was changed here.

This is not a distributed fence, remote cancellation, provider rollback, durable
recovery proof, or protection against code intentionally starting a new scope or
suppressing context flow. A call admitted before closure may still submit or
finish afterwards; closure does not cancel it. Owners must continue to join or
cancel their work and use the existing durable recovery protocol. Do not retry
an indeterminate remote operation merely because a local scope has ended.

## Verification

The new tests exercise explicit captured-context replay, gated inherited tasks,
normal/out-of-order/cross-context/repeated disposal, skipped closed ancestors,
independent child runs, clamped/no-scope compatibility, parallel live admission,
closed/exhausted precedence, and bounded concurrent consume/close races. Race
tests assert accounting and rejection after closure without prescribing which
pre-closure contenders win. A separate real-client matrix covers both client
paths, closed/live controls, and retry limits. No existing test is changed.

The first test build exposed one missing namespace import; that compile-only
correction is recorded separately. Behavioral RED uses the corrected frozen
44-case test set against unchanged production: 27 failures and 17 passes. The
same test bytes must pass after repair. Related regression retains all prior
2,726 names/outcomes/project assignments and includes existing budget/client
suites. Release build, whitespace, nine unchanged repository Gates, and the
cached-assets NuGet direct/transitive vulnerability audit remain required.
Cached audit success does not attest freshness of the advisory feed.

Reference basis: pinned .NET runtime `v10.0.0` source for `AsyncLocal.cs` and
`ExecutionContext.cs`; the round evidence records HTTPS retrieval, timestamps,
hashes, and bounded excerpts. No upstream implementation was copied.

Scoped acceptance after validation only:
`repository/local contract passed; live production acceptance pending`.
Historical repository failures and all live acceptance requirements remain open;
this change does not establish overall production readiness.
