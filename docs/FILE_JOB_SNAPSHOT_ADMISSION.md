# File-job snapshot recovery admission

FileAgentJobStore rejects ambiguous persisted JSON before restoring jobs or
arbitrating subsequent writes. Restore-only JSON options are separate from the
shared CreateJsonOptions factory and writer. SQL code and Replay identities are
unchanged.

## Contract

- A document preflight rejects duplicate decoded ordinal property names at any
  depth, including ignored extension objects and objects inside arrays.
- Typed deserialization additionally rejects duplicate mapped members, including
  casing aliases. A single alias and distinct unknown alpha/ALPHA keys remain
  compatible. Existing Web quoted-number and enum compatibility remain.
- JSON failures keep the existing filename-only outer message and error-log
  event. Raw parser exceptions are excluded from the logger, InnerException and
  exception data: parser paths can contain private persisted property names.
  IO, unauthorized access and unsupported-type exception handling is unchanged.
- Recovery failure propagates through startup/job/event reads, save, create,
  capacity/replay arbitration and decision submission before new file writes.
  Existing filenames, Guid/lineage/topology/idempotency validation and null-events
  normalization remain. No broad required-member or nullability rules are added.
- Serialization bytes/options, temporary-file naming and atomic replacement are
  unchanged. Rejection does not rewrite or auto-repair ambiguous snapshots.
  Operators must repair the persisted data before resuming work.
- Effective default JSON depth remains 64. Preflight adds a temporary document;
  this is not a new payload byte/allocation limit, authenticated storage,
  cross-process lock or a new power-loss durability guarantee.

## Executable evidence and limits

FileJobSnapshotAdmissionTests uses actual FileAgentJobStore instances and actual
synthetic files in fixture-owned temporary directories. It covers duplicate,
escaped and case-aliased names; root/job/request/owner/idempotency/event fields;
ignored extensions and array objects; malformed/typed/depth errors; sanitized
logs; unchanged file hashes and absence of candidate/tmp writes on failure;
semaphore recovery after repair; healthy legacy normalization and exact writer
bytes, including reopening the files. No JSON parser or storage mock is used.

Before the executable red freeze, one initial build error used the nonexistent
creation ExactReplay enum member; it was corrected to the existing Replayed
member. Verify-only formatting then reported two nested-foreach indentations
and one EOF line ending; only those whitespace issues were manually corrected.
Both failures are retained. After the fixture was frozen, a clean build and
verify-only formatting passed against unchanged production. Executable red:
65 new tests = 51 failed / 14 healthy controls passed, alongside 118 passing
inherited related cases. Of the 51 failures, 45 accepted ambiguous JSON and six
retained parser exceptions; a synthetic private property name appeared in one
parser path. All fixture construction assertions passed. No post-freeze test
changes are permitted for the reported red/green comparison. Final validation
results and live blockers are recorded in REPOSITORY_STATUS.md.

These are local recovery-boundary tests, not evidence of remote compromise or
production storage/database/deployment acceptance. The full repository's known
failures and live acceptance requirements remain separate.

## Primary reference

The pinned dotnet/runtime v10.0.0 source for System.Text.Json
Document/JsonDocumentOptions.cs documents duplicate-property handling and the
effective default depth. A normal-TLS HTTPS retrieval receipt (HTTP 200, source
hash) is retained with classified local test evidence. The web tool returned no
usable content; executable .NET tests establish the actual local behavior.
