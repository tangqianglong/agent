# Plan normalization: shared removed-dependency expansion

Round 732; baseline commit `063d3992b3da1bf49cfb040ff1987dae1714ad06`.

## Scope and resource gap

The planner can return a valid graph containing redundant verification steps. The normalizer removes these steps and reconnects retained work to their retained predecessors. Before this repair, a recursive resolver recomputed a removed subgraph for each path reaching it. A two-node-per-layer DAG could therefore cause path-count-dependent allocation even when the final plan contained only one or two retained steps. The normalized plan-size limit did not prevent this earlier work.

The frozen public regression reproduces this on only 25-30 vertices and 46-56 edges. Eight cases exceeded a fixed managed-allocation ceiling; observed pristine deltas were 2,556,352-18,013,920 bytes. The remaining 16 semantic controls already passed. This is an allocation-amplification reproduction, not a claim that these fixtures exhausted host memory or met a live-service latency threshold.

Only this production path changes: `F:\kakou\src\CodingAgent.Application\Orchestration\AgentOrchestrator.cs`. Its baseline SHA-256 was `68dda751a9a97db71ab74d2526c740124a5a6a1a8832efe4286035d493420814`; its repaired SHA-256 is `1ac50a9bf05488dcd840fc7f3d5f5cb93ac1d771cfb9fec2c9b201fa39674291`. This is an explicitly scoped follow-up to the same non-denied source file; all other inherited protected paths remain unchanged.

## Implementation and preserved contracts

- Memoize each reached removed node's terminal dependency list within one normalization invocation. No static cache, cross-run reuse, producer identity cache, or new package is introduced.
- Use an explicit postorder stack rather than recursive calls through removed nodes. Each reached removed node is completed once; already-completed shared children are reused.
- Keep original terminal edge strings and first-seen dependency order. Cache keys and deduplication remain ordinal case-insensitive; references are not canonicalized to retained node IDs. Expansion stops at retained nodes rather than traversing through their own dependencies.
- Preserve the whole-raw-graph validation added in round 731, including missing references, cycles, self-edges and duplicate-edge counts. The defensive visiting-set rejection remains. No invalid topology is repaired by silently erasing evidence.
- Preserve normalization-before-size/ownership checks, all-verification behavior, architect removal, empty-repository scaffold rules, final owned-snapshot validation and scheduling. No budget, deadline, lease, OIDC, SQL, transport, config, Gate or workflow behavior changes.

This is **not** a whole-pipeline O(V+E) claim or an absolute resource limit. Cached terminal closures can be large, closure merging and architect detection can remain nonlinear, and raw graph caps/cancellation/deadline admission are still unresolved. Concurrent producer mutation during synchronous normalization is not covered. The removed-node expansion itself no longer uses call-stack recursion; the bounded chain tests do not attest arbitrarily large graphs or host-memory safety.

Immutable Replay tuple: `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`.

## Frozen fixture and measurement boundary

Fixture: `F:\kakou\tests\CodingAgent.UnitTests\AgentOrchestratorTests.PlanNormalizationExpansion.cs`; SHA-256 `5397e3e4f84ce6cd2d0136b3ac2f2679a8d1cb3da472e5979aea413613cd0810`.

- Eight public allocation cases: depth 12/14, absent/present retained anchor, forward/reversed node order. Raw vertex/edge counts determine the fixed ceiling: `1,000,000 + 10,000 * (V + E)` bytes (1,710,000-1,860,000 for these fixtures).
- Twelve bounded independent recursive-oracle controls: shared empty/anchor DAGs, exact first spelling/order, repeated edges, retained-node barriers and disconnected removed graphs, each in both node orders. The oracle manually deduplicates first-seen terminals and compares the complete serialized normalized plan, including unrelated metadata. It is intentionally small and does not reuse the production traversal.
- Two per-call isolation cases, each running four normalizations on the same plan and removed-node IDs while alternating terminal references; both node orders are checked.
- Two modest 128-removed-node chain controls; no dangerous pristine deep-stack-overflow experiment is run in the test host.

The graph is allocated before measurement. A synchronous planner records its managed thread and `GC.GetAllocatedBytesForCurrentThread()` immediately before returning the plan. The actual `plan.created` reporter samples the counter and thread before cancellation. The interval includes real normalization, both plan validations, owned snapshot capture, JSON/memory plan publication and other synchronous work in that interval, not a fabricated private normalizer substitute. Default in-memory conversation writes complete synchronously; the test requires the two recorded thread IDs to match. Assertions occur outside the reporter because production deliberately isolates reporter exceptions.

