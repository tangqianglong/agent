# Consistent success admission for dotnet tests

A successful process status and a positive console test total alone are not enough
for the Agent to accept its test gate. `CommandResult.IsSuccess` remains a general
status-only property; `DotnetTool.TestAsync` now admits each test result before that
property reaches `ValidationSummary` and the orchestrator.

## Success requires consistent observations

For a result whose process status is `Succeeded`, require all of:

- A positive discovered-test total, preserving the existing no-tests rejection.
- An actual reported exit code of zero. Missing or nonzero exit codes cannot
  support a successful test gate, even if the status field says `Succeeded`.
- All four parsed counters present and nonnegative; passed + failed + skipped
  equals total. Widen to `long` before addition so valid individual `int` values
  cannot overflow this consistency check.
- Zero reported failed tests.

Reject contradictions by changing status to `Failed` and appending a fixed
construction-time-bounded diagnostic. Preserve the original exit code (including
null), duration and parsed counters as diagnostic observations. Do not fabricate a
process exit or treat those counters as authenticated/complete success evidence.
The existing no-tests diagnostic stays unchanged. At tiny output limits the
message may truncate; non-success status remains authoritative.

The check runs on configured, fallback and every discovered project result,
including results returned by durable dispatch. Individually contradictory project
counts cannot compensate into a passing aggregate. Ordinary failure still permits
remaining projects to execute once. Numeric overflow retains the separate checked,
fail-closed aggregation contract and stops later dispatch as before. A failed
aggregate now preserves a missing exit code instead of converting it to zero.

Already non-successful process results keep their Failed/TimedOut/Cancelled status,
exit code and captured evidence. Cancellation and unrelated exceptions still
propagate. No command arguments/order/action keys/public signatures/handler version,
parser grammar/first-match order or replay identity changes. All-skipped summaries
with a positive consistent total retain the existing discovery policy: this change
is not a new requirement that at least one test pass.

## Verification scope

The frozen public-path suite covers both direct and durable dispatch through all
three routes, six contradictory-success cases, coherent ordinary/all-skipped/int
boundary controls, existing failures with present/missing exits, compensating
multi-project errors, output bounds, cancellation, unrelated exceptions and
simulated receipt reuse. The reuse fixture is an in-memory cache with a recording
shell, not live journal/process/provider acceptance. Broader existing durable
executor and orchestration contracts are validated separately.

The previous27 aggregate-overflow cases are retained with all assertions. Their
result factory now uses coherent passing counts for total overflow. Isolated other
counter overflows use explicitly already-failed results, so independent checked
arithmetic is still tested without relying on contradictory success being admitted.
These rebased27 pass on the original Round590 production source before this repair.

Console summaries are unauthenticated and the bounded parser still selects one
supported summary using its established order. This check does not authenticate
output, reconcile multiple summary records, replace results with TRX evidence or
prove that a real external test/provider/journal run succeeded. Those limitations
must not be hidden by local green tests.

Replay remains:

```text
openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec
```

## Primary references

Microsoft's [VSTest command-line documentation](https://github.com/microsoft/vstest/blob/main/docs/commandline.md)
describes zero as successful completion with all executed tests passed and one as
failure. Read via bounded certificate-verified HTTPS on 2026-09-10 UTC. This
explains upstream process semantics; it does not prove local adapter correctness.
The extra count/exit consistency admission here is an Agent fail-closed contract,
proved by frozen repository regressions rather than by the upstream documentation.

Selected local validation does not imply full repository or live production
acceptance. Known unrelated failures and remote acceptance remain pending.
