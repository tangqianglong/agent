# Retained-reference receipt cardinality

The SQL retained-reference store must see the entire command response before it can accept a transition or health receipt. A request for one row is not proof that the database returned exactly one row.

## Command behavior and admission

The transition and health receipt paths execute with `CommandBehavior.SequentialAccess`, without `SingleRow`, `SingleResult`, or `SchemaOnly`. Both paths keep the existing protocol: exact column count, names and ordinal order; typed non-null required values; exactly one receipt; and no second result set, even if that set is empty. The transition bit remains authoritative: both `true` (CAS succeeded) and `false` (CAS did not match) are valid single receipts. Extra or malformed receipts never become success, false-CAS, or fabricated health values.

The reader is asynchronously disposed on success, rejection and cancellation. Execution, row reads and result-set traversal use the same operation token. Exceptions from execution, reads, traversal or asynchronous disposal are not converted to a successful receipt. The outer domain exception mapping, command/connection lifetime and deadlock/recovery budget remain unchanged. Disposal and cancellation remain cooperative, not a hard wall-clock guarantee.

Registration, ready-list paging and deletion claim already used nontruncating sequential reads. This change does not modify their schemas, the ready-page database clock, SQL mutations, ID/revision CAS, retry policy, reaper behavior, or Replay tuple. No SQL schema migration is introduced by this change; the existing coordinated21/22-column ready-page rollout requirement still applies.

## Why the old checks were insufficient

Microsoft's CommandBehavior contract allows SingleRow to limit the exposed response to one row and documents suppression of later result sets. The pinned Microsoft.Data.SqlClient7.0.2 package's repository commit is `8c70cec98444338ddb0b97be94c34fde93970241`; its SqlDataReader sets the halt-read state from SingleRow and consumes later rows instead of exposing them. Asking the provider to discard evidence conflicts with the caller's subsequent multiple-receipt and additional-result-set checks.

Research captures, package provenance and exact source hashes are archived in the classified Round427 security/research directory. No third-party implementation was copied into production code. The captured SqlCommand.cs is partial; it does not alone establish the full provider execution path.

## Regression evidence and limits

The regression suite invokes the actual private production command-execution and parser methods via typed DbCommand/DbDataReader fixtures. The behavior-sensitive command models the documented row/result limiting semantics; a nontruncating control proves that the existing parser rejects the same malformed responses when they remain visible. The baseline is a mechanically reversible extraction of unchanged production logic, not a byte-identical checkout. The fixed run uses the same test source.

Tests cover valid true/false CAS and nullable health receipts, missing/duplicate/differing/malformed extra rows, populated or empty additional result sets, schema and type drift, cancellation, token forwarding, short-circuit rejection and disposal failures. These are repository contract tests, not live SqlClient/TDS, SQL, connection-pool, transaction, TLS or deployment acceptance.

Before production acceptance, run the matched binary/schema against the intended encrypted SQL endpoint. In an isolated fixture environment, verify malformed duplicate and extra-result responses are unavailable, valid false-CAS remains false, cancellation/disposal release resources, and pool health recovers. A rejected or lost receipt does not prove an autocommitted mutation was rolled back: use the existing durable state, revision and recovery process; do not replay external Git actions blindly.

Overall status: **repository/local contract NOT passed; live production acceptance pending**. The24 existing Windows TLS failures and other live-environment acceptance requirements remain open.
