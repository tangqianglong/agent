# Git worktree custody cleanup contract

Status: `productionAccepted=false`.

**repository/local contract passed; live production acceptance pending**

## Ownership and failure behavior

The custody lease holds Git's index transaction and a prepared HEAD transaction.
It closes/aborts those transactions when releasing custody. The public lease
interface and source mutation fencing rules are unchanged.

Cleanup success now requires successful completion of the existing bounded
process-stop/drain routine and a successful lock-absence observation. A process exiting does not prove its lock
was removed, particularly after forced termination.

- Every started guard verifies its own lock after stopping, including failed
  acquisition, HEAD release before reference publication, and final disposal.
- Verification still runs when process stopping fails. Both failures are retained.
- Final disposal attempts the other guard even when the first guard fails.
- Failed acquisition retains the acquisition error and cleanup error together.
  Cancellation keeps its cancellation token and category; source mutation lease
  loss keeps fencing priority. Other double failures surface as custody unavailable.
- Concurrent/repeated disposal callers join the same completion task and observe
  the same success or failure. A later disposal cannot turn failed cleanup green.
- No application cleanup path deletes a Git lock. An existing lock may belong to
  another process, and residue is kept for recovery evidence.

## Filesystem observations

`GitCustodyCleanup` uses attribute probes, not `File.Exists`, to distinguish a
missing leaf from a denied or unavailable path. Files, directories and reparse
points at the lock pathname all fail the absence postcondition.

Ancestors are checked from root toward leaf and must remain ordinary directories.
A missing parent, non-directory parent, link/junction parent, permission failure,
I/O failure or invalid namespace is not accepted as proof of cleanup. Parents are
checked again after the missing-leaf observation. These are conservative managed
filesystem observations, not an atomic handle-based defense against an adversary
continuously swapping the entire filesystem namespace. Deployment must still
isolate repository storage and maintain mutation authority.

## Operator recovery

Treat custody cleanup failure as an unsafe repository state, not as permission to
retry mutation or delete `.git/*.lock` automatically. Preserve the failure chain,
Git process status and repository identity; stop new mutations under the existing
fencing/quarantine policy. An authorized operator must establish process termination
and lock ownership in the actual deployment before deciding a recovery action.
The agent does not infer ownership from a lock's filename or age.

## Verification and outstanding acceptance

Local fault tests cover existing namespace entries, denied/unavailable observations,
parent disappearance/redirection, stop/verify double failures and acquisition/cleanup
double failures. Real Git tests cover killed HEAD/index guards, residual lock
preservation, cleanup of the surviving guard, failed HEAD acquisition after index
acquisition, and ordinary release/reacquire/concurrent disposal behavior.

The local test host uses Git for Windows. Linux process-tree termination, deployment
filesystem permissions, remote mutation fencing and crash recovery still require
live acceptance. GitHub, Azure, Kubernetes, SQL, OIDC, Sigstore and GHCR production
acceptance are not established by these local tests.

Acquisition-time diagnostic reads now share the existing acquisition cancellation
and timeout token. An exited parent is not proof that an inherited stderr pipe has
closed: diagnostics cannot extend acquisition indefinitely. Cancelling the wait
does not claim to cancel the underlying reader; normal failure cleanup still owns
the process and observes late task failures.

Output draining fails closed for read faults, cancelled reads and drain deadlines.
It retains all stdout/stderr failures plus any earlier graceful-stop failure,
instead of discarding a reader exception or hiding the original stop failure.
Real Git fault-injection tests verify final disposal fails while both guards still
clean their locks and repeated disposal returns the same failed task.

Shutdown stdin now has one owner on an isolated synchronous cleanup worker. The
existing five-second graceful-stop deadline starts before write/flush/close and is
shared with process exit; it is not restarted after stdin finishes. On timeout or
stdin failure the process owner attempts forced termination, then joins stdin and
stdout/stderr completion under the bounded drain deadline. Write/flush and close
failures are retained, not treated as successful EOF. No caller-side synchronous
close is performed by the guard's disposal path.

