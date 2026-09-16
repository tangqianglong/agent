# Architect candidate target normalization cache

Round 734; baseline 4e7c36e75db47677f7a409cf023e51159da91db9. Goal remains active. This is a repository repair, not a wait/no-progress turn.

**Round: repository/local contract passed; live production acceptance pending.**
**Overall: repository/local contract NOT passed; live production acceptance pending.**

## Reproduced gap and frozen regression

After raw-plan admission, IsRedundantArchitectStep previously normalized a shared non-Architect candidate's targets again for each Architect whose ID appeared in that candidate's direct dependencies. A small admitted plan could therefore allocate the same normalized strings repeatedly. This fix addresses that repeated materialization, not every candidate scan or all normalization complexity.

The public RunAsync fixture uses 128 or 256 Architects, a shared deterministic validation candidate with 256 nonmatching paths followed by one matching path, and one retained work item. Each nonmatching path needs backslash replacement and trimming. Both input step orders are tested. Every fixture is below the unchanged literal raw defaults: 4096 steps, 32768 collection entries and 1048576 UTF-16 code units. MaxPlanSteps=1 applies after normalization as before; a removed candidate's larger target list is intentionally permitted by that ordering.

The measured interval starts immediately before synchronous planner return and ends at the actual plan.created progress event. The fixture asserts the same managed thread at both endpoints. At that event it cancels before developer/command/patch/source work, then asserts exact retained work/dependencies, one plan conversation entry, released project lock and unchanged Sample.cs. Production cancellation continues to retain its resumable workspace; only the inherited unique test TEMP subtree is cleaned by the fixture.

The ceiling was fixed before changing production: 2000000 + 2000 * (vertices + edges + target entries) + 4 * raw characters. It measures managed allocation for these fixtures, not wall-clock latency, native allocations, live heap size, peak RSS or a total process memory cap.

| Architects | Input order reversed | Pristine managed bytes | Frozen ceiling |
|---|---|---:|---:|
| 128 | true | 25786192 | 3502704 |
| 256 | true | 50278712 | 4299888 |
| 128 | false | 25149352 | 3502704 |
| 256 | false | 50262040 | 4299888 |

All four pristine cases failed only their final allocation ceiling assertion; their preceding public behavior assertions passed. The repaired build passes the exact same four cases and unchanged ceilings. Successful runs do not emit an exact byte count, so no invented post-repair measurement or general speedup is claimed.

Frozen allocation file: tests/CodingAgent.UnitTests/AgentOrchestratorTests.ArchitectTargetAllocation.cs; SHA-256 d90690dfb90555c4ab6e72c6232b19df6fad9661785a75e1f216102299611ae6.
Frozen semantic file: tests/CodingAgent.UnitTests/AgentOrchestratorTests.ArchitectTargetSemantics.cs; SHA-256 b19173ecb5c4c4ebbd01f58e95ebff2e7525998a95b609adb8f3992b43d424fc.

Both files were frozen before the repair and remained unchanged. The semantic suite also passed 43/43 on pristine production. It includes a 20-shape, two-order independent small scalar oracle, call-to-call cache lifetime tests (including reuse and mutation of the same producer object/list after a call), and two malformed-tail controls. It verifies direct versus transitive edges, roles including custom/empty roles, case/backslash/trim matching, no dot-segment canonicalization/glob expansion/prefix matching, empty/multiple/duplicate targets, duplicate edges, deterministic candidates, successive cached prefixes, retained metadata and exact dependency strings/order.

## Repair and preserved contracts

- Instantiate OrchestrationPlanTargetLookup only inside each NormalizePlan invocation, after whole-graph validation. No static or run-to-run cache and no changed DTO or configuration schema.
- Key candidate state by TaskStep reference identity. Retain an ordinal-ignore-case set of normalized target strings that have already been visited, plus the next source offset.
- Probe the Architect's target set against that prefix. If there is no overlap, normalize additional source entries only until the first match or exhaustion. Each successfully visited candidate target occurrence is normalized at most once for the call.
- Preserve the existing whole-plan candidate predicate order, non-Architect role check, direct dependency check, candidate iteration order and early success. Do not pre-normalize an unvisited malformed suffix. A suffix needed by a later Architect still fails, and removal has not yet mutated the plan at that point.
- Keep raw admission defaults/ranges and immutable RunPolicy unchanged. Keep whole-graph validation, removed-DAG memoization, original edge spelling/first-seen order, scaffold behavior, effective normalized limits, snapshots and fail-closed dispatch contracts.

