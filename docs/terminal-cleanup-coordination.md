# Terminal cleanup coordination

Status: **repository/local contract NOT passed; live production acceptance pending**.

`TerminalCleanupCoordinator` is an internal managed lifecycle primitive. Its first
terminal notification or explicit disposal request schedules exactly one cleanup
attempt on the default task scheduler. All requests share the same completion
Task, including requests made reentrantly by the cleanup callback. It neither
restarts a worker nor retries a request or a partly completed cleanup.

## Owner obligations

- Mark initialization **settled** on both success and failure. This barrier must
  cover field publication and initialization I/O, not only the constructor: a
  child may exit while the parent is still writing the initial frame.
- The cleanup callback must stop admission of new operations and await pipe
  readers, cancellation notification, active users and the owned child exit
  before releasing streams, semaphores, the cancellation source and Process.
- Do not await the shared cleanup Task from inside its own callback. A reentrant
  notification may request the Task, but self-waiting would deadlock.
- A caller may bound or cancel its **wait**, not the shared cleanup. An owner
  whose foreign content ignores cancellation must remain visibly unclean until
  that content settles. Timeout is not successful resource disposal.

Callback exceptions are observed for unattended cleanup, retained on the shared
faulted Task and not logged as raw text. A canceled callback is failed cleanup,
not successful disposal. There is no finalizer or thread/process-tree sandbox.
Scheduling delay and uncooperative user code do not acquire a false cleanup SLA.

## Candidate use and verification scope

The archive-only Node HTTP candidate links this exact source file. Terminal
worker failure and explicit Dispose use the same coordinator. Kill-before-cancel
ordering is preserved; automatic cleanup cannot release initialization-write
resources or active content streams. The default candidate build still excludes
fault-fixture entry points and retains its existing runtime/worker admission.

The regression uses a real reviewed child, without networking: idle exit, eight
blocked request streams plus four queued operations, concurrent disposal,
malformed initialization, and repeated owned-child exits without forced GC.
The unchanged-handler baseline and fixed candidate use identical canary source.
These are lifecycle observations, **not TLS wire or production acceptance**.

The main API has not adopted this candidate. Existing Windows TLS failures,
native dependency admission, packaging/signing and live acceptance remain open.
No issuer supplementation, TLS downgrade, system certificate-store mutation,
new Skip or Replay tuple change is authorized by this primitive.
