# OpenAI response copy-buffer clearing

`OpenAIResponseBodyLimitContent` clears the complete rented byte array with
`CryptographicOperations.ZeroMemory` before returning it to its pool. The existing
`finally` owns this action on normal EOF, an over-limit response, read/write failure,
and cancellation. A buffer that was never rented is not returned. The return occurs
once, including when source cleanup fails; existing cleanup preserves the primary
copy exception.

The complete rental is cleared, not only the most recent read prefix or requested
64 KiB. A pool may provide a larger or already dirty array, and earlier reads can
leave bytes beyond the final read. Clearing happens before ownership is transferred;
no production code or test relies on reading the buffer after `Return`.

The existing constructor continues to select `ArrayPool<byte>.Shared`. An internal
constructor accepts a pool for deterministic tests. Its seam-only baseline preserves
the prior uncleared-return behavior; it is not an unmodified-source baseline. Tests
exercise actual content serialization with oversized dirty storage, synchronous and
asynchronous reads/writes, exact/empty/small bodies, byte-limit rejection, read and
write exceptions, caller cancellation, cleanup faults and pool-rent failure. They
also verify retained/released admission leases and the existing rejection of a
repeated read after failure.

This is a scratch-buffer confidentiality boundary, not an all-heap erasure guarantee.
Source buffers, response/SDK copies, managed strings, OS pages and process dumps are
outside scope. Abrupt termination may prevent `finally` execution. The provider byte
limit, payload/header behavior, admission policy, cancellation semantics and Replay
tuple are unchanged. No claim is made about arbitrary hostile pool implementations
or concurrent `Dispose` and serialization.

repository/local contract NOT passed; live production acceptance pending
