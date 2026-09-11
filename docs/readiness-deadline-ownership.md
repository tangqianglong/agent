# Readiness deadline ownership

The production readiness coordinator owns one one-shot `ITimer` per aggregate flight. Finishing a health check early releases that timer; it no longer leaves a `Task.Delay` timer alive until the full configured deadline. No readiness option, endpoint disclosure allowlist, or Replay identity changes.

## Ownership and admission

- Timer construction suppresses execution-context flow, matching the former delay boundary; request AsyncLocals are not captured by the timer. Caller flow suppression and the physical runner's existing context behavior remain intact.
- Timer callbacks only complete an asynchronous-continuation task. They do not run health checks, cancellation callbacks, logging, or timer disposal.
- Timer disposal runs on an isolated thread-pool task, including the synchronous portion of `DisposeAsync`. Its first task is retained and joined, with no disposal retry.
- A fresh, physically settled report can reach callers already admitted to that flight without waiting for a blocked timer provider. Once settlement closes that flight to new waiters, subsequent callers fail closed while cleanup is pending. They do not receive the previous Healthy report, and they cannot create another timer or aggregate.
- The slot reopens only after physical execution and its first runner-cancellation operation have actually settled, and timer cleanup has succeeded. Successful early completion does not cancel the runner's token merely to dispose a timer.
- Timer disposal failure retains the slot fail closed until restart. The critical log contains only the exception type, not its message or provider details. Restart is an operator recovery action, not an automatic retry.
- A noncooperative health check or cancellation callback still retains its execution slot. Application stopping permanently closes admission. Caller cancellation only releases that caller's waiter slot.

Normal cleanup can cause a short fail-closed response for a newly arriving probe between result publication and cleanup settlement; this intentionally prefers a transient unhealthy response over replaying stale health or allocating unbounded timers. The internal manual-task test seam creates no owned timer and preserves existing fault/cancellation behavior.

## Verification and limits

`ReadinessDeadlineOwnershipTests` exercises the production constructor with an instrumented `TimeProvider`/`ITimer`: repeated fast checks, Healthy/Degraded/Unhealthy results, synchronous/asynchronous runner failure, shared waiters, caller cancellation, application stopping, deadline expiry, blocking and throwing disposal, late callbacks, and recovery after cleanup is released. `ReadinessDeadlineExecutionContextTests` additionally verifies normal and already-suppressed callers without changing their flow or runner context. The existing readiness admission, cancellation-retention, metric-isolation, log-isolation, and endpoint suites remain unchanged.

The instrumented deadline provider allocates no system timers, and the new tests contact no external services. They establish the repository ownership/admission contract, not measured live-process RSS, scheduler latency, provider conformance, or cluster availability. `TimeProvider.CreateTimer` is still a synchronous provider boundary; this change does not promise to interrupt a provider blocked during timer construction. A provider that throws after secretly allocating an undisclosed timer cannot be cleaned up by the caller. A permanently blocked/failed dispose intentionally requires operator attention/restart instead of releasing an unproven resource slot.

Scoped conclusion after the recorded Gates pass: `repository/local contract passed; live production acceptance pending`.
Overall historical failures and real GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR/Docker/provider acceptance remain tracked separately; this change is not production acceptance.
