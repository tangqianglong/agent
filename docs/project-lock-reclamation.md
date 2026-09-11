# Process-local project lock reclamation

`ProjectLockProvider` now retains a key only while an acquisition or lease refers to it.
Previously every distinct historical project identity kept a semaphore in the registry
for the lifetime of the singleton, even after all leases were released.

## Lifetime contract

- Path and explicit source identity calculation are unchanged. Repository root discovery
  runs outside the registry lock; a slow Git callback does not stall unrelated keys.
- Admission records a reference under the registry lock before waiting on the semaphore.
  A cancelled wait releases that reference without releasing an unowned semaphore permit.
- A lease's first disposal releases its permit and reference. Repeated/concurrent disposal
  is idempotent; ownership probes on a released lease still fail closed.
- Holders, queued waiters and in-flight acquisitions keep one shared entry alive. Last
  reference removal and new admission are serialized, preventing two live gates for the
  same normalized key. The semaphore is disposed only after its final user has exited.
- A cancelled token observed during registry admission does not create an idle entry.
  This is cooperative cancellation, not forcible interruption of a Git dependency.

There is no new bound on simultaneously active identities, waiter count or overall
concurrency. This removes historical-key retention, not all possible memory growth.
The dictionary may retain capacity from its peak active cardinality; zero retained
entries is not a claim of zero process memory usage.
This provider remains process-local; it is not cross-process coordination and does not
replace the SQL Server source lease or its production configuration requirements.
No source identity normalization, public interface, distributed lease, dependencies,
Replay tuple, or existing fail-closed ownership checks changed.

## Verification

Failure-first tests cover both identity modes, historical-key drain, independent keys,
pre-cancelled callers, cancelled waiters, three-way handoff, stale and concurrent double
disposal, repeated contention and cancellation/release races. Git resolution controls
verify late cancellation and unrelated-key progress. Tests create no source directories
or project files. Existing alias/mode/lease compatibility tests remain in the regression
selection. Local tests do not prove scheduler fairness or live distributed acceptance.

Implementation reference: Microsoft documents that `SemaphoreSlim.Dispose` must not
run concurrently with other semaphore operations. Reference accounting covers each
pending `WaitAsync` until it completes and each returned lease until its first release.

- https://learn.microsoft.com/en-us/dotnet/api/system.threading.semaphoreslim?view=net-10.0

Scoped status: repository/local contract passed; live production acceptance pending.
Full production acceptance also requires the unresolved repository checks and live
GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR/provider validations.
