# Operator SQL store whole-call deadlines

`SqlServerCommandApprovalOperatorStore` applies one cooperative budget after input validation
and bounded decision-header hashing. `QueryTimeoutSeconds` (1..30) covers list/detail;
`DecisionTimeoutSeconds` (1..60, at least the query budget) covers grant/deny. The constructor
validates and snapshots these bounds, including when constructed outside application startup.
Existing SQL command timeouts remain an additional driver boundary, not a total-call budget.

## Ownership and cancellation

The same linked token reaches connection open, procedure execution, every read and result-set
validation. The wrapper awaits the real core through reader, command and connection disposal;
it does not detach work, race a timeout task, force-kill a driver or return while cleanup is owned.
A provider that delays cancellation/disposal may therefore exceed the configured wall-clock
budget. After cleanup, a canceled operation cannot return a late receipt. Original caller
cancellation takes precedence when observed at the completion boundary, including when the
driver throws with another token or cleanup fails. Internal deadline expiry maps to the existing
unavailable exception and sanitized HTTP 503. Uncanceled SQL/domain mappings remain unchanged.
Cancellation is sampled, not an atomic transaction or a hard process execution deadline.

## Unknown decision outcomes

A timeout, disconnect or caller cancellation does **not** prove that a decision rolled back.
The durable SQL procedure may have committed before its receipt arrived. Do not treat HTTP 503
or Retry-After as permission to invent a new OperationId, execution scope, state token or
Idempotency-Key. The store introduces no automatic retry. Reconcile with the existing durable
approval/receipt authority; any explicitly authorized exact retry must retain the original
identity and obey the existing durable procedure contract. No procedure, transaction, permission,
parameter binding, receipt validation, hashing or Replay tuple changes are made here.

## Local verification and limits

`OperatorStoreDeadlineTests` uses real SqlClient loopback TDS PRELOGIN stalls for list, detail,
grant and deny; tests also cover caller-token preservation, decision/query budget selection,
constructor/input boundaries and the real controller's sanitized 503. Deterministic private
wrapper probes verify awaited cleanup, rejected late returns, single invocation, original
identity, unchanged failures and on-time success. Simulated commits are **not** live SQL commits.
No real SQL/TLS/OIDC authority or live production acceptance is established by these tests.

Official design references: Microsoft.Data.SqlClient `SqlCommand.CommandTimeout` documents
per-invocation cumulative network-read time, not a whole-call deadline; `SqlConnection.OpenAsync`
documents cooperative abandonment via its cancellation token. Captures and source URLs are
classified in the Round419 security-and-research archive, with default verified HTTPS.

Stage: **repository/local contract NOT passed; live production acceptance pending**.
The pre-existing Windows TLS failures and all live acceptance requirements remain open.
