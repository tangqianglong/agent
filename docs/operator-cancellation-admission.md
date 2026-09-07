# Operator cancellation admission

The main operator resolver observes caller cancellation before configured authentication or
central revocation lookup, and again after fresh/cached central lookup succeeds. Credential
coverage observes cancellation at entry and after the central lookup. Observed cancellation
throws `OperationCanceledException` with the caller token, rather than returning authenticated
credentials or publishing coverage. The existing middleware/controller/health-check paths
propagate it instead of classifying it as missing credentials or ledger unavailability.

This closes an admission race: forwarding a token to I/O does not guarantee a canceled task;
a successful result can race cancellation. An already successful cached Task can also return
from `WaitAsync` without observing a canceled token. A completed result is therefore not
proof that the caller remains interested in the operation.

## Preserved contracts

- Central lookup still uses the existing per-request Task; no additional query, cross-request
  cache, detached task, retry, new timeout, or background continuation is introduced.
- The existing return-time configured validity check and sticky invalid request state remain.
- Uncanceled centrally revoked credentials remain 401; malformed snapshots, source failure,
  and source-internal cancellation without caller cancellation remain fail-closed 503.
- The production-required SQL mode, revocation protocol, roles, scope, authorization hash,
  rate limits, configuration, dependency locks, and Replay tuple are unchanged.

## Regression evidence

`OperatorCancellationAdmissionTests` uses the real resolver, middleware, four controller
operations, and health check. A deferred in-memory source deliberately returns success after
the caller cancels, representing the completion/cancellation race. No SQL service is contacted.

The same 23 cases fail 17 times with the preceding implementation, with six uncanceled
controls passing. The failing cases cover pre-canceled configured/SQL/cached authentication,
post-observation cached completion, pending authentication, middleware next admission,
list/get/grant/deny store admission, pre-canceled coverage (including disabled mode), pending
coverage, and health publication. Controls cover successful authentication/cache/health and
four distinct fail-closed source outcomes. No concurrent access to one HttpContext is required.

## Limits

These are cancellation observation points, not an atomic cancellation/authorization/store
transaction. Cancellation after the last observation can still race downstream work, whose
own token handling remains necessary. Already committed decisions are not rolled back.
A noncooperative pending source is still awaited; this change does not promise prompt
cancellation of arbitrary source implementations or prove real SQL cancellation behavior.
Request cancellation is not credential revocation and does not alter the ledger or poison
otherwise valid configured credentials for other callers. Existing query failures are not
reclassified solely because caller cancellation also happens.

Windows TLS integration failures and live production acceptance remain open. This local
regression suite does not establish SQL/OIDC/TLS or production acceptance.

## Primary references

- Microsoft: cooperative cancellation in managed threads:
  https://learn.microsoft.com/en-us/dotnet/standard/threading/cancellation-in-managed-threads
- .NET runtime v10.0.0 `Future.cs`, `Task<TResult>.WaitAsync` completed-task path:
  https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.Private.CoreLib/src/System/Threading/Tasks/Future.cs

References explain the cancellation model; the defect and fix are established by the local
same-source regression, not by assuming that a reference implementation matches our runtime.
No external implementation code was copied into the production fix.
