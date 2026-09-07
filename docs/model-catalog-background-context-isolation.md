# Shared model catalog background context isolation

The singleton `OpenAIModelCatalogService` owns one physical refresh shared by multiple callers. An initiating caller can cancel its own wait while transport work, timeout signaling and cleanup remain alive. Those shared operations must not capture that caller's ambient request/tenant `AsyncLocal`, `Activity.Current`, or logger scopes.

## Scheduling boundary

- `CreateRefreshOperation` synchronously schedules the physical `Task.Run`, soft/hard deadline timers, soft cancellation coroutine and background fault observation with ExecutionContext flow suppressed.
- `ObserveRefreshSettlement` independently suppresses capture when registering its continuation and uses `TaskScheduler.Default` without `ExecuteSynchronously`. Suppression alone leaves current synchronous ambient values intact; an inline completed/pending-task continuation could therefore still run in a registering/completing caller's context.
- The helper preserves already-suppressed flow and restores flow synchronously on scope exit. It contains no await. Do not place arbitrary asynchronous work or callback invocation inside this helper and assume it clears current context.
- Public caller waiting stays outside suppression. Explicit configured endpoint, bearer authentication, payload bounds and cached selection remain unchanged. No request context is required for the physical HTTP call.

## Unchanged ownership and fail-closed behavior

The refresh slot is still released only by actual physical settlement, not caller cancellation or a soft/hard timeout. Noncooperative transport cannot cause unbounded replacement physical calls. Soft timeout/cancellation grace, callback settlement, resource release, exception handling, logger isolation and cache publication are unchanged. This change does not add a hard wall-clock guarantee for a noncooperative provider and does not alter Replay or NuGet policies.

## Regression coverage

`OpenAIModelCatalogExecutionContextTests` supplies 20 cases: 8 actual public shared-refresh cases (normal/already-suppressed scheduling, canceled/surviving caller, synchronous/asynchronous transport); 4 actual soft-deadline/callback fault cases; 8 deterministic real private settlement-observer cases (already-completed/pending antecedent, normal/already-suppressed flow, throwing/nonthrowing cleanup callback). The private fixtures use UnsafeRegister to measure the cleanup executor rather than a captured fixture context. They do not substitute a fake observer.

The tests check request sentinel, Activity and LoggerExternalScopeProvider isolation; caller context/flow restoration; single-flight ownership and cache reuse; canceled caller not canceling shared work; and warning/critical diagnostic execution context. Fixture gates are released in finally and owned physical/waiter tasks and settlement are boundedly observed. The same test source is used for baseline and fixed builds.

These are local managed-handler/observer contracts, not a heap-retention measurement or live provider/TLS acceptance. No broader app-wide ambient-state isolation claim is made. Review other shared-background owners separately; explicit closures can still retain references independently of ExecutionContext.

## Primary references

Pinned .NET runtime v10.0.0 `ExecutionContext.cs` (Capture, ShallowClone, SuppressFlow) and `Task.cs` (task capture and continuation scheduling), plus Microsoft SuppressFlow documentation, are retained with verified HTTPS retrieval metadata in the classified Round430 research archive. This pinned source is not a latest-version assertion.

Overall: **repository/local contract NOT passed; live production acceptance pending**. The existing 24 Windows TLS failures, disconnected Node candidate, and real SQL/GitHub/Azure/Kubernetes/OIDC/Sigstore/GHCR acceptance remain open. CRM is not part of this change.
