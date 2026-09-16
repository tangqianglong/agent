# Raw-plan admission budgets before normalization

## Scope and classification

Round 733, based on commit `c2c57ec2c265399c00b3a8da6b6ec0312ca131d2` on `codex/sql-fixture-cleanup-reliability`.

**This scoped round: repository/local contract passed; live production acceptance pending.**

**Overall goal: repository/local contract NOT passed; live production acceptance pending.**

This is a bounded input-admission repair, not an overall production acceptance, complete suite result, fresh advisory attestation, or whole-process resource guarantee. No existing fail-closed validation or Replay identity is relaxed.

## Defect reproduced before the repair

The effective plan limits ran only after normalization. Thus a raw plan could carry far more vertices, collection entries, or string data than its normalized executable plan, including data on discarded validation nodes. Whole-graph validation, normalization, cloning and plan publication could process that data before the effective limits rejected anything. Round 732 removed repeated path expansion but did not bound the raw input.

The new public fixture was written on pristine production code, without referencing any new option or admission helper. Its three defaults and every case were frozen before the repair. Its SHA-256 remains `fb7bdf9d5eb0f2ca2684f1433eab896c52d7cc9586de86c9ac06d29bb2777dab`.

There are **54 exact-boundary / boundary-plus-one cases**: two step-count cases, 18 collection cases across nine fields, and 34 string cases across all 17 string-field locations. Removed nodes still carry their complete raw cost. The step-dependency case counts both occurrences of the same long retained ID, even though they share a string object. Independent explicit fixture counters check the intended boundary.

On pristine code the compact RED observation reported **27 passed / 27 failed / 0 skipped**: every excess case reached `plan.created` and then the fixture cancelled it (actual Cancelled rather than required Failed). Exact-boundary cases passed. After repair, the **identical 54 identities and unchanged fixture passed**. Sorted identity digest, UTF-8 with one trailing LF: `523a3137495dd90a0d6bd6a96bd8e47778eece1bbe805e1c5b0664077e86b653`.

Excess cases require no adopted/published plan, no plan conversation entry, unchanged serialized producer input, no developer/command/patch/source work, and a released project lock. Positive cases cancel at actual plan publication and confirm the one retained step is legal under `MaxPlanSteps=1`. Existing cancellation retains the resumable workspace; only the existing fixture's unique temporary subtree is removed by fixture teardown.

## Admission contract

| Agent option | Default | Inclusive valid range | Unit |
|---|---:|---:|---|
| MaxRawPlanSteps | 4,096 | 1..65,536 | raw Steps slots |
| MaxRawPlanCollectionEntries | 32,768 | 1..1,000,000 | aggregate collection slots |
| MaxRawPlanCharacters | 1,048,576 | 1..16,000,000 | aggregate UTF-16 code units |

The API settings explicitly bind these defaults. The limits are independent: a raw-step budget tighter than `MaxPlanSteps` is valid. They are captured with the scalar run policy before collaborators execute; planner and progress callbacks cannot grow or shrink an in-flight budget. This does not make a multi-field configuration reload atomic.

Immediately after the planner returns, `OrchestrationRawPlanAdmission.Validate`:

1. Rejects invalid raw-budget configuration, including direct callers that bypass startup range validation. Zero, negative and above-hard-maximum values are not clamped or interpreted as unlimited.
2. Checks the raw step count before enumerating the producer graph.
3. Charges collection counts before traversing each list. Charges every Steps/Modules/Assumptions/Risks slot, each module Dependencies/Owners slot, and each step Dependencies/TargetFiles/AllowedPaths/AcceptanceCriteria slot.
4. Charges every occurrence of plan Goal/Summary, module Name/RootPath, step Id/Title/Description/Module/RequiredRole and each string-list entry. Reused modules, lists, edges and string references are charged on every occurrence; there is no reference deduplication.
5. Uses remaining-budget subtraction and string Length, without copying strings, flattening lists, creating a graph dictionary, or serializing the plan. Counter addition cannot overflow. The budgets bound admitted counts, not measured managed/native memory.
6. Leaves optional null metadata unchanged. Null list slots count as slots; null strings/lists contribute no character/child-entry count. This is not new permission for malformed authority: existing downstream validation/normalization still rejects malformed authority. RequiredRole is not newly made optional.
7. Emits bounded, constant-shape failure messages containing the limit name and configured number, never producer strings.

