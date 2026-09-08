# SQL job/event payload byte and concurrency admission

Round529 adds a per-value UTF-8 byte envelope to `SqlServerAgentJobStore`.
Round531 additionally limits aggregate payload bytes for one SQL load. Round532
also bounds simultaneous payload loads/claims per store instance. None is a
whole-process memory limit or a live SQL acceptance result.

## Configuration and compatibility

| AgentJobs option | Default bytes | Allowed range, inclusive |
| --- | ---: | ---: |
| MaxJobPayloadUtf8Bytes | 8,000,000 | 1 to 32,000,000 |
| MaxEventPayloadUtf8Bytes | 1,000,000 | 1 to 8,000,000 |
| MaxReadPayloadUtf8Bytes | 64,000,000 | 1 to 256,000,000 |

The SQL store captures these values once at construction. Explicit options
retain precedence over configuration binding. Zero, negative and above-maximum
values reject construction; mutating the original options object cannot change
an active store. Every SQL reader and writer sharing a database should use the
same admitted limits. Other providers do not acquire these SQL-specific limits.

Limits measure the strict UTF-8 encoding of the complete JSON text, including
whitespace, escapes and ignored extension properties. They do not measure SQL
`nvarchar` storage bytes, decoded field length, UTF-16 code units, or request
body size. SQL storage is still `nvarchar(max)`; no column, query, stored
procedure, transaction policy or schema is changed. Exactly-at-limit payloads
are accepted, one byte over is rejected, and no payload is truncated or repaired
automatically. The accepted writer output retains the existing indented web
JSON options and string-enum converter byte-for-byte.

## Per-store read concurrency admission (round532)

`AgentJobs:MaxConcurrentSqlPayloadReads` defaults to **4**, with an inclusive
allowed range of **1 to 64**. This is an operation count, not a byte limit and
not `MaxConcurrentJobs`. Like the byte limits, the store validates/captures the
value at construction; explicit options take precedence, and later changes to
the caller's options/configuration cannot resize an existing gate. These default
and hard-maximum values are unmeasured workload policy, not tuned production
capacity or evidence that a particular memory allocation is safe.

One nonblocking gate per store instance covers these ten public payload routes:
full/startup snapshot loads, single-job loads (including recent events), full-event
loads, both event-page overloads, next-job claims, decision intent begin, specific
decision claims and next-decision claims. They share eight implementation scopes.
Nested event/claim materialization does not reacquire, so a limit of one does not
self-deadlock. Other store instances have independent capacity; this is not a
fleet-wide connection limit or a limit on every SQL command/non-payload write.

Admission occurs after existing argument/read-only validation, before connection
construction/open and transaction creation. At full capacity it throws exactly
`InvalidOperationException("SQL job payload read capacity is exhausted.")`;
there is no waiting queue, timer, cancellation registration, observer callback,
automatic retry, partial result or invented empty/null success. A cancelled
admission does not consume capacity and retains the cancellation token. Existing
API mappings remain unchanged: this is **not** a universal HTTP 503 protocol or
a claim that mutation retries are always safe.

The exact-once disposable lease is held until the method's nested readers,
commands, transactions and connection finish disposal, including body failures,
cancellation and disposal failures. A slow/hung provider disposal retains its
permit; there is no new end-to-end timeout, drain bound, fairness or priority
queue. Returned snapshots may outlive permits, so this does not bound retained
objects, whole-process RSS, CPU or memory used by other code. Real workload
sizing, worker/read fairness, overload response policy and provider lifecycle
acceptance remain pending. Existing per-value/aggregate budgets, SQL text,
transaction/cardinality policy, writer bytes and Replay contracts are unchanged.

## Aggregate read-operation budget (round531)

The captured `MaxReadPayloadUtf8Bytes` limits the sum of strict UTF-8 JSON wire
bytes materialized by a single load, not merely the number or size of one row:

- Full and startup snapshot loads share one budget across both the job query
  and the event query, and across every job/event in those results.
