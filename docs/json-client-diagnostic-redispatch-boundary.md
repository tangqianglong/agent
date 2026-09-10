# JSON-client diagnostic failures must not decide dispatch or recovery

## Failure and repair boundary

A successful legacy completion was logged inside the same try/catch that classifies
model output. A logging sink throwing IOException or JsonException could therefore
cause an already-observed completion to be rejected, its model excluded, and another
possibly billable request sent. A schema-shaped logging exception could flip the
structured-output compatibility flag. A foreign-token cancellation from logging
could incorrectly report an unknown provider outcome or replace caller cancellation.

Durable diagnostics could similarly interrupt raw-checkpoint recovery, rejection
persistence, or return of an already verified result. Error logging could mask the
original transport, admission, size-limit, or journal failure.

The repair reuses the existing `TryLog` helper around 17 synchronous diagnostic
emissions: six in durable completion/recovery and eleven in legacy completion/error
handling. The helper does not enclose parsing, journal writes, routing, authorization,
budget consumption, or provider execution. No new broad provider catch is added.

The real caller token is checked after successful legacy-completion logging,
after durable raw-checkpoint logging, and after verified-cache logging. The raw
checkpoint check stays outside the journal checkpoint catch blocks: cancellation
must not manufacture an unknown-dispatch checkpoint failure. The cache-return check
is at the caller immediately after the verified reader returns, preserving the
original private reader signature as well as all public interfaces. Existing payload
admission regressions bind that private reader to isolate its allocation boundary.

## Regression evidence

`SemanticKernelJsonClientLoggingBoundaryTests` contains 31 cases, frozen before
production edits. The authoritative original-source run was 5 passed / 26 failed;
the same frozen source and discovered test IDs then passed 31 / 31 after repair.
An earlier raw-limit fixture incorrectly exercised fresh oversized provider output,
which uses the existing billed definitive-failure path before raw checkpointing.
That setup was corrected, rebuilt, refrozen and rerun against unchanged production
source before the repair. The initial setup error is not production regression proof.
The first repair also exposed 29 existing payload-admission delegate-binding failures
in the broader regression run. The production private-reader signature was restored
and cancellation checked at its caller instead; existing tests were not modified.

Coverage includes:

- Four diagnostic exception shapes after legacy success; one dispatch, budget charge,
  and route selection, without new model exclusions or structured-output changes.
- Actual Microsoft LoggerFactory with failing and healthy sinks, and the real
  SemanticKernel/OpenAI HTTP adapter using an in-memory handler: legacy and durable
  completion, durable replay, one HTTP dispatch and one transport disposal.
- Genuine invalid-JSON retry and schema-compatibility fallback, retaining their
  existing exclusion and structured-output behavior even when warnings fail.
- Seven native legacy provider/transport/body-limit/buffer-admission failures,
  retaining the same original inner exception and no automatic resend; budget
  exhaustion still denies dispatch.
- Durable JSON, recovered raw-size, and canonical-size rejection diagnostics,
  retaining the exact rejection code, checkpointed raw/hash and settled token facts.
  The recovered-size test presents an internally hash-consistent stored payload
  above the local limit, not a fresh oversized provider result.
- Durable schema fallback and replay; original raw-write, rejection-write and
  verification failures; verified-cache hash conflict; indeterminate quarantine.
- Real caller cancellation with and without an unrelated-token diagnostic exception
  at legacy success, raw checkpoint and verified-cache return. Recovery reuses the
  durable result without extra dispatch, raw settlement, verification or budget use.

The narrow journal fake checks lease identity and transition preconditions but is
not SQL, distributed fencing, concurrent-store or crash-durability acceptance. The
HTTP handler does not contact a live provider. Synchronously blocking sinks and the
separate background cancellation-observer diagnostic are outside this repair.

## Preserved contracts and acceptance limits

Fallback categories, retry policy, parser contracts, model routing/cache freshness,
lease rules, token budgets, credentials, package references and public signatures
are unchanged. The Replay tuple remains exactly:

```text
openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec
```

The .NET runtime Microsoft.Extensions.Logging `Logger.cs` implementation was checked
using a bounded, certificate-verified HTTPS read of the official dotnet/runtime
repository. It aggregates sink exceptions. This is implementation context only;
the local frozen RED/GREEN tests establish the selected dispatch/recovery impact.
No unsupported web line-number or source-citation claim is used.

This selected repository/local diagnostic-boundary contract passed. It does not
waive unrelated failing or unexecuted tests, independently attest vulnerability-feed
freshness, repair GitHub billing restrictions, or establish live GitHub/Azure/
Kubernetes/SQL/OIDC/Sigstore/GHCR/provider acceptance.

Overall: **repository/local contract NOT passed; live production acceptance pending**.
