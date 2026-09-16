# Orchestrator plan ownership at agent boundaries

Round 705, 2026-09-16. Parent: 25e4dfc9c57c218d8ad71faf983649f4908d29c8.
This follows the run-policy and request-authority work in rounds 703-704.
The goal remains ACTIVE; this is one local authority-boundary repair, not a
production acceptance report.

## Gap and ownership contract

The planner returned a mutable TaskPlan graph. After normalization and validation,
the scheduler, result, planner's retained reference, and Developer/Judge/Reviewer
contexts shared that graph. A callback could change AllowedPaths, task identities,
roles, target files or dependencies after admission. Merely copying the planner's
return would not fix later exposure through agent contexts.

AgentOrchestrator now:

1. Normalizes the supplied plan at the original point and validates it with the
   captured RunPolicy, including existing post-normalization size/path/DAG limits.
2. Captures an owned graph with OrchestrationPlanSnapshot, then validates the owned
   graph again before adopting it or invoking memory/progress callbacks. The first
   validation avoids adding graph-copy cost before rejecting oversized authority;
   the second does not mistake validation of the producer's object for validation
   of the adopted object. Removed validation-only steps still precede the limits.
3. Creates a fresh, detached plan/work-item view for every Developer invocation
   (including IDeveloperSessionRunner), Judge invocation and Reviewer invocation.
   The canonical graph is never passed to those agent contexts. Scheduling,
   patch admission, isolated/source application permissions and repair-scope
   derivation continue using the orchestrator's owned plan/work items.
4. Preserves WorkItem identity within the copied Plan.Steps for normal tasks.
   Synthetic validation-fix work items are independently copied and remain outside
   the original plan. Each retry/candidate receives a fresh view.

The explicit copy covers all current TaskPlan, ProjectModule and TaskStep fields,
including every nested mutable list; strings/value types can be retained by value.
Optional null metadata is preserved rather than silently replaced with defaults.
Invalid authority remains subject to existing fail-closed validation. No public
DTO/interface/schema or deterministic normalization implementation was changed.
The supplied planner DTO still receives existing normalization mutations, but its
later execution-status mutations are no longer an implicit output channel; the
returned AgentRunResult.Plan is the execution result.

## Scope limits

This is ownership isolation at agent-facing plan boundaries, not universal deep
immutability or an in-process sandbox. It does not make capture atomic against a
producer concurrently changing fields/lists during the synchronous copy. Producers
must publish stable completed results. The copied graph is revalidated, but no
claim is made that every field is observed at a single instant. Task statuses in
agent views reflect the time of that invocation, not a persisted all-run version.

Metadata strings/lists do not gain new global quotas here. Copying is explicit and
linear in the current graph and does not serialize it, but extra per-invocation
allocations are not a proven hard process-memory budget or a performance benchmark.
Existing step/authority limits and candidate/review limits remain in force.

CodePatch/FilePatch, returned ReviewResult, candidate/score objects, ProjectIndex,
history and other service state remain separate mutable surfaces. In particular,
this round does NOT prove that an authorized-path patch's contents cannot change
between validation, review and application, or that a retained review decision
cannot change. Trusted patch-application/integration infrastructure and final
caller-visible result objects are not converted to immutable types here.

Existing rollback, lease fencing, durable exception propagation, human approval,
request/run-policy capture and source-integration base-HEAD rules are unchanged.
Replay remains exactly:

    openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec

## Frozen regression and RED/GREEN evidence

New source: tests/CodingAgent.UnitTests/AgentOrchestratorTests.PlanOwnership.cs.
Frozen SHA-256: 3b7f6bb6af2549cd04fadab15bd4de6a1526a7ff7f3922e9b8b4bbc1cd5f7f01.
Explicit filter:

    FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorTests.PlanOwnership_

46 distinct displayed cases:

- 11 retained-planner mutation boundaries, including plan memory, progress,
  development, review, isolated application and validation callbacks.
- 8 immediate/delayed mutations through Developer, session runner, Judge and
  Reviewer views. Deep metadata/collection values and normal WorkItem aliasing
  are checked against the expected graph.
- 18 actual path-escalation attempts: replacing AllowedPaths or modifying its
  existing list, through the planner or four agent roles, including synthetic
  repairs. These exercise the real local patch-applier boundary; no unauthorized
  source file is written and no partial isolated repair is integrated.
- 2 dependency-rewrite cases; 2 normalization-before-size-limit cases (including
  a validation-only empty plan); 2 optional-null compatibility controls.
- Barrier-controlled overlapping candidate isolation, rejected-review retry
  isolation, and successful detached synthetic-repair view coverage (3 cases).

Pristine production plus frozen test source:
42 Failed / 4 Passed, no skips, UTC 2026-09-16T02:50:54.219193+00:00 to
2026-09-16T02:50:59.294579+00:00.
stdout SHA-256: b9f740e7820dddd8cce1865274df4026bd0f24dabdc2595c9fd64956b2648f80.
Pristine Release build passed with 0 warnings / 0 errors; stdout SHA-256:
384b6833598b7a2087cac418cc2e4692b723b2a83be89ae7aa2ddf41d1100410.