Cleanup capacity is reserved **before** each guard process is started. There are
at most 256 outstanding stdin cleanup owners per agent process (normally two per acquired
worktree lease). Exhaustion rejects acquisition before launching another guard;
partial acquisition still cleans the already-created guard. This is a conservative
admission bound, not a waiting queue. A timed-out stdin worker retains its slot
until its actual close operation terminates: returning from `WaitAsync` never
pretends the worker has stopped or makes room for unbounded abandoned workers.
If worker dispatch itself fails, the failure is retained and the slot stays
reserved because stdin has not been closed; there is no caller-side close or retry.
Repeated dispatch failures therefore reduce capacity and eventually reject new
acquisitions rather than allowing unbounded unclosed input owners.
This fixed internal bound must be considered in production concurrency sizing.
The slot bounds input ownership, not all OS processes: a process can still be
exiting under its separate stop contract after its input has finished closing.

Cancellation skips not-yet-started abort/flush work but still attempts close/EOF
on the same owner. A blocked OS write cannot be forcibly cancelled by cancelling
the wait; a worker can outlive failed cleanup while consuming its slot. Failure
remains authoritative even if force-kill succeeds, and residual Git locks remain
untouched. Real Git fault-injection tests block each synchronous stdin phase and
verify that force-kill is reachable while stdin is blocked, custody becomes lost,
disposal retains the failure and the other guard is still stopped. Lock state is
sampled only after stdin completion and stderr EOF: Git may clean its own lock
while pipes are closing, even after the launcher has exited. Any lock remaining
at that point must be preserved byte-for-byte through lease disposal. Separate
killed-guard tests continue to require a real residual HEAD/index lock and verify
that the agent never deletes it. A transient lock is not assumed to be permanent.

Active custody now supervises both stdout and stderr tasks for both guards. After
HEAD responds `prepare: ok`, exactly one continuous stdout reader takes over from
the readiness reader; the two never read concurrently. Faulted or cancelled read
tasks fail closed even if the OS process is still alive and its lock still exists.
A successfully completed reader is not itself a fault; ordinary EOF during a
normal stop must not create a spurious loss.

Each reader has its own failure observer, so it does not wait for another pipe to
finish before signalling custody loss. The callback takes no lease operation gate
and checks that its guard is still attached and the lease still active. Retired
HEAD generations cannot invalidate a newly reacquired guard through late callback
notifications. Runtime scheduling is not a hard real-time guarantee: acquisition
and operation boundaries also inspect current task status without waiting, and
the existing 250ms monitor provides a separate check. Reader failure is checked
before detaching HEAD for reference publication, not only during final disposal.

The original failure is retained for later inactive-lease errors; task aggregates
retain all observed read faults, and cancellation is handled separately because
cancelled tasks have no Exception aggregate. Normal bounded disposal still joins
reader observers and both guards, preserves read/cleanup failures, and never deletes
locks. Real Git task-fault injection tests cover all four streams, cancellation,
monitor-independent operation checks, notification while the gate is held, and
retired-guard generation isolation. Test injection is not proof of OS pipe failure
handling on every platform.

Platform/live process-tree, inherited-pipe and resource-exhaustion acceptance remain
open. No complete process-I/O or live production acceptance is claimed by this change.

Reference: the installed Git `git-update-ref` manual documents automatic transaction
abort when a session ends without commit and lock release on prepared transaction
abort. The installed first-party manual and its SHA-256 are retained in the Round 338
research evidence; remote GitHub document retrieval failed TLS in this local run.

The Round 339 research snapshot of GitHub Actions runner's first-party
`ProcessInvoker.cs` also treats process exit and stream completion as separate
signals, with a bounded post-exit wait. That snapshot is a comparison reference,
not a claim to match its latest release or a reason to copy its cleanup policy.
The downloaded file hash and retrieval results are retained in the classified
research archive. A separate .NET runtime source retrieval failed TLS.

The Round 340 first-party .NET v10.0.0 source snapshots of `Process.cs` and
`StreamWriter.cs` are retained with SHA-256 in the classified research archive.
They show the accessed-stdin ownership check in `Process.Close` and synchronous
flush on `StreamWriter` disposal. The implementation captures `StandardInput`
once at process start and supplies its own bounded cleanup owner. These are
pinned tag snapshots, not a claim to reference the newest runtime patch.

Round341 retains a SHA-256 verified first-party .NET v10.0.0 `Task.cs` snapshot:
`Task.Exception` only supplies an aggregate for faulted tasks, while `IsCanceled`
is a separate terminal state. This is a pinned source reference, not a claim about
the newest runtime patch. All generated research and verification evidence is in
the classified archive, not the source workspace.
