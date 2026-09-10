# Fail-closed dotnet test-result aggregation

`DotnetTool` discovers and runs test projects under stable per-project action keys.
Its aggregate must remain non-successful when project counters or cumulative
duration cannot be represented. Numeric failure must not erase all captured
project evidence by escaping as an unclassified `OverflowException`.

The original implementation already used checked arithmetic and failed the outer
run; this change repairs structured failure handling, not a prior success bypass.

## Rejection contract

- Keep checked additions for duration ticks and all four counters. Compute proposed
  values in locals and assign the cumulative fields only after every addition
  succeeds. No unchecked wrapping, saturation, fabricated maximum or retry.
- Capture the current project's output through the existing bounded buffers. Catch
  only `OverflowException` from numeric aggregation, latch rejection and append a
  fixed diagnostic through the same construction-time output policy.
- Stop dispatching later projects, as the original escaping overflow did. Ordinary
  process failures still allow remaining projects to run; their behavior is not
  conflated with numeric rejection. Cancellation and unrelated exceptions retain
  their existing propagation paths.
- Return the first non-success process status/available exit code if one exists.
  Otherwise synthesize `Failed` with a null exit code: no physical process exit
  code is invented for an aggregate-only failure.
- Set **all four aggregate counters to null** on rejection. Do not expose a mixture
  of accepted, partially accumulated or wrapped numbers as complete test evidence.
- `Duration` retains only the fully accepted prefix, before the rejected project.
  It is not the total attempted elapsed time. The diagnostic explicitly says so;
  the rejection branch never advances duration alone before a later counter fails.
- Both output streams, including diagnostics, retain the construction-time length
  limit. At very small limits the explanatory text may be truncated; failure status
  and unavailable counts remain authoritative. No new output or cache root is used.

`Arguments` retains its existing planned-cohort label (`test (N projects)`); it is
not an assertion that every discovered project was dispatched. On rejection the
fixed diagnostic states that remaining projects were not dispatched.

## Verification and compatibility

The 27 frozen public `TestAsync` regressions cover each counter overflow through
both direct-shell and durable-dispatch paths, duration overflow, failure/timeout/
cancellation status precedence, output limits 1/80/512 and construction-time policy,
ordinary multi-project aggregation, exact representable limits, cancellation,
unrelated dispatch exceptions and stable durable request identities.

Original source: seven passed and 20 failed, each failure containing the actual
`OverflowException`. Identical tests after the fix: 27 passed. The durability fixture
uses the real tool request/dispatcher boundary with an in-memory **simulated receipt
cache** and a recording shell. Its replay/reuse checks are not proof of a real
journal, provider or process run. Broader existing durable-executor and process
cleanup regressions are run separately; no live infrastructure acceptance is implied.

The prior bounded summary parser and no-tests gate are unchanged. Counter-sum
consistency and reconciliation of a console failed-count against a process exit
code are not newly implemented here. Console text is not authenticated evidence.
Public tool signatures, command arguments, ordering, action keys, input identity,
handler version, shell dispatch and dependencies are unchanged. Replay remains:

```text
openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec
```

These are selected repository/local contracts. Unrelated known failures and live
production acceptance remain pending.

## Primary reference

Microsoft C# language reference, [checked and unchecked statements](https://learn.microsoft.com/en-us/dotnet/csharp/language-reference/statements/checked-and-unchecked),
read 2026-09-10 via bounded certificate-verified HTTPS. Checked runtime overflow
throws rather than wrapping; local regression evidence, not that reference, proves
this repository's failure-handling behavior.