- A single-job load shares its budget with the recent events loaded for that job.
- Full-event and both owner-scoped/unscoped event-page reads each get a fresh
  budget. Recent-event queries receive the caller's existing budget.
- All three lease claims admit the response job at the smaller job/read limit,
  then charge that response before materializing the job and reading its recent
  events with the same budget. Existing claim authority/cardinality checks and
  rollback/commit policy remain unchanged.

Before accumulating a payload, the reader uses the smaller remaining aggregate
budget and existing per-value cap. Strict UTF-8 byte counts include ignored
extension properties, escaping and whitespace. The budget does not reset between
rows, queries or job/event transitions. Exactly-at-limit complete results work;
an additional payload is rejected through the existing sanitized payload-error
boundary. Empty result sets remain empty, including after exact exhaustion.
No result is truncated, skipped, paged differently or returned partially. There
is no query/schema change or added SQL TOP. Failed/partially consumed budget
objects cannot be reused, and independent operations never share their budget.

The two SQL event loops now use the same actual reader-consumption method. It
checks cancellation before reading, after a row becomes available and at EOF;
payload cancellation is checked by the existing streaming codec. Text readers
are disposed before advancing; DbDataReader/command/transaction ownership stays
at the original SQL callers. Provider cancellation/disposal guarantees are still
not established by local doubles or by this application admission policy.

The aggregate limit is deliberately independent of per-value writer limits.
A set of individually legal writes can still create an oversized read operation.
Before rollout, inventory complete operations as well as individual rows: active
startup jobs plus retained events, lease snapshots, requested pages and full
exports. A deployment may otherwise fail closed at startup or repeatedly reject
a lease/load. The defaults are not measured workload compatibility. Paged callers
may use an explicitly reviewed smaller page; full snapshot/export callers need
operator-reviewed capacity, migration or a future streaming API, not automatic
truncation, retention reduction or bypass of the hard envelope. Test recovery
and rollback on dedicated SQL infrastructure before approving rollout.

## Enforcement and failure handling

All job reads, event reads and the three lease-claim paths use a capped
TextReader accumulator. Its strict stateful UTF-8 encoder preserves surrogate
pairs split across chunks and rejects malformed UTF-16. It checks cancellation,
stops after discovering an oversized value, and clears pooled scratch buffers.
The codec does not own the caller's reader; SQL call sites dispose that reader.
Direct job/event restore entry points also validate before JsonDocument parsing.
Existing duplicate/lineage/control-enum admission and structured row authority
remain in effect. A rejected row aborts the operation rather than being skipped.

All four SQL serialization sites share a capped output stream, rejecting a write
before expanding the retained UTF-8 buffer beyond its limit. Job/event restore
errors retain sanitized InvalidOperationException messages/logs; lease-response
admission retains its InvalidDataException protocol. Serialization failures use
a sanitized InvalidOperationException. No private payload or serializer path is
attached as an inner exception. Cancellation is not converted to payload failure.
Existing transaction rollback/disposal policy is unchanged; local tests do not
establish live atomic rollback or lease behavior for oversized historical rows.

## Rollout and recovery prerequisites

Before enabling this version on a real database, operators must inventory job
and event sizes with an approved read-only process using the same strict UTF-8
measurement. SQL DATALENGTH on nvarchar is not that measurement. Include accepted
legacy writer indentation, realistic growth during execution, retained results,
and events. The defaults are repository policy choices, not measured capacity
or compatibility acceptance for an existing installation.

Coordinate readers and writers before changing limits: raising writer capacity
before readers can read it can create unavailable rows; lowering a limit below
persisted payload sizes will reject those rows. Old writers have no new byte
admission and must not remain unconstrained against strict readers. Stage rollout
and rollback on a dedicated test database first, including restore, lease,
event append, cancellation, oversized historical rows and failure recovery.
Oversized data requires explicit operator-reviewed export/repair/migration or a
compatible limit within the hard maxima. Never truncate or silently normalize.
No such live inventory, repair, migration or rollout was performed by this round.

