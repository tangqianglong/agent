# Plan dependency graph admission before normalization

## Scope and acceptance boundary

Round 731, based on commit `2b84797c94d4620efb94bded0303abb636dcd5a1` on `codex/sql-fixture-cleanup-reliability`.

This repair prevents plan normalization from erasing invalid dependency authority. The orchestration implementation is shared with the configured production path, but these tests run locally with existing test agents/tools and file workspaces, not live SQL, model calls or production infrastructure.

Scoped conclusion after the recorded checks: **repository/local contract passed; live production acceptance pending**.
Overall programme: **repository/local contract NOT passed; live production acceptance pending**. This is not production acceptance or a full-suite result.

## Reproduced failure

`NormalizePlan` identified redundant verification/overlapping architect steps and rewired retained dependencies before `ValidatePlan` checked the graph. Its resolver visited only removed nodes reachable from retained nodes; its final filter removed edges returning to the retained step itself. As a result:

- A disconnected invalid verification component, including an all-verification plan, could disappear without graph validation.
- A retained step depending on a removed step that depended back on it could lose the whole cycle, then execute successfully. Overlapping architect/developer plans could do the same.
- A retained self-edge could disappear merely because an unrelated redundant step existed.
- A missing dependency on a discarded verification node could disappear. Missing dependencies on retained nodes were rejected later, after caller-plan normalization had already mutated the input.

The public `RunAsync` regression demonstrates previously invalid plans returning success, not just an internal algorithm assertion. Admission now fails before plan persistence, `plan.created`, developer invocation, dotnet validation dispatch or source modification. Earlier requirement persistence, project indexing and isolated workspace acquisition still precede graph admission; this is **not** a promise of zero I/O or zero side effects before rejecting a plan.

## Implementation and preserved contracts

Only `src/CodingAgent.Application/Orchestration/AgentOrchestrator.cs` changes in production code:

1. Build the existing case-insensitive raw ID map and reject empty/duplicate IDs as before.
2. Validate the entire raw graph before selecting, removing or rewiring any redundant node. Reject an absent dependency and any cycle, including disconnected components and self-edges.
3. Use reverse adjacency and indegrees for topological validation. Each vertex/edge is processed once per invocation rather than scanning every dependency for each dequeued vertex. Duplicate raw edges are counted in both structures; lawful deduplication by normalization remains intact.
4. Reuse that graph validator in normalized-plan validation, including the existing second validation of the owned snapshot. Empty-repository scaffold-added edges therefore still undergo the final graph checks.

The existing normalizer, recursive removed-node dependency resolver, architect detection, scaffold ordering, path checks, normalized size limits, target-file ownership, duplicate normalized dependency checks, scheduling, owned-plan snapshot and execution/replay protocols are otherwise unchanged. Raw topology errors now intentionally precede normalization; invalid evidence is not silently repaired. Valid normalization still precedes plan-size and target-ownership checks, including all-verification plans and repeated removable edges.

This is not an absolute input-size/memory bound, a cancellation/deadline repair, or a benchmark of the entire plan pipeline. Reverse adjacency has O(V+E) storage and traversal, excluding string-operation costs; other normalization steps remain recursive/nonlinear and no new raw-graph cap is introduced. Concurrent mutation during synchronous capture is not covered. No new package, restore configuration, Gate or workflow change is included.

Immutable Replay tuple:
`openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`.

## Frozen regression fixture

`tests/CodingAgent.UnitTests/AgentOrchestratorTests.PlanGraphAdmission.cs`, SHA-256 `a7d9fcb37d9d11abb8d98d3081a6bd09c282bab1c4e90069b1e94cd54f893412`.

