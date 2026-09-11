# Durable lease heartbeat diagnostics

## Safety boundary

`AgentJobManager.RunLeaseHeartbeatAsync` is shared by durable run and decision workers.
A renewal exception is an uncertain ownership outcome, never permission to keep using
the lease. Previously its error log preceded the Lost transition. A throwing logger
could fault the heartbeat without revoking execution, and a blocked logger could hold
both revocation and worker settlement indefinitely.

The manager now records the renewal exception locally, preserves the existing owner
and fencing-token check, and marks the matching lease lost, clears that lease, and
requests execution cancellation before admitting its error diagnostic. A result for
an already-replaced lease still does not revoke the newer owner. The diagnostic is
admitted from a finally block, including when cancellation callbacks throw; it does
not replace the authoritative cancellation/fencing outcome.

Renewed, Lost, CancellationRequested and unrecognized statuses keep their previous
semantics. Intentional heartbeat-stop cancellation is not classified as renewal
failure. Deferred source-integration cancellation behavior, snapshot formats, durable
fences, action-journal identities and the Replay tuple are unchanged.

## Bounded best-effort diagnostic delivery

One queued-or-running error callback is admitted per manager, shared by all its
run/decision heartbeats. Admission does not wait. `ThreadPool.UnsafeQueueUserWorkItem`
prevents the worker ExecutionContext from flowing into that callback. The callback
retains the original exception, job identifier and original structured log template.
Logger exceptions (including OperationCanceledException) are suppressed without
recursive diagnostics. Scheduling rejection drops the diagnostic, never executing
logging inline. The single slot is released only when the physical callback returns;
blocked logging therefore cannot create a growing queue of heartbeat diagnostics.

This is not durable audit delivery, a process-wide memory bound, or a lease-renewal
hard timeout. An exception can retain arbitrary state, and one blocked callback can
retain its manager/logger until it exits. Thread-pool starvation can delay logging.
Other manager logging, telemetry, provider I/O and CancellationToken callbacks remain
outside this repair. In particular, a blocking or throwing cancellation callback is
not made asynchronous by this change. No provider thread is forcibly terminated.

## Repository verification

Public StartAsync/CreateAsync/StopAsync tests inject synchronous IOException and
faulted-task OperationCanceledException with an uncancelled caller token, at the first
renewal or after a healthy renewal. Throwing, cancelling and blocked loggers cannot
prevent cancellation of the orchestrator token, retain worker settlement or permit
post-loss leased writes. Additional cases exercise three concurrent failed leases
sharing one blocked callback, worker ExecutionContext isolation, three non-renewed
status controls and healthy renewals followed by successful completion.

The tests reuse the existing in-memory durable lease fixture without changing it.
They do not establish live SQL provider conformance, distributed takeover timing,
or production acceptance. Test probes inspect retained cancellation-token state
rather than counting callbacks that a completed await could unregister.

Official .NET references used: ThreadPool.UnsafeQueueUserWorkItem (ExecutionContext
behavior) and CancellationTokenSource.Cancel (synchronous callback/exception behavior).
No upstream implementation was copied into this repository.

Scoped local verification cannot override known repository-wide failures. GitHub
hosted execution and live SQL/Azure/Kubernetes/OIDC/Sigstore/GHCR/provider acceptance
remain separately required.
