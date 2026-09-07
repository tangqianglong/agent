# Request send/copy reservation lifetime

The bounded OpenAI request replacement keeps its reservation until explicit content disposal,
completion of the owning base-content cleanup, settlement of the handler's downstream send, and
settlement of every serialization admitted through the overridden sync/async paths. The handler
pins the replacement before publishing it and before original-source cleanup; after that cleanup
it rechecks cancellation and disposal before dispatch. These checks do not make arbitrary
concurrent HttpRequestMessage mutation/disposal atomic with network dispatch.

Disposal closes admission before external cleanup. A repeated Dispose cannot mark the original
cleanup complete. Cancellation requests are not proof of physical completion. A downstream send
ending while a separately started copy is still writing does not release that copy's reservation.
Immutable request copies remain concurrent; success or failure of one does not end the others.
No await, stream operation, base cleanup, telemetry callback, or lease disposal executes under
the lifetime lock. Noncooperative operations can retain capacity indefinitely; there is no forced
abort or guaranteed eventual recovery claim.

Both serialization overrides preserve the exact original array segment. Async serialization
passes the actual supplied token directly to the destination array WriteAsync overload instead
of relying on ByteArrayContent's derived-type fallback. Pre-cancellation is checked before
entering the destination. Synchronous writes cannot be interrupted after entering external code.
Unlike response-copy failure handling, a request copy/send failure alone does not poison the
content or release its owned reservation: retry remains possible until explicit disposal.

## Evidence and scope

Round434 adds38 actual handler/budget/content cases. On byte-identical Round433 production,
34 failed and4 passed. The tests cover gated send and source cleanup, request/content disposal,
cached-body consumption under the actual send pin, send success/fault/cancel, send completion
before an independently active copy, synchronous/asynchronous and concurrent copies, actual
cancellation-token propagation, exact payload/headers and ordinary disposal/retry controls.
Baseline and fixed source are identical for these tests; authoritative fixed outcomes are in
the classified Round434 TRX and verification summary, not inferred from this design document.

The pinned .NET runtime v10.0.0 ByteArrayContent/HttpContent sources are design references,
not a claim about the latest runtime. The archive retains HTTPS retrieval metadata and hashes.
HttpContent nonvirtual cached-copy/buffering paths, externally retained ReadAsStream streams,
and caller-owned copies can bypass these serialization hooks; only work during the actual
handler send is covered by that send pin. This is not all-heap accounting, global request-array
erasure, coverage of every base buffering/Dispose race, or process-termination protection.
Request-array clearing and growth retirement remain separate, unimplemented work.

Replay tuple unchanged:
`openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`.
NuGet direct/transitive audit and fail-closed contracts remain required. Previously denied
catalog/native-load changes are not retried. Existing unit/TLS failures and live production
acceptance remain open: **repository/local contract NOT passed; live production acceptance pending**.
