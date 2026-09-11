# Durable lease claim response admission

The manager refuses to admit a non-null claim response when the elapsed time from
immediately before provider invocation is at least the requested lease duration.
A negative elapsed interval also fails closed. The interval uses the injected
`TimeProvider` timestamp/frequency, not wall-clock subtraction. This applies to all
five provider calls: next run, next decision, begin decision, resume decision and
durable-idempotent inline decision claim. Both synchronous call time and awaited
response time count. Null results keep their existing no-claim behavior.

A refused response is treated as no claim: no leased managed state is published,
no execution starts, and no renewal, leased save, unfenced save or release is
attempted with it. Worker loops idle and can claim healthy work next. Legacy inline
decisions reload authoritative state and preserve existing contention behavior.
Idempotent decision submission remains durable and returns its submitted intent;
exact replay remains exact replay. The store owns expiry and fenced takeover.
Already committed decision intent is not rolled back merely because delivery was
slow. Owner/fencing checks, cancellation deferral and Replay identity are unchanged.

## Safety boundary and remaining gaps

This is a conservative initial admission rule, not an assertion about the exact
server expiry instant. A server may grant a still-valid lease late in a slow request;
we deliberately sacrifice that execution opportunity. Consumer UTC cannot reliably
be compared to provider `LeaseExpiresAt` without a distributed-clock contract.

This does **not** implement an independent execution/renewal deadline, interrupt a
nonreturning provider, isolate synchronous blocking, reserve physical renewal I/O
capacity, or shorten the first heartbeat for a nearly exhausted admitted claim.
Even a response just below the threshold can expire soon after admission. Those
lifecycle gaps remain open; this change does not establish continuous ownership or
live SQL conformance. Cancellation-source lifetimes and heartbeat behavior are not
changed. No timeout task or background I/O is added by admission.

## Local regression evidence

82 failure-first public manager cases cover all five call paths; synchronous and
asynchronous response completion; zero, just-under, exact, over-budget and negative
monotonic intervals; independent +/-24 hour wall-clock changes; persisted intent /
idempotent replay; and healthy work after refusal. The in-memory provider retains
its own real expiry/fencing logic and would still accept a save, so rejection cannot
be accidentally supplied by the store. Observations precede host shutdown. Existing
fixtures are reused without real workspace or SQL creation.

The unchanged production source produced 42 failures and 40 passes: 40 late/anomalous
responses reached persistence, one stale run executed before the next healthy run,
and one stale approval changed Git HEAD so the next approval could not proceed.
New test bytes were frozen before the production repair; no inherited tests changed.
Final test/Gate/audit outcomes are recorded separately in the round641 evidence.

## First-party design references

- Microsoft `TimeProvider.GetElapsedTime` documents elapsed intervals using
  timestamps from the same provider:
  https://learn.microsoft.com/en-us/dotnet/api/system.timeprovider.getelapsedtime?view=net-10.0
- Redis distributed-lock documentation charges acquisition latency against lock
  validity: https://redis.io/docs/latest/develop/clients/patterns/distributed-locks/
  This is a design reference only. This manager does not implement Redlock, copy its
  unlock algorithm, or claim its distributed safety properties.

Scoped validation is not overall production acceptance. The full goal remains active;
real GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance remains pending.
