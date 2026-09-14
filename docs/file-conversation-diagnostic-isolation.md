# File conversation diagnostic isolation

## Boundary

`FileConversationMemory` remains a Development/Testing compatibility provider. Production still
requires the SQL Server conversation provider and its existing admission contracts. This change
neither promotes file storage to a production authority nor changes the Replay tuple.

Corrupt history and idempotency-ledger JSON remain fail-closed: reads, empty-page requests,
appends, logical replay and write-ahead recovery reject the entire invalid record/file. They do
not substitute empty history, silently repair evidence, or continue recovery past corruption.

## Diagnostic contract

A rejected JSON parse or JSON evidence-validation failure still raises the existing outer
`InvalidOperationException` with the same message and an inner **`JsonException`**. The inner
exception is now a new diagnostic value, not the original parser exception:

- History: `Conversation history JSON is invalid.`
- Idempotency ledger: `Conversation idempotency JSON is invalid.`
- `Path` is null. There is no original inner exception or copied `Data`/parser message.
- Numeric `LineNumber` and `BytePositionInLine` are preserved, including null when unavailable.
  These are diagnostic offsets, not evidence that a record is trustworthy or recoverable.

The error-level log receives that same sanitized exception. The history log retains only the
requested conversation GUID. The ledger log identifies only the record kind. Neither log
includes the absolute storage path, tenant/principal partition, idempotency hashes, payload
keys/values, nor the original parser exception graph. Inspecting `Exception.ToString()`, a log
formatter or structured log state therefore cannot recover those discarded fields from these
corruption diagnostics. Changing log providers does not require callers to redact the original
JSON exception themselves.

Conversation IDs are retained as existing diagnostic correlation identifiers, not claimed to be
anonymous. Do not add raw payload or storage-path fields when extending these two log events.

## Preserved behavior and limitations

Required-field, duplicate-property, null, structural and whole-history validation are unchanged.
Supported unknown metadata still reads successfully; it is not authenticated or guaranteed to
survive a later rewrite. Writer schemas, owner partitioning, ledger-before-history ordering,
sequence/identity assignment, locks, cancellation and the Replay tuple are unchanged.

Direct rejected history operations preserve stored bytes; rejected ledger admission occurs
before replacing caller authority. This is not a general caller-mutation or cross-file transaction
repair: a valid ledger can still assign the requested entry ID before a later history failure,
and a newly written intent ledger can precede a failed history write, as before.

Cancellation and non-JSON I/O failures propagate as before and are not mislabeled as corrupt
JSON. This narrow policy does not sanitize arbitrary I/O exceptions, higher-layer logs, logger
provider failures, live SQL diagnostics or the on-disk payload. It does not add file-size budgets,
multi-process locking, symlink protection, fsync/power-loss guarantees, encryption or retention.
Do not delete or overwrite corrupted evidence to resume operations; use separately verified
sources and an authorized recovery process. Test fixture restoration is not an operator runbook.

## Executable regression coverage

96 frozen public-workflow cases cover six corruption families across history recent reads,
empty pages, append/replay and existing-history/write-ahead ledger recovery, each for local and
tenant owners. They inspect rendered logs, structured fields, logged exception identity and
public outer/inner exception surfaces, including malformed private JSON property canaries and
preserved numeric parser offsets. Reopening repeats rejection without modifying evidence or
request identity/sequence/timestamp. Fixture-only restoration confirms valid recovery remains
possible. Controls cover supported unknown metadata, missing history, cancellation, actual file
sharing violations and invalid caller input.

The unchanged implementation produced 80 failing leak regressions and 16 passing controls before
repair. Identical frozen tests and the inherited exact local baseline must pass before this scope
is accepted. Tests use only their GUID-owned subdirectories of the configured runtime scratch,
with containment and reparse checks before disposal; no user/CRM files or archive-cleanup targets.

NuGet direct/transitive audit and the existing repository Gates remain required. Cached audit
results do not independently attest advisory-feed freshness. This repair adopts no external code
and does not claim hosted/live production validation.

A passing validated scope is reported as `repository/local contract passed; live production acceptance pending`.
Unresolved unrelated failures keep the overall `repository/local contract NOT passed; live production acceptance pending`.