Limitations: candidate scans and dependency membership scans remain; high-fanout normalized dependency materialization remains a separate candidate gap. The cache is not an atomic snapshot against concurrent producer mutation. Planner DTO construction, earlier requirement/index/workspace work, deadlines, native/process memory and broader resource/recovery bounds are outside this repair. No security or acceptance Gate is weakened.

## Validation evidence

All times below are UTC on 2026-09-16. Name digests sort exact parsed console test identities and append one trailing LF before UTF-8 hashing. Standalone test runs are already included in the selected union; do not double-count them.

| Check | Result | stdout SHA-256 |
|---|---|---|
| pristineBuild | exit 0 | 1d14c1aa059c51db32b9bb6d9ce9d25e4854df881760fd4f223ceac6ae2039ef |
| red | 0 passed / 4 failed / 0 skipped | 53027be4065ad30ec689bc271f0fb0b22ecb57e9c4837f5129af6abf20917bab |
| pristineSemanticsBuild | exit 0 | c96c60c0439f60f6cc181247fde24d513b695bdeb558189c7375ac5857a835eb |
| pristineSemantics | 43 passed / 0 failed / 0 skipped | cc7ab76c4b0d8c72e527d435a4609ae4ef5c80bce462870f6a41244e4f8b556b |
| repairedBuild | exit 0 | 6d0197097d40588540a77e2dbb6be10419f9eaa8cf4014e95090008ef7559823 |
| green | 4 passed / 0 failed / 0 skipped | 807d0aab78ebabf32f7b084ae4e5812cd661ff18d1fd29c3676198b877bb288c |
| semanticsGreen | 43 passed / 0 failed / 0 skipped | 8fe354e55b1a2d336ca9f479809e1e66608be0af1cec57f73da10d6e9b3e5cc6 |
| selectedUnit | 6947 passed / 0 failed / 0 skipped | f985dbcef02acca07adfac7f277b05b11192211cdcdb68b99171c42f1dcf8939 |
| localIntegration | 20 passed / 0 failed / 0 skipped | 83a6fa6d9b3c14abfe8b24ed8fc672717fdd9f96f265dddce1c4fd407fd9d151 |

- pristineBuild: 2026-09-16T21:30:50.881842+00:00 through 2026-09-16T21:31:18.191104+00:00.
- red: 2026-09-16T21:31:18.192147+00:00 through 2026-09-16T21:31:22.409303+00:00. Identity digest 88d1aa33def7211655794608be91a7fbc6aa85e62f210c7a459f5dea64b83b04.
- pristineSemanticsBuild: 2026-09-16T21:33:38.961532+00:00 through 2026-09-16T21:33:43.956547+00:00.
- pristineSemantics: 2026-09-16T21:33:43.956547+00:00 through 2026-09-16T21:33:46.594921+00:00. Identity digest d908e69d0cda5e0d4d10209e2da403c9e8da7d27043611f40ccfc082c629eb3d.
- repairedBuild: 2026-09-16T21:38:15.915878+00:00 through 2026-09-16T21:38:26.815977+00:00.
- green: 2026-09-16T21:38:26.815977+00:00 through 2026-09-16T21:38:30.716744+00:00. Identity digest 88d1aa33def7211655794608be91a7fbc6aa85e62f210c7a459f5dea64b83b04.
- semanticsGreen: 2026-09-16T21:38:30.716744+00:00 through 2026-09-16T21:38:33.215331+00:00. Identity digest d908e69d0cda5e0d4d10209e2da403c9e8da7d27043611f40ccfc082c629eb3d.
- selectedUnit: 2026-09-16T21:38:33.215331+00:00 through 2026-09-16T21:38:53.630032+00:00. Identity digest d6ec2fcc1c9887d7530739c91624b0c1ce2eac6ebda361b4573f3ffd133daca2.
- localIntegration: 2026-09-16T21:38:53.645409+00:00 through 2026-09-16T21:38:58.121816+00:00. Identity digest d19f1caddebb6504251aa20d6b0f342cdb6edbfb7a6d37f9b7e6ce535543a158.

The repaired solution build has zero warnings and zero errors. Selected unit tests: 6947 passed; local integration: 20 passed; 6967 selected passes total, NOT the full suite. Integration fixtures are local/file-backed, not hosted SQL or cloud acceptance.

Exact inherited 69-clause unit filter, unchanged (whole AgentOrchestratorTests remains selected; DurableCommandExecutorTests remains ReceiptStructure_-only). SHA-256 cf855416bc3d65db12d390ddfcbe9f4169222bfe361b611cd59c422b5ea55c9b:

