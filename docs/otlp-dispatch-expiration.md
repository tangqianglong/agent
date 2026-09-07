# OTLP client-material expiration at dispatch

The main API's configured mutual-TLS HTTP client enforces material expiration in its existing certificate lease, for both `Send` and `SendAsync`. This is not a new transport and does not activate the experimental Node worker.

## Contract

- The lease captures the earliest `NotAfter` from the exact, validated Collector-CA and client-presentation bundles loaded when the client was created. It does not substitute the Collector's leaf certificate expiry or a timestamp from mutable files.
- Every request still passes the existing absolute-HTTPS/authority policy. Before forwarding to the inner handler, admission compares the configured `TimeProvider` UTC time against the captured expiration. Equality is expired; the final preceding tick is not.
- Reaching the readiness warning horizon does not itself deny dispatch. Expiration denies it even when optional readiness monitoring is disabled.
- After this client observes expiration, subsequent dispatches remain rejected even if wall time rolls backwards. This is a per-client latch, not a distributed clock guarantee or proof of trusted time.
- Rejection uses a fixed `HttpRequestException` without endpoint, certificate identity, file paths, credentials, request body or a nested exception. No connection, content serialization, file reload, automatic retry or worker restart occurs on that rejected dispatch.
- Requests already admitted are not revoked by this check. It does not terminate a pooled TLS session or establish a deadline for foreign HTTP content. Normal request cancellation, timeout and disposal still apply. A clock change after admission is not retroactively enforced.
- Renew material and restart the exporter/application through the existing deployment procedure. Rewriting PEM files cannot replace the material owned by an existing lease. Runtime identity-drift readiness remains a separate fail-closed check.

## Why the readiness check is insufficient

Readiness reports and HTTP dispatch are separate paths. An unready service can still run its exporter. The configured connection-pool lifetime is a pooling control, not a per-request material-admission policy. The new check binds admission to the same immutable expiration used by readiness, rather than relying on a future handshake or a future probe to stop export.

## Readiness after observed transport expiration

A lease that rejects dispatch because its owned material is expired also records a sticky, thread-safe signal in the existing runtime-state instance shared with the material readiness check. Subsequent enabled readiness probes report the fixed expired-material `Unhealthy` result even after the clock returns to a valid interval. Disposing that client or registering another client with the same material identity does not clear the signal. This is instance-scoped, not static or process-global; an independent runtime-state instance is not contaminated.

This signal reports transport rejection; it is not a second dispatch-admission policy. It does not retire sibling clients, prevent factory creation, replace PEM material, or schedule recovery. Health probes remain read-only and do not themselves retire a transport. Optional monitoring disabled still returns its existing disabled/Healthy result while the transport's expiration rejection remains enforced. A probe already in progress may report its earlier observation; this is not an atomic transaction across probes and requests. Renew material and restart through the existing controlled deployment procedure to recover the application state.

## Local evidence and limits

Tests instantiate the actual production factory. Controlled inner-handler tests retain its real certificate lease and cover the warning boundary, one tick before expiry, exact expiry, subsequent clock rollback, concurrent rejection, monitoring disabled and an already-admitted request. Readiness regressions cover synchronous/asynchronous expiration, clock rollback, client disposal and repeated registration, concurrent observation, disabled monitoring, independent runtime states and read-only probes. Separate tests keep the real sockets handler and observe an owned loopback TCP listener; at/beyond expiration the fixed factory never connects or serializes content. That negative boundary test is **not** a successful TLS handshake or wire-chain acceptance test. Test certificates use ephemeral keys and do not mutate system certificate stores.

Existing startup validation, URI policy, TLS protocols, trust rules, Replay tuple, dependency auditing and skip inventory are unchanged. Main Windows TLS failures remain unresolved. Live Collector and deployment acceptance is still required.

**repository/local contract NOT passed; live production acceptance pending**
