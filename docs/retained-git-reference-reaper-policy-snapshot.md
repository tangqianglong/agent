# Retained Git reference reaper: validated, immutable runtime policy

The reaper now captures a private immutable copy of the nine settings it consumes at construction:
`Enabled`, poll interval, batch/page sizes, base/maximum retry delay, maximum attempts, dispatch recovery delay and command timeout.
It validates **the copy**, including ranges and the page/batch, retry and dispatch/command relationships, before any provider I/O.
The numeric limits match the corresponding existing Host checks in `Program.cs`. Invalid direct construction fails even for a disabled instance; null options fail immediately.
The Host's environment/provider/connection-string validation remains unchanged and is still required.

## Why this boundary exists

Previously the reaper retained the caller's mutable `AgentCommitRetentionOptions` and reread it throughout each sweep. A post-validation setter, including one invoked from an awaited provider callback, could change deletion admission, expand a batch, shrink retry delay, raise an attempt ceiling, or extend a command/reconciliation timeout. Validated configuration was not a stable execution policy.
Now all those decisions use only the admitted copy, including the independent reconciliation timeout and hosted poll interval. The caller's object is not modified.
Reconfiguration requires constructing a new reaper (normally a controlled restart). Mutating a shared options object is not a supported live enable/disable switch. Host/caller cancellation remains the shutdown mechanism.

This is not an atomic configuration-version snapshot if the caller concurrently writes several fields **during construction**. The captured combination is nevertheless validated before admission. The fix does not freeze the separate job manager or health check, add provider hard preemption, alter durable receipts/CAS/lock/fencing contracts, or change retention definitions/SQL schema/Replay bytes.

## Executable evidence

The new partial integration fixture exercises the real public constructor and internal sweep/host lifecycle with existing in-memory job/ledger/Git collaborators; no physical repository reference is deleted.
57 failure-first cases cover invalid ranges/cross-fields with enabled and disabled options, null options, inclusive valid bounds, admission toggles, paging and multi-sweep continuation, raised/lowered attempt limits, provider-callback retry/recovery mutation, hosted polling, and command plus independent reconciliation deadlines. Physical asynchronous test operations are awaited during cleanup.
Against the prior implementation: **53 failed /4 passed**. Tests are frozen before repair; new GREEN results and inherited regression are recorded separately in the round evidence, not inferred here.
Existing startup/receipt/fairness/cancellation/diagnostic tests must remain unchanged. The NuGet direct/transitive vulnerability audit and Replay tuple are not weakened.

This scoped fix is not production acceptance. The pending lease-expiry tests and historical local failures are separate unresolved gaps; real GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR and provider acceptance remains pending.
