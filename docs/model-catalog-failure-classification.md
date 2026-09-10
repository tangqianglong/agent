# Model catalog failure classification

`GET /api/models` distinguishes dependency unavailability from cancellation of
its HTTP caller. The endpoint does not turn all exceptions into a successful
response or a retryable dependency failure.

## Failure boundary

- `TimeoutException`, including the catalog's soft-cancellation and hard-settlement
  deadlines, returns the existing **503** ProblemDetails, not a generic 500.
- `OperationCanceledException` (including `TaskCanceledException`) returns that
  same 503 only when the action's caller token is **not** cancellation-requested.
  A canceled dependency token alone is not evidence that the HTTP caller aborted.
- When the caller token is cancellation-requested, cancellation exceptions escape
  unchanged, without the controller's dependency-warning log or its 503 response.
  The controller does not manufacture a 499 response; the host/transport owns the
  final handling of an aborted HTTP request.
- Existing `HttpRequestException`, `InvalidOperationException`,
  `InvalidDataException`, and `JsonException` mappings remain 503. These and
  `TimeoutException` remain dependency errors even if the caller token also
  happens to be canceled. This is a typed exception boundary, not a blanket
  `!cancellationToken.IsCancellationRequested` suppression of all failures.
- Exceptions outside this allowlist continue to propagate to the host's normal
  exception handler. Unexpected programming faults are not disguised as 503.

The caller-token state is checked when the exception filter runs. This does not
prove causal attribution if caller and dependency cancellation happen together,
and does not retroactively cancel an already completed response.

## Public response and operational behavior

The existing Chinese title/detail, status, MVC correlation-id extension,
`application/problem+json`, non-cacheable response and security headers are
unchanged. Public responses do not include provider exception messages or
credentials. Existing warning logging for dependency failures retains the
original exception for operators; this change is **not** a logging-redaction
feature. Restrict access to operational logs.

No automatic retry, `Retry-After` policy, timeout/grace setting, authentication
rule, HTTP client or catalog implementation is changed. In particular:

- A hard deadline does not evict a still-running physical catalog refresh.
  Further requests remain single-flight rather than multiplying provider calls.
- A caller abandoning its wait does not cancel the catalog-owned shared refresh.
- Once the physical refresh settles, subsequent requests can recover and the
  ordinary successful-result cache still applies.
- The exact Replay tuple and existing fail-closed transport/credential contracts
  remain unchanged.

## Repository verification boundary

`ModelsFailureClassificationTests` covers the error allowlist, same-exception
caller cancellation (early and in-flight), unrelated canceled tokens, unexpected
error propagation, and public response non-disclosure/correlation/security.

Focused in-memory TestServer cases execute real MVC, exception middleware,
production correlation/security middleware and the actual model catalog with
terminal synthetic HTTP handlers. They exercise cooperative cancellation,
noncooperative hard deadlines, retained single-flight, recovery/cache, and actual
shared-refresh caller cancellation. They use no sockets or live provider. A
separate full-Program smoke test uses the established integration factory and its
owned scratch-directory/disposal lifecycle with a synthetic dependency timeout.
Neither fixture proves live networking, provider reliability or deployment
acceptance. Selected tests are not evidence that the entire repository is green.

Microsoft's ASP.NET Core error-handling guidance includes an explicit
`TimeoutException`-to-503 example and warns against exposing sensitive error
information. The implementation here applies that distinction only to the model
catalog action, not as a global exception-handler override. Reference inspected
on 2026-09-10 through normal TLS:

`https://learn.microsoft.com/en-us/aspnet/core/fundamentals/error-handling?view=aspnetcore-10.0`

Overall acceptance remains: **repository/local contract NOT passed; live
production acceptance pending** until the separately recorded repository
failures and required real-environment acceptance are resolved.
