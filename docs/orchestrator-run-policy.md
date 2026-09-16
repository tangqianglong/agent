# Per-run orchestration policy

## Contract

`AgentOrchestrator` captures all 16 scalar `AgentOptions` settings that it consumes
into one private immutable `RunPolicy` before the first lease, budget, reporting,
or asynchronous collaborator boundary. That same policy reaches both normal and
build-repair work items, every candidate, plan/patch admission, retry decisions,
approval-diff formatting and terminal timeout/validation diagnostics.

| Boundary | Captured settings |
| --- | --- |
| Run budgets | `MaxRunDurationSeconds`, `MaxLlmCallsPerRun` |
| Fan-out | `MaxParallelism`, `DeveloperCandidateCount`, `MaxDeveloperCandidateCount` |
| Retry and no-progress limits | `MaxBuildFixIterations`, `MaxReviewIterations`, `MaxRepeatedPatchSelections` |
| Plan admission | `MaxPlanSteps`, `MaxAllowedPathsPerStep`, `MaxTargetFilesPerStep`, `MaxDependenciesPerStep` |
| Patch admission and approval display | `MaxPatchFiles`, `MaxPatchCharacters`, `MaxFilePatchCharacters` |
| Repair and final-failure diagnostics | `MaxValidationFeedbackCharacters` |

The two request fan-out overrides (`MaxParallelism` and `DeveloperCandidateCount`)
are also resolved at entry, against those captured option limits. A callback cannot
raise or lower the limits for work already admitted. A subsequent run still reads
the then-current configuration; no policy is stored on the orchestrator instance,
so overlapping runs cannot overwrite each other's policy.

Existing clamping, budget-exhaustion statuses, plan normalization, DAG/path/owner
checks, candidate exclusion, deterministic judge fallback, no-op patch rejection,
review requirements, source rollback and approval evidence are preserved. This
change does not expand write scope or convert failed admission into success.
The feedback formatter is now a pure static function with an explicit limit.
The existing formatter test adapter was updated mechanically; its formatting,
null-result and allocation assertions were not changed.

The durable run-deadline contract is unchanged: an existing execution context's
remaining durable duration still takes precedence, and its deadline diagnostics
still use that context. The new policy is process-local and is **not** a newly
persisted all-settings policy across durable takeover. No Replay or receipt identity
fields changed. The immutable Replay tuple remains:

`openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`

## Boundaries not claimed

This is scalar detachment after capture, not atomic observation of a concurrently
rewritten configuration object. Configuration owners must serialize multi-field
updates if they require an atomic version. It is not a lock around arbitrary
collaborator code and does not make the complete options/request/result graph
immutable. Other services have their own configuration lifetimes.

Other request fields (including task/path/source identity and approval/commit
choices), returned mutable plans/patches and options in other services are not
fixed by this change. Do not claim that whole-system mutable-option or request
aliasing risks are closed. A future round should investigate request authority
capture before callbacks without changing owner, approval, source-journal or
Replay semantics.

## Verification: September 16, 2026, round 703

Baseline production: `d610e9c5cede2426338eee91886b71cb23e07396`.
The new companion suite reuses the existing GUID-owned orchestrator fixture,
real local index/patch/workspace components and fake planner/developer/reviewer,
Git and dotnet collaborators. It does not perform live Git, Docker, SQL, Azure,
certificate or deployment operations. Ordinary source changes and rollback occur
only inside that test's scratch project. Approval workspaces remain inside the
same GUID-owned fixture and are removed by its existing disposal.

The final 68-case suite covers both tightening and loosening at budget/reporting
and asynchronous developer boundaries, all 16 settings, both request budget
overrides, normal and repair candidate admission, bounded repair/final-source
failure diagnostics, rollback, approval display, clamping, later runs and a
barrier-controlled overlapping-run case. Timeout controls use the existing
one-second minimum with a separate ten-second caller cancellation bound.

Final frozen test SHA-256 values:

- Companion suite: `820853cc36f025780bbe1f0813da899ebfd332892020f1e8d9262bad42bbd55a`.
- Shared fixture: `f2fd50334a1fac819d26d6cf668443c182a83877ad08c78235d97a19cbcb1e9a`.

The final pristine-production RED at **02:06:26-02:06:33 UTC** ran 68 unique
displayed cases: **61 failed / 7 passed**. After restoring the scoped repair,
the same frozen tests at **02:06:47-02:06:53 UTC** produced **68 passed**, no skips.
Decoded UTF-8 stdout SHA-256 values:

- RED: `9a65cc7103ec8d33a61b7c7b187245ace658f6442ddfe66c31a058486de51481`.
- GREEN: `4d45cc1068d2add4068cbe3635733b91c5b037f1f4e3207d5c9dfd04d9aa3eae`.

The final pristine and repaired full Release builds each had zero warnings and
zero errors. The repaired build stdout SHA-256 was
`70dbac3a218ee3c67f970adb5745ddd49955c8873fdd7a3af69fb4aea1ece397`.

### Related regressions

All selected existing cases passed, with actual class coverage checked rather than
assuming a source filename is a test class. New `RunPolicy_` cases were explicitly
excluded from the related run to prevent duplicate counting.

