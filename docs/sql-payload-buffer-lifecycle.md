# SQL payload scratch-buffer lifecycle

The SQL job and conversation streaming readers own one character rental and one
UTF-8 byte rental. `SqlPayloadReadBufferLease` gives their paired acquisition and
cleanup a single scope without changing the payload algorithms.

## Ownership and failure contract

- Validate the reader and existing limits before acquisition, as before. The
  existing overloads still select `ArrayPool<char>.Shared` and `ArrayPool<byte>.Shared`.
- If the first rent fails, nothing is returned. If the second rent fails, erase
  the whole character rental and attempt its return once. Preserve the original
  allocation exception even when that rollback return also throws.
- At every normal or exceptional exit after acquisition, erase the full physical
  character rental (both bytes of every UTF-16 code unit, including unused capacity)
  and the full byte rental before each return attempt.
- Attempt the byte cleanup even if character cleanup throws. Preserve the original
  character-cleanup exception when both fail; otherwise propagate the byte-cleanup
  exception. This retains the existing first-cleanup-failure precedence without
  allocating an exception-dispatch wrapper while handling a failure.
- No caller accesses an array after its return attempt. The lease guards repeated
  disposal; a faulty pool is not retried because its ownership transfer is unknown.
  A throwing pool cannot be forced to accept a rental.
- The supplied `TextReader` remains caller-owned. Scratch ownership remains in the
  reader scope until an outstanding asynchronous read completes or faults.

The readers previously relied on `Return(clearArray: true)`. The
[ArrayPool return contract](https://learn.microsoft.com/en-us/dotnet/api/system.buffers.arraypool-1.return?view=net-10.0)
only requires that optional clearing when the pool retains an array for reuse.
The lease instead calls
[CryptographicOperations.ZeroMemory](https://learn.microsoft.com/en-us/dotnet/api/system.security.cryptography.cryptographicoperations.zeromemory?view=net-10.0)
before transferring ownership, and retains `clearArray: true` as defense in depth.

## Regression evidence

`SqlPayloadBufferLifecycleTests` runs the real codecs with instrumented pools and
caller-owned readers. Its frozen 88-case matrix includes:

- Both codecs; empty, Unicode and multi-buffer success; byte-envelope rejection,
  malformed UTF-16, injected reader failure and cancellation of a pending read.
- Dropping and retaining pools, character-return failure, byte-return failure and
  simultaneous return failures. Oversized rentals are prefilled, and the entire
  physical array is sampled at entry to `Return`, before any optional pool clearing.
- First-rent and second-rent allocation failures, including a failing rollback.
- Conversation read-batch rejection, invalid-input admission, the job reader's
  existing no-rent pre-cancellation behavior, and the original Shared-pool overloads.

The unrepaired algorithms with reversible pool seams produced 79 expected lifecycle
failures and 9 controls passing. The unchanged test source and the same test IDs
then passed all 88 cases after repair. There were 154 zeroed full-rental observations
at return entry. Another 316 existing payload/snapshot/admission/queue tests passed
without edits. Synthetic exceptions are injected; no actual out-of-memory condition
or live SQL connection is required.

## Boundaries

The wire-byte limits, strict UTF-8 encoding, chunk sizes, conversation batch charging,
serialization behavior, existing overload signatures and Replay tuple are unchanged.
A cleanup failure may still supersede a read/validation/cancellation failure, as it
could in the previous `finally`; this change does not make failed reads successful.

This is scratch-buffer lifecycle evidence, not whole-process secret erasure, driver
buffer erasure, serializer allocation bounds, RSS proof or external exfiltration
proof. Returned strings and materialized payload bytes intentionally remain usable.
It does not attest real SQL behavior or any other live production acceptance gate.
