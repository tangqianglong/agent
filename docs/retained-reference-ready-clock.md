# Retained-reference ready-page clock authority

`agent.ListReadyRetainedGitReferences` captures `SYSUTCDATETIME()` once into
`@DatabaseNow datetimeoffset(7)`. Its due predicate and every row's appended
`ObservedAt` column use that same value. The UTC cutoff is SQL-owned, not the
caller's `@Now`. The public method signature and SQL input parameter are retained;
neither supplies receipt eligibility. No query, claim, or mutation time authority
is transferred to the host wall clock.

## Fail-closed receipt

The list-only protocol has the original 21 snapshot columns followed by
`ObservedAt` (typed `DateTimeOffset`, offset zero). Other receipt shapes do not
change. Admission requires exact column count, names and order, a typed cutoff
schema even for an empty page, a non-null UTC cutoff per row, one identical cutoff
throughout that page, and `NextAttemptAt <= ObservedAt`. Pending or dispatched
status, bounded page size, strict SQL-Guid cursor order and the prohibition on
additional result sets remain mandatory. Empty valid pages need no synthetic row
or caller-clock fallback. Separate invocations may capture different cutoffs.

A client behind SQL can now accept genuinely due rows. A client ahead of SQL
cannot admit a database-future row just because it falls before the local clock.
This does not correct an inaccurate database clock; SQL clock synchronization and
monitoring remain operational requirements. The parser never fabricates a claim.
Deletion still requires the unchanged ID/revision CAS claim and verified receipt;
registration, recovery deadlines, retry authority and Git compare-and-swap are
unchanged.

The startup validator requires the active projection to be adjacent to the
reviewed source and database-due predicate. Line comments, nested block comments
and string literals cannot supply the fragment. This is a narrowly scoped drift
check, not a semantic proof of arbitrary T-SQL or a substitute for controlled
schema permissions, reviewed migrations and live SQL acceptance.

## Coordinated deployment and rollback

This is an intentionally incompatible result-shape update. Do not mix old and new
readers while retention workers are active:

1. Drain/fence retention processing on every instance using the deployment's
   approved controls. Account for in-flight claims, dispatches and recovery windows;
   do not erase durable retention records, leases, revisions or Git references.
2. Apply the reviewed schema change with the authorized migration principal. Only
   the ready-list SELECT appends its captured cutoff; SQL mutation procedures,
   permissions and table data are not altered by this change.
3. Deploy the matching binary, run startup contract validation and verify an empty
   and non-empty 22-column ready page, typed UTC cutoff, cursor paging and database
   clock-skew cases in the real environment. Startup failure keeps workers fenced.
4. Resume only after readiness and operational acceptance have succeeded. Observe
   ready-page errors, backlog and dispatch recovery; do not mask malformed receipts.

The old reader rejects 22 columns; the new reader rejects legacy 21 columns and
its startup validator rejects the legacy procedure. There is no silent fallback.
Rollback must again drain/fence all workers and restore a matching reviewed schema
and binary together. Do not roll back durable state or reinterpret an unknown
commit result as success. Follow deployment-specific recovery controls rather than
assuming an atomic application/schema upgrade.

## Local evidence and limits

Regression tests invoke the production ready-page parser via `DbDataReader` using
typed `DataTableReader` receipts, not a duplicate admission algorithm. The prepared
negative baseline mechanically extracts the old loop and generalizes reader
signatures; it is textually reversible but not byte-identical to the prior store.
Protocol-aware time-behavior fixtures follow the checked-in SQL's 21/22-column
metadata while keeping the same times and expected outcomes. Explicit new-protocol
negative tests are separate from the demonstrated caller-clock behavior gap.

These are local parser/startup contracts, not live SQL execution, skew, concurrency,
transaction or deployment acceptance. Existing Windows TLS failures remain open;
no production acceptance is claimed. The Replay tuple remains:

`openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`

Overall: **repository/local contract NOT passed; live production acceptance pending**.