| Existing unit class/selection | Passed |
| --- | ---: |
| `AgentOrchestratorTests` excluding the new suite | 47 |
| `AgentOrchestratorContractTests` | 1 |
| `ValidationFeedbackAssemblyTests` | 24 |
| `AgentExecutionBudgetTests` | 2 |
| `AgentExecutionBudgetLifecycleTests` | 36 |
| `BoundedTextTests` | 3 |
| `SourceIntegrationJournalTests` | 20 |
| `SourceIntegrationFingerprintProviderTests` | 118 |
| `SourceIntegrationCoordinatorTests` | 59 |
| `SourceIntegrationRecoveryCompositionTests` | 2 |
| `PatchApplierTests` | 13 |
| `DurableCommandExecutorTests.ReceiptStructure_` | 214 |

Related units: **539 passed**, stdout SHA-256
`b48b7d537bc61256ad31178dde5ed84b0e209239a0b59d19d4cbbe279b45a6ed`.
Integration-project local contract selections: `ApprovalGitOperationContractTests`
**7 passed** and `AgentCommandApprovalSuspensionFactoryTests` **2 passed**;
stdout SHA-256
`2734a88a3dfdb96335f7d33109d46fa822a709bcba3db51cd0947d24c8271c3f`.

Thus **616 distinct displayed post-repair cases passed**, with no skips. This is
not a full-suite rerun, live integration acceptance or a fresh attestation of
inherited test identities/assemblies.

### Gates and dependency audit

All nine existing Gates passed without Gate source changes: repository text
hygiene, SDK identity, NuGet restore boundary, production-validation job shell,
release workflow shell, Replay preflight, release production gate, Kubernetes
production contract and Azure Key Vault verifier runtime contract. Gate source
bytes were compared with baseline Git blobs before execution. These are local
contract checks, not deployment or cloud-side verification.

Mandatory cached NuGet audit retained `--vulnerable --include-transitive --format
json --no-restore`, `NuGetAudit=true`, `NuGetAuditMode=all`, `NuGetAuditLevel=low` and
`TreatWarningsAsErrors=true`. It reported **23 projects / zero vulnerable entries**;
all 23 asset hashes remained unchanged before and after execution. Audit stdout
SHA-256: `031c0bcc5c55ca748e87c9b1efbb6f42577e09570eabe7b581f0d3aace3ead7e`.
Advisory freshness is **UNATTESTED**; cached audit success is not proof of current
absence of vulnerabilities.

### Honest preparation history

- One pre-freeze build failed because two fixture expressions used `PatchOperation.Add`
  instead of the repository's `Create` member. Corrected before the first RED.
- Initial RED: 62 failed / 6 passed. A separate seven-case control selection exposed
  an incorrect fixture expectation for the existing budget-exhaustion status.
  Freeze revision 1 corrected four negative status expectations to
  `MaxIterationsExceeded` before production edits; no case was removed. Confirmed
  revision-1 RED: 61 failed / 7 passed.
- The formatter-adapter edit temporarily removed a namespace still used by an
  existing options test, causing one compile error. Restored the import; no existing
  assertion or production behavior was changed for that correction.
- First post-repair execution: 65 passed / 3 failed. The three failing repair fixtures
  proposed unchanged source content, correctly rejected by existing no-op admission.
  Freeze revision 2 made the fixture produce an actual repair. All assertions were
  retained; no-op protection was not relaxed. Both affected production/formatter
  files were temporarily restored to exact baseline blobs, using memory-only copies,
  and a new pristine RED was completed before restoring the repair and running the
  final same-frozen GREEN reported above.
- Several read-only source probes used invalid paths/one invalid line-count token;
  these did not execute builds or filesystem changes.

No new archive/report directory, raw log, TRX, helper, source backup or seal was
created. Command outputs and hashes were checked in memory and surfaced through
tools. This document is a source summary, not a sealed raw-evidence substitute.
The old round-700 seal/pointer was not refreshed or relabelled.

## Reference and remaining production work

The official .NET runtime `v10.0.0` `OptionsManager<TOptions>` source was inspected
via HTTPS in memory: its per-instance cache returns an options object; this does
not make that object immutable. That distinction supports explicit scalar copying
here rather than substituting an options wrapper and assuming immutability.
Source: `dotnet/runtime`,
`src/libraries/Microsoft.Extensions.Options/src/OptionsManager.cs`, tag `v10.0.0`;
retrieved 2,883 bytes, SHA-256
`85d76b0a5887273bcdf36691597527a771a682d40bdf80a9d6d5b7193c4e39bd`.
Web-tool attempts returned no usable content and are not treated as inspected
references. This reference is not a claim of upstream security endorsement.

The full goal remains active. Historical full-suite TLS failures/skips, operator
and catalog failures, unadopted worker/lease work, global mutable state and live
GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR/KMS acceptance remain unresolved.
The terminal round-702 CI failure was not repolled. New-SHA CI evidence, if available,
must be checked separately after publication, without calling a local Gate a CI pass.

The user/CRM/protected files are out of scope. No archive scan, cleanup, checkout
or Git-metadata deletion was attempted. The 10,000,000,000-byte cleanup trigger
remains; compliance and GitHub-only retention are not proved by this round.

Round-703 scope: **repository/local contract passed; live production acceptance pending**.
Overall: **repository/local contract NOT passed; live production acceptance pending**.