- 56 public negative/control cases: 14 shapes across forward/reversed node order and original/uppercase dependency references. Covers removed-only/disconnected/cross-boundary/self cycles, removed architect cycles, erased missing references, surviving cycles, reachable removed cycles, surviving missing references and duplicate IDs.
- 24 public positive controls: six valid shapes under the same permutations. A normalized step limit of one still accepts larger valid raw plans, verification-only plans, chains, diamonds, architect merging and repeated removable edges. Successful cases exercise validation dispatch and the expected unchanged/updated source.
- Eight exhaustive internal oracle cases, each checking 512 directed three-node graphs including self-edges. All 4,096 graph/removal-mask combinations are visited in GREEN. An independent boolean transitive-closure oracle determines cycles and retained-node dependency projection; it does not reuse the implementation's Kahn traversal. These are **eight test cases, not 4,096 separately reported test passes**.

Negative assertions cover failed status/reason, no published plan, no changes/developer calls/command dispatch, no plan conversation record or success events, released project lock, byte-equivalent serialized caller plan and unchanged source. Fixtures reuse the inherited orchestrator fixture's unique generated TEMP subtree and existing workspace machinery; this round introduces no broad filesystem cleanup, archive scan, helper checkout or persistent raw-log directory.

The exact same fixture and 88 displayed test identities ran against pristine and repaired production code: **RED 36 passed / 52 failed; GREEN 88 passed / 0 failed / 0 skipped**. Name-set SHA-256: `cbe66c9b7679beed4a8ae74ecc4e3da55afc13f39faa67ea765e93fbfff66392` (sorted names joined by LF). No fixture change between runs.

An initial RED invocation also reported 36/52. Its console-evidence parser did not normalize Windows CRCRLF and could not attest individual names. That harness issue was corrected and the unchanged pristine test run repeated once. The authoritative RED below has complete name accounting; the initial run is not counted as additional coverage.

## Verification evidence (UTC)

| Check | Start / end UTC | Result | stdout SHA-256 |
|---|---|---|---|
| pristine-build | 2026-09-16T20:03:16.641309+00:00 / 2026-09-16T20:03:45.020405+00:00 | exit 0; 0 warnings/errors | `232554e0ca66842b4c0c2fccebee99413d2d1ff874f19225a07b7eee502a92cc` |
| frozen-red | 2026-09-16T20:04:10.233242+00:00 / 2026-09-16T20:04:13.888058+00:00 | Passed 36, Failed 52, Skipped 0 | `5e5e225d5709c9b25b52b10eaa9f0118dbfdfa08477ff5a10d8e12b7ca6692e0` |
| repaired-build | 2026-09-16T20:06:31.968488+00:00 / 2026-09-16T20:06:43.329089+00:00 | exit 0; 0 warnings/errors | `2c6ca63ade655e2e60061a76509d4302c6acfba73efa1ec2f308225111b1f376` |
| frozen-green | 2026-09-16T20:06:43.329089+00:00 / 2026-09-16T20:06:47.769940+00:00 | Passed 88, Failed 0, Skipped 0 | `ac9293ad62cf88c4d32debb886b0492f89a5a5a07913f6220268e408351a5581` |
| selected-unit | 2026-09-16T20:08:00.224488+00:00 / 2026-09-16T20:08:20.585759+00:00 | Passed 6710, Failed 0, Skipped 0 | `2cdba0153b4f1442c1df4d1cd1d99fe6cbcfb6c8c4c9f9f22a9ac7da9fbf5968` |
| local-integration | 2026-09-16T20:08:20.585759+00:00 / 2026-09-16T20:08:25.575131+00:00 | Passed 20, Failed 0, Skipped 0 | `977de31b07d820cc647177ee7780a5c14e8429a2f71f99643129443ea49fc479` |

The initial parser-incomplete RED ran 2026-09-16T20:03:45.020405+00:00 to 2026-09-16T20:03:49.965805+00:00; stdout SHA-256 `96cb3baff5802159d7e713eda24e3e5dfc331fffec6392b438bca3be71af2707`.

