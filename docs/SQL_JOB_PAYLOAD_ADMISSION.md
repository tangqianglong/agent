# SQL job and event payload restore admission

SQL job/event restoration now rejects ambiguous JSON before using the persisted
payload. The read-only admission options are separate from the existing writer
options: no stored JSON format, SQL schema/procedure or Replay identity changes.

## Contract

- A document preflight rejects duplicate decoded, ordinal property names anywhere,
  including ignored extension objects and objects inside arrays.
- Typed deserialization also disallows duplicate mapped members, including casing
  aliases accepted by Web defaults. A single alias remains compatible. Distinct
  unknown keys such as `alpha` and `ALPHA` remain accepted.
- Null roots, invalid shapes, malformed JSON, null job `Request` and null event
  `Progress` fail with deterministic `InvalidOperationException` messages using
  only structured job/event identifiers. Parser exceptions and payload contents
  are excluded from the error log, inner exception and exception data.
- Optional members/extensions, nullable optionals, quoted numbers and numeric
  enum representations retain existing Web compatibility. This is not a global
  required-member/nullability or business-schema enforcement policy.
- Structured row job ID, owner, status, cancellation and next-attempt values,
  event ID/sequence overrides and immutable retry-lineage validation remain.
- Maximum JSON depth retains the existing effective default of 64. Preflight
  adds a temporary document; this change does not impose a new payload byte or
  allocation budget, authenticate stored data or provide SQL-side validation.

SQL Server `ISJSON` does not enforce key uniqueness; passing that check alone
must not be treated as unambiguous application payload admission.

## Executable evidence and limits

`SqlServerJobPayloadAdmissionTests` binds test-only delegates to the real private
restore entry points on a real read-only SQL store. It opens no SQL connection
and does not initialize the legacy file store. Six initial event fixture splices
were ineffective because parsed strings re-encoded a timestamp character. Those
fixtures were corrected with matching normalization and explicit source-match
and nonidentity assertions; the initial failures are retained, not counted as
valid reproductions. A fresh red run against byte-identical original production
then had 41 passing healthy controls and 34 failing rejection/privacy contracts,
with all construction assertions passing. Healthy projections stayed unchanged.
The fixture covers exact, escaped and case-aliased names, nested/ignored/array
members, required containers, malformed shapes and sanitized diagnostics.
Fixed healthy projections are compared across the red and subsequent runs.

This is local restore-boundary coverage, not an executed SQL transaction,
concurrency, migration, permission, live database or hosted deployment test.
Existing live SQL and other production acceptance blockers remain unresolved.
Do not classify the entire repository as passed from these focused results.

## Primary references

- Microsoft .NET 10 `JsonSerializerOptions.AllowDuplicateProperties` API reference.
- Microsoft .NET 10 `JsonDocumentOptions.AllowDuplicateProperties` API reference.
- Microsoft SQL Server `ISJSON` Transact-SQL reference (key uniqueness limitation).

Default-TLS retrieval receipts and executable evidence are classified outside
this checkout; no per-round source snapshot or generated binary is committed.
