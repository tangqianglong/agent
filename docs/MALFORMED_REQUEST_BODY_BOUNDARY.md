# Malformed HTTP request-body error boundary

Updated: 2026-09-10 (round580; original boundary established in round526).

## Defect and scope

The application eagerly buffers request bodies before endpoint/model binding.
Previously, its explicit transport boundary handled 413 (size) and 408 (minimum
rate) but let a Kestrel `BadHttpRequestException(400)` escape into the generic
exception handler. Three actual local HTTP/1.1 connections demonstrated a **500**
response for malformed chunk sizes, chunk terminators and trailer headers.
Those malformed messages were not persisted, but the client error was classified
as a server error. This is a status/error-boundary fix, not a previously proven
request-smuggling, authorization-bypass or data-persistence exploit.

Only a 400 exception raised during transport pre-read is now translated to a
fixed `application/problem+json` response with `status=400`, title
`Malformed request body`, a fixed framing description, and the existing canonical
correlation ID. No parser message, private body, stack or exception object is
included. The response passes through existing correlation/security/cache headers.
The boundary records when pre-read/rewind has finished; downstream endpoint
exceptions are not silently claimed as transport parsing failures.

## Preserved contracts

- Never invoke the endpoint after a malformed-body pre-read failure.
- Rethrow the same exception if a response has already started.
- Preserve IO, cancellation, disposed-stream, 431 and 500 failure identity.
- Preserve pre-read 408/413 and encoding 415 behavior, encoding admission, server/body limits,
  memory threshold, scratch rental size and original-stream ownership.
- Always restore the original request stream and dispose framework-owned memory/
  spill buffers. Return fully cleared rentals, including dirty bytes from a read
  that throws; remove the owned temporary file without closing the host stream.
- Healthy bodies remain byte-identical, rewind to position zero and reach the
  endpoint exactly once. Empty, memory-buffered and spill-file paths are covered.
- No new application rejection-metric reason is admitted. The existing four-value
  allowlist is unchanged; normal HTTP status telemetry is the observation path
  for this 400. No new synchronous metric callback is introduced here.

This boundary does not promise a response after client disconnect/cancellation;
normal request-aborted handling is retained. It does not sanitize all Kestrel/
server logs, reinterpret malformed JSON model-binding errors, or extend local
HTTP/1.1 evidence to HTTP/2, HTTP/3, IIS, proxies or production deployment.

## Original round526 executable validation contract

The new fixture froze after one manually corrected EOF newline reported by the
verify-only formatter; the failed formatter receipt is retained. Frozen build
and verify-only format passed before red on unchanged production. No test edits
occurred after that freeze. Six red failures comprised three genuine wire 500s
and three direct pre-read exception escapes; fourteen healthy controls and 117
inherited related tests passed. Each wire case verifies no malformed message was
persisted and a healthy subsequent request succeeds. Direct cases assert stream,
file and buffer custody before checking the new response requirement.

Repeat the new fixture together with `HttpRequestBodyLimitTests`,
`RequestBodyBufferOwnershipTests`, `HttpTransportConnectionLimitTests`, and
`CorrelationIdMiddlewareTests`. These targets complement, not replace or expand,
the unchanged canonical local full selection. Production CI already runs the full
solution without that local filter; no workflow-selection change is introduced.
The repository status records final validation and inherited failures separately.

## Primary reference

The pinned ASP.NET Core v10.0.0 `ExceptionHandlerMiddlewareImpl` source defines
its default error status as 500 unless `StatusCodeSelector` overrides it:

`https://raw.githubusercontent.com/dotnet/aspnetcore/v10.0.0/src/Middleware/Diagnostics/src/ExceptionHandler/ExceptionHandlerMiddlewareImpl.cs`

Normal-TLS HTTPS retrieval succeeded; the web tool returned no usable content.
This is explanatory pinned source, not exact installed-runtime attestation.
The actual locally installed runtime and real Kestrel tests establish the defect.
No framework/package upgrade, certificate/protocol workaround or remote call was
needed by the regression tests; all wire traffic stays on local loopback.

## Round580: downstream 408/413 attribution

The original phase guard applied only to 400. After successfully reading and
rewinding a valid body, a downstream endpoint/dependency could still throw a
`BadHttpRequestException(408)` or `(413)` that this middleware swallowed. It
cleared the endpoint response, replaced its status/body, and recorded a false
`request-body-rate-timeout` or `streamed-too-large` rejection. This is a proven
error-attribution/response-preservation defect, not an established admission or
request-size bypass.

Both public 408/413 catch filters now require pre-read to be incomplete, matching
the existing 400 filter. Once the body is admitted, the original downstream
exception propagates unchanged without rewriting response state or recording a
body rejection. The private byte-counting exception can only originate from the
owned pre-read stream; its handling is unchanged. No byte/rate limit, metric reason,
server option, cancellation handling, disposal or Replay contract is changed.

The frozen regression matrix covers downstream 400/408/413 with empty, memory
and spill-file bodies and both started/unstarted responses. It checks exception
identity, status/content-type/header/body preservation, zero rejection events,
original-stream restoration and ownership, disposed framework buffers, removed
spill files and fully cleared pool returns. Expanded pre-read 408/413 controls
check sanitized ProblemDetails plus exactly one bounded reason measurement;
started pre-read 400/408/413 controls still propagate without rewriting or counting.
The metric observer records measurements, never throws assertions inside the
production-isolated callback, and uses execution-context ownership plus the
existing nonparallel metric-test collection.

On unchanged production, 6 regressions failed and 41 controls passed; each failure
was an unstarted downstream 408/413 that became a false transport rejection.
After the two-filter fix, the same 47 frozen cases and 117 related cases passed
(164 total, zero failures/skips). Build and verify-only formatting passed. The
47 cases are a subset of 164, not additional results. Existing actual local Kestrel
malformed-framing tests remain in that fixture; no new real-wire 408/413 claim is
made from the deterministic stream fault injection.

Overall: **repository/local contract NOT passed; live production acceptance pending**.
The latest historical full .NET run has 20 TLS presentation failures and 532
NotExecuted tests; those are not resolved by this scoped fix. Hosted and real
SQL/Azure/Kubernetes/OIDC/Sigstore/GHCR acceptance remain incomplete.
