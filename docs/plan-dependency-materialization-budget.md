# Plan dependency materialization budget (round735)

Date: 2026-09-17 Asia/Shanghai; execution timestamps below are UTC on 2026-09-16. Baseline: ab3decd37d637358679ea9920eced5fffd20ca87, branch codex/sql-fixture-cleanup-reliability.

**This bounded change: repository/local contract passed; live production acceptance pending.**

**Overall: repository/local contract NOT passed; live production acceptance pending.** Selected tests are not the full suite, a cached-assets audit is not a fresh advisory attestation, and local Gates are not live production acceptance.

## Independently reproduced gap

After raw-plan admission, normalization previously materialized the complete distinct retained-terminal list for every reachable removed node. Only subsequent effective-plan validation applied MaxDependenciesPerStep. A raw-admitted plan whose final dependency union was invalid could therefore allocate much more than its raw graph required before failing. Normalization also rewrote earlier retained dependency lists before discovering that a later list violated the limit.

The frozen public regression contains 256 or 512 retained anchors, a chain of 512 removable Run tests nodes, and one retained work node. The first removed node references all anchors; each successor references the previous removed node. Both input orders are tested. MaxPlanSteps is explicitly width+1 to isolate dependency admission; the existing default MaxDependenciesPerStep=24 is unchanged. Fixtures assert the literal raw defaults: at most 4096 steps, 32768 aggregate collection slots and 1048576 UTF-16 characters.

Managed allocations are sampled on the same nonzero managed thread, from immediately before synchronous planner return until the actual run.failed event. This interval includes normalization, downstream admission and failure recording; it is not a profile isolating the closure cache, an elapsed-time guarantee, a native-memory or live-heap measurement. No cause is assigned to the input-order differences.

Frozen ceiling: 1000000 + 2000 * (vertices + edges) managed bytes.

| Width | Reverse | Vertices | Edges | Pristine managed bytes | Frozen ceiling | Repaired |
|---:|---|---:|---:|---:|---:|---|
| 256 | false | 769 | 768 | 171716928 | 4074000 | at or below ceiling |
| 256 | true | 769 | 768 | 12415552 | 4074000 | at or below ceiling |
| 512 | false | 1025 | 1024 | 351657608 | 5098000 | at or below ceiling |
| 512 | true | 1025 | 1024 | 25415168 | 5098000 | at or below ceiling |

The exact successful allocation samples are not emitted by the frozen fixture; only the asserted ceilings are claimed. Before repair all four cases passed their failure reason, no-publication/no-dispatch, lock release and unchanged source assertions, then failed the allocation assertion. No fixture, ceiling, default or existing test was retuned to obtain GREEN.

## Repair and semantic boundary

- Keep the internal NormalizePlan(plan, index=null) helper policy-free, delegating with int.MaxValue to a distinctly named private NormalizePlanCore. The real RunAsync path passes Math.Max(1, policy.MaxDependenciesPerStep), from the existing immutable entry-captured RunPolicy. No new option, DTO field, configuration default or live options read is introduced.
- Validate the complete raw graph before identifying/pruning removable nodes or short-circuiting on dependency expansion. Missing dependencies, duplicate/blank IDs and cycles must not disappear with disconnected removed nodes.
- Check the distinct terminal count before adding a new entry to either the set or list. Apply the same bound to each reachable removed-node closure AND the final retained dependency union. Case-insensitive duplicate raw edges and overlapping branches consume no extra distinct slots.
- Preserve original first-seen edge spelling/order, ordinal-ignore-case comparison, retained-node barriers and per-normalization cache lifetime. Do not eagerly resolve disconnected removable closures.
- Stage all retained dependency lists until all expansions pass, then apply the rewrites and prune. On an expansion-limit rejection, producer serialization, its Steps list and each original dependency list remain unchanged.
- Keep scaffold handling and the later effective-plan validators. A scaffold may add an edge after staged expansion. This change does NOT promise producer immutability for every later admission failure, snapshot failure, concurrent external mutation or out-of-memory exception. Plans with no removed nodes retain the existing effective validation path.

Why the earlier check is safe for admitted plans: a reachable removed node's retained terminals are a subset of a retained caller's final union. Whole-graph acyclicity means that caller cannot be one of those terminals; the old self-filter therefore cannot make an overwide reachable closure valid. This reasoning depends on stopping at retained nodes and graph validation preceding expansion. Invalid plans with multiple faults may now report the dependency bound before a later effective-plan error; no invalid plan is intentionally admitted.

The closure-entry count is now bounded by the captured per-step limit, not by the total number of retained vertices. Raw graph structures, staged lists, candidate scans and string storage still allocate/work; this is not a global CPU, allocation or cancellation-latency contract. Very large operator-configured dependency limits and the standalone policy-free helper are not covered by the default-24 allocation ceilings.

## Frozen tests

