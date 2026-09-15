# Safe file read-completion cancellation

`SafeFileAccess` is used by bounded file reads and workspace copies. Its asynchronous
helpers must not assume that a supplied `Stream` implements cancellation. A stream
can complete a read normally after the caller has cancelled its token.

## Contract

- `ReadBytesWithinLimitAsync` checks the caller token before each read and immediately
  after a successful read completion, before accepting EOF, returning an oversize
  `null`, or appending the completed chunk to the private result buffer.
- `CopyStreamWithinLimitsAsync` retains its pre-read check and also checks immediately
  after a successful read completion, before accepting EOF, evaluating the excess
  result, or calling the destination for that chunk.
- An already-cancelled token is rejected before the first stream read. When a normally
  completed read observes cancellation at the new checkpoint, the helpers throw
  `OperationCanceledException` with that caller token. Cancellation at that checkpoint
  takes precedence over the completed read's EOF or excess result.
- Earlier copied chunks are **not rolled back**. A cancelled copy must be treated as
  unsuccessful even if its destination contains an already accepted prefix.
- Existing per-file/remaining-copy bounds, positive one-byte detection probes,
  excess-before-write rejection, source/destination ownership, and entire pooled
  rental erasure remain unchanged. No stream length or seek support is required.
- Exceptions thrown by the awaited read/write itself still propagate; this change
  does not replace them with a later cancellation check. Public path/handle/link
  admission, final opened-file validation and read-lock release are unchanged.

## Regression evidence

The tests use the existing internal helper entry points, with pristine parent
production as the RED baseline. Synthetic nonseekable streams deliberately ignore
cancellation. They exercise both inline completion and a manually released pending
asynchronous read; there are no sleep-based races or new filesystem fixtures.

Coverage includes cancellation on first/later data, empty/prefix EOF, and excess;
pre-cancelled tokens; uncancelled empty/short/exact-boundary reads; excess rejection
without writing the excess chunk; source/destination errors; caller-owned stream
lifetime; and cancellation during an already accepted write. Ten-second waits are
finite fixture escape bounds, not performance or native I/O guarantees.

## Limits of this repair

Cancellation is cooperative. There is still a race between a check and the next
operation, and cancellation after the final check can coincide with a successful
return. This is not an atomic cancellation/side-effect transaction, cancellation of
blocked native I/O, a rollback mechanism, a bound on native read-ahead, or proof of
Windows filesystem race resistance. No global `AgentOptions` custody, Replay,
lease/fencing, release policy, or live infrastructure acceptance is changed.

Scoped conclusion, after local verification:
`repository/local contract passed; live production acceptance pending`.

The overall Agent remains:
`repository/local contract NOT passed; live production acceptance pending`.