Only after raw admission does the existing sequence execute: whole raw-graph validation and normalization, normalized effective limits, owned snapshot, owned-graph validation, then publication. The round 731 whole-graph rules, round 732 per-call memoized terminal expansion, first-seen ordering, scaffold rules, existing ownership contracts and scheduler remain intact.

### What this does not bound

The planner has already constructed its DTO; earlier requirement/index/workspace work has already occurred. This check is not an input-stream/deserialization limit, an LLM cost limit, cancellation-aware wall-clock deadline, process-memory cap, managed-allocation measurement, or proof of total normalization/snapshot/scheduling complexity. Transitive closure materialization and work after admission require their own analysis. Changes made concurrently by a producer are not atomically snapshotted or universally prevented by these checks. No concurrency, live-load or production acceptance is inferred from these boundary tests.

## Additional policy regression

A separate **64-case** fixture covers defaults/API settings/binding; startup and direct-runtime rejection of zero, negative, extreme and above-hard-maximum values; inclusive configured range boundaries; smaller aggregate exact/excess limits; repeated references; UTF-16 rather than scalar/UTF-8 counts; planner/progress mutation in both directions; preserved optional null metadata; bounded diagnostics; and a reflection schema guard over every public instance DTO property/field.

Supplementary test identity SHA-256, trailing LF: `8d49526cde83ab38a76fa8207878c33d3d567a3dcc217b09d25ee44e54de2d2d`.

Two development failures are retained rather than hidden:

- Initial repaired build: exit 1, two CS9124 errors (stdout SHA-256 `f9cc8bc3d6c70ce8c0276a1947133e4feb929bb88bdc78739e87cca40e40e805`). Primary-constructor capture conflicted with field initialization under warnings-as-errors. Replaced it with an ordinary constructor and private readonly maximum fields. No test ran on that failed build.
- Initial supplementary run: 63 passed / 1 failed (stdout SHA-256 `c6cf59fefec5aad4c320923a3f5a0c65c4294e2c96cfe46ac90f30d276d73434`). The new null-metadata positive incorrectly assumed RequiredRole was optional; existing normalization calls RequiredRole.Equals. Corrected only that supplementary fixture to use the valid Developer role, retaining its non-role null assertions and exact six-slot budget. No production normalization rule or frozen 54-case fixture was altered to make it pass.

The first read-only wrapper left its metadata stream to GC and emitted ResourceWarning. Later wrappers use pathlib.read_text; subprocess build/test evidence below is separate from that wrapper diagnostic. The RED test was repeated only to obtain a compact untruncated record on unchanged pristine code; repeated executions are not extra distinct test passes.

## Executed validation

Times are UTC on 2026-09-16 (local Asia/Shanghai date 2026-09-17). SHA-256 values hash the exact captured stdout bytes, including their original line endings. No raw log/TRX/archive directory was created.

