# Docker runtime admission rejects undefined enum inputs

Both the real Docker daemon admission gate and the development allow-all implementation validate
operation and freshness before timestamps, cache access, single-flight joining, probe execution,
transition logging or denial metrics. The shared explicit allowlist accepts exactly the six
established operations and two freshness modes. Undefined values throw ArgumentOutOfRangeException
with the original parameter name and boxed enum value; operation validation precedes freshness.
A pre-cancelled caller still receives cancellation with its original token before input validation.

## Why the boundary matters

Previously an undefined operation could inherit accepted daemon evidence (or bypass admission in
the development implementation). Undefined freshness in the real gate could never satisfy CanUse,
so it repeatedly started probes until its caller cancelled; the bypass implementation accepted it.
The defect was reproduced through the real gate classes with controlled IDockerDaemonProbe objects,
not against a live Docker daemon. This is an in-process typed API robustness boundary, not evidence
of a remotely reachable exploit, real daemon storm or production acceptance.

## Verification design

Round437 adds65 cases:32 cold/warm invalid-input cases across both implementations and integer
boundaries;2 both-invalid precedence cases;2 invalid calls while a physical probe is blocked;
24 valid operation/freshness pairs;4 pre-cancelled calls;1 complete enum-matrix control. Test source
is identical in baseline and fixed phases. The probe cancels the original test caller on its third
extra probe to bound the old invalid-freshness loop without adding a production timeout. Case output
records the actual extra probe count and whether invalid work completed before the blocked probe
was released. Tests release every gate, await started checks and a final valid fresh check to settle
shared work even after baseline failure. Invalid inputs must cause no extra probes, logs or denial
measurements and must not poison a later valid call. Full-suite outcomes remain separate evidence.

Known-input cache freshness, single-flight coalescing, shared-probe ownership, cancellation,
fail-closed daemon-status mapping and bounded diagnostic tags are unchanged. CanUse still returns
false for unknown freshness as defense in depth. No scheduling or cancellation-registration change
is involved. Future enum additions require an explicit admission-policy and test-matrix update.

## Full-suite metric-test correction

The first full unit run exposed an additional real failure in the existing bounded-tag test:
it passed `int.MaxValue` through CheckAsync, which now rejects unknown inputs before metric
emission. That failed attempt is retained (3130 passed / 15 failed / 4 skipped), not relabeled
as a passing baseline. The existing test still asserts the exact `unknown` fallback, reason and
two-tag cardinality by invoking the unchanged private RecordDenied emission boundary. It also
checks a real supported-operation rejection and its exact bounded tags through CheckAsync.
The test joins the existing nonparallel metrics collection to isolate the process-wide listener.
No product method visibility, metric normalization, failure skip or admission validation is relaxed.
The corrected test source is used on both original and fixed production code in separately
recorded final v3 builds/runs; the original 65 input-validation cases remain byte-identical.
The isolated v2 metric baseline also exposed a fixture initialization error: its listener read
a diagnostics counter field from a publication callback before static initialization assigned it.
The final fixture captures the counter name before subscribing. The failed v2 TRX is retained;
this is a fixture lifecycle correction, not a production diagnostics change.

## References and remaining boundaries

Pinned dotnet/runtime v10.0.0 RateLimiter.cs validates arguments at entry before core admission;
Microsoft's Parameter Design guidance calls for validating enum inputs with explicit range checks.
These are inspected first-party references, not identical cancellation-ordering or latest-version
claims. This gate preserves its own established pre-cancelled-call behavior. Inputs already in the
known range do not become safe solely because they pass this validation; daemon identity and all
existing fail-closed checks still apply. This is not a bound on every legitimate fresh-probe workload.

CRM and user files were not moved/deleted or operated. Denied431 catalog scheduling and410 native
loading remain untouched;14 unit failures,24 Windows TLS integration failures and all skips remain
open. Node candidate integration and live GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR/Collector
acceptance are pending. Strict lockfiles and NuGet direct/transitive vulnerability audit remain.
Replay is unchanged:
`openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`.
Overall: **repository/local contract NOT passed; live production acceptance pending**.