## Explicit remaining resource limits

Round529 deliberately left `CommandBehavior.SequentialAccess` disabled.
Round530 supplies that missing streaming prerequisite through a single tested
execution helper: exactly SequentialAccess, the original cancellation token,
no Default retry and no SingleRow/SingleResult/CloseConnection flags. All eight
payload-returning command sites use it: two snapshot queries, single-job load,
three lease claims, event paging and recent-event load. Nonpayload response
readers, SQL text, schema, procedures and transaction policy remain unchanged.

The lease protocol now checks null and consumes each required value before
advancing its ordinal. Owner and both idempotency helpers likewise cache each
nullable scalar before accessing the next column. Payload text readers are
consumed through the existing strict byte envelope and disposed before later
columns or result sets. Structured authority, fencing, canonical hashes, lineage
and complete result-set/cardinality validation still fail closed. A row with
multiple independent defects may report an earlier-column defect instead of a
later null detected by the old pre-scan; no invalid row becomes accepted.

GetTextReader without SequentialAccess could still permit whole-LOB buffering.
Enabling the documented flag is not proof of a measured provider/network/RSS
bound: dedicated live SqlClient/SQL tests remain pending, including cancellation,
mid-stream faults, connection reuse and rollback after oversized lease payloads.
The local strict-reader and recording-command doubles verify application access
order, disposal, exact flags and propagation, not actual network behavior.
Reader disposal/draining and transaction rollback still depend on the provider;
this change supplies no end-to-end I/O or completion-time budget.

JsonSerializer's stream overload may flush between values, but a single large
token can require scratch allocation beyond the wire cap. The final UTF-16
strings and JSON document/object graphs still allocate separately. Round531 caps
the total admitted wire bytes for one load/export/event batch; it does not turn
exports into a streaming API or prove an aggregate object-graph, concurrent-work,
CPU or total-RSS bound. These are necessary admission layers, not completion of
the SQL payload-memory gap.

## Local regression evidence and acceptance boundary

The frozen existing-entry-point regression suite has 34 cases: corrected red
had 21 missing-limit failures and 13 healthy controls. An initial writer fixture
incorrectly assumed compact JSON; only that independent expectation was fixed
before refreezing. No production or inherited test was changed during red.
The supplemental suite has 56 cases for split Unicode, early stop, cancellation,
writer recovery/configuration snapshots and the actual lease response reader
with a DataTableReader, not live SqlClient. Discovery normalized malformed
UTF-16 InlineData, so ASCII labels now construct and independently verify the
invalid strings at runtime. The lease exception expectation was corrected to
the pre-existing InvalidDataException contract, not by changing production.
All failed attempts remain in classified local evidence; no supplemental
pre-implementation red or network-streaming/RSS acceptance is claimed.

Round530 adds 38 pre-implementation frozen reader-contract cases:27 failed on
the original access/disposal sequence and11 healthy controls passed.33 additional
command/owner/idempotency/wiring cases supplement them; an initial fixture build
failed on Component.Disposed name hiding and the xUnit synchronous-guard overload.
Only the new supplemental fixture was corrected before its first green freeze.
The existing lease source assertion was strengthened from Default to the tested
helper and exact SequentialAccess; no cardinality or transaction assertion was
removed. These are local contracts, not live database or full-suite acceptance.

Round531 adds 41 executable local cases covering aggregate exact/one-byte-over
boundaries, many small rows, shared job/event readers, Unicode/chunk accounting,
per-value retention, option capture, failure recovery, ordering, sanitization,
cancellation and reader ownership, with supplementary operation-wiring checks.
The first build caught a new xUnit collection assertion; verify-only formatting
caught three new whitespace/newline defects. Only those new fixture/formatting
issues were corrected before the first green freeze. With frozen tests, an
explicit mutation bypassed the budget at the actual SQL payload-read boundary:
9 new cases failed and 32 new controls passed; all599 inherited related cases
passed. Exact production bytes were restored and all640 related cases passed.
This is post-implementation mutation evidence, not pre-implementation red or
live SQL/provider/memory acceptance. No inherited tests were edited.

