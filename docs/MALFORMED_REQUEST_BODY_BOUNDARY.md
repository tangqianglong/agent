# Malformed HTTP request-body error boundary

Updated: 2026-09-08 (round526).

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
- Preserve existing 408/413/415 behavior, encoding admission, server/body limits,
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

## Executable validation contract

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

Overall: **repository/local contract NOT passed; live production acceptance pending**.
The fourteen inherited Unit failures and real hosted/SQL/Azure/Kubernetes/OIDC/
Sigstore/GHCR acceptance remain unresolved.
