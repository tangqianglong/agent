# Durable heartbeat cancellation callback failures

## Contract

A durable run and a durable decision share the lease heartbeat. When renewal reports
loss, the matching owner/fencing token is revoked before execution cancellation.
CancellationRequested records the job flag and requests cancellation; a recovered
source integration can defer orchestration cancellation while its heartbeat continues.
Unknown renewal statuses remain fail-closed. No store, fencing or Replay tuple changes.

Execution code can register cancellation callbacks. CancellationTokenSource.Cancel()
invokes callbacks synchronously and aggregates callback exceptions after requesting
cancellation. An exception from such a callback must not terminate the durable worker
claim loop, prevent completion bookkeeping or stop deferred source-settlement renewal.
The heartbeat now catches only AggregateException, and only while its cancellation
source records cancellation. The existing status transition and continuation decision
remain authoritative. Invalid/disposed-source exceptions are not hidden.

Callback failures use a distinct best-effort error template with the job ID and the
original AggregateException. If renewal and cancellation callbacks both fail, the
original renewal exception has diagnostic priority. Both kinds share the existing
one-queued-or-running physical diagnostic slot per manager. A blocked or throwing
logger neither vetoes cancellation nor delays worker progression. No inline fallback
or worker ExecutionContext flow is introduced; physical callback return releases the slot.

## Verification

Public Start/Create/Stop lifecycle tests exercise Lost, CancellationRequested, unknown
status and renewal exception; ordinary, unrelated cancellation and nested-aggregate
callback failures; multiple throwing callbacks plus a succeeding callback; continued
processing of a second job; no leased writes after loss; throwing/cancelling/blocked
logging; and recovered source integration that keeps renewing after cancellation.
Registrations stay alive until teardown so assertions do not depend on callback
registration/disposal races. Nonthrowing controls and existing healthy renewal tests
remain selected. Test code uses the existing in-memory durable fixtures, not live SQL.

The authoritative pre-repair run has 14 failures and 3 passing controls. Two preceding
new-test builds failed only for missing namespace imports and executed no tests;
imports were corrected before the test run, with all assertion lines unchanged.

## Limits

This is exception containment, not asynchronous callback isolation. A callback that
blocks synchronously can still hold the heartbeat. Other cancellation sites, other
logger/metric callbacks, provider I/O, source lifetimes and renewal deadlines are not
changed. The diagnostic is best-effort, not a durable audit or a global memory bound.
Exceptions or one blocked diagnostic may retain state. No late-provider-return or
live database/cluster/fencing-conformance claim is made.

repository/local contract passed; live production acceptance pending

This scoped contract does not resolve inherited repository failures or establish
production acceptance. Real GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR and provider
acceptance, independently fresh dependency feeds and retention-policy compliance
remain separate gates.

## First-party reference

Microsoft .NET 10 CancellationTokenSource.Cancel API documentation, verified over TLS:
https://learn.microsoft.com/en-us/dotnet/api/system.threading.cancellationtokensource.cancel?view=net-10.0
