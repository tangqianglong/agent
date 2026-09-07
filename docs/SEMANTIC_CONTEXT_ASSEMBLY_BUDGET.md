# Semantic context assembly budget

Planner, legacy Developer patch creation, Reviewer, and PatchJudge now pass the existing
`MaxAgentPromptCharacters` limit into semantic-context formatting. Each string fragment,
separator, package name/version and list member is checked before copying into the builder.
Large joined lists are not first materialized with `string.Join` or interpolated package
entries. The limit uses UTF16 character counts and overflow-safe length arithmetic.

## Contract

- Admitted semantic text retains the old ordering, symbol/edge selection limits, duplicate
  edge behavior, separators, platform newlines and current-culture integer rendering.
- Oversize raises `InvalidOperationException` before LLM dispatch; it is never truncated
  and no partial semantic context is returned. The existing prompt-memory lease is disposed.
- The final combined prompt hard-limit check still runs. A semantic component has the full
  configured prompt cap, not a new independent allowance for provider dispatch. Existing
  optional-file omission behavior is unchanged.
- This is an assembly boundary, not a bound on the already-owned index, Roslyn analysis,
  LINQ sorting/selection metadata, edge-deduplication key strings, other prompt components,
  total process allocations, live heap or native/RSS memory.
- No model purpose, operation identity, payload schema, prompt template, authority or Replay
  version is changed. Internal oversize diagnostics may be raised earlier.

## Regression evidence

`SemanticContextAssemblyBudgetTests` exercises all four real public role paths. Twenty-two
resource cases use pre-owned 600,000-character fields or 4,096-member lists under an 8,192
character prompt cap; their fixed managed-allocation ceiling is 524,288 bytes. Fixture setup,
input construction, warmup and assertions are outside the per-thread measurement; actual
prompt assembly, failure propagation and lease release are inside. Fixtures must complete
synchronously, so the measured interval does not wait or cross threads.

Twelve culture/role cases compare admitted text with the independently retained original
formatter, record complete prompt hashes, and exercise exact mandatory-text boundaries.
Planner boundary fixtures omit optional file listings because a reduced limit may legitimately
omit those listings. Four tiny-budget cases and four formatter selection/separator cases
retain fail-closed and compatibility controls. No allocation thresholds were loosened.

Primary references (saved in the classified round465 research directory): Microsoft
StringBuilder.MaxCapacity documentation and dotnet/runtime StringBuilder.cs. Explicit
pre-append checks are used, rather than relying on StringBuilder.MaxCapacity as a security
limit. Runtime-main research is not evidence of installed-runtime allocation totals.

This local change is not live production acceptance.