Round532 adds 65 local cases: positive/invalid limits, configuration capture and
precedence, independent stores, immediate saturation, parallel contention, exact
release/double disposal, cancellation and controlled asynchronous resource scope
success/body/disposal failures. All ten public routes reject shared saturation
before connection construction, preserve cancellation and recover after a local
connection-string parser failure. Read-only/argument precedence is unchanged.
The deliberately invalid SqlClient keyword sentinel fails before DNS/socket/SQL
access, including during mutation; no test opens a real database. Controlled
async disposal and source scope assertions are supplementary, not live provider
disposal, transaction, rollback or network evidence.

The first build found the new fixture's incorrect startup method name; only the
fixture was corrected to the existing LoadStartupAsync API. Verify-only format
found new snapshot-initializer layout and terminal line-ending issues; those were
corrected before the initial green freeze. With frozen tests, bypassing all eight
actual store admission scopes caused 26 new failures and
39 new controls passed; all640 inherited related cases
passed. Restoring exact production bytes restored all705 related passes. This is
post-implementation mutation evidence, not pre-implementation red. No inherited
test was edited; all failed attempts remain in classified evidence.

Round534 preserves the primary connection-open failure if failed-open cleanup
also throws. The store delegates opening to an internal connection-lifecycle helper.
Cleanup is awaited exactly once; a bare rethrow preserves the original exception
instance, stack and cancellation identity. Successful connections remain entirely
caller-owned and later disposal failures are not suppressed. No retry, logging,
error wrapping, SQL, transaction, payload budget or admission scope changes.

31 new controlled-provider tests cover synchronous/asynchronous open and cleanup,
cancellation versus fault classification, primary stack/identity, ownership,
concurrent independent failures and pending cleanup. Existing read permits remain
held while cleanup is incomplete, including cancellation. This does not add a
deadline: hung provider cleanup still retains the operation and capacity. Secondary
failed-open cleanup exceptions are deliberately suppressed, not exported as telemetry.
The controlled DbConnection and source-delegation checks are not live SqlClient,
SQL/network/disposal or production evidence. No inherited tests are changed.

The faithful pre-fix extraction produced17 new failures/14 controls; all705
inherited related cases passed. Guarded cleanup restored all736 related passes.
With frozen tests, removing that guard again produces17 new failures/14 controls
while all705 inherited tests pass; exact production bytes are then restored.
Round533's separate submission-reservation candidate was abandoned after a policy
denial; its owned source edits were fully restored and its new fixture removed.
No alternate route to that denied adjustment was attempted or published.

Replay tuple remains:
`openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`.

Overall: **repository/local contract NOT passed; live production acceptance pending**.
Inherited local failures and hosted/live blockers remain; see REPOSITORY_STATUS.

## Primary design references

- Microsoft SqlClient streaming support:
  https://learn.microsoft.com/en-us/sql/connect/ado-net/sqlclient-streaming-support
- .NET 10 stream serializer implementation:
  https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.Text.Json/src/System/Text/Json/Serialization/JsonSerializer.Write.Stream.cs
- .NET 10 serializer write buffering:
  https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.Text.Json/src/System/Text/Json/Serialization/Metadata/JsonTypeInfoOfT.WriteHelpers.cs

- Temporal server separate per-event blob/history size controls (design analogy only):
  https://github.com/temporalio/temporal/blob/main/common/dynamicconfig/constants.go

- .NET 10 ConcurrencyLimiter (finite permits/immediate admission and lease lifetime;
  design reference only, no runtime source copied or dependency added):
  https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.Threading.RateLimiting/src/System/Threading/RateLimiting/ConcurrencyLimiter.cs
- ASP.NET Core official rate-limiting guide source (concurrency/queue distinction):
  https://github.com/dotnet/AspNetCore.Docs/blob/main/aspnetcore/performance/rate-limit.md
