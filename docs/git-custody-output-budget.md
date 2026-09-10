# Git custody continuous output budget

Status: `productionAccepted=false`. This is a scoped local contract, not overall
repository or live production acceptance.

## Resource and ownership contract

Each continuous stdout/stderr reader for a Git custody guard accepts at most
1,048,576 UTF-16 code units over that reader's lifetime. The existing diagnostic
head/tail retention remains8192characters. Retained text being bounded does not
itself bound how much output a producer can make the reader process.

At the limit, a one-character decoded probe distinguishes EOF from overflow. Each
read request is capped by remaining budget plus that probe, even if the pool rented
an oversized array. The underlying StreamReader may prefetch encoded bytes; this
is not a byte-exact OS-pipe, whole-process, time, or RSS bound. Each stream and each
newly acquired guard has its own budget; this is not a global lease-wide quota.

Overflow throws an IOException with a fixed, payload-free message. The existing
acquisition health checks, ongoing custody failure observers and output-drain fault
aggregation handle that failure. The reader does not convert overflow into a
successful truncated result or continue draining an unlimited producer. Guard
stop/abort, deadlines, lock verification, ownership fencing and lock-file retention
are not replaced. The process owner still owns termination and cleanup; no instant
termination guarantee follows just from faulting a reader.

The full physical char rental is explicitly erased before Return, on EOF, overflow,
I/O/disposal failure and a throwing Return path. A pool's optional clear-on-return
behavior is not relied upon. The caller neither writes after Return nor retries a
throwing pool. Allocation failure returns no unowned array. Normal diagnostic
strings and StreamReader-owned buffers are outside this scratch-erasure contract;
this is not whole-process secret erasure. Existing read/Return exception precedence
is unchanged if a custom faulty pool itself throws during another failure.

The private production wrapper still defaults to ArrayPool<char>.Shared. The
8192-character HEAD readiness parser from Round600, Git environment, index and HEAD
transaction commands, Replay tuple, timeouts and public APIs are unchanged.

## Regression scope

Before repair, a reversible extraction/injected-pool seam preserved the original
private reader body. Frozen42tests produced14passes and28failures:11transfer-budget
or failure-propagation assertions and17full-rental-erasure assertions. At pool
Return entry,41observations were nonzero, including18with synthetic marker text.
These are synthetic local memory receipts, not observed external data disclosure.

The unchanged test source covers exact transfer boundaries, ASCII and multibyte
UTF-8, oversized rentals, head/tail retention, early consumption stop, full-array
cleanup, throwing pools, original read failure identity, and wiring into existing
health/observer/drain helpers. Existing unchanged real-local-Git tests separately
cover normal transactions, failed acquisition, killed guards and residual locks.
Neither kind of test is live output-flood child-process or production acceptance.

## Primary references

Microsoft ArrayPool.Return documents conditional clearing when a pool stores a
returned array; explicit CryptographicOperations.ZeroMemory erases owned storage
before returning it. Certificate-verified bounded HTTPS hashes and normalized
phrase checks are in the classified round evidence; source bodies are not retained.
The repository's ProcessRunner already has a hard output-transfer limit and explicit
scratch erasure; this closes the corresponding omission in custody-specific readers
without changing ProcessRunner or using its short-lived-process budget for Git guards.