Resource file: tests/CodingAgent.UnitTests/AgentOrchestratorTests.DependencyMaterialization.cs

SHA-256: 0129b5db1fbd90f6ade8a5b47adbf5a50510b7ffca9e03828fc6ac6d32367f02

Filter: FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorTests.DependencyMaterialization_

Sorted identity SHA-256 (UTF-8, trailing LF): d3507f3cd3d52247358b08a46039f0c280557547e7f2581b5d123e0fae039cf1; identical for RED, GREEN and the four cases inside the selected union.

Semantic file: tests/CodingAgent.UnitTests/AgentOrchestratorTests.DependencyExpansionBudget.cs

SHA-256: 4ef6ca90920ed71313514360c5325253ebe1e340295d7f6251d049606d1fba1a

Filter: FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorTests.DependencyExpansionBudget_

Sorted identity SHA-256: 08d0ecb16b61b5fa4e1b2d54cbaefecdfc3e686b106f3cdcad0b3781eea58e0d; identical before/after repair and in the selected union.

The 51 semantic cases were frozen and run before changing production: 29 passed, 22 failed producer-plan equality on rejection. After repair: 51 passed, zero failed/skipped. They cover:

- 36 exact/excess cases for limits 1, 3 and 24, both input orders, one removed closure, the union of individually admitted branches, and overlapping/duplicate/case-varied edges. An earlier retained step with an empty removable dependency is deliberately first in both orders, exposing partial rewiring on rejection.
- Two disconnected-wide-closure and two retained-barrier controls, with exact published plan and conversation bytes; positive runs cancel at the actual plan.created boundary before dispatch.
- Four entry-policy controls: growth and shrinkage from planning.started and synchronous planner return.
- Two direct-option zero/negative cases preserving the existing Math.Max(1, ...) behavior, four complete-graph precedence cases for a disconnected missing edge or self-cycle, and a standalone-helper width-32 control.
- Public controls assert one planner call, expected event/publication behavior, no developer/command/patch side effects, released source lock and unchanged Sample.cs.

A draft semantic fixture first failed compilation (CS1061, RecordedConversationAddition has no Content). Before any production edit, its assertion was corrected to read the actual ConversationEntry through the existing memory.GetAsync helper; the final frozen hash above then compiled. This was a harness draft error, not a product RED. The four-case resource fixture remained unchanged throughout.

## Executed validation

| Phase | UTC interval | Exit | Passed/failed/skipped | stdout SHA-256 |
|---|---|---:|---|---|
| pristineBuild | 2026-09-16T21:56:16.923314+00:00 to 2026-09-16T21:56:44.987409+00:00 | 0 | build | d114c073d3ec758188752d5b5e47be11ad4f5f9bf3ec971fd37be0cb65e95099 |
| red | 2026-09-16T21:56:44.987409+00:00 to 2026-09-16T21:56:50.053921+00:00 | 1 | 0/4/0 | 77b5f1c997697f27477f269ce23e23e888a9a31db7db3aaa0e6f4ece9f4c4ec0 |
| pristineSemanticsBuild | 2026-09-16T22:03:28.809527+00:00 to 2026-09-16T22:03:33.639000+00:00 | 0 | build | f51bdfcf509d2b937dceab9162645ba436d0ef020d88fc5ba179607467bc909d |
| pristineSemantics | 2026-09-16T22:03:33.639000+00:00 to 2026-09-16T22:03:37.313320+00:00 | 1 | 29/22/0 | df7ddf890e52ecf75c0e7ae85dd43dc020ca3341bfa06c6b50304988e524e617 |
| repairedBuild | 2026-09-16T22:04:32.064241+00:00 to 2026-09-16T22:04:43.074352+00:00 | 0 | build | 13f3453f7ec2b23c9794e8c6f3488772b01b08aa884a98b536a12d24082833c2 |
| green | 2026-09-16T22:04:43.074352+00:00 to 2026-09-16T22:04:46.900451+00:00 | 0 | 4/0/0 | 25c862296f8f837acd40878a2511ffc4150f5ca043c83a7e28b3a4450b5aed75 |
| semanticsGreen | 2026-09-16T22:04:46.900451+00:00 to 2026-09-16T22:04:50.334506+00:00 | 0 | 51/0/0 | 7b2744bbb0aca46934bec9b10685b020d009f74703e0be12bda0313213dbcba1 |
| finalBuild | 2026-09-16T22:05:48.453395+00:00 to 2026-09-16T22:05:50.862713+00:00 | 0 | build | 9b552bbee335c251aa739eb852b3fc12b8f623ca834565292551b00c27afbc86 |
| selectedUnit | 2026-09-16T22:05:50.863719+00:00 to 2026-09-16T22:06:11.893195+00:00 | 0 | 7002/0/0 | e7309504893f6ef97f56469524b0605b1ca3fd495ce342cdf09916a7f35006b7 |
| localIntegration | 2026-09-16T22:06:11.895830+00:00 to 2026-09-16T22:06:16.861467+00:00 | 0 | 20/0/0 | 4233c29ced3e025b7a9ce536059223f5713d144d31ea785d97f7b69bc1e316d8 |

