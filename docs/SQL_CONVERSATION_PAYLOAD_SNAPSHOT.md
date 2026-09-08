# SQL conversation payload limits snapshot

The SQL conversation store captures one owned, immutable payload envelope at
construction. It validates the captured numeric limits with the existing
AgentConversationOptions validation, then compares the captured in-flight
capacity with the fixed admission gate. Reservations, codec checks and all
per-operation read budgets use that same snapshot, including retry/replay reads.
Standalone codecs and read budgets also capture and validate their own limits.

The dependency-injection options instance is mutable. Previously a store and its
codec retained that instance: an operation could queue a reservation under one
limit and later serialize under another. The regression suite reproduces an
escaped payload being admitted to the injected SQL connection boundary after the
options are widened while the operation is queued. No SQL connection is opened.
This demonstrates in-process configuration drift, not remote control of options,
an SQL exploit, a real transaction, or an observed production incident.

## Compatibility and boundaries

- Later mutation of the original options cannot widen or shrink the active
  content, serialized-payload, read-batch or memory-reservation envelope.
- Invalid initial limits and mismatched gate capacity still fail construction.
  No range, relationship, reservation multiplier or fail-closed check is relaxed.
- Writer JSON, serialized bytes, SQL schema/queries, sequence/timestamp identity,
  ownership, idempotency, deadlock retry and Replay contracts are unchanged.
- Capture validates the values it owns; it does not provide an atomic transaction
  across concurrent writes to the original options during construction. Configure
  before building services. Applying new limits requires a coherently constructed
  replacement store and gate, not mutating a live options object. This change does
  not implement automatic reload or live gate replacement.
- This is the existing accounting envelope, not a measured hard cap on total
  managed heap, SQL driver buffering or allocations outside payload handling.

## Local executable coverage

48 additive tests use the actual store, codec and read-budget APIs:

- Exact-fit and one-byte-blocked read/write reservation weights after unchanged,
  widened, narrowed and invalidated source options; cancellation and full permit
  recovery are verified without sleeps.
- Exact and one-byte-over UTF-8 content and escaped serialized-payload bounds.
- A queued escaped write cannot widen its envelope after requesting a reservation.
- Stored-row decoding keeps its original content limit and relational projection.
- Existing single-entry and batch read-budget snapshot semantics remain intact.

The unchanged production executable produced 22 passed / 26 failed cases. All
unchanged-options and existing read-budget controls passed. Read/write SQL calls
use an injected failing connection boundary; LOB reads use an in-memory record.
No database, connection-certificate bypass, external credentials or CRM access is
used. Real SQL transaction and hosting acceptance remain pending. Final test and
Gate results are recorded in REPOSITORY_STATUS.md only after verification.