| Check | Started / ended UTC | Result | Stdout SHA-256 |
|---|---|---|---|
| pristineBuild | 2026-09-16T20:55:26.438879+00:00 / 2026-09-16T20:55:55.544529+00:00 | exit 0 | `8eed8075d84c3ced08a62c73e4c62d9bbdc3b4a864e4331c3b81fc937c5ed4bc` |
| red | 2026-09-16T20:56:18.611530+00:00 / 2026-09-16T20:56:22.029997+00:00 | Passed 27, Failed 27, Skipped 0 | `8a56ec25e06f7fed894f591de40dd516e70ada052edbc994f44b62c29e63f0e5` |
| repairedBuild | 2026-09-16T20:58:28.819636+00:00 / 2026-09-16T20:58:40.210953+00:00 | exit 0; 0 warnings / 0 errors | `b3c17e3deb830f718b9c7bbb4490f144cf00cbd78f6351180c687fcf909023dd` |
| green | 2026-09-16T20:58:40.210953+00:00 / 2026-09-16T20:58:44.627147+00:00 | Passed 54, Failed 0, Skipped 0 | `ab5ca95c5cfde4111b501187b360ff5a11e5d77e0872a18b8b847b9b64d7d9a9` |
| finalBuild | 2026-09-16T21:02:46.938337+00:00 / 2026-09-16T21:02:51.150190+00:00 | exit 0; 0 warnings / 0 errors | `9534519a846b62f9a0d065dcf7c7adefa50116a318e24aca6270c9c86439bd00` |
| policyTests | 2026-09-16T21:02:51.150190+00:00 / 2026-09-16T21:02:54.495896+00:00 | Passed 64, Failed 0, Skipped 0 | `21848e91dab0487fd3c19a97627e1cc9c0a6adc04cc4d5cf1d142dbcd8cd3040` |
| selectedUnit | 2026-09-16T21:02:54.495896+00:00 / 2026-09-16T21:03:14.947586+00:00 | Passed 6900, Failed 0, Skipped 0 | `a09046c0537163903b7db28f8cf5acb05fda97bd91b7710edc6e2a6c4c4495a1` |
| localIntegration | 2026-09-16T21:03:14.947586+00:00 / 2026-09-16T21:03:19.765953+00:00 | Passed 20, Failed 0, Skipped 0 | `f97cc25cba00cf5d622eb39a6a455f5d6d344bc15ce56832f0b17ca0e9c676e8` |

The selected union is **6,900 unit + 20 local integration = 6,920 passes**, zero selected failures/skips, **not the full suite**. Standalone 54/64 are already included, not added again. The inherited 68 unit-filter clauses are unchanged; one whole-class AgentOptionsTests clause was added (69 total). Whole-orchestrator selection retains prior graph/ownership/budget tests. DurableCommandExecutorTests remains ReceiptStructure_-only. Local API/file-backed integration is not hosted SQL acceptance.

Selected unit identity SHA-256 (trailing LF): `eb6112d60f0c0b9359169b01fcbbb6cd97b783b7a3bd6e33b573c56637c9cedf`. The 20 integration identities retain the previous trailing-LF digest `d19f1caddebb6504251aa20d6b0f342cdb6edbfb7a6d37f9b7e6ce535543a158`.

Exact unit filter, SHA-256 `cf855416bc3d65db12d390ddfcbe9f4169222bfe361b611cd59c422b5ea55c9b`:

```text
(FullyQualifiedName~CodingAgent.UnitTests.ValidationFeedbackAssemblyTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperPatchVerificationReceiptProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionCompletionArtifactProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.BoundedTextTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineReadBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionCopyBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DurableAgentLlmIdentityTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationFingerprintProviderTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineTraversalAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.LocalDeveloperSessionStepStoreTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentExecutionBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionExecutionFingerprintTests.|FullyQualifiedName~CodingAgent.UnitTests.LocalDeveloperSessionCheckpointStoreTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperCommandVerificationReceiptProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationJournalTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolDependencyInjectionTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorContractTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolSessionContractProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationCoordinatorTests.|FullyQualifiedName~CodingAgent.UnitTests.InMemoryConversationSnapshotOwnershipTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionRunnerTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectLockProviderTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentExecutionBudgetLifecycleTests.|FullyQualifiedName~CodingAgent.UnitTests.InMemoryConversationMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectPathValidatorTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineBytePolicyTests.|FullyQualifiedName~CodingAgent.UnitTests.PatchApplierTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerAgentTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolExecutorTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionCycleDetectorTests.|FullyQualifiedName~CodingAgent.UnitTests.PostgreSqlPasswordFileAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionPayloadSerializationTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationRecoveryCompositionTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectMemoryLifetimeTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperFileMutationDurabilityTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionPathAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperCommandDurabilityTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectIndexerTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectIndexerBudgetSnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.DurableCommandExecutorTests.ReceiptStructure_|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolReceiptRequirementCustodyTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptMemoryGateTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptPolicySnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptFileMaterializationTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticContextAssemblyBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticIndexAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticSourceBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptMandatoryTextTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptJsonMaterializationTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerResultOwnershipTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerDispatchIdentityTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerTargetPathLookupTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerIssueMergeMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticCallGraphDeduplicationTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectSearchSelectionMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectSearchAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.FileToolPolicyCustodyTests.|FullyQualifiedName~CodingAgent.UnitTests.FileToolSecurityTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationAdmissionSnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationLockReclamationTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationEvidenceAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationIdempotencyEvidenceTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationDiagnosticIsolationTests.|FullyQualifiedName~CodingAgent.UnitTests.ConversationRecentWindowTests.|FullyQualifiedName~CodingAgent.UnitTests.ConversationContextFormatterTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOptionsTests.)
```