The selected union is **6,710 unit + 20 local integration = 6,730 passed**, zero selected failures/skips, not the full suite. Standalone GREEN's 88 cases are already included in the unit count. The inherited 68-clause unit filter is unchanged and includes the whole orchestrator class, so the new partial fixture expands coverage without narrowing anything. `DurableCommandExecutorTests` is still restricted to `ReceiptStructure_`, not its entire class.

Unit filter SHA-256: `d44dd7be043ec0c76e072c2789639e67161b5bd093ae6b4d716cb111367dad28`.
Displayed-name set SHA-256: `9a64faf5912359a25b606c08dcf407cb13c4ae2d6c4ed8d184da22919422b5dd`.

```text
(FullyQualifiedName~CodingAgent.UnitTests.ValidationFeedbackAssemblyTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperPatchVerificationReceiptProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionCompletionArtifactProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.BoundedTextTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineReadBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionCopyBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DurableAgentLlmIdentityTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationFingerprintProviderTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineTraversalAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.LocalDeveloperSessionStepStoreTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentExecutionBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionExecutionFingerprintTests.|FullyQualifiedName~CodingAgent.UnitTests.LocalDeveloperSessionCheckpointStoreTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperCommandVerificationReceiptProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationJournalTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolDependencyInjectionTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorContractTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolSessionContractProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationCoordinatorTests.|FullyQualifiedName~CodingAgent.UnitTests.InMemoryConversationSnapshotOwnershipTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionRunnerTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectLockProviderTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentExecutionBudgetLifecycleTests.|FullyQualifiedName~CodingAgent.UnitTests.InMemoryConversationMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectPathValidatorTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineBytePolicyTests.|FullyQualifiedName~CodingAgent.UnitTests.PatchApplierTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerAgentTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolExecutorTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionCycleDetectorTests.|FullyQualifiedName~CodingAgent.UnitTests.PostgreSqlPasswordFileAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionPayloadSerializationTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationRecoveryCompositionTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectMemoryLifetimeTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperFileMutationDurabilityTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionPathAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperCommandDurabilityTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectIndexerTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectIndexerBudgetSnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.DurableCommandExecutorTests.ReceiptStructure_|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolReceiptRequirementCustodyTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptMemoryGateTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptPolicySnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptFileMaterializationTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticContextAssemblyBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticIndexAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticSourceBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptMandatoryTextTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptJsonMaterializationTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerResultOwnershipTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerDispatchIdentityTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerTargetPathLookupTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerIssueMergeMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticCallGraphDeduplicationTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectSearchSelectionMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectSearchAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.FileToolPolicyCustodyTests.|FullyQualifiedName~CodingAgent.UnitTests.FileToolSecurityTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationAdmissionSnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationLockReclamationTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationEvidenceAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationIdempotencyEvidenceTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationDiagnosticIsolationTests.|FullyQualifiedName~CodingAgent.UnitTests.ConversationRecentWindowTests.|FullyQualifiedName~CodingAgent.UnitTests.ConversationContextFormatterTests.)
```

Integration filter SHA-256: `1f1bdf3b3919d99ef2d0bff9a7a53b4e20bc4931bf209b604600ca4534593337`.
Displayed-name set SHA-256: `2c84c242946c402c5d4b9c2f05795a8d18e9ee5b2a5898cd00115c817bf5b65a`.
The 20 tests include the existing file-backed API fixture; they do not attest live SQL recovery, OIDC or production deployment.

```text
(FullyQualifiedName~CodingAgent.IntegrationTests.ApprovalGitOperationContractTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentCommandApprovalSuspensionFactoryTests.|FullyQualifiedName~CodingAgent.IntegrationTests.DeveloperSessionCheckpointWiringTests.|FullyQualifiedName~CodingAgent.IntegrationTests.ConversationsEndpointTests.)
```

Build/test invocations use the existing SDK and inherited explicit environment, including existing artifact, TEMP and NuGet cache roots. No new raw logs or TRX files are created.