At publication the fixture cancels the caller token. It verifies Cancelled status, a one/two-step admitted plan, exact retained dependencies, no developer call, no command dispatch or changes, no development/success event, released project lock and unchanged source. This does not assert successful end-to-end execution for the allocation cases. Production cancellation preserves the resumable workspace; the existing fixture disposes only its own unique generated TEMP subtree. Requirement persistence, project indexing and workspace acquisition occur before measurement, so this is not zero-I/O admission.

The counter measures cumulative current-thread managed allocations, not native allocations or surviving/live heap size. Cold-start overhead is not removed; the fixed margin intentionally accommodates it. GREEN proves all eight deltas were within the frozen ceiling; exact GREEN deltas were not emitted and no percentage speedup/allocation reduction is claimed.

The exact same fixture and displayed test identities ran against pristine and repaired production code: **RED 16 passed / 8 failed; GREEN 24 passed / 0 failed / 0 skipped**. Name-set SHA-256: `a7eb9aca8b3b4066fb390c001ec88d9d0c579cd71350922a38ab11616a9eec0d`. This round's name digests sort displayed names, join with LF and include one trailing LF. No fixture or ceiling change occurred between RED and GREEN.

## Verification evidence (UTC)

| Check | Start / end UTC | Result | stdout SHA-256 |
|---|---|---|---|
| pristine-build | 2026-09-16T20:28:17.661363+00:00 / 2026-09-16T20:28:46.105756+00:00 | exit 0; 0 warnings / 0 errors | `9323e8539d9271b4844b7bf2f9808e50e6ff1ff493964d024d4daa09f621272e` |
| frozen-red | 2026-09-16T20:28:46.105756+00:00 / 2026-09-16T20:28:50.491125+00:00 | Passed 16, Failed 8, Skipped 0 | `629711252aff81f6244b0694db897cb9ead321ba4fcbed755a9ce67b6e57a9fa` |
| repaired-build | 2026-09-16T20:32:59.554140+00:00 / 2026-09-16T20:33:11.388052+00:00 | exit 0; 0 warnings / 0 errors | `b176b60a022633d4dbfaa4d0c32ada80ff851192e13559a83b950344fc8c5956` |
| frozen-green | 2026-09-16T20:33:11.388052+00:00 / 2026-09-16T20:33:15.204176+00:00 | Passed 24, Failed 0, Skipped 0 | `b0372ba04ec2950da2ec4e8386b59927df82a3d396254763b42906f02ac772de` |
| selected-unit | 2026-09-16T20:34:20.804755+00:00 / 2026-09-16T20:34:41.531529+00:00 | Passed 6734, Failed 0, Skipped 0 | `961a113029bf265b14908cdc8d1d14ddcc0a6f087e80cd87bcb155da6bcd3cc8` |
| local-integration | 2026-09-16T20:34:41.534540+00:00 / 2026-09-16T20:34:46.343272+00:00 | Passed 20, Failed 0, Skipped 0 | `fea95e6d5602e345777ec116090a6c5e95339e2a9185d770c8246eaa8c2bbfb2` |

The selected union contains **6,734 unit + 20 local integration = 6,754 passing tests**, zero selected failures/skips; it is **not the full suite**. The standalone 24 are included, not added again. The unchanged whole-orchestrator selector also retains round 731's 88 tests (including eight tests that collectively check 4,096 small graph/removal-mask combinations, not 4,096 separate reported tests). `DurableCommandExecutorTests` remains ReceiptStructure_-only.

Selected unit name SHA-256: `96d702f6b0a02c1171c0c36306e9550f3b6462889d438f5e8170ac678e6f2ca6`. Local integration name SHA-256: `d19f1caddebb6504251aa20d6b0f342cdb6edbfb7a6d37f9b7e6ce535543a158`. A list-tests-only diagnostic verified the integration names remain identical to round 731: omitting the new trailing LF produces the prior hash `2c84c242946c402c5d4b9c2f05795a8d18e9ee5b2a5898cd00115c817bf5b65a`. That listing adds no test passes. File-backed API fixture coverage is local, not hosted SQL or production acceptance.

