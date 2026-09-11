# Deferred source recovery and durable lease revocation

## Contract

Recovering an interrupted source integration replays the exact patch before observing
user cancellation at the source-integration boundary. That deferral is not permission
to continue replay after the worker loses its durable job lease.

Each managed job generation now has a separate, managed-only lease-revocation signal.
Deferred orchestration links host cancellation and that signal, while the existing
SourceIntegrationCancellationToken still carries user/source cancellation. Ordinary
(non-deferred) execution and approval decisions retain their existing cancellation
wiring. CancellationRequested does not revoke a lease: deferred recovery continues
renewing and can settle as Cancelled at integration. A subsequent real loss must still
cancel orchestration even if the user/source signal was already cancelled.

The manager signals revocation after fencing the local state and clearing the matching
lease on heartbeat Lost/unknown/renewal error, rejected fenced persistence, authoritative
terminal supersession and different-generation cancellation reconciliation. The run
lease-loss catch also clears/signals its remaining local lease. Exact-instance cache
eviction before rejected-save cancellation is preserved. Same-generation user
cancellation remains distinct. Store/SQL owner, fencing token, status and expiry checks,
source recovery policy, action-journal identity and the Replay tuple are unchanged.

Both cancellation sources use synchronous Cancel(false). Callback AggregateExceptions
are contained only after cancellation is recorded, and both sources are attempted;
a callback failure cannot replace a rejected-write lease-loss exception. Revocation
callbacks are signalled before user/source callbacks. A renewal exception retains
priority over callback diagnostics. Non-heartbeat failures have a distinct revocation
template and share the existing one-queued-or-running physical diagnostic slot per
manager with heartbeat failures. No inline logging fallback or ExecutionContext flow.

The new source has the managed generation's lifetime, no timer, no WaitHandle access
and no asynchronous cancellation/disposal task. Linked orchestration registrations are
disposed with their existing execution scope. No premature source disposal is added.

## Failure-first verification

22 new public Start/Create/Stop lifecycle cases use the existing in-memory durable
lease and action-journal fixtures. Before repair, all 17 revocation cases fail because
the recovered orchestration token is not cancelled; five controls pass. Frozen cases
cover Lost, unknown renewal status, provider renewal exception, rejected progress save,
different-generation cancellation reconciliation, ordinary/OCE callback failures on
both sources, user cancellation followed by actual loss, remote/local user cancellation
with continued renewal and Cancelled settlement, and host shutdown.

Assertions capture revocation before shutdown/release, cooperative execution settlement,
both cancellation callbacks, no continuation past the held integration boundary, no
leased writes after loss, no false terminal RunAttempt transition and preserved
lease-loss/public cancellation outcomes. Existing authority-reconciliation, ordinary
run/decision, diagnostic and source-recovery regressions remain selected unchanged.
The dedicated new authority-terminal path is not independently injected: that branch
is wired consistently and retains its inherited regression coverage.

## Limits

Cancellation is cooperative, not a guarantee that arbitrary side effects stop instantly.
A synchronously blocking callback can still hold the cancellation caller; this repair
contains exceptions, not blocking callbacks. Provider renewal deadlines, late provider
results, physical I/O ownership, other user-cancellation callback sites and durable
provider conformance remain separate gaps. No distributed clock or live SQL guarantee.

repository/local contract passed; live production acceptance pending

This scoped conclusion is not an overall production acceptance. Historical unresolved
repository failures, independently fresh dependency-feed evidence, archive retention
compliance and real GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance remain open.

## First-party reference

Microsoft .NET 10 CancellationTokenSource.CreateLinkedTokenSource and Cancel API docs,
verified over TLS without redirects; bodies were not copied into the repository:
https://learn.microsoft.com/en-us/dotnet/api/system.threading.cancellationtokensource.createlinkedtokensource?view=net-10.0
https://learn.microsoft.com/en-us/dotnet/api/system.threading.cancellationtokensource.cancel?view=net-10.0