```text
dotnet build CodingAgent.slnx --no-restore -c Release --nologo -m:1 /nr:false
dotnet test <project> --no-build --no-restore -c Release --filter <exact filter above> --logger "console;verbosity=normal"
```

### Supply-chain audit and unchanged Gates

Cached-assets direct/transitive NuGet audit: 2026-09-16T20:08:25.580754+00:00 to 2026-09-16T20:08:28.611824+00:00, exit 0, empty stderr/problem logs, 23 projects, zero reported vulnerabilities. All 23 asset hashes match the inherited baseline and remained unchanged. stdout SHA-256: `65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a`. Fresh advisory/feed attestation remains **UNATTESTED**; no claim of current vulnerability absence follows from a cached result. `NuGetAudit=true`, mode `all`, level `low`, warnings-as-errors and restore boundaries remain unchanged.

```text
dotnet list F:\kakou\CodingAgent.slnx package --vulnerable --include-transitive --format json --no-restore
```

The same nine inherited Gates passed after the audit and completed by 2026-09-16T20:08:30.867077+00:00; each ran through Python `-B -W error -X utf8`, with a checked zero exit and empty stderr. A final pass checks the completed documentation before publication:

- `tools/ci/validate_repository_text_hygiene.py .`
- `tools/ci/validate_dotnet_sdk_identity.py .`
- `tools/ci/validate_nuget_restore_boundary.py .`
- `tools/ci/validate_production_validation_job_shell_contract.py .`
- `tools/ci/validate_release_workflow_shell_contract.py .`
- `tools/ci/validate_replay_contract_preflight.py .`
- `tools/ci/validate_release_production_gate.py .github/workflows/release-image.yml`
- `tools/ci/validate_kubernetes_production_contract.py .`
- `tools/ci/validate_azure_key_vault_verifier_runtime_contract.py .`

### Primary implementation reference

A bounded verified-TLS, no-redirect read inspected the CPython project's topological graph implementation at `https://raw.githubusercontent.com/python/cpython/main/Lib/graphlib.py`, observed 2026-09-16T20:03:44.209Z: 12482 bytes, SHA-256 `905c5e625e19dd472d4e960518f51e640b7ee44788cab81cad5bc4a9baaa011b`. It independently illustrates complete-graph cycle preparation and matched predecessor/successor counts, including duplicate edges. This is a mechanism reference, not an adopted dependency or proof of this repository's contracts. CPython permits some partial progress after cycle detection; this agent deliberately rejects the entire invalid plan. No external checkout, package installation or source copy is retained. The web search/open surface supplied no inspectable text; this bounded primary-source read was the inspectable reference.

## Publication, ownership and remaining work

Production source SHA-256: `68dda751a9a97db71ab74d2526c740124a5a6a1a8832efe4286035d493420814`.
Fixture SHA-256: `a7d9fcb37d9d11abb8d98d3081a6bd09c282bab1c4e90069b1e94cd54f893412`.

Publication is limited to the production source, new partial test file and this document, using an explicit nonforce push. The 68 inherited protected hashes, including the three inherited untracked user/other-work paths, must remain unchanged and are checked separately. Gate/workflow/package/lock files are not edited. The new commit's actual remote SHA and bounded GitHub Actions observation are recorded in thread execution evidence; this document does not pre-claim a successful hosted run. Prior terminal CI runs are not repolled, and no extra commit is made merely to update CI status.

The active goal continues. Outstanding items include historical full-suite/TLS issues, unadopted lease/worker work, fresh advisory attestation, remaining resource/ownership/recovery limits and actual GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR site acceptance. Billing/startup failure alone does not prevent meaningful safe repository improvements.

The user's archive threshold is **10,000,000,000 decimal bytes**. The prior archive scan/cleanup denial is not retried or worked around; current archive size and threshold compliance remain **UNATTESTED**. The local checkout still exists, so GitHub-only retention is not complete. No user/CRM file or inherited untracked file is moved, deleted, edited or staged by this round.
