# Inbound request-body buffer admission

`RequestBodyLimitMiddleware` limits simultaneous buffered request lifetimes per
middleware instance: **64 public, 4 management, 8 operator**. These are fixed
ceilings, independent of the existing per-request size and arrival-rate limits.
A request can retain its buffer throughout downstream processing; a fixed-window
arrival limiter does not itself bound that simultaneous retention.

The host's dedicated-listener configuration is resolved when the middleware is
constructed. Enabled management/operator **local ports** are frozen then. Host,
path, credential, and later options mutation cannot select another pool. With no
dedicated listener configuration, all body-bearing requests use the public pool.
Existing listener isolation, authentication, rate-limiter and body-limit ordering
remain unchanged; this middleware is not a substitute for those boundaries.

## Admission and resource ownership

- Unsupported encoding, declared oversize and no-body paths keep their existing
  behavior without acquiring a permit. A bodyless health probe can still proceed
  while its listener's body-buffer pool is saturated.
- An already-cancelled body request does not rent a buffer. There is no queue and
  no caller-keyed partition dictionary. Overflow returns **503 ProblemDetails**
  with `Retry-After: 1`, a fixed message and correlation ID, without reading the
  request body, allocating its framework/scratch rentals, or calling the endpoint.
- A permit is held across pre-read, downstream processing, scratch return and the
  framework buffer's asynchronous disposal. Cancellation does not free a permit
  while an ignoring source or cleanup is still physically pending. Settled faults
  release the permit; releasing it is not proof that failed OS cleanup succeeded.
- Existing full-rental zeroing, byte limits, original-stream ownership/restoration,
  temporary-file disposal, malformed-body classification and cancellation checks
  are preserved. No Replay tuple, transport-size contract or NuGet Gate changed.
- `coding_agent.http.request_body.rejections` records the additional bounded reason
  `buffer-capacity` through the existing fail-isolated diagnostics method. No
  request, tenant or unbounded reason is added to metric labels.

At the production per-request ceiling of 128 KiB, admitted body payload is at most
8 MiB public, 512 KiB management and 1 MiB operator at one middleware instance.
Those figures are **not total heap, rented-array, disk or process limits**: framework
buffering, scratch rentals, server pipes, downstream copies and other resources
are additional. Per-replica capacity is not a cluster-wide or tenant-fair limit.
The ceilings are conservative admission policy, not load-tested throughput claims.
Operators must validate them against real workload and monitor503/capacity rejects.

## Verification and limits

Deterministic local tests exercise memory/spill buffering, independently saturated
planes, local-port snapshotting, pre-read stalls, ignored cancellation, concurrent
admission, early exits, rental/read/endpoint/return faults, and independently
blocked scratch/framework Return. All physical test gates are bounded and drained.
The fixed diagnostics reason is also tested. This is not a live Kubernetes/network
load test or verification that uncooperative code eventually terminates.

Official design reference: `dotnet/aspnetcore` tag `v10.0.0`,
`src/Http/WebUtilities/src/FileBufferingReadStream.cs` (pinned reference, not a
claim about the latest or deployed framework). It documents in-memory buffering,
spill and disposal ownership; it does not supply the application admission policy.

Scoped status after local Gates: **repository/local contract passed; live production
acceptance pending**. Overall production acceptance remains incomplete.