The pristine resource test process exited 1 (wrapper exited 0); its stderr was 744 bytes, SHA-256 9f4224e523fd981da45e613eeb2e26017ddc2ea5f9230525bc1bf54864a8ae3f. The pristine semantic test process exited 1 with 4344 stderr bytes, SHA-256 99173978593ed852b648909c4fce5e4d16a1178a2daa4678df0b022d22321f7c. Successful builds had zero warnings/errors. Successful test runs had empty stderr.

**7002 selected unit tests + 20 local integration tests = 7022 selected passes**, all unique identities within their project, zero failed/skipped. This is NOT a full-suite pass. The 55 new cases are included, not added again to that total. Selected unit identity SHA-256: 35b84336db386274fe488d15bc67a33384a67da04d7a082e435cb0adf4455f76. Integration identity SHA-256: d19f1caddebb6504251aa20d6b0f342cdb6edbfb7a6d37f9b7e6ce535543a158.

Exact unchanged 69-clause unit filter, SHA-256 cf855416bc3d65db12d390ddfcbe9f4169222bfe361b611cd59c422b5ea55c9b. DurableCommandExecutorTests remains ReceiptStructure_-only:

```text
(FullyQualifiedName~CodingAgent.UnitTests.ValidationFeedbackAssemblyTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperPatchVerificationReceiptProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionCompletionArtifactProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.BoundedTextTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineReadBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionCopyBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DurableAgentLlmIdentityTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationFingerprintProviderTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineTraversalAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.LocalDeveloperSessionStepStoreTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentExecutionBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionExecutionFingerprintTests.|FullyQualifiedName~CodingAgent.UnitTests.LocalDeveloperSessionCheckpointStoreTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperCommandVerificationReceiptProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationJournalTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolDependencyInjectionTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorContractTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolSessionContractProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationCoordinatorTests.|FullyQualifiedName~CodingAgent.UnitTests.InMemoryConversationSnapshotOwnershipTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionRunnerTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectLockProviderTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentExecutionBudgetLifecycleTests.|FullyQualifiedName~CodingAgent.UnitTests.InMemoryConversationMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectPathValidatorTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineBytePolicyTests.|FullyQualifiedName~CodingAgent.UnitTests.PatchApplierTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerAgentTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolExecutorTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionCycleDetectorTests.|FullyQualifiedName~CodingAgent.UnitTests.PostgreSqlPasswordFileAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionPayloadSerializationTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationRecoveryCompositionTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectMemoryLifetimeTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperFileMutationDurabilityTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionPathAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperCommandDurabilityTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectIndexerTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectIndexerBudgetSnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.DurableCommandExecutorTests.ReceiptStructure_|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolReceiptRequirementCustodyTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptMemoryGateTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptPolicySnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptFileMaterializationTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticContextAssemblyBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticIndexAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticSourceBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptMandatoryTextTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptJsonMaterializationTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerResultOwnershipTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerDispatchIdentityTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerTargetPathLookupTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerIssueMergeMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticCallGraphDeduplicationTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectSearchSelectionMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectSearchAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.FileToolPolicyCustodyTests.|FullyQualifiedName~CodingAgent.UnitTests.FileToolSecurityTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationAdmissionSnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationLockReclamationTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationEvidenceAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationIdempotencyEvidenceTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationDiagnosticIsolationTests.|FullyQualifiedName~CodingAgent.UnitTests.ConversationRecentWindowTests.|FullyQualifiedName~CodingAgent.UnitTests.ConversationContextFormatterTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOptionsTests.)
```

Exact unchanged integration filter, SHA-256 1f1bdf3b3919d99ef2d0bff9a7a53b4e20bc4931bf209b604600ca4534593337:

```text
(FullyQualifiedName~CodingAgent.IntegrationTests.ApprovalGitOperationContractTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentCommandApprovalSuspensionFactoryTests.|FullyQualifiedName~CodingAgent.IntegrationTests.DeveloperSessionCheckpointWiringTests.|FullyQualifiedName~CodingAgent.IntegrationTests.ConversationsEndpointTests.)
```

Commands reuse the existing SDK/environment/cache/output/TEMP roots. Python launches dotnet using os.environ.copy() plus the inherited explicitEnvironment, never the Node child environment. No restore, SDK installation, rawlog/TRX, new checkout, backup or tool/archive/output root is introduced.

