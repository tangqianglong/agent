# Developer runner invocation-context ownership

## Status and scope

Round 720, 2026-09-16. Baseline: 5f883e405d977c6edae141ef126772bb963a1cc9.
Branch: codex/sql-fixture-cleanup-reliability. Full goal remains ACTIVE.
Scoped result: **repository/local contract passed; live production acceptance pending**.
Overall result: **repository/local contract NOT passed; live production acceptance pending**.
Successor to developer-runner-completion-view-ownership.md (719).

This isolates runner input values at each invocation entry. It is not a new drift
exception, a full detached-context API, an in-process sandbox, a full-suite pass or live
production acceptance. Publication Gates are recorded below separately from test results.

## Reproduced gap

DeveloperContext is an outer record containing mutable work-item, plan, review, index and
conversation-entry graphs. The real DeveloperToolExecutor already privately captures
execution authority (708); its public DeveloperToolSession.Context deliberately remains
the supplied compatible view. Mutating that public view does not itself grant or revoke
real-tool authority or require an executor drift exception.

The runner nevertheless reread caller-owned values after open, journal, prompt-reservation,
model, tool and progress callbacks. Those reads could change runner AllowedPaths admission,
recovered cursor validation, task/role identity, deterministic model/message identity,
progress events and role-filtered conversation visibility. Legacy patch prompting also
consumed mutable review and full index inputs after prompt-memory reservation. The tests
expose runner admission using an alternative executor; they do NOT prove a bypass of the
real executor's independent path gate. Conversation cases concern role visibility inside
the supplied channel, not a demonstrated cross-tenant provider-authentication bypass.

## Adopted repair

Only DeveloperAgent.cs production code changes:

1. CreatePatchAsync captures invocation inputs after option-limit capture but before
   prompt-memory reservation. The tools-null RunSessionAsync fallback continues to call
   that method. Legacy index/review/history and task metadata no longer change mid-prompt
   through the caller's retained mutable graph.
2. Tool-backed RunSessionAsync retains the supplied context for OpenAsync and constructs
   a separate private runner context before the first callback. It NEVER gives the
   runner-private mutable graph to OpenAsync. Public session.Context identity is preserved.
3. CaptureInvocationContext reuses unchanged OrchestrationPlanSnapshot.CreateAgentView:
   normal work items retain membership in the copied plan; synthetic work items are copied
   without being inserted into that plan. Review uses unchanged CaptureReview. Supplied
   SharedHistory is copied to an array with new entries, preserving all nine fields:
   Id, ConversationId, RunId, Sequence, Type, Role, RecipientRole, Content and Timestamp.
4. Only the legacy path copies the full index with unchanged
   OrchestrationProjectIndexSnapshot.Capture. Tool-loop runner code does not consume that
   index; it retains the unused reference instead of duplicating the executor's independent
   index snapshot. Immutable outer scalar/string, owner and workspace identity values stay
   unchanged through the record copy.

The behavior is invocation-local isolation: late caller/view mutations neither widen nor
revoke the runner's original scope and do not rewrite its input prompt or identity values.
A new invocation captures values supplied at that new entry. Existing action, observation,
verification, completion-view and returned-patch guards are not relaxed. Direct callback
exceptions and existing cleanup aggregation retain their identities/order in controls.
705's synchronous Judge/Reviewer escalation remains Failed; no fallback change is made.

Replay tuple remains:

openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec

### Explicit boundaries

- Capture is not atomic against concurrent producer writes during the copy, and does not
  defend against malicious trusted code/reflection inside the same process.
- The reused plan copier expects a normalized plan. Optional null metadata is preserved;
  identical exception timing for every malformed or formerly unused graph, including
  malformed Plan.Steps, is NOT claimed.
- Tool-loop private context is not a universally detached DeveloperContext: its unused
  ProjectIndex reference intentionally remains shared. Future runner index reads must
  revisit that choice rather than assume complete graph ownership.
- Mutable results newly returned by a live conversation provider are a separate boundary;
  this does not seal every provider output. Supplied SharedHistory is the captured input.
- No new validation schema, memory cap, rollback, exactly-once guarantee, lease/recovery
  seal, cancellation policy, cleanup policy or legacy returned-CodePatch custody is added.
- Real executor execution authority remains independent from this runner input copy.

## Frozen regression fixture