```text
(FullyQualifiedName~CodingAgent.UnitTests.ValidationFeedbackAssemblyTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperPatchVerificationReceiptProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionCompletionArtifactProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.BoundedTextTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineReadBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionCopyBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DurableAgentLlmIdentityTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationFingerprintProviderTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineTraversalAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.LocalDeveloperSessionStepStoreTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentExecutionBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionExecutionFingerprintTests.|FullyQualifiedName~CodingAgent.UnitTests.LocalDeveloperSessionCheckpointStoreTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperCommandVerificationReceiptProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationJournalTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolDependencyInjectionTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorContractTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolSessionContractProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationCoordinatorTests.|FullyQualifiedName~CodingAgent.UnitTests.InMemoryConversationSnapshotOwnershipTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionRunnerTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectLockProviderTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentExecutionBudgetLifecycleTests.|FullyQualifiedName~CodingAgent.UnitTests.InMemoryConversationMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectPathValidatorTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineBytePolicyTests.|FullyQualifiedName~CodingAgent.UnitTests.PatchApplierTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerAgentTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolExecutorTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionCycleDetectorTests.|FullyQualifiedName~CodingAgent.UnitTests.PostgreSqlPasswordFileAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionPayloadSerializationTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationRecoveryCompositionTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectMemoryLifetimeTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperFileMutationDurabilityTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionPathAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperCommandDurabilityTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectIndexerTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectIndexerBudgetSnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.DurableCommandExecutorTests.ReceiptStructure_|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolReceiptRequirementCustodyTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptMemoryGateTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptPolicySnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptFileMaterializationTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticContextAssemblyBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticIndexAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticSourceBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptMandatoryTextTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptJsonMaterializationTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerResultOwnershipTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerDispatchIdentityTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerTargetPathLookupTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerIssueMergeMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticCallGraphDeduplicationTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectSearchSelectionMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectSearchAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.FileToolPolicyCustodyTests.|FullyQualifiedName~CodingAgent.UnitTests.FileToolSecurityTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationAdmissionSnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationLockReclamationTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationEvidenceAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationIdempotencyEvidenceTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationDiagnosticIsolationTests.|FullyQualifiedName~CodingAgent.UnitTests.ConversationRecentWindowTests.|FullyQualifiedName~CodingAgent.UnitTests.ConversationContextFormatterTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOptionsTests.)
```

Exact unchanged integration filter, SHA-256 1f1bdf3b3919d99ef2d0bff9a7a53b4e20bc4931bf209b604600ca4534593337:

```text
(FullyQualifiedName~CodingAgent.IntegrationTests.ApprovalGitOperationContractTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentCommandApprovalSuspensionFactoryTests.|FullyQualifiedName~CodingAgent.IntegrationTests.DeveloperSessionCheckpointWiringTests.|FullyQualifiedName~CodingAgent.IntegrationTests.ConversationsEndpointTests.)
```

Commands reuse the existing SDK/environment/cache/output/TEMP roots. Python launches dotnet with os.environ.copy() plus the inherited explicitEnvironment, not a Node child environment. No restore, SDK install, new rawlogs/TRX, tool root, archive root, checkout or backup is introduced.

```text
dotnet build CodingAgent.slnx --no-restore -c Release --nologo -m:1 /nr:false
dotnet test <project> --no-build --no-restore -c Release --filter <exact filter above> --logger "console;verbosity=normal"
dotnet list F:\kakou\CodingAgent.slnx package --vulnerable --include-transitive --format json --no-restore
```

## NuGet audit

2026-09-16T21:38:58.121816+00:00 through 2026-09-16T21:39:01.530129+00:00: exit 0, empty stderr/problem logs, 23 projects, zero reported vulnerabilities; stdout SHA-256 65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a. All 23 explicitly named cached project.assets.json hashes matched the inherited baseline and remained unchanged. NuGetAudit=true/all/low, warnings-as-errors and the restore boundary remain intact. **Fresh advisory attestation is UNATTESTED**; this cached-assets audit does not establish an updated advisory feed.

## Unchanged Gates

Nine Gates passed on the implementation at 21:40:16.062833 through 21:40:18.331260 UTC, all exit 0 and empty stderr. Each uses Python -B -W error -X utf8 and the unchanged script/arguments. A second completed-document pass is required before staging; its evidence is recorded separately to avoid a self-referential document digest.

