# Bounded dotnet test-summary parsing

`DotnetTool` parses captured command output for test counts on its configured,
fallback and discovered-project `TestAsync` paths. Treat that text as untrusted:
it must not trigger expensive backtracking, leak parsing exceptions or retain
unverified prepopulated counts as test-discovery evidence.

## Admission and failure behavior

- Clear all four nullable test counters before examining a new summary.
- Reject stdout or stderr longer than `AgentOptions.MaximumCommandOutputLength`
  (150,000 UTF-16 code units per stream), before constructing the combined text.
  Exactly-at-limit streams remain eligible. The concatenation is therefore at
  most 300,001 code units, including the existing newline separator. This bounds
  parser work; it does not prevent an upstream caller allocating its input strings.
- Use two fixed readonly expressions with `NonBacktracking` and an explicit
  250 ms timeout per match. Preserve the original pattern text, capture names,
  IgnoreCase/Singleline/CultureInvariant options, failed-first pattern precedence,
  and first-match behavior. The fallback pattern is tried only when the first
  pattern has no match, not after an invalid counter or timeout.
- Validate all four captures with invariant `int.TryParse` and `NumberStyles.None`.
  Overflow and unsupported digit representations reject the entire summary without
  throwing or exposing partially parsed counts. Assign counts only after all four
  conversions succeed; this is not a concurrent atomic-publication guarantee.
- Catch `RegexMatchTimeoutException` without exposing its input-bearing exception.
  A timeout leaves all counts null. Timeout checks are approximate engine checks,
  not a hard wall-clock deadline; up to two matches can be attempted.
- The existing no-tests gate converts a successful process result with missing or
  zero total tests into a failed command result and adds its existing bounded
  diagnostic. Non-success statuses, exit code and duration are not promoted or
  overwritten. No automatic command retry is introduced.

## Regression evidence and limits

The 38 frozen `DotnetTestSummaryBudgetTests` cases cover:

- 14 bounded compatibility fixtures for English/Chinese summaries, casing,
  delimiter variants, cross-stream matching, both layouts, precedence, absent/zero
  summaries and the Int32 maximum.
- Eight invalid-counter fixtures, four prepopulated-count/status fixtures, four
  oversized-stream fixtures and two exactly-at-limit stream fixtures.
- Two large repeated near-match fixtures, the production regex contract, and
  public configured/fallback/discovered-project calls that reject malformed
  counters while invoking a recording shell exactly once.

On original production code: 14 passed and 24 failed. After the fix, the identical
38 cases passed. Five RED failures were explicit linear-engine prerequisite
failures (the regex contract, two maximum-size and two near-match fixtures).
Large adversarial inputs were never sent to the original unbounded expression;
no original hang was measured. The other 19 failures exercised rejection behavior.
Only short compatibility fixtures use a reference backtracking regex, itself
protected by a one-second timeout. The public-path fixtures do not execute a real
dotnet subprocess or contact a provider. No deterministic timeout-exception
injection is claimed; the fixed timeout configuration is asserted and large
near-matches must finish within a three-second fixture watchdog assertion.

Console summaries are not authenticated test-run evidence. This change does not
add counter-sum consistency, failed-count-versus-exit-code reconciliation, or a
new parser grammar. Multi-project aggregation and its checked arithmetic remain
unchanged. Public APIs, shell dispatch, durable operation identities and the
existing no-tests gate are unchanged. No dependencies or package locks change.

These are selected repository/local checks, not full-suite or live production
acceptance. Unrelated outstanding failures remain open. Replay stays exactly:

```text
openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec
```

## Primary references

Microsoft .NET documentation, read 2026-09-10 over certificate-verified HTTPS:

- [Backtracking in regular expressions](https://learn.microsoft.com/en-us/dotnet/standard/base-types/backtracking-in-regular-expressions)
- [Regular expression options](https://learn.microsoft.com/en-us/dotnet/standard/base-types/regular-expression-options)

The documentation supports input limits, explicit regex timeouts and linear-time
nonbacktracking matching. It is not evidence that this repository or deployment
passed. Round589 local receipts retain retrieval metadata and small excerpts,
not full page copies; the earlier unverified web-search retrieval claim was
withdrawn and replaced by the actual HTTPS receipts.