Exact inherited unit filter (68 clauses), SHA-256 `d44dd7be043ec0c76e072c2789639e67161b5bd093ae6b4d716cb111367dad28`:

```text
(FullyQualifiedName~CodingAgent.UnitTests.ValidationFeedbackAssemblyTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperPatchVerificationReceiptProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionCompletionArtifactProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.BoundedTextTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineReadBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionCopyBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DurableAgentLlmIdentityTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationFingerprintProviderTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineTraversalAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.LocalDeveloperSessionStepStoreTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentExecutionBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionExecutionFingerprintTests.|FullyQualifiedName~CodingAgent.UnitTests.LocalDeveloperSessionCheckpointStoreTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperCommandVerificationReceiptProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationJournalTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolDependencyInjectionTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorContractTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolSessionContractProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationCoordinatorTests.|FullyQualifiedName~CodingAgent.UnitTests.InMemoryConversationSnapshotOwnershipTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionRunnerTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectLockProviderTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentExecutionBudgetLifecycleTests.|FullyQualifiedName~CodingAgent.UnitTests.InMemoryConversationMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectPathValidatorTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineBytePolicyTests.|FullyQualifiedName~CodingAgent.UnitTests.PatchApplierTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerAgentTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolExecutorTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionCycleDetectorTests.|FullyQualifiedName~CodingAgent.UnitTests.PostgreSqlPasswordFileAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionPayloadSerializationTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationRecoveryCompositionTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectMemoryLifetimeTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperFileMutationDurabilityTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionPathAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperCommandDurabilityTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectIndexerTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectIndexerBudgetSnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.DurableCommandExecutorTests.ReceiptStructure_|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolReceiptRequirementCustodyTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptMemoryGateTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptPolicySnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptFileMaterializationTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticContextAssemblyBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticIndexAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticSourceBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptMandatoryTextTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptJsonMaterializationTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerResultOwnershipTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerDispatchIdentityTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerTargetPathLookupTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerIssueMergeMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticCallGraphDeduplicationTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectSearchSelectionMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectSearchAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.FileToolPolicyCustodyTests.|FullyQualifiedName~CodingAgent.UnitTests.FileToolSecurityTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationAdmissionSnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationLockReclamationTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationEvidenceAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationIdempotencyEvidenceTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationDiagnosticIsolationTests.|FullyQualifiedName~CodingAgent.UnitTests.ConversationRecentWindowTests.|FullyQualifiedName~CodingAgent.UnitTests.ConversationContextFormatterTests.)
```

Exact inherited integration filter, SHA-256 `1f1bdf3b3919d99ef2d0bff9a7a53b4e20bc4931bf209b604600ca4534593337`:

```text
(FullyQualifiedName~CodingAgent.IntegrationTests.ApprovalGitOperationContractTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentCommandApprovalSuspensionFactoryTests.|FullyQualifiedName~CodingAgent.IntegrationTests.DeveloperSessionCheckpointWiringTests.|FullyQualifiedName~CodingAgent.IntegrationTests.ConversationsEndpointTests.)
```

Commands (existing SDK/environment/cache/output/TEMP roots reused, no restore):

```text
dotnet build CodingAgent.slnx --no-restore -c Release --nologo -m:1 /nr:false
dotnet test <project> --no-build --no-restore -c Release --filter <exact filter above> --logger "console;verbosity=normal"
```

## NuGet direct/transitive audit

```text
dotnet list F:\kakou\CodingAgent.slnx package --vulnerable --include-transitive --format json --no-restore
```

2026-09-16T20:34:46.346735+00:00 / 2026-09-16T20:34:48.235837+00:00: exit 0, empty stderr/problem logs, 23 projects, zero reported vulnerabilities; stdout SHA-256 `65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a`. All 23 project.assets.json hashes matched the inherited baseline and remained unchanged. `NuGetAudit=true`, mode `all`, level `low`, warnings-as-errors and restore boundary remain intact. **Fresh advisory attestation is UNATTESTED**; cached-assets audit success is not proof of a newly refreshed advisory feed.

## Primary reference

