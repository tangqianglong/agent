# Docker admission evidence expiry at use

## Contract

`DockerDaemonRuntimeOperationAdmissionGate` now checks the current monotonic
`Stopwatch` timestamp against the cached decision's expiry whenever the private
shared `CanUse` predicate is invoked. Both Cached and Fresh requests must satisfy
this validity check as well as their existing request-ordering predicate. The
one-second lifetime and its probe-completion origin are unchanged.

This covers the cached fast path, the locked shared-probe selection path, and
consumption after awaiting a shared probe. Expired positive **or negative**
evidence is rejected for reuse and the existing loop requests another probe.
Refreshing does not authorize execution before new acceptable evidence arrives;
refresh failure remains a denial, never a stale-success fallback.

## Failure reproduced

Probe completion is timestamped before transition logging and publication. A
synchronous logger may delay publication beyond the lifetime. Previously, an
initiating request's earlier requested-at timestamp could still authorize that
expired result. With Fresh requests, followers starting after the first physical
completion already re-probed, but this did not protect the initiating request.
An expired negative result could also deny recovery without re-probing.

The frozen test suite on pristine parent production produced 9 Failed / 7 Passed.
The identical frozen suite passed all 16 cases after the repair.
It uses the existing probe and logger interfaces, holds publication for at least
one second of measured monotonic elapsed time, and independently holds the
refresh. It tests Cached/Fresh, 24 concurrent waiters, caller cancellation,
negative-to-positive recovery, failed refresh, and existing healthy-cache,
sequential-Fresh, pre-cancelled-entry and logging-failure controls. Raw observations
include physical probe counts and returned decisions, not just task timing.

## Preserved boundaries

- No new clock abstraction, wall-clock conversion, TTL extension or retry machinery.
- The internal four-argument request-ordering predicate is unchanged.
- Single-flight ownership, suppressed caller execution context, and gate-owned
  uncancellable physical probing are unchanged. A caller only cancels its wait.
- Logging exceptions still produce a bounded-reason fail-closed decision; this
  repair neither bypasses logs nor includes private exception messages.
- No Replay tuple, NuGet direct/transitive audit, Gate or deployment-policy changes.

## Limits and acceptance

The check enforces expiry at gate consumption, not at a later actual Docker
operation. Scheduling after the check, daemon identity continuity, and execution
outside this gate are separate boundaries. An indefinitely blocked probe or
logging callback may still delay uncancelled callers indefinitely; the tests bound
and release their own callbacks but do not prove arbitrary callbacks terminate.
The real-time tests leave timing margin and verify measured elapsed time; they do
not constitute exhaustive scheduling or live Docker/Kubernetes acceptance.

Official `dotnet/runtime` v10.0.0 `MemoryCache.cs` was consulted for the general
pattern of checking expiration when consuming a cache entry. Its wall-clock
implementation was not adopted: this gate retains its existing monotonic clock.
This pinned reference is not evidence of the latest or deployed runtime.

Scoped conclusion is conditional on the recorded local tests and Gates:
**repository/local contract passed; live production acceptance pending**.
Overall production acceptance remains pending; this document does not override
unresolved repository contracts or claim live acceptance.