Exact unchanged integration filter, SHA-256 `1f1bdf3b3919d99ef2d0bff9a7a53b4e20bc4931bf209b604600ca4534593337`:

```text
(FullyQualifiedName~CodingAgent.IntegrationTests.ApprovalGitOperationContractTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentCommandApprovalSuspensionFactoryTests.|FullyQualifiedName~CodingAgent.IntegrationTests.DeveloperSessionCheckpointWiringTests.|FullyQualifiedName~CodingAgent.IntegrationTests.ConversationsEndpointTests.)
```

Commands reuse the existing SDK/environment/cache/output/TEMP roots. Python launches dotnet with os.environ.copy() plus the inherited explicitEnvironment; no Node subprocess environment, SDK install, restore, new rawlogs, checkout or tool root is introduced.

```text
dotnet build CodingAgent.slnx --no-restore -c Release --nologo -m:1 /nr:false
dotnet test <project> --no-build --no-restore -c Release --filter <exact filter above> --logger "console;verbosity=normal"
```

## NuGet direct/transitive vulnerability audit

```text
dotnet list F:\kakou\CodingAgent.slnx package --vulnerable --include-transitive --format json --no-restore
```

2026-09-16T21:03:19.765953+00:00 / 2026-09-16T21:03:23.721935+00:00: exit 0, empty stderr/problem logs, 23 projects, zero reported vulnerabilities; stdout SHA-256 `65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a`. All 23 explicitly named cached project.assets.json hashes matched the inherited baseline and remained unchanged. NuGetAudit=true, mode all, level low, warnings-as-errors and the existing restore boundary remain intact. **Fresh advisory attestation is UNATTESTED**; cached assets audit success is not evidence of an updated advisory feed.

## Gates

Nine unchanged gates passed on the implementation at 2026-09-16T21:04:55.473791+00:00 through 2026-09-16T21:04:57.738646+00:00, all exit 0 with empty stderr. Each uses Python -B -W error -X utf8 and the existing script/arguments. The completed-document gate pass is required before staging; it is recorded separately to avoid a self-referential document digest.

| Gate | Initial stdout SHA-256 |
|---|---|
| validate_repository_text_hygiene.py | `0f6bc4d3f59da44644a01b38ba48f7f06dd4fd6c56be5857f3be9f1316ae0b94` |
| validate_dotnet_sdk_identity.py | `66eb8b32b1ef9fad9d6dccf3fbc08b2477fb4e1f7ab79e5255703a0dd9041bf3` |
| validate_nuget_restore_boundary.py | `f6669d94259cb780af7269de89864ba9a404fd1767fb24a57a90d2d021fa850e` |
| validate_production_validation_job_shell_contract.py | `79cc622ba074dc96457b44d3223553965577f084bbadc527d51ed381688c1bef` |
| validate_release_workflow_shell_contract.py | `4269ce387bb473c0b31c71687cbb44b42a55a33a0566efccf00d0305550c3a18` |
| validate_replay_contract_preflight.py | `90cebdb5243ddae521a4c34dcb6232341e1ff1bda6817ac84abe59694393bd45` |
| validate_release_production_gate.py | `3ec5eba95ed60c3f421e74e30d5b494c5df02da56096bc934975aa1da80550a7` |
| validate_kubernetes_production_contract.py | `384199e2516168ef7eb08f057fa94964af903426ea0c047a143031509ceae86a` |
| validate_azure_key_vault_verifier_runtime_contract.py | `ca859a7234857cc365546b7f22c51983130b74607df640dba64ec0aa0c8cd566` |