DeveloperSessionRunnerTests.ContextOwnership.cs: 453 newline-terminated lines, 437 distinct
cases. Fixture SHA256: c6c84c0320c1628d9fce27c2738bfb8da0f78e16ba2c191e51caa7f7fbea862e.
It compiled on the first attempt and was not edited after pristine RED.

Fifteen targets: durable open/load/gate/prepare/model/release/execute/complete/progress,
and local open/gate/model/release/execute/progress. Coverage:

| Cases | Assertion family | Pristine result |
| --- | --- | --- |
| 90 | scope add/replace/entry widening, clear/restrict narrowing, equal replacement | 15 passed / 75 failed |
| 270 | 18 metadata/history mutations, complete prompts/operations, progress role/task | 30 passed / 240 failed |
| 6 | dynamic conversation original role and deterministic message identity | 0 passed / 6 failed |
| 4 | recovery open/load widening/narrowing with unchanged accepted completion bytes | 0 passed / 4 failed |
| 50 | direct legacy and tools-null fallback, 25 mutable input shapes each | 6 passed / 44 failed |
| 2 | new invocation recaptures updated pre-entry title | 2 passed / 0 failed |
| 8 | bounded awaited open/gate/model/complete rendezvous, mutation and control | 4 passed / 4 failed |
| 7 | direct primary identity and ordered cleanup aggregation | 7 passed / 0 failed |

History ConversationId/RunId changes are no-effect controls for the current formatter,
not falsely counted as reproduced leaks. Recovery seeds an accepted edit and stops after
journal completion; resume must reject widened cursor before replay/model/abort checkpoint,
or replay an originally allowed edit despite narrowing and reach the explicit Abort.
The accepted completion bytes remain unchanged and Close runs once.

Rendezvous use bounded 10-second signals, not sleeps. Release mutation uses a synchronous
lease callback; it is not presented as an asynchronously suspended release. The fixture
preserves public Context reference identity and checks prompt reservation disposal. These
are local runner tests with doubles, not SQL or deployment acceptance.

## Executed evidence

All intervals below are UTC on 2026-09-16. Output hashes concatenate stdout bytes then
stderr bytes. No rawlog, TRX, backup, new archive root or external checkout was created.

| Run | UTC interval | Result | Output SHA256 |
| --- | --- | --- | --- |
| pristine build | 14:39:32.363820-14:40:02.397330 | exit 0, 0 warnings/errors | f0a4e13b8411d2aac534876c01b02474a432d0a201fea32aaeaed430fb5e7beb |
| bounded pristine RED confirmation | 14:40:33.437185-14:40:36.237748 | 64 passed, 373 failed, 0 skipped | e35c223da977d5ac7394f7673e308ec5dd90181cbf8e7ebf88a47b96317941f9 |
| repaired build | 14:50:33.092698-14:50:51.280141 | exit 0, 0 warnings/errors | 6c9e42445cbb745083bf78ee0a2a5a94b49e0e1edd17c027da5393ebcb3fa97c |
| frozen GREEN | 14:50:51.280141-14:50:54.321426 | 437 passed, 0 failed/skipped | 2ff8afe21e923208923a0454c6b79ac7fe539744a1bd9bd17f47bc9a32bd7142 |
| selected units | 14:51:37.856334-14:51:57.909405 | 4557 passed, 0 failed/skipped | bb5c4557030a57faf2b22a683d69a3c22ea0f10ad06e455e0faec6809ab0ad01 |
| local integration | 14:51:57.929331-14:52:21.329076 | 11 passed, 0 failed/skipped | d06c9c0991089e53807acff616b8119bfb92c745a7d516ec759ff4342e24943c |

Final selected total: **4568 distinct displayed passes, zero failed/skipped**: 4557 units
plus 11 local integration cases, NOT the full suite. The 437 standalone GREEN cases are
already included in 4557; do not add them again. A first RED output was truncated; its
missing aggregate hash/timestamps are not invented. The retained bounded RED confirmation
ran while source and fixture were still pristine, before any production edit.

The inherited 44-class unit filter UTF8 SHA256 remains:
3aefb0c19ea7da8eb06efee369a3035596aedbb9febf7897d91245a8e1d71227.
Selected runner: 2018; real executor fixture: 545; orchestrator: 395;
DurableCommandExecutorTests: 214 ReceiptStructure_ cases only, not its whole class.
Integration: ApprovalGitOperationContractTests 7, AgentCommandApprovalSuspensionFactoryTests 2,
DeveloperSessionCheckpointWiringTests 2. Host wiring does not attest a live SQL connection.