Repaired production plus the SAME frozen source/filter:
46 Passed, no skips, UTC 2026-09-16T02:52:19.740237+00:00 to
2026-09-16T02:52:24.537983+00:00.
stdout SHA-256: 2a6222e88153a3654bcc98ac238479612a056c9c851a2cd0be7be0ca979fb420.
Sorted displayed-case-name SHA-256 matches both runs:
d4c3867b31b56a5c44d996a68e435b5eb216850c6df9f03d01bb7994316e8bf0.
This is a displayed-name comparison, not a fresh sealed assembly-identity attestation.
Repaired full-solution Release build passed with 0 warnings / 0 errors; stdout:
58fb91e2db195bc655a3e9796a9f09d585b7fba2c5bc5164a0ae9277e66de18d.

## Related verification and gates

1,115 related unit cases passed, with PlanOwnership_ explicitly excluded:
AgentOrchestratorTests 189 (including 68 RunPolicy and 74 RunInput),
AgentOrchestratorContractTests 1, ValidationFeedbackAssemblyTests 24,
AgentExecutionBudgetTests 2, AgentExecutionBudgetLifecycleTests 36, BoundedTextTests 3,
SourceIntegrationJournalTests 20, SourceIntegrationFingerprintProviderTests 118,
SourceIntegrationCoordinatorTests 59, SourceIntegrationRecoveryCompositionTests 2,
PatchApplierTests 13, ProjectPathValidatorTests 6, ProjectLockProviderTests 9,
InMemoryConversationMemoryTests 5, InMemoryConversationSnapshotOwnershipTests 191,
ReviewerAgentTests 3, DeveloperSessionRunnerTests 220, and the
DurableCommandExecutorTests.ReceiptStructure_ partial-class selection 214.
UTC 2026-09-16T02:55:24.865026+00:00 to 2026-09-16T02:55:36.388877+00:00.
stdout SHA-256: ecdf55ee84ed4d188d3e7e7b9db71ea5aa3e16218888d37b51fa86ddfa0db0ab.

9 local integration-project contracts passed: ApprovalGitOperationContractTests 7
and AgentCommandApprovalSuspensionFactoryTests 2.
UTC 2026-09-16T02:55:36.389378+00:00 to 2026-09-16T02:55:40.127014+00:00.
stdout SHA-256: cee17a2bb1d9fec6298beb259df72ed1cab556bda6560e8aa23f6a408dd2f17c.
Total post-repair: 1,170 distinct displayed passing cases, no skips in these scopes.
This is not a full-suite run. Agent/command test doubles do not constitute live LLM,
SQL, GitHub or generated-project dotnet execution acceptance.

Nine unchanged Gate sources were hash-compared to this round's baseline before
execution and passed: repository text hygiene; .NET SDK identity; NuGet restore
boundary; production validation shell; release workflow shell; Replay preflight;
release pushed-digest production gate; Kubernetes production contract; protected
Azure Key Vault verifier runtime contract. The initial text pass covered 1,619 files; the final documentation-inclusive text
pass covered 1,620 files. Scoped git whitespace checks also passed; publication
must recheck the exact staged scope.

Mandatory cached direct/transitive NuGet audit executed with --vulnerable,
--include-transitive, --format json and --no-restore. 23 projects, 0 reported
vulnerable entries; all 23 known asset hashes unchanged before/after.
UTC 2026-09-16T02:58:00.430429+00:00 to 2026-09-16T02:58:04.256961+00:00.
stdout SHA-256: 65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a.
Advisory freshness is UNATTESTED. NuGetAudit=true, mode=all, level=low and
TreatWarningsAsErrors=true remain unchanged; this is not a fresh advisory-feed audit.

## Corrections, retention and next work

The initial test-only build failed with six CS1061 errors because the new fixture
used nonexistent AgentRunProgress.Stage. It was corrected to the existing EventType
property before the final freeze/RED. The retry fixture was also authored to retain
the existing ChangesRequested state, not require a new state transition. No
production semantics or assertions were relaxed after the recorded RED.
Some read-only probes used nonexistent guessed paths or a Windows-incompatible rg
wildcard. Web-tool reference lookups returned no displayed source content and are
not treated as inspected external evidence.

Outputs were captured in memory and surfaced through tools, not written as raw
logs/TRX. No report/archive directory, source backup, checkout, toolroot or seal was
created. Existing build/cache/scratch locations were reused and can change during
validation. The round-700 seal is not current HEAD and was not refreshed/relabelled.
This source document is a summary, not a sealed raw-evidence bundle.

Successor: round 706 adopts patch/candidate/review/score ownership at the agent
boundaries; see docs/orchestrator-artifact-ownership.md for the separate frozen
regressions, changed rejected-payload diagnostics and limitations. Do not redo plan/request/run-policy capture. Existing
full-suite TLS failures/skips, operator/catalog failures, unadopted worker/lease
changes, external material rotation and real GitHub/Azure/Kubernetes/SQL/OIDC/
Sigstore/GHCR/KMS acceptance remain unresolved. Previous terminal CI runs were not
repolled; new-SHA CI evidence must be captured separately after publication.

User/CRM and protected untracked files remain untouched. No archive scan, cleanup,
checkout deletion or Git-metadata deletion was attempted. The 10,000,000,000-byte
cleanup trigger remains; archive compliance and GitHub-only retention are NOT
proved. These outstanding constraints do not authorize deleting user files.

Round-705 scope: **repository/local contract passed; live production acceptance pending**.
Overall: **repository/local contract NOT passed; live production acceptance pending**.