| Gate | Initial stdout SHA-256 |
|---|---|
| validate_repository_text_hygiene.py | 186773812497d65dfc74373f22506bb367644ecd27093442d6763a4e1fbe0afa |
| validate_dotnet_sdk_identity.py | 66eb8b32b1ef9fad9d6dccf3fbc08b2477fb4e1f7ab79e5255703a0dd9041bf3 |
| validate_nuget_restore_boundary.py | f6669d94259cb780af7269de89864ba9a404fd1767fb24a57a90d2d021fa850e |
| validate_production_validation_job_shell_contract.py | 79cc622ba074dc96457b44d3223553965577f084bbadc527d51ed381688c1bef |
| validate_release_workflow_shell_contract.py | 4269ce387bb473c0b31c71687cbb44b42a55a33a0566efccf00d0305550c3a18 |
| validate_replay_contract_preflight.py | 90cebdb5243ddae521a4c34dcb6232341e1ff1bda6817ac84abe59694393bd45 |
| validate_release_production_gate.py | 3ec5eba95ed60c3f421e74e30d5b494c5df02da56096bc934975aa1da80550a7 |
| validate_kubernetes_production_contract.py | 384199e2516168ef7eb08f057fa94964af903426ea0c047a143031509ceae86a |
| validate_azure_key_vault_verifier_runtime_contract.py | ca859a7234857cc365546b7f22c51983130b74607df640dba64ec0aa0c8cd566 |

## Reviewed primary implementation reference

The official dotnet/runtime v10.0.0 HashSet.Overlaps source was fetched in memory with verified TLS, no redirects and a one-megabyte response cap. Its implementation iterates the other collection and checks membership in the receiver; this supports probing the per-Architect set against the candidate prefix without copying the prefix. No external source file, dependency or checkout was retained.

[dotnet/runtime HashSet source](https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.Private.CoreLib/src/System/Collections/Generic/HashSet.cs). Raw-source bytes: 78650; SHA-256 2f3c12b3ee6d7e109e1f6cd019be8bb91da55784e00e115d8c752b17bd4446a0; fetched 2026-09-16T21:38:58.843998+00:00.

## Scope and remaining acceptance

Only the five intended source/test/document paths are eligible for scoped nonforce publication. Before this repair the inherited 79-path manifest matched; 78 paths remain protected after allowing the orchestrator edit. The three inherited untracked lease/worker files, user files and CRM are not edited, staged, moved or removed. Code/test SHA-256 values:

| File | SHA-256 |
|---|---|
| src/CodingAgent.Application/Orchestration/AgentOrchestrator.cs | ae7d970a7c0179dc32fd53e597df3a4b889cf68ec82685475f599868219506da |
| src/CodingAgent.Application/Orchestration/OrchestrationPlanTargetLookup.cs | bde39bd68bcdc75f0b7a67bd53be294756f99720b67269f5388c9f91d91849b6 |
| tests/CodingAgent.UnitTests/AgentOrchestratorTests.ArchitectTargetAllocation.cs | d90690dfb90555c4ab6e72c6232b19df6fad9661785a75e1f216102299611ae6 |
| tests/CodingAgent.UnitTests/AgentOrchestratorTests.ArchitectTargetSemantics.cs | b19173ecb5c4c4ebbd01f58e95ebff2e7525998a95b609adb8f3992b43d424fc |

Replay remains exactly openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec.

Prior CI run 35151054865 belongs only to baseline 4e7c36e: terminal failure, zero executed steps, platform billing/payment/spending annotation. It is closed and must not be repolled or attributed to this future commit. Only a genuinely new published SHA may receive a bounded verified-TLS/no-redirect observation; remote CI success is not claimed here.

Historical full-suite/TLS issues, unadopted lease/worker work, fresh advisory attestation, broader resource/ownership/recovery issues and real GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance remain incomplete. Exact account billing state is independently UNATTESTED; no account/payment changes are authorized by code publication.

Archive scan/cleanup denial is not retried or worked around. Current archive size and compliance with the 10000000000-byte threshold remain UNATTESTED. The checkout remains; GitHub-only local retention is incomplete. No checkout/.git deletion is implied by push authorization.

Next safe candidate: independently reproduce topology-amplified normalized dependency materialization within admitted raw budgets, or repeated candidate/dependency CPU scans. Freeze a bounded regression before choosing a repair; do not silently retune existing raw defaults.