The .NET API documentation was read through bounded verified TLS with redirects disabled at 2026-09-16T20:28:43.735639+00:00; 54,854 bytes, SHA-256 `600cc1ad55570aad55852ffbdddd5113b06460ca46b4b9dfbf2915e16d375731`. It informed the counter's thread/managed-memory/lifetime limitations: `https://learn.microsoft.com/en-us/dotnet/api/system.gc.getallocatedbytesforcurrentthread?view=net-10.0`. No external source copy, checkout, runtime or dependency was retained. A graphlib byte fetch matched the previous round's reference hash, but this round's excerpt extractor returned empty; no new graphlib snippet review is claimed.

## Gates and acceptance boundary

All nine unchanged inherited Gates passed with exit 0 and empty stderr, using Python `-B -W error -X utf8` and the existing script arguments. The table records the initial document pass. The same nine commands must also pass on the completed document before publication; that final receipt is retained in the thread rather than recursively editing a document to hash itself.

| Gate | Start / end UTC | stdout SHA-256 |
|---|---|---|
| validate_repository_text_hygiene.py | 2026-09-16T20:37:09.033947+00:00 / 2026-09-16T20:37:09.771676+00:00 | `625ff064329c01ab33975d61f17d6c5a437e65996cacec1c6a2b5725e252b61e` |
| validate_dotnet_sdk_identity.py | 2026-09-16T20:37:09.771676+00:00 / 2026-09-16T20:37:09.841775+00:00 | `66eb8b32b1ef9fad9d6dccf3fbc08b2477fb4e1f7ab79e5255703a0dd9041bf3` |
| validate_nuget_restore_boundary.py | 2026-09-16T20:37:09.841775+00:00 / 2026-09-16T20:37:10.369241+00:00 | `f6669d94259cb780af7269de89864ba9a404fd1767fb24a57a90d2d021fa850e` |
| validate_production_validation_job_shell_contract.py | 2026-09-16T20:37:10.369241+00:00 / 2026-09-16T20:37:10.444349+00:00 | `79cc622ba074dc96457b44d3223553965577f084bbadc527d51ed381688c1bef` |
| validate_release_workflow_shell_contract.py | 2026-09-16T20:37:10.444349+00:00 / 2026-09-16T20:37:10.508933+00:00 | `4269ce387bb473c0b31c71687cbb44b42a55a33a0566efccf00d0305550c3a18` |
| validate_replay_contract_preflight.py | 2026-09-16T20:37:10.508933+00:00 / 2026-09-16T20:37:10.912400+00:00 | `90cebdb5243ddae521a4c34dcb6232341e1ff1bda6817ac84abe59694393bd45` |
| validate_release_production_gate.py | 2026-09-16T20:37:10.912400+00:00 / 2026-09-16T20:37:11.037240+00:00 | `3ec5eba95ed60c3f421e74e30d5b494c5df02da56096bc934975aa1da80550a7` |
| validate_kubernetes_production_contract.py | 2026-09-16T20:37:11.037240+00:00 / 2026-09-16T20:37:11.205151+00:00 | `384199e2516168ef7eb08f057fa94964af903426ea0c047a143031509ceae86a` |
| validate_azure_key_vault_verifier_runtime_contract.py | 2026-09-16T20:37:11.205151+00:00 / 2026-09-16T20:37:11.258208+00:00 | `ca859a7234857cc365546b7f22c51983130b74607df640dba64ec0aa0c8cd566` |

Only the production source, new frozen fixture and this document are intended for publication. No inherited untracked/denied work, user/CRM files, replay/config/dependencies or archive content is staged, moved or deleted. No raw log/TRX/helper/archive directory is added. The 10,000,000,000-decimal-byte archive cleanup threshold is unchanged; current archive size/compliance is UNATTESTED because the prior denied scan/cleanup was not retried or worked around. The existing checkout remains; GitHub-only local retention is not complete and publication does not authorize deleting the checkout or .git.

Round classification: **repository/local contract passed; live production acceptance pending**. Overall classification remains **repository/local contract NOT passed; live production acceptance pending**.

Historical full-suite/TLS failures, unadopted protected lease/worker work, fresh advisory attestation, broader resource/ownership/recovery bounds and real GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance remain incomplete. A push alone is not hosted CI attestation. New-SHA hosted observation remains pending at document publication; closed older-SHA observations are not repolled or reused as evidence for a new SHA.
