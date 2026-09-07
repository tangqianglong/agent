# Repair diagnostic parser resource boundary

The automatic build-fix path in `AgentOrchestrator` builds bounded validation feedback, rebuilds the project index, then computes allowed repair paths before invoking BuildFixer. Compiler/build/test output is untrusted even when a command itself has already settled. Previously an unbounded-time backtracking expression in that synchronous scope calculation could spend seconds on a16KB near-match with no usable diagnostic.

## Contract

- The diagnostic grammar is unchanged: the same named path capture, `.cs`/`.csproj`/`.props`/`.targets` suffixes and opening-location parenthesis. It remains case-sensitive at the extension recognition stage. Path trimming, slash conversion, rooted-path relativization, indexed-file membership, original-plan/changed-file union, case-insensitive deduplication and sorted result semantics are unchanged.
- The fixed regex uses `NonBacktracking | CultureInvariant` with a250ms runtime **per-match** timeout. The timeout catch surrounds the lazy match enumeration, not only collection creation.
- Raw feedback longer than the existing validated configuration ceiling10,000,000 UTF-16 characters is rejected before scope construction. The configuration remains1..10,000,000 with default120,000; the maximum is now a shared `AgentOptions` constant. This does not lower existing configuration limits.
- Oversize or regex timeout throws only `InvalidOperationException("Repair diagnostic parsing exceeded its safety budget.")` without an inner exception. Do not publish the regex timeout input, retry, switch engines, truncate away later diagnostics or return a partially accumulated permission list.
- An empty computed scope retains its existing terminal rejection. Initially permitted paths do not suppress a later parsing failure.

## Verification and limits

`RepairDiagnosticParserBudgetTests` exercises the actual scope helper, a bounded independent pre-change semantic corpus, finite adversarial inputs, default/maximum-size input, oversize rejection and the configured engine contract. `AgentOrchestratorTests.Run_RepairsDiagnosticNearMiss_WithoutChangingComputedWriteScope` executes the real orchestration/workspace/index/patch flow using a fake command result on stdout and stderr, checks a single successful repair and its exact computed scope, and reads the final local fixture file. The executable baseline has52 cases,42 passes and10 failures. The first post-change run exposed a fixture arithmetic error in the guarded maximum-input case: a15-character fragment was counted as14 and exceeded the intended ceiling before invoking production. Its repetition count is now derived from actual lengths; the ceiling assertion and every behavioral assertion are retained. The other51 new cases are unchanged from executable baseline.

The regex provides input-length-linear matching, not process isolation, a total request deadline or a whole-orchestrator CPU/memory guarantee. Its250ms timeout is runtime-enforced per match, not an exact aggregate deadline; slow scheduling may overshoot. Feedback concatenation before truncation, pattern-based plan/index traversal, per-diagnostic indexed membership checks and concurrent caller-owned data are separate boundaries. No cancellation scheduler/fault-observer implementation was added. A successful local fixture is not real compiler/SQL/LLM/remote acceptance.

Research: actual HTTP200 primary-source bytes and retrieval hashes are retained under the461 security-and-research archive. The .NET regex best-practices guide describes nonbacktracking and finite timeouts. MSBuild `CanonicalError.Parse` documents slow diagnostic backtracking and uses a400-character scan prefix; this patch deliberately does not copy that truncation because it would change which later diagnostics contribute paths. No external code was copied and no latest upstream version claim is made.

Replay tuple remains `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`. Protected catalog contracts and NuGet direct/transitive audit remain required. CRM is not part of this work.

repository/local contract NOT passed; live production acceptance pending
