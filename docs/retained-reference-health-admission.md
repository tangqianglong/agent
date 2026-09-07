# Retained-reference health receipt admission

The SQL store admits health data only after the existing exact schema, types,
single-receipt and no-additional-result-set checks have succeeded. A well-typed
receipt alone is not evidence that its counters and database cutoff are valid.

## Request and response boundaries

`GetHealthAsync` accepts `readyCountLimit` from1 through1,000,001, inclusive,
matching `agent.GetRetainedGitReferenceHealth`. An invalid bound fails before
connection-string parsing or any SQL/network operation.

Both `ReadyCount` and `ManualRecoveryCount` must be nonnegative and no greater
than the requested limit. The procedure counts `TOP (@ReadyCountLimit)` rows
separately for these two counters. Counts equal to the limit are valid bounded
observations, not proof of an exact global backlog size.

`ObservedAt` must have UTC offset zero: it is the procedure's directly captured
`SYSUTCDATETIME()` value assigned to `datetimeoffset(7)`. If present,
`OldestReadyAt` must be no later than that same database cutoff. Compare instants,
not stored offsets: a nonzero offset on `OldestReadyAt` remains valid. The store
does not compare this receipt with the caller clock or introduce an invented
freshness tolerance.

These checks throw `RetainedGitReferenceStoreUnavailableException` rather than
fabricating healthy values. The existing `CommitRetentionHealthCheck` maps the
failure to Unhealthy with its generic inspection-failure description and no
unsupported receipt data. Valid receipts retain the configured backlog threshold
and manual-recovery priority. Reader disposal, cancellation, outer exception
mapping and the existing recovery deadline remain unchanged.

## Preserve concurrency tolerance

The two counts and the minimum readiness time come from separate READPAST
statements, not a single atomic consistent snapshot. Do not enforce
`ReadyCount == 0` if and only if `OldestReadyAt` is null. Both a positive count
with null oldest time and a zero count with a non-null oldest time remain valid.
Locks and concurrent updates may affect observations. These checks do not prove
exact backlog size, absolute freshness, server trustworthiness or transaction
consistency.

This change adds no SQL/schema migration and changes neither SQL mutations,
ID/revision CAS, the ready-page database clock, retry policy nor Replay tuple.
The existing coordinated ready-page schema rollout requirements still apply.

## Evidence and limits

The52-case regression source exercises the actual production query/parser via
a typed DbCommand/DataTableReader fixture. Composition cases use the real
CommitRetentionHealthCheck, not a copy of its status algorithm. A mechanically
reversible pass-through seam makes the same tests runnable before the fix;
the prepared baseline is not a byte-identical checkout.

Before the fix,27 assertions failed and25 controls passed:19 direct admission
negatives,6 health-composition negatives and2 public upper-bound negatives.
Of the6 composition cases,4 were falsely Healthy,1 was Degraded, and1 was
already Unhealthy for the wrong reason while exposing unsupported data.
Do not describe all27 failures as false-healthy results.

Controls cover zero/inclusive bounds, offsets and one-tick time boundaries,
non-atomic observations, caller clock skew, thresholds and manual-recovery
priority. Public-bound tests use invalid connection-string syntax so that no
network or TLS endpoint is contacted. No existing test or skip is removed.

Fixtures and local Gates are not live SqlClient/TDS, encrypted SQL, connection
pool, transaction, deployment or production acceptance. Real matched binary and
schema acceptance against the intended encrypted SQL endpoint remains required,
including malformed receipt rejection, valid concurrent observations, resource
cleanup and operational recovery.

Overall status: **repository/local contract NOT passed; live production
acceptance pending**. The24 existing Windows TLS failures and other live
acceptance requirements remain open.
