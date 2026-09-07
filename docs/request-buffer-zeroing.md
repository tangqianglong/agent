# Sensitive request-buffer retirement

The bounded OpenAI request path now erases its exact owned byte arrays with
CryptographicOperations.ZeroMemory before returning their capacity to admission:

- After successful MemoryStream growth, clear the entire retired backing array after live
  bytes have moved to the replacement, before releasing the old capacity. This is serialized
  by the existing writer lock. The current array and source caller bytes are not cleared.
- On pre-transfer buffering failure, seal writes, clear the current full backing array, then
  dispose the stream and release its still-owned lease. Once lease ownership transfers to
  replacement content, that content is responsible for erasure instead; header-copy failure
  therefore follows replacement-content cleanup, not duplicate ownership.
- On replacement-content disposal, retain Round434's send/copy/owning-base-cleanup pins.
  Only the caller that detaches the settled lease clears the full original array, including
  bytes before/after the content segment, outside the lifetime lock and before lease release.
  Repeated Dispose does not cause early or duplicate erasure. Cancellation requests alone
  do not end a send/copy. Copy failure without disposal still retains bytes and supports retry.

## Verification

Round435 adds46 actual handler/budget/content cases. Byte-identical Round434 production
failed44 and passed2. Identical test source is used for the fixed phase; fixed outcomes are
recorded in the classified TRX and verification summary. Tests retain exact backing-array
references (reflection only to inspect the actual private MemoryStream, no production seam),
seed unused capacity, and check retired arrays immediately after growth. They cover known,
unknown and under-declared lengths; three successive growths; live send and sync/async or
parallel-copy disposal; send/copy/source faults and cancellation; body-limit and capacity-growth
rejection including swallowed errors; throwing source cleanup; ordinary empty/offset content;
retry; and a throwing/reentrant release observer that must already see zero bytes. Two
pre-dispatch controls prove rejected/cancelled requests do not allocate or mutate source data.
All gated tasks are released/observed and waiters drained during fixture cleanup.

Pinned dotnet/runtime v10.0.0 MemoryStream and CryptographicOperations source and verified
HTTPS retrieval metadata are retained as design references, not latest-runtime claims.

## Boundaries

This erases only arrays owned by the bounded request path. It does not erase source/caller,
SDK, HttpContent cached buffering or other heap copies, support arbitrary hostile MemoryStream
subclasses, guarantee every nonvirtual cached-buffer/Dispose interleaving, or protect against
process termination. Externally retained read streams must not outlive the disposed content's
ownership contract. Work during the actual handler send remains pinned; noncooperative work
can hold bytes/capacity indefinitely and is not forcibly aborted. No universal heap-erasure or
atomic request-mutation/network-dispatch claim is made.

NuGet direct/transitive audit, strict lockfiles, existing failures/skips and denied native-load/
catalog boundaries remain intact. Replay is unchanged:
`openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`.
Overall: **repository/local contract NOT passed; live production acceptance pending**.
