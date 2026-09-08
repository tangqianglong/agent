# SQL job/event payload byte admission

Round529 adds a per-value UTF-8 byte envelope to `SqlServerAgentJobStore`.
It is not a whole-process memory limit or a live SQL acceptance result.

## Configuration and compatibility

| AgentJobs option | Default bytes | Allowed range, inclusive |
| --- | ---: | ---: |
| MaxJobPayloadUtf8Bytes | 8,000,000 | 1 to 32,000,000 |
| MaxEventPayloadUtf8Bytes | 1,000,000 | 1 to 8,000,000 |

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

`CommandBehavior.SequentialAccess` is deliberately **not** enabled in this
change. GetTextReader alone does not bound SqlClient/network buffering. Microsoft
SqlClient streaming guidance requires SequentialAccess for network streaming;
a safe follow-up must review ordinal access and prove behavior on live SQL.

JsonSerializer's stream overload may flush between values, but a single large
token can require scratch allocation beyond the wire cap. The final UTF-16
string, JSON document/object graph, all-job export, accumulated event batches,
concurrent operations and total RSS are not bounded by this change. This is one
necessary admission layer, not completion of the SQL payload-memory gap.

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