Sorted newline-joined UTF8 displayed-name SHA256:
- 437 RED/GREEN: 2c2649104249edbcf2f7bded5f64251fe35e5691efbea39289e6b15a59542471
- 4557 units: a0e745e019d8b95e8c3502e74b57b249f7f96362316c66d5969aa7d121a44679
- 11 integration: 1ce1173403ac7b3237df32454396102e6e5be688c2829ef9b4189fae92b1f6f2

Pristine source SHA256:
8f1ae4a85f3b9935547a6d7a31f9c7ab3de422ce7e3e911b2cb3ef854109cd78.
Repaired source SHA256:
b4f31b38be72937d79ac59dfcabd797550a230f71feaa007b7eb26ad1ea4daa0.
All 34 protected paths matched their inherited hashes at 14:53:11.628 UTC, including the
three protected untracked files and unchanged plan/index/execution-authority helpers.

## Gates, supply chain and publication

Nine unchanged source-and-documentation-inclusive Gates passed at
14:55:58.322184-14:56:00.583199 UTC: repository text hygiene (1660 files), SDK identity,
NuGet boundary, production-job shell, release shell, Replay preflight, release production,
Kubernetes production and Azure verifier runtime. Each exited 0 with empty stderr.
Text stdout SHA256:
d06749f88469600f37600c50155d72f06cae90bf91d0849053c15e321d883aa3.
Canonical in-memory Gate records SHA256:
1cc5f3bc6bffa4928de1157d9cddd7754037263ac427b0e5e3c1c8a06c0bfd4f.
A final text check follows this evidence-only documentation update before publication;
no source, fixture or Gate behavior changes after these passing runs.

Cached direct/transitive NuGet vulnerability audit ran at
14:53:24.153280-14:53:27.231797 UTC: exit 0, 23 projects, zero reported vulnerabilities,
no problem logs, empty stderr; all 23 asset hashes matched the inherited baseline and
remained unchanged. Stdout SHA256:
65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a.
Advisory freshness remains **UNATTESTED**: cached results do not attest a fresh feed.
NuGetAudit=true, mode all, level low and warnings-as-errors are not weakened. Build/test
use the established SDK and explicit inherited process environment, no restore, dependency
migration, tool installation or new artifact root.

Parent 719 commit 5f883e405d977c6edae141ef126772bb963a1cc9 was pushed successfully at
14:25:48.935957-14:25:51.961243 UTC. Its production-ci run 35108471786 is terminal
completed/failure: nine jobs, three failed, six skipped, zero steps. Sampled failed CodeQL
job 104835707864 had one annotation with billing/payment/spending markers; exact account
condition remains UNATTESTED. One matching run was listed. Checked at
14:26:31.030359-14:26:33.057848 UTC using three API requests; do not repoll this terminal
run. These are parent facts, not this source's new-SHA CI result. New-SHA inspection after
nonforce push is limited to four bounded requests.

Publication scope: DeveloperAgent.cs, the new ContextOwnership fixture, this document and
a successor note in 719's document. Only these four paths may be staged. This document
precedes its commit and does not claim its own SHA or successful new-SHA CI acceptance.
No force push, credential storage, TLS/configuration change or additional task/subagent.

## Remaining full-goal acceptance

Historical full .NET/TLS failures, operator-disposal/catalog-freshness failures, unadopted
lease/worker work, fresh advisory attestation, global mutable-state work, rotation/live KMS,
fault recovery and all live GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance remain.
This scoped repair erases none of those failures. Official web attempts returned no usable
content; no external project was fetched or claimed reviewed this round.

User/CRM files remain untouched; CRM pause is unrelated. No deletion, archive scan or
cleanup was attempted. The 10,000,000,000-byte cleanup threshold is not attested as
satisfied: inherited archive size is stale and prior scan/cleanup denial is not retried.
The working checkout remains, so GitHub-only retention is incomplete. Full goal remains
ACTIVE with meaningful local progress, not overall blocked/completed or production accepted.

## Successor: file-block materialization (721)

Round 721 is documented in agent-prompt-file-materialization.md. It preflights indexed
file fragments before copying in Planner, Reviewer and legacy Developer, without changing
this invocation-context snapshot or Replay identity. Its 50 frozen cases and expanded
4766-unit plus 11-local-integration selection passed. These resource-boundary results do
not attest whole-process memory, the full test suite or live production acceptance.
