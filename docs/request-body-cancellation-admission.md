# Request-body cancellation admission

`RequestBodyLimitMiddleware` checks `HttpContext.RequestAborted` immediately before
both downstream delegate calls: the bodyless path and the successful buffered-body
pre-read path. If cancellation is already observable at that boundary, it throws
`OperationCanceledException` carrying that token instead of admitting the endpoint.
Passing a token to `ReadAsync` alone is insufficient: a custom stream can complete
successfully with EOF after cancellation, without throwing.

## Preserved contracts

- The check is an admission decision, not an end-to-end request deadline. Cancellation
  racing after the check cannot atomically revoke an endpoint invocation or undo its
  side effects. Endpoints and downstream operations must still observe cancellation.
- A noncooperative in-flight read is still awaited. Cancellation does not cause an
  early return, premature pooled-buffer reuse, or unowned background body reads.
  This change does not bound a stream that never settles.
- On unwind, every rented buffer is erased before return, the host-owned original
  request body is restored without disposal, and framework spill files are disposed.
- The original content-encoding, declared/streamed size, malformed framing and
  minimum-data-rate rules remain intact. No new cancellation status, response body
  or rejection metric is synthesized. The 408 transport rejection intentionally
  still writes using `CancellationToken.None`.
- Only transport pre-read failures are classified as 400/408/413; downstream failures
  keep their existing propagation. There is no new post-endpoint cancellation check.
- No dependency, public signature, transport limit, Replay tuple or other middleware
  is changed. This is not browser/SSE/response-budget/request-deadline functionality.

## Regression coverage and limits

`RequestBodyCancellationAdmissionTests` covers pre-cancelled bodyless requests,
cancellation during body detection, synchronous/asynchronous successful EOF after
cancellation, empty/in-memory/exact-memory-threshold/spilled/exact-limit bodies,
noncooperative pending-read ownership, original token propagation, erasure and spill
cleanup. Uncancelled requests remain replayable, and cancellation after endpoint
admission does not turn successful endpoint completion into a synthetic failure.

The frozen 23 tests first ran against the original source: 7 passed and 16 failed,
all at the explicit cancelled-downstream-admission assertion. The repair is limited
to the two cancellation checks above. See the classified local Round596 evidence
for same-test GREEN, related regressions, Gates and publication receipts.

The official `dotnet/aspnetcore` `v10.0.0` source at
`src/Http/WebUtilities/src/FileBufferingReadStream.cs` was inspected as a primary
implementation reference; local runtime tests, not that historical tag alone,
establish the behavior in this checkout. The source receipt records verified HTTPS
and the inspected body hash, without retaining another source copy.

This targeted repository contract does not establish live Kestrel disconnect behavior,
full-suite success or production acceptance. Overall unresolved repository failures
remain tracked separately: **repository/local contract NOT passed; live production
acceptance pending**.