```text
dotnet build CodingAgent.slnx --no-restore -c Release --nologo -m:1 /nr:false
dotnet test <project> --no-build --no-restore -c Release --filter <exact filter above> --logger "console;verbosity=normal"
dotnet list F:\kakou\CodingAgent.slnx package --vulnerable --include-transitive --format json --no-restore
```

## NuGet and Gates

2026-09-16T22:06:10.127886+00:00 to 2026-09-16T22:06:12.061603+00:00: direct/transitive vulnerability audit exit 0, 23 projects, zero reported vulnerabilities/problem logs and empty stderr. All 23 named cached project.assets.json hashes matched the inherited baseline and remained unchanged. stdout SHA-256 65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a. NuGetAudit=true/all/low, warnings-as-errors and the restore boundary remain intact. **Fresh advisory attestation is UNATTESTED**.

Nine unchanged Gates passed from 2026-09-16T22:07:25.558068+00:00 to 2026-09-16T22:07:27.793049+00:00, all exit 0 and empty stderr. Commands use Python -B -W error -X utf8 with the same scripts/arguments as round734. An initial wrapper metadata-format assertion stopped before executing any Gate; the actual nine-Gate invocation above uses the correctly reconstructed, unchanged command list. A second completed-document pass is required before staging; its evidence is retained separately to avoid a self-referential document digest.

| Gate | Initial stdout SHA-256 |
|---|---|
| validate_repository_text_hygiene.py | 31c0dbc4b0eb75e60fdea10941dd743678511d3670323936f80ab002c120a071 |
| validate_dotnet_sdk_identity.py | 66eb8b32b1ef9fad9d6dccf3fbc08b2477fb4e1f7ab79e5255703a0dd9041bf3 |
| validate_nuget_restore_boundary.py | f6669d94259cb780af7269de89864ba9a404fd1767fb24a57a90d2d021fa850e |
| validate_production_validation_job_shell_contract.py | 79cc622ba074dc96457b44d3223553965577f084bbadc527d51ed381688c1bef |
| validate_release_workflow_shell_contract.py | 4269ce387bb473c0b31c71687cbb44b42a55a33a0566efccf00d0305550c3a18 |
| validate_replay_contract_preflight.py | 90cebdb5243ddae521a4c34dcb6232341e1ff1bda6817ac84abe59694393bd45 |
| validate_release_production_gate.py | 3ec5eba95ed60c3f421e74e30d5b494c5df02da56096bc934975aa1da80550a7 |
| validate_kubernetes_production_contract.py | 384199e2516168ef7eb08f057fa94964af903426ea0c047a143031509ceae86a |
| validate_azure_key_vault_verifier_runtime_contract.py | ca859a7234857cc365546b7f22c51983130b74607df640dba64ec0aa0c8cd566 |

## Publication scope and incomplete acceptance

Only the orchestrator source, the two new frozen test files and this document are eligible for scoped nonforce publication. The inherited 83-path manifest matched before changes; all 82 protected paths matched after the repair. Code/test hashes:

| File | SHA-256 |
|---|---|
| src/CodingAgent.Application/Orchestration/AgentOrchestrator.cs | 195ab6a838b1db716218ada5c4d8443595bcb7dc4a2a1967903fb15d7806b7a0 |
| tests/CodingAgent.UnitTests/AgentOrchestratorTests.DependencyMaterialization.cs | 0129b5db1fbd90f6ade8a5b47adbf5a50510b7ffca9e03828fc6ac6d32367f02 |
| tests/CodingAgent.UnitTests/AgentOrchestratorTests.DependencyExpansionBudget.cs | 4ef6ca90920ed71313514360c5325253ebe1e340295d7f6251d049606d1fba1a |

The three inherited untracked lease/worker files, user files and CRM are not edited, staged, published, moved or deleted. No account/payment or credential/TLS configuration changes are authorized by code publication.

Replay remains exactly openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec.

Prior CI run 35153953308 belongs only to baseline ab3decd: terminal failure, zero executed steps, platform billing/payment/spending annotation. It is closed and must not be repolled or borrowed for this future commit. Older runs are also closed. Only a genuinely new published SHA may receive a bounded verified-TLS/no-redirect observation. Remote CI success is not claimed in this document.

Historical full-suite/TLS issues, unadopted lease/worker work, fresh advisory attestation, broader resource/recovery bounds and actual GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance remain incomplete. Account billing state is independently UNATTESTED.

Archive scan/cleanup denial is not retried or worked around. Current archive size and compliance with the 10000000000-byte threshold remain UNATTESTED. The working checkout remains; GitHub-only local retention is incomplete. Push authorization does not authorize deleting the checkout or .git.

Next safe candidate: independently reproduce a bounded remaining normalization CPU/cancellation or retained-data allocation gap, without touching denied scopes, relaxing raw defaults, changing Replay or reusing terminal CI observations. Freeze a reproducer before choosing a repair. No next-round fixture or production change is included here.