Replay tuple remains immutable:

```text
openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec
```

## Reference and custody

The official OWASP API4:2023 resource-consumption page is background reference material, not proof that these budgets bound every cost. Its bounded verified-TLS/no-redirect fetch at 2026-09-16T21:03:44.937791+00:00 returned 41,886 bytes, SHA-256 `9a39250b38962db78112b2fdd052b1f2002dc7cddd67bc11f4ffb42081bae012`. A second identical-byte fetch's exact string/array phrase extractor returned no snippets; no new excerpt review of those phrases is claimed. No external source code, library or checkout was retained.

```text
https://api-security.owasp.org/editions/2023/en/0xa4-unrestricted-resource-consumption/
```

Exactly seven intended publication paths: orchestrator, options, API settings, new admission helper, the two new test fixtures, and this document. Seventy-two inherited protected paths matched before publication preparation. The three inherited untracked lease/worker files remain unmodified and excluded. No user/CRM files, denied scopes, sealed helpers, account settings, TLS/backend/store configuration, CI workflow or dependency lockfile were changed.

Code/test publication SHA-256:

| Path | SHA-256 |
|---|---|
| `src/CodingAgent.Application/Orchestration/AgentOrchestrator.cs` | `03fb9ebb4eed679543bba537e35bf576fd684b5d353d383902fa885d48bf369c` |
| `src/CodingAgent.Application/Configuration/AgentOptions.cs` | `7aaf35bfe98884c29fab6db3acefe2dae0c0de0ff9ec51a96155a540710fc291` |
| `src/CodingAgent.Api/appsettings.json` | `4d0dad30f17f824b009aba17661ac02281ccaed11efbf7c45a4cbcc8b7705989` |
| `src/CodingAgent.Application/Orchestration/OrchestrationRawPlanAdmission.cs` | `7ab81ec9de09e504418bf93f41d1135b8d401b983ea121e84dca7df7dc7b1d96` |
| `tests/CodingAgent.UnitTests/AgentOrchestratorTests.RawPlanAdmission.cs` | `fb7bdf9d5eb0f2ca2684f1433eab896c52d7cc9586de86c9ac06d29bb2777dab` |
| `tests/CodingAgent.UnitTests/AgentOrchestratorTests.RawPlanPolicy.cs` | `b73e771538fd64935a69d96ccb74c4f85d9b9cc2c9ff6bd884906cfc260eba9e` |

The prior commit c2c57ec2's CI run 35147828845 is terminal and closed: three failed jobs, six skipped jobs, zero executed steps, with a platform billing/payment/spending-limit annotation on the first failed job. That observation belongs only to the prior SHA; the actual account condition is independently UNATTESTED and no billing action was taken. This document does not borrow that result for the new publication. New-SHA remote verification and bounded CI observation are recorded after publishing; old terminal/TLS-closed runs are not repolled.

Overall acceptance still awaits historical full-suite/TLS issues, unadopted lease/worker work, fresh advisory attestation, broader resource/recovery/ownership work and real GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance. Archive scan/cleanup denial was not retried or worked around. The current archive size and compliance with the 10,000,000,000-byte threshold remain UNATTESTED; the checkout still exists, so GitHub-only local-retention requirements are not claimed complete. The goal remains active while safe repository progress is available.
