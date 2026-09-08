# SQL conversation payload queue admission

## Contract and configuration

`AgentConversations:MaxQueuedPayloadOperations` bounds the **number of waiting
payload operations**, independently of the existing weighted in-flight byte
reservation. The default is **64**, zero disables waiting, and the supported
configuration range is **0..1024**. Both shipped configuration files state the
64 default explicitly. These values are conservative policy choices, not
benchmark-derived production sizing.

The configured singleton gate captures both capacities. SQL conversation memory
captures its own validated, immutable options envelope and rejects a supplied
gate whose byte capacity or queue capacity differs. Mutating the original options
object after construction does not expand the admission policy. Invalid queue
configuration fails startup validation even when the File provider is selected;
the File store itself does not use this SQL payload gate.

Admission is serialized by the existing gate lock:

1. Validate reservation weight and cancellation; recheck cancellation in the lock.
2. Admit immediately only if there are no queued operations and the requested
   bytes fit. A zero queue limit still permits this fast path.
3. Otherwise, reject a full queue **before creating a waiter or registering a
   cancellation callback**. Rejection does not consume bytes or a queue slot.
4. Retain strict FIFO for accepted waiters. Smaller reservations cannot bypass a
   queued larger reservation, including when the queue is full.
5. Cancellation removes its waiter and permits subsequent FIFO dispatch. Dispatch
   releases the queue slot before the granted byte lease is disposed. A lease's
   idempotent disposal returns its reserved bytes exactly once.

GET, Add and idempotent Add encounter admission before opening SQL. No SQL text,
serialized writer format, schema, transaction policy or read-cardinality contract
changes here. No queue timer, new dependency, automatic retry or background worker
is introduced. Capacity remains process-local; independent instances have their
own gates.

## Conversation HTTP overload contract

Only `ConversationPayloadAdmissionRejectedException` is translated by the
conversation GET/POST routes into:

- HTTP **503 Service Unavailable**;
- advisory `Retry-After: 5` (seconds), not a recovery-time guarantee;
- static ProblemDetails type
  `urn:coding-agent:problem:conversation-payload-capacity-exceeded`;
- extension code `conversation_payload_capacity_exceeded` and the existing
  middleware's canonical correlation ID;
- static detail stating that the request was not admitted and that write retries
  must reuse the same `Idempotency-Key`.

There is no success/idempotency-replayed header on this rejection. The response
does not include payloads, credentials, connection strings or exception details.
Authorization, input and idempotency validation keep their existing precedence.
Unrelated SQL failures, cancellation and ambiguous persistence outcomes are **not**
converted to overload or declared safe to retry. Existing 409 conflict behavior
is retained. Other callers of conversation memory receive the typed failure; this
does not create a blanket HTTP503 contract for unrelated endpoints or worker flows.

Operators may use the existing HTTP status/correlation facilities to investigate
these rejections. No new queue-depth, wait-latency or dedicated rejection metric
is added by this change.

## Deliberate limits

A finite waiter count is not a total-memory guarantee. Request bodies, request
fingerprinting, and SQL Add's normalization/cloning can allocate **before** payload
admission. The queue limit does not bound these allocations, total process RSS,
fleet usage, queue residence time, upstream callers or hung provider cleanup.
The existing strict FIFO policy can cause head-of-line blocking. No admission
deadline or cleanup timeout is added. A live operator must choose capacities with
real payload sizes, concurrency, SQL latency and cancellation behavior in mind.

## Executable evidence and boundaries

`SqlServerConversationQueueAdmissionTests` adds 56 local cases for supported and
invalid configuration, immutable capture, mismatched gates, zero/full admission,
FIFO, cancellation at every queue position, dispatch-slot recovery, repeated
lease disposal, independent gates and 128 concurrent producers. It also covers
real SQL memory admission with a no-network connection sentinel, actual local
TestServer GET/POST overload responses, auth/validation precedence, and identity
preservation for unrelated controller failures.

The HTTP fixture delegates to real SQL conversation memory without exposing its
startup initializer, so fixture startup cannot open SQL. Saturated requests make
zero sentinel connection attempts. This is local routing and memory-code evidence,
**not** live SQL, deployed load, remote failover or production acceptance.

With the final fixture, a scaffolded pre-enforcement runtime (API/config present,
cancellation recheck retained, queue guard and route catches absent, response
helper dormant) produced 22 new failures and 34 passing controls, with all 199
inherited related tests passing. This is not the original unmodified runtime.
After initial green, freezing the new tests and removing **only** the queue-full
guard reproduced 22 failures/34 controls. Restoring exact production bytes restored
all 255 related tests. Preparation failures were retained; corrections affected
only this new fixture, not inherited tests or runtime validation.

The design was compared with the finite queue and under-lock admission checks in
.NET's pinned `ConcurrencyLimiter` implementation:
`https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.Threading.RateLimiting/src/System/Threading/RateLimiting/ConcurrencyLimiter.cs`.
No upstream source was copied. It is design guidance, not equivalent semantics or
live acceptance evidence; this gate retains its existing weighted FIFO policy.

The canonical full selection, protected files, all 23 package locks, direct and
transitive NuGet vulnerability audit, fail-closed contracts and Replay tuple remain
required gates. Repository-wide inherited failures and live acceptance blockers
are recorded separately in `REPOSITORY_STATUS.md`.

Overall: **repository/local contract NOT passed; live production acceptance pending**.
