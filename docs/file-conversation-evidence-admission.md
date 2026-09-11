# File conversation evidence admission

## Deployment boundary

`FileConversationMemory` remains a Development/Testing compatibility provider. Production must
use the existing SQL Server conversation provider and its startup/runtime admission contracts.
This change does not promote file storage to a production authority or change the Replay tuple.

## Persisted history is evidence, not a defaultable request

Before returning any page, replaying an entry, or appending to an existing conversation file:

- The file must deserialize to a non-null array. Only a missing file or `[]` represents empty history.
- Every element must contain `id`, `conversationId`, `runId`, `sequence`, `type`, `role`, `content`,
  and `timestamp`. Missing fields cannot acquire generated entry IDs, current timestamps, or
  other constructor defaults. `recipientRole` remains optional and nullable.
- Known JSON members cannot be duplicated, including case aliases. The reader preserves its
  existing case-insensitive property matching, defined numeric/string enum representations,
  and tolerance of unknown metadata; unknown metadata is not authenticated or retained on rewrite.
- IDs must be nonempty and unique; every conversation ID must match the requested file authority.
  Sequences must be positive and unique. Physical ordering and sequence gaps remain supported;
  reads still sort by sequence. An explicitly empty run ID remains valid for standalone messages.
- Type must be defined, role/content nonblank, and timestamp nondefault. This is structural
  admission, not authentication of historical timestamps, provenance, or message content.

Validation covers the entire file even when the requested page is empty or an early record
would satisfy an idempotent replay. A malformed history raises the existing
`InvalidOperationException` corruption boundary with an inner `JsonException`. Direct reads and
appends do not repair, truncate, quarantine, or overwrite the original file. Invalid input enum
values are rejected before a new unreadable record can be written.

The largest valid sequence can still be read and replayed. An append when the maximum stored
sequence is `long.MaxValue` fails before changing the caller's sequence/timestamp or the file.
An available `long.MaxValue` sequence can be assigned once; it cannot wrap negative.

## Recovery and limitations

Do not turn corrupt history into an empty list to resume work. Preserve it for operator inspection
and restore only from a separately verified source using an authorized recovery process.
The implementation does not automatically delete or modify corrupted evidence.

The writer's JSON schema, owner partitioning, temporary-file replacement, and idempotency-ledger
ordering remain unchanged. `AddIdempotentAsync` can persist a new intent ledger before the
conversation append fails, as before; this change does not claim transactionality between those
files. It also does not add multi-process file locking, a file-size/batch budget, symlink protection,
fsync/power-loss guarantees, caller-object mutation isolation, or a retention policy.

## Verification

115 new public workflow cases cover corrupted/missing/defaulted/ambiguous evidence, complete
history admission before pagination/replay, restart behavior, byte preservation, sequence limits,
and supported legacy representations. The assertions were frozen before implementation;
RED was 88 failed / 27 passed. Existing file conversation regression and the inherited local
baseline are run separately; their exact outcomes and project identities are recorded in the
round validation receipts. Tests use only their own isolated runtime-scratch files, not user,
CRM, production conversation data, or archive-cleanup targets.

Stage conclusions must remain `repository/local contract passed; live production acceptance pending`
only after this scope's gates pass. Unresolved unrelated failures keep the overall repository/local
contract **NOT passed**; no hosted or live production acceptance is implied.
