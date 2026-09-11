# Model catalog endpoint diagnostic isolation

`GET /api/models` must keep its established dependency-unavailability response when a diagnostic
sink or logging filter throws. Operational logging is best effort here, not the durable audit
journal and not a prerequisite for returning the already-classified **503** ProblemDetails.

## Exact boundary

Only the existing warning emission in `ModelsController` is isolated. The dependency operation,
typed exception filter and response construction remain outside that inner diagnostic catch.
The same HTTP/data/JSON/invalid-operation/timeout exceptions still map to 503. An internal
cancellation maps to 503 only when the caller was not canceled at the exception filter.
Caller cancellation exceptions still escape unchanged without logging. Non-cancellation typed
failures keep their existing mapping even with a canceled caller. Unexpected source exceptions
still propagate to the host; successful catalog results remain unchanged.

A logging exception, including an unrelated cancellation exception, cannot substitute its failure
or token for the classified dependency result. There is no logging retry, recursive error log,
provider retry, fallback model, manufactured success, or automatic change to cancellation policy.
Healthy loggers still receive the same Warning, event ID, message template and original exception.
Original exception details remain in operational logs: this is **not** a logging-redaction feature.
Logging outages can lose diagnostics; this boundary does not attest log delivery or sink health,
and does not bound a sink that blocks forever rather than throwing.

Public title/detail/status, correlation extension and header, problem+json content type,
non-cacheable response and security headers are unchanged. Diagnostic/provider exception canaries
must not appear in the public response. Model catalog selection, refresh ownership, UTC cache
clock/TTL, transport, credentials, single-flight, manager/lease logic and Replay are not changed.

## Failure-first verification

The 37 frozen `ModelsDiagnosticIsolationTests` cases ran on byte-identical original production:
26 failed and 11 controls passed. The same tests passed after isolating the single warning.
No frozen or existing test was rewritten or excluded. Failures reproduced real MVC 500 responses
instead of 503, real LoggerFactory sink aggregation/filter failures, and diagnostic cancellation
escaping from an unrelated token. Controls show these loggers actually throw outside the boundary.

The cases cover the full existing dependency allowlist, healthy structured fanout, exact caller
cancellation identity, unexpected source failures, successful result identity, canceled-caller
typed mapping, concurrent requests without diagnostic retry, and actual catalog HTTP/payload
failures. Cooperative and noncooperative in-memory refreshes exercise the real deadline path;
an outstanding physical refresh remains single-flight after a hard deadline. Each owned handler
is explicitly released and awaited during teardown. The existing endpoint/classification suites
also remain in broader validation, alongside every inherited selected test and platform skip.

Tests use real LoggerFactory and MVC TestServer with production correlation/security response
components, terminal synthetic HTTP handlers and no sockets, provider access, SQL, Git fixtures
or new filesystem fixtures/cleanup. Focused MVC does not prove full-Program authentication or
live deployment acceptance. Existing selected tests include broader independent coverage, not a
claim that all repository tests are green. Release/format/Gates and direct/transitive NuGet audit
remain required; cached assets do not independently attest vulnerability-feed freshness.

## Primary references and acceptance

- [.NET runtime Logger at v10.0.0](https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/Microsoft.Extensions.Logging/src/Logger.cs)
  shows logger fanout, filter admission and throwing after collected provider errors. Real local
  LoggerFactory probes establish the behavior relevant to this runtime.
- [ASP.NET Core error handling](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/error-handling?view=aspnetcore-10.0)
  includes timeout-to-503 classification and warns against sensitive public error details.

Round652 retains bounded verified-HTTPS source hashes, including an initial incorrect source-marker
assumption and same-hash correction. No upstream source copy or latest-version claim is made.
The local executable failure/repair evidence is authoritative for this scoped change.

Scope after all checks: **repository/local contract passed; live production acceptance pending**.
Overall: **repository/local contract NOT passed; live production acceptance pending**.
