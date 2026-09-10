# Provider diagnostic fault boundary

`AgentChatCompletionProvider` treats route/fallback/disposal logging as best-effort
diagnostics. A logger exception must not become a model-discovery, provider-transport,
or execution failure. This boundary is not an audit-write success guarantee.

## Scope and invariants

- Only the existing warning/information emissions are wrapped in the existing
  `TryLog` helper. Discovery, routing, client construction, cache admission, and
  selection remain outside this boundary.
- A discovered route or configured fallback can complete even when a diagnostic
  sink throws. Healthy sinks still receive the existing structured events.
- Existing catalog fallback eligibility is unchanged: a configured nonblank model
  is required; only the existing HTTP/data/JSON/internal task-cancellation/timeout
  categories qualify. Integrity/security/disposed failures propagate; exclusions,
  factory failure, and capacity limits still reject admission.
- The real caller token remains authoritative. Catalog cancellation is rethrown
  unchanged. Warning-path cancellation reaches the existing pinned-client check;
  after successful-route logging the caller token is checked again. A diagnostic
  callback that cancels the caller and throws using an unrelated token cannot
  replace caller-token identity or turn a canceled operation into a success.
- The logging boundary does not imply exactly-once durable journal acceptance,
  guaranteed observability, or suppression of failures elsewhere in the agent.
- Cache policy, lifetime/disposal ownership, endpoint/credential binding, public
  signatures, model eligibility, UTC/TTL semantics, and Replay are unchanged.

## Regression proof

The new integration class `AgentChatCompletionProviderLoggingBoundaryTests` uses
existing dependencies; no package or project reference was added. An initial
UnitTests placement could not compile concrete `LoggerFactory`; it was moved to
IntegrationTests before test freeze and runtime execution. That compile failure
is not counted as a RED regression result.

The 27 frozen cases first ran against the unchanged production source: 11 passed
and 16 failed. Failures include real `LoggerFactory` sink aggregation aborting
both discovered/fallback routes and actual SemanticKernel/OpenAI-adapter dispatch,
five existing fallback categories, concurrent reuse, and cancellation identity.
The control confirms the real logging factory propagates sink failure. Positive
coverage also checks healthy structured logging, one cached transport, all
transport-disposal attempts, native errors, exclusions, and cache capacity.

The adapter tests use the real `SemanticKernelJsonClient` and `AgentKernelFactory`
with an in-memory HTTP handler. They require one completion, one consumed call,
one HTTP dispatch, the expected selected model, and transport disposal. They do
not contact a live model endpoint. Final GREEN and broader Gate results are kept
with the scoped round evidence. After the narrow repair, the same 27 frozen cases
passed (same test IDs/source hash). Broader validation passed 342 unit cases and
5 endpoint cases: 374 unique cases including the new 27, not a full-suite claim.
Release build and nine repository Gates passed. The direct/transitive NuGet audit
reported no vulnerabilities in 23 existing cached project assets; vulnerability
source freshness was not independently attested. Do not infer global acceptance
from this scope.

## Operational limits

Logging sinks must still be monitored and repaired: best-effort diagnostics can
be lost during a sink outage. No recursive attempt to log a logger failure is made.
This change does not provide a log-delivery health signal or bypass any security
or durable-audit requirement. Real provider and deployment acceptance remain
pending; independent known repository failures are not waived.

Replay tuple remains exactly:

```text
openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec
```
