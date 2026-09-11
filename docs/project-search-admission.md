# Project search admission

## Scope and contract

`ProjectIndexer.SearchAsync` and `FileTool.SearchFilesAsync` share one internal
admission policy. These are registered infrastructure services; this change does
not claim a new HTTP endpoint or change the separate Developer action protocol.

- Query length: at most **4096 UTF-16 code units** (`string.Length`).
- At most **64 distinct terms**, using the existing separator set and
  `StringComparer.OrdinalIgnoreCase`. Repeated/case-equivalent terms do not
  consume additional term capacity or change score weighting.
- Requested result limit: **1..100**, inclusive.
- Null queries and out-of-range inputs are rejected with argument exceptions
  naming `query` or `limit`. Messages do not echo query text. No truncation,
  silent limit clamp, retry or fallback to a broader search is performed.
- Empty or separator-only queries retain empty-result semantics for direct
  searches, without grouping or scoring the index.

The character check precedes splitting, so even separator-heavy input has a
bounded parsing allocation. The term cap bounds the query multiplier used in
text/semantic scoring. Result ranking, tie-breaking, snippets and legal-query
case/separator behavior are unchanged. The indexer's existing per-file scoring
and index-construction budgets still apply; this is not a new global memory,
CPU-time or tenant concurrency guarantee.

## FileTool ordering and cancellation

`FileTool` admits query/limit before path validation or `BuildIndexAsync`, so an
invalid search cannot trigger a full filesystem scan/Roslyn enrichment first.
A valid request still goes through the existing path validator and indexer, with
its original query, result limit and caller token.

A pre-cancelled call throws with the caller token before admission/index access.
Additional checks separate path validation, index building, search and result
publication. If an injected indexer ignores cancellation, a cancelled caller
cannot enter the next stage or receive its successful late result. Direct
search checks cancellation before grouping, during group-key enumeration,
per file and before returning results.

Cancellation is cooperative: a synchronous callback, one currently executing
comparison, or a non-cooperative indexer must return before its next boundary
check can run. No detached worker, timeout, background abandonment, remote
cancellation or force-stop guarantee is introduced. Dependency exceptions are
not swallowed or replaced by successful fallbacks.

## Compatibility and verification

The former `Math.Max(1, limit)` behavior for invalid limits is intentionally
replaced with fail-closed rejection. Callers must use 1..100 and narrow queries
that exceed admission. The public interfaces, `AgentOptions`, Developer action
parser/validator/executor, safe filesystem reads, semantic indexing, dependency
locks and Replay tuple are unchanged.

The new public-boundary tests cover oversized/null/multiterm inputs, lower and
upper result limits, admission ordering, cancellation before work and at staged
non-cooperative completions, exact legal boundaries, deduplication, tokenization,
ranking and unmodified argument/result forwarding. Existing FileTool and
ProjectIndexer tests are retained, alongside the prior regression union.

Repository/local verification is not live production acceptance. Actual
provider, hosted CI, SQL, OIDC, KMS, container and deployment acceptance remain
separate required evidence.
