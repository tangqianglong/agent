# Detached command cleanup execution context

`ProcessRunner` and `DurableCommandExecutor` isolate the asynchronous cleanup lifecycle
from the command caller's ambient execution context. Cleanup can physically continue
after its logical deadline or after a verified command receipt has been returned.
Request `AsyncLocal` values, current activity, logging scopes and the durable execution
lease must not automatically flow into that background work.

## Implementation and unchanged ownership

- A synchronous wrapper checks whether flow is already suppressed. Otherwise it uses
  `ExecutionContext.SuppressFlow()` only while starting the existing async core, and
  restores flow before returning the task. No `await` crosses `AsyncFlowControl`.
- The boundary covers cleanup dispatch and asynchronous deadline, cancellation and
  settlement continuations. Suppressing only the initial `Task.Run` would leave late
  lifecycle continuations able to reenter the completed caller's execution context.
- User cleanup still runs through the existing `Task.Run`; no additional task layer
  and no inline user-cleanup invocation are introduced. Already-suppressed callers
  remain suppressed; other callers retain their own ambient context and flow state.
- Suppression prevents asynchronous propagation; it does not clear context in code
  that completes synchronously on the calling thread. It does not scrub explicit
  closure/dispatcher references, erase memory, or prove garbage collection.
- Logical timeout, cleanup outcomes, admission limits, cancellation and exception
  observation remain unchanged. A retained cleanup task or cancellation callback
  still owns the admission slot and token until **both** settle. Late exceptions are
  observed and cannot rewrite the returned result.
- Verified receipts remain authoritative: cleanup failure or saturation never causes
  redispatch. Process termination remains fail-closed. No receipt identity, operation
  input, environment fingerprint, authorization or Replay contract changes.
- Cleanup implementations must use their explicit arguments and owned state, not
  depend on a request's ambient logging scope, activity or durable lease. Detached
  cleanup retains the existing bounded outcome metrics rather than inheriting request
  correlation implicitly.

## Regression boundary

`CommandCleanupExecutionContextTests.cs` exercises the public durable executor with
an in-memory verified receipt and the real process runner with a short-lived owned
child. Each path covers successful/faulted cleanup, already-suppressed caller controls,
logical timeout with a retained physical task or cancellation callback, late failures,
capacity recovery and token disposal. Ambient snapshots include a synthetic request
canary, activity, logging scope, and the actual durable lease accessor where applicable.

A separate case returns a bare pending task from cleanup and completes it inline on a
controlled release thread after logical command completion. A thread-local observation
window counts `AsyncLocal` restorations during that release, isolating late settlement
from unrelated command-completion context unwinding. It does not claim to observe
all scheduling paths; no GC/weak-reference assertion is claimed.
All waits and callback holds have fixture watchdog bounds and release in `finally`.
The process fixture uses the existing no-window runner, creates no fixture files, and
does not target user processes. No real Docker/SQL/provider service is needed.

These are selected repository/local tests, not full-suite or live production acceptance.
Outstanding unrelated failures must remain visible in the authoritative validation record.
Replay remains exactly:

```text
openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec
```

## Primary reference

Microsoft .NET API documentation: `ExecutionContext.SuppressFlow` (net10.0), read
2026-09-10. It documents suppressing execution-context flow across asynchronous
threads and restoring it through the returned `AsyncFlowControl`.

```text
https://learn.microsoft.com/en-us/dotnet/api/system.threading.executioncontext.suppressflow?view=net-10.0
```
